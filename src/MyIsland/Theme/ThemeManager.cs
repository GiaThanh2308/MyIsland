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
        SetBrush(res, "SurfaceBrush", palette.Surface);
        SetBrush(res, "SurfaceRaisedBrush", palette.SurfaceRaised);
        SetBrush(res, "WindowBrush", palette.Window);
        SetBrush(res, "CardBrush", palette.Card);
        SetBrush(res, "CardHoverBrush", palette.CardHover);
        SetBrush(res, "StrokeBrush", palette.Stroke);
        SetBrush(res, "StrokeStrongBrush", palette.StrokeStrong);
        SetBrush(res, "SpecularRimBrush", palette.SpecularRim);
        SetBrush(res, "ControlBrush", palette.Control);
        SetBrush(res, "ControlHoverBrush", palette.ControlHover);
        SetBrush(res, "ControlPressedBrush", palette.ControlPressed);
        SetBrush(res, "TextPrimaryBrush", palette.TextPrimary);
        SetBrush(res, "TextSecondaryBrush", palette.TextSecondary);
        SetBrush(res, "TextTertiaryBrush", palette.TextTertiary);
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
            accent = EnsureReadableAccent(albumCol, dark);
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

    static void SetBrush(ResourceDictionary res, string key, string hex) =>
        res[key] = Frozen((Color)ColorConverter.ConvertFromString(hex));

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

    /// <summary>Extracts a dominant, contrast-safe accent color from album artwork.</summary>
    public static Color? ExtractAlbumAccent(BitmapSource? artwork)
    {
        if (artwork is null || artwork.PixelWidth <= 0 || artwork.PixelHeight <= 0) return null;
        try
        {
            const int target = 24;
            var scale = new TransformedBitmap(artwork, new ScaleTransform(
                (double)target / artwork.PixelWidth,
                (double)target / artwork.PixelHeight));
            var bgra = new FormatConvertedBitmap(scale, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var pixels = new byte[w * h * 4];
            bgra.CopyPixels(pixels, w * 4, 0);

            double rSum = 0, gSum = 0, bSum = 0, weightSum = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                if (a < 128) continue;
                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                var sat = max == 0 ? 0 : (double)(max - min) / max;
                var lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                if (lum < 0.08 || lum > 0.94) continue;
                var wgt = 0.25 + sat * 2.5;
                rSum += r * wgt;
                gSum += g * wgt;
                bSum += b * wgt;
                weightSum += wgt;
            }

            if (weightSum <= 0.01) return null;
            return Color.FromRgb(
                (byte)Math.Clamp(rSum / weightSum, 0, 255),
                (byte)Math.Clamp(gSum / weightSum, 0, 255),
                (byte)Math.Clamp(bSum / weightSum, 0, 255));
        }
        catch { return null; }
    }

    static Color EnsureReadableAccent(Color c, bool dark)
    {
        var bg = dark ? Color.FromRgb(0x14, 0x14, 0x18) : Color.FromRgb(0xF7, 0xF7, 0xFA);
        var target = dark ? Colors.White : Colors.Black;
        var current = c;
        for (int i = 0; i < 8 && ContrastRatio(current, bg) < 4.5; i++)
            current = Blend(current, target, 0.2);
        return current;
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
