using SkiaSharp;

namespace MyIsland.Theme.BackdropMedia;

/// <summary>
/// Streaming single-frame media decoder for custom Glass backgrounds (GIF, Animated WebP, MP4, static images).
/// Implementations MUST NOT cache a list of decoded frames in memory; only a single composition canvas is reused.
/// </summary>
internal interface IBackdropMediaSource : IDisposable
{
    bool IsAnimated { get; }
    int PixelWidth { get; }
    int PixelHeight { get; }

    /// <summary>Current playback position in 100 ns units (for MP4 resume after idle release) or frame index for GIF/WebP.</summary>
    long Position { get; }

    /// <summary>
    /// Decodes the next frame into the source's reusable buffer.
    /// The returned <see cref="SKBitmap"/> is owned by the source and valid only until the next call or <see cref="IDisposable.Dispose"/>.
    /// </summary>
    /// <param name="minFrameIntervalMs">Minimum desired interval between frames (used by video sources to skip excess frames).</param>
    /// <param name="frame">Reusable bitmap holding the decoded frame.</param>
    /// <param name="delayMs">Recommended delay before showing the next frame (0 for static media).</param>
    bool TryDecodeNextFrame(int minFrameIntervalMs, out SKBitmap? frame, out int delayMs);

    /// <summary>Resets playback to the beginning of the media.</summary>
    void Reset();

    /// <summary>Attempts to resume near a previously saved <see cref="Position"/> after idle decoder release.</summary>
    void Seek(long position);
}
