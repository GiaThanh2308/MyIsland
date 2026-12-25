using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Theme.BackdropMedia;
using SkiaSharp;

namespace MyIsland.Theme;

/// <summary>
/// Manages streaming decode, Skia focal crop + SIMD blur, single reusable <see cref="WriteableBitmap"/> output,
/// pause-on-idle playback loop, and 7-second idle decoder release.
/// </summary>
internal sealed class AnimatedBackdropController : IDisposable
{
    public const int MaxWidth = 720;
    public const int MaxHeight = 380;
    public const int IdleReleaseMs = 7000;

    static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    readonly Dispatcher _dispatcher;
    readonly object _gate = new();
    readonly object _frameLock = new();
    readonly System.Threading.Timer _idleTimer;

    // Protected by _gate (background decode thread + state updates)
    IBackdropMediaSource? _source;
    SKSurface? _workSurface;
    SKImageFilter? _blurFilter;
    SKPaint? _blurPaint;
    int _cachedBlurRadius = -1;
    int _workW, _workH;
    long _savedPosition;

    // Double-buffered staging array for thread-safe blit to UI WriteableBitmap (zero per-frame allocs).
    byte[]? _staging;
    int _stagingW, _stagingH, _stagingStride;
    bool _framePending;

    // UI-thread state
    WriteableBitmap? _targetBitmap;
    string _currentPath = "";
    int _blurRadius;
    int _focalX = 50;
    int _focalY = 50;
    bool _isAnimated;
    bool _offscreen;
    bool _disposed;

    // Active playback loop
    CancellationTokenSource? _loopCts;
    Task? _loopTask;
    int _activeLoopIntervalMs;
    BackdropPlaybackDecision _lastDecision;

    public AnimatedBackdropController(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _idleTimer = new System.Threading.Timer(_ => ReleaseDecoderOnIdle(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public WriteableBitmap? TargetBitmap => _targetBitmap;
    public bool IsAnimated => _isAnimated;
    public bool HasMedia => !string.IsNullOrEmpty(_currentPath) && _targetBitmap is not null;
    public string CurrentPath => _currentPath;

    /// <summary>Raised on UI thread when a new frame has been written into <see cref="TargetBitmap"/>.</summary>
    public event Action<WriteableBitmap?>? FramePresented;

    /// <summary>Raised on UI thread when opening or decoding media fails.</summary>
    public event Action<string, string>? MediaFailed;

    /// <summary>Raised on UI thread when media metadata changes (e.g. static vs animated).</summary>
    public event Action<bool>? MediaMetadataChanged;

    /// <summary>Computes aspect-fill destination rect matching <c>NotchWindow.UpdateBackgroundClipAndLayout</c>.</summary>
    public static SKRect ComputeCropRect(int srcW, int srcH, int dstW, int dstH, int focalX, int focalY)
    {
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            return SKRect.Create(0, 0, Math.Max(0, dstW), Math.Max(0, dstH));

        float scale = Math.Max((float)dstW / srcW, (float)dstH / srcH);
        float sw = srcW * scale;
        float sh = srcH * scale;
        float fx = Math.Clamp(focalX, 0, 100) / 100f;
        float fy = Math.Clamp(focalY, 0, 100) / 100f;
        float left = -(sw - dstW) * fx;
        float top = -(sh - dstH) * fy;
        return new SKRect(left, top, left + sw, top + sh);
    }

    /// <summary>Loads a backdrop file (static or animated). Decodes frame 0 on thread pool and disposes decoder immediately when offscreen.</summary>
    public async Task<bool> LoadAsync(string? path, int blurRadius, int focalX, int focalY, bool offscreen, CancellationToken ct = default)
    {
        StopLoop();
        DisarmIdleTimer();

        var cleanPath = path?.Trim() ?? "";
        _blurRadius = Math.Clamp(blurRadius, 0, 24);
        _focalX = Math.Clamp(focalX, 0, 100);
        _focalY = Math.Clamp(focalY, 0, 100);
        _offscreen = offscreen;

        if (_disposed || string.IsNullOrEmpty(cleanPath) || !File.Exists(cleanPath))
        {
            ClearMediaInternal();
            return false;
        }

        var pathChanged = !string.Equals(_currentPath, cleanPath, StringComparison.OrdinalIgnoreCase);
        _currentPath = cleanPath;
        if (pathChanged) _savedPosition = 0;

        DisposeSource();

        try
        {
            var result = await Task.Run(() => DecodeFirstFrame(cleanPath, offscreen, ct), ct);
            if (_disposed || ct.IsCancellationRequested || !string.Equals(_currentPath, cleanPath, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!result.Ok)
            {
                ClearMediaInternal();
                MediaFailed?.Invoke(cleanPath, result.Error ?? "Could not decode media.");
                return false;
            }

            _isAnimated = result.IsAnimated;
            MediaMetadataChanged?.Invoke(_isAnimated);

            if (offscreen || !_isAnimated)
            {
                // Diagnostic mode or static image: keep ONLY the frozen bitmap, free decoder immediately!
                DisposeSource();
            }
            else if (!_lastDecision.ShouldPlay)
            {
                ArmIdleTimer();
            }

            PresentPendingFrameOnUi();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("AnimatedBackdropController load failed", ex);
            if (!_disposed)
            {
                ClearMediaInternal();
                MediaFailed?.Invoke(cleanPath, ex.Message);
            }
            return false;
        }
    }

    /// <summary>Updates blur radius and focal point. If currently paused on a static/animated file, re-renders frame cleanly when needed.</summary>
    public void UpdateVisualParams(int blurRadius, int focalX, int focalY)
    {
        var newBlur = Math.Clamp(blurRadius, 0, 24);
        var blurChanged = newBlur != _blurRadius;
        _blurRadius = newBlur;
        _focalX = Math.Clamp(focalX, 0, 100);
        _focalY = Math.Clamp(focalY, 0, 100);

        if (blurChanged && !string.IsNullOrEmpty(_currentPath) && !_lastDecision.ShouldPlay)
        {
            _ = ReRenderCurrentPausedFrameAsync();
        }
    }

    /// <summary>Applies a new <see cref="BackdropPlaybackDecision"/> from <see cref="BackdropPlaybackPolicy"/>.</summary>
    public void ApplyDecision(BackdropPlaybackDecision decision)
    {
        if (_disposed) return;
        _lastDecision = decision;

        if (!decision.ShouldPlay || string.IsNullOrEmpty(_currentPath) || !_isAnimated)
        {
            StopLoop();
            if (!string.IsNullOrEmpty(_currentPath) && _isAnimated && !_offscreen)
                ArmIdleTimer();
            return;
        }

        DisarmIdleTimer();
        StartLoop(decision.FrameIntervalMs);
    }

    /// <summary>Releases all media resources immediately (e.g. background removed or app exit).</summary>
    public void Clear()
    {
        StopLoop();
        DisarmIdleTimer();
        ClearMediaInternal();
    }

    void ClearMediaInternal()
    {
        _currentPath = "";
        _isAnimated = false;
        _savedPosition = 0;
        DisposeSource();
        lock (_gate)
        {
            _workSurface?.Dispose();
            _workSurface = null;
            _workW = 0;
            _workH = 0;
            _blurPaint?.Dispose();
            _blurPaint = null;
            _blurFilter?.Dispose();
            _blurFilter = null;
            _cachedBlurRadius = -1;
        }
        lock (_frameLock)
        {
            _staging = null;
            _stagingW = 0;
            _stagingH = 0;
            _stagingStride = 0;
            _framePending = false;
        }
        _targetBitmap = null;
        MediaMetadataChanged?.Invoke(false);
        FramePresented?.Invoke(null);
    }

    (bool Ok, bool IsAnimated, string? Error) DecodeFirstFrame(string path, bool offscreen, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var src = BackdropMediaProbe.Open(path, MaxWidth, MaxHeight, out var err);
            if (src is null)
                return (false, false, err);

            if (!src.TryDecodeNextFrame(0, out var first, out _) || first is null)
            {
                src.Dispose();
                return (false, false, "Failed to decode first frame.");
            }

            ProcessAndStageFrame(first);
            bool animated = src.IsAnimated;

            if (offscreen || !animated)
            {
                src.Dispose();
            }
            else
            {
                _source?.Dispose();
                _source = src;
            }
            return (true, animated, null);
        }
    }

    async Task ReRenderCurrentPausedFrameAsync()
    {
        var path = _currentPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        var pos = _savedPosition;
        try
        {
            await Task.Run(() =>
            {
                lock (_gate)
                {
                    if (_disposed || !string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
                        return;
                    var tempOpen = _source is null;
                    var src = _source ?? BackdropMediaProbe.Open(path, MaxWidth, MaxHeight, out _);
                    if (src is null) return;
                    try
                    {
                        if (src.IsAnimated && pos > 0) src.Seek(pos);
                        if (src.TryDecodeNextFrame(0, out var frame, out _) && frame is not null)
                            ProcessAndStageFrame(frame);
                    }
                    finally
                    {
                        if (tempOpen) src.Dispose();
                    }
                }
            });
            if (!_disposed && string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
                PresentPendingFrameOnUi();
        }
        catch (Exception ex)
        {
            Log.Warn("AnimatedBackdropController blur refresh failed", ex);
        }
    }

    void StartLoop(int minIntervalMs)
    {
        if (_loopCts is not null && _activeLoopIntervalMs == minIntervalMs)
            return;

        StopLoop();
        _activeLoopIntervalMs = minIntervalMs;
        var cts = _loopCts = new CancellationTokenSource();
        var token = cts.Token;
        var path = _currentPath;

        _loopTask = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    sw.Restart();
                    int delayMs = Math.Max(16, minIntervalMs);
                    bool gotFrame = false;

                    lock (_gate)
                    {
                        if (_disposed || token.IsCancellationRequested || !string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
                            break;

                        if (_source is null)
                        {
                            _source = BackdropMediaProbe.Open(path, MaxWidth, MaxHeight, out var openErr);
                            if (_source is null)
                            {
                                var err = openErr ?? "Failed to reopen media.";
                                _dispatcher.BeginInvoke(() => MediaFailed?.Invoke(path, err));
                                break;
                            }
                            if (_savedPosition > 0 && _source.IsAnimated)
                                _source.Seek(_savedPosition);
                        }

                        if (_source.TryDecodeNextFrame(minIntervalMs, out var frame, out var frameDelay) && frame is not null)
                        {
                            _savedPosition = _source.Position;
                            ProcessAndStageFrame(frame);
                            delayMs = frameDelay > 0 ? frameDelay : minIntervalMs;
                            gotFrame = true;
                        }
                        else if (!_source.IsAnimated)
                        {
                            break;
                        }
                    }

                    if (gotFrame && !token.IsCancellationRequested)
                    {
                        _ = _dispatcher.BeginInvoke(DispatcherPriority.Render, PresentPendingFrameOnUi);
                    }

                    var elapsed = (int)sw.ElapsedMilliseconds;
                    var wait = Math.Max(4, delayMs - elapsed);
                    await Task.Delay(wait, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Warn("AnimatedBackdropController playback loop stopped", ex);
            }
        }, token);
    }

    void StopLoop()
    {
        var cts = _loopCts;
        _loopCts = null;
        _loopTask = null;
        _activeLoopIntervalMs = 0;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    void ArmIdleTimer()
    {
        if (_disposed) return;
        _idleTimer.Change(IdleReleaseMs, Timeout.Infinite);
    }

    void DisarmIdleTimer() => _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);

    void ReleaseDecoderOnIdle()
    {
        if (_disposed || _lastDecision.ShouldPlay) return;
        DisposeSource();
    }

    void DisposeSource()
    {
        lock (_gate)
        {
            if (_source is null) return;
            try
            {
                if (_source.IsAnimated) _savedPosition = _source.Position;
                _source.Dispose();
            }
            catch { }
            _source = null;
        }
    }

    void ProcessAndStageFrame(SKBitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        if (w <= 0 || h <= 0) return;

        if (_workSurface is null || _workW != w || _workH != h)
        {
            _workSurface?.Dispose();
            _workSurface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            _workW = w;
            _workH = h;
        }
        if (_workSurface is null) return;

        if (_cachedBlurRadius != _blurRadius)
        {
            _blurPaint?.Dispose();
            _blurFilter?.Dispose();
            _cachedBlurRadius = _blurRadius;
            if (_blurRadius > 0)
            {
                // Scale sigma proportionally for downscaled <=720x380 surface.
                float sigma = Math.Max(0.8f, _blurRadius * 0.7f);
                _blurFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
                _blurPaint = new SKPaint { ImageFilter = _blurFilter, IsAntialias = false };
            }
            else
            {
                _blurFilter = null;
                _blurPaint = null;
            }
        }

        var canvas = _workSurface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_blurPaint is not null)
        {
            using var img = SKImage.FromBitmap(src);
            canvas.DrawImage(img, new SKRect(0, 0, w, h), LinearSampling, _blurPaint);
        }
        else
        {
            canvas.DrawBitmap(src, 0, 0);
        }

        using var pix = _workSurface.PeekPixels();
        if (pix is null) return;
        var ptr = pix.GetPixels();
        if (ptr == 0) return;
        int stride = pix.RowBytes;
        int totalBytes = stride * h;

        lock (_frameLock)
        {
            if (_staging is null || _staging.Length != totalBytes)
                _staging = new byte[totalBytes];
            Marshal.Copy(ptr, _staging, 0, totalBytes);
            _stagingW = w;
            _stagingH = h;
            _stagingStride = stride;
            _framePending = true;
        }
    }

    void PresentPendingFrameOnUi()
    {
        if (_disposed || !_dispatcher.CheckAccess()) return;

        byte[]? buf;
        int w, h, stride;
        lock (_frameLock)
        {
            if (!_framePending || _staging is null || _stagingW <= 0 || _stagingH <= 0)
                return;
            buf = _staging;
            w = _stagingW;
            h = _stagingH;
            stride = _stagingStride;
            _framePending = false;
        }

        if (_targetBitmap is null || _targetBitmap.PixelWidth != w || _targetBitmap.PixelHeight != h)
        {
            _targetBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
        }

        _targetBitmap.WritePixels(new Int32Rect(0, 0, w, h), buf, stride, 0);
        FramePresented?.Invoke(_targetBitmap);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLoop();
        _idleTimer.Dispose();
        DisposeSource();
        lock (_gate)
        {
            _workSurface?.Dispose();
            _workSurface = null;
            _blurPaint?.Dispose();
            _blurPaint = null;
            _blurFilter?.Dispose();
            _blurFilter = null;
        }
        lock (_frameLock)
        {
            _staging = null;
        }
        _targetBitmap = null;
    }
}
