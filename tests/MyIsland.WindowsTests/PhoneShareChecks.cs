using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.FileTray;
using MyIsland.Modules.Media;
using MyIsland.Modules.Stats;
using MyIsland.Shell;
using MediaState = MyIsland.Modules.Media.MediaState;

internal static class PhoneShareChecks
{
    public static void Run()
    {
        SettingsRoundTripAndAdapters();
        JobObjectKillsChildOnClose();
        TransferGlancePriorityAndThemeViews();
    }

    static void SettingsRoundTripAndAdapters()
    {
        var cfg = new PhoneShareSettings
        {
            ReceiveFolder = @"D:\MyFiles\Phone",
            RequirePinInLan = true,
            TunnelIdleMinutes = 15,
            PreferredAdapter = "Wi-Fi",
            LastMode = TransferMode.Tunnel,
            TunnelProvider = TunnelProviderPreference.LocalhostRunOnly,
        };
        var json = JsonSerializer.Serialize(cfg, SettingsStore.Json);
        var loaded = JsonSerializer.Deserialize<PhoneShareSettings>(json, SettingsStore.Json)!;
        Require(loaded.ReceiveFolder == @"D:\MyFiles\Phone");
        Require(loaded.RequirePinInLan);
        Require(loaded.TunnelIdleMinutes == 15);
        Require(loaded.PreferredAdapter == "Wi-Fi");
        Require(loaded.LastMode == TransferMode.Tunnel);
        Require(loaded.TunnelProvider == TunnelProviderPreference.LocalhostRunOnly);
        Require(new PhoneShareSettings().TunnelIdleMinutes == 30);
        Require(new PhoneShareSettings().TunnelProvider == TunnelProviderPreference.Auto);
        Require(new PhoneShareSettings().ResolveReceiveFolder().EndsWith("MyIsland", StringComparison.OrdinalIgnoreCase));

        // Adapter discovery filters virtual adapters and returns valid IPv4 addresses
        var adapters = PhoneShareService.Candidates();
        foreach (var a in adapters)
        {
            Require(IPAddress.TryParse(a.Ip, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            Require(!a.Adapter.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase));
            Require(!a.Adapter.Contains("Loopback", StringComparison.OrdinalIgnoreCase));
            Require(!a.Adapter.Contains("WSL", StringComparison.OrdinalIgnoreCase));
        }
    }

    static void JobObjectKillsChildOnClose()
    {
        using var job = PhoneShareNative.CreateKillOnCloseJob();
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Require(PhoneShareNative.TryAssignProcessToJob(job, proc));
        var pid = proc.Id;
        Require(!proc.HasExited);
        job.Dispose(); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE must terminate child immediately
        Require(proc.WaitForExit(3000));
        try
        {
            using var check = Process.GetProcessById(pid);
            Require(check.HasExited);
        }
        catch (ArgumentException) { /* process already gone */ }
    }

    static void TransferGlancePriorityAndThemeViews()
    {
        WpfTestApp.Run(app =>
        {
            foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
            {
                app.Resources.MergedDictionaries[0] = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{theme}.xaml"),
                };

                var w = new NotchWindow { Offscreen = true };
                w.InitHandle();
                try
                {
                    var store = new SettingsStore { ReadOnly = true };
                    var gs = store.Get<GeneralSettings>("general");
                    var shortcuts = new Shortcuts(new HotkeyService(w.Source), store);
                    var fg = new ForegroundWatcher();
                    var cards = new Registry<CardDescriptor>();
                    var tabs = new Registry<TabDescriptor>();
                    var sections = new Registry<SettingsSectionDescriptor>();
                    var segments = new Registry<SegmentDescriptor>();
                    var layout = new CardLayout(cards, gs);

                    var mediaState = new MediaState(new MediaModule())
                    {
                        HasSession = true,
                        IsPlaying = true,
                        Title = "Midnight City",
                        Artist = "M83",
                        ShowLyricsInPill = false,
                        LyricsBarMode = LyricsBarMode.AlwaysWithFallback,
                        CurrentLyricLine = "Waiting in a car",
                    };
                    var statsState = new StatsState { Clock = "14:20" };
                    var shareState = new PhoneShareState();

                    segments.Register(new SegmentDescriptor("media.compact", SegmentSlot.CompactLeft, 10, () => MediaSegments.Compact(mediaState)));
                    segments.Register(new SegmentDescriptor("stats.compact", SegmentSlot.CompactRight, 10, () => StatsSegments.CompactClock(statsState)));
                    segments.Register(new SegmentDescriptor("media.glance", SegmentSlot.Glance, 10, () => MediaSegments.Glance(mediaState)));
                    segments.Register(new SegmentDescriptor("phoneshare.compact.right", SegmentSlot.CompactRight, 5, () => PhoneShareSegments.CompactIndicator(shareState)));
                    segments.Register(new SegmentDescriptor("phoneshare.pill.right", SegmentSlot.PillRight, 4, () => PhoneShareSegments.PillIndicator(shareState)));
                    segments.Register(new SegmentDescriptor("phoneshare.glance", SegmentSlot.Glance, 14, () => PhoneShareSegments.Glance(shareState, () => { }, () => { }, () => { }, () => { })));

                    var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                    shell.Start();

                    Border HostById(Panel p, string id) => p.Children.OfType<Border>().Single(b => (string)b.Tag == id);

                    // 1. Pill / Compact indicator toggles cleanly
                    Require(HostById(w.CompactRightHost, "phoneshare.compact.right").Visibility == Visibility.Collapsed);
                    shareState.PillBadgeText = "4G 64%";
                    shareState.PillDotBrushKey = "AccentBrush";
                    shareState.ShowPillIndicator = true;
                    Require(HostById(w.CompactRightHost, "phoneshare.compact.right").Visibility == Visibility.Visible);
                    Require(HostById(w.PillStrip, "phoneshare.pill.right").Visibility == Visibility.Visible);
                    shareState.ShowPillIndicator = false;

                    // 2. TransferGlance temporarily supersedes Media Lyrics and restores on dismiss
                    Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Visible);
                    Require(HostById(w.GlanceStrip, "phoneshare.glance").Visibility == Visibility.Collapsed);

                    shareState.GlanceTitle = "IMG_2041.HEIC";
                    shareState.GlanceMeta = "2.4 MB · 4G Tunnel";
                    shareState.GlanceHasFile = true;
                    shareState.GlanceIsText = false;
                    shareState.GlancePriority = GlancePriority.TransferToast;
                    shareState.HasGlance = true;

                    Require(HostById(w.GlanceStrip, "phoneshare.glance").Visibility == Visibility.Visible);
                    Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Collapsed);

                    shareState.HasGlance = false;
                    shareState.GlancePriority = GlancePriority.Default;
                    Require(HostById(w.GlanceStrip, "phoneshare.glance").Visibility == Visibility.Collapsed);
                    Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Visible);

                    // 3. PhoneShareView & SettingsSection measure/arrange cleanly without exceptions
                    var ctx = new ModuleContext
                    {
                        Bus = new EventBus(app.Dispatcher),
                        Settings = store,
                        Hotkeys = null!,
                        Shortcuts = shortcuts,
                        Sounds = new Sounds(store),
                        Shell = shell,
                        Dispatcher = app.Dispatcher,
                        Cards = cards,
                        Tabs = tabs,
                        SettingsSections = sections,
                        Segments = segments,
                        Search = new Registry<SearchSource>(),
                    };
                    var trayState = new FileTrayState();
                    var traySvc = new FileTrayService(ctx, trayState);
                    using var shareSvc = new PhoneShareService(ctx, trayState, traySvc);

                    var view = new PhoneShareView(shareSvc, trayState.Share, shell) { Width = 712, Height = 322 };
                    view.Measure(new Size(712, 322));
                    view.Arrange(new Rect(0, 0, 712, 322));
                    view.UpdateLayout();

                    var settingsPage = PhoneShareSettingsSection.Create(shareSvc, trayState.Share, readOnly: true);
                    settingsPage.Measure(new Size(560, 1200));
                    settingsPage.Arrange(new Rect(0, 0, 560, 1200));
                    settingsPage.UpdateLayout();

                    fg.Dispose();
                }
                finally
                {
                    w.Close();
                }
            }
        });
    }

    static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("PhoneShareChecks assertion failed");
    }
}
