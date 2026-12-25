using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyIsland.Modules.Agents;

/// <summary>One normalized message or tool event returned from a read-only agent transcript page.</summary>
public sealed record TranscriptItem(
    string ItemId,
    string Role,
    string Kind,
    string? Ts,
    string? Text,
    string? Tool = null,
    string? Summary = null,
    bool Truncated = false,
    int? OriginalBytes = null);

/// <summary>Paginated transcript response aligned with Remote Companion v1 §4.5 (no OS paths leaked).</summary>
public sealed record TranscriptPage(
    string SessionId,
    string Provider,
    string Direction,
    string Status,
    IReadOnlyList<TranscriptItem> Items,
    string? PrevCursor,
    string? NextCursor,
    bool HasMore,
    int SkippedInvalidLines = 0,
    string? Error = null);

/// <summary>Metadata about a known agent transcript collected from hooks.</summary>
public sealed record AgentTranscriptInfo(
    string SessionId,
    string Provider,
    string ProjectAlias,
    string Title,
    string TranscriptPath,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Bounded in-memory index of transcript paths reported by <see cref="AgentHook"/>.
/// Never stores OS paths inside serialized DTOs returned over remote APIs.
/// </summary>
public sealed class AgentTranscriptRegistry
{
    const int MaxEntries = 256;
    readonly object _gate = new();
    readonly Dictionary<string, AgentTranscriptInfo> _items = new(StringComparer.Ordinal);

    public void Record(string sessionId, string provider, string cwd, string? title, string transcriptPath, DateTimeOffset updatedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(transcriptPath)) return;
        var project = string.IsNullOrWhiteSpace(cwd) ? provider : Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd));
        lock (_gate)
        {
            if (_items.Count >= MaxEntries && !_items.ContainsKey(sessionId))
            {
                var oldest = _items.Values.OrderBy(v => v.UpdatedAtUtc).FirstOrDefault();
                if (oldest is not null) _items.Remove(oldest.SessionId);
            }
            var existingTitle = _items.TryGetValue(sessionId, out var prev) ? prev.Title : "";
            var resolvedTitle = !string.IsNullOrWhiteSpace(title) ? title! : existingTitle;
            _items[sessionId] = new AgentTranscriptInfo(sessionId, provider, project, resolvedTitle, transcriptPath, updatedAtUtc);
        }
    }

    public bool TryGet(string sessionId, out AgentTranscriptInfo info)
    {
        lock (_gate) return _items.TryGetValue(sessionId, out info!);
    }

    public IReadOnlyList<AgentTranscriptInfo> List()
    {
        lock (_gate) return _items.Values.OrderByDescending(v => v.UpdatedAtUtc).ToList();
    }
}

/// <summary>
/// Read-only, bounded, redacting JSONL transcript parser for Claude Code, Codex, and Antigravity.
/// Safe against missing files, concurrent writes, partial trailing lines, malformed JSON, huge lines (&gt; 1 MB),
/// oversized message bodies (&gt; 16 KB), and oversized pages (&gt; 256 KB). Never touches WPF or blocks the UI thread.
/// </summary>
public static partial class AgentTranscriptReader
{
    public const int DefaultLimit = 30;
    public const int MaxLimit = 50;
    public const int MaxLineBytes = 1024 * 1024;     // 1 MB hard cap per JSONL line
    public const int MaxItemBytes = 16 * 1024;       // 16 KB hard cap per item text
    public const int MaxResponseBytes = 256 * 1024;  // 256 KB hard cap per page payload
    const int ReadBufferBytes = 64 * 1024;
    const string Redacted = "[REDACTED]";

    static readonly string[] DefaultAllowedRoots = BuildDefaultAllowedRoots();

    static string[] BuildDefaultAllowedRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>();
        void AddIfSet(string? p) { if (!string.IsNullOrWhiteSpace(p)) roots.Add(Path.GetFullPath(p)); }

        AddIfSet(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } cDir ? Path.Combine(cDir, "projects") : Path.Combine(home, ".claude", "projects"));
        AddIfSet(Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } xDir ? Path.Combine(xDir, "sessions") : Path.Combine(home, ".codex", "sessions"));
        AddIfSet(Path.Combine(home, ".gemini", "antigravity"));
        AddIfSet(Path.Combine(home, ".gemini", "sessions"));
        try
        {
            if (Directory.Exists(home))
                foreach (var d in Directory.EnumerateDirectories(home, ".claude-*"))
                    AddIfSet(Path.Combine(d, "projects"));
        }
        catch { /* ignore profile enumeration errors */ }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Reads one page of transcript items on the thread pool so the WPF UI thread is never blocked.</summary>
    public static Task<TranscriptPage> ReadPageAsync(
        string sessionId,
        string provider,
        string transcriptPath,
        string? cursor = null,
        int limit = DefaultLimit,
        string direction = "backward",
        IReadOnlyList<string>? allowedRoots = null,
        CancellationToken ct = default) =>
        Task.Run(() => ReadPage(sessionId, provider, transcriptPath, cursor, limit, direction, allowedRoots, ct), ct);

    /// <summary>Synchronous read-only page parser. Call on a background thread.</summary>
    public static TranscriptPage ReadPage(
        string sessionId,
        string provider,
        string transcriptPath,
        string? cursor = null,
        int limit = DefaultLimit,
        string direction = "backward",
        IReadOnlyList<string>? allowedRoots = null,
        CancellationToken ct = default)
    {
        var normDir = string.Equals(direction, "forward", StringComparison.OrdinalIgnoreCase) ? "forward" : "backward";
        var normProvider = provider is "claude" or "codex" or "antigravity" ? provider : "claude";
        var effLimit = Math.Clamp(limit <= 0 ? DefaultLimit : limit, 1, MaxLimit);

        if (string.IsNullOrWhiteSpace(transcriptPath))
            return new(sessionId, normProvider, normDir, "missing", [], null, null, false, Error: "Transcript path is empty.");

        if (!TryValidatePath(transcriptPath, allowedRoots ?? DefaultAllowedRoots, out var canonical, out var pathError))
            return new(sessionId, normProvider, normDir, "unavailable", [], null, null, false, Error: pathError);

        if (!File.Exists(canonical))
            return new(sessionId, normProvider, normDir, "missing", [], null, null, false, Error: "Transcript file not found.");

        int? cursorOffset = null;
        if (!string.IsNullOrWhiteSpace(cursor) && !TryDecodeCursor(cursor, out cursorOffset))
            return new(sessionId, normProvider, normDir, "error", [], null, null, false, Error: "Invalid pagination cursor.");

        var allItems = new List<TranscriptItem>();
        var skippedInvalid = 0;

        try
        {
            using var fs = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ReadBufferBytes);
            var itemIndex = 0;
            foreach (var (lineBytes, oversized) in ReadCompleteLinesBounded(fs, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (oversized)
                {
                    skippedInvalid++;
                    continue;
                }
                var trimmed = TrimAsciiWhitespace(lineBytes);
                if (trimmed.Length == 0) continue;

                var parsed = ParseLine(trimmed, normProvider, ref itemIndex);
                if (parsed is null)
                {
                    skippedInvalid++;
                    continue;
                }
                allItems.AddRange(parsed);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return new(sessionId, normProvider, normDir, "missing", [], null, null, false, Error: "Transcript file not found.");
        }
        catch (DirectoryNotFoundException)
        {
            return new(sessionId, normProvider, normDir, "missing", [], null, null, false, Error: "Transcript directory not found.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(sessionId, normProvider, normDir, "unavailable", [], null, null, false, Error: "Transcript file cannot be read right now.");
        }

        return SlicePage(sessionId, normProvider, normDir, allItems, cursorOffset, effLimit, skippedInvalid);
    }

    static TranscriptPage SlicePage(
        string sessionId,
        string provider,
        string direction,
        List<TranscriptItem> all,
        int? cursorOffset,
        int limit,
        int skippedInvalid)
    {
        if (all.Count == 0)
            return new(sessionId, provider, direction, "ok", [], null, null, false, skippedInvalid);

        var selected = new List<TranscriptItem>(Math.Min(limit, all.Count));
        var payloadBytes = 0;

        if (direction == "backward")
        {
            // End-exclusive index: default starts at the end of the transcript.
            var endExclusive = cursorOffset is { } c ? Math.Clamp(c, 0, all.Count) : all.Count;
            var start = endExclusive;
            for (var i = endExclusive - 1; i >= 0 && selected.Count < limit; i--)
            {
                var item = all[i];
                var est = EstimateItemJsonBytes(item);
                if (selected.Count > 0 && payloadBytes + est > MaxResponseBytes) break;
                selected.Add(item);
                payloadBytes += est;
                start = i;
            }
            selected.Reverse();
            var hasMore = start > 0;
            var prevCursor = hasMore ? EncodeCursor(start) : null;
            var nextCursor = endExclusive < all.Count ? EncodeCursor(endExclusive) : null;
            return new(sessionId, provider, direction, "ok", selected, prevCursor, nextCursor, hasMore, skippedInvalid);
        }
        else
        {
            var start = cursorOffset is { } c ? Math.Clamp(c, 0, all.Count) : 0;
            var endExclusive = start;
            for (var i = start; i < all.Count && selected.Count < limit; i++)
            {
                var item = all[i];
                var est = EstimateItemJsonBytes(item);
                if (selected.Count > 0 && payloadBytes + est > MaxResponseBytes) break;
                selected.Add(item);
                payloadBytes += est;
                endExclusive = i + 1;
            }
            var hasMore = endExclusive < all.Count;
            var nextCursor = hasMore ? EncodeCursor(endExclusive) : null;
            var prevCursor = start > 0 ? EncodeCursor(start) : null;
            return new(sessionId, provider, direction, "ok", selected, prevCursor, nextCursor, hasMore, skippedInvalid);
        }
    }

    static int EstimateItemJsonBytes(TranscriptItem item) =>
        160
        + Encoding.UTF8.GetByteCount(item.ItemId)
        + Encoding.UTF8.GetByteCount(item.Text ?? "")
        + Encoding.UTF8.GetByteCount(item.Summary ?? "")
        + Encoding.UTF8.GetByteCount(item.Tool ?? "");

    /// <summary>
    /// Reads newline-terminated lines only (a trailing line without '\n' is treated as still being written and ignored).
    /// Lines exceeding <see cref="MaxLineBytes"/> are skipped without growing the buffer past the cap.
    /// </summary>
    static IEnumerable<(byte[] Bytes, bool Oversized)> ReadCompleteLinesBounded(Stream stream, CancellationToken ct)
    {
        var readBuf = new byte[ReadBufferBytes];
        using var lineBuf = new MemoryStream(4096);
        var discarding = false;

        int n;
        while ((n = stream.Read(readBuf, 0, readBuf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var pos = 0;
            while (pos < n)
            {
                var nl = Array.IndexOf(readBuf, (byte)'\n', pos, n - pos);
                if (nl < 0)
                {
                    if (!discarding)
                    {
                        var remaining = n - pos;
                        if (lineBuf.Length + remaining > MaxLineBytes)
                        {
                            lineBuf.SetLength(0);
                            discarding = true;
                        }
                        else
                        {
                            lineBuf.Write(readBuf, pos, remaining);
                        }
                    }
                    break;
                }

                var segLen = nl - pos;
                if (discarding)
                {
                    yield return ([], true);
                    discarding = false;
                }
                else if (lineBuf.Length + segLen > MaxLineBytes)
                {
                    lineBuf.SetLength(0);
                    yield return ([], true);
                }
                else
                {
                    if (segLen > 0) lineBuf.Write(readBuf, pos, segLen);
                    yield return (lineBuf.ToArray(), false);
                    lineBuf.SetLength(0);
                }
                pos = nl + 1;
            }
        }
        // Intentionally ignore any partial trailing buffer without '\n' (file still being written).
    }

    static ReadOnlySpan<byte> TrimAsciiWhitespace(byte[] data)
    {
        var start = 0;
        var end = data.Length;
        while (start < end && data[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
        while (end > start && data[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') end--;
        return data.AsSpan(start, end - start);
    }

    /// <summary>Parses a single JSONL line across Claude Code, Codex, and Antigravity schemas. Returns null on invalid JSON.</summary>
    static List<TranscriptItem>? ParseLine(ReadOnlySpan<byte> utf8Line, string provider, ref int nextIndex)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Line.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var ts = Str(root, "timestamp") ?? Str(root, "ts") ?? Str(root, "created_at");
            var baseId = Str(root, "uuid") ?? Str(root, "id");
            var type = Str(root, "type") ?? "";
            var items = new List<TranscriptItem>();

            // Ignore pure metadata lines cleanly (not counted as invalid JSON).
            if (type is "ai-title" or "custom-title" or "summary" or "file-history-snapshot" or "session_meta" or "turn_context")
                return items;

            if (provider == "codex" || type is "response_item" or "event_msg")
            {
                if (ParseCodexObject(root, type, ts, baseId, ref nextIndex, items))
                    return items;
            }

            if (ParseClaudeOrGenericObject(root, type, ts, baseId, ref nextIndex, items))
                return items;

            // Antigravity toolCall envelope fallback.
            if (root.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
            {
                var toolName = Str(tc, "name") ?? "tool";
                var argsText = tc.TryGetProperty("args", out var a) ? a.GetRawText() : null;
                var summary = SummarizeTool(toolName, tc.TryGetProperty("args", out var argsEl) ? argsEl : default, null);
                items.Add(BuildItem(baseId, ref nextIndex, "assistant", "tool_use", ts, argsText, toolName, summary));
                return items;
            }

            return items;
        }
    }

    static bool ParseCodexObject(JsonElement root, string type, string? ts, string? baseId, ref int nextIndex, List<TranscriptItem> items)
    {
        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            return false;

        var pType = Str(payload, "type") ?? "";
        if (type == "event_msg")
        {
            if (pType == "user_message" && Str(payload, "message") is { Length: > 0 } uMsg)
                items.Add(BuildItem(baseId, ref nextIndex, "user", "text", ts, uMsg));
            else if (pType == "agent_message" && Str(payload, "message") is { Length: > 0 } aMsg)
                items.Add(BuildItem(baseId, ref nextIndex, "assistant", "text", ts, aMsg));
            return true;
        }

        if (type == "response_item")
        {
            switch (pType)
            {
                case "message":
                {
                    var role = NormalizeRole(Str(payload, "role"));
                    if (payload.TryGetProperty("content", out var content))
                        ExtractContent(content, role, ts, baseId, ref nextIndex, items);
                    return true;
                }
                case "function_call":
                {
                    var name = Str(payload, "name") ?? "tool";
                    var argsStr = Str(payload, "arguments") ?? (payload.TryGetProperty("arguments", out var ae) ? ae.GetRawText() : null);
                    items.Add(BuildItem(baseId, ref nextIndex, "assistant", "tool_use", ts, argsStr, name, $"{name}"));
                    return true;
                }
                case "function_call_output":
                {
                    var output = Str(payload, "output") ?? (payload.TryGetProperty("output", out var oe) ? oe.GetRawText() : "");
                    items.Add(BuildItem(baseId, ref nextIndex, "tool", "tool_result", ts, output));
                    return true;
                }
                default:
                    return true;
            }
        }

        return false;
    }

    static bool ParseClaudeOrGenericObject(JsonElement root, string type, string? ts, string? baseId, ref int nextIndex, List<TranscriptItem> items)
    {
        if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
        {
            var role = NormalizeRole(Str(msg, "role") ?? (type is "user" or "assistant" or "system" ? type : "assistant"));
            if (msg.TryGetProperty("content", out var content))
            {
                ExtractContent(content, role, ts, baseId, ref nextIndex, items);
                return true;
            }
            if (Str(msg, "text") is { Length: > 0 } mt)
            {
                items.Add(BuildItem(baseId, ref nextIndex, role, "text", ts, mt));
                return true;
            }
        }

        if (root.TryGetProperty("content", out var rootContent))
        {
            var role = NormalizeRole(Str(root, "role") ?? (type is "user" or "assistant" or "system" ? type : "assistant"));
            ExtractContent(rootContent, role, ts, baseId, ref nextIndex, items);
            return true;
        }

        if ((Str(root, "text") ?? Str(root, "lastUserInput") ?? Str(root, "message")) is { Length: > 0 } plain)
        {
            var role = NormalizeRole(Str(root, "role") ?? (type is "user" or "PreInvocation" or "UserPromptSubmit" ? "user" : "assistant"));
            items.Add(BuildItem(baseId, ref nextIndex, role, "text", ts, plain));
            return true;
        }

        return false;
    }

    static void ExtractContent(JsonElement content, string role, string? ts, string? baseId, ref int nextIndex, List<TranscriptItem> items)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString();
            if (!string.IsNullOrEmpty(text))
                items.Add(BuildItem(baseId, ref nextIndex, role, "text", ts, text));
            return;
        }

        if (content.ValueKind != JsonValueKind.Array) return;

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var bType = Str(block, "type") ?? "";
            switch (bType)
            {
                case "text":
                case "input_text":
                case "output_text":
                    if (Str(block, "text") is { Length: > 0 } t)
                        items.Add(BuildItem(baseId, ref nextIndex, role, "text", ts, t));
                    break;
                case "tool_use":
                {
                    var name = Str(block, "name") ?? "tool";
                    var inputEl = block.TryGetProperty("input", out var inp) ? inp : default;
                    var summary = SummarizeTool(name, inputEl, null);
                    var raw = inputEl.ValueKind != JsonValueKind.Undefined ? inputEl.GetRawText() : null;
                    items.Add(BuildItem(baseId, ref nextIndex, "assistant", "tool_use", ts, raw, name, summary));
                    break;
                }
                case "tool_result":
                {
                    var text = ExtractToolResultText(block);
                    items.Add(BuildItem(baseId, ref nextIndex, "tool", "tool_result", ts, text));
                    break;
                }
                // Omit "thinking" blocks to keep remote responses compact and avoid leaking internal reasoning scratchpads.
            }
        }
    }

    static string ExtractToolResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in c.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && Str(part, "text") is { } t)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(t);
                    if (sb.Length > MaxItemBytes * 2) break;
                }
            }
            return sb.ToString();
        }
        return c.GetRawText();
    }

    static TranscriptItem BuildItem(
        string? baseId,
        ref int nextIndex,
        string role,
        string kind,
        string? ts,
        string? rawText,
        string? tool = null,
        string? summary = null)
    {
        var idx = ++nextIndex;
        var itemId = !string.IsNullOrWhiteSpace(baseId) ? $"{baseId}_{idx}" : $"msg_{idx}";
        var (text, truncated, originalBytes) = SanitizeRedactAndTruncate(rawText);
        string? cleanSummary = null;
        if (!string.IsNullOrWhiteSpace(summary))
        {
            var (sText, _, _) = SanitizeRedactAndTruncate(summary, maxBytes: 512);
            cleanSummary = sText;
        }
        return new TranscriptItem(itemId, role, kind, ts, text, tool, cleanSummary, truncated, truncated ? originalBytes : null);
    }

    static string SummarizeTool(string tool, JsonElement input, string? fallback)
    {
        var s = AgentHook.FormatToolSummary(tool, input, fallback) ?? tool;
        return RedactSecrets(s);
    }

    static string NormalizeRole(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "user" => "user",
        "system" or "developer" => "system",
        "tool" => "tool",
        "assistant" or "model" => "assistant",
        _ => "assistant",
    };

    /// <summary>Strips dangerous control/bidi characters, redacts common secrets, and truncates safely on UTF-8 boundaries.</summary>
    public static (string? Text, bool Truncated, int OriginalBytes) SanitizeRedactAndTruncate(string? input, int maxBytes = MaxItemBytes)
    {
        if (input is null) return (null, false, 0);
        var cleaned = StripUnsafeChars(input);
        var redacted = RedactSecrets(cleaned);
        var utf8Bytes = Encoding.UTF8.GetByteCount(redacted);
        if (utf8Bytes <= maxBytes) return (redacted, false, utf8Bytes);

        // Truncate safely without splitting UTF-16 surrogate pairs or UTF-8 multi-byte sequences.
        var sb = new StringBuilder();
        var used = 0;
        for (var i = 0; i < redacted.Length; i++)
        {
            var runeLen = char.IsHighSurrogate(redacted[i]) && i + 1 < redacted.Length && char.IsLowSurrogate(redacted[i + 1]) ? 2 : 1;
            var byteLen = Encoding.UTF8.GetByteCount(redacted.AsSpan(i, runeLen));
            if (used + byteLen > maxBytes) break;
            sb.Append(redacted, i, runeLen);
            used += byteLen;
            if (runeLen == 2) i++;
        }
        return (sb.ToString(), true, utf8Bytes);
    }

    static string StripUnsafeChars(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            // Keep tab, LF, CR; strip null, other C0 controls, and Unicode bidi override/isolate controls.
            if (ch == '\0' || (ch < 0x20 && ch is not ('\t' or '\n' or '\r'))
                || ch is >= '\u202A' and <= '\u202E'
                || ch is >= '\u2066' and <= '\u2069')
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = BearerRegex().Replace(text, "Bearer " + Redacted);
        s = AuthHeaderRegex().Replace(s, "$1" + Redacted);
        s = CookieHeaderRegex().Replace(s, "$1" + Redacted);
        s = ApiKeyPrefixRegex().Replace(s, Redacted);
        s = AssignmentSecretRegex().Replace(s, "$1" + Redacted);
        return s;
    }

    /// <summary>Validates that <paramref name="path"/> is inside one of <paramref name="allowedRoots"/> and contains no reparse points.</summary>
    public static bool TryValidatePath(string path, IReadOnlyList<string> allowedRoots, out string canonical, out string? error)
    {
        canonical = "";
        error = null;
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
        {
            error = "Invalid transcript path.";
            return false;
        }
        if (path.Split('/', '\\').Any(seg => seg == ".."))
        {
            error = "Path traversal is not allowed.";
            return false;
        }

        string full;
        try { full = Path.GetFullPath(path); }
        catch
        {
            error = "Invalid transcript path.";
            return false;
        }

        string? matchedRoot = null;
        foreach (var root in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRoot = fullRoot;
                    break;
                }
            }
            catch { /* ignore invalid root */ }
        }

        if (matchedRoot is null)
        {
            error = "Transcript path is outside allowed roots.";
            return false;
        }

        // Reject symlink / junction reparse points along the path within the allowed root.
        try
        {
            var cur = full;
            while (cur.Length >= matchedRoot.Length)
            {
                if (File.Exists(cur) || Directory.Exists(cur))
                {
                    var attrs = File.GetAttributes(cur);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        error = "Reparse points are not allowed in transcript paths.";
                        return false;
                    }
                }
                if (string.Equals(cur, matchedRoot, StringComparison.OrdinalIgnoreCase)) break;
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || parent == cur) break;
                cur = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "Transcript path cannot be verified.";
            return false;
        }

        canonical = full;
        return true;
    }

    static string EncodeCursor(int offset) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{{\"o\":{offset}}}"));

    static bool TryDecodeCursor(string cursor, out int? offset)
    {
        offset = null;
        if (cursor.Length > 128) return false;
        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("o", out var o) && o.TryGetInt32(out var val) && val >= 0)
            {
                offset = val;
                return true;
            }
        }
        catch { /* invalid cursor */ }
        return false;
    }

    static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"(Authorization\s*[:=]\s*)([^\r\n""',;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"((?:Set-)?Cookie\s*[:=]\s*)([^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex(@"\b(?:sk-(?:ant-|proj-)?[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{20,})\b")]
    private static partial Regex ApiKeyPrefixRegex();

    [GeneratedRegex(@"((?:api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret|password|secret)\s*[""']?\s*[:=]\s*[""']?)([A-Za-z0-9\-._~+/=]{12,})", RegexOptions.IgnoreCase)]
    private static partial Regex AssignmentSecretRegex();
}
