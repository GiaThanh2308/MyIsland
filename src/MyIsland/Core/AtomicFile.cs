namespace MyIsland.Core;

/// <summary>
/// Crash-safe atomic file writer: writes to a sibling <c>.tmp</c> file with disk flush, then swaps into place via
/// <see cref="File.Replace(string, string, string?, bool)"/> (or <see cref="File.Move(string, string, bool)"/> on first write).
/// </summary>
public static class AtomicFile
{
    public static void WriteBytes(string path, ReadOnlySpan<byte> bytes)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = full + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            SwapIntoPlace(tmp, full);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    public static void WriteText(string path, string text) =>
        WriteBytes(path, System.Text.Encoding.UTF8.GetBytes(text));

    static void SwapIntoPlace(string tmp, string dest)
    {
        if (File.Exists(dest))
        {
            try
            {
                File.Replace(tmp, dest, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (FileNotFoundException)
            {
                // Target disappeared between Exists and Replace; fall through to Move.
            }
            catch (PlatformNotSupportedException)
            {
            }
        }
        File.Move(tmp, dest, overwrite: true);
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
