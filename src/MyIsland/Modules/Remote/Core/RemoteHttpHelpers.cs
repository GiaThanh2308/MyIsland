using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyIsland.Modules.Remote.Core;

public sealed class RemoteHttpHead(string method, string path, string query, Dictionary<string, string> headers)
{
    public string Method { get; } = method;
    public string Path { get; } = path;
    public string Query { get; } = query;

    public string? Header(string name) => headers.GetValueOrDefault(name);

    public string? QueryValue(string name)
    {
        foreach (var pair in Query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            if (!string.Equals(key, name, StringComparison.Ordinal)) continue;
            var raw = eq < 0 ? "" : pair[(eq + 1)..];
            try { return Uri.UnescapeDataString(raw); }
            catch { return raw; }
        }
        return null;
    }

    public string? BearerToken()
    {
        var auth = Header("Authorization");
        if (string.IsNullOrWhiteSpace(auth)) return null;
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token = auth[7..].Trim();
        return token.Length > 0 ? token : null;
    }
}

public enum RemoteRangeKind { None, Satisfiable, Unsatisfiable }

/// <summary>Pure HTTP/1.1 parsing, Range, ETag, If-Range/If-Match, and header helpers. Zero WPF dependency.</summary>
public static class RemoteHttpHelpers
{
    public static RemoteHttpHead? ParseHead(ReadOnlySpan<byte> head)
    {
        var lines = Encoding.Latin1.GetString(head).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || first[0].Length == 0)
            return null;

        var target = first[1];
        if (!target.StartsWith('/')) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.AsSpan(1))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0 || line[0] is ' ' or '\t') return null;
            var name = line[..idx];
            if (name.AsSpan().ContainsAny(' ', '\t')) return null;
            var value = line[(idx + 1)..].Trim();
            // Refuse duplicate framing headers (request smuggling defense).
            if (headers.ContainsKey(name) && name.ToLowerInvariant() is "content-length" or "transfer-encoding" or "host" or "authorization")
                return null;
            headers[name] = headers.TryGetValue(name, out var prev) ? prev + ", " + value : value;
        }

        var q = target.IndexOf('?');
        return q < 0
            ? new RemoteHttpHead(first[0], target, "", headers)
            : new RemoteHttpHead(first[0], target[..q], target[(q + 1)..], headers);
    }

    public static RemoteRangeKind ParseRange(string? header, long length, out long start, out long end)
    {
        start = 0;
        end = Math.Max(0, length - 1);
        if (header is null || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return RemoteRangeKind.None;

        var spec = header[6..].Trim();
        if (spec.Contains(',')) return RemoteRangeKind.None;
        var dash = spec.IndexOf('-');
        if (dash < 0) return RemoteRangeKind.None;

        var a = spec[..dash].Trim();
        var b = spec[(dash + 1)..].Trim();
        const NumberStyles digits = NumberStyles.None;

        if (a.Length == 0)
        {
            if (!long.TryParse(b, digits, CultureInfo.InvariantCulture, out var suffix)) return RemoteRangeKind.None;
            if (suffix == 0 || length == 0) return RemoteRangeKind.Unsatisfiable;
            start = Math.Max(0, length - suffix);
            end = length - 1;
            return RemoteRangeKind.Satisfiable;
        }

        if (!long.TryParse(a, digits, CultureInfo.InvariantCulture, out var first)) return RemoteRangeKind.None;
        var last = long.MaxValue;
        if (b.Length > 0 && (!long.TryParse(b, digits, CultureInfo.InvariantCulture, out last) || last < first))
            return RemoteRangeKind.None;
        if (first >= length) return RemoteRangeKind.Unsatisfiable;
        start = first;
        end = Math.Min(last, length - 1);
        return RemoteRangeKind.Satisfiable;
    }

    /// <summary>Strong ETag derived from opaque handle, file size, and UTC modification ticks.</summary>
    public static string ComputeETag(string handle, long size, long mtimeUtcTicks)
    {
        var input = Encoding.UTF8.GetBytes($"{handle}|{size}|{mtimeUtcTicks}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return $"\"{Convert.ToHexStringLower(hash[..16])}\"";
    }

    /// <summary>Matches a strong ETag header value (If-Range or If-Match).</summary>
    public static bool ETagMatches(string? headerValue, string strongEtag)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return false;
        var trimmed = headerValue.Trim();
        if (trimmed == "*") return true;
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("W/", StringComparison.OrdinalIgnoreCase)) continue; // strong comparison per RFC 9110
            if (string.Equals(part, strongEtag, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static string ContentDisposition(string name)
    {
        var ascii = new StringBuilder(name.Length);
        foreach (var c in name)
            ascii.Append(c is >= ' ' and < (char)127 and not '"' and not '\\' and not '%' ? c : '_');
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Rfc5987(name)}";
    }

    static string Rfc5987(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || "!#$&+-.^_`|~".Contains((char)b)) sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    public static string MimeType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".heic" => "image/heic",
        ".svg" => "image/svg+xml",
        ".pdf" => "application/pdf",
        ".txt" or ".log" or ".md" or ".csv" => "text/plain; charset=utf-8",
        ".json" => "application/json",
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        ".zip" => "application/zip",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".epub" => "application/epub+zip",
        _ => "application/octet-stream",
    };

    public static string Reason(int status) => status switch
    {
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        206 => "Partial Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        410 => "Gone",
        411 => "Length Required",
        412 => "Precondition Failed",
        413 => "Payload Too Large",
        416 => "Range Not Satisfiable",
        422 => "Unprocessable Entity",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        507 => "Insufficient Storage",
        _ => "Error",
    };
}
