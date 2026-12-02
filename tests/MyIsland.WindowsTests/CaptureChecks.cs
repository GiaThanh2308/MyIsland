using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Capture;
using MyIsland.Modules.Media;
using MyIsland.Modules.Stats;
using MyIsland.Shell;
using MediaState = MyIsland.Modules.Media.MediaState;

internal static class CaptureChecks
{
    public static void Run()
    {
        GeometryAndMultiMonitorDpi();
        AnnotationStackAndMosaicBounds();
        RecordingStateMachineAndPauseClock();
        SafePathsAndRecentLibrary();
        AudioMixingAndSettings();
        DynamicIslandRecordingPriorityAndGlance();
        RealMfMp4ShortRecording();
    }

    static void GeometryAndMultiMonitorDpi()
    {
        // Reverse drag normalization
        var norm = CaptureGeometry.NormalizeSelection(500.4, 300.6, 100.2, 80.1);
        Require(norm == new PixelRect(100, 80, 400, 221));

        // Multi-monitor virtual desktop: secondary left monitor (-1920..0 at 100% DPI) + primary (0..2560 at 150% DPI)
        var monitors = new List<MonitorBoundsInfo>
        {
            new(1, new PixelRect(-1920, 0, 1920, 1080), 1.0, false),
            new(2, new PixelRect(0, 0, 2560, 1440), 1.5, true),
        };
        var leftMon = CaptureGeometry.FindMonitorAtPoint(monitors, -640, 500);
        var rightMon = CaptureGeometry.FindMonitorAtPoint(monitors, 1280, 720);
        Require(leftMon.Handle == 1 && leftMon.DpiScale == 1.0);
        Require(rightMon.Handle == 2 && rightMon.DpiScale == 1.5);

        // Coordinate conversion round-trip with virtual negative origin and Per-Monitor overlay scale
        var virtualBounds = new PixelRect(-1920, 0, 4480, 1440);
        var targetPx = new PixelRect(-400, 200, 900, 500);
        var dipRect = CaptureGeometry.PhysicalToOverlayDip(targetPx, virtualBounds, 1.5);
        Require(Math.Abs(dipRect.X - ((-400 - (-1920)) / 1.5)) < 0.01);
        Require(Math.Abs(dipRect.Width - (900 / 1.5)) < 0.01);
        var (backX, backY) = CaptureGeometry.OverlayDipToPhysical(new Point(dipRect.X, dipRect.Y), virtualBounds, 1.5);
        Require(backX == targetPx.X && backY == targetPx.Y);

        // H.264 even-dimension enforcement
        var oddRect = new PixelRect(2550, 1430, 17, 15);
        var even = CaptureGeometry.EnsureEvenSize(oddRect, monitors[1].Bounds, minSize: 16);
        Require(even.Width % 2 == 0 && even.Height % 2 == 0);
        Require(even.Width >= 16 && even.Height >= 16);
        Require(even.Right <= monitors[1].Bounds.Right && even.Bottom <= monitors[1].Bounds.Bottom);

        // Resize handles & Move clamped cleanly
        var moved = CaptureGeometry.ResizeSelection(new PixelRect(100, 100, 200, 150), ResizeHandle.Move, -500, -500, monitors[1].Bounds);
        Require(moved == new PixelRect(0, 0, 200, 150));
        var resized = CaptureGeometry.ResizeSelection(new PixelRect(100, 100, 200, 150), ResizeHandle.BottomRight, 40, -50, monitors[1].Bounds, minSize: 16);
        Require(resized == new PixelRect(100, 100, 240, 100));
        var clampedMin = CaptureGeometry.ResizeSelection(new PixelRect(100, 100, 40, 40), ResizeHandle.TopLeft, 100, 100, monitors[1].Bounds, minSize: 16);
        Require(clampedMin.Width == 16 && clampedMin.Height == 16);
    }

    static void AnnotationStackAndMosaicBounds()
    {
        var stack = new AnnotationStack();
        Require(!stack.CanUndo && stack.Count == 0);

        var op1 = new AnnotationOp { Tool = AnnotationTool.Rectangle, StartPx = new Point(10, 10), EndPx = new Point(50, 50) };
        var op2 = new AnnotationOp { Tool = AnnotationTool.Mosaic, StartPx = new Point(80, 20), EndPx = new Point(20, 60) };
        stack.Push(op1);
        stack.Push(op2);
        Require(stack.CanUndo && stack.Count == 2);

        var normMosaic = op2.GetNormalizedRect(new PixelRect(0, 0, 100, 100));
        Require(normMosaic == new PixelRect(20, 20, 60, 40));

        // Clipped out of bounds safely
        var clippedMosaic = op2.GetNormalizedRect(new PixelRect(0, 0, 40, 40));
        Require(clippedMosaic == new PixelRect(20, 20, 20, 20));

        Require(ReferenceEquals(stack.Undo(), op2));
        Require(stack.Count == 1);
        Require(ReferenceEquals(stack.Undo(), op1));
        Require(!stack.CanUndo && stack.Undo() is null);

        // Mosaic pixelation: uniform block inside rect, untouched outside
        const int w = 24, h = 24, stride = w * 4;
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                px[i] = (byte)(x * 10);
                px[i + 1] = (byte)(y * 10);
                px[i + 2] = 200;
                px[i + 3] = 255;
            }

        byte outsideBeforeB = px[(2 * w + 2) * 4];
        MosaicProcessor.ApplyMosaic(px, stride, w, h, new PixelRect(8, 8, 100, 100), blockSize: 8);
        // Outside (2,2) untouched
        Require(px[(2 * w + 2) * 4] == outsideBeforeB);
        // Inside block [8..16) x [8..16) has uniform averaged pixels
        byte b0 = px[(8 * w + 8) * 4];
        byte g0 = px[(8 * w + 8) * 4 + 1];
        for (int y = 8; y < 16; y++)
            for (int x = 8; x < 16; x++)
            {
                int i = (y * w + x) * 4;
                Require(px[i] == b0 && px[i + 1] == g0 && px[i + 2] == 200 && px[i + 3] == 255);
            }
    }

    static void RecordingStateMachineAndPauseClock()
    {
        long fakeTicks = 1_000_000;
        const long freq = 10_000_000; // 1 tick = 100ns -> 10M ticks/sec
        var sm = new RecordingStateMachine(() => fakeTicks, freq);
        var region = new PixelRect(0, 0, 1280, 720);

        Require(sm.Phase == RecordingPhase.Idle && !sm.IsActive);
        Require(!sm.Pause());
        Require(!sm.Resume());
        Require(!sm.BeginFinalize());

        // Countdown: 3 -> 2 -> 1 -> Recording
        Require(sm.StartCountdown(RecordingMode.Region, region, 3));
        Require(sm.Phase == RecordingPhase.Countdown && sm.CountdownRemaining == 3 && sm.IsActive);
        Require(!sm.TickCountdown());
        Require(sm.CountdownRemaining == 2);
        Require(!sm.TickCountdown());
        Require(sm.CountdownRemaining == 1);
        Require(sm.TickCountdown());
        Require(sm.Phase == RecordingPhase.Recording && sm.IsCapturing);

        // Advance 5 seconds while recording
        fakeTicks += 5 * freq;
        Require(Math.Abs(sm.Elapsed.TotalSeconds - 5.0) < 0.001);
        Require(sm.Elapsed100Ns == 50_000_000);

        // Pause for 15 seconds: active elapsed time MUST NOT advance
        Require(sm.Pause());
        Require(sm.Phase == RecordingPhase.Paused && !sm.IsCapturing);
        Require(!sm.Pause());
        fakeTicks += 15 * freq;
        Require(Math.Abs(sm.Elapsed.TotalSeconds - 5.0) < 0.001);
        Require(sm.Elapsed100Ns == 50_000_000);

        // Resume and record 3 more seconds: total active = 8 seconds
        Require(sm.Resume());
        Require(sm.Phase == RecordingPhase.Recording);
        fakeTicks += 3 * freq;
        Require(Math.Abs(sm.Elapsed.TotalSeconds - 8.0) < 0.001);
        Require(sm.Elapsed100Ns == 80_000_000);
        Require(RecordingStateMachine.FormatDuration(sm.Elapsed) == "00:08");

        // Finalize -> Idle
        Require(sm.BeginFinalize());
        Require(sm.Phase == RecordingPhase.Finalizing);
        Require(sm.CompleteFinalize());
        Require(sm.Phase == RecordingPhase.Idle && !sm.IsActive);
    }

    static void SafePathsAndRecentLibrary()
    {
        Require(CapturePathHelper.SanitizeFileName("my:bad/file*name?.png") == "my_bad_file_name_.png");
        Require(CapturePathHelper.FormatFileSize(420_000) == "410 KB");
        Require(CapturePathHelper.FormatFileSize(14_800_000) == "14.1 MB");

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ts = new DateTime(2026, 12, 2, 14, 15, 30);
        var p0 = CapturePathHelper.BuildSafeOutputPath(@"C:\TestOut", CaptureItemKind.Screenshot, ts, existing.Contains);
        Require(Path.GetFileName(p0) == "Screenshot_20261202_141530.png");
        existing.Add(p0);
        var p1 = CapturePathHelper.BuildSafeOutputPath(@"C:\TestOut", CaptureItemKind.Screenshot, ts, existing.Contains);
        Require(Path.GetFileName(p1) == "Screenshot_20261202_141530_1.png");

        var tempDir = Path.Combine(Path.GetTempPath(), "myisland_capture_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var dummyMedia1 = Path.Combine(tempDir, "Screenshot_1.png");
            var dummyMedia2 = Path.Combine(tempDir, "Recording_1.mp4");
            var dummyMedia3 = Path.Combine(tempDir, "Screenshot_2.png");
            File.WriteAllBytes(dummyMedia1, [1, 2, 3]);
            File.WriteAllBytes(dummyMedia2, [1, 2, 3, 4]);
            File.WriteAllBytes(dummyMedia3, [1, 2, 3, 4, 5]);

            var lib = new CaptureLibrary(tempDir, readOnly: false, maxItems: 2);
            lib.AddRecord(new CaptureRecord { Kind = CaptureItemKind.Screenshot, FilePath = dummyMedia1, FileName = "Screenshot_1.png", Width = 100, Height = 80, FileSizeBytes = 3 });
            lib.AddRecord(new CaptureRecord { Kind = CaptureItemKind.Video, FilePath = dummyMedia2, FileName = "Recording_1.mp4", DurationMs = 5000, FileSizeBytes = 4 });
            lib.AddRecord(new CaptureRecord { Kind = CaptureItemKind.Screenshot, FilePath = dummyMedia3, FileName = "Screenshot_2.png", Width = 200, Height = 120, FileSizeBytes = 5 });

            // Bounded to maxItems=2, newest first
            Require(lib.Items.Count == 2);
            Require(lib.Items[0].FileName == "Screenshot_2.png");
            Require(lib.Items[1].FileName == "Recording_1.mp4");

            // Reload from disk
            var reloaded = new CaptureLibrary(tempDir, readOnly: false, maxItems: 2);
            reloaded.Load();
            Require(reloaded.Items.Count == 2 && reloaded.Items[0].FileName == "Screenshot_2.png");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static void AudioMixingAndSettings()
    {
        var cfg = new CaptureSettings();
        Require(cfg.EffectiveFps == 30);
        Require(cfg.ResolveScreenshotsDir().EndsWith(Path.Combine("MyIsland", "Screenshots"), StringComparison.OrdinalIgnoreCase));
        Require(cfg.ResolveVideosDir().EndsWith("MyIsland", StringComparison.OrdinalIgnoreCase));
        Require(cfg.EffectiveVideoBitrate(1920, 1080) == 5_000_000);
        cfg.Quality = VideoQuality.High;
        cfg.Fps = 60;
        Require(cfg.EffectiveVideoBitrate(2560, 1440) == 20_000_000);

        // Soft-clipped stereo PCM16 mixing
        var pcm = WasapiAudioMixer.MixToPcm16([0.5f, -0.7f], [0.4f, -0.6f], 2);
        short s0 = BitConverter.ToInt16(pcm, 0);
        short s1 = BitConverter.ToInt16(pcm, 2);
        Require(s0 > 28000 && s0 <= 32767); // 0.9 * 32767
        Require(s1 == -32767); // clamped -1.3 -> -1.0
    }

    static void DynamicIslandRecordingPriorityAndGlance()
    {
        WpfTestApp.Run(_ =>
        {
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

                var mediaState = new MediaState(new MediaModule()) { HasSession = true, IsPlaying = true, Title = "Midnight City", Artist = "M83" };
                var statsState = new StatsState { Clock = "14:20" };
                var capState = new CaptureState();

                segments.Register(new SegmentDescriptor("media.compact", SegmentSlot.CompactLeft, 10, () => MediaSegments.Compact(mediaState)));
                segments.Register(new SegmentDescriptor("stats.compact", SegmentSlot.CompactRight, 10, () => StatsSegments.CompactClock(statsState)));
                segments.Register(new SegmentDescriptor("media.pill", SegmentSlot.PillLeft, 10, () => MediaSegments.Pill(mediaState)));
                segments.Register(new SegmentDescriptor("stats.pill", SegmentSlot.PillRight, 10, () => StatsSegments.Pill(statsState, _ => { })));
                segments.Register(new SegmentDescriptor("media.glance", SegmentSlot.Glance, 10, () => MediaSegments.Glance(mediaState)));

                segments.Register(new SegmentDescriptor("capture.compact.left", SegmentSlot.CompactLeft, 1, () => CaptureSegments.CompactRecordingLeft(capState)));
                segments.Register(new SegmentDescriptor("capture.compact.right", SegmentSlot.CompactRight, 1, () => CaptureSegments.CompactRecordingRight(capState, () => { }, () => { })));
                segments.Register(new SegmentDescriptor("capture.pill.left", SegmentSlot.PillLeft, 1, () => CaptureSegments.ExpandedRecordingLeft(capState)));
                segments.Register(new SegmentDescriptor("capture.pill.right", SegmentSlot.PillRight, 1, () => CaptureSegments.ExpandedRecordingRight(capState, () => { }, () => { })));
                segments.Register(new SegmentDescriptor("capture.glance", SegmentSlot.Glance, 12, () => CaptureSegments.Glance(capState, () => { }, () => { }, () => { }, () => { }, () => { })));

                var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                shell.Start();

                Border HostById(Panel p, string id) => p.Children.OfType<Border>().Single(b => (string)b.Tag == id);

                // Idle: Media + Clock visible in Compact & Pill; Capture Live Activity collapsed
                Require(HostById(w.CompactLeftHost, "media.compact").Visibility == Visibility.Visible);
                Require(HostById(w.CompactRightHost, "stats.compact").Visibility == Visibility.Visible);
                Require(HostById(w.CompactLeftHost, "capture.compact.left").Visibility == Visibility.Collapsed);
                Require(HostById(w.CompactRightHost, "capture.compact.right").Visibility == Visibility.Collapsed);

                // Active Recording: Dynamic Island prioritizes Capture Live Activity in BOTH Compact & HoverExpanded
                capState.ApplyPhase(RecordingPhase.Recording, RecordingMode.Region, 0, TimeSpan.FromSeconds(42));
                Require(capState.PillPriority == 100);
                Require(HostById(w.CompactLeftHost, "capture.compact.left").Visibility == Visibility.Visible);
                Require(HostById(w.CompactRightHost, "capture.compact.right").Visibility == Visibility.Visible);
                Require(HostById(w.CompactLeftHost, "media.compact").Visibility == Visibility.Collapsed);
                Require(HostById(w.CompactRightHost, "stats.compact").Visibility == Visibility.Collapsed);
                Require(HostById(w.PillStrip, "capture.pill.left").Visibility == Visibility.Visible);
                Require(HostById(w.PillStrip, "capture.pill.right").Visibility == Visibility.Visible);
                Require(HostById(w.PillStrip, "media.pill").Visibility == Visibility.Collapsed);
                Require(HostById(w.PillStrip, "stats.pill").Visibility == Visibility.Collapsed);

                // Back to Idle: Media + Clock immediately restored
                capState.ApplyPhase(RecordingPhase.Idle, RecordingMode.Region, 0, TimeSpan.Zero);
                Require(HostById(w.CompactLeftHost, "media.compact").Visibility == Visibility.Visible);
                Require(HostById(w.CompactRightHost, "stats.compact").Visibility == Visibility.Visible);
                Require(HostById(w.CompactLeftHost, "capture.compact.left").Visibility == Visibility.Collapsed);

                // CaptureGlance supersedes Lyrics temporarily
                mediaState.ShowLyricsInPill = false;
                mediaState.LyricsBarMode = LyricsBarMode.AlwaysWithFallback;
                mediaState.CurrentLyricLine = "Waiting in a car";
                Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Visible);

                capState.GlanceTitle = "Screenshot.png";
                capState.GlanceMeta = "1920x1080 · 300 KB";
                capState.GlanceFilePath = @"C:\test\Screenshot.png";
                capState.GlanceHasFile = true;
                capState.GlancePriority = GlancePriority.CaptureToast;
                capState.HasGlance = true;

                Require(HostById(w.GlanceStrip, "capture.glance").Visibility == Visibility.Visible);
                Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Collapsed);

                capState.HasGlance = false;
                capState.GlancePriority = GlancePriority.Default;
                Require(HostById(w.GlanceStrip, "capture.glance").Visibility == Visibility.Collapsed);
                Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Visible);

                fg.Dispose();
            }
            finally
            {
                w.Close();
            }
        });
    }

    static void RealMfMp4ShortRecording()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "myisland_mp4_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var lib = new CaptureLibrary(tempDir, readOnly: false);
            var sm = new RecordingStateMachine();
            var region = new PixelRect(0, 0, 320, 240);
            var outMp4 = Path.Combine(tempDir, "test_out.mp4");

            Require(sm.StartDirect(RecordingMode.Region, region));
            using var rec = new MfMp4Recorder(sm, region, fps: 30, bitrate: 1_500_000, recordCursor: true, systemAudio: false, micAudio: false, outMp4, lib);
            var task = rec.RunAsync();
            Thread.Sleep(350);
            Require(sm.BeginFinalize());
            rec.RequestStop();
            var res = task.GetAwaiter().GetResult();
            Require(res.Success);
            Require(File.Exists(outMp4));
            Require(res.FileSizeBytes > 1024);
            Require(res.Width == 320 && res.Height == 240);
            Require(sm.CompleteFinalize());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("CaptureChecks assertion failed");
    }
}
