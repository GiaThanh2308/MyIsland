using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MyIsland.Core;

namespace MyIsland.Modules.Clipboard;

public static class ClipboardCrypto
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MyIsland.Clipboard.DPAPI.v1");

    public static byte[] Protect(byte[] plainBytes) =>
        ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);

    public static byte[] Unprotect(byte[] protectedBytes) =>
        ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
}

internal sealed class StoredClipboardArchive
{
    public int Version { get; set; } = 1;
    public List<StoredClipItem> Items { get; set; } = new();
}

internal sealed class StoredClipItem
{
    public string Id { get; set; } = "";
    public ClipKind Kind { get; set; }
    public string Text { get; set; } = "";
    public string? ImageFileName { get; set; }
    public bool Pinned { get; set; }
    public DateTime Created { get; set; }
}

/// <summary>
/// Persists clipboard history encrypted via DPAPI (<see cref="DataProtectionScope.CurrentUser"/>) at <c>clipboard.dat</c>,
/// and stores image payloads under <c>clipboard_images\</c> with atomic writes and automatic orphan cleanup.
/// </summary>
public sealed class ClipboardStore
{
    const int MaxPersistChars = 100_000;
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public string DataFile { get; }
    public string ImagesDir { get; }

    public ClipboardStore(string? dataDir = null)
    {
        var root = string.IsNullOrWhiteSpace(dataDir) ? Paths.DataDir : Path.GetFullPath(dataDir);
        DataFile = Path.Combine(root, "clipboard.dat");
        ImagesDir = Path.Combine(root, "clipboard_images");
    }

    public void Save(IEnumerable<ClipEntry> entries, int maxEntries = 40)
    {
        var list = entries.Take(maxEntries).ToList();
        var activeImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archive = new StoredClipboardArchive();

        foreach (var e in list)
        {
            if (e.IsImage)
            {
                if (string.IsNullOrWhiteSpace(e.ImageFileName))
                    e.ImageFileName = e.Id + ".png";
                var imgPath = Path.Combine(ImagesDir, e.ImageFileName);
                if (!File.Exists(imgPath) && e.Png is { Length: > 0 } png)
                    AtomicFile.WriteBytes(imgPath, png);
                if (File.Exists(imgPath))
                {
                    activeImages.Add(e.ImageFileName);
                    archive.Items.Add(new StoredClipItem
                    {
                        Id = e.Id,
                        Kind = ClipKind.Image,
                        ImageFileName = e.ImageFileName,
                        Pinned = e.Pinned,
                        Created = e.Created,
                    });
                }
            }
            else if (e.Text.Length <= MaxPersistChars)
            {
                archive.Items.Add(new StoredClipItem
                {
                    Id = e.Id,
                    Kind = e.Kind,
                    Text = e.Text,
                    Pinned = e.Pinned,
                    Created = e.Created,
                });
            }
        }

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(archive, JsonOpts);
        var encrypted = ClipboardCrypto.Protect(jsonBytes);
        AtomicFile.WriteBytes(DataFile, encrypted);
        CleanupOrphanedImages(activeImages);
    }

    public void ClearPersisted()
    {
        try { if (File.Exists(DataFile)) File.Delete(DataFile); } catch (Exception ex) { Log.Warn("Failed to delete clipboard.dat", ex); }
        CleanupOrphanedImages([]);
    }

    public byte[]? LoadImageBytes(string? imageFileName)
    {
        if (string.IsNullOrWhiteSpace(imageFileName)) return null;
        var safeName = Path.GetFileName(imageFileName);
        var path = Path.Combine(ImagesDir, safeName);
        if (!File.Exists(path)) return null;
        try { return File.ReadAllBytes(path); }
        catch (Exception ex) { Log.Warn($"Failed reading clipboard image '{safeName}'", ex); return null; }
    }

    public void SaveImageBytes(string imageFileName, byte[] pngBytes)
    {
        var safeName = Path.GetFileName(imageFileName);
        AtomicFile.WriteBytes(Path.Combine(ImagesDir, safeName), pngBytes);
    }

    public void DeleteImage(string? imageFileName)
    {
        if (string.IsNullOrWhiteSpace(imageFileName)) return;
        var path = Path.Combine(ImagesDir, Path.GetFileName(imageFileName));
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log.Warn($"Failed deleting clipboard image '{imageFileName}'", ex); }
    }

    public void CleanupOrphanedImages(IEnumerable<string> activeFileNames)
    {
        if (!Directory.Exists(ImagesDir)) return;
        var active = new HashSet<string>(activeFileNames.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n))!, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(ImagesDir))
            {
                var name = Path.GetFileName(file);
                if (!active.Contains(name))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch (Exception ex) { Log.Warn("Cleaning clipboard_images failed", ex); }
    }

    public List<ClipEntry> Load(int maxEntries = 40)
    {
        var result = new List<ClipEntry>();
        var activeImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(DataFile))
        {
            CleanupOrphanedImages(activeImages);
            return result;
        }

        try
        {
            var encrypted = File.ReadAllBytes(DataFile);
            var jsonBytes = ClipboardCrypto.Unprotect(encrypted);
            var archive = JsonSerializer.Deserialize<StoredClipboardArchive>(jsonBytes, JsonOpts);
            if (archive?.Items is null) return result;

            foreach (var s in archive.Items.Take(maxEntries))
            {
                var created = s.Created == default ? DateTime.Now : s.Created;
                if (s.Kind == ClipKind.Image)
                {
                    if (string.IsNullOrWhiteSpace(s.ImageFileName)) continue;
                    var png = LoadImageBytes(s.ImageFileName);
                    if (png is null) continue;
                    var entry = ClipProcessor.FromPngBytes(png, string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N")[..12] : s.Id, s.ImageFileName, created, s.Pinned);
                    if (entry is not null)
                    {
                        activeImages.Add(s.ImageFileName);
                        result.Add(entry);
                    }
                }
                else if (ClipProcessor.FromText(s.Text, string.IsNullOrWhiteSpace(s.Id) ? null : s.Id) is { } entry)
                {
                    entry.Pinned = s.Pinned;
                    entry.Created = created;
                    result.Add(entry);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Loading encrypted clipboard.dat failed", ex);
        }

        CleanupOrphanedImages(activeImages);
        return result;
    }
}
