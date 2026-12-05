using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

/// <summary>
/// Stage 4 Capture &amp; Screen Recording module:
/// - Screenshot (Region + Quick Annotations, Window Picker, FullScreen) + Pin to Screen + Send to Notes
/// - Native Windows screen recording (.mp4 H.264/AAC via DXGI Desktop Duplication / GDI fallback + WASAPI + Media Foundation)
/// - Dynamic Island Recording Live Activity + 5s CaptureGlance toast
/// - Preserves Mic and Camera indicator in PillRight &amp; GameBar.
/// </summary>
public sealed class CaptureModule : INotchModule, ISnapshotViews, IDisposable
{
    internal const string TabId = "capture";
    const string SettingsFile = "capture";
    const int GlanceSeconds = 5;

    ModuleContext _ctx = null!;
    CaptureSettings _cfg = null!;
    CaptureLibrary _library = null!;
    readonly CaptureState _st = new();
    readonly RecordingStateMachine _sm = new();

    IReadOnlyList<string> _mic = [], _cam = [];
    CaptureWatch? _micWatch, _camWatch;

    Shortcut _screenshotKey = null!;
    Shortcut _recordKey = null!;

    DispatcherTimer? _recTickTimer;
    DispatcherTimer? _countdownTimer;
    DispatcherTimer? _glanceTimer;
    long _glanceRemainingMs;
    long _glanceDeadlineMs;
    bool _glancePaused;
    bool _overlayOpen;
    bool _disposed;

    byte[]? _lastUnsavedPng;
    BitmapSource? _lastUnsavedBmp;
    PixelRect _lastUnsavedBounds;

    MfMp4Recorder? _recorder;
    RecordingRegionOverlay? _regionBorderOverlay;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _cfg = ctx.Settings.Get<CaptureSettings>(SettingsFile);
        _st.SystemAudioEnabled = _cfg.SystemAudioEnabled;
        _st.MicAudioEnabled = _cfg.MicAudioEnabled;
        _st.PropertyChanged += OnStateAudioToggleChanged;

        _library = new CaptureLibrary(readOnly: ctx.Settings.ReadOnly);
        _library.Items.CollectionChanged += (_, _) => SyncRecentCounts();

        _screenshotKey = ctx.Shortcuts.Add(
            "capture.screenshot",
            "Chụp vùng màn hình",
            "Mở lớp phủ đóng băng để chụp vùng chọn & chú thích nhanh.",
            "Ctrl+Shift+S",
            () => _ = StartRegionScreenshotAsync(closePanelFirst: false),
            order: 40);

        _recordKey = ctx.Shortcuts.Add(
            "capture.record",
            "Bắt đầu / Dừng quay màn hình",
            "Bắt đầu quay toàn màn hình hoặc dừng phiên quay đang chạy.",
            "Ctrl+Shift+R",
            ToggleFullScreenRecordingFromHotkey,
            order: 41);

        // Register Tab, Settings, Pill/Compact/Glance/GameBar segments
        ctx.Tabs.Register(new TabDescriptor(TabId, "Capture", Glyphs.Camera, 32, () => new CaptureTab(this, _st, _library)));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor(TabId, "Capture", Glyphs.Camera, 32,
            () => CaptureSettingsSection.Create(this, _cfg, _st, ctx.Shortcuts, _screenshotKey, _recordKey)));

        // Mic & Camera (preserved)
        ctx.Segments.Register(new SegmentDescriptor("capture.pill", SegmentSlot.PillRight, 3, () => CaptureSegments.MicCamSegment(_st)));
        ctx.Segments.Register(new SegmentDescriptor("capture.game", SegmentSlot.GameBar, 12, () => CaptureSegments.MicCamSegment(_st),
            "Mic and camera", "Only while an app uses the microphone or camera."));

        // Dynamic Island Recording Live Activity (priority 100 while active)
        ctx.Segments.Register(new SegmentDescriptor("capture.compact.left", SegmentSlot.CompactLeft, 1, () => CaptureSegments.CompactRecordingLeft(_st)));
        ctx.Segments.Register(new SegmentDescriptor("capture.compact.right", SegmentSlot.CompactRight, 1, () => CaptureSegments.CompactRecordingRight(_st, TogglePauseResume, StopRecording)));
        ctx.Segments.Register(new SegmentDescriptor("capture.pill.left", SegmentSlot.PillLeft, 1, () => CaptureSegments.ExpandedRecordingLeft(_st)));
        ctx.Segments.Register(new SegmentDescriptor("capture.pill.right", SegmentSlot.PillRight, 1, () => CaptureSegments.ExpandedRecordingRight(_st, TogglePauseResume, StopRecording)));

        // CaptureGlance (5-second completion card, supersedes Lyrics temporarily)
        ctx.Segments.Register(new SegmentDescriptor("capture.glance", SegmentSlot.Glance, 12, () => CaptureSegments.Glance(
            _st,
            onOpenFile: OpenGlanceFile,
            onOpenFolder: OpenGlanceFolder,
            onCopyPath: CopyGlancePath,
            onSaveUnsaved: SaveLastUnsavedScreenshot,
            onDismiss: DismissGlance)));

        ctx.Shell.IslandHoverChanged += OnIslandHoverChanged;

        if (ctx.Settings.ReadOnly)
        {
            SeedDemo();
            return;
        }

        _ctx.Shell.SetExcludeFromCapture(_cfg.ExcludeMyIslandFromCapture);
        _library.Load();
        SyncRecentCounts();

        _micWatch = new CaptureWatch(CaptureWatch.Microphone, apps => ctx.Bus.Run(() => ApplyMicCam(apps, _cam)));
        _camWatch = new CaptureWatch(CaptureWatch.Camera, apps => ctx.Bus.Run(() => ApplyMicCam(_mic, apps)));
    }

    internal void SaveSettings()
    {
        _ctx.Settings.Save(SettingsFile, _cfg);
        if (!_ctx.Settings.ReadOnly)
            _ctx.Shell.SetExcludeFromCapture(_cfg.ExcludeMyIslandFromCapture);
    }

    internal void OpenCaptureSettings() => _ctx.Shell.OpenSettings(TabId);

    void OnStateAudioToggleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureState.SystemAudioEnabled) && _cfg.SystemAudioEnabled != _st.SystemAudioEnabled)
        {
            _cfg.SystemAudioEnabled = _st.SystemAudioEnabled;
            SaveSettings();
        }
        else if (e.PropertyName == nameof(CaptureState.MicAudioEnabled) && _cfg.MicAudioEnabled != _st.MicAudioEnabled)
        {
            _cfg.MicAudioEnabled = _st.MicAudioEnabled;
            SaveSettings();
        }
    }

    void SyncRecentCounts()
    {
        int n = _library.Items.Count;
        _st.HasRecentItems = n > 0;
        _st.HasNoRecentItems = n == 0;
        _st.RecentCountText = Loc.F("glance.capture.items_count", n);
    }

    // ---------- Mic & Camera ----------

    void ApplyMicCam(IReadOnlyList<string> mic, IReadOnlyList<string> cam)
    {
        (_mic, _cam) = (mic, cam);
        _st.MicInUse = mic.Count > 0;
        _st.CameraInUse = cam.Count > 0;
        _st.AnyInUse = _st.MicInUse || _st.CameraInUse;
        var parts = new List<string>();
        if (mic.Count > 0) parts.Add($"Microphone: {string.Join(", ", mic)}.");
        if (cam.Count > 0) parts.Add($"Camera: {string.Join(", ", cam)}.");
        _st.Description = string.Join(" ", parts);
    }

    // ---------- Screenshots (Region, Window, FullScreen) ----------

    internal async Task StartRegionScreenshotAsync(bool closePanelFirst)
    {
        if (_overlayOpen || _ctx.Settings.ReadOnly) return;
        _overlayOpen = true;
        try
        {
            if (closePanelFirst) _ctx.Shell.ClosePanel();
            using (_ctx.Shell.HideForCapture())
            {
                await Task.Delay(75);
                CaptureNative.DwmFlush();
                var virtualBounds = CaptureNative.GetVirtualScreenBounds();
                var bgra = CaptureNative.CaptureScreenBgra(virtualBounds, includeCursor: false);
                if (bgra.Length == 0) return;

                var overlay = new ScreenCaptureOverlay(OverlayKind.ScreenshotRegion, virtualBounds, bgra, []);
                overlay.Show();
                var result = await overlay.WaitForResultAsync();
                HandleScreenshotResult(result);
            }
        }
        catch (Exception ex) { Log.Error("Region screenshot failed", ex); }
        finally { _overlayOpen = false; }
    }

    internal async Task StartWindowScreenshotAsync(bool closePanelFirst)
    {
        if (_overlayOpen || _ctx.Settings.ReadOnly) return;
        _overlayOpen = true;
        try
        {
            if (closePanelFirst) _ctx.Shell.ClosePanel();
            using (_ctx.Shell.HideForCapture())
            {
                await Task.Delay(75);
                CaptureNative.DwmFlush();
                var virtualBounds = CaptureNative.GetVirtualScreenBounds();
                var bgra = CaptureNative.CaptureScreenBgra(virtualBounds, includeCursor: false);
                if (bgra.Length == 0) return;
                var windows = CaptureNative.EnumVisibleExternalWindows((uint)Environment.ProcessId);

                var overlay = new ScreenCaptureOverlay(OverlayKind.ScreenshotWindow, virtualBounds, bgra, windows);
                overlay.Show();
                var result = await overlay.WaitForResultAsync();
                HandleScreenshotResult(result);
            }
        }
        catch (Exception ex) { Log.Error("Window screenshot failed", ex); }
        finally { _overlayOpen = false; }
    }

    internal async Task CaptureFullScreenAsync(bool closePanelFirst)
    {
        if (_overlayOpen || _ctx.Settings.ReadOnly) return;
        _overlayOpen = true;
        try
        {
            if (closePanelFirst) _ctx.Shell.ClosePanel();
            using (_ctx.Shell.HideForCapture())
            {
                await Task.Delay(75);
                CaptureNative.DwmFlush();
                var monitors = MonitorsToBounds();
                CaptureNative.GetCursorPos(out var pt);
                var mon = CaptureGeometry.FindMonitorAtPoint(monitors, pt.X, pt.Y);
                var bgra = CaptureNative.CaptureScreenBgra(mon.Bounds, includeCursor: false);
                if (bgra.Length == 0) return;

                var bmp = BitmapSource.Create(mon.Bounds.Width, mon.Bounds.Height, 96, 96, PixelFormats.Bgra32, null, bgra, mon.Bounds.Width * 4);
                bmp.Freeze();
                var png = EncodePng(bmp);

                CopyBitmapToClipboard(bmp);
                SaveScreenshotAndShowGlance(bmp, png, mon.Bounds);
            }
        }
        catch (Exception ex) { Log.Error("FullScreen capture failed", ex); }
        finally { _overlayOpen = false; }
    }

    void HandleScreenshotResult(CaptureOverlayResult res)
    {
        if (res.Action == CaptureFinishAction.Cancel || res.RenderedBitmap is null || res.PngBytes is null)
            return;

        switch (res.Action)
        {
            case CaptureFinishAction.Copy:
                CopyBitmapToClipboard(res.RenderedBitmap);
                _lastUnsavedBmp = res.RenderedBitmap;
                _lastUnsavedPng = res.PngBytes;
                _lastUnsavedBounds = res.RegionPx;
                ShowGlance(
                    res.RenderedBitmap,
                    "Đã sao chép ảnh chụp",
                    $"{res.RegionPx.Width}×{res.RegionPx.Height} px · Đã đồng bộ Clipboard",
                    filePath: "");
                break;

            case CaptureFinishAction.Save:
                CopyBitmapToClipboard(res.RenderedBitmap);
                SaveScreenshotAndShowGlance(res.RenderedBitmap, res.PngBytes, res.RegionPx);
                break;

            case CaptureFinishAction.Pin:
                OpenPinnedWindow(res.RenderedBitmap);
                break;

            case CaptureFinishAction.SendToNotes:
                SendScreenshotToNotes(res.RenderedBitmap, res.PngBytes);
                break;
        }
    }

    void SaveScreenshotAndShowGlance(BitmapSource bmp, byte[] png, PixelRect bounds)
    {
        var dir = _cfg.ResolveScreenshotsDir();
        Directory.CreateDirectory(dir);
        var path = CapturePathHelper.BuildSafeOutputPath(dir, CaptureItemKind.Screenshot, DateTime.Now);
        AtomicFile.WriteBytes(path, png);

        var fi = new FileInfo(path);
        var record = new CaptureRecord
        {
            Kind = CaptureItemKind.Screenshot,
            FilePath = path,
            FileName = Path.GetFileName(path),
            CreatedAt = DateTime.Now,
            Width = bounds.Width,
            Height = bounds.Height,
            FileSizeBytes = fi.Length,
            Thumbnail = CaptureLibrary.LoadThumbnail(path) ?? bmp,
        };
        _library.AddRecord(record);
        _lastUnsavedBmp = null;
        _lastUnsavedPng = null;
        ShowGlance(record.Thumbnail, record.FileName, record.MetaText, path);
    }

    void SaveLastUnsavedScreenshot()
    {
        if (_lastUnsavedBmp is null || _lastUnsavedPng is null) return;
        SaveScreenshotAndShowGlance(_lastUnsavedBmp, _lastUnsavedPng, _lastUnsavedBounds);
    }

    void OpenPinnedWindow(BitmapSource bmp)
    {
        var win = new PinnedImageWindow(
            bmp,
            onCopy: CopyBitmapToClipboard,
            onSave: img => SaveScreenshotAndShowGlance(img, EncodePng(img), new PixelRect(0, 0, img.PixelWidth, img.PixelHeight)));
        win.Show();
    }

    void SendScreenshotToNotes(BitmapSource bmp, byte[] png)
    {
        var notesEnabled = ModuleList.All.FirstOrDefault(m => m.Id == "note")?.IsEnabled(_ctx.Settings.Get<GeneralSettings>("general")) ?? true;
        if (!notesEnabled)
        {
            CopyBitmapToClipboard(bmp);
            _ctx.Shell.Peek(Glyphs.Note, "Notes đang tắt · Đã sao chép ảnh", "WarningBrush");
            return;
        }
        _ctx.Bus.Post(new CaptureSendToNotesRequest(png, $"Ảnh chụp {DateTime.Now:HH:mm dd/MM}", OpenNotesTab: true));
    }

    static void CopyBitmapToClipboard(BitmapSource bmp)
    {
        try { System.Windows.Clipboard.SetImage(bmp); }
        catch (Exception ex) { Log.Warn("Clipboard SetImage failed", ex); }
    }

    static byte[] EncodePng(BitmapSource bmp)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    // ---------- Screen Recording ----------

    void ToggleFullScreenRecordingFromHotkey()
    {
        if (_sm.IsActive)
        {
            if (_sm.Phase == RecordingPhase.Countdown) CancelRecording();
            else StopRecording();
        }
        else
        {
            StartFullScreenRecording(closePanelFirst: false);
        }
    }

    internal async Task StartRegionRecordingAsync(bool closePanelFirst)
    {
        if (_overlayOpen || _sm.IsActive || _ctx.Settings.ReadOnly) return;
        _overlayOpen = true;
        try
        {
            if (closePanelFirst) _ctx.Shell.ClosePanel();
            using (_ctx.Shell.HideForCapture())
            {
                await Task.Delay(75);
                CaptureNative.DwmFlush();
                var virtualBounds = CaptureNative.GetVirtualScreenBounds();
                var bgra = CaptureNative.CaptureScreenBgra(virtualBounds, includeCursor: false);
                if (bgra.Length == 0) return;

                var overlay = new ScreenCaptureOverlay(OverlayKind.RecordRegion, virtualBounds, bgra, []);
                overlay.Show();
                var res = await overlay.WaitForResultAsync();
                if (res.Action != CaptureFinishAction.StartRecording || res.RegionPx.IsEmpty) return;

                BeginRecording(RecordingMode.Region, res.RegionPx);
            }
        }
        catch (Exception ex) { Log.Error("Region recording selection failed", ex); }
        finally { _overlayOpen = false; }
    }

    internal void StartFullScreenRecording(bool closePanelFirst)
    {
        if (_sm.IsActive || _ctx.Settings.ReadOnly) return;
        if (closePanelFirst) _ctx.Shell.ClosePanel();
        var monitors = MonitorsToBounds();
        CaptureNative.GetCursorPos(out var pt);
        var mon = CaptureGeometry.FindMonitorAtPoint(monitors, pt.X, pt.Y);
        var region = CaptureGeometry.EnsureEvenSize(mon.Bounds, mon.Bounds, 16);
        BeginRecording(RecordingMode.FullScreen, region);
    }

    void BeginRecording(RecordingMode mode, PixelRect region)
    {
        if (region.Width < 16 || region.Height < 16) return;

        _ctx.Shell.SetExcludeFromCapture(_cfg.ExcludeMyIslandFromCapture);

        if (mode == RecordingMode.Region)
        {
            _regionBorderOverlay?.Close();
            _regionBorderOverlay = new RecordingRegionOverlay(region, _cfg.ExcludeMyIslandFromCapture);
            _regionBorderOverlay.Show();
        }

        if (_cfg.CountdownEnabled)
        {
            if (!_sm.StartCountdown(mode, region, 3)) return;
            SyncStateFromMachine();
            _countdownTimer ??= new DispatcherTimer(DispatcherPriority.Normal, _ctx.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _countdownTimer.Tick -= OnCountdownTick;
            _countdownTimer.Tick += OnCountdownTick;
            _countdownTimer.Start();
        }
        else
        {
            if (!_sm.StartDirect(mode, region)) return;
            LaunchRecorder(region);
        }
    }

    void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_sm.Phase != RecordingPhase.Countdown) { _countdownTimer?.Stop(); return; }
        bool startNow = _sm.TickCountdown();
        SyncStateFromMachine();
        if (startNow)
        {
            _countdownTimer?.Stop();
            LaunchRecorder(_sm.Region);
        }
    }

    void LaunchRecorder(PixelRect region)
    {
        SyncStateFromMachine();
        StartElapsedTimer();

        var dir = _cfg.ResolveVideosDir();
        var outPath = CapturePathHelper.BuildSafeOutputPath(dir, CaptureItemKind.Video, DateTime.Now);
        int fps = _cfg.EffectiveFps;
        int bitrate = _cfg.EffectiveVideoBitrate(region.Width, region.Height);

        var rec = new MfMp4Recorder(
            _sm,
            region,
            fps,
            bitrate,
            _cfg.RecordCursor,
            _cfg.SystemAudioEnabled,
            _cfg.MicAudioEnabled,
            outPath,
            _library);
        _recorder = rec;
        _ = RunRecorderAsync(rec);
    }

    async Task RunRecorderAsync(MfMp4Recorder rec)
    {
        var result = await rec.RunAsync();
        await _ctx.Dispatcher.InvokeAsync(() =>
        {
            rec.Dispose();
            if (ReferenceEquals(_recorder, rec)) _recorder = null;

            _recTickTimer?.Stop();
            _regionBorderOverlay?.Close();
            _regionBorderOverlay = null;

            if (_sm.Phase == RecordingPhase.Finalizing) _sm.CompleteFinalize();
            else _sm.Cancel();
            SyncStateFromMachine();

            if (_disposed) return;
            if (!result.Success)
            {
                _ctx.Shell.Peek(Glyphs.Warning, result.ErrorMessage ?? "Quay màn hình thất bại", "DangerBrush");
                return;
            }

            var record = new CaptureRecord
            {
                Kind = CaptureItemKind.Video,
                FilePath = result.FilePath,
                ThumbnailPath = result.ThumbnailPath,
                FileName = Path.GetFileName(result.FilePath),
                CreatedAt = DateTime.Now,
                Width = result.Width,
                Height = result.Height,
                DurationMs = result.DurationMs,
                FileSizeBytes = result.FileSizeBytes,
                Thumbnail = CaptureLibrary.LoadThumbnail(result.ThumbnailPath),
            };
            _library.AddRecord(record);
            ShowGlance(record.Thumbnail, record.FileName, record.MetaText, record.FilePath);
        });
    }

    internal void TogglePauseResume()
    {
        if (_sm.Phase == RecordingPhase.Recording) _sm.Pause();
        else if (_sm.Phase == RecordingPhase.Paused) _sm.Resume();
        SyncStateFromMachine();
    }

    internal void StopRecording()
    {
        if (_sm.Phase == RecordingPhase.Countdown) { CancelRecording(); return; }
        if (!_sm.BeginFinalize()) return;
        _recTickTimer?.Stop();
        SyncStateFromMachine();
        _recorder?.RequestStop();
    }

    void CancelRecording()
    {
        _countdownTimer?.Stop();
        _recTickTimer?.Stop();
        _regionBorderOverlay?.Close();
        _regionBorderOverlay = null;
        _sm.Cancel();
        SyncStateFromMachine();
    }

    void StartElapsedTimer()
    {
        _recTickTimer ??= new DispatcherTimer(DispatcherPriority.Normal, _ctx.Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _recTickTimer.Tick -= OnElapsedTick;
        _recTickTimer.Tick += OnElapsedTick;
        _recTickTimer.Start();
    }

    void OnElapsedTick(object? sender, EventArgs e)
    {
        if (_sm.Phase is RecordingPhase.Recording or RecordingPhase.Paused)
            _st.LiveElapsedText = RecordingStateMachine.FormatDuration(_sm.Elapsed);
    }

    void SyncStateFromMachine() =>
        _st.ApplyPhase(_sm.Phase, _sm.Mode, _sm.CountdownRemaining, _sm.Elapsed);

    // ---------- CaptureGlance (5-second completion card) ----------

    void ShowGlance(ImageSource? thumb, string title, string meta, string filePath)
    {
        _st.GlanceThumbnail = thumb;
        _st.GlanceTitle = title;
        _st.GlanceMeta = meta;
        _st.GlanceFilePath = filePath;
        _st.GlanceHasFile = !string.IsNullOrWhiteSpace(filePath);
        _st.GlancePriority = GlancePriority.CaptureToast;
        _st.HasGlance = true;

        _glanceTimer ??= new DispatcherTimer(DispatcherPriority.Normal, _ctx.Dispatcher);
        _glanceTimer.Tick -= OnGlanceTimerTick;
        _glanceTimer.Tick += OnGlanceTimerTick;
        _glanceTimer.Stop();
        _glancePaused = false;
        _glanceRemainingMs = GlanceSeconds * 1000L;
        if (!_ctx.Shell.IsIslandHovered)
        {
            _glanceDeadlineMs = Environment.TickCount64 + _glanceRemainingMs;
            _glanceTimer.Interval = TimeSpan.FromMilliseconds(_glanceRemainingMs);
            _glanceTimer.Start();
        }
        else
        {
            _glancePaused = true;
        }
    }

    void OnGlanceTimerTick(object? sender, EventArgs e)
    {
        _glanceTimer?.Stop();
        DismissGlance();
    }

    void OnIslandHoverChanged(bool hovered)
    {
        if (!_st.HasGlance || _glanceTimer is null) return;
        if (hovered)
        {
            if (!_glancePaused)
            {
                _glanceRemainingMs = Math.Max(400, _glanceDeadlineMs - Environment.TickCount64);
                _glanceTimer.Stop();
                _glancePaused = true;
            }
        }
        else if (_glancePaused)
        {
            _glancePaused = false;
            _glanceDeadlineMs = Environment.TickCount64 + _glanceRemainingMs;
            _glanceTimer.Interval = TimeSpan.FromMilliseconds(_glanceRemainingMs);
            _glanceTimer.Start();
        }
    }

    void DismissGlance()
    {
        _glanceTimer?.Stop();
        _glancePaused = false;
        _st.HasGlance = false;
        _st.GlancePriority = GlancePriority.Default;
    }

    void OpenGlanceFile()
    {
        if (!string.IsNullOrWhiteSpace(_st.GlanceFilePath)) OpenFilePath(_st.GlanceFilePath);
        DismissGlance();
    }

    void OpenGlanceFolder()
    {
        if (!string.IsNullOrWhiteSpace(_st.GlanceFilePath)) RevealInExplorer(_st.GlanceFilePath);
        DismissGlance();
    }

    void CopyGlancePath()
    {
        if (string.IsNullOrWhiteSpace(_st.GlanceFilePath)) return;
        try { System.Windows.Clipboard.SetText(_st.GlanceFilePath); } catch { }
        DismissGlance();
        _ctx.Shell.Peek(Glyphs.Copy, Loc.T("glance.capture.copied_path"), "SuccessBrush", 2000);
    }

    // ---------- Recent items actions ----------

    internal void OpenRecord(CaptureRecord r) => OpenFilePath(r.FilePath);
    internal void OpenRecordFolder(CaptureRecord r) => RevealInExplorer(r.FilePath);
    internal void RemoveRecord(CaptureRecord r) => _library.RemoveRecord(r, deleteMediaFile: false);
    internal void ClearRecent() => _library.ClearAll();

    internal void CopyRecord(CaptureRecord r)
    {
        if (_ctx.Settings.ReadOnly) return;
        try
        {
            if (!r.IsVideo && File.Exists(r.FilePath))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(r.FilePath);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                System.Windows.Clipboard.SetImage(bi);
            }
            else if (!string.IsNullOrEmpty(r.FilePath))
            {
                System.Windows.Clipboard.SetText(r.FilePath);
            }
        }
        catch (Exception ex) { Log.Warn("Copy capture item failed", ex); }
    }

    static void OpenFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"Open capture file failed: {path}", ex); }
    }

    static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn($"Reveal capture folder failed: {path}", ex); }
    }

    static List<MonitorBoundsInfo> MonitorsToBounds() =>
        Monitors.List().Select(m => new MonitorBoundsInfo(
            m.Handle,
            new PixelRect(m.Bounds.Left, m.Bounds.Top, m.Bounds.Width, m.Bounds.Height),
            m.Scale,
            m.IsPrimary)).ToList();

    // ---------- Snapshot demo & ISnapshotViews ----------

    void SeedDemo()
    {
        ApplyMicCam(["Teams"], ["Teams"]);
        _library.Items.Add(new CaptureRecord
        {
            Id = "demo-shot-1",
            Kind = CaptureItemKind.Screenshot,
            FileName = "Screenshot_20261202_140512.png",
            CreatedAt = DateTime.Now.AddMinutes(-4),
            Width = 1920,
            Height = 1080,
            FileSizeBytes = 428_000,
            Thumbnail = CaptureLibrary.CreateDemoThumbnail(Color.FromRgb(42, 118, 224), Color.FromRgb(124, 58, 237)),
        });
        _library.Items.Add(new CaptureRecord
        {
            Id = "demo-vid-1",
            Kind = CaptureItemKind.Video,
            FileName = "Recording_20261202_135820.mp4",
            CreatedAt = DateTime.Now.AddMinutes(-16),
            Width = 1920,
            Height = 1080,
            DurationMs = 42_000,
            FileSizeBytes = 14_800_000,
            Thumbnail = CaptureLibrary.CreateDemoThumbnail(Color.FromRgb(220, 38, 38), Color.FromRgb(245, 158, 11)),
        });
        SyncRecentCounts();

        _ctx.Demos.Register(new DemoState("capture.idle", "idle", 20, () => DemoStateSnapshot(micCam: false, recording: false)));
        _ctx.Demos.Register(new DemoState("capture.capture", "capture", 20, () => DemoStateSnapshot(micCam: true, recording: false)));
        _ctx.Demos.Register(new DemoState("capture.recording", "recording", 25, () => DemoStateSnapshot(micCam: false, recording: true)));
    }

    Action DemoStateSnapshot(bool micCam, bool recording)
    {
        var (m, c) = (_mic, _cam);
        var prevPhase = _st.Phase;
        var prevLive = _st.IsLiveActivityVisible;
        var prevPrio = _st.PillPriority;
        var prevBadge = _st.LiveBadgeText;
        var prevElapsed = _st.LiveElapsedText;
        var prevMode = _st.LiveModeText;

        if (micCam) ApplyMicCam(["Teams"], ["Teams"]);
        else ApplyMicCam([], []);

        if (recording)
        {
            _st.ApplyPhase(RecordingPhase.Recording, RecordingMode.Region, 0, TimeSpan.FromSeconds(42));
            // Keep static snapshot crisp without infinite blink timer
            _st.IsRecording = false;
            _st.IsLiveActivityVisible = true;
            _st.CanPauseResume = true;
            _st.PillPriority = 100;
            _st.LiveBadgeText = "REC";
            _st.LiveElapsedText = "00:42";
        }
        else
        {
            _st.ApplyPhase(RecordingPhase.Idle, RecordingMode.FullScreen, 0, TimeSpan.Zero);
        }

        return () =>
        {
            ApplyMicCam(m, c);
            _st.Phase = prevPhase;
            _st.IsLiveActivityVisible = prevLive;
            _st.PillPriority = prevPrio;
            _st.LiveBadgeText = prevBadge;
            _st.LiveElapsedText = prevElapsed;
            _st.LiveModeText = prevMode;
            _st.IsRecording = false;
            _st.CanPauseResume = false;
        };
    }

    public void RenderSnapshots(Action<FrameworkElement, string> save)
    {
        var demoThumb = CaptureLibrary.CreateDemoThumbnail(Color.FromRgb(42, 118, 224), Color.FromRgb(124, 58, 237));
        _st.GlanceThumbnail = demoThumb;
        _st.GlanceTitle = "Recording_20261202_140512.mp4";
        _st.GlanceMeta = "00:42 · 14.8 MB · 14:05";
        _st.GlanceFilePath = @"C:\Users\Demo\Videos\MyIsland\Recording_20261202_140512.mp4";
        _st.GlanceHasFile = true;
        _st.GlancePriority = GlancePriority.CaptureToast;
        _st.HasGlance = true;

        var glanceView = CaptureSegments.Glance(_st, () => { }, () => { }, () => { }, () => { }, () => { });
        var host = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4, 12, 4),
            Child = glanceView,
        };
        host.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SurfaceBrush");
        host.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "StrokeBrush");

        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = 0,
            Content = host,
        };
        win.Show();
        try
        {
            win.UpdateLayout();
            save((FrameworkElement)win.Content, "capture-glance");
        }
        finally
        {
            win.Close();
        }

        _st.HasGlance = false;
        _st.GlancePriority = GlancePriority.Default;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _countdownTimer?.Stop();
        _recTickTimer?.Stop();
        _glanceTimer?.Stop();
        _regionBorderOverlay?.Close();
        _regionBorderOverlay = null;
        _recorder?.Dispose();
        _micWatch?.Dispose();
        _camWatch?.Dispose();
    }
}
