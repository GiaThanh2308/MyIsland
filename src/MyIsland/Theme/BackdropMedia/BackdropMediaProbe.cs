using SkiaSharp;

namespace MyIsland.Theme.BackdropMedia;

internal readonly record struct BackdropMediaProbeResult(
    bool Ok,
    bool IsAnimated,
    int Width,
    int Height,
    string? Error);

/// <summary>Extension checks, aspect-fit sizing, probing, and factory for backdrop media decoders.</summary>
internal static class BackdropMediaProbe
{
    public static readonly string[] SupportedExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".mp4"];

    public static bool IsSupportedExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsVideoExtension(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase);

    public static bool IsPotentiallyAnimatedExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
    }

    public static (int Width, int Height) FitWithin(int srcW, int srcH, int maxW, int maxH)
    {
        if (srcW <= 0 || srcH <= 0) return (Math.Max(1, maxW), Math.Max(1, maxH));
        if (srcW <= maxW && srcH <= maxH) return (srcW, srcH);
        double scale = Math.Min((double)maxW / srcW, (double)maxH / srcH);
        return (Math.Max(1, (int)Math.Round(srcW * scale)), Math.Max(1, (int)Math.Round(srcH * scale)));
    }

    /// <summary>Opens a streaming decoder and closes it immediately after reading metadata (zero persistent memory).</summary>
    public static BackdropMediaProbeResult Probe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new(false, false, 0, 0, "File not found.");

        if (!IsSupportedExtension(path))
            return new(false, false, 0, 0, "Unsupported file type.");

        using var src = Open(path, 720, 380, out var error);
        if (src is null)
            return new(false, false, 0, 0, error ?? "Could not decode this file.");

        return new(true, src.IsAnimated, src.PixelWidth, src.PixelHeight, null);
    }

    public static bool ProbeIsAnimated(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsPotentiallyAnimatedExtension(path) || !File.Exists(path))
            return false;
        if (IsVideoExtension(path))
            return true;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var codec = SKCodec.Create(stream);
            return codec is not null && codec.FrameCount > 1;
        }
        catch { return false; }
    }

    public static IBackdropMediaSource? Open(string path, int maxWidth, int maxHeight, out string? error)
    {
        if (IsVideoExtension(path))
            return MfVideoBackdropSource.Open(path, maxWidth, maxHeight, out error);
        return SkiaAnimatedBackdropSource.Open(path, maxWidth, maxHeight, out error);
    }
}
