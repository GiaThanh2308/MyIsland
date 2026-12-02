using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyIsland.Core;

namespace MyIsland.Modules.Capture;

public enum CaptureItemKind { Screenshot, Video }

public sealed class CaptureRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public CaptureItemKind Kind { get; set; }
    public string FilePath { get; set; } = "";
    public string ThumbnailPath { get; set; } = "";
    public string FileName { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public int Width { get; set; }
    public int Height { get; set; }
    public long DurationMs { get; set; }
    public long FileSizeBytes { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public ImageSource? Thumbnail { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsVideo => Kind == CaptureItemKind.Video;

    [System.Text.Json.Serialization.JsonIgnore]
    public string KindBadge => IsVideo ? "MP4" : "PNG";

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayTitle => !string.IsNullOrWhiteSpace(FileName) ? FileName : (IsVideo ? "Video quay màn hình" : "Ảnh chụp màn hình");

    [System.Text.Json.Serialization.JsonIgnore]
    public string MetaText
    {
        get
        {
            var parts = new List<string>();
            if (IsVideo && DurationMs > 0)
                parts.Add(RecordingStateMachine.FormatDuration(TimeSpan.FromMilliseconds(DurationMs)));
            else if (Width > 0 && Height > 0)
                parts.Add($"{Width}×{Height}");
            if (FileSizeBytes > 0)
                parts.Add(CapturePathHelper.FormatFileSize(FileSizeBytes));
            parts.Add(CreatedAt.ToString("HH:mm", UiCulture.Value));
            return string.Join(" · ", parts);
        }
    }
}

internal sealed class StoredCaptureArchive
{
    public int Version { get; set; } = 1;
    public List<CaptureRecord> Items { get; set; } = new();
}

/// <summary>Pure path &amp; formatting utilities for safe collision-free screenshot/video output paths.</summary>
public static class CapturePathHelper
{
    static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "capture";
        var chars = name.Trim().Select(c => InvalidChars.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim('.', ' ');
        return cleaned.Length == 0 ? "capture" : cleaned;
    }

    public static string BuildSafeOutputPath(string directory, CaptureItemKind kind, DateTime timestamp, Func<string, bool>? existsCheck = null)
    {
        var dir = Path.GetFullPath(directory);
        var ext = kind == CaptureItemKind.Video ? ".mp4" : ".png";
        var prefix = kind == CaptureItemKind.Video ? "Recording" : "Screenshot";
        var stem = $"{prefix}_{timestamp:yyyyMMdd_HHmmss}";
        var exists = existsCheck ?? File.Exists;

        var candidate = Path.Combine(dir, stem + ext);
        if (!exists(candidate)) return candidate;

        for (int i = 1; i < 10_000; i++)
        {
            var numbered = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!exists(numbered)) return numbered;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{Math.Max(0, bytes)} B";
        if (bytes < 1024 * 1024) return string.Create(UiCulture.Value, $"{bytes / 1024.0:0} KB");
        if (bytes < 1024L * 1024 * 1024) return string.Create(UiCulture.Value, $"{bytes / (1024.0 * 1024.0):0.0} MB");
        return string.Create(UiCulture.Value, $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB");
    }
}

/// <summary>Manages the bounded Recent Captures archive and thumbnail cache in %LocalAppData%\MyIsland\capture\.</summary>
public sealed class CaptureLibrary
{
    public const int DefaultMaxItems = 30;
    const int ThumbWidth = 160;
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    readonly string _indexFile;
    readonly string _thumbsDir;
    readonly bool _readOnly;
    readonly int _maxItems;

    public CaptureLibrary(string? dataDir = null, bool readOnly = false, int maxItems = DefaultMaxItems)
    {
        var root = string.IsNullOrWhiteSpace(dataDir) ? Paths.DataDir : Path.GetFullPath(dataDir);
        _indexFile = Path.Combine(root, "capture", "recent.json");
        _thumbsDir = Path.Combine(root, "capture", "thumbs");
        _readOnly = readOnly;
        _maxItems = Math.Max(1, maxItems);
    }

    public ObservableCollection<CaptureRecord> Items { get; } = new();
    public string ThumbsDir => _thumbsDir;

    public void Load()
    {
        if (_readOnly || !File.Exists(_indexFile)) return;
        try
        {
            var archive = JsonSerializer.Deserialize<StoredCaptureArchive>(File.ReadAllText(_indexFile), JsonOpts);
            if (archive?.Items is null) return;
            Items.Clear();
            foreach (var r in archive.Items.Take(_maxItems))
            {
                if (!string.IsNullOrEmpty(r.FilePath) && !File.Exists(r.FilePath)) continue;
                r.Thumbnail = LoadThumbnail(r.Kind == CaptureItemKind.Video ? r.ThumbnailPath : r.FilePath);
                Items.Add(r);
            }
            CleanupOrphanThumbs();
        }
        catch (Exception ex)
        {
            Log.Warn("Loading capture/recent.json failed", ex);
        }
    }

    public void AddRecord(CaptureRecord record)
    {
        if (record.Thumbnail is null)
            record.Thumbnail = LoadThumbnail(record.Kind == CaptureItemKind.Video ? record.ThumbnailPath : record.FilePath);
        Items.Insert(0, record);
        while (Items.Count > _maxItems)
        {
            var tail = Items[^1];
            Items.RemoveAt(Items.Count - 1);
            DeleteThumbFile(tail.ThumbnailPath);
        }
        Save();
    }

    public bool RemoveRecord(CaptureRecord record, bool deleteMediaFile = false)
    {
        if (!Items.Remove(record)) return false;
        DeleteThumbFile(record.ThumbnailPath);
        if (deleteMediaFile && !_readOnly && !string.IsNullOrEmpty(record.FilePath))
        {
            try { if (File.Exists(record.FilePath)) File.Delete(record.FilePath); }
            catch (Exception ex) { Log.Warn($"Deleting capture file '{record.FilePath}' failed", ex); }
        }
        Save();
        return true;
    }

    public void ClearAll()
    {
        foreach (var r in Items) DeleteThumbFile(r.ThumbnailPath);
        Items.Clear();
        Save();
    }

    public string SaveVideoThumbnail(byte[] bgraPixels, int width, int height, int stride)
    {
        if (_readOnly || bgraPixels.Length == 0 || width <= 0 || height <= 0) return "";
        try
        {
            var src = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgraPixels, stride);
            double scale = width > ThumbWidth ? (double)ThumbWidth / width : 1.0;
            BitmapSource scaled = scale < 1.0 ? new TransformedBitmap(src, new ScaleTransform(scale, scale)) : src;
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(scaled));
            using var ms = new MemoryStream();
            enc.Save(ms);
            var path = Path.Combine(_thumbsDir, $"{Guid.NewGuid():N}.png");
            AtomicFile.WriteBytes(path, ms.ToArray());
            return path;
        }
        catch (Exception ex)
        {
            Log.Warn("Saving video thumbnail failed", ex);
            return "";
        }
    }

    public void Save()
    {
        if (_readOnly) return;
        try
        {
            var archive = new StoredCaptureArchive { Items = Items.ToList() };
            AtomicFile.WriteText(_indexFile, JsonSerializer.Serialize(archive, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Warn("Saving capture/recent.json failed", ex);
        }
    }

    void DeleteThumbFile(string path)
    {
        if (_readOnly || string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    void CleanupOrphanThumbs()
    {
        if (_readOnly || !Directory.Exists(_thumbsDir)) return;
        var active = Items.Select(i => i.ThumbnailPath).Where(p => !string.IsNullOrEmpty(p)).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(_thumbsDir))
                if (!active.Contains(Path.GetFullPath(f)))
                    try { File.Delete(f); } catch { }
        }
        catch { }
    }

    public static BitmapSource? LoadThumbnail(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.UriSource = new Uri(path);
            bi.DecodePixelWidth = ThumbWidth;
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    public static BitmapSource CreateDemoThumbnail(Color c1, Color c2, int w = 160, int h = 96)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            double ty = (double)y / Math.Max(1, h - 1);
            for (int x = 0; x < w; x++)
            {
                double tx = (double)x / Math.Max(1, w - 1);
                double t = (tx * 0.6 + ty * 0.4);
                int i = (y * w + x) * 4;
                px[i] = (byte)(c1.B + (c2.B - c1.B) * t);
                px[i + 1] = (byte)(c1.G + (c2.G - c1.G) * t);
                px[i + 2] = (byte)(c1.R + (c2.R - c1.R) * t);
                px[i + 3] = 255;
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        bmp.Freeze();
        return bmp;
    }
}
