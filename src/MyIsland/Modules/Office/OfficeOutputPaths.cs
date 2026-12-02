using System.IO;
using MyIsland.Core;

namespace MyIsland.Modules.Office;

/// <summary>
/// Resolves non-destructive output directories, generates collision-free filenames (e.g. <c>output (1).pdf</c>),
/// and commits output files atomically via temp file + move.
/// </summary>
public static class OfficeOutputPaths
{
    public static string DefaultDocumentsOfficeDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MyIsland", "Office");

    public static string ResolveOutputDir(OfficeSettings settings, string? sampleInputPath = null)
    {
        if (settings.OutputFolderMode == OfficeOutputFolderMode.NextToSource && !string.IsNullOrWhiteSpace(sampleInputPath))
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(sampleInputPath));
            if (!string.IsNullOrWhiteSpace(parent)) return parent;
        }
        if (!string.IsNullOrWhiteSpace(settings.CustomOutputFolder))
            return Path.GetFullPath(settings.CustomOutputFolder);
        return DefaultDocumentsOfficeDir;
    }

    /// <summary>
    /// Returns a unique non-existing path in <paramref name="directory"/>:
    /// tries <c>{baseName}{ext}</c>, then <c>{baseName} (1){ext}</c>, <c>{baseName} (2){ext}</c>...
    /// Also skips any path present in <paramref name="forbiddenPaths"/> so original source files are never overwritten.
    /// </summary>
    public static string GetUniquePath(
        string directory,
        string baseNameWithoutExtension,
        string extension,
        ISet<string>? forbiddenPaths = null)
    {
        Directory.CreateDirectory(directory);
        var cleanBase = SanitizeFileName(baseNameWithoutExtension);
        if (string.IsNullOrWhiteSpace(cleanBase)) cleanBase = "output";
        var ext = extension.StartsWith('.') ? extension : "." + extension;

        bool IsTaken(string candidate)
        {
            if (File.Exists(candidate) || Directory.Exists(candidate)) return true;
            return forbiddenPaths is not null && forbiddenPaths.Contains(Path.GetFullPath(candidate));
        }

        var first = Path.GetFullPath(Path.Combine(directory, cleanBase + ext));
        if (!IsTaken(first)) return first;

        for (var i = 1; ; i++)
        {
            var candidate = Path.GetFullPath(Path.Combine(directory, $"{cleanBase} ({i}){ext}"));
            if (!IsTaken(candidate)) return candidate;
        }
    }

    /// <summary>Writes bytes atomically to <paramref name="destinationPath"/> using <see cref="AtomicFile.WriteBytes"/>.</summary>
    public static void WriteBytesAtomic(string destinationPath, ReadOnlySpan<byte> bytes) =>
        AtomicFile.WriteBytes(destinationPath, bytes);

    /// <summary>
    /// Runs <paramref name="writeToTemp"/> with a sibling temporary file path and atomically moves it into
    /// <paramref name="destinationPath"/> once completed. Cleans up temp file on error or cancellation.
    /// </summary>
    public static void WriteViaTempFile(string destinationPath, Action<string> writeToTemp)
    {
        var full = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var ext = Path.GetExtension(full);
        var stem = Path.GetFileNameWithoutExtension(full);
        var tmp = Path.Combine(dir, $".{stem}.{Guid.NewGuid():N}.tmp{ext}");
        try
        {
            writeToTemp(tmp);
            if (!File.Exists(tmp))
                throw new IOException($"Tệp tạm không được tạo: {tmp}");
            if (File.Exists(full))
                File.Replace(tmp, full, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tmp, full, overwrite: false);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim('.', ' ');
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824.0:0.0} GB",
        >= 1L << 20 => $"{bytes / 1048576.0:0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };

    public static string FormatSavedDelta(long inputBytes, long outputBytes)
    {
        if (inputBytes <= 0) return FormatBytes(outputBytes);
        var pct = (int)Math.Round((inputBytes - outputBytes) * 100.0 / inputBytes);
        return pct >= 0
            ? $"{FormatBytes(inputBytes)} -> {FormatBytes(outputBytes)} (-{pct}%)"
            : $"{FormatBytes(inputBytes)} -> {FormatBytes(outputBytes)} (+{-pct}%)";
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
