using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MyIsland.Core;

namespace MyIsland.Modules.Agents;

internal sealed record AntigravitySummary(string Id, string Title, AgentStatus Status, string Cwd, DateTime ModifiedUtc);

internal enum AntigravityToastKind { Ignore, NeedsYou, Done }

internal sealed record AntigravityToastClassification(AntigravityToastKind Kind, string Title, string Message);

/// <summary>
/// Event-driven hybrid fallback watcher for Google Antigravity (<c>~/.gemini/antigravity/conversation_summaries.db</c>) and
/// Windows toast classification (<c>electron.app.Antigravity</c>). Zero polling: uses <see cref="FileSystemWatcher"/> on the SQLite WAL
/// files with an 800 ms debounce and read-only <c>winsqlite3.dll</c> snapshots, similar to <see cref="T3SessionWatch"/>.
/// </summary>
internal sealed class AntigravityWatch : IDisposable
{
    internal static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity");
    const string DbFile = "conversation_summaries.db";

    const string Query = """
        SELECT conversation_id, title, status, workspace_uris, last_modified_time
        FROM conversation_summaries
        WHERE killed = 0
        ORDER BY last_modified_time DESC
        LIMIT 12
        """;

    static readonly string[] ApprovalKeywords =
    [
        "permission", "approve", "approval", "confirm", "confirmation", "review", "needs you",
        "waiting for you", "waiting for input", "action required", "allow", "consent",
        "xác nhận", "phê duyệt", "duyệt", "cần bạn", "cho phép",
    ];

    static readonly string[] DoneKeywords =
    [
        "agent finished", "finished", "completed", "task complete", "done",
        "hoàn thành", "đã xong", "xong việc",
    ];

    readonly Action<List<AntigravitySummary>, nint> _changed;
    readonly Timer _timer;
    readonly object _gate = new();
    FileSystemWatcher? _watcher;
    bool _scheduled, _reading, _dirty, _disposed, _failed;

    public AntigravityWatch(Action<List<AntigravitySummary>, nint> changed)
    {
        _changed = changed;
        _timer = new(_ => Read());
        Schedule(0);
    }

    public static bool IsAntigravityToast(string? appId, string? appName) =>
        (appId?.Contains("antigravity", StringComparison.OrdinalIgnoreCase) ?? false)
        || (appName?.Contains("antigravity", StringComparison.OrdinalIgnoreCase) ?? false)
        || string.Equals(appId, "com.google.gemini.windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>Classifies a Windows toast emitted by Antigravity into NeedsYou / Done / Ignore.</summary>
    public static AntigravityToastClassification ClassifyToast(string title, string body)
    {
        var t = (title ?? "").Trim();
        var b = (body ?? "").Trim();
        var combined = $"{t}\n{b}".Trim();
        if (combined.Length == 0) return new(AntigravityToastKind.Ignore, "", "");

        if (ApprovalKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            var summary = b.Length > 0 ? b : t;
            return new(AntigravityToastKind.NeedsYou, StripPrefix(t), summary);
        }

        if (DoneKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            var raw = b.Length > 0 ? b : t;
            return new(AntigravityToastKind.Done, StripPrefix(raw), raw);
        }

        return new(AntigravityToastKind.Ignore, t, b);
    }

    static string StripPrefix(string text)
    {
        foreach (var prefix in new[] { "Agent finished:", "Task completed:", "Needs review:", "Action required:", "Antigravity:" })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return text[prefix.Length..].Trim();
        }
        return text.Trim();
    }

    internal static AgentStatus MapDbStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return AgentStatus.Done;
        var s = status.ToUpperInvariant();
        if (s.Contains("WAIT") || s.Contains("CONFIRM") || s.Contains("PERMISSION") || s.Contains("APPROV") || s.Contains("REVIEW") || s.Contains("INPUT"))
            return AgentStatus.NeedsYou;
        if (s.Contains("RUNNING") || s.Contains("ACTIVE") || s.Contains("GENERATING") || s.Contains("PLANNING"))
            return AgentStatus.Working;
        return AgentStatus.Done;
    }

    internal static string ParseWorkspacePath(string? workspaceUrisJson)
    {
        if (string.IsNullOrWhiteSpace(workspaceUrisJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(workspaceUrisJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return "";
            var raw = doc.RootElement[0].GetString();
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (raw.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) && raw.Length >= 12
                && char.IsLetter(raw[8]) && raw.AsSpan(9, 3).Equals("%3A", StringComparison.OrdinalIgnoreCase))
                raw = string.Concat(raw.AsSpan(0, 9), ":", raw.AsSpan(12));
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                var local = uri.LocalPath;
                if (local.Length > 2 && local[0] == '\\' && char.IsLetter(local[1]) && local[2] == ':')
                    local = local[1..];
                return Path.TrimEndingDirectorySeparator(local);
            }
            return raw;
        }
        catch { return ""; }
    }

    public static List<AntigravitySummary> ReadSummaries(string dbPath)
    {
        var list = new List<AntigravitySummary>();
        if (!File.Exists(dbPath)) return list;
        foreach (var row in T3Titles.ReadRows(dbPath, Query))
        {
            if (row.Length < 5 || string.IsNullOrWhiteSpace(row[0])) continue;
            var status = MapDbStatus(row[2]);
            var cwd = ParseWorkspacePath(row[3]);
            var modified = DateTime.TryParse(row[4], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                ? dt : DateTime.UtcNow;
            list.Add(new AntigravitySummary(row[0], row[1].Trim(), status, cwd, modified));
        }
        return list;
    }

    void Schedule(int delay = 800)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _dirty = true;
            if (_scheduled || _reading) return;
            _scheduled = true;
            _timer.Change(delay, Timeout.Infinite);
        }
    }

    void EnsureWatcher()
    {
        var dir = DataDir;
        while (!Directory.Exists(dir) && Path.GetDirectoryName(dir) is { } parent) dir = parent;
        if (!Directory.Exists(dir) || _watcher?.Path == dir) return;
        _watcher?.Dispose();
        _watcher = new(dir, dir == DataDir ? $"{DbFile}*" : "*")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.DirectoryName,
        };
        void OnChanged(object? _, FileSystemEventArgs e)
        {
            if (dir != DataDir || e.Name is DbFile or $"{DbFile}-wal") Schedule();
        }
        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += (s, e) => OnChanged(s, e);
        _watcher.Error += (_, _) => Schedule();
        _watcher.EnableRaisingEvents = true;
    }

    static bool IsAntigravityRunning()
    {
        var procs = Process.GetProcessesByName("Antigravity");
        var running = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return running;
    }

    void Read()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _scheduled = false;
            _reading = true;
            _dirty = false;
        }
        try
        {
            EnsureWatcher();
            var dbPath = Path.Combine(DataDir, DbFile);
            var running = IsAntigravityRunning();
            var window = running ? AgentNative.FindAppWindow("antigravity", "") : 0;
            var summaries = running && File.Exists(dbPath) ? ReadSummaries(dbPath) : [];
            _changed(summaries, window);
            _failed = false;
        }
        catch (Exception ex)
        {
            if (!_failed) Log.Warn("Reading Antigravity summaries failed", ex);
            _failed = true;
        }
        finally
        {
            lock (_gate)
            {
                _reading = false;
                if (_dirty && !_disposed) { _scheduled = true; _timer.Change(800, Timeout.Infinite); }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer.Dispose();
        }
        _watcher?.Dispose();
        _watcher = null;
    }
}
