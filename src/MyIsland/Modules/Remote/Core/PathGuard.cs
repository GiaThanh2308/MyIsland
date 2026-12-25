using System.Globalization;
using System.Text;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Strict filesystem boundary guard. Zero WPF dependency.
/// Enforces single-pass URL decoding, rejects traversal/ADS/control/bidi/reserved device names,
/// checks reparse points (symlinks/junctions) at every segment, and hard-denies %LocalAppData%\MyIsland,
/// drive roots, and sensitive credential files even if a parent folder is whitelisted.
/// </summary>
public static class PathGuard
{
    public const int MaxUploadNameLength = 120;

    static readonly HashSet<string> DeniedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh",
        ".gnupg",
        ".aws",
        ".azure",
        ".kube",
    };

    static readonly HashSet<string> DeniedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".credentials.json",
        "auth.json",
        "credentials",
        "credentials.json",
        "id_rsa",
        "id_ed25519",
        "id_ecdsa",
        "id_dsa",
    };

    static readonly string[] DeniedExtensions =
    [
        ".pfx",
        ".p12",
        ".pem",
        ".key",
    ];

    /// <summary>
    /// Validates a user-chosen whitelist root folder. Rejects drive roots, %LocalAppData%\MyIsland,
    /// MYISLAND_DATA_DIR, credential directories, and reparse points.
    /// </summary>
    public static bool TryValidateWhitelistRoot(string rawPath, string dataDir, out string canonical, out string reason)
    {
        canonical = "";
        reason = "";
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            reason = "Folder path is empty.";
            return false;
        }
        if (rawPath.Contains('\0'))
        {
            reason = "Folder path contains invalid characters.";
            return false;
        }

        string full;
        try { full = NormalizeDir(Path.GetFullPath(rawPath.Trim())); }
        catch
        {
            reason = "Folder path is invalid.";
            return false;
        }

        if (IsDriveRoot(full))
        {
            reason = "Drive roots cannot be shared for security.";
            return false;
        }
        if (IsInsideOrEqual(full, dataDir) || IsInsideOrEqual(full, DefaultMyIslandDataDir()))
        {
            reason = "MyIsland app data folder cannot be shared.";
            return false;
        }
        if (IsInsideOrEqual(dataDir, full) || IsInsideOrEqual(DefaultMyIslandDataDir(), full))
        {
            reason = "Folder contains MyIsland app data and cannot be shared.";
            return false;
        }
        if (HasDeniedSegment(full, isDirectory: true))
        {
            reason = "Credential folders cannot be shared.";
            return false;
        }
        if (HasReparsePointOnPath(full))
        {
            reason = "Symlink or junction folders cannot be shared.";
            return false;
        }

        canonical = full;
        return true;
    }

    /// <summary>Validates a user-chosen Inbox upload folder with the same safety boundaries.</summary>
    public static bool TryValidateInboxFolder(string rawPath, string dataDir, out string canonical, out string reason) =>
        TryValidateWhitelistRoot(rawPath, dataDir, out canonical, out reason);

    /// <summary>
    /// Decodes a relative path once and rejects double-encoding, traversal, backslashes, colons/ADS,
    /// null bytes, control/bidi characters, and reserved Windows device names.
    /// </summary>
    public static bool TryValidateRelativePath(string? rawRelative, out string normalizedSlashPath, out string reason)
    {
        normalizedSlashPath = "";
        reason = "";
        if (string.IsNullOrEmpty(rawRelative))
            return true;

        // Decode URL exactly once; reject if still contains %2e / %2f / %5c / %00 (double encoding signal).
        string decoded;
        try { decoded = Uri.UnescapeDataString(rawRelative); }
        catch
        {
            reason = "Malformed percent encoding.";
            return false;
        }

        if (decoded.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || decoded.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || decoded.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || decoded.Contains("%00", StringComparison.OrdinalIgnoreCase)
            || decoded.Contains("%25", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Double-encoded path segments are forbidden.";
            return false;
        }

        if (decoded.Contains('\0') || decoded.Contains('\\') || decoded.Contains(':'))
        {
            reason = "Forbidden path separator or character.";
            return false;
        }

        foreach (var c in decoded)
        {
            var cat = char.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                reason = "Control or bidirectional characters are forbidden.";
                return false;
            }
        }

        var parts = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part is "." or "..")
            {
                reason = "Path traversal is forbidden.";
                return false;
            }
            if (part.EndsWith('.') || part.EndsWith(' '))
            {
                reason = "Invalid trailing dot or space in segment.";
                return false;
            }
            if (IsReservedDeviceName(part))
            {
                reason = "Reserved Windows device name is forbidden.";
                return false;
            }
            clean.Add(part);
        }

        normalizedSlashPath = string.Join('/', clean);
        return true;
    }

    /// <summary>Resolves a relative path safely inside a canonical whitelist root.</summary>
    public static bool TryResolveInsideRoot(
        string canonicalRoot,
        string? rawRelative,
        string dataDir,
        out string fullPath,
        out string normalizedRel,
        out string reason)
    {
        fullPath = "";
        normalizedRel = "";
        reason = "";

        if (!TryValidateWhitelistRoot(canonicalRoot, dataDir, out var safeRoot, out reason))
            return false;

        if (!TryValidateRelativePath(rawRelative, out normalizedRel, out reason))
            return false;

        var combined = normalizedRel.Length == 0
            ? safeRoot
            : Path.Combine(safeRoot, normalizedRel.Replace('/', Path.DirectorySeparatorChar));

        string resolved;
        try { resolved = Path.GetFullPath(combined); }
        catch
        {
            reason = "Resolved path is invalid.";
            return false;
        }

        var rootPrefix = safeRoot.EndsWith(Path.DirectorySeparatorChar)
            ? safeRoot
            : safeRoot + Path.DirectorySeparatorChar;

        if (!string.Equals(resolved, safeRoot, StringComparison.OrdinalIgnoreCase)
            && !resolved.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Path escapes whitelist root.";
            return false;
        }

        if (IsInsideOrEqual(resolved, dataDir) || IsInsideOrEqual(resolved, DefaultMyIslandDataDir()))
        {
            reason = "Access to MyIsland app data is forbidden.";
            return false;
        }

        var isDir = Directory.Exists(resolved);
        if (HasDeniedSegment(resolved, isDir))
        {
            reason = "Access to sensitive credential paths is forbidden.";
            return false;
        }

        if (HasReparsePointBetween(safeRoot, resolved))
        {
            reason = "Symlink or junction traversal is forbidden.";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    /// <summary>Checks whether a single pinned FileTray file is allowed to be served.</summary>
    public static bool IsPinnedFileAllowed(string path, string dataDir, out string canonical, out string reason)
    {
        canonical = "";
        reason = "";
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
        {
            reason = "Invalid file path.";
            return false;
        }

        string full;
        try { full = Path.GetFullPath(path); }
        catch
        {
            reason = "Invalid file path.";
            return false;
        }

        if (IsInsideOrEqual(full, dataDir) || IsInsideOrEqual(full, DefaultMyIslandDataDir()))
        {
            reason = "MyIsland app data files cannot be served.";
            return false;
        }
        if (HasDeniedSegment(full, isDirectory: false))
        {
            reason = "Credential files cannot be served.";
            return false;
        }
        if (HasReparsePointOnPath(full))
        {
            reason = "Symlink or junction targets cannot be served.";
            return false;
        }

        canonical = full;
        return true;
    }

    public static bool IsDeniedEntryName(string name, bool isDirectory)
    {
        if (isDirectory) return DeniedDirNames.Contains(name);
        if (DeniedFileNames.Contains(name)) return true;
        if (name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase))
            return true;
        var ext = Path.GetExtension(name);
        return !string.IsNullOrEmpty(ext) && DeniedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static bool HasDeniedSegment(string fullPath, bool isDirectory)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return true;
        var tail = fullPath[root.Length..];
        var parts = tail.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var last = i == parts.Length - 1;
            if (last && !isDirectory)
            {
                if (IsDeniedEntryName(part, isDirectory: false)) return true;
            }
            else
            {
                if (DeniedDirNames.Contains(part)) return true;
            }
        }
        return false;
    }

    public static bool IsDriveRoot(string fullPath)
    {
        var normalized = NormalizeDir(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root)) return true;
        return string.Equals(normalized, NormalizeDir(root), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInsideOrEqual(string candidate, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(baseDir)) return false;
        string c, b;
        try
        {
            c = NormalizeDir(Path.GetFullPath(candidate));
            b = NormalizeDir(Path.GetFullPath(baseDir));
        }
        catch { return true; }

        if (string.Equals(c, b, StringComparison.OrdinalIgnoreCase)) return true;
        return c.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static string DefaultMyIslandDataDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIsland");

    /// <summary>Safe file name for Inbox uploads (pure BCL, WPF-free).</summary>
    public static string SanitizeUploadName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "upload";
        var leaf = raw[(raw.LastIndexOfAny(['/', '\\']) + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(leaf.Length);
        foreach (var c in leaf)
        {
            var cat = char.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        var name = TrimEdge(sb.ToString());
        if (name.Length > MaxUploadNameLength)
        {
            var ext = Path.GetExtension(name);
            if (ext.Length > 16) ext = "";
            var stem = name[..(MaxUploadNameLength - ext.Length)];
            if (stem.Length > 0 && char.IsHighSurrogate(stem[^1])) stem = stem[..^1];
            name = TrimEdge(stem) + ext;
        }
        if (name.Length == 0 || name.All(c => c == '.')) return "upload";
        if (IsReservedDeviceName(name)) name = "_" + name;
        return name;

        static string TrimEdge(string s) => s.Trim(' ').TrimEnd('.', ' ');
    }

    public static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }

    static bool HasReparsePointOnPath(string fullPath)
    {
        var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(current)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            catch
            {
                return true;
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
        return false;
    }

    static bool HasReparsePointBetween(string canonicalRoot, string fullPath)
    {
        if (HasReparsePointOnPath(canonicalRoot)) return true;
        var rootNorm = NormalizeDir(canonicalRoot);
        var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (current.Length >= rootNorm.Length && !string.Equals(current, rootNorm, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            catch
            {
                return true;
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
        return false;
    }

    static string NormalizeDir(string full)
    {
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + Path.DirectorySeparatorChar;
        return trimmed;
    }
}
