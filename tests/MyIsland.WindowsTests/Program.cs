using System.Net.Http;
using System.Text.Json;
using System.Windows;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Media;
using MyIsland.Modules.Notifications;
using MyIsland.Modules.Stats;
using MyIsland.Shell;
using MyIsland.Shell.Onboarding;
using MyIsland.Shell.Settings;

var tests = new List<(string Name, Action Run)>
{
    ("Consumer CLI contracts, synthetic quota/transcripts, bounded pipes and WPF-free clients", ConsumerChecks.Run),
    ("AntigravityQuotaProvider: process/daemon parsing, GetUserStatus proto3 fallback, and local cache roundtrip", AntigravityQuotaChecks.Run),
    ("Drop screen targets: File tray tiles, and the reasons a tile is off", DropChecks.Run),
    ("Small and Medium bodies fit live, empty, loading and error states", CardRenderingChecks.Run),
    ("Lyrics parsing, cache lookup, eligibility rules and chat notification matching", LyricsAndChatChecks.Run),
    ("Phase 5: PhoneShare settings, LAN adapters, Job Object cleanup, TransferGlance priority and Dark/Light views", PhoneShareChecks.Run),
    ("Phase 7: 6 Visual Presets, HEX/Album accent, pre-baked Glass blur, 6 Music Visualizer styles & PhoneShare mobile UI", () =>
    {
        Require(MyIsland.Theme.ThemeManager.TryParseHex("#10B981", out var hexCol) && hexCol.R == 0x10 && hexCol.G == 0xB9 && hexCol.B == 0x81);
        Require(!MyIsland.Theme.ThemeManager.TryParseHex("not-hex", out _));

        // 1. All 6 Visual Presets in Dark & Light modes
        WpfTestApp.Run(app =>
        {
            var gs = new GeneralSettings();
            foreach (var preset in Enum.GetValues<VisualPreset>())
            {
                foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
                {
                    gs.VisualPreset = preset;
                    gs.Theme = theme;
                    MyIsland.Theme.ThemeManager.Apply(gs);
                    Require(Application.Current.Resources["SurfaceBrush"] is System.Windows.Media.SolidColorBrush);
                    Require(Application.Current.Resources["SpecularRimBrush"] is System.Windows.Media.SolidColorBrush);
                    Require(Application.Current.Resources["AccentBrush"] is System.Windows.Media.SolidColorBrush);
                    Require(Application.Current.Resources["OnAccentBrush"] is System.Windows.Media.SolidColorBrush);
                }
            }

            // 2. All 6 Music Visualizer styles + 3 color modes
            var ms = new MediaState(new MediaModule()) { HasSession = true, IsPlaying = true, Title = "Test" };
            foreach (var style in Enum.GetValues<MusicVisualizerStyle>())
            {
                gs.VisualizerStyle = style;
                foreach (var cm in Enum.GetValues<VisualizerColorMode>())
                {
                    gs.VisualizerColorMode = cm;
                    var vis = MusicVisualizer.Create(ms, gs);
                    var preview = MusicVisualizer.CreatePreview(gs);
                    Require(vis is not null && preview is not null);
                }
            }
        });

        // 3. Album accent extraction (HSV filter + no gray/mud) + pre-baked frozen BackgroundBlur + elevated opaque cards over PillAndPanel bg
        var px = new byte[16 * 16 * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 0xE0; px[i + 1] = 0x70; px[i + 2] = 0x20; px[i + 3] = 0xFF; }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 16 * 4);
        bmp.Freeze();
        var albumAccent = MyIsland.Theme.ThemeManager.ExtractAlbumAccent(bmp);
        Require(albumAccent is { } ac && Math.Max(ac.R, Math.Max(ac.G, ac.B)) > 0);
        var acMax = Math.Max(albumAccent!.Value.R, Math.Max(albumAccent.Value.G, albumAccent.Value.B));
        var acMin = Math.Min(albumAccent.Value.R, Math.Min(albumAccent.Value.G, albumAccent.Value.B));
        Require(acMax > 0 && (double)(acMax - acMin) / acMax >= 0.48);

        // Monochrome / gray / muddy beige artwork must return null so user's chosen accent is preserved
        var grayPx = new byte[16 * 16 * 4];
        for (int i = 0; i < grayPx.Length; i += 4) { grayPx[i] = 0x8A; grayPx[i + 1] = 0x90; grayPx[i + 2] = 0x96; grayPx[i + 3] = 0xFF; }
        var grayBmp = System.Windows.Media.Imaging.BitmapSource.Create(16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, grayPx, 16 * 4);
        grayBmp.Freeze();
        Require(MyIsland.Theme.ThemeManager.ExtractAlbumAccent(grayBmp) is null);

        var tmpImg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"myisland_p7_{Guid.NewGuid():N}.png");
        try
        {
            using (var fs = System.IO.File.Create(tmpImg))
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                enc.Save(fs);
            }
            var bakedZero = MyIsland.Theme.BackgroundBlur.BakeAsync(tmpImg, 0).GetAwaiter().GetResult();
            Require(bakedZero is not null && bakedZero.IsFrozen);
            var baked = MyIsland.Theme.BackgroundBlur.BakeAsync(tmpImg, 12).GetAwaiter().GetResult();
            Require(baked is not null && baked.IsFrozen);

            WpfTestApp.Run(app =>
            {
                var bgGs = new GeneralSettings { BackgroundImagePath = tmpImg, BackgroundScope = BackgroundScope.PillAndPanel, Theme = ThemeChoice.Dark };
                Require(bgGs.BackgroundBlur == 0);
                MyIsland.Theme.ThemeManager.Apply(bgGs);
                var cardBrush = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["CardBrush"];
                var raisedBrush = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["SurfaceRaisedBrush"];
                var ctrlBrush = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["ControlBrush"];
                var pillSecBrush = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["PillSecondaryBrush"];
                Require(cardBrush.Color.A >= 214);   // >= 84% alpha
                Require(raisedBrush.Color.A >= 224); // >= 88% alpha
                Require(ctrlBrush.Color.A >= 214);   // >= 84% alpha
                Require(pillSecBrush.Color.A >= 204); // >= 80% alpha
            });
        }
        finally { try { System.IO.File.Delete(tmpImg); } catch { } }

        // 4. PhoneSharePage Native Mobile Utility (offline, synced accent, 6-box PIN, 100dvh, safe-area)
        var pinHtml = MyIsland.Modules.FileTray.PhoneSharePage.PinGateHtml("TEST-PC", false, "#10B981");
        Require(pinHtml.Contains("#10B981") && pinHtml.Contains("100dvh") && pinHtml.Contains("safe-area-inset") && pinHtml.Contains("@media (hover:hover)"));
        Require(pinHtml.Split("class=\"pin-box\"").Length - 1 == 6);
        Require(!pinHtml.Contains("https://") && !pinHtml.Contains("http://"));

        var mainHtml = MyIsland.Modules.FileTray.PhoneSharePage.MainHtml("#10B981");
        Require(mainHtml.Contains("#10B981") && mainHtml.Contains("100dvh") && mainHtml.Contains("tabular-nums"));
        Require(!mainHtml.Contains("https://") && !mainHtml.Contains("http://"));
    }),
    ("Dot 3B: MediaTab Lyrics layouts, Home 1-screen default & PillAndPanel card opacity >= 86%", () =>
    {
        WpfTestApp.Run(app =>
        {
            var tmpBg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"myisland_3b_{Guid.NewGuid():N}.png");
            try
            {
                var px = new byte[8 * 8 * 4];
                for (int i = 0; i < px.Length; i += 4) { px[i] = 0xD0; px[i + 1] = 0x60; px[i + 2] = 0x30; px[i + 3] = 0xFF; }
                var bmp = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 8 * 4);
                using (var fs = System.IO.File.Create(tmpBg))
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    enc.Save(fs);
                }

                foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
                {
                    var gs = new GeneralSettings { BackgroundImagePath = tmpBg, BackgroundScope = BackgroundScope.PillAndPanel, Theme = theme };
                    MyIsland.Theme.ThemeManager.Apply(gs);
                    var cardBrush = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["CardBrush"];
                    Require(cardBrush.Color.A >= 220); // >= 86%
                }

                // MediaTab toggles cleanly between DefaultLayout and LyricsLayout
                var ms = new MediaState(new MediaModule())
                {
                    HasSession = true,
                    IsAvailable = true,
                    IsReady = true,
                    IsPlaying = true,
                    HasSyncedLyrics = true,
                    Title = "Song Title",
                    Artist = "Artist",
                };
                var mediaTab = new MediaTab(ms, null!);
                mediaTab.Measure(new Size(712, 380));
                mediaTab.Arrange(new Rect(0, 0, 712, 380));
                mediaTab.UpdateLayout();

                var defLayout = (FrameworkElement)mediaTab.FindName("DefaultLayout")!;
                var lyrLayout = (FrameworkElement)mediaTab.FindName("LyricsLayout")!;
                Require(defLayout.Visibility == Visibility.Visible && lyrLayout.Visibility != Visibility.Visible);

                ms.IsFullLyricsOpen = true;
                mediaTab.UpdateLayout();
                Require(lyrLayout.Visibility == Visibility.Visible && defLayout.Visibility != Visibility.Visible);

                // HomeView compact 1-screen row height fits 2 rows inside TabHost height (392 DIPs)
                Require(HomeView.RowHeight <= 176);
                Require(HomeView.RowHeight * 2 + 12 + 6 <= 392);
            }
            finally { try { System.IO.File.Delete(tmpBg); } catch { } }
        });
    }),
    ("Home sizes preserve defaults, reject unsupported choices and survive reload", () =>
    {
        var cards = new Registry<CardDescriptor>();
        cards.Register(new("small", "Small only", 1, () => null!));
        cards.Register(new("wide", "Resizable", 2, () => null!, DefaultSize: CardSize.Medium));
        var gs = new GeneralSettings { CardSizes = new() { ["disabled"] = "Small", ["future"] = "Large" } };
        var layout = new CardLayout(cards, gs);
        var changes = 0;
        layout.Changed += () => changes++;
        Require(layout.SizeOf("wide") == CardSize.Medium && layout.SizeOf("small") == CardSize.Small);
        layout.SetSize("small", CardSize.Medium);
        layout.SetSize("wide", (CardSize)99);
        layout.SetSize("missing", CardSize.Small);
        Require(changes == 0);
        layout.SetSize("wide", CardSize.Small);
        layout.SetVisible("wide", false);
        var loaded = JsonSerializer.Deserialize<GeneralSettings>(JsonSerializer.Serialize(gs, SettingsStore.Json), SettingsStore.Json)!;
        var restored = new CardLayout(cards, loaded);
        Require(restored.SizeOf("wide") == CardSize.Small && !restored.IsVisible("wide"));
        Require(loaded.CardSizes["disabled"] == "Small" && loaded.CardSizes["future"] == "Large");
        cards.Register(new("disabled", "Enabled again", 3, () => null!, DefaultSize: CardSize.Medium));
        Require(restored.SizeOf("disabled") == CardSize.Small);
        restored.SetVisible("wide", true);
        restored.SetSize("wide", CardSize.Medium);
        Require(restored.SizeOf("wide") == CardSize.Medium);
        loaded.CardSizes["wide"] = "Large";
        loaded.CardSizes["small"] = "Medium";
        Require(restored.SizeOf("wide") == CardSize.Medium && restored.SizeOf("small") == CardSize.Small);
        Require(cards.Items.All(c => c.SupportedSizes.Contains(CardSize.Small)));
        Require(SetupCode.ShellSections.Single(s => s.Id == "general").Shared.Fields.Contains("CardSizes"));
    }),
    ("Open on travels in setup codes by its enum name, as Mac codes write it", OpenOnSetupCode),
    ("notification manual mute persists locally outside setup codes", () =>
    {
        Require(!new NotificationLocalSettings().Muted);
        var local = JsonSerializer.Deserialize<NotificationLocalSettings>(JsonSerializer.Serialize(new NotificationLocalSettings { Muted = true }, SettingsStore.Json), SettingsStore.Json)!;
        Require(local.Muted);
        Require(!SetupCode.All(ModuleList.All).Any(s => s.Id == "notifications.local"));
        Require(!ModuleList.All.Single(m => m.Id == "notifications").Shared!.Fields.Contains("Muted"));
    }),
    ("presentation round trip keeps unknown ids and Home recovery", () =>
    {
        var p = new WindowsPresentationSettings();
        p.SetTab("media", false);
        p.SetTab("home", false);
        p.SetSegments(["media.pill", "future.pill"], false);
        var loaded = JsonSerializer.Deserialize<WindowsPresentationSettings>(JsonSerializer.Serialize(p, SettingsStore.Json), SettingsStore.Json)!;
        Require(!loaded.TabVisible("media") && loaded.TabVisible("home") && loaded.TabVisible("future"));
        Require(!loaded.SegmentVisible("future.pill"));
        loaded.SetTab("media", true);
        Require(loaded.TabVisible("media"));
        Require(!SetupCode.All(ModuleList.All).Any(s => s.Id == "windows-presentation"));
    }),
    ("hidden and disabled cards retain saved positions", () =>
    {
        var cards = new Registry<CardDescriptor>();
        var gs = new GeneralSettings { CardOrder = ["disabled", "b", "a"] };
        cards.Register(new("a", "A", 1, () => null!));
        cards.Register(new("b", "B", 2, () => null!));
        var layout = new CardLayout(cards, gs);
        layout.SetVisible("b", false);
        Require(layout.Visible.Select(c => c.Id).SequenceEqual(["a"]));
        layout.Move("a", "b");
        Require(gs.CardOrder.SequenceEqual(["disabled", "a", "b"]));
        cards.Register(new("disabled", "Disabled", 0, () => null!));
        layout.SetVisible("b", true);
        Require(layout.Visible.Select(c => c.Id).SequenceEqual(["disabled", "a", "b"]));
    }),
    ("welcome feature switch writes the existing restart contract", () =>
    {
        var gs = new GeneralSettings();
        var c = new TourChoices(TourMode.FirstRun, gs, ModuleList.All.Select(m => m.Id));
        c.SetOn("weather", false);
        c.Apply(gs, TourEnd.Skipped);
        Require(gs.DisabledModules.Contains("weather"));
        Require(ModuleList.All.Single(m => m.Id == "weather").Create is not null);
        Require(ModuleList.TourGroups.Count(g => g.Ids.Contains("weather")) == 1);
    }),
    ("IslandStyle default, setup code round-trip, and Dynamic Island 3-state transitions", IslandStyleAndDynamicIslandChecks),
    ("Dot 3A: Loc EN/VI catalog, zero em-dash, and live culture switch", LocChecks),
    ("Dot 3A: UiScale frame bounds & screen clamp across 0.85, 1.00, 1.20", UiScaleChecks),
    ("Per-state pill widths: defaults, setup code round-trip, clamping, live resize & Settings controls", PerStatePillWidthChecks),
    ("Default tab order places Home first and includes Media", TabOrderChecks),
    ("Animated Backdrop: playback policy, Skia GIF streaming decoder, MF error handling & Settings UI", AnimatedBackdropChecks.Run),
    ("Game mode: lyrics strip below bar, settings toggle, setup code, and real-time FPS sampler/segment", GameModeLyricsAndFpsChecks.Run),
    ("Remote Companion: WPF-free core, PathGuard, Range/ETag, resumable upload, QR pairing, revoke, rate limit & WS v1", RemoteCompanionChecks.Run),
};
var failures = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + ex); }
}
return failures == 0 ? 0 : 1;

static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }

static void OpenOnSetupCode()
{
    var general = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
    Require(new GeneralSettings().OpenOn == PanelOpenTrigger.Hover && general[0].Shared.Fields.Contains("OpenOn"));
    static string Code(string json)
    {
        using var packed = new System.IO.MemoryStream();
        using (var z = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            z.Write(System.Text.Encoding.UTF8.GetBytes(json));
        return "myisland-setup-1:" + System.Buffers.Text.Base64Url.EncodeToString(packed.ToArray());
    }
    string? OpenOn(SetupCode.Plan? plan) => plan is null ? null : JsonDocument.Parse(plan.Files["general"]).RootElement.GetProperty("OpenOn").GetString();
    var store = new SettingsStore { ReadOnly = true };
    store.Get<GeneralSettings>("general").OpenOn = PanelOpenTrigger.Click;
    Require(OpenOn(SetupCode.Read(SetupCode.Export(store, general), new SettingsStore { ReadOnly = true }, general, out _)) == "Click");
    Require(OpenOn(SetupCode.Read(Code("""{"general":{"OpenOn":"Click"}}"""), new SettingsStore { ReadOnly = true }, general, out _)) == "Click");
    Require(SetupCode.Read(Code("""{"general":{"OpenOn":1}}"""), new SettingsStore { ReadOnly = true }, general, out var error) is null && error.Contains("cannot use"));
}

static void IslandStyleAndDynamicIslandChecks()
{
    var gs = new GeneralSettings();
    Require(gs.IslandStyle == IslandStyle.DynamicIsland);
    Require(gs.BackgroundBlur == 0 && gs.BackgroundScope == BackgroundScope.PillAndPanel);
    Require(NotchWindow.WinW - NotchWindow.PanelW >= 24);
    Require(NotchWindow.WinH - (NotchWindow.DynamicIslandTopGap + NotchWindow.PanelH) >= 12);
    Require(MyIsland.Theme.PanelMetrics.ContentWidth >= 712);
    var generalSec = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
    Require(generalSec[0].Shared.Fields.Contains("IslandStyle"));
    var store = new SettingsStore { ReadOnly = true };
    store.Get<GeneralSettings>("general").IslandStyle = IslandStyle.Notch;
    var plan = SetupCode.Read(SetupCode.Export(store, generalSec), new SettingsStore { ReadOnly = true }, generalSec, out _);
    Require(plan is not null && JsonDocument.Parse(plan.Files["general"]).RootElement.GetProperty("IslandStyle").GetString() == "Notch");

    WpfTestApp.Run(app =>
    {
        var w = new NotchWindow();
        var mediaState = new MediaState(new MediaModule()) { HasSession = true, IsPlaying = true, Title = "Midnight City", Artist = "M83" };
        var compactMedia = MediaSegments.Compact(mediaState, new GeneralSettings());
        var compactClock = StatsSegments.CompactClock(new StatsState { Clock = "21:30" });
        w.CompactLeftHost.Children.Add(compactMedia);
        w.CompactFallbackLeft.Visibility = Visibility.Collapsed;
        w.CompactRightHost.Children.Add(compactClock);
        w.PillStrip.Children.Add(new System.Windows.Controls.Border { Width = 460, Height = 22 });

        // State 1: Compact Dynamic Island
        w.InitPill(IslandStyle.DynamicIsland);
        Require(w.CurrentIslandStyle == IslandStyle.DynamicIsland);
        Require(!w.IsHoverExpanded);
        Require(w.IsCompactDynamicIsland);
        Require(w.SurfaceTopOffset == NotchWindow.DynamicIslandTopGap);
        Require(w.GlanceTopOffset == NotchWindow.DynamicIslandTopGap + NotchWindow.PillH + 6);
        Require(w.Surface.Margin.Top == 8);
        Require(w.Glance.Margin.Top == 52);
        Require(w.Surface.CornerRadius == new CornerRadius(22));
        Require(w.Surface.Width is >= NotchWindow.CompactMinW and <= NotchWindow.CompactMaxW);
        Require(w.CompactPillStrip.Visibility == Visibility.Visible && w.PillStrip.Visibility == Visibility.Collapsed);

        // State 2: HoverExpanded
        w.SetHoverExpanded(true, animate: false);
        Require(w.IsHoverExpanded);
        Require(!w.IsCompactDynamicIsland);
        Require(w.CompactPillStrip.Visibility == Visibility.Collapsed && w.PillStrip.Visibility == Visibility.Visible);
        Require(w.Surface.Width > NotchWindow.CompactMaxW);
        Require(w.Surface.CornerRadius == new CornerRadius(22));

        // State 3: PanelOpen
        w.SetOpen(true, animate: false);
        Require(w.PanelLayer.Visibility == Visibility.Visible);
        Require(w.Surface.Width == NotchWindow.PanelW);
        Require(w.Surface.Height == NotchWindow.PanelH);
        Require(w.Surface.CornerRadius == new CornerRadius(26));
        Require(w.Surface.Margin.Top == 8);

        // Close -> State 1 Compact
        w.SetHoverExpanded(false, animate: false);
        w.SetOpen(false, animate: false);
        Require(w.PanelLayer.Visibility == Visibility.Collapsed);
        Require(w.CompactPillStrip.Visibility == Visibility.Visible && w.PillStrip.Visibility == Visibility.Collapsed);
        Require(w.Surface.CornerRadius == new CornerRadius(22));
        Require(w.Surface.Width is >= NotchWindow.CompactMinW and <= NotchWindow.CompactMaxW);

        // Switch immediately to classic Notch
        w.SetIslandStyle(IslandStyle.Notch);
        Require(w.CurrentIslandStyle == IslandStyle.Notch);
        Require(w.SurfaceTopOffset == 0);
        Require(w.GlanceTopOffset == 44);
        Require(w.Surface.Margin.Top == 0);
        Require(w.Glance.Margin.Top == 44);
        Require(w.Surface.CornerRadius == new CornerRadius(0, 0, NotchWindow.PillR, NotchWindow.PillR));
        Require(w.PillStrip.Visibility == Visibility.Visible && w.CompactPillStrip.Visibility == Visibility.Collapsed);

        w.SetOpen(true, animate: false);
        Require(w.Surface.CornerRadius == new CornerRadius(0, 0, NotchWindow.PanelR, NotchWindow.PanelR));

        // GPU pill segment hides when GpuText is "n/a" and shows when real sample arrives
        var st = new StatsState { GpuAvailable = true, GpuText = "n/a", Clock = "21:30" };
        Require(!st.ShowGpu);
        st.GpuText = "34%";
        Require(st.ShowGpu);
        st.GpuAvailable = false;
        Require(!st.ShowGpu);

        w.Close();
    });
}

static void LocChecks()
{
    var gs = new GeneralSettings();
    Require(gs.Language == AppLanguage.English);
    Require(Math.Abs(gs.UiScale - 1.0) < 0.0001);
    Require(Loc.Keys.Count > 50);

    try
    {
        foreach (var key in Loc.Keys)
        {
            var en = Loc.T(key, AppLanguage.English);
            var vi = Loc.T(key, AppLanguage.Vietnamese);
            Require(!string.IsNullOrWhiteSpace(en));
            Require(!string.IsNullOrWhiteSpace(vi));
            Require(!en.Contains('—'));
            Require(!vi.Contains('—'));
        }

        Loc.SetLanguage(AppLanguage.Vietnamese);
        Require(Loc.Current == AppLanguage.Vietnamese);
        Require(UiCulture.Value.Name == "vi-VN");
        Require(Loc.T("tray.settings") == "Cài đặt");
        Require(Loc.T("settings.capture.key_region") == "Chụp vùng màn hình");
        Require(Loc.T("quickpaste.title") == "Dán nhanh");
        Require(Loc.T("tab.agents") == "Agents");
        Require(Loc.T("tab.search") == "Tìm kiếm");
        Require(Loc.F("glance.capture.items_count", 0) == "0 mục");

        Loc.SetLanguage(AppLanguage.English);
        Require(Loc.Current == AppLanguage.English);
        Require(UiCulture.Value.Name == "en-US");
        Require(Loc.T("tray.settings") == "Settings");
        Require(Loc.T("settings.capture.key_region") == "Capture region");
        Require(Loc.T("quickpaste.title") == "Quick Paste");
        Require(Loc.F("glance.capture.items_count", 0) == "0 items");
    }
    finally
    {
        Loc.SetLanguage(AppLanguage.English);
    }
}

static void UiScaleChecks()
{
    var generalSec = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
    Require(generalSec[0].Shared.Fields.Contains("Language"));
    Require(generalSec[0].Shared.Fields.Contains("UiScale:0.85..1.20"));

    Require(Math.Abs(NotchWindow.ClampUiScale(0.50) - 0.85) < 0.001);
    Require(Math.Abs(NotchWindow.ClampUiScale(0.85) - 0.85) < 0.001);
    Require(Math.Abs(NotchWindow.ClampUiScale(1.00) - 1.00) < 0.001);
    Require(Math.Abs(NotchWindow.ClampUiScale(1.12) - 1.10) < 0.001);
    Require(Math.Abs(NotchWindow.ClampUiScale(1.20) - 1.20) < 0.001);
    Require(Math.Abs(NotchWindow.ClampUiScale(1.50) - 1.20) < 0.001);

    foreach (var scale in new[] { 0.85, 1.00, 1.20 })
    {
        var std = NotchWindow.ComputeScaledFrame(scale, 1920, 1080);
        Require(Math.Abs(std.EffectiveScale - scale) < 0.001);
        Require(std.WindowWidthDip <= 1920 && std.WindowHeightDip <= 1080);
        Require(std.SideMarginDip >= 12);
        Require(std.BottomMarginDip >= 8);

        var tight = NotchWindow.ComputeScaledFrame(scale, 1024, 600);
        Require(tight.WindowWidthDip <= 1024 && tight.WindowHeightDip <= 600);
        Require(tight.EffectiveScale <= scale + 0.001);
    }

    WpfTestApp.Run(app =>
    {
        var w = new NotchWindow();
        try
        {
            w.InitPill(IslandStyle.DynamicIsland);
            foreach (var scale in new[] { 0.85, 1.00, 1.20 })
            {
                w.SetUiScale(scale);
                Require(w.EffectiveUiScale >= NotchWindow.MinUiScale - 0.001 && w.EffectiveUiScale <= scale + 0.001);
                Require(Math.Abs(w.RootScale.ScaleX - w.EffectiveUiScale) < 0.001);
                Require(Math.Abs(w.RootScale.ScaleY - w.EffectiveUiScale) < 0.001);
                Require(w.ScaledWinW > 0 && w.ScaledWinH > 0);

                // Verify all 3 states remain consistent under scale
                w.SetOpen(false, animate: false);
                w.SetHoverExpanded(false, animate: false);
                Require(w.IsCompactDynamicIsland);

                w.SetHoverExpanded(true, animate: false);
                Require(w.IsHoverExpanded);

                w.SetOpen(true, animate: false);
                Require(w.PanelLayer.Visibility == Visibility.Visible);
                Require(w.Surface.Width == NotchWindow.PanelW && w.Surface.Height == NotchWindow.PanelH);
            }
        }
        finally
        {
            w.Close();
        }
    });
}

static void PerStatePillWidthChecks()
{
    var gs = new GeneralSettings();
    Require(gs.CompactPillWidth == 0 && gs.ExpandedPillWidth == 0 && gs.MorphAlertWidth == 0 && gs.PeekPillWidth == 0);
    Require(!gs.PanelMatchExpanded);

    Require(NotchWindow.ClampPillWidth(0, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax) == 0);
    Require(NotchWindow.ClampPillWidth(-50, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax) == 0);
    Require(NotchWindow.ClampPillWidth(90, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax) == NotchWindow.CompactWidthMin);
    Require(NotchWindow.ClampPillWidth(234, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax) == 230);
    Require(NotchWindow.ClampPillWidth(236, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax) == 240);
    Require(NotchWindow.ClampPillWidth(900, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax) == NotchWindow.CompactWidthMax);

    var generalSec = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
    Require(generalSec[0].Shared.Fields.Contains("CompactPillWidth:0..520"));
    Require(generalSec[0].Shared.Fields.Contains("ExpandedPillWidth:0..880"));
    Require(generalSec[0].Shared.Fields.Contains("MorphAlertWidth:0..600"));
    Require(generalSec[0].Shared.Fields.Contains("PeekPillWidth:0..880"));
    Require(generalSec[0].Shared.Fields.Contains("PanelMatchExpanded"));

    var store = new SettingsStore { ReadOnly = true };
    var saved = store.Get<GeneralSettings>("general");
    saved.CompactPillWidth = 180;
    saved.ExpandedPillWidth = 620;
    saved.MorphAlertWidth = 440;
    saved.PeekPillWidth = 360;
    saved.PanelMatchExpanded = true;
    var plan = SetupCode.Read(SetupCode.Export(store, generalSec), new SettingsStore { ReadOnly = true }, generalSec, out _);
    Require(plan is not null);
    var json = JsonDocument.Parse(plan!.Files["general"]).RootElement;
    Require(json.GetProperty("CompactPillWidth").GetInt32() == 180);
    Require(json.GetProperty("ExpandedPillWidth").GetInt32() == 620);
    Require(json.GetProperty("MorphAlertWidth").GetInt32() == 440);
    Require(json.GetProperty("PeekPillWidth").GetInt32() == 360);
    Require(json.GetProperty("PanelMatchExpanded").GetBoolean());

    WpfTestApp.Run(app =>
    {
        var w = new NotchWindow();
        try
        {
            var mediaState = new MediaState(new MediaModule())
            {
                HasSession = true,
                IsPlaying = true,
                Title = "Mot ten bai hat rat dai de kiem tra cat gon va keo dai tren thanh pill",
                Artist = "Nghe si thu nghiem",
            };
            var compactMedia = MediaSegments.Compact(mediaState, new GeneralSettings());
            var expandedMedia = MediaSegments.Pill(mediaState);
            var compactClock = StatsSegments.CompactClock(new StatsState { Clock = "12:34" });
            w.CompactLeftHost.Children.Add(compactMedia);
            w.CompactFallbackLeft.Visibility = Visibility.Collapsed;
            w.CompactRightHost.Children.Add(compactClock);
            w.PillStrip.Children.Add(expandedMedia);

            w.InitPill(IslandStyle.DynamicIsland);
            w.RootElement.UpdateLayout();
            var autoCompactW = w.Surface.Width;
            Require(autoCompactW is >= NotchWindow.CompactMinW and <= NotchWindow.CompactMaxW);

            // Compact shorter & longer + restore to Auto
            w.SetPillWidths(160, 0, 0, 0);
            Require(Math.Abs(w.Surface.Width - 160) < 0.5);
            w.SetPillWidths(420, 0, 0, 0);
            Require(Math.Abs(w.Surface.Width - 420) < 0.5);
            w.SetPillWidths(0, 0, 0, 0);
            Require(Math.Abs(w.Surface.Width - autoCompactW) < 0.5);

            // HoverExpanded / Notch shorter & longer + restore to Auto
            w.SetHoverExpanded(true, animate: false);
            var autoExpandedW = w.Surface.Width;
            w.SetPillWidths(0, 300, 0, 0);
            Require(Math.Abs(w.Surface.Width - 300) < 0.5);
            w.SetPillWidths(0, 640, 0, 0);
            Require(Math.Abs(w.Surface.Width - 640) < 0.5);
            w.SetPillWidths(0, 0, 0, 0);
            Require(Math.Abs(w.Surface.Width - autoExpandedW) < 0.5);
            w.SetHoverExpanded(false, animate: false);

            // Morph alert fixed narrow vs wide (wrapping increases height on narrow)
            var morphContent = new System.Windows.Controls.TextBlock
            {
                Text = "Thong bao thu nghiem co noi dung du dai de xuong dong khi dat be rong hep va trai rong hon khi keo dai thanh morph alert.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12),
            };
            w.SetPillWidths(0, 0, 220, 0);
            var (narrowW, narrowH) = w.MeasureMorphAlert(morphContent);
            Require(Math.Abs(narrowW - 220) < 0.5);
            w.SetPillWidths(0, 0, 500, 0);
            var (wideW, wideH) = w.MeasureMorphAlert(morphContent);
            Require(Math.Abs(wideW - 500) < 0.5);
            Require(narrowH > wideH);

            // Peek custom width
            w.ShowPeek("\uE756", "Thong bao nhanh", "AccentBrush");
            w.SetPillWidths(0, 0, 0, 240);
            Require(Math.Abs(w.Surface.Width - 240) < 0.5);
            w.SetPillWidths(0, 0, 0, 520);
            Require(Math.Abs(w.Surface.Width - 520) < 0.5);
            w.ShowPeek("\uE756", null, "AccentBrush");

            // Drop-down panel matches Expanded width (custom & auto) and scales proportionally
            w.SetPillWidths(0, 560, 0, 0);
            w.SetPanelMatchExpanded(true);
            w.SetOpen(true, animate: false);
            Require(w.PanelMatchExpanded);
            Require(Math.Abs(w.Surface.Width - 560) < 0.5);
            Require(Math.Abs(w.EffectivePanelWidth - 560) < 0.5);
            Require(Math.Abs(w.EffectivePanelHeight - Math.Round(NotchWindow.PanelH * (560.0 / NotchWindow.PanelW))) < 0.5);
            Require(w.Surface.Height < NotchWindow.PanelH);
            Require(w.PanelLayer.LayoutTransform is System.Windows.Media.ScaleTransform ps && ps.ScaleX < 0.7 && Math.Abs(ps.ScaleX - ps.ScaleY) < 0.001);

            // Live resize when ExpandedPillWidth changes while open
            w.SetPillWidths(0, 620, 0, 0);
            Require(Math.Abs(w.Surface.Width - 620) < 0.5);
            Require(Math.Abs(w.EffectivePanelWidth - 620) < 0.5);

            // Floor clamp when ExpandedPillWidth is very narrow
            w.SetPillWidths(0, 280, 0, 0);
            Require(Math.Abs(w.Surface.Width - NotchWindow.DropPanelMinW) < 0.5);

            // Turning off restores full 864x430 Panel immediately
            w.SetPanelMatchExpanded(false);
            Require(Math.Abs(w.Surface.Width - NotchWindow.PanelW) < 0.5);
            Require(Math.Abs(w.Surface.Height - NotchWindow.PanelH) < 0.5);
            Require(w.PanelLayer.LayoutTransform is System.Windows.Media.ScaleTransform ps2 && Math.Abs(ps2.ScaleX - 1.0) < 0.001);
            w.SetOpen(false, animate: false);
            w.SetPillWidths(0, 0, 0, 0);

            // Settings UI controls exist, mutate GeneralSettings, and Auto resets to 0
            var uiGs = new GeneralSettings();
            var page = AppearanceSection.Create(uiGs, new CardLayout(new Registry<CardDescriptor>(), uiGs));
            static T? FindLogicalById<T>(DependencyObject root, string id) where T : DependencyObject
            {
                if (root is T match && System.Windows.Automation.AutomationProperties.GetAutomationId(root) == id) return match;
                foreach (var child in LogicalTreeHelper.GetChildren(root))
                {
                    if (child is DependencyObject dep && FindLogicalById<T>(dep, id) is { } found) return found;
                }
                return null;
            }
            var compactSlider = FindLogicalById<System.Windows.Controls.Slider>(page, "compact-pill-width-slider");
            var compactAuto = FindLogicalById<System.Windows.Controls.Button>(page, "compact-pill-width-auto");
            Require(compactSlider is not null && compactAuto is not null && !compactAuto!.IsEnabled);
            compactSlider!.Value = 380;
            Require(uiGs.CompactPillWidth == 380 && compactAuto!.IsEnabled);
            compactAuto!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(uiGs.CompactPillWidth == 0 && !compactAuto.IsEnabled);
            Require(FindLogicalById<System.Windows.Controls.Slider>(page, "expanded-pill-width-slider") is not null);
            Require(FindLogicalById<System.Windows.Controls.Slider>(page, "morph-alert-width-slider") is not null);
            Require(FindLogicalById<System.Windows.Controls.Slider>(page, "peek-pill-width-slider") is not null);
            var dropToggle = FindLogicalById<System.Windows.Controls.Primitives.ToggleButton>(page, "panel-match-expanded-toggle");
            Require(dropToggle is not null && dropToggle!.IsChecked == false);
            dropToggle!.IsChecked = true;
            Require(uiGs.PanelMatchExpanded);
            dropToggle.IsChecked = false;
            Require(!uiGs.PanelMatchExpanded);
        }
        finally
        {
            w.Close();
        }
    });
}

static void TabOrderChecks()
{
    WpfTestApp.Run(app =>
    {
        var w = new NotchWindow { Offscreen = true };
        w.InitHandle();
        var hotkeys = new HotkeyService(w.Source);
        var fg = new ForegroundWatcher();
        try
        {
            var store = new SettingsStore { ReadOnly = true };
            var gs = store.Get<GeneralSettings>("general");
            var bus = new EventBus(app.Dispatcher);
            var cards = new Registry<CardDescriptor>();
            var tabs = new Registry<TabDescriptor>();
            var sections = new Registry<SettingsSectionDescriptor>();
            var segments = new Registry<SegmentDescriptor>();
            var shortcuts = new Shortcuts(hotkeys, store);
            var sounds = new Sounds(store);
            var layout = new CardLayout(cards, gs);
            var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);

            tabs.Register(new TabDescriptor("home", Loc.TabTitle("home", "Home"), MyIsland.Theme.Glyphs.Home, 0, () => new System.Windows.Controls.Border()));
            var ctx = new ModuleContext
            {
                Bus = bus,
                Settings = store,
                Hotkeys = hotkeys,
                Shortcuts = shortcuts,
                Sounds = sounds,
                Shell = shell,
                Dispatcher = app.Dispatcher,
                Cards = cards,
                Tabs = tabs,
                SettingsSections = sections,
                Segments = segments,
                Search = new Registry<SearchSource>(),
                Consumers = new MyIsland.Core.Consumers.ConsumerRegistry(),
                Diagnostic = true,
            };

            new MediaModule().Initialize(ctx);
            new MyIsland.Modules.Ai.AiModule().Initialize(ctx);

            var ids = tabs.Items.Select(t => t.Id).ToList();
            var homeIdx = ids.IndexOf("home");
            var mediaIdx = ids.IndexOf("media");
            Require(homeIdx == 0);
            Require(mediaIdx > homeIdx);
            Require(ModuleList.All.Count == 9);
            Require(!ModuleList.All.Single(m => m.Id == "remote").DefaultEnabled);
        }
        finally
        {
            fg.Dispose();
            w.Close();
        }
    });
}
