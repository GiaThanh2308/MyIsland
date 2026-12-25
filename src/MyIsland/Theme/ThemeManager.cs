using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MyIsland.Core;

namespace MyIsland.Theme;

/// <summary>
/// Swaps the dark/light dictionary, applies the active <see cref="VisualPreset"/> palette, and (re)creates the accent brushes.
/// All styles use DynamicResource so every change applies live without restart.
/// </summary>
public static class ThemeManager
{
    static bool? _dark;
    static Color? _albumAccent;
    static string _currentAccentHex = "#5B9DFF";

    public static bool IsDark => _dark ?? true;
    public static string CurrentAccentHex => _currentAccentHex;

    sealed record PresetPalette(
        string Surface, string SurfaceRaised, string Window, string Card, string CardHover,
        string Stroke, string StrokeStrong, string SpecularRim,
        string Control, string ControlHover, string ControlPressed,
        string TextPrimary, string TextSecondary, string TextTertiary,
        string Danger, string Success, string Warning, string ScrollThumb);

    public static void SetAlbumAccent(Color? color) => _albumAccent = color;

    public static Task<BitmapSource?> BakeBackgroundAsync(string path, int blurRadius, CancellationToken ct = default) =>
        BackgroundBlur.BakeAsync(path, blurRadius, ct);

    public static void Apply(GeneralSettings gs)
    {
        var res = Application.Current.Resources;
        var dark = gs.Theme switch { ThemeChoice.Dark => true, ThemeChoice.Light => false, _ => !SystemUsesLightTheme() };
        if (_dark != dark)
        {
            _dark = dark;
            var uri = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{(dark ? "Dark" : "Light")}.xaml");
            var dict = new ResourceDictionary { Source = uri };
            if (res.MergedDictionaries.Count > 0 && res.MergedDictionaries[0].Source?.OriginalString.Contains("Theme.") == true)
                res.MergedDictionaries[0] = dict;
            else
                res.MergedDictionaries.Insert(0, dict);
        }

        var palette = GetPalette(gs.VisualPreset, dark);
        var hasPanelBg = !string.IsNullOrWhiteSpace(gs.BackgroundImagePath)
            && gs.BackgroundScope is BackgroundScope.PillAndPanel or BackgroundScope.PanelOnly
            && System.IO.File.Exists(gs.BackgroundImagePath);

        var surfaceCol = ParseColor(palette.Surface);
        var raisedCol = ParseColor(palette.SurfaceRaised);
        var cardCol = ParseColor(palette.Card);
        var cardHoverCol = ParseColor(palette.CardHover);
        var controlCol = ParseColor(palette.Control);
        var controlHoverCol = ParseColor(palette.ControlHover);
        var controlPressedCol = ParseColor(palette.ControlPressed);
        var textPrimaryCol = ParseColor(palette.TextPrimary);
        var textSecondaryCol = ParseColor(palette.TextSecondary);
        var textTertiaryCol = ParseColor(palette.TextTertiary);

        res["SurfaceBrush"] = Frozen(surfaceCol);
        res["SurfaceRaisedBrush"] = Frozen(hasPanelBg ? WithMinAlpha(raisedCol, 0xEA) : raisedCol);
        SetBrush(res, "WindowBrush", palette.Window);
        res["CardBrush"] = Frozen(hasPanelBg ? WithMinAlpha(cardCol, 0xDF) : cardCol);
        res["CardHoverBrush"] = Frozen(hasPanelBg ? WithMinAlpha(cardHoverCol, 0xEA) : cardHoverCol);
        SetBrush(res, "StrokeBrush", palette.Stroke);
        SetBrush(res, "StrokeStrongBrush", palette.StrokeStrong);
        SetBrush(res, "SpecularRimBrush", palette.SpecularRim);
        res["ControlBrush"] = Frozen(hasPanelBg ? WithAlpha(CompositeOver(controlCol, raisedCol), 0xE0) : controlCol);
        res["ControlHoverBrush"] = Frozen(hasPanelBg ? WithAlpha(CompositeOver(controlHoverCol, raisedCol), 0xEB) : controlHoverCol);
        res["ControlPressedBrush"] = Frozen(hasPanelBg ? WithAlpha(CompositeOver(controlPressedCol, raisedCol), 0xF0) : controlPressedCol);
        res["TextPrimaryBrush"] = Frozen(textPrimaryCol);
        res["TextSecondaryBrush"] = Frozen(hasPanelBg ? Blend(textSecondaryCol, textPrimaryCol, 0.45) : textSecondaryCol);
        res["TextTertiaryBrush"] = Frozen(hasPanelBg ? Blend(textTertiaryCol, textPrimaryCol, 0.50) : textTertiaryCol);
        res["PillSecondaryBrush"] = Frozen(Color.FromArgb(0xD4, textPrimaryCol.R, textPrimaryCol.G, textPrimaryCol.B));
        SetBrush(res, "DangerBrush", palette.Danger);
        SetBrush(res, "SuccessBrush", palette.Success);
        SetBrush(res, "WarningBrush", palette.Warning);
        SetBrush(res, "ScrollThumbBrush", palette.ScrollThumb);

        Color accent;
        if (gs.VisualPreset == VisualPreset.MonochromeInk)
        {
            accent = dark ? Color.FromRgb(0xF4, 0xF4, 0xF7) : Color.FromRgb(0x13, 0x13, 0x16);
        }
        else if (gs.AdaptiveAlbumAccent && _albumAccent is { } albumCol)
        {
            accent = EnsureReadableAccent(albumCol, dark, minSaturation: 0.48);
        }
        else if (gs.UseWindowsAccent && TryGetWindowsAccent(out var winCol))
        {
            accent = EnsureReadableAccent(winCol, dark);
        }
        else
        {
            accent = TryParseHex(gs.AccentColor, out var parsed)
                ? parsed
                : Color.FromRgb(0x5B, 0x9D, 0xFF);
        }

        _currentAccentHex = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
        res["AccentBrush"] = Frozen(accent);
        res["AccentHoverBrush"] = Frozen(Blend(accent, dark ? Colors.White : Colors.Black, gs.VisualPreset == VisualPreset.MonochromeInk ? 0.12 : 0.18));
        res["AccentSoftBrush"] = Frozen(Color.FromArgb(gs.VisualPreset == VisualPreset.MonochromeInk ? (byte)0x24 : (byte)0x38, accent.R, accent.G, accent.B));

        var onAccent = ContrastRatio(accent, Color.FromRgb(0x0B, 0x0B, 0x0D)) >= ContrastRatio(accent, Colors.White)
            ? Color.FromRgb(0x0B, 0x0B, 0x0D)
            : Colors.White;
        res["OnAccentBrush"] = Frozen(onAccent);
        res["ToggleKnobOnBrush"] = Frozen(dark ? onAccent : Colors.White);
    }

    static PresetPalette GetPalette(VisualPreset preset, bool dark) => (preset, dark) switch
    {
        (VisualPreset.Obsidian, true) => new(
            "#0B0B0D", "#141418", "#101014", "#17171C", "#1E1E24",
            "#18FFFFFF", "#33FFFFFF", "#14FFFFFF",
            "#14FFFFFF", "#22FFFFFF", "#2EFFFFFF",
            "#F4F4F7", "#A1A1AD", "#6F6F7B",
            "#FF6B6B", "#4CD98C", "#FFB74D", "#40FFFFFF"),
        (VisualPreset.Obsidian, false) => new(
            "#F7F7FA", "#EDEDF2", "#F2F2F6", "#FFFFFF", "#F0F0F5",
            "#14000000", "#29000000", "#00FFFFFF",
            "#0D000000", "#17000000", "#22000000",
            "#131316", "#5B5B67", "#8D8D99",
            "#D93B3B", "#1E9E5A", "#C77700", "#40000000"),

        (VisualPreset.FrostedGlass, true) => new(
            "#E6101216", "#EB181B21", "#E6121419", "#CC1B1E26", "#D9232731",
            "#24FFFFFF", "#40FFFFFF", "#3DFFFFFF",
            "#18FFFFFF", "#26FFFFFF", "#34FFFFFF",
            "#F5F7FA", "#AEB5C2", "#7C8494",
            "#FF6B6B", "#4CD98C", "#FFB74D", "#4DFFFFFF"),
        (VisualPreset.FrostedGlass, false) => new(
            "#EBFAFAFC", "#F0EFF2F7", "#EBF3F5F9", "#D9FFFFFF", "#E8F1F4F9",
            "#18000000", "#30000000", "#B3FFFFFF",
            "#0E000000", "#18000000", "#24000000",
            "#111318", "#555B68", "#838A99",
            "#D93B3B", "#1E9E5A", "#C77700", "#40000000"),

        (VisualPreset.LinearSlate, true) => new(
            "#0F1115", "#161920", "#12151B", "#1A1E26", "#212630",
            "#1AFFFFFF", "#36FFFFFF", "#12FFFFFF",
            "#14FFFFFF", "#20FFFFFF", "#2CFFFFFF",
            "#EFF2F6", "#9AA3B2", "#6A7384",
            "#F87171", "#34D399", "#FBBF24", "#3DFFFFFF"),
        (VisualPreset.LinearSlate, false) => new(
            "#F4F6F9", "#EAEFF5", "#EFF3F8", "#FFFFFF", "#EDF1F7",
            "#140F172A", "#280F172A", "#00FFFFFF",
            "#0C0F172A", "#150F172A", "#1F0F172A",
            "#0F172A", "#475569", "#7B8798",
            "#DC2626", "#059669", "#D97706", "#380F172A"),

        (VisualPreset.WarmPaper, true) => new(
            "#141210", "#1C1A16", "#171512", "#211E1A", "#292520",
            "#18F5EFE6", "#30F5EFE6", "#10F5EFE6",
            "#14F5EFE6", "#20F5EFE6", "#2CF5EFE6",
            "#F5EFE6", "#B5ACA0", "#827A70",
            "#F87171", "#4ADE80", "#FBBF24", "#3DF5EFE6"),
        (VisualPreset.WarmPaper, false) => new(
            "#F6F2EA", "#ECE6DA", "#F2EDE3", "#FCF9F2", "#EFE9DC",
            "#16221B12", "#2A221B12", "#00FFFFFF",
            "#0D221B12", "#16221B12", "#20221B12",
            "#1F1B16", "#5E574C", "#8E8577",
            "#C93B3B", "#1D8A4E", "#B86B00", "#38221B12"),

        (VisualPreset.FluentMica, true) => new(
            "#1C1D22", "#24252B", "#202127", "#2A2B32", "#32343C",
            "#16FFFFFF", "#2EFFFFFF", "#18FFFFFF",
            "#14FFFFFF", "#20FFFFFF", "#2CFFFFFF",
            "#F4F4F6", "#B0B2BC", "#7D808D",
            "#FF6E6E", "#4CD98C", "#FFB74D", "#40FFFFFF"),
        (VisualPreset.FluentMica, false) => new(
            "#F3F3F5", "#EAEAEF", "#EFEFF2", "#FBFBFD", "#ECECF1",
            "#12000000", "#26000000", "#80FFFFFF",
            "#0C000000", "#16000000", "#20000000",
            "#18181B", "#5A5A64", "#8A8A96",
            "#D13438", "#107C10", "#CA5010", "#38000000"),

        (VisualPreset.MonochromeInk, true) => new(
            "#09090A", "#121214", "#0C0C0E", "#151518", "#1C1C20",
            "#1AFFFFFF", "#38FFFFFF", "#00FFFFFF",
            "#14FFFFFF", "#22FFFFFF", "#30FFFFFF",
            "#F5F5F7", "#A0A0A8", "#6C6C74",
            "#E55353", "#4EC983", "#E0A84B", "#40FFFFFF"),
        (VisualPreset.MonochromeInk, false) => new(
            "#F5F5F5", "#EBEBEB", "#F0F0F0", "#FFFFFF", "#EDEDED",
            "#16000000", "#30000000", "#00FFFFFF",
            "#0D000000", "#17000000", "#22000000",
            "#111113", "#56565C", "#888890",
            "#C83232", "#1C8C50", "#B56E00", "#40000000"),

        _ => GetPalette(VisualPreset.Obsidian, dark)
    };

    static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static void SetBrush(ResourceDictionary res, string key, string hex) => res[key] = Frozen(ParseColor(hex));
    static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
    static Color WithMinAlpha(Color c, byte minAlpha) => Color.FromArgb(Math.Max(minAlpha, c.A), c.R, c.G, c.B);
    static Color CompositeOver(Color fg, Color bg)
    {
        double a = fg.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Clamp(bg.R + (fg.R - bg.R) * a, 0, 255),
            (byte)Math.Clamp(bg.G + (fg.G - bg.G) * a, 0, 255),
            (byte)Math.Clamp(bg.B + (fg.B - bg.B) * a, 0, 255));
    }

    public static bool TryParseHex(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length is not (4 or 7)) return false;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(s);
            return true;
        }
        catch { return false; }
    }

    static bool TryGetWindowsAccent(out Color color)
    {
        color = default;
        try
        {
            using var dwm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwm?.GetValue("AccentColor") is int abgr)
            {
                var r = (byte)(abgr & 0xFF);
                var g = (byte)((abgr >> 8) & 0xFF);
                var b = (byte)((abgr >> 16) & 0xFF);
                color = Color.FromRgb(r, g, b);
                return true;
            }
            var glass = SystemParameters.WindowGlassColor;
            if (glass.A > 0)
            {
                color = Color.FromRgb(glass.R, glass.G, glass.B);
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Extracts a vivid, contrast-safe accent color from album artwork using HSV hue bucketing; returns null for monochrome/gray artwork.</summary>
    public static Color? ExtractAlbumAccent(BitmapSource? artwork)
    {
        if (artwork is null || artwork.PixelWidth <= 0 || artwork.PixelHeight <= 0) return null;
        try
        {
            const int target = 32;
            var scale = new TransformedBitmap(artwork, new ScaleTransform(
                (double)target / artwork.PixelWidth,
                (double)target / artwork.PixelHeight));
            var bgra = new FormatConvertedBitmap(scale, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var pixels = new byte[w * h * 4];
            bgra.CopyPixels(pixels, w * 4, 0);

            const int bucketCount = 18; // 20 degrees per hue bucket
            var bucketW = new double[bucketCount];
            var bucketR = new double[bucketCount];
            var bucketG = new double[bucketCount];
            var bucketB = new double[bucketCount];
            int opaqueCount = 0, vividCount = 0;

            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                if (a < 128) continue;
                opaqueCount++;
                var (hue, sat, val) = RgbToHsv(r, g, b);
                if (sat < 0.25 || val < 0.22 || (val > 0.94 && sat < 0.20)) continue;
                vividCount++;

                int bucket = Math.Clamp((int)(hue / (360.0 / bucketCount)), 0, bucketCount - 1);
                double wgt = sat * sat * (0.4 + 0.6 * val);
                bucketW[bucket] += wgt;
                bucketR[bucket] += r * wgt;
                bucketG[bucket] += g * wgt;
                bucketB[bucket] += b * wgt;
            }

            if (opaqueCount == 0 || vividCount < 12 || (double)vividCount / opaqueCount < 0.02)
                return null;

            int best = 0;
            for (int i = 1; i < bucketCount; i++)
                if (bucketW[i] > bucketW[best]) best = i;
            if (bucketW[best] <= 0.01) return null;

            int prev = (best - 1 + bucketCount) % bucketCount;
            int next = (best + 1) % bucketCount;
            double totalW = bucketW[best], sumR = bucketR[best], sumG = bucketG[best], sumB = bucketB[best];
            if (bucketW[prev] >= bucketW[best] * 0.35) { totalW += bucketW[prev]; sumR += bucketR[prev]; sumG += bucketG[prev]; sumB += bucketB[prev]; }
            if (bucketW[next] >= bucketW[best] * 0.35) { totalW += bucketW[next]; sumR += bucketR[next]; sumG += bucketG[next]; sumB += bucketB[next]; }

            byte avgR = (byte)Math.Clamp(sumR / totalW, 0, 255);
            byte avgG = (byte)Math.Clamp(sumG / totalW, 0, 255);
            byte avgB = (byte)Math.Clamp(sumB / totalW, 0, 255);
            var (fh, fs, fv) = RgbToHsv(avgR, avgG, avgB);
            fs = Math.Clamp(fs, 0.48, 0.78);
            fv = Math.Clamp(fv, 0.55, 0.90);
            return HsvToRgb(fh, fs, fv);
        }
        catch { return null; }
    }

    static Color EnsureReadableAccent(Color c, bool dark, double minSaturation = 0)
    {
        var bg = dark ? Color.FromRgb(0x14, 0x14, 0x18) : Color.FromRgb(0xF7, 0xF7, 0xFA);
        var (h, s, v) = RgbToHsv(c.R, c.G, c.B);
        if (minSaturation > 0) s = Math.Max(s, minSaturation);
        var current = HsvToRgb(h, s, v);
        for (int i = 0; i < 16 && !MeetsAccentContrast(current, bg); i++)
        {
            if (dark)
            {
                if (v < 0.96) v = Math.Min(1.0, v + 0.05);
                else s = Math.Max(minSaturation, s - 0.05);
            }
            else
            {
                if (v > 0.34) v = Math.Max(0.28, v - 0.05);
                else s = Math.Max(minSaturation, s - 0.05);
            }
            current = HsvToRgb(h, s, v);
        }
        if (!MeetsAccentContrast(current, bg))
        {
            var target = dark ? Colors.White : Colors.Black;
            for (int i = 0; i < 8 && !MeetsAccentContrast(current, bg); i++)
                current = Blend(current, target, 0.15);
        }
        return current;
    }

    static bool MeetsAccentContrast(Color accent, Color bg) =>
        ContrastRatio(accent, bg) >= 4.5
        && Math.Max(ContrastRatio(accent, Color.FromRgb(0x0B, 0x0B, 0x0D)), ContrastRatio(accent, Colors.White)) >= 4.5;

    static (double H, double S, double V) RgbToHsv(byte r, byte g, byte b)
    {
        double rd = r / 255.0, gd = g / 255.0, bd = b / 255.0;
        double max = Math.Max(rd, Math.Max(gd, bd));
        double min = Math.Min(rd, Math.Min(gd, bd));
        double delta = max - min;
        double h = 0;
        if (delta > 1e-6)
        {
            if (max == rd) h = 60.0 * (((gd - bd) / delta) % 6.0);
            else if (max == gd) h = 60.0 * ((bd - rd) / delta + 2.0);
            else h = 60.0 * ((rd - gd) / delta + 4.0);
            if (h < 0) h += 360.0;
        }
        double s = max <= 1e-6 ? 0 : delta / max;
        return (h, s, max);
    }

    static Color HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        double c = v * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = v - c;
        var (r1, g1, b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255));
    }

    public static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var (hi, lo) = la >= lb ? (la, lb) : (lb, la);
        return (hi + 0.05) / (lo + 0.05);
    }

    static double RelativeLuminance(Color c)
    {
        static double Lin(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    static bool SystemUsesLightTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }
}
