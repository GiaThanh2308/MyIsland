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
        ChatAppMatchingAndToastXml();
        InPlaceWpnUpdateAndBrowserDetection();
        StartupBadgeNoAccumulationAndTabReset();
        SelectiveNativeBannerSuppression();
        ZaloPopupUiaAndFiltering();
        IconsFriendlyNamesAndGlancePriority();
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
                CREATE TABLE Notification ([Order] INTEGER, Id INTEGER PRIMARY KEY, HandlerId INTEGER, Type TEXT, PayloadType TEXT, Payload BLOB, ArrivalTime INTEGER);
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

        // Glance priority: ChatPopup temporarily replaces Media Glance while music is playing, then restores Media Glance (Dark & Light)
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
                    HasSyncedLyrics = true,
                    CurrentLyricLine = "The night city grows",
                };
                var mediaGlance = MediaSegments.Glance(mediaState);

                var notifyState = new NotificationsState();
                var chatGlance = NotificationSegments.Glance(notifyState);

                var prioDesc = DependencyPropertyDescriptor.FromProperty(GlanceSlot.PriorityProperty, typeof(FrameworkElement));
                var prioChanges = 0;
                prioDesc.AddValueChanged(chatGlance, (_, _) => prioChanges++);

                // 1. Music playing, no ChatPopup -> only Media Glance is visible
                Require(mediaGlance.Visibility == Visibility.Visible);
                Require(chatGlance.Visibility == Visibility.Collapsed);
                Require(GlanceSlot.GetPriority(mediaGlance) == GlancePriority.Default);

                // 2. ChatPopup arrives -> ChatPopup takes GlancePriority.ChatPopup (10) > Default (0), hiding Media Glance
                notifyState.Toast = new Note
                {
                    Id = "chat-1",
                    App = "Zalo",
                    Title = "Minh Anh",
                    Body = "Đang họp chưa?",
                    IsChatMessage = true,
                    ChatAppId = "zalo",
                    ChatAccentHex = "#0068FF",
                    Priority = GlancePriority.ChatPopup,
                };
                Require(chatGlance.Visibility == Visibility.Visible);
                Require(GlanceSlot.GetPriority(chatGlance) == GlancePriority.ChatPopup);
                Require(prioChanges >= 1);

                var active = new[] { mediaGlance, chatGlance }.Where(e => e.Visibility == Visibility.Visible).ToList();
                var maxPrio = active.Max(GlanceSlot.GetPriority);
                var shown = active.Where(e => maxPrio == GlancePriority.Default || GlanceSlot.GetPriority(e) == maxPrio).ToList();
                Require(shown.Count == 1 && ReferenceEquals(shown[0], chatGlance));

                // 3. ChatPopup expires/dismisses -> Media Glance is restored
                notifyState.Toast = null;
                Require(chatGlance.Visibility == Visibility.Collapsed);
                Require(GlanceSlot.GetPriority(chatGlance) == GlancePriority.Default);
                active = new[] { mediaGlance, chatGlance }.Where(e => e.Visibility == Visibility.Visible).ToList();
                maxPrio = active.Max(GlanceSlot.GetPriority);
                shown = active.Where(e => maxPrio == GlancePriority.Default || GlanceSlot.GetPriority(e) == maxPrio).ToList();
                Require(shown.Count == 1 && ReferenceEquals(shown[0], mediaGlance));
            }
        });
    }

    static void Require(bool ok) { if (!ok) throw new InvalidOperationException("assertion failed"); }
}
