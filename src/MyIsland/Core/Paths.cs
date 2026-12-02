namespace MyIsland.Core;

public static class Paths
{
    /// <summary>%LocalAppData%\MyIsland, or the full path in MYISLAND_DATA_DIR (parallel test runs).</summary>
    public static readonly string DataDir = Directory.CreateDirectory(
        Environment.GetEnvironmentVariable("MYISLAND_DATA_DIR") is { Length: > 0 } d
            ? Path.GetFullPath(d)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland")).FullName;

    public static readonly string LogDir = Directory.CreateDirectory(Path.Combine(DataDir, "logs")).FullName;
}
