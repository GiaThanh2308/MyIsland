using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Media;
using MyIsland.Modules.Stats;
using MyIsland.Shell;
using MyIsland.Shell.GameMode;
using MyIsland.Shell.Settings;
using MediaState = MyIsland.Modules.Media.MediaState;

internal static class GameModeLyricsAndFpsChecks
{
    public static void Run()
    {
        SettingsAndSetupCode();
        FpsHelpersAndSampler();
        GameModeLyricsAndFpsUi();
    }

    static void SettingsAndSetupCode()
    {
        var def = JsonSerializer.Deserialize<GameModeSettings>("{}", SettingsStore.Json)!;
        Require(!def.ShowLyrics);

        var json = JsonSerializer.Serialize(new GameModeSettings { ShowLyrics = true }, SettingsStore.Json);
        var loaded = JsonSerializer.Deserialize<GameModeSettings>(json, SettingsStore.Json)!;
        Require(loaded.ShowLyrics);

        var gmSec = SetupCode.ShellSections.Where(s => s.Id == "gamemode").ToList();
        Require(gmSec.Count == 1);
        Require(gmSec[0].Shared.Fields.Contains("ShowLyrics"));

        var exportStore = new SettingsStore { ReadOnly = true };
        exportStore.Get<GameModeSettings>("gamemode").ShowLyrics = true;
        var code = SetupCode.Export(exportStore, gmSec);
        var plan = SetupCode.Read(code, new SettingsStore { ReadOnly = true }, gmSec, out _);
        Require(plan is not null && plan.Files.ContainsKey("gamemode"));
        var imported = JsonSerializer.Deserialize<GameModeSettings>(plan!.Files["gamemode"], SettingsStore.Json)!;
        Require(imported.ShowLyrics);
    }

    static void FpsHelpersAndSampler()
    {
        Require(FpsSampler.BrushKeyFor(null) == "TextTertiaryBrush");
        Require(FpsSampler.BrushKeyFor(120) == "SuccessBrush");
        Require(FpsSampler.BrushKeyFor(60) == "SuccessBrush");
        Require(FpsSampler.BrushKeyFor(55) == "SuccessBrush");
        Require(FpsSampler.BrushKeyFor(54) == "WarningBrush");
        Require(FpsSampler.BrushKeyFor(30) == "WarningBrush");
        Require(FpsSampler.BrushKeyFor(29) == "DangerBrush");
        Require(FpsSampler.BrushKeyFor(0) == "DangerBrush");

        Require(FpsSampler.FormatValue(60, true) == "60");
        Require(FpsSampler.FormatValue(null, true) == "--");
        Require(FpsSampler.FormatValue(null, false) == "n/a");

        Require(FpsTargetResolver.Classify(FpsTargetMode.Idle, false, false, false, true) == FpsTargetMode.Idle);
        Require(FpsTargetResolver.Classify(FpsTargetMode.Game, false, false, false, true) == FpsTargetMode.Game);
        Require(FpsTargetResolver.Classify(FpsTargetMode.Game, false, false, false, false) == FpsTargetMode.Idle);
        Require(FpsTargetResolver.Classify(FpsTargetMode.Video, false, false, false, false) == FpsTargetMode.Video);
        Require(FpsTargetResolver.Classify(FpsTargetMode.Idle, true, true, false, false) == FpsTargetMode.Video);
        Require(FpsTargetResolver.Classify(FpsTargetMode.Idle, true, false, true, false) == FpsTargetMode.Video);
        Require(FpsTargetResolver.Classify(FpsTargetMode.Idle, true, false, false, true) == FpsTargetMode.Idle);

        var window = new VideoDesktopSampler.Rect { Left = 100, Top = 100, Right = 1100, Bottom = 1100 };
        var center = VideoDesktopSampler.Center(window);
        Require(center.Left == 200 && center.Top == 250 && center.Right == 1000 && center.Bottom == 880);
        Require(!VideoDesktopSampler.Intersects(center, new() { Left = 200, Top = 900, Right = 1000, Bottom = 1000 }));
        Require(VideoDesktopSampler.Intersects(center, new() { Left = 300, Top = 400, Right = 500, Bottom = 600 }));
        Require(!VideoDesktopSampler.Intersects(center, new() { Left = 1000, Top = 300, Right = 1100, Bottom = 500 }));
        var chains = new Dictionary<nint, int> { [1] = 30, [2] = 144, [3] = 1 };
        Require(FpsSampler.SelectVideoChain(chains, new Dictionary<nint, int>()) == 0);
        Require(FpsSampler.SelectVideoChain(chains, new Dictionary<nint, int> { [1] = 30, [2] = 144, [3] = 1 }) == 30);

        using var sampler = new FpsSampler();
        Require(!sampler.IsRunning);
        sampler.Start();
        Require(sampler.IsRunning);
        Thread.Sleep(250);
        var sample = sampler.Sample();
        Require(sample.Available);
        sampler.Stop();
        Require(!sampler.IsRunning);
        Require(sampler.Sample().Fps is null);
        sampler.Stop();
        sampler.Start();
        Require(sampler.IsRunning);
        sampler.Stop();
    }

    static void GameModeLyricsAndFpsUi()
    {
        WpfTestApp.Run(app =>
        {
            // 1. MediaSegments.GameLyrics auto-hides when paused or without synced lyric line
            var mediaState = new MediaState(new MediaModule())
            {
                HasSession = true,
                IsPlaying = true,
                Title = "Midnight City",
                Artist = "M83",
            };
            var lyricEl = (StackPanel)MediaSegments.GameLyrics(mediaState);
            var lyricTb = lyricEl.Children.OfType<TextBlock>().Last();
            Require(lyricEl.Visibility == Visibility.Collapsed);

            mediaState.HasSyncedLyrics = true;
            mediaState.CurrentLyricLine = "The night city grows";
            Require(lyricEl.Visibility == Visibility.Visible);
            Require(lyricTb.Text == "The night city grows");

            mediaState.IsPlaying = false;
            Require(lyricEl.Visibility == Visibility.Collapsed);
            mediaState.IsPlaying = true;
            Require(lyricEl.Visibility == Visibility.Visible);

            // 2. StatsSegments.GameFps binds text and dynamic brush key
            var st = new StatsState();
            var wantedChanges = new List<bool>();
            var fpsTb = (TextBlock)StatsSegments.GameFps(st, on => wantedChanges.Add(on));
            var valRun = (Run)fpsTb.Inlines.FirstInline;
            Require(valRun.Text == "--");
            st.FpsText = "60";
            st.FpsBrushKey = "SuccessBrush";
            Require(valRun.Text == "60");
            Require(valRun.Foreground == (Brush)Application.Current.Resources["SuccessBrush"]);
            st.FpsText = "42";
            st.FpsBrushKey = "WarningBrush";
            Require(valRun.Foreground == (Brush)Application.Current.Resources["WarningBrush"]);
            st.FpsText = "18";
            st.FpsBrushKey = "DangerBrush";
            Require(valRun.Foreground == (Brush)Application.Current.Resources["DangerBrush"]);

            // 3. GameModeSection toggle + GameModeController live show/hide of GameBarLyrics
            var store = new SettingsStore { ReadOnly = true };
            var gs = store.Get<GeneralSettings>("general");
            var w = new NotchWindow { Offscreen = true };
            var fg = new ForegroundWatcher();
            try
            {
                w.InitHandle();
                var hotkeys = new HotkeyService(w.Source);
                var shortcuts = new Shortcuts(hotkeys, store);
                var cards = new Registry<CardDescriptor>();
                var tabs = new Registry<TabDescriptor>();
                var sections = new Registry<SettingsSectionDescriptor>();
                var segments = new Registry<SegmentDescriptor>();
                var layout = new CardLayout(cards, gs);
                var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);

                segments.Register(new SegmentDescriptor("media.game.lyrics", SegmentSlot.GameBarLyrics, 10, () => MediaSegments.GameLyrics(mediaState), "Game bar lyrics"));
                segments.Register(new SegmentDescriptor("stats.game.fps", SegmentSlot.GameBar, 15, () => StatsSegments.GameFps(st, _ => { }), "FPS"));
                shell.GameMode.Start();

                var lyricsEvents = new List<bool>();
                shell.GameModeLyricsChanged += on => lyricsEvents.Add(on);

                // Toggle exists in GameModeSection
                var page = (StackPanel)GameModeSection.Create(shell.GameMode, shortcuts, segments);
                CheckBox? toggle = null;
                void Find(DependencyObject root)
                {
                    foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                    {
                        if (child is CheckBox cb && AutomationProperties.GetAutomationId(cb) == "gamemode-show-lyrics") toggle = cb;
                        Find(child);
                    }
                }
                Find(page);
                Require(toggle is not null && toggle!.IsChecked == false);

                // Enter GameMode with ShowLyrics = false -> lyrics hidden
                shell.GameMode.Override = GameModeOverride.ForceOn;
                Require(shell.Mode == ShellMode.GameBar);
                Require(w.GameBarLyrics.Visibility == Visibility.Collapsed);
                Require(!shell.IsGameModeLyricsEnabled);

                // Turn on ShowLyrics while music is playing with synced lyrics -> visible right below bar
                toggle!.IsChecked = true;
                Require(shell.GameMode.Settings.ShowLyrics);
                Require(shell.IsGameModeLyricsEnabled);
                Require(lyricsEvents.LastOrDefault());
                Require(w.GameBarLyrics.Visibility == Visibility.Visible);
                Require(w.GameBarLyrics.Margin.Top > w.Surface.Height);

                // Pause music -> lyrics auto-hide
                mediaState.IsPlaying = false;
                Require(w.GameBarLyrics.Visibility == Visibility.Collapsed);

                // Resume music -> lyrics show again
                mediaState.IsPlaying = true;
                Require(w.GameBarLyrics.Visibility == Visibility.Visible);

                // Turn off ShowLyrics -> lyrics hide immediately
                toggle.IsChecked = false;
                Require(!shell.IsGameModeLyricsEnabled);
                Require(w.GameBarLyrics.Visibility == Visibility.Collapsed);

                // Turn back on, then exit GameMode -> lyrics hide and disabled event fires
                toggle.IsChecked = true;
                Require(w.GameBarLyrics.Visibility == Visibility.Visible);
                shell.GameMode.Override = GameModeOverride.ForceOff;
                Require(shell.Mode == ShellMode.Collapsed);
                Require(!shell.IsGameModeLyricsEnabled);
                Require(w.GameBarLyrics.Visibility == Visibility.Collapsed);
            }
            finally
            {
                fg.Dispose();
                w.Close();
            }
        });
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}
