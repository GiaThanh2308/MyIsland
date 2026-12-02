namespace MyIsland.Modules.Capture;

public enum VideoQuality { Standard, High }

/// <summary>Settings persisted at %LocalAppData%\MyIsland\capture.json.</summary>
public sealed class CaptureSettings
{
    public int Fps { get; set; } = 30;
    public VideoQuality Quality { get; set; } = VideoQuality.Standard;
    public bool RecordCursor { get; set; } = true;
    public bool CountdownEnabled { get; set; } = true;
    public bool ExcludeMyIslandFromCapture { get; set; } = true;
    public bool SystemAudioEnabled { get; set; } = true;
    public bool MicAudioEnabled { get; set; }
    public string ScreenshotsDir { get; set; } = "";
    public string VideosDir { get; set; } = "";

    public static string DefaultScreenshotsDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MyIsland", "Screenshots");

    public static string DefaultVideosDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MyIsland");

    public string ResolveScreenshotsDir() =>
        string.IsNullOrWhiteSpace(ScreenshotsDir) ? DefaultScreenshotsDir() : Path.GetFullPath(ScreenshotsDir);

    public string ResolveVideosDir() =>
        string.IsNullOrWhiteSpace(VideosDir) ? DefaultVideosDir() : Path.GetFullPath(VideosDir);

    public int EffectiveFps => Fps >= 60 ? 60 : 30;

    public int EffectiveVideoBitrate(int width, int height)
    {
        long pixels = (long)Math.Max(1, width) * Math.Max(1, height);
        bool isHighRes = pixels > 1920L * 1080L;
        bool fps60 = EffectiveFps >= 60;
        return (Quality, isHighRes, fps60) switch
        {
            (VideoQuality.High, true, true) => 20_000_000,
            (VideoQuality.High, true, false) => 14_000_000,
            (VideoQuality.High, false, true) => 14_000_000,
            (VideoQuality.High, false, false) => 10_000_000,
            (VideoQuality.Standard, true, true) => 12_000_000,
            (VideoQuality.Standard, true, false) => 8_000_000,
            (VideoQuality.Standard, false, true) => 8_000_000,
            _ => 5_000_000,
        };
    }
}
