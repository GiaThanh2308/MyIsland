using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Media;
using MyIsland.Modules.Notifications;
using MyIsland.Shell;
using MyIsland.Shell.Settings;
using MyIsland.Theme;
using MediaState = MyIsland.Modules.Media.MediaState;

internal static class LyricsAndChatChecks
{
    public static void Run()
    {
        LrcParsingAndSync();
        LyricsProviderRulesAndDiskCache();
        LyricsNormalizationAndPickBest();
        YouTubeCaptionsAndLrcConversion();
        LyricsBarModeBehavior();
        MediaPillDisplaySettingsBehavior();
        MediaAppVolumeChecks();
        ChatAppMatchingAndToastXml();
        InPlaceWpnUpdateAndBrowserDetection();
        StartupBadgeNoAccumulationAndTabReset();
        SelectiveNativeBannerSuppression();
        ZaloPopupUiaAndFiltering();
        IconsFriendlyNamesAndGlancePriority();
        NotificationFormatterAndBrandIconChecks();
        MorphAlertDisplayUiScaleAndCountdownChecks();
    }

    static void LrcParsingAndSync()
    {
        var lrc =
            "[ar:M83]\n" +
            "[ti:Midnight City]\n" +
            "[offset:500]\n" +
            "[00:10.50][00:30.00]Chorus line\n" +
            "[00:20.00]Verse line <00:20.50>with inline\n";
        var doc = LrcParser.Parse(lrc) ?? throw new InvalidOperationException("LRC failed to parse");
        Require(doc.IsSynced);
        Require(doc.Lines.Count == 3);
        Require(doc.Lines[0].Time == TimeSpan.FromSeconds(10) && doc.Lines[0].Text == "Chorus line");
        Require(doc.Lines[1].Time == TimeSpan.FromSeconds(19.5) && doc.Lines[1].Text == "Verse line with inline");
        Require(doc.Lines[2].Time == TimeSpan.FromSeconds(29.5) && doc.Lines[2].Text == "Chorus line");

        Require(LrcParser.FindActiveIndex(doc.Lines, TimeSpan.FromSeconds(5)) == -1);
        Require(LrcParser.FindActiveIndex(doc.Lines, TimeSpan.FromSeconds(10)) == 0);
        Require(LrcParser.FindActiveIndex(doc.Lines, TimeSpan.FromSeconds(25)) == 1);
        Require(LrcParser.FindActiveIndex(doc.Lines, TimeSpan.FromSeconds(40)) == 2);

        var plain = LrcParser.Parse("Line one\nLine two\n") ?? throw new InvalidOperationException("Plain lyrics failed to parse");
        Require(!plain.IsSynced && plain.Lines.Count == 2);
        Require(LrcParser.Parse("[myisland:none]") is null);
        Require(LrcParser.Parse("[myisland:instrumental]") is null);
    }

    static void LyricsProviderRulesAndDiskCache()
    {
        Require(!LyricsProvider.IsEligible(new("", "Artist", "", TimeSpan.FromSeconds(180), true)));
        Require(!LyricsProvider.IsEligible(new("Song", "Artist", "", TimeSpan.FromSeconds(180), false)));
        Require(!LyricsProvider.IsEligible(new("Song", "Artist", "", TimeSpan.Zero, true)));
        Require(!LyricsProvider.IsEligible(new("Song", "Artist", "", TimeSpan.FromSeconds(-5), true)));
        Require(!LyricsProvider.IsEligible(new("Long Mix", "DJ", "", TimeSpan.FromSeconds(3601), true)));
        Require(LyricsProvider.IsEligible(new("Midnight City", "M83", "", TimeSpan.FromSeconds(243), true)));

        var tmp = Path.Combine(Path.GetTempPath(), "myisland-lyrics-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var lrcPath = Path.Combine(tmp, "M83 - Midnight City.lrc");
            File.WriteAllText(lrcPath, "[00:05.00]First line\n[00:10.00]Second line");
            LyricsLoaded? loaded = null;
            var t = new Thread(() =>
            {
                var disp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                var bus = new EventBus(disp);
                bus.Subscribe<LyricsLoaded>(e => loaded = e);
                var provider = new LyricsProvider(bus, tmp);
                var key = new TrackLookupKey("Midnight City", "M83", "", TimeSpan.FromSeconds(243), true);
                provider.LookupAsync(key, onlineEnabled: false, CancellationToken.None).GetAwaiter().GetResult();
                disp.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            Require(loaded is { Status: LyricsStatus.Synced, Document.Lines.Count: 2 });
        }
        finally { Directory.Delete(tmp, true); }
    }

    static void LyricsNormalizationAndPickBest()
    {
        var (t1, a1) = LyricsProvider.NormalizeTrackQuery("Sơn Tùng M-TP - Lạc Trôi | Official Music Video", "Sơn Tùng M-TP Official");
        Require(t1 == "Lạc Trôi" && a1 == "Sơn Tùng M-TP");

        var (t2, a2) = LyricsProvider.NormalizeTrackQuery("Taylor Swift - Fortnight (feat. Post Malone) (Official Video) [MV]", "TaylorSwiftVEVO");
        Require(t2 == "Fortnight" && a2 == "Taylor Swift");

        var (t3, a3) = LyricsProvider.NormalizeTrackQuery("Midnight City (Lyrics Video) (ft. Someone) | 4K Remaster", "M83 (Official Audio)");
        Require(t3 == "Midnight City" && a3 == "M83");

        var (t4, a4) = LyricsProvider.NormalizeTrackQuery("Chúng Ta Của Hiện Tại | Official MV", "Sơn Tùng M-TP");
        Require(t4 == "Chúng Ta Của Hiện Tại" && a4 == "Sơn Tùng M-TP");

        var (t5, a5) = LyricsProvider.NormalizeTrackQuery("BẢO ANH - TỪNG LÀ CỦA NHAU (feat TÁO) | Official MV", "Bảo Anh - Topic");
        Require(t5 == "TỪNG LÀ CỦA NHAU" && a5 == "BẢO ANH");

        var (t6, a6) = LyricsProvider.NormalizeTrackQuery("Từng Là Của Nhau (Official Video)", "Bảo Anh - Topic");
        Require(t6 == "Từng Là Của Nhau" && a6 == "Bảo Anh");

        var tooFar = new LyricsProvider.LrcLibRecord { Id = 1, Duration = 260, SyncedLyrics = "[00:01.00]Far" };
        Require(LyricsProvider.PickBest([tooFar], 240) is null);

        var nearPlain = new LyricsProvider.LrcLibRecord { Id = 2, Duration = 242, PlainLyrics = "Plain" };
        var nearSynced = new LyricsProvider.LrcLibRecord { Id = 3, Duration = 250, SyncedLyrics = "[00:01.00]Synced" };
        Require(LyricsProvider.PickBest([tooFar, nearPlain, nearSynced], 240)?.Id == 3);

        var closer = new LyricsProvider.LrcLibRecord { Id = 4, Duration = 241, SyncedLyrics = "[00:01.00]Closer" };
        Require(LyricsProvider.PickBest([nearSynced, closer], 240)?.Id == 4);
    }

    static void YouTubeCaptionsAndLrcConversion()
    {
        Require(LyricsProvider.IsBrowserOrYouTubeSource("Chrome"));
        Require(LyricsProvider.IsBrowserOrYouTubeSource("Edge"));
        Require(LyricsProvider.IsBrowserOrYouTubeSource("Cốc Cốc"));
        Require(LyricsProvider.IsBrowserOrYouTubeSource("Opera"));
        Require(LyricsProvider.IsBrowserOrYouTubeSource("Firefox"));
        Require(LyricsProvider.IsBrowserOrYouTubeSource("Brave"));
        Require(LyricsProvider.IsBrowserOrYouTubeSource("YouTube Music"));
        Require(!LyricsProvider.IsBrowserOrYouTubeSource("Spotify"));
        Require(!LyricsProvider.IsBrowserOrYouTubeSource("VLC"));

        Require(LyricsProvider.TryParseYouTubeDuration("4:31", out var d1) && d1 == 271);
        Require(LyricsProvider.TryParseYouTubeDuration("1:02:05", out var d2) && d2 == 3725);
        Require(!LyricsProvider.TryParseYouTubeDuration("LIVE", out _));

        // Duration matching: <= 5s preferred over <= 10s, > 10s rejected
        var candidates = new[]
        {
            new LyricsProvider.YouTubeVideoCandidate("far", "Remix", 290),
            new LyricsProvider.YouTubeVideoCandidate("relaxed", "Lyric", 262),
            new LyricsProvider.YouTubeVideoCandidate("strict", "Official MV", 271),
        };
        var selected = LyricsProvider.SelectYouTubeCandidates(candidates, 270);
        Require(selected.Count == 2);
        Require(selected[0].Candidate.VideoId == "strict" && selected[0].MaxAllowedDiffSec == 5);
        Require(selected[1].Candidate.VideoId == "relaxed" && selected[1].MaxAllowedDiffSec == 10);

        // Caption track priority: manual (vi -> en -> first) over auto; auto only when enabled
        var tracks = new[]
        {
            new LyricsProvider.YouTubeCaptionTrack("vi", "https://example.com/asr-vi", IsAutoGenerated: true),
            new LyricsProvider.YouTubeCaptionTrack("en", "https://example.com/man-en", IsAutoGenerated: false),
            new LyricsProvider.YouTubeCaptionTrack("vi-VN", "https://example.com/man-vi", IsAutoGenerated: false),
        };
        Require(LyricsProvider.SelectBestCaptionTrack(tracks, allowAutoCaptions: false)?.BaseUrl == "https://example.com/man-vi");
        Require(LyricsProvider.SelectBestCaptionTrack(tracks[..2], allowAutoCaptions: false)?.BaseUrl == "https://example.com/man-en");
        Require(LyricsProvider.SelectBestCaptionTrack(tracks[..1], allowAutoCaptions: false) is null);
        Require(LyricsProvider.SelectBestCaptionTrack(tracks[..1], allowAutoCaptions: true)?.BaseUrl == "https://example.com/asr-vi");

        // Timedtext XML conversion: strips noise, HTML tags, merges short broken cues, parses as synced LRC with Source
        var timedTextXml = """
            <?xml version="1.0" encoding="utf-8" ?>
            <timedtext format="3">
              <body>
                <p t="4590" d="5000">[Âm nhạc]</p>
                <p t="8000" d="2000">♪ [Music] [Applause] ♪</p>
                <p t="24231" d="1200"><i>Từng là</i></p>
                <p t="25400" d="1800"><s>của nhau</s></p>
                <p t="28200" d="4000">Từng là của nhau sao không chào hỏi nhau một câu</p>
              </body>
            </timedtext>
            """;
        var lrc = LyricsProvider.ConvertYouTubeCaptionsToLrc(timedTextXml) ?? throw new InvalidOperationException("CC XML conversion failed");
        var doc = LrcParser.Parse(lrc) ?? throw new InvalidOperationException("Converted LRC failed to parse");
        Require(doc.IsSynced);
        Require(doc.Source == "YouTube CC");
        Require(doc.Lines.Count == 2);
        Require(doc.Lines[0].Text == "Từng là của nhau");
        Require(Math.Abs(doc.Lines[0].Time.TotalSeconds - 24.23) < 0.05);
        Require(doc.Lines[1].Text == "Từng là của nhau sao không chào hỏi nhau một câu");

        // Transcript XML & JSON3 formats also supported
        var transcriptXml = """
            <transcript>
              <text start="12.5" dur="2.5">&lt;b&gt;Đoạn một&lt;/b&gt; ♪</text>
              <text start="18.0" dur="3.0">[Music]</text>
            </transcript>
            """;
        var lrc2 = LyricsProvider.ConvertYouTubeCaptionsToLrc(transcriptXml);
        var doc2 = LrcParser.Parse(lrc2);
        Require(doc2 is { IsSynced: true, Lines.Count: 1, Source: "YouTube CC" } && doc2.Lines[0].Text == "Đoạn một");

        var json3 = """
            {
              "events": [
                { "tStartMs": 5000, "dDurationMs": 2000, "segs": [ { "utf8": "[âm nhạc]" } ] },
                { "tStartMs": 10500, "dDurationMs": 3000, "segs": [ { "utf8": "Dòng " }, { "utf8": "nhạc ♪" } ] }
              ]
            }
            """;
        var lrc3 = LyricsProvider.ConvertYouTubeCaptionsToLrc(json3);
        var doc3 = LrcParser.Parse(lrc3);
        Require(doc3 is { IsSynced: true, Lines.Count: 1, Source: "YouTube CC" } && doc3.Lines[0].Text == "Dòng nhạc");

        var settingsCfg = new MediaSettings();
        Require(!settingsCfg.AllowYouTubeAutoCaptions);
        Require(settingsCfg.LyricsBarMode == LyricsBarMode.OnlyWhenLyricsFound);
    }

    static void LyricsBarModeBehavior()
    {
        // Default and JSON round-trip for all 3 LyricsBarMode values
        var defaultCfg = JsonSerializer.Deserialize<MediaSettings>("{}", SettingsStore.Json)!;
        Require(defaultCfg.LyricsBarMode == LyricsBarMode.OnlyWhenLyricsFound);
        foreach (var mode in Enum.GetValues<LyricsBarMode>())
        {
            var json = JsonSerializer.Serialize(new MediaSettings { LyricsBarMode = mode }, SettingsStore.Json);
            var loaded = JsonSerializer.Deserialize<MediaSettings>(json, SettingsStore.Json)!;
            Require(loaded.LyricsBarMode == mode);
        }

        WpfTestApp.Run(app =>
        {
            foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
            {
                app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{theme}.xaml") };

                var mediaState = new MediaState(new MediaModule())
                {
                    HasSession = true,
                    IsPlaying = true,
                    Title = "Midnight City",
                    Artist = "M83",
                };
                Require(mediaState.LyricsBarMode == LyricsBarMode.OnlyWhenLyricsFound);

                var mediaGlance = (StackPanel)MediaSegments.Glance(mediaState);
                var textBlock = mediaGlance.Children.OfType<TextBlock>().Last();

                // 1. OnlyWhenLyricsFound (default): hidden when playing without synced LRC (e.g. YouTube video / instrumental)
                Require(!mediaState.ShowGlanceBar);
                Require(mediaGlance.Visibility == Visibility.Collapsed);

                // Still hidden if HasSyncedLyrics is true but CurrentLyricLine is empty (before first timestamp)
                mediaState.HasSyncedLyrics = true;
                mediaState.CurrentLyricLine = "";
                Require(!mediaState.ShowGlanceBar);
                Require(mediaGlance.Visibility == Visibility.Collapsed);

                // Visible with synced lyric line once active LRC line is running
                mediaState.CurrentLyricLine = "The night city grows";
                Require(mediaState.ShowGlanceBar);
                Require(mediaState.GlanceBarText == "The night city grows");
                Require(mediaGlance.Visibility == Visibility.Visible);
                Require(textBlock.Text == "The night city grows");

                // Hidden when paused
                mediaState.IsPlaying = false;
                Require(!mediaState.ShowGlanceBar);
                Require(mediaGlance.Visibility == Visibility.Collapsed);
                mediaState.IsPlaying = true;

                // 2. AlwaysWithFallback: synced lyric when present, otherwise "Title  ·  Artist"
                mediaState.LyricsBarMode = LyricsBarMode.AlwaysWithFallback;
                Require(mediaState.ShowGlanceBar);
                Require(mediaState.GlanceBarText == "The night city grows");
                Require(mediaGlance.Visibility == Visibility.Visible);
                Require(textBlock.Text == "The night city grows");

                mediaState.HasSyncedLyrics = false;
                mediaState.CurrentLyricLine = "";
                Require(mediaState.ShowGlanceBar);
                Require(mediaState.GlanceBarText == "Midnight City  ·  M83");
                Require(mediaGlance.Visibility == Visibility.Visible);
                Require(textBlock.Text == "Midnight City  ·  M83");

                mediaState.Artist = "";
                Require(mediaState.GlanceBarText == "Midnight City");
                Require(textBlock.Text == "Midnight City");
                mediaState.Artist = "M83";

                mediaState.IsPlaying = false;
                Require(!mediaState.ShowGlanceBar);
                Require(mediaGlance.Visibility == Visibility.Collapsed);
                mediaState.IsPlaying = true;

                // 3. Off: always hidden even when synced lyrics are active
                mediaState.HasSyncedLyrics = true;
                mediaState.CurrentLyricLine = "The night city grows";
                mediaState.LyricsBarMode = LyricsBarMode.Off;
                Require(!mediaState.ShowGlanceBar);
                Require(mediaGlance.Visibility == Visibility.Collapsed);

                // Live switch back to OnlyWhenLyricsFound restores synced lyric immediately
                mediaState.LyricsBarMode = LyricsBarMode.OnlyWhenLyricsFound;
                Require(mediaState.ShowGlanceBar);
                Require(mediaGlance.Visibility == Visibility.Visible);
                Require(textBlock.Text == "The night city grows");

                // Settings controls (Media ComboBox + General quick-switch) stay synchronized live
                var cfg = new MediaSettings();
                var saves = 0;
                var mediaCombo = MediaSettingsSection.CreateLyricsBarModeCombo(cfg, () => saves++);
                var generalSwitch = (Border)MediaSettingsSection.CreateLyricsBarModeQuickSwitch(cfg, () => saves++);
                var buttons = ((StackPanel)generalSwitch.Child).Children.OfType<RadioButton>().ToList();
                var host = new StackPanel { Children = { mediaCombo, generalSwitch } };
                host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                mediaCombo.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                generalSwitch.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                Require(mediaCombo.SelectedIndex == 0);
                Require(buttons[0].IsChecked == true);

                mediaCombo.SelectedIndex = 1; // AlwaysWithFallback
                Require(cfg.LyricsBarMode == LyricsBarMode.AlwaysWithFallback);
                Require(buttons[1].IsChecked == true);
                Require(saves >= 1);

                buttons[2].IsChecked = true; // Off
                Require(cfg.LyricsBarMode == LyricsBarMode.Off);
                Require(mediaCombo.SelectedIndex == 2);

                buttons[0].IsChecked = true; // OnlyWhenLyricsFound
                Require(cfg.LyricsBarMode == LyricsBarMode.OnlyWhenLyricsFound);
                Require(mediaCombo.SelectedIndex == 0);
            }
        });
    }

    static void MediaPillDisplaySettingsBehavior()
    {
        // Defaults, JSON round-trip, and SetupCode round-trip
        var def = JsonSerializer.Deserialize<MediaSettings>("{}", SettingsStore.Json)!;
        Require(def.ShowTitleInPill && def.ShowArtistInPill);

        var mediaShared = ModuleList.All.Single(m => m.Id == "media").Shared;
        Require(mediaShared is not null);
        Require(mediaShared!.Fields.Contains("ShowTitleInPill"));
        Require(mediaShared.Fields.Contains("ShowArtistInPill"));

        var mediaSec = new[] { new SetupCode.Section("media", "Now playing", mediaShared) };
        var exportStore = new SettingsStore { ReadOnly = true };
        var exportCfg = exportStore.Get<MediaSettings>("media");
        exportCfg.ShowTitleInPill = false;
        exportCfg.ShowArtistInPill = false;
        var code = SetupCode.Export(exportStore, mediaSec);
        var plan = SetupCode.Read(code, new SettingsStore { ReadOnly = true }, mediaSec, out _);
        Require(plan is not null && plan.Files.ContainsKey("media"));
        var imported = JsonSerializer.Deserialize<MediaSettings>(plan!.Files["media"], SettingsStore.Json)!;
        Require(!imported.ShowTitleInPill && !imported.ShowArtistInPill);

        WpfTestApp.Run(app =>
        {
            var mediaState = new MediaState(new MediaModule())
            {
                HasSession = true,
                IsPlaying = true,
                Title = "A Very Long Track Title That Widens The Pill",
                Artist = "M83",
            };

            var compact = (StackPanel)MediaSegments.Compact(mediaState, new GeneralSettings());
            var vis = (Grid)compact.Children[0];
            var compactTitle = (TextBlock)compact.Children[1];

            var pill = (StackPanel)MediaSegments.Pill(mediaState);
            var artworkTile = (Grid)pill.Children[0];
            var pillTitle = (TextBlock)pill.Children[1];
            var pillArtist = (TextBlock)pill.Children[2];

            // Default: everything visible
            Require(compact.Visibility == Visibility.Visible);
            Require(vis.Visibility == Visibility.Visible);
            Require(vis.Margin.Right == 8);
            Require(compactTitle.Visibility == Visibility.Visible);
            Require(artworkTile.Visibility == Visibility.Visible);
            Require(pillTitle.Visibility == Visibility.Visible);
            Require(pillArtist.Visibility == Visibility.Visible);
            Require(pillArtist.Margin.Left == 6);

            // Hide title in both Compact and HoverExpanded, keeping visualizer and artwork
            mediaState.ShowTitleInPill = false;
            Require(vis.Visibility == Visibility.Visible);
            Require(vis.Margin.Right == 0);
            Require(compactTitle.Visibility == Visibility.Collapsed);
            Require(artworkTile.Visibility == Visibility.Visible);
            Require(pillTitle.Visibility == Visibility.Collapsed);
            Require(pillArtist.Visibility == Visibility.Visible);
            Require(pillArtist.Margin.Left == 8);

            // Hide artist in HoverExpanded
            mediaState.ShowArtistInPill = false;
            Require(artworkTile.Visibility == Visibility.Visible);
            Require(pillTitle.Visibility == Visibility.Collapsed);
            Require(pillArtist.Visibility == Visibility.Collapsed);

            // Restore title only -> artist stays hidden
            mediaState.ShowTitleInPill = true;
            Require(vis.Visibility == Visibility.Visible);
            Require(vis.Margin.Right == 8);
            Require(compactTitle.Visibility == Visibility.Visible);
            Require(pillTitle.Visibility == Visibility.Visible);
            Require(pillArtist.Visibility == Visibility.Collapsed);

            // Restore artist
            mediaState.ShowArtistInPill = true;
            Require(pillArtist.Visibility == Visibility.Visible);
            Require(pillArtist.Margin.Left == 6);

            // Settings UI toggles + instant NotchWindow width & clip update
            var wasMotion = Motion.Enabled;
            Motion.Refresh(userReduce: true);
            var w = new NotchWindow { Offscreen = true };
            try
            {
                w.CompactLeftHost.Children.Add(compact);
                w.CompactFallbackLeft.Visibility = Visibility.Collapsed;
                w.CompactRightHost.Children.Add(new TextBlock { Text = "21:30", Width = 40 });
                w.PillStrip.Children.Add(pill);
                w.InitPill(IslandStyle.DynamicIsland);
                w.RootElement.Measure(new Size(NotchWindow.WinW, NotchWindow.WinH));
                w.RootElement.Arrange(new Rect(0, 0, NotchWindow.WinW, NotchWindow.WinH));
                w.RootElement.UpdateLayout();

                static void Pump(System.Windows.Threading.Dispatcher d)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    d.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }

                var compactFullW = w.Surface.Width;
                mediaState.ShowTitleInPill = false;
                w.InvalidatePill(exact: true);
                Pump(w.Dispatcher);
                w.RootElement.UpdateLayout();
                var compactHiddenW = w.Surface.Width;
                Require(compactHiddenW < compactFullW);
                Require(w.PillWidth == compactHiddenW);
                var compactClip = (RectangleGeometry)w.BgHost.Clip;
                Require(Math.Abs(compactClip.Rect.Width - (w.BgHost.ActualWidth > 0 ? w.BgHost.ActualWidth : compactHiddenW - 2)) < 1.5);

                // HoverExpanded width shrinks when hiding title & artist
                mediaState.ShowTitleInPill = true;
                mediaState.ShowArtistInPill = true;
                w.SetHoverExpanded(true, animate: false);
                w.RootElement.UpdateLayout();
                var expandedFullW = w.Surface.Width;

                mediaState.ShowArtistInPill = false;
                w.InvalidatePill(exact: true);
                Pump(w.Dispatcher);
                w.RootElement.UpdateLayout();
                var expandedNoArtistW = w.Surface.Width;
                Require(expandedNoArtistW < expandedFullW);

                mediaState.ShowTitleInPill = false;
                w.InvalidatePill(exact: true);
                Pump(w.Dispatcher);
                w.RootElement.UpdateLayout();
                var expandedMinimalW = w.Surface.Width;
                Require(expandedMinimalW < expandedNoArtistW);
                Require(w.PillWidth == expandedMinimalW);
                var expandedClip = (RectangleGeometry)w.BgHost.Clip;
                Require(Math.Abs(expandedClip.Rect.Width - (w.BgHost.ActualWidth > 0 ? w.BgHost.ActualWidth : expandedMinimalW - 2)) < 1.5);
            }
            finally
            {
                w.Close();
                Motion.Refresh(userReduce: !wasMotion);
            }

            // MediaSettingsSection contains both toggles with expected labels/automation ids and binds immediately
            var store = new SettingsStore { ReadOnly = true };
            store.Save("media", new MediaSettings());
            store.Save("general", new GeneralSettings());
            var cfg = store.Get<MediaSettings>("media");
            var mod = new MediaModule();
            var testShell = new TestNotificationsShell();
            var ctx = new ModuleContext
            {
                Bus = new EventBus(app.Dispatcher),
                Settings = store,
                Hotkeys = null!,
                Shortcuts = null!,
                Sounds = null!,
                Shell = testShell,
                Dispatcher = app.Dispatcher,
                Cards = new Registry<CardDescriptor>(),
                Tabs = new Registry<TabDescriptor>(),
                SettingsSections = new Registry<SettingsSectionDescriptor>(),
                Segments = new Registry<SegmentDescriptor>(),
                Search = new Registry<SearchSource>(),
            };
            mod.Initialize(ctx);
            var page = (StackPanel)MediaSettingsSection.Create(mod, cfg);
            var toggles = new List<System.Windows.Controls.CheckBox>();
            void Collect(DependencyObject parent)
            {
                foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
                {
                    if (child is System.Windows.Controls.CheckBox cb) toggles.Add(cb);
                    Collect(child);
                }
            }
            Collect(page);
            var titleToggle = toggles.Single(t => System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "media-show-title-in-pill");
            var artistToggle = toggles.Single(t => System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "media-show-artist-in-pill");
            Require(System.Windows.Automation.AutomationProperties.GetName(titleToggle) == Loc.T("settings.media.show_title"));
            Require(System.Windows.Automation.AutomationProperties.GetName(artistToggle) == Loc.T("settings.media.show_artist"));
            Require(titleToggle.IsChecked == true && artistToggle.IsChecked == true);

            var beforeCalls = testShell.ExactPillInvalidations;
            titleToggle.IsChecked = false;
            artistToggle.IsChecked = false;
            Require(!cfg.ShowTitleInPill && !cfg.ShowArtistInPill);
            Require(testShell.ExactPillInvalidations >= beforeCalls + 2);
            var seg = (StackPanel)ctx.Segments.Find("media.compact")!.Factory();
            Require(((TextBlock)seg.Children[1]).Visibility == Visibility.Collapsed);
            Require(((Grid)seg.Children[0]).Visibility == Visibility.Visible);
            var pillSeg = (StackPanel)ctx.Segments.Find("media.pill")!.Factory();
            // While synced lyrics are active and ShowLyricsInPill is on, Pill shows the lyric line; turning off ShowLyricsInPill reveals the hidden-title state
            Require(((Grid)pillSeg.Children[0]).Visibility == Visibility.Visible);
            Require(((TextBlock)pillSeg.Children[1]).Visibility == Visibility.Visible);
            Require(((TextBlock)pillSeg.Children[2]).Visibility == Visibility.Collapsed);
            cfg.ShowLyricsInPill = false;
            Require(((TextBlock)pillSeg.Children[1]).Visibility == Visibility.Collapsed);
            Require(((TextBlock)pillSeg.Children[2]).Visibility == Visibility.Collapsed);
        });
    }

    static void MediaAppVolumeChecks()
    {
        // 1. Audio session matching scores
        Require(MediaVolumeCom.MatchScore("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "Media Player",
            "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "Microsoft.Media.Player", null) == 100);
        Require(MediaVolumeCom.MatchScore("308046B0AF4A39CB", "Firefox", null, "firefox", null) >= 75);
        Require(MediaVolumeCom.MatchScore("Chrome._crx_cinhimbnkkaeohfgghhklpknlkffjgod", "YouTube Music", null, "chrome", null) >= 80);
        Require(MediaVolumeCom.MatchScore("Spotify.exe", "Spotify", null, "spotify", null) >= 75);
        Require(MediaVolumeCom.MatchScore("Spotify.exe", "Spotify", null, "discord", null) == 0);
        Require(MediaVolumeCom.MatchScore("", "", null, "spotify", null) == 0);

        // 2. ReadOnly seed, state clamping/muting, MediaCard ICardHeaderAction & MediaTab AppVolumeButton
        WpfTestApp.Run(app =>
        {
            var store = new SettingsStore { ReadOnly = true };
            store.Save("media", new MediaSettings());
            store.Save("general", new GeneralSettings());
            var seeded = new MediaModule();
            var ctx = new ModuleContext
            {
                Bus = new EventBus(app.Dispatcher),
                Settings = store,
                Hotkeys = null!,
                Shortcuts = null!,
                Sounds = null!,
                Shell = new TestNotificationsShell(),
                Dispatcher = app.Dispatcher,
                Cards = new Registry<CardDescriptor>(),
                Tabs = new Registry<TabDescriptor>(),
                SettingsSections = new Registry<SettingsSectionDescriptor>(),
                Segments = new Registry<SegmentDescriptor>(),
                Search = new Registry<SearchSource>(),
            };
            seeded.Initialize(ctx);

            var cardDesc = ctx.Cards.Find("media")!;
            var card = (MediaCard)cardDesc.Factory();
            var headerBtn = ((ICardHeaderAction)card).CreateHeaderAction() as AppVolumeButton;
            Require(headerBtn is not null && headerBtn.Visibility == Visibility.Visible);
            var cardState = (MediaState)card.DataContext;
            Require(cardState.HasAppVolume && cardState.AppVolumeLevel == 72 && !cardState.IsAppMuted);

            // Clamping, stepping, and muting via MediaState -> MediaModule
            cardState.SetAppVolume(142);
            Require(cardState.AppVolumeLevel == 100 && cardState.AppVolumeText == "100%");
            cardState.StepAppVolume(-15);
            Require(cardState.AppVolumeLevel == 85);
            cardState.ToggleAppMute();
            Require(cardState.IsAppMuted && cardState.AppVolumeGlyph == "\uE74F");
            cardState.SetAppVolume(40);
            Require(!cardState.IsAppMuted && cardState.AppVolumeLevel == 40 && cardState.AppVolumeGlyph == "\uE767");

            // Unavailable guard
            cardState.HasAppVolume = false;
            cardState.AppVolumeLevel = 0;
            Require(cardState.AppVolumeText == "--");
            cardState.SetAppVolume(50);
            cardState.StepAppVolume(5);
            cardState.ToggleAppMute();
            Require(cardState.AppVolumeLevel == 0 && !cardState.IsAppMuted);
            cardState.HasAppVolume = true;
            cardState.SetAppVolume(72);

            cardState.HasSession = false;
            Require(headerBtn!.Visibility == Visibility.Collapsed);
            cardState.HasSession = true;
            Require(headerBtn.Visibility == Visibility.Visible);

            var tabDesc = ctx.Tabs.Find("media")!;
            var tab = (MediaTab)tabDesc.Factory();
            tab.Measure(new Size(712, 380));
            tab.Arrange(new Rect(0, 0, 712, 380));
            tab.UpdateLayout();
            Require(tab.FindName("AppVolDefault") is AppVolumeButton);
            Require(tab.FindName("AppVolLyrics") is AppVolumeButton);
            var outline = MyIsland.Shell.Diagnostics.Outline.Of(tab);
            Require(outline.Contains("[Toggle] \"" + Loc.T("media.app_vol_name") + "\"", StringComparison.Ordinal));
        });
    }

    static void ChatAppMatchingAndToastXml()
    {
        var cfg = new NotificationSettings();
        cfg.EnsureDefaultChatApps();
        Require(cfg.ChatApps.Count == 6);
        Require(cfg.ChatPopupSeconds == 5);
        Require(!cfg.ShowAllWindowsNotifications);

        // AUMID matching (case-insensitive)
        Require(ChatAppMatcher.Match("Zalo.Desktop", "Zalo", cfg.ChatApps)?.Id == "zalo");
        Require(ChatAppMatcher.Match("zalo.pc.app", "", cfg.ChatApps)?.Id == "zalo");
        Require(ChatAppMatcher.Match("Telegram.TelegramDesktop", "Telegram Desktop", cfg.ChatApps)?.Id == "telegram");
        Require(ChatAppMatcher.Match("com.squirrel.discord.discord", "", cfg.ChatApps)?.Id == "discord");
        Require(ChatAppMatcher.Match("MSTeams_8wekyb3d8bbwe!MSTeams", "Microsoft Teams", cfg.ChatApps)?.Id == "teams");
        Require(ChatAppMatcher.Match("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App", "WhatsApp", cfg.ChatApps)?.Id == "whatsapp");
        Require(ChatAppMatcher.Match("FACEBOOK.317180B0BB486_8xx8rvfyw5nnt!App", "Messenger", cfg.ChatApps)?.Id == "messenger");
        Require(ChatAppMatcher.Match("Windows.SystemToast.AudioTroubleshooter", "Audio", cfg.ChatApps) is null);
        Require(ChatAppMatcher.Match("MyIsland", "MyIsland", cfg.ChatApps) is null);

        // Browser-delivered chat notifications via XML Payload (Chrome, Edge, Cốc Cốc, Opera)
        var chromeMessengerXml = """
            <toast launch="https://www.messenger.com/t/12345">
              <visual>
                <binding template="ToastGeneric">
                  <text>Minh Anh</text>
                  <text>Tối nay họp nhé</text>
                  <text placement="attribution">messenger.com</text>
                </binding>
              </visual>
            </toast>
            """;
        Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfg.ChatApps, chromeMessengerXml)?.Id == "messenger");
        Require(ChatAppMatcher.IsBrowserHandler("Chrome", "Google Chrome"));

        var parsedBrowser = WindowsChatNotificationListener.ParseToastPayload(chromeMessengerXml);
        Require(parsedBrowser.Sender == "Minh Anh");
        Require(parsedBrowser.Body == "Tối nay họp nhé");

        var coccocZaloXml = """
            <toast>
              <visual>
                <binding template="ToastGeneric">
                  <image placement="appLogoOverride" src="https://chat.zalo.me/favicon.ico"/>
                  <text>Lan Chi</text>
                  <text>Đã gửi file</text>
                  <text placement="attribution">chat.zalo.me</text>
                </binding>
              </visual>
            </toast>
            """;
        Require(ChatAppMatcher.Match("CocCoc", "Cốc Cốc", cfg.ChatApps, coccocZaloXml)?.Id == "zalo");
        Require(ChatAppMatcher.IsBrowserHandler("CocCoc", "Cốc Cốc"));

        var edgeWhatsappXml = """
            <toast>
              <visual>
                <binding template="ToastGeneric">
                  <text>Team Group</text>
                  <text>Ping!</text>
                  <text placement="attribution">web.whatsapp.com</text>
                </binding>
              </visual>
            </toast>
            """;
        Require(ChatAppMatcher.Match("MSEdge", "Microsoft Edge", cfg.ChatApps, edgeWhatsappXml)?.Id == "whatsapp");
        Require(ChatAppMatcher.IsBrowserHandler("MSEdge", "Microsoft Edge"));

        var operaDiscordXml = """
            <toast>
              <visual>
                <binding template="ToastGeneric" branding="none">
                  <text>General Chat</text>
                  <text>Hello</text>
                </binding>
              </visual>
              <actions>
                <action content="Open" arguments="https://discord.com/channels/1/2"/>
              </actions>
            </toast>
            """;
        Require(ChatAppMatcher.Match("OperaStable", "Opera", cfg.ChatApps, operaDiscordXml)?.Id == "discord");
        Require(ChatAppMatcher.IsBrowserHandler("OperaStable", "Opera"));

        // Additional browser domain & PWA shortcut checks (case-insensitive)
        var fbXml = """
            <toast launch="0|0|Default|Chrome|0|https://WWW.FACEBOOK.COM/|p#1">
              <visual><binding template="ToastGeneric"><text>Tuấn Kiệt</text><text>Alo</text><text placement="attribution">FB.COM</text></binding></visual>
            </toast>
            """;
        Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfg.ChatApps, fbXml)?.Id == "messenger");
        Require(ChatAppMatcher.Match("Chrome._crx_mdmkkicfmmkgmpkmkdikhlbggogpicma", "", cfg.ChatApps,
            "<toast><visual><binding><text>Minh Anh</text><text>Hi</text><text placement=\"attribution\">WWW.MESSENGER.COM</text></binding></visual></toast>")?.Id == "messenger");
        Require(ChatAppMatcher.IsBrowserHandler("Chrome._crx_mdmkkicfmmkgmpkmkdikhlbggogpicma", ""));
        Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfg.ChatApps,
            "<toast><visual><binding><text>Telegram</text><text>Ping</text><text placement=\"attribution\">WEB.TELEGRAM.ORG</text></binding></visual></toast>")?.Id == "telegram");
        Require(ChatAppMatcher.Match("MSEdge", "Microsoft Edge", cfg.ChatApps,
            "<toast><visual><binding><text>Teams</text><text>Meeting</text><text placement=\"attribution\">TEAMS.MICROSOFT.COM</text></binding></visual></toast>")?.Id == "teams");

        // Real Chrome Messenger toast payload format (including .tmp appLogoOverride)
        var realChromeTmp = Path.Combine(Path.GetTempPath(), $"myisland-chrome-{Guid.NewGuid():N}.tmp");
        try
        {
            // Minimal valid 1x1 PNG bytes inside .tmp file
            File.WriteAllBytes(realChromeTmp, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            var realChromeXml = $"""
                <toast launch="0|0|Default|Chrome|0|https://www.messenger.com/|p#https://www.messenger.com/#1m">
                  <visual>
                    <binding template="ToastGeneric">
                      <text>Messenger</text>
                      <text>cr7 đến thần đằng Cầu Lông: 🤡</text>
                      <text placement="attribution">www.messenger.com</text>
                      <image placement="appLogoOverride" src="{realChromeTmp}" hint-crop="none"/>
                    </binding>
                  </visual>
                </toast>
                """;
            Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfg.ChatApps, realChromeXml)?.Id == "messenger");
            var parsedReal = WindowsChatNotificationListener.ParseToastPayload(realChromeXml);
            Require(parsedReal.Sender == "Messenger");
            Require(parsedReal.Body == "cr7 đến thần đằng Cầu Lông: 🤡");
            Require(parsedReal.LogoSrc == realChromeTmp);
            var tmpImg = NotifyIcons.LoadAsync(realChromeTmp).GetAwaiter().GetResult();
            Require(tmpImg is not null);
        }
        finally { try { File.Delete(realChromeTmp); } catch { } }

        // Custom user-added rule matches both PrimaryId and Payload XML
        cfg.ChatApps.Add(new ChatAppRule { Id = "slack", DisplayName = "Slack", Enabled = true, MatchTerms = ["slack"] });
        Require(ChatAppMatcher.Match("com.tinyspeck.slackdesktop", "Slack", cfg.ChatApps)?.Id == "slack");
        Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfg.ChatApps, "<toast><visual><binding><text>Channel</text><text placement=\"attribution\">app.slack.com</text></binding></visual></toast>")?.Id == "slack");

        cfg.ChatApps.First(a => a.Id == "zalo").Enabled = false;
        Require(ChatAppMatcher.Match("Zalo.Desktop", "Zalo", cfg.ChatApps) is null);
        Require(ChatAppMatcher.Match("CocCoc", "Cốc Cốc", cfg.ChatApps, coccocZaloXml) is null);

        // Baseline Id + UTC FileTime logic (never skewed by local timezone e.g. UTC+7)
        var nowUtc = DateTime.UtcNow;
        var nowFileTime = nowUtc.ToFileTimeUtc();
        var freshArrival = nowUtc.AddSeconds(-10).ToFileTimeUtc();
        var staleArrival = nowUtc.AddSeconds(-300).ToFileTimeUtc();
        Require(!WindowsChatNotificationListener.IsNewWpnRow(100, 100, freshArrival, nowFileTime));
        Require(!WindowsChatNotificationListener.IsNewWpnRow(99, 100, freshArrival, nowFileTime));
        Require(WindowsChatNotificationListener.IsNewWpnRow(101, 100, freshArrival, nowFileTime));
        Require(!WindowsChatNotificationListener.IsNewWpnRow(101, 100, staleArrival, nowFileTime));
        Require(WindowsChatNotificationListener.IsNewWpnRow(101, 100, 0, nowFileTime));

        var xml = """
            <toast>
              <visual>
                <binding template="ToastGeneric">
                  <image placement="appLogoOverride" src="C:\nonexistent\avatar.png"/>
                  <text>Minh Anh</text>
                  <text>Alo bạn ơi</text>
                  <text>Chiều nay 5h nhé</text>
                </binding>
              </visual>
            </toast>
            """;
        var (sender, body, logo) = WindowsChatNotificationListener.ParseToastXml(xml);
        Require(sender == "Minh Anh");
        Require(body == "Alo bạn ơi\nChiều nay 5h nhé");
        Require(logo == @"C:\nonexistent\avatar.png");
    }

    static void InPlaceWpnUpdateAndBrowserDetection()
    {
        var cfg = new NotificationSettings();
        cfg.EnsureDefaultChatApps();

        // In-place update helper & composite dedupe key checks
        var nowUtc = DateTime.UtcNow;
        var nowFt = nowUtc.ToFileTimeUtc();
        var oldFt = nowUtc.AddSeconds(-40).ToFileTimeUtc();
        var newFt = nowUtc.AddSeconds(-5).ToFileTimeUtc();
        var staleFt = nowUtc.AddSeconds(-300).ToFileTimeUtc();

        Require(!WindowsChatNotificationListener.IsNewOrUpdatedWpnRow(100, 100, oldFt, oldFt, nowFt));
        Require(WindowsChatNotificationListener.IsNewOrUpdatedWpnRow(100, 100, newFt, oldFt, nowFt)); // same Id, newer ArrivalTime
        Require(!WindowsChatNotificationListener.IsNewOrUpdatedWpnRow(100, 100, staleFt, oldFt.CompareTo(staleFt) > 0 ? 0 : oldFt, nowFt));
        Require(WindowsChatNotificationListener.IsNewOrUpdatedWpnRow(101, 100, newFt, oldFt, nowFt));

        var key1 = WindowsChatNotificationListener.BuildWpnDedupeKey(42, oldFt, "<toast><text>Hi</text></toast>");
        var key2 = WindowsChatNotificationListener.BuildWpnDedupeKey(42, newFt, "<toast><text>Hi again</text></toast>");
        var key3 = WindowsChatNotificationListener.BuildWpnDedupeKey(42, newFt + 10_000_000L, "<toast><text>Hi again</text></toast>");
        Require(key1 != key2 && key2 != key3);

        // Metadata (attribution/launch) wins over message body mentioning another chat app
        var messengerMentioningZalo = """
            <toast launch="0|0|Default|Chrome|0|https://www.messenger.com/|p#1">
              <visual>
                <binding template="ToastGeneric">
                  <text>Hoàng Nam</text>
                  <text>Nhắn qua zalo giúp mình nhé</text>
                  <text placement="attribution">www.messenger.com</text>
                </binding>
              </visual>
            </toast>
            """;
        Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfg.ChatApps, messengerMentioningZalo)?.Id == "messenger");

        // All required domains (case-insensitive) across Chrome, Edge, Cốc Cốc, Opera, and Chrome._crx_ web apps
        var browserDomainCases = new (string PrimaryId, string DisplayName, string Domain, string ExpectedApp)[]
        {
            ("Chrome", "Google Chrome", "MESSENGER.COM", "messenger"),
            ("MSEdge", "Microsoft Edge", "Facebook.Com", "messenger"),
            ("CocCoc", "Cốc Cốc", "FB.COM", "messenger"),
            ("OperaStable", "Opera", "CHAT.ZALO.ME", "zalo"),
            ("Chrome._crx_pfboblefjcgdjicmnffhdgionmgcdmne", "", "WEB.WHATSAPP.COM", "whatsapp"),
            ("MSEdge._crx_abc", "Edge Web App", "Web.Telegram.Org", "telegram"),
            ("CocCoc", "Cốc Cốc", "DISCORD.COM", "discord"),
        };
        foreach (var c in browserDomainCases)
        {
            var payload = $"<toast><visual><binding template=\"ToastGeneric\"><text>Sender</text><text>Body</text><text placement=\"attribution\">{c.Domain}</text></binding></visual></toast>";
            Require(ChatAppMatcher.Match(c.PrimaryId, c.DisplayName, cfg.ChatApps, payload)?.Id == c.ExpectedApp);
        }

        // Real SQLite WAL database test: baseline seeding + 2nd & 3rd consecutive in-place updates on same Id
        var tmp = Path.Combine(Path.GetTempPath(), "myisland-wpn-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var dbPath = Path.Combine(tmp, "wpndatabase.db");
            ExecSqlite(dbPath, """
                PRAGMA journal_mode=WAL;
                CREATE TABLE NotificationHandler (RecordId INTEGER PRIMARY KEY, PrimaryId TEXT, ParentId TEXT);
                CREATE TABLE HandlerAssets (HandlerId INTEGER, AssetKey TEXT, AssetValue TEXT);
                CREATE TABLE Notification ([Order] INTEGER, Id INTEGER PRIMARY KEY, HandlerId INTEGER, Type TEXT, PayloadType TEXT, Payload BLOB, Tag TEXT, [Group] TEXT, ArrivalTime INTEGER);
                INSERT INTO NotificationHandler (RecordId, PrimaryId, ParentId) VALUES (1, 'Chrome', 'Chrome');
                INSERT INTO HandlerAssets (HandlerId, AssetKey, AssetValue) VALUES (1, 'DisplayName', 'Google Chrome');
                """);

            // Insert 110 historical notifications before startup (must NEVER fire on startup)
            var histBaseFt = nowUtc.AddMinutes(-5).ToFileTimeUtc();
            for (var i = 1; i <= 110; i++)
            {
                var payload = $"<toast><visual><binding template=\"ToastGeneric\"><text>Old {i}</text><text>History</text><text placement=\"attribution\">www.messenger.com</text></binding></visual></toast>";
                ExecSqlite(dbPath,
                    $"INSERT INTO Notification ([Order], Id, HandlerId, Type, PayloadType, Payload, ArrivalTime) VALUES ({i}, {i}, 1, 'toast', 'Xml', X'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(payload))}', {histBaseFt + i});");
            }

            var received = new List<ChatNotificationEvent>();
            WpfTestApp.Run(app =>
            {
                var disp = app.Dispatcher;
                var bus = new EventBus(disp);
                bus.Subscribe<ChatNotificationEvent>(ev => received.Add(ev));

                using var listener = new WindowsChatNotificationListener(
                    bus,
                    () => cfg.ChatApps,
                    () => true,
                    () => false,
                    () => false,
                    disp,
                    () => false,
                    () => false,
                    wpnDir: tmp);

                Require(listener.StartWpnDatabaseFallback());
                Require(listener.InitialMaxId == 110);
                Require(listener.InitialMaxArrivalTime == histBaseFt + 110);
                listener.PollWpnChangesForTest();
                disp.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Require(received.Count == 0);

                // Message 1: new row Id = 111
                var t1 = DateTime.UtcNow.AddSeconds(-4).ToFileTimeUtc();
                var xml1 = "<toast><visual><binding template=\"ToastGeneric\"><text>Minh Anh</text><text>Tin nhắn 1</text><text placement=\"attribution\">www.messenger.com</text></binding></visual></toast>";
                ExecSqlite(dbPath,
                    $"INSERT INTO Notification ([Order], Id, HandlerId, Type, PayloadType, Payload, ArrivalTime) VALUES (111, 111, 1, 'toast', 'Xml', X'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(xml1))}', {t1});");
                listener.PollWpnChangesForTest();
                disp.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Require(received.Count == 1);
                Require(received[0].AppId == "messenger" && received[0].Sender == "Minh Anh" && received[0].Message == "Tin nhắn 1");

                // Message 2: In-place update on SAME Id = 111 (Notification.tag) with new ArrivalTime & Payload
                var t2 = DateTime.UtcNow.AddSeconds(-2).ToFileTimeUtc();
                var xml2 = "<toast><visual><binding template=\"ToastGeneric\"><text>Minh Anh</text><text>Tin nhắn 2</text><text placement=\"attribution\">www.messenger.com</text></binding></visual></toast>";
                ExecSqlite(dbPath,
                    $"UPDATE Notification SET ArrivalTime = {t2}, Payload = X'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(xml2))}' WHERE Id = 111;");
                listener.PollWpnChangesForTest();
                disp.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Require(received.Count == 2);
                Require(received[1].Message == "Tin nhắn 2");

                // Message 3: Another consecutive in-place update on SAME Id = 111 with even identical text & newer ArrivalTime
                var t3 = DateTime.UtcNow.AddSeconds(-1).ToFileTimeUtc();
                ExecSqlite(dbPath, $"UPDATE Notification SET ArrivalTime = {t3} WHERE Id = 111;");
                listener.PollWpnChangesForTest();
                disp.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Require(received.Count == 3);
                Require(received[2].Message == "Tin nhắn 2");
            });
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    static void StartupBadgeNoAccumulationAndTabReset()
    {
        WpfTestApp.Run(app =>
        {
            var store = new SettingsStore { ReadOnly = true };
            store.Save("notifications", new NotificationSettings());
            store.Save("notifications.local", new NotificationLocalSettings { Muted = false });
            store.Save("sounds", new SoundSettings());
            var oldItems = Enumerable.Range(1, 150)
                .Select(i => new SavedNote
                {
                    Id = $"old-{i}",
                    App = "Messenger",
                    Title = $"Old {i}",
                    Body = "From previous session",
                    Created = DateTime.Now.AddHours(-i),
                    Read = false, // Even if saved unread on disk, startup must NOT show 99+
                    IsChatMessage = true,
                    ChatAppId = "messenger",
                    ChatAccentHex = "#0084FF",
                })
                .ToList();
            store.Save("notifications.history", new NotificationHistory { Items = oldItems });

            var shell = new TestNotificationsShell();
            var bus = new EventBus(app.Dispatcher);
            var ctx = new ModuleContext
            {
                Bus = bus,
                Settings = store,
                Hotkeys = null!,
                Shortcuts = null!,
                Sounds = new Sounds(store),
                Shell = shell,
                Dispatcher = app.Dispatcher,
                Cards = new Registry<CardDescriptor>(),
                Tabs = new Registry<TabDescriptor>(),
                SettingsSections = new Registry<SettingsSectionDescriptor>(),
                Segments = new Registry<SegmentDescriptor>(),
                Search = new Registry<SearchSource>(),
            };

            using var mod = new NotificationsModule();
            mod.Initialize(ctx);
            mod.State.Items.Clear(); // Discard ReadOnly snapshot demo seed before testing Load()
            mod.State.Toast = null;
            mod.Load();

            // 1. Pre-existing history does NOT inflate bell badge to 99+
            Require(mod.State.Items.Count == 150);
            Require(!mod.State.HasUnread);
            Require(mod.State.UnreadText == "0");

            // 2. Filtered-out app does NOT increment badge; valid chat notification increments badge to 1
            mod.Config.ChatApps.First(a => a.Id == "zalo").Enabled = false;
            mod.OnChatNotification(new ChatNotificationEvent("z1", "zalo", "Zalo", "#0068FF", "Blocked", "Hidden", null, null, DateTimeOffset.UtcNow));
            Require(!mod.State.HasUnread && mod.State.UnreadText == "0");

            mod.OnChatNotification(new ChatNotificationEvent("m1", "messenger", "Messenger", "#0084FF", "Minh Anh", "Tin mới 1", null, null, DateTimeOffset.UtcNow));
            mod.OnChatNotification(new ChatNotificationEvent("m2", "messenger", "Messenger", "#0084FF", "Minh Anh", "Tin mới 2", null, null, DateTimeOffset.UtcNow));
            Require(mod.State.HasUnread);
            Require(mod.State.UnreadText == "2");

            // 3. Opening the Notifications tab immediately resets badge to 0
            shell.SelectTab(NotificationsModule.TabId);
            Require(!mod.State.HasUnread);
            Require(mod.State.UnreadText == "0");

            // 4. Clear all empties the session history list
            mod.Clear();
            Require(mod.State.Items.Count == 0);
            Require(mod.State.IsEmpty);
            Require(!mod.State.HasUnread);
            Require(mod.State.UnreadText == "0");
        });
    }

    static void SelectiveNativeBannerSuppression()
    {
        var cfg = new NotificationSettings();
        Require(cfg.SuppressWindowsChatBanner);
        Require(cfg.SuppressZaloNativePopup);

        // Selective suppression: only when setting is ON and notification is a valid chat notification (never for system alerts)
        Require(WindowsChatNotificationListener.ShouldSuppressWindowsBanner(suppressSettingEnabled: true, isChatNotification: true));
        Require(!WindowsChatNotificationListener.ShouldSuppressWindowsBanner(suppressSettingEnabled: true, isChatNotification: false));
        Require(!WindowsChatNotificationListener.ShouldSuppressWindowsBanner(suppressSettingEnabled: false, isChatNotification: true));

        // Windows 10 toast banner window detection (ShellExperienceHost.exe + CoreWindow + localized title + bottom corner)
        Require(WindowsChatNotificationListener.IsWindowsToastBannerWindow(
            @"C:\Windows\SystemApps\ShellExperienceHost_cw5n1h2txyewy\ShellExperienceHost.exe",
            "Windows.UI.Core.CoreWindow",
            "New notification",
            isVisible: true,
            isCloaked: false,
            inBottomCorner: true));
        Require(WindowsChatNotificationListener.IsWindowsToastBannerWindow(
            "ShellExperienceHost.exe",
            "Windows.UI.Core.CoreWindow",
            "Thông báo mới",
            isVisible: true,
            isCloaked: false,
            inBottomCorner: true));

        // Rejects Action center, Start, non-corner, cloaked, or unrelated processes
        Require(!WindowsChatNotificationListener.IsWindowsToastBannerWindow(
            "ShellExperienceHost.exe", "Windows.UI.Core.CoreWindow", "Action center", isVisible: true, isCloaked: false, inBottomCorner: true));
        Require(!WindowsChatNotificationListener.IsWindowsToastBannerWindow(
            "ShellExperienceHost.exe", "Windows.UI.Core.CoreWindow", "New notification", isVisible: true, isCloaked: true, inBottomCorner: true));
        Require(!WindowsChatNotificationListener.IsWindowsToastBannerWindow(
            "ShellExperienceHost.exe", "Windows.UI.Core.CoreWindow", "New notification", isVisible: true, isCloaked: false, inBottomCorner: false));
        Require(!WindowsChatNotificationListener.IsWindowsToastBannerWindow(
            "explorer.exe", "Windows.UI.Core.CoreWindow", "New notification", isVisible: true, isCloaked: false, inBottomCorner: true));
    }

    static void ExecSqlite(string dbPath, string sql)
    {
        var rc = WindowsChatNotificationListener.WinSqlite.OpenReadWriteRaw(dbPath, out var db);
        if (rc != 0 || db == 0) throw new InvalidOperationException($"SQLite open failed: {rc}");
        try
        {
            // Split on semicolon only for simple test DDL/DML statements
            foreach (var raw in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (WindowsChatNotificationListener.WinSqlite.Prepare(db, raw + ";", out var stmt) != 0)
                    throw new InvalidOperationException($"SQLite prepare failed: {raw}");
                try { _ = WindowsChatNotificationListener.WinSqlite.Step(stmt); }
                finally { WindowsChatNotificationListener.WinSqlite.Finalize(stmt); }
            }
        }
        finally { WindowsChatNotificationListener.WinSqlite.Close(db); }
    }

    sealed class TestNotificationsShell : IShell
    {
        public int ExactPillInvalidations { get; private set; }
        public void InvalidatePill(bool exact = false) { if (exact) ExactPillInvalidations++; }
        string _activeTab = "home";
        public nint Hwnd => 0;
        public void AddHwndHook(HwndSourceHook hook) { }
        public string ActiveTab => _activeTab;
        public event Action<string>? TabChanged;
        public bool IsTabVisible(string tabId) => true;
        public void SelectTab(string tabId)
        {
            if (_activeTab == tabId) return;
            _activeTab = tabId;
            TabChanged?.Invoke(tabId);
        }
        public bool TryOpenPanel(string? tabId = null, int lingerMs = 0) { if (tabId is not null) SelectTab(tabId); return true; }
        public bool OpenPanelWithKeyboard(string? tabId = null) { if (tabId is not null) SelectTab(tabId); return true; }
        public void ClosePanel() { }
        public void OpenSettings(string? sectionId = null) { }
        public IDisposable? Peek(string glyph, string text, string brushKey, int ms = 4000) => null;
        public bool IsPinned => false;
        public bool IsGameMode => false;
        public bool IsIslandHovered => false;
        public event Action<bool>? IslandHoverChanged { add { } remove { } }
        public IDisposable HoldOpen() => new DummyDisposable();
        public IDisposable HideForCapture() => new DummyDisposable();
        public void SetExcludeFromCapture(bool exclude) { }
        public event Action? FileDragEntered { add { } remove { } }
        public event Action<string[]>? FilesDropped { add { } remove { } }
        sealed class DummyDisposable : IDisposable { public void Dispose() { } }
    }

    static void ZaloPopupUiaAndFiltering()
    {
        // Relaxed Electron filter: accepts WS_THICKFRAME/WS_MINIMIZEBOX/WS_MAXIMIZEBOX and exStyle=0; rejects cloaked, main window, non-corner, out-of-range
        const nint electronStyle = 0x00040000 | 0x00020000 | 0x00010000; // WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX
        Require(WindowsChatNotificationListener.IsZaloPopupWindowProperties(340, 100, electronStyle, 0, "Chrome_WidgetWin_1", isVisible: true, isCloaked: false, inBottomCorner: true, isMainWindow: false, mainAreaDip: 1000 * 700));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(340, 100, electronStyle, 0, "Chrome_WidgetWin_1", isVisible: false, isCloaked: false, inBottomCorner: true, isMainWindow: false));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(340, 100, electronStyle, 0, "Chrome_WidgetWin_1", isVisible: true, isCloaked: true, inBottomCorner: true, isMainWindow: false));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(340, 100, electronStyle, 0, "Chrome_WidgetWin_1", isVisible: true, isCloaked: false, inBottomCorner: false, isMainWindow: false));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(340, 100, electronStyle, 0, "Chrome_WidgetWin_1", isVisible: true, isCloaked: false, inBottomCorner: true, isMainWindow: true));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(960, 720, electronStyle, 0, "Chrome_WidgetWin_1", isVisible: true, isCloaked: false, inBottomCorner: true, isMainWindow: false));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(210, 100, 0, 0, "Chrome_WidgetWin_1"));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(340, 50, 0, 0, "Chrome_WidgetWin_1"));
        Require(!WindowsChatNotificationListener.IsZaloPopupWindowProperties(240, 160, 0, 0, "#32768"));

        // Bottom-corner monitor geometry check (1366x768)
        var mon = new WindowsChatNotificationListener.ZaloNative.RECT { Left = 0, Top = 0, Right = 1366, Bottom = 768 };
        Require(WindowsChatNotificationListener.IsInBottomCorner(new() { Left = 1000, Top = 620, Right = 1350, Bottom = 720 }, mon));
        Require(!WindowsChatNotificationListener.IsInBottomCorner(new() { Left = 500, Top = 300, Right = 840, Bottom = 420 }, mon)); // centered
        Require(!WindowsChatNotificationListener.IsInBottomCorner(new() { Left = 1000, Top = 20, Right = 1350, Bottom = 120 }, mon)); // top-right

        // UIA content formatting, signature dedupe, fallback, and privacy mode
        var (s1, b1, sig1) = WindowsChatNotificationListener.FormatZaloPopupContent(["Zalo", "Minh Anh", "Chiều nay 5h họp nhé"], "Zalo", privacyMode: false);
        Require(s1 == "Minh Anh" && b1 == "Chiều nay 5h họp nhé");
        var (s2, b2, sig2) = WindowsChatNotificationListener.FormatZaloPopupContent(["Zalo", "Minh Anh", "Tin nhắn mới thứ 2"], "Zalo", privacyMode: false);
        Require(s2 == "Minh Anh" && b2 == "Tin nhắn mới thứ 2" && sig2 != sig1);
        // Zalo PC trailing icon-font artifact "b" is stripped when real message text is present, without eating genuine 1-char messages
        var (sz, bz, _) = WindowsChatNotificationListener.FormatZaloPopupContent(["Bùi Lê Tùng Anh", "1 cái là đam mê", "b"], "Zalo", privacyMode: false);
        Require(sz == "Bùi Lê Tùng Anh" && bz == "1 cái là đam mê");
        var (sz2, bz2, _) = WindowsChatNotificationListener.FormatZaloPopupContent(["Bùi Lê Tùng Anh", "[Sticker]", "b"], "Zalo", privacyMode: false);
        Require(sz2 == "Bùi Lê Tùng Anh" && bz2 == "[Sticker]");
        var (szOne, bzOne, _) = WindowsChatNotificationListener.FormatZaloPopupContent(["Minh Anh", "b"], "Zalo", privacyMode: false);
        Require(szOne == "Minh Anh" && bzOne == "b");
        var (szPua, bzPua, _) = WindowsChatNotificationListener.FormatZaloPopupContent(["Minh Anh", "Khó lói", "\uE711"], "Zalo", privacyMode: false);
        Require(szPua == "Minh Anh" && bzPua == "Khó lói");
        var (sp, bp, sigP) = WindowsChatNotificationListener.FormatZaloPopupContent(["Minh Anh", "Bí mật"], "Zalo", privacyMode: true);
        Require(sp == "Zalo" && bp == "Có tin nhắn mới" && sigP == "Minh Anh\0Bí mật");
        var (sf, bf, _) = WindowsChatNotificationListener.FormatZaloPopupContent([], "Zalo", privacyMode: false);
        Require(sf == "Tin nhắn mới từ Zalo" && bf == "");
    }

    static void IconsFriendlyNamesAndGlancePriority()
    {
        // Friendly display names & AppsFolder icon resolution on Windows 10
        var snipName = NotifyIcons.ResolveFriendlyAppName("Microsoft.ScreenSketch_8wekyb3d8bbwe!App");
        if (snipName is not null)
        {
            Require(snipName.Equals("Snip & Sketch", StringComparison.OrdinalIgnoreCase)
                || snipName.Contains("Snip", StringComparison.OrdinalIgnoreCase));
            var snipIcon = NotifyIcons.ResolveChatIconAsync(null, "Microsoft.ScreenSketch_8wekyb3d8bbwe!App", "snip", snipName, null, null).GetAwaiter().GetResult();
            Require(snipIcon is not null);
        }

        // Morph Alert temporarily hides Media Glance (LyricsBarMode) while active, then restores Media Glance (Dark & Light)
        WpfTestApp.Run(app =>
        {
            foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
            {
                app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{theme}.xaml") };

                var w = new NotchWindow { Offscreen = true };
                w.InitHandle();
                var hotkeys = new HotkeyService(w.Source);
                var fg = new ForegroundWatcher();
                try
                {
                    var store = new SettingsStore { ReadOnly = true };
                    var gs = store.Get<GeneralSettings>("general");
                    var cards = new Registry<CardDescriptor>();
                    var tabs = new Registry<TabDescriptor>();
                    var sections = new Registry<SettingsSectionDescriptor>();
                    var segments = new Registry<SegmentDescriptor>();
                    var shortcuts = new Shortcuts(hotkeys, store);
                    var layout = new CardLayout(cards, gs);

                    var mediaState = new MediaState(new MediaModule())
                    {
                        HasSession = true,
                        IsPlaying = true,
                        Title = "Midnight City",
                        Artist = "M83",
                        HasSyncedLyrics = true,
                        CurrentLyricLine = "The night city grows",
                    };
                    segments.Register(new SegmentDescriptor("media.glance", SegmentSlot.Glance, 10, () => MediaSegments.Glance(mediaState)));

                    var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                    shell.Start();

                    var vm = (ShellViewModel)w.DataContext;

                    // 1. Music playing, no Morph Alert -> Media Glance (LyricsBarMode) is visible
                    Require(vm.ShowGlance);
                    Require(!w.IsMorphAlertActive);

                    // 2. Morph Alert arrives -> Media Glance hides temporarily while Surface morphs
                    var notifyState = new NotificationsState
                    {
                        Toast = new Note
                        {
                            Id = "chat-1",
                            App = "Zalo",
                            Title = "Minh Anh",
                            Body = "Đang họp chưa?",
                            IsChatMessage = true,
                            ChatAppId = "zalo",
                            ChatAccentHex = "#0068FF",
                            Priority = GlancePriority.ChatPopup,
                        },
                    };
                    var morphView = NotificationSegments.MorphAlert(notifyState);
                    Require(shell.SetMorphAlert(new MorphAlertRequest(morphView, "#0068FF", 5000, 5000)));
                    Require(w.IsMorphAlertActive);
                    Require(!vm.ShowGlance);

                    // 3. Morph Alert dismisses -> Media Glance is restored immediately
                    shell.SetMorphAlert(null);
                    Require(!w.IsMorphAlertActive);
                    Require(vm.ShowGlance);
                }
                finally
                {
                    fg.Dispose();
                    w.Close();
                }
            }
        });
    }

    static void NotificationFormatterAndBrandIconChecks()
    {
        // 1. Messenger on Chrome/Edge: splits "<Sender>: <Message>" and never repeats "Messenger"
        var msg = NotificationFormatter.Format("messenger", "Messenger", "Messenger", "cr7 đến thần đằng Cầu Lông: Bn tôi đâu r");
        Require(msg.Brand == NotificationBrand.Messenger);
        Require(msg.DisplayApp == "Messenger");
        Require(msg.DisplayTitle == "cr7 đến thần đằng Cầu Lông");
        Require(msg.DisplayBody == "Bn tôi đâu r");
        Require(msg.HasDisplayBody);

        var fbMsg = NotificationFormatter.Format("Chrome", "Google Chrome", "Facebook Messenger", "Minh Anh: Tối nay họp nhé");
        Require(fbMsg.Brand == NotificationBrand.Messenger);
        Require(fbMsg.DisplayApp == "Messenger");
        Require(fbMsg.DisplayTitle == "Minh Anh");
        Require(fbMsg.DisplayBody == "Tối nay họp nhé");

        // Generic Messenger alert without colon never repeats "Messenger" as both title and app label
        var msgGeneric = NotificationFormatter.Format("messenger", "Messenger", "Messenger", "Bạn có 2 tin nhắn mới");
        Require(msgGeneric.Brand == NotificationBrand.Messenger);
        Require(msgGeneric.DisplayApp == "Messenger");
        Require(!msgGeneric.DisplayTitle.Equals("Messenger", StringComparison.OrdinalIgnoreCase));
        Require(msgGeneric.DisplayBody == "Bạn có 2 tin nhắn mới");

        // Does not falsely split URLs on "https:"
        var msgUrl = NotificationFormatter.Format("messenger", "Messenger", "Messenger", "https://example.com/room");
        Require(!msgUrl.DisplayTitle.Equals("https", StringComparison.OrdinalIgnoreCase));
        Require(msgUrl.DisplayBody == "https://example.com/room");

        // Messenger 1-1 direct messages (Chrome, E2EE, legacy Store AUMID, m.me)
        var msgDm = NotificationFormatter.Format("messenger", "Messenger", "Messenger", "Lan Chi: Alo tối rảnh không");
        Require(msgDm.Brand == NotificationBrand.Messenger);
        Require(msgDm.DisplayTitle == "Lan Chi");
        Require(msgDm.DisplayBody == "Alo tối rảnh không");

        var msgE2ee = NotificationFormatter.Format("messenger", "Messenger", "Messenger", "Bạn có tin nhắn mới");
        Require(msgE2ee.Brand == NotificationBrand.Messenger);
        Require(msgE2ee.DisplayTitle == "Bạn có tin nhắn mới");
        Require(!msgE2ee.HasDisplayBody);

        var msgE2eeEn = NotificationFormatter.Format("messenger", "Messenger", "Messenger", "You have a new message");
        Require(msgE2eeEn.Brand == NotificationBrand.Messenger);
        Require(msgE2eeEn.DisplayTitle == "You have a new message");
        Require(!msgE2eeEn.HasDisplayBody);

        Require(NotificationFormatter.ResolveBrand("FACEBOOK.317180B0BB486_8xx8rvfyw5nnt!App", "", "Minh Anh") == NotificationBrand.Messenger);

        var cfgCheck = new NotificationSettings();
        cfgCheck.EnsureDefaultChatApps();
        Require(ChatAppMatcher.Match("FACEBOOK.317180B0BB486_8xx8rvfyw5nnt!App", "", cfgCheck.ChatApps)?.Id == "messenger");
        Require(ChatAppMatcher.Match("Chrome", "Google Chrome", cfgCheck.ChatApps,
            "<toast launch=\"0|0|Default|Chrome|0|https://m.me/minhanh|p#1\"><visual><binding><text>Messenger</text><text>Minh Anh: Hey</text></binding></visual></toast>")?.Id == "messenger");

        // Malformed XML with invalid control char and unescaped ampersand still extracts text via sanitizer + fallback
        var badXml = "<toast launch=\"https://www.messenger.com/\"><visual><binding><text>Messenger</text><text>Minh Anh: A & B\u0008 ok</text><text placement=\"attribution\">www.messenger.com</text></binding></visual></toast>";
        var parsedBad = WindowsChatNotificationListener.ParseToastPayload(badXml);
        Require(parsedBad.Sender == "Messenger");
        Require(parsedBad.Body.Contains("Minh Anh: A & B"));
        Require(parsedBad.Attribution.Count == 1 && parsedBad.Attribution[0] == "www.messenger.com");
        Require(parsedBad.UsedFallbackParser);

        // 2. Zalo PC multiline collapse + skipping duplicate/invisible/PUA lines + stripping duplicate "<Title>:" prefix
        var zaloMulti = NotificationFormatter.Format("zalo", "Zalo", "Minh Anh", "  xong rồi  \r\n\n  \uE711  \r\n  xong rồi  ");
        Require(zaloMulti.Brand == NotificationBrand.Zalo);
        Require(zaloMulti.DisplayApp == "Zalo");
        Require(zaloMulti.DisplayTitle == "Minh Anh");
        Require(zaloMulti.DisplayBody == "xong rồi");

        var zaloDup = NotificationFormatter.Format("com.vng.zalo", "Zalo", "Minh Anh", "Minh Anh: Chiều nay 5h họp nha\nĐừng quên file");
        Require(zaloDup.Brand == NotificationBrand.Zalo);
        Require(zaloDup.DisplayTitle == "Minh Anh");
        Require(zaloDup.DisplayBody == "Chiều nay 5h họp nha · Đừng quên file");

        // 3. Brand recognition across Messenger, Zalo, Discord, Telegram, WhatsApp, Chrome, System
        Require(NotificationFormatter.ResolveBrand("messenger", "Google Chrome", "Messenger") == NotificationBrand.Messenger);
        Require(NotificationFormatter.ResolveBrand("com.vng.zalo", "Zalo", "Lan Chi") == NotificationBrand.Zalo);
        Require(NotificationFormatter.ResolveBrand("com.squirrel.Discord.Discord", "Discord", "Hoàng Nam") == NotificationBrand.Discord);
        Require(NotificationFormatter.ResolveBrand("Telegram.TelegramDesktop", "Telegram", "Team") == NotificationBrand.Telegram);
        Require(NotificationFormatter.ResolveBrand("5319275A.WhatsAppDesktop", "WhatsApp", "Group") == NotificationBrand.WhatsApp);
        Require(NotificationFormatter.ResolveBrand("Chrome", "Google Chrome", "Download finished") == NotificationBrand.Chrome);
        Require(NotificationFormatter.ResolveBrand("Build", "Build", "Discord bot build failed") == NotificationBrand.System);

        // 4. Render vector logos, circular avatar + 14x14 brand badge, NotificationsTab & ChatPopup in Dark/Light themes
        WpfTestApp.Run(app =>
        {
            var avatarPx = new byte[16 * 16 * 4];
            for (var i = 0; i < avatarPx.Length; i += 4)
            {
                avatarPx[i] = 0xE8;
                avatarPx[i + 1] = 0x90;
                avatarPx[i + 2] = 0x30;
                avatarPx[i + 3] = 0xFF;
            }
            var avatarBmp = System.Windows.Media.Imaging.BitmapSource.Create(
                16, 16, 96, 96, PixelFormats.Bgra32, null, avatarPx, 16 * 4);
            avatarBmp.Freeze();

            foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
            {
                app.Resources.MergedDictionaries[0] = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{theme}.xaml"),
                };

                // Direct vector logos (36x36 list & 14x14 badge)
                foreach (var brand in new[] { NotificationBrand.Messenger, NotificationBrand.Zalo, NotificationBrand.Discord, NotificationBrand.Telegram, NotificationBrand.WhatsApp })
                {
                    var tile = ChatBrandIcons.CreateBrandLogo(brand, 36, cornerRadius: 10, isBadge: false);
                    tile.Measure(new Size(36, 36));
                    tile.Arrange(new Rect(0, 0, 36, 36));
                    var badge = ChatBrandIcons.CreateBrandLogo(brand, 14, isBadge: true);
                    badge.Measure(new Size(14, 14));
                    badge.Arrange(new Rect(0, 0, 14, 14));
                }

                // NotificationAvatarView: no-avatar Messenger + avatar+badge Discord
                var msgNote = new Note
                {
                    Id = "t-msg",
                    App = "Messenger",
                    Title = "Messenger",
                    Body = "cr7 đến thần đằng Cầu Lông: Bn tôi đâu r",
                    IsChatMessage = true,
                    ChatAppId = "messenger",
                    Priority = GlancePriority.ChatPopup,
                };
                var discordNote = new Note
                {
                    Id = "t-disc",
                    App = "Discord",
                    Title = "Hoàng Nam",
                    Body = "Ping!",
                    IsChatMessage = true,
                    ChatAppId = "discord",
                    HasSenderAvatar = true,
                    Icon = avatarBmp,
                    Priority = GlancePriority.ChatPopup,
                };

                var avatarOnlyBrand = new NotificationAvatarView { Note = msgNote, AvatarSize = 36, TileCornerRadius = 10, BadgeSize = 14 };
                avatarOnlyBrand.Measure(new Size(36, 36));
                avatarOnlyBrand.Arrange(new Rect(0, 0, 36, 36));
                Require(avatarOnlyBrand.Children.Count == 1);

                var avatarWithBadge = new NotificationAvatarView { Note = discordNote, AvatarSize = 36, TileCornerRadius = 10, BadgeSize = 14 };
                avatarWithBadge.Measure(new Size(36, 36));
                avatarWithBadge.Arrange(new Rect(0, 0, 36, 36));
                Require(avatarWithBadge.Children.Count == 3); // circular Image + 1px ring + 14x14 badge frame

                // MorphAlert renders cleanly within [230..390] width
                var st = new NotificationsState { Toast = msgNote, ChatBurstCount = 2 };
                var morph = NotificationSegments.MorphAlert(st);
                morph.Measure(new Size(NotchWindow.MorphMaxW - 2, 140));
                var morphW = Math.Clamp(Math.Ceiling(morph.DesiredSize.Width + 2), NotchWindow.MorphMinW, NotchWindow.MorphMaxW);
                morph.Measure(new Size(morphW - 2, 140));
                morph.Arrange(new Rect(0, 0, morphW - 2, Math.Max(NotchWindow.MorphMinH - 2, morph.DesiredSize.Height)));
                morph.UpdateLayout();
                Require(morph.Visibility == Visibility.Visible);
                Require(morphW is >= NotchWindow.MorphMinW and <= NotchWindow.MorphMaxW);
            }
        });
    }

    static void MorphAlertDisplayUiScaleAndCountdownChecks()
    {
        // 1. Model separation: Morph pop-up display omits app name & "Vừa xong" / "Just now", while NotificationsTab retains App · Thời gian
        var now = DateTime.Now;
        var messengerNote = new Note
        {
            Id = "m-sep-1",
            App = "Messenger",
            Title = "Messenger",
            Body = "Minh Anh: Tối nay đi cà phê nhé",
            IsChatMessage = true,
            ChatAppId = "messenger",
            Created = now,
        };
        var zaloNote = new Note
        {
            Id = "z-sep-1",
            App = "Zalo",
            Title = "Lan Chi",
            Body = ":))",
            IsChatMessage = true,
            ChatAppId = "zalo",
            Created = now,
        };

        // Tab model retains App · Time
        Require(messengerNote.CardMeta.StartsWith("Messenger · ", StringComparison.Ordinal));
        Require(zaloNote.CardMeta.StartsWith("Zalo · ", StringComparison.Ordinal));
        Require(NotificationFormatter.FormatHeaderMeta(zaloNote.DisplayApp, now, preferJustNow: true) == "Zalo · Vừa xong");

        // Morph pop-up model has NO app name and NO "Vừa xong" / "Just now"
        var msgMorphModel = NotificationFormatter.FormatMorphPopup(messengerNote, chatPrivacyMode: false, burstCount: 2);
        Require(msgMorphModel.SenderTitle == "Minh Anh");
        Require(msgMorphModel.MessageBody == "Tối nay đi cà phê nhé");
        Require(msgMorphModel.BurstText == "+2");
        Require(msgMorphModel.AccentHex == "#0084FF");
        Require(!msgMorphModel.SenderTitle.Contains("Messenger", StringComparison.OrdinalIgnoreCase));
        Require(!msgMorphModel.MessageBody.Contains("Vừa xong", StringComparison.OrdinalIgnoreCase));
        Require(!msgMorphModel.MessageBody.Contains("Just now", StringComparison.OrdinalIgnoreCase));

        var zaloMorphModel = NotificationFormatter.FormatMorphPopup(zaloNote, chatPrivacyMode: false, burstCount: 0);
        Require(zaloMorphModel.SenderTitle == "Lan Chi");
        Require(zaloMorphModel.MessageBody == ":))");
        Require(zaloMorphModel.BurstText is null);
        Require(zaloMorphModel.AccentHex == "#0068FF");
        Require(!zaloMorphModel.SenderTitle.Contains("Zalo", StringComparison.OrdinalIgnoreCase));
        Require(!zaloMorphModel.MessageBody.Contains("Vừa xong", StringComparison.OrdinalIgnoreCase));
        Require(!zaloMorphModel.MessageBody.Contains("Just now", StringComparison.OrdinalIgnoreCase));

        // 2. Morph Pill size + corner clip + safe margins across UiScale 0.85, 1.00, 1.20 + hover pause + burst + clean animation release
        WpfTestApp.Run(app =>
        {
            ThemeManager.Apply(new GeneralSettings { Theme = ThemeChoice.Dark });

            var w = new NotchWindow { Offscreen = true };
            w.InitHandle();
            var hotkeys = new HotkeyService(w.Source);
            var fg = new ForegroundWatcher();
            var wasMotion = Motion.Enabled;
            try
            {
                Motion.Refresh(userReduce: false); // enable animations to verify countdown start, hover pause, and clean release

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

                // Register a simulated Recording Live Activity segment whose priority can be toggled to 100
                var recordingActive = false;
                var recCompact = new Border { Width = 90, Height = 22, Visibility = Visibility.Collapsed };
                segments.Register(new SegmentDescriptor("capture.compact.left", SegmentSlot.CompactLeft, 5, () => recCompact));

                var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);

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

                using var notifMod = new NotificationsModule();
                notifMod.Initialize(ctx);
                notifMod.State.Items.Clear();
                notifMod.State.Toast = null;
                shell.SetMorphAlert(null);
                shell.Start();

                // Verify visual tree of MorphAlert contains no app name and no "Vừa xong"/"Just now"
                var shortVisual = NotificationSegments.MorphAlert(new NotificationsState { Toast = zaloNote });
                var (shortW, shortH) = w.MeasureMorphAlert(shortVisual);
                Require(shortW is >= NotchWindow.MorphMinW and <= 280); // short ":))" stays compact near 230 DIPs
                Require(shortH is >= NotchWindow.MorphMinH and <= 72);

                var longNote = new Note
                {
                    Id = "long-1",
                    App = "Discord",
                    Title = "Nhóm Thiết Kế Sản Phẩm MyIsland Windows Desktop Dynamic Island",
                    Body = "Đã cập nhật lại toàn bộ hệ thống Dynamic Island Biến hình trên pill chính, mọi người pull code về kiểm tra kỹ dark/light mode nhé.",
                    IsChatMessage = true,
                    ChatAppId = "discord",
                    Created = now,
                };
                var longVisual = NotificationSegments.MorphAlert(new NotificationsState { Toast = longNote, ChatBurstCount = 3 });
                var (longW, longH) = w.MeasureMorphAlert(longVisual);
                Require(longW >= 360 && longW <= NotchWindow.MorphMaxW);
                Require(longW > shortW);
                Require(longH is >= NotchWindow.MorphMinH and <= 74);

                // Pending notification with Approve / Deny Row 3 buttons
                var pendingNote = new Note
                {
                    Id = "pend-1",
                    App = "Claude Code",
                    Title = "Permission needed",
                    Body = "Run dotnet test?",
                    Pending = true,
                };
                pendingNote.Actions =
                [
                    new NoteAction { Owner = pendingNote, Id = "approve", Label = "Approve" },
                    new NoteAction { Owner = pendingNote, Id = "deny", Label = "Deny" },
                ];
                var pendingVisual = NotificationSegments.MorphAlert(new NotificationsState { Toast = pendingNote });
                var (pendW, pendH) = w.MeasureMorphAlert(pendingVisual);
                Require(pendW is >= NotchWindow.MorphMinW and <= NotchWindow.MorphMaxW);
                Require(pendH > shortH); // Row 3 buttons expand height cleanly

                // 3. UiScale 0.85, 1.00, 1.20 frame bounds, clip geometry, and safe margins
                foreach (var scale in new[] { 0.85, 1.00, 1.20 })
                {
                    var mb = NotchWindow.ComputeMorphAlertBounds(longW, longH, scale, 1920, 1080);
                    Require(mb.SideMarginDip >= 12);
                    Require(mb.BottomMarginDip >= 12);
                    Require(Math.Abs(mb.WidthDip - longW * scale) < 0.5);
                    Require(Math.Abs(mb.CornerRadiusDip - NotchWindow.MorphCornerR * scale) < 0.5);

                    w.SetUiScale(scale);
                    w.SetMorphAlert(new MorphAlertRequest(longVisual, "#5865F2", 5000, 5000), animate: false);
                    w.RootElement.Measure(new Size(NotchWindow.WinW, NotchWindow.WinH));
                    w.RootElement.Arrange(new Rect(0, 0, NotchWindow.WinW, NotchWindow.WinH));
                    w.RootElement.UpdateLayout();

                    Require(w.IsMorphAlertActive);
                    Require(w.Surface.CornerRadius == new CornerRadius(NotchWindow.MorphCornerR));
                    var bgClip = (RectangleGeometry)w.BgHost.Clip;
                    var morphClip = (RectangleGeometry)w.MorphAlertLayer.Clip;
                    Require(Math.Abs(bgClip.RadiusX - (NotchWindow.MorphCornerR - 1)) < 0.5);
                    Require(Math.Abs(morphClip.RadiusX - (NotchWindow.MorphCornerR - 1)) < 0.5);
                    Require(Math.Abs(bgClip.Rect.Width - morphClip.Rect.Width) < 0.5);
                    Require(Math.Abs(bgClip.Rect.Height - morphClip.Rect.Height) < 0.5);
                    w.ClearMorphAlert(animate: false);
                }

                w.SetUiScale(1.00);

                // 4. Burst +N, Hover pause/resume countdown, HoverExpanded suppression, and clean animation release
                notifMod.OnChatNotification(new ChatNotificationEvent("b1", "messenger", "Messenger", "#0084FF", "Minh Anh", "Tin 1", null, null, DateTimeOffset.UtcNow));
                Require(notifMod.State.Toast is not null && notifMod.State.ChatBurstCount == 0);
                notifMod.OnChatNotification(new ChatNotificationEvent("b2", "messenger", "Messenger", "#0084FF", "Minh Anh", "Tin 2", null, null, DateTimeOffset.UtcNow));
                Require(notifMod.State.ChatBurstCount == 1);
                notifMod.OnChatNotification(new ChatNotificationEvent("b3", "messenger", "Messenger", "#0084FF", "Minh Anh", "Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé.", null, null, DateTimeOffset.UtcNow));
                Require(notifMod.State.ChatBurstCount == 2);
                Require(w.IsMorphAlertActive);
                Require(w.MorphWidth >= 340);
                Require(w.MorphCountdownTrack.Visibility == Visibility.Visible);
                Require(w.MorphCountdownScale.HasAnimatedProperties);

                // Ensure rendered MorphAlert text blocks contain NO app name and NO "Vừa xong"/"Just now"
                w.RootElement.UpdateLayout();
                var renderedTexts = new List<string>();
                void CollectTexts(DependencyObject parent)
                {
                    if (parent is TextBlock tb && tb.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(tb.Text))
                        renderedTexts.Add(tb.Text);
                    for (int i = 0, n = VisualTreeHelper.GetChildrenCount(parent); i < n; i++)
                        CollectTexts(VisualTreeHelper.GetChild(parent, i));
                }
                CollectTexts(w.MorphAlertLayer);
                Require(renderedTexts.Contains("Minh Anh"));
                Require(renderedTexts.Contains("Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé."));
                Require(renderedTexts.Contains("+2"));
                Require(!renderedTexts.Any(t => t.Contains("Messenger", StringComparison.OrdinalIgnoreCase)));
                Require(!renderedTexts.Any(t => t.Contains("Vừa xong", StringComparison.OrdinalIgnoreCase) || t.Contains("Just now", StringComparison.OrdinalIgnoreCase)));

                // Hovering into morphed pill pauses countdown and does NOT expand to HoverExpanded
                shell.Hover(true);
                notifMod.OnIslandHoverChanged(true);
                Require(notifMod.IsToastPausedForTest);
                Require(!w.IsHoverExpanded);
                Require(!w.MorphCountdownScale.HasAnimatedProperties);

                // Leaving morphed pill resumes countdown cleanly
                shell.Hover(false);
                notifMod.OnIslandHoverChanged(false);
                Require(!notifMod.IsToastPausedForTest);
                Require(w.MorphCountdownScale.HasAnimatedProperties);

                // Dismissing releases all countdown animations immediately and collapses MorphAlertLayer after the 170ms EaseOutCubic settle
                notifMod.DismissTransientToast(notifMod.State.Toast!);
                Require(notifMod.State.Toast is null);
                Require(!w.IsMorphAlertActive);
                Require(!w.MorphCountdownScale.HasAnimatedProperties);
                var settleStart = Environment.TickCount64;
                while (w.IsAnimating && Environment.TickCount64 - settleStart < 1000)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    w.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    Thread.Sleep(16);
                }
                Require(!w.IsAnimating);
                Require(w.MorphAlertLayer.Visibility == Visibility.Collapsed);
                Require(!w.MorphCountdownScale.HasAnimatedProperties);

                // Recording Live Activity (Priority >= 100) prevents Morph Alert from covering recording controls
                recordingActive = true;
                PillSlot.SetPriority(recCompact, recordingActive ? 100 : 0);
                recCompact.Visibility = Visibility.Visible;
                Require(!shell.SetMorphAlert(new MorphAlertRequest(shortVisual, "#0068FF", 5000, 5000)));
                Require(!w.IsMorphAlertActive);

                // 6. Snapshot idle -> chat reuse sequence on NotchWindow must expand to full Discord width (>= 350 DIPs) and 2 lines
                recordingActive = false;
                recCompact.Visibility = Visibility.Collapsed;
                PillSlot.SetPriority(recCompact, 0);
                var askNote = new Note { Id = "ask-snap", App = "Claude Code", Title = "Permission needed", Body = "Run tests?", Pending = true };
                askNote.Actions = [new NoteAction { Owner = askNote, Id = "approve", Label = "Approve" }];
                notifMod.State.Items.Insert(0, askNote);
                notifMod.State.Toast = askNote;
                shell.SetMorphAlert(new MorphAlertRequest(NotificationSegments.MorphAlert(notifMod.State), null, 0, 0));
                w.RootElement.UpdateLayout();

                // Idle hides it (detaches MorphAlertHost.Content = null after collapse)
                notifMod.Dismiss(askNote);
                var s2 = Environment.TickCount64;
                while (w.IsAnimating && Environment.TickCount64 - s2 < 1000)
                {
                    var f = new System.Windows.Threading.DispatcherFrame();
                    w.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => f.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(f);
                    Thread.Sleep(16);
                }

                // Chat demo arrives after idle (reusing NotificationsModule's own _morphView via OnChatNotification)
                notifMod.OnChatNotification(new ChatNotificationEvent("disc-snap", "discord", "Discord", "#5865F2", "Hoàng Nam", "Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé.", null, null, DateTimeOffset.UtcNow));
                notifMod.OnChatNotification(new ChatNotificationEvent("disc-snap-2", "discord", "Discord", "#5865F2", "Hoàng Nam", "Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé.", null, null, DateTimeOffset.UtcNow));
                var s3 = Environment.TickCount64;
                while (w.IsAnimating && Environment.TickCount64 - s3 < 1000)
                {
                    var f = new System.Windows.Threading.DispatcherFrame();
                    w.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => f.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(f);
                    Thread.Sleep(16);
                }
                w.RootElement.UpdateLayout();
                if (w.Surface.ActualWidth < 340)
                    throw new InvalidOperationException($"Expected Surface.ActualWidth >= 340 after morph, got {w.Surface.ActualWidth} (MorphWidth={w.MorphWidth})");
            }
            finally
            {
                Motion.Refresh(userReduce: !wasMotion);
                fg.Dispose();
                w.Close();
            }
        });
    }

    static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"assertion failed at line {line}");
    }
}
