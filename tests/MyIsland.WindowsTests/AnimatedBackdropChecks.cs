using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Shell;
using MyIsland.Shell.Settings;
using MyIsland.Theme;
using MyIsland.Theme.BackdropMedia;

static class AnimatedBackdropChecks
{
    public static void Run()
    {
        CheckPlaybackPolicy();
        CheckCropAndSizing();
        CheckSetupCodeAndTheme();
        CheckSkiaAnimatedGifDecoder();
        CheckMfGracefulFailure();
        CheckAnimatedBackdropControllerOffscreen();
        CheckSettingsUi();
    }

    static void Require(bool condition, string msg = "assertion failed")
    {
        if (!condition) throw new InvalidOperationException(msg);
    }

    static void CheckPlaybackPolicy()
    {
        BackdropPlaybackInput Base() => new(
            HasMedia: true,
            IsAnimated: true,
            IsExpanded: false,
            IsGameBar: false,
            Scope: BackgroundScope.PillAndPanel,
            AnimateInPill: false,
            MotionEnabled: true,
            IsSessionLocked: false,
            IsSuspended: false,
            IsBatterySaver: false,
            IsOffscreen: false);

        // Default collapsed pill -> completely stopped (0 FPS, 0 timer, 0 decode).
        var d = BackdropPlaybackPolicy.Decide(Base());
        Require(!d.ShouldPlay && d.IsVisibleInCurrentMode && d.MaxFps == 0, "collapsed default must pause");

        // Collapsed pill + opt-in + PillOnly/PillAndPanel -> 15-18 FPS.
        foreach (var sc in new[] { BackgroundScope.PillOnly, BackgroundScope.PillAndPanel })
        {
            d = BackdropPlaybackPolicy.Decide(Base() with { AnimateInPill = true, Scope = sc });
            Require(d.ShouldPlay && d.IsVisibleInCurrentMode && d.MaxFps is >= 15 and <= 18, $"collapsed opt-in failed for {sc}");
        }

        // Collapsed pill + opt-in + PanelOnly -> hidden and paused.
        d = BackdropPlaybackPolicy.Decide(Base() with { AnimateInPill = true, Scope = BackgroundScope.PanelOnly });
        Require(!d.ShouldPlay && !d.IsVisibleInCurrentMode, "PanelOnly must not play in collapsed pill");

        // Expanded panel -> 24 FPS for PanelOnly and PillAndPanel, hidden for PillOnly.
        foreach (var sc in new[] { BackgroundScope.PanelOnly, BackgroundScope.PillAndPanel })
        {
            d = BackdropPlaybackPolicy.Decide(Base() with { IsExpanded = true, Scope = sc });
            Require(d.ShouldPlay && d.IsVisibleInCurrentMode && d.MaxFps == 24, $"expanded failed for {sc}");
        }
        d = BackdropPlaybackPolicy.Decide(Base() with { IsExpanded = true, Scope = BackgroundScope.PillOnly });
        Require(!d.ShouldPlay && !d.IsVisibleInCurrentMode, "PillOnly must not play in expanded panel");

        // Hard pauses override BOTH Expanded and AnimateInPill.
        foreach (var expanded in new[] { false, true })
        {
            var active = Base() with { IsExpanded = expanded, AnimateInPill = true };
            Require(!BackdropPlaybackPolicy.Decide(active with { IsGameBar = true }).ShouldPlay, "game mode must pause");
            Require(!BackdropPlaybackPolicy.Decide(active with { MotionEnabled = false }).ShouldPlay, "reduce motion must pause");
            Require(!BackdropPlaybackPolicy.Decide(active with { IsSessionLocked = true }).ShouldPlay, "session lock must pause");
            Require(!BackdropPlaybackPolicy.Decide(active with { IsSuspended = true }).ShouldPlay, "suspend must pause");
            Require(!BackdropPlaybackPolicy.Decide(active with { IsBatterySaver = true }).ShouldPlay, "battery saver must pause");
            Require(!BackdropPlaybackPolicy.Decide(active with { IsOffscreen = true }).ShouldPlay, "offscreen must pause");
            Require(!BackdropPlaybackPolicy.Decide(active with { IsAnimated = false }).ShouldPlay, "static media must not animate");
            Require(!BackdropPlaybackPolicy.Decide(active with { HasMedia = false }).ShouldPlay, "missing media must not animate");
        }
    }

    static void CheckCropAndSizing()
    {
        var (w, h) = BackdropMediaProbe.FitWithin(1920, 1080, 720, 380);
        Require(w <= 720 && h <= 380 && w > 0 && h > 0, "FitWithin should cap to 720x380");

        var (sw, sh) = BackdropMediaProbe.FitWithin(400, 200, 720, 380);
        Require(sw == 400 && sh == 200, "FitWithin should not upscale small media");

        // Wide image cropped into narrower box: focalX moves Left between 0 and -(sw-dstW).
        var left = AnimatedBackdropController.ComputeCropRect(1000, 500, 500, 500, focalX: 0, focalY: 50);
        var center = AnimatedBackdropController.ComputeCropRect(1000, 500, 500, 500, focalX: 50, focalY: 50);
        var right = AnimatedBackdropController.ComputeCropRect(1000, 500, 500, 500, focalX: 100, focalY: 50);
        Require(Math.Abs(left.Left) < 0.01f, "focalX=0 should align left edge");
        Require(Math.Abs(center.Left - (-250f)) < 0.01f, "focalX=50 should center horizontally");
        Require(Math.Abs(right.Left - (-500f)) < 0.01f, "focalX=100 should align right edge");
    }

    static void CheckSetupCodeAndTheme()
    {
        var generalSec = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
        Require(!generalSec[0].Shared.Fields.Contains("AnimateBackgroundInPill"), "AnimateBackgroundInPill must remain local");
        Require(!generalSec[0].Shared.Fields.Contains("BackgroundImagePath"), "BackgroundImagePath must remain local");
        Require(generalSec[0].Shared.Fields.Contains("BackgroundScope"), "BackgroundScope stays shared");

        var store = new SettingsStore { ReadOnly = true };
        store.Get<GeneralSettings>("general").BackgroundScope = BackgroundScope.PanelOnly;
        var plan = SetupCode.Read(SetupCode.Export(store, generalSec), new SettingsStore { ReadOnly = true }, generalSec, out var err);
        Require(plan is not null && string.IsNullOrEmpty(err), "PanelOnly setup code export/read failed");
        Require(JsonDocument.Parse(plan!.Files["general"]).RootElement.GetProperty("BackgroundScope").GetString() == "PanelOnly");

        var tmpPng = Path.Combine(Path.GetTempPath(), $"myisland_bg_{Guid.NewGuid():N}.png");
        try
        {
            WriteSolidPng(tmpPng, 0x30, 0x70, 0xD0);
            WpfTestApp.Run(_ =>
            {
                var gs = new GeneralSettings { BackgroundImagePath = tmpPng, BackgroundScope = BackgroundScope.PanelOnly, Theme = ThemeChoice.Dark };
                ThemeManager.Apply(gs);
                var cardBrush = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["CardBrush"];
                Require(cardBrush.Color.A >= 220, "PanelOnly must elevate card contrast alpha");
            });
        }
        finally { try { File.Delete(tmpPng); } catch { } }
    }

    static void CheckSkiaAnimatedGifDecoder()
    {
        var gifPath = Path.Combine(Path.GetTempPath(), $"myisland_anim_{Guid.NewGuid():N}.gif");
        var pngPath = Path.Combine(Path.GetTempPath(), $"myisland_static_{Guid.NewGuid():N}.png");
        try
        {
            // Write a valid 2x2 3-frame animated GIF with delays: 0ms (<20 -> 100ms), 60ms, 10ms (<20 -> 100ms).
            WriteTestAnimatedGif(gifPath);
            WriteSolidPng(pngPath, 0x10, 0x80, 0xF0);

            Require(BackdropMediaProbe.IsSupportedExtension(gifPath));
            Require(BackdropMediaProbe.IsSupportedExtension("clip.mp4"));
            Require(BackdropMediaProbe.IsSupportedExtension("loop.webp"));
            Require(!BackdropMediaProbe.IsSupportedExtension("doc.txt"));

            var probeGif = BackdropMediaProbe.Probe(gifPath);
            Require(probeGif.Ok && probeGif.IsAnimated && probeGif.Width == 2 && probeGif.Height == 2, $"GIF probe failed: {probeGif}");

            var probePng = BackdropMediaProbe.Probe(pngPath);
            Require(probePng.Ok && !probePng.IsAnimated, "PNG probe must be static");

            using var src = SkiaAnimatedBackdropSource.Open(gifPath, 720, 380, out var err);
            Require(src is not null && string.IsNullOrEmpty(err), $"Open GIF failed: {err}");
            Require(src!.IsAnimated, "3-frame GIF must report IsAnimated");

            Require(src.TryDecodeNextFrame(0, out var f0, out var d0) && f0 is not null);
            Require(d0 == 100, $"Expected 0ms GIF delay normalized to 100ms, got {d0}");
            var c0 = f0!.GetPixel(0, 0);

            Require(src.TryDecodeNextFrame(0, out var f1, out var d1) && f1 is not null);
            Require(d1 == 60, $"Expected 60ms GIF delay, got {d1}");
            var c1 = f1!.GetPixel(0, 0);

            Require(src.TryDecodeNextFrame(0, out var f2, out var d2) && f2 is not null);
            Require(d2 == 100, $"Expected 10ms GIF delay normalized to 100ms, got {d2}");
            var c2 = f2!.GetPixel(0, 0);

            // Frames must have distinct colors and loop back to frame 0.
            Require(c0 != c1 && c1 != c2, "GIF frames must decode distinct pixel colors");
            Require(src.TryDecodeNextFrame(0, out var f3, out _) && f3 is not null && f3!.GetPixel(0, 0) == c0, "GIF must loop cleanly to frame 0");
            src.Dispose(); // double-dispose must be safe
        }
        finally
        {
            try { File.Delete(gifPath); } catch { }
            try { File.Delete(pngPath); } catch { }
        }
    }

    static void CheckMfGracefulFailure()
    {
        var badMp4 = Path.Combine(Path.GetTempPath(), $"myisland_bad_{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(badMp4, [0x00, 0x01, 0x02, 0x03, 0xDE, 0xAD, 0xBE, 0xEF]);
            var probe = BackdropMediaProbe.Probe(badMp4);
            Require(!probe.Ok && !string.IsNullOrWhiteSpace(probe.Error), "corrupt MP4 must fail gracefully with error message");

            using var src = MfVideoBackdropSource.Open(badMp4, 720, 380, out var err);
            Require(src is null && !string.IsNullOrWhiteSpace(err), "MfVideoBackdropSource must return null + error on corrupt MP4");
        }
        finally { try { File.Delete(badMp4); } catch { } }
    }

    static void CheckAnimatedBackdropControllerOffscreen()
    {
        var gifPath = Path.Combine(Path.GetTempPath(), $"myisland_ctrl_{Guid.NewGuid():N}.gif");
        try
        {
            WriteTestAnimatedGif(gifPath);
            WpfTestApp.Run(app =>
            {
                using var ctrl = new AnimatedBackdropController(app.Dispatcher);
                var loadTask = ctrl.LoadAsync(gifPath, blurRadius: 4, focalX: 50, focalY: 50, offscreen: true);
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timeout = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                timeout.Tick += (_, _) => { timeout.Stop(); frame.Continue = false; };
                timeout.Start();
                _ = loadTask.ContinueWith(_ => app.Dispatcher.BeginInvoke(() => { timeout.Stop(); frame.Continue = false; }));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Require(loadTask.IsCompleted, "offscreen LoadAsync timed out");
                var loaded = loadTask.GetAwaiter().GetResult();
                Require(loaded && ctrl.IsAnimated && ctrl.TargetBitmap is not null, "offscreen load should decode frame 0");
                Require(ctrl.TargetBitmap!.PixelWidth == 2 && ctrl.TargetBitmap.PixelHeight == 2);

                ctrl.Clear();
                Require(!ctrl.HasMedia && ctrl.TargetBitmap is null);
            });
        }
        finally { try { File.Delete(gifPath); } catch { } }
    }

    static void CheckSettingsUi()
    {
        var gifPath = Path.Combine(Path.GetTempPath(), $"myisland_ui_{Guid.NewGuid():N}.gif");
        try
        {
            WriteTestAnimatedGif(gifPath);
            WpfTestApp.Run(_ =>
            {
                // 1. No background -> animate-in-pill row hidden, 3 scope radios exist.
                var gsEmpty = new GeneralSettings();
                var pageEmpty = AppearanceSection.Create(gsEmpty, new CardLayout(new Registry<CardDescriptor>(), gsEmpty));
                var animRowEmpty = FindById<FrameworkElement>(pageEmpty, "bg-animate-pill-row");
                Require(animRowEmpty is not null && animRowEmpty.Visibility == Visibility.Collapsed, "animate toggle must hide when no background");
                Require(FindById<RadioButton>(pageEmpty, "bg-scope-pill") is not null);
                Require(FindById<RadioButton>(pageEmpty, "bg-scope-panel") is not null);
                Require(FindById<RadioButton>(pageEmpty, "bg-scope-both") is not null);

                // 2. Animated GIF + PillOnly + AnimateBackgroundInPill=false -> animate row visible AND warning hint visible.
                var gsAnim = new GeneralSettings { BackgroundImagePath = gifPath, BackgroundScope = BackgroundScope.PillOnly, AnimateBackgroundInPill = false };
                var pageAnim = AppearanceSection.Create(gsAnim, new CardLayout(new Registry<CardDescriptor>(), gsAnim));
                var animRow = FindById<FrameworkElement>(pageAnim, "bg-animate-pill-row");
                var pillHint = FindById<FrameworkElement>(pageAnim, "bg-pill-only-hint");
                var toggle = FindById<ToggleButton>(pageAnim, "bg-animate-pill-toggle");
                Require(animRow is not null && animRow.Visibility == Visibility.Visible, "animate toggle must show for animated GIF");
                Require(pillHint is not null && pillHint.Visibility == Visibility.Visible, "PillOnly hint must show when animate toggle is off");
                Require(toggle is not null);
                toggle!.IsChecked = true;
                Require(gsAnim.AnimateBackgroundInPill && pillHint!.Visibility == Visibility.Collapsed, "enabling toggle must update setting and hide hint");
            });
        }
        finally { try { File.Delete(gifPath); } catch { } }
    }

    static T? FindById<T>(DependencyObject root, string id) where T : DependencyObject
    {
        if (root is T match && AutomationProperties.GetAutomationId(root) == id) return match;
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep && FindById<T>(dep, id) is { } found) return found;
        }
        return null;
    }

    static void WriteSolidPng(string path, byte b, byte g, byte r)
    {
        var px = new byte[4 * 4 * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 0xFF; }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 16);
        using var fs = File.Create(path);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        enc.Save(fs);
    }

    /// <summary>Writes a minimal valid 2x2 GIF89a with 3 solid-colored frames (red, green, blue) and delays 0cs, 6cs (60ms), 1cs (10ms).</summary>
    static void WriteTestAnimatedGif(string path)
    {
        using var ms = new MemoryStream();
        // Header: GIF89a
        ms.Write("GIF89a"u8);
        // Logical Screen Descriptor: 2x2, GCT flag=1, color res=7, sort=0, GCT size=2 (8 colors)
        ms.Write([2, 0, 2, 0, 0xF2, 0, 0]);
        // Global Color Table: 8 RGB entries (red, green, blue, black, + 4 padding)
        ms.Write([
            255, 0, 0,
            0, 255, 0,
            0, 0, 255,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
        ]);
        // Netscape 2.0 Application Extension (infinite loop)
        ms.Write([0x21, 0xFF, 0x0B]);
        ms.Write("NETSCAPE2.0"u8);
        ms.Write([0x03, 0x01, 0x00, 0x00, 0x00]);

        // Helper to write a 2x2 frame filled with color index (0..7) and delay in centiseconds
        void WriteFrame(byte colorIndex, ushort delayCs)
        {
            // Graphic Control Extension (disposal=1 keep, delay=delayCs)
            ms.Write([0x21, 0xF9, 0x04, 0x04, (byte)(delayCs & 0xFF), (byte)(delayCs >> 8), 0x00, 0x00]);
            // Image Descriptor: left=0, top=0, w=2, h=2, flags=0
            ms.Write([0x2C, 0, 0, 0, 0, 2, 0, 2, 0, 0]);
            // LZW minimum code size = 3 (4-bit codes: CLEAR=8, EOI=9, next=10..12 <= 15 so no width bump)
            ms.WriteByte(3);
            uint bits = 8u
                | ((uint)colorIndex << 4)
                | ((uint)colorIndex << 8)
                | ((uint)colorIndex << 12)
                | ((uint)colorIndex << 16)
                | (9u << 20);
            ms.WriteByte(3); // sub-block length
            ms.WriteByte((byte)(bits & 0xFF));
            ms.WriteByte((byte)((bits >> 8) & 0xFF));
            ms.WriteByte((byte)((bits >> 16) & 0xFF));
            ms.WriteByte(0); // block terminator
        }

        WriteFrame(0, 0);  // Red, 0 ms -> normalized to 100 ms
        WriteFrame(1, 6);  // Green, 60 ms
        WriteFrame(2, 1);  // Blue, 10 ms -> normalized to 100 ms

        ms.WriteByte(0x3B); // GIF Trailer
        File.WriteAllBytes(path, ms.ToArray());
    }
}
