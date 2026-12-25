using SkiaSharp;

namespace MyIsland.Theme.BackdropMedia;

/// <summary>
/// Streaming decoder for GIF, Animated WebP, and static images backed by <see cref="SKCodec"/>.
/// Maintains a single composition canvas (no frame list caching) and handles disposal methods properly.
/// </summary>
internal sealed class SkiaAnimatedBackdropSource : IBackdropMediaSource
{
    readonly FileStream _stream;
    readonly SKCodec _codec;
    readonly SKCodecFrameInfo[] _frameInfos;
    readonly int _frameCount;
    readonly int _srcWidth;
    readonly int _srcHeight;
    readonly int _outWidth;
    readonly int _outHeight;
    readonly bool _needsScale;
    readonly SKImageInfo _compInfo;

    SKBitmap? _composition;
    SKBitmap? _scaledOutput;
    byte[]? _prevBackup;
    int _nextIndex;
    int _lastDecodedIndex = -1;
    bool _staticDecoded;
    bool _disposed;

    static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    SkiaAnimatedBackdropSource(
        FileStream stream,
        SKCodec codec,
        SKCodecFrameInfo[] frameInfos,
        int maxWidth,
        int maxHeight)
    {
        _stream = stream;
        _codec = codec;
        _frameInfos = frameInfos;
        _frameCount = Math.Max(1, codec.FrameCount);
        _srcWidth = codec.Info.Width;
        _srcHeight = codec.Info.Height;
        (_outWidth, _outHeight) = BackdropMediaProbe.FitWithin(_srcWidth, _srcHeight, maxWidth, maxHeight);
        _needsScale = _outWidth != _srcWidth || _outHeight != _srcHeight;
        _compInfo = new SKImageInfo(_srcWidth, _srcHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
    }

    public static SkiaAnimatedBackdropSource? Open(string path, int maxWidth, int maxHeight, out string? error)
    {
        error = null;
        FileStream? stream = null;
        SKCodec? codec = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            codec = SKCodec.Create(stream);
            if (codec is null)
            {
                stream.Dispose();
                error = "Unsupported or unreadable image format.";
                return null;
            }
            if (codec.Info.Width <= 0 || codec.Info.Height <= 0)
            {
                codec.Dispose();
                stream.Dispose();
                error = "Image has invalid dimensions.";
                return null;
            }
            var infos = codec.FrameCount > 1 ? codec.FrameInfo : [];
            return new SkiaAnimatedBackdropSource(stream, codec, infos, maxWidth, maxHeight);
        }
        catch (Exception ex)
        {
            codec?.Dispose();
            stream?.Dispose();
            error = ex.Message;
            return null;
        }
    }

    public bool IsAnimated => _frameCount > 1;
    public int PixelWidth => _outWidth;
    public int PixelHeight => _outHeight;
    public long Position => _lastDecodedIndex >= 0 ? _lastDecodedIndex : 0;

    public bool TryDecodeNextFrame(int minFrameIntervalMs, out SKBitmap? frame, out int delayMs)
    {
        frame = null;
        delayMs = 0;
        if (_disposed) return false;

        if (!IsAnimated)
        {
            if (!_staticDecoded)
            {
                if (!DecodeStatic()) return false;
                _staticDecoded = true;
            }
            frame = _needsScale ? _scaledOutput : _composition;
            delayMs = 0;
            return frame is not null;
        }

        if (_composition is null)
        {
            _composition = new SKBitmap(_compInfo);
            _composition.Erase(SKColors.Transparent);
            _lastDecodedIndex = -1;
        }

        if (_needsScale && _scaledOutput is null)
        {
            _scaledOutput = new SKBitmap(new SKImageInfo(_outWidth, _outHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        }

        var idx = _nextIndex;
        if (idx < 0 || idx >= _frameCount) idx = 0;

        // Apply disposal from previous frame BEFORE decoding current frame, unless Skia handles RequiredFrame.
        if (_lastDecodedIndex >= 0 && _lastDecodedIndex < _frameInfos.Length)
        {
            var prevInfo = _frameInfos[_lastDecodedIndex];
            if (prevInfo.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious && _prevBackup is not null)
            {
                RestoreBackup();
            }
            else if (prevInfo.DisposalMethod == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
            {
                _composition.Erase(SKColors.Transparent);
            }
        }

        var info = idx < _frameInfos.Length ? _frameInfos[idx] : default;
        var prior = info.RequiredFrame;
        var options = new SKCodecOptions(idx);

        // Save backup ONLY if this frame asks for RestorePrevious.
        if (info.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
        {
            SaveBackup();
        }

        if (prior >= 0 && prior == _lastDecodedIndex)
        {
            // Required frame is already in _composition; pass it so Skia composites cleanly.
            options = new SKCodecOptions(idx, prior);
        }
        else if (prior < 0)
        {
            _composition.Erase(SKColors.Transparent);
        }
        else
        {
            // Jump/seek mismatch: decode directly from frame 0 to the required frame without keeping frame list.
            _composition.Erase(SKColors.Transparent);
            for (int r = 0; r < idx; r++)
            {
                var rOpts = r == 0 ? new SKCodecOptions(0) : new SKCodecOptions(r, r - 1);
                var rRes = _codec.GetPixels(_compInfo, _composition.GetPixels(), rOpts);
                if (rRes is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    break;
            }
            options = new SKCodecOptions(idx, Math.Max(-1, idx - 1));
        }

        var result = _codec.GetPixels(_compInfo, _composition.GetPixels(), options);
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            // Attempt clean keyframe reset once on corrupted delta frame.
            Core.Log.Warn($"SkiaAnimatedBackdropSource frame {idx} decode failed: {result} (prior={prior})");
            _composition.Erase(SKColors.Transparent);
            _lastDecodedIndex = -1;
            _nextIndex = 0;
            return false;
        }

        _composition.NotifyPixelsChanged();
        _lastDecodedIndex = idx;
        _nextIndex = (idx + 1) % _frameCount;

        if (_needsScale && _scaledOutput is not null)
        {
            using var canvas = new SKCanvas(_scaledOutput);
            canvas.Clear(SKColors.Transparent);
            using var img = SKImage.FromBitmap(_composition);
            canvas.DrawImage(img, new SKRect(0, 0, _outWidth, _outHeight), LinearSampling);
            frame = _scaledOutput;
        }
        else
        {
            frame = _composition;
        }

        // Browser standard GIF/WebP timing normalization: < 20 ms -> 100 ms.
        int rawDelay = info.Duration;
        if (rawDelay < 20) rawDelay = 100;
        delayMs = minFrameIntervalMs > 0 ? Math.Max(rawDelay, minFrameIntervalMs) : rawDelay;
        return true;
    }

    bool DecodeStatic()
    {
        var targetInfo = new SKImageInfo(_outWidth, _outHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (!_needsScale)
        {
            _composition ??= new SKBitmap(_compInfo);
            var res = _codec.GetPixels(_compInfo, _composition.GetPixels());
            if (res is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return false;
            _composition.NotifyPixelsChanged();
            return true;
        }

        // Decode into composition at source size once, downscale immediately into _scaledOutput, then drop _composition!
        using var full = new SKBitmap(_compInfo);
        var result = _codec.GetPixels(_compInfo, full.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return false;
        full.NotifyPixelsChanged();

        _scaledOutput ??= new SKBitmap(targetInfo);
        using (var canvas = new SKCanvas(_scaledOutput))
        {
            canvas.Clear(SKColors.Transparent);
            using var img = SKImage.FromBitmap(full);
            canvas.DrawImage(img, new SKRect(0, 0, _outWidth, _outHeight), LinearSampling);
        }
        return true;
    }

    void SaveBackup()
    {
        if (_composition is null) return;
        var bytes = _composition.ByteCount;
        if (_prevBackup is null || _prevBackup.Length != bytes)
            _prevBackup = new byte[bytes];
        System.Runtime.InteropServices.Marshal.Copy(_composition.GetPixels(), _prevBackup, 0, bytes);
    }

    void RestoreBackup()
    {
        if (_composition is null || _prevBackup is null) return;
        var bytes = Math.Min(_composition.ByteCount, _prevBackup.Length);
        System.Runtime.InteropServices.Marshal.Copy(_prevBackup, 0, _composition.GetPixels(), bytes);
        _composition.NotifyPixelsChanged();
    }

    public void Reset()
    {
        _nextIndex = 0;
        _lastDecodedIndex = -1;
        _staticDecoded = false;
        _composition?.Erase(SKColors.Transparent);
    }

    public void Seek(long position)
    {
        if (!IsAnimated || _frameCount <= 0) return;
        _nextIndex = (int)Math.Clamp(position, 0, _frameCount - 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _prevBackup = null;
        _scaledOutput?.Dispose();
        _scaledOutput = null;
        _composition?.Dispose();
        _composition = null;
        _codec.Dispose();
        _stream.Dispose();
    }
}
