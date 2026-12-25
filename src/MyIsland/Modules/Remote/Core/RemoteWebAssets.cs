using System.IO.Compression;
using System.Reflection;

namespace MyIsland.Modules.Remote.Core;

public enum RemoteWebAssetStatus
{
    Ok,
    NotFound,
    Forbidden,
}

public sealed record RemoteWebAssetResult(
    RemoteWebAssetStatus Status,
    string ContentType = "",
    byte[] Bytes = null!,
    bool IsGzipped = false,
    bool IsServiceWorker = false,
    bool IsDevOverride = false,
    bool SupportsGzip = false,
    string ErrorMessage = "");

/// <summary>
/// Resolves embedded gzip-compressed MyIsland.RemoteWeb PWA assets with optional MYISLAND_REMOTEWEB_DIR
/// dev override, strict path validation, and extension allowlisting. Zero WPF dependency.
/// </summary>
public sealed class RemoteWebAssets
{
    public const string DevDirEnvVar = "MYISLAND_REMOTEWEB_DIR";
    public const string ResourcePrefix = "MyIsland.RemoteWeb/";
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; " +
        "connect-src 'self' ws: wss:; manifest-src 'self'; worker-src 'self'; base-uri 'none'; " +
        "form-action 'self'; frame-ancestors 'none'";

    static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html",
        ".css",
        ".js",
        ".json",
        ".webmanifest",
        ".svg",
        ".png",
        ".ico",
    };

    readonly Assembly _assembly;
    readonly Func<string?> _devDirProvider;
    readonly string _dataDir;
    readonly Dictionary<string, string> _embedded;

    public RemoteWebAssets(
        Func<string?>? devDirProvider = null,
        Assembly? resourceAssembly = null,
        string? dataDir = null)
    {
        _assembly = resourceAssembly ?? typeof(RemoteWebAssets).Assembly;
        _devDirProvider = devDirProvider ?? (() => Environment.GetEnvironmentVariable(DevDirEnvVar));
        _dataDir = string.IsNullOrWhiteSpace(dataDir) ? PathGuard.DefaultMyIslandDataDir() : dataDir;
        _embedded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in _assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal) || !name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = name[ResourcePrefix.Length..^3].Replace('\\', '/');
            if (!string.IsNullOrEmpty(rel))
                _embedded[rel] = name;
        }
    }

    public int EmbeddedCount => _embedded.Count;

    public RemoteWebAssetResult Resolve(string rawRequestPath, bool acceptGzip)
    {
        // Map app shell routes (/ and /pair) to index.html.
        string candidate;
        if (string.IsNullOrEmpty(rawRequestPath) || rawRequestPath == "/" || string.Equals(rawRequestPath, "/pair", StringComparison.Ordinal))
        {
            candidate = "index.html";
        }
        else if (rawRequestPath.StartsWith('/'))
        {
            candidate = rawRequestPath[1..];
        }
        else
        {
            return new RemoteWebAssetResult(RemoteWebAssetStatus.Forbidden, ErrorMessage: "Invalid asset path.");
        }

        // Strict single-pass decode + traversal, ADS, double-encoding, control/bidi, reserved device name guard.
        if (!PathGuard.TryValidateRelativePath(candidate, out var normalizedRel, out var reason)
            || string.IsNullOrEmpty(normalizedRel))
        {
            return new RemoteWebAssetResult(RemoteWebAssetStatus.Forbidden, ErrorMessage: string.IsNullOrEmpty(reason) ? "Invalid asset path." : reason);
        }

        var ext = Path.GetExtension(normalizedRel);
        if (string.IsNullOrEmpty(ext) || !AllowedExtensions.Contains(ext))
            return new RemoteWebAssetResult(RemoteWebAssetStatus.NotFound, ErrorMessage: "Asset not found.");

        var isSw = string.Equals(normalizedRel, "sw.js", StringComparison.OrdinalIgnoreCase);
        var contentType = MimeTypeOf(ext);

        // 1. Dev override directory (MYISLAND_REMOTEWEB_DIR).
        var rawDevDir = _devDirProvider();
        if (!string.IsNullOrWhiteSpace(rawDevDir))
        {
            if (!PathGuard.TryValidateWhitelistRoot(rawDevDir, _dataDir, out var canonicalDevRoot, out var rootReason))
                return new RemoteWebAssetResult(RemoteWebAssetStatus.Forbidden, ErrorMessage: rootReason);
            if (!Directory.Exists(canonicalDevRoot))
                return new RemoteWebAssetResult(RemoteWebAssetStatus.NotFound, ErrorMessage: "RemoteWeb dev directory not found.");
            if (!PathGuard.TryResolveInsideRoot(canonicalDevRoot, normalizedRel, _dataDir, out var fullPath, out _, out var pathReason))
                return new RemoteWebAssetResult(RemoteWebAssetStatus.Forbidden, ErrorMessage: pathReason);
            if (!File.Exists(fullPath))
                return new RemoteWebAssetResult(RemoteWebAssetStatus.NotFound, ErrorMessage: "Asset not found.");

            var devBytes = File.ReadAllBytes(fullPath);
            return new RemoteWebAssetResult(
                RemoteWebAssetStatus.Ok,
                contentType,
                devBytes,
                IsGzipped: false,
                IsServiceWorker: isSw,
                IsDevOverride: true,
                SupportsGzip: false);
        }

        // 2. Compressed embedded resource fallback.
        if (!_embedded.TryGetValue(normalizedRel, out var resourceName))
            return new RemoteWebAssetResult(RemoteWebAssetStatus.NotFound, ErrorMessage: "Asset not found.");

        using var stream = _assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
            return new RemoteWebAssetResult(RemoteWebAssetStatus.NotFound, ErrorMessage: "Asset not found.");

        if (acceptGzip)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return new RemoteWebAssetResult(
                RemoteWebAssetStatus.Ok,
                contentType,
                ms.ToArray(),
                IsGzipped: true,
                IsServiceWorker: isSw,
                IsDevOverride: false,
                SupportsGzip: true);
        }

        using var gz = new GZipStream(stream, CompressionMode.Decompress);
        using var plain = new MemoryStream();
        gz.CopyTo(plain);
        return new RemoteWebAssetResult(
            RemoteWebAssetStatus.Ok,
            contentType,
            plain.ToArray(),
            IsGzipped: false,
            IsServiceWorker: isSw,
            IsDevOverride: false,
            SupportsGzip: true);
    }

    public static string MimeTypeOf(string ext) => ext.ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "application/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".webmanifest" => "application/manifest+json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };

    public static bool AcceptsGzip(string? acceptEncoding)
    {
        if (string.IsNullOrWhiteSpace(acceptEncoding)) return false;
        foreach (var part in acceptEncoding.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var semi = part.IndexOf(';');
            var encoding = (semi < 0 ? part : part[..semi]).Trim();
            if (!string.Equals(encoding, "gzip", StringComparison.OrdinalIgnoreCase)) continue;
            if (semi < 0) return true;
            var paramsPart = part[(semi + 1)..];
            if (paramsPart.Contains("q=0", StringComparison.OrdinalIgnoreCase)
                && !paramsPart.Contains("q=0.", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
        return false;
    }
}
