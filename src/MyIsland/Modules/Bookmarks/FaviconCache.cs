using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyIsland.Core;

namespace MyIsland.Modules.Bookmarks;

/// <summary>
/// Fetches and locally caches website favicons under %LocalAppData%\MyIsland\bookmarks_favicons\.
/// Decodes frozen 32px thumbnails off the UI thread; gracefully returns null when offline.
/// </summary>
internal sealed class FaviconCache
{
    const int MaxMemoryEntries = 256;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    readonly string _cacheDir;
    readonly ConcurrentDictionary<string, ImageSource> _mem = new(StringComparer.OrdinalIgnoreCase);

    static FaviconCache()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("MyIsland/1.0");
    }

    public FaviconCache(string? dataDir = null)
    {
        var root = string.IsNullOrWhiteSpace(dataDir) ? Paths.DataDir : Path.GetFullPath(dataDir);
        _cacheDir = Path.Combine(root, "bookmarks_favicons");
    }

    public async Task<ImageSource?> GetOrFetchAsync(string url, bool readOnly, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return null;

        var host = uri.Host.ToLowerInvariant();
        if (_mem.TryGetValue(host, out var cached)) return cached;

        var path = CachePathForHost(host);
        if (File.Exists(path))
        {
            try
            {
                var diskBytes = await File.ReadAllBytesAsync(path, ct);
                if (DecodeFrozen(diskBytes) is { } img)
                {
                    Remember(host, img);
                    return img;
                }
            }
            catch { }
        }

        if (readOnly) return null;

        string[] candidates =
        [
            $"{uri.Scheme}://{uri.Authority}/favicon.ico",
            $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(host)}&sz=64",
        ];

        foreach (var candidate in candidates)
        {
            try
            {
                using var resp = await Http.GetAsync(candidate, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length == 0 || bytes.Length > (512 << 10)) continue;
                if (DecodeFrozen(bytes) is { } img)
                {
                    try { AtomicFile.WriteBytes(path, bytes); } catch { }
                    Remember(host, img);
                    return img;
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
        return null;
    }

    void Remember(string host, ImageSource img)
    {
        if (_mem.Count >= MaxMemoryEntries) _mem.Clear();
        _mem[host] = img;
    }

    string CachePathForHost(string host)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host)))[..24];
        return Path.Combine(_cacheDir, hash + ".ico");
    }

    static BitmapImage? DecodeFrozen(byte[] bytes)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.StreamSource = new MemoryStream(bytes);
            bi.DecodePixelWidth = 32;
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }
}
