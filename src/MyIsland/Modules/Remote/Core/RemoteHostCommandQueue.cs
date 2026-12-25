using System.Text.Json;

namespace MyIsland.Modules.Remote.Core;

public static class RemoteHostCommandKinds
{
    public const string WakeOnLan = "wol";
    public const string SessionStart = "session_start";
    public const string SessionMessage = "session_message";
    public const string SessionCancel = "session_cancel";
    public const string FileSync = "file_sync";

    public static bool IsAllowed(string? kind) =>
        kind is WakeOnLan or SessionStart or SessionMessage or SessionCancel or FileSync;
}

public static class RemoteHostCommandStatuses
{
    public const string Queued = "queued";
    public const string Dispatched = "dispatched";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Expired = "expired";
}

/// <summary>
/// Bounded, allowlisted FIFO command queue decoupled from WPF for headless RemoteHost / Windows Service operation.
/// Rejects arbitrary shell command kinds and persists atomically when configured with a file path.
/// Zero WPF dependency.
/// </summary>
public sealed class RemoteHostCommandQueue
{
    public const int DefaultMaxEntries = 128;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(1);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    readonly string? _filePath;
    readonly int _maxEntries;
    readonly TimeSpan _ttl;
    readonly Func<DateTimeOffset> _now;
    readonly object _gate = new();
    readonly List<CommandRecord> _items;

    sealed class CommandRecord
    {
        public string CommandId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? SessionId { get; set; }
        public string? TargetMac { get; set; }
        public string Status { get; set; } = RemoteHostCommandStatuses.Queued;
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public string? Error { get; set; }
    }

    public RemoteHostCommandQueue(
        string? filePath = null,
        int maxEntries = DefaultMaxEntries,
        TimeSpan? ttl = null,
        Func<DateTimeOffset>? now = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        _maxEntries = Math.Clamp(maxEntries, 8, 1024);
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultTtl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _items = LoadFromDisk();
    }

    public int Count { get { lock (_gate) return _items.Count; } }

    public HostCommandDto Enqueue(string kind, string? sessionId = null, string? targetMac = null, TimeSpan? ttl = null)
    {
        if (!RemoteHostCommandKinds.IsAllowed(kind))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, $"Command kind '{kind}' is not allowed.");

        var now = _now();
        var record = new CommandRecord
        {
            CommandId = "cmd_" + TokenService.GenerateOpaqueToken(6),
            Kind = kind,
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(),
            TargetMac = string.IsNullOrWhiteSpace(targetMac) ? null : targetMac.Trim(),
            Status = RemoteHostCommandStatuses.Queued,
            CreatedAt = now,
            ExpiresAt = now + (ttl is { } custom && custom > TimeSpan.Zero ? custom : _ttl),
        };

        lock (_gate)
        {
            ExpireLocked(now);
            _items.Add(record);
            while (_items.Count > _maxEntries)
                _items.RemoveAt(0);
            SaveToDiskLocked();
            return ToDto(record);
        }
    }

    public HostCommandDto? TryDequeueNext()
    {
        var now = _now();
        lock (_gate)
        {
            var changed = ExpireLocked(now);
            var next = _items.FirstOrDefault(i => i.Status == RemoteHostCommandStatuses.Queued);
            if (next is not null)
            {
                next.Status = RemoteHostCommandStatuses.Dispatched;
                changed = true;
            }
            if (changed) SaveToDiskLocked();
            return next is null ? null : ToDto(next);
        }
    }

    public bool MarkCompleted(string commandId)
    {
        var now = _now();
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => string.Equals(i.CommandId, commandId, StringComparison.Ordinal));
            if (item is null) return false;
            item.Status = RemoteHostCommandStatuses.Completed;
            item.CompletedAt = now;
            item.Error = null;
            SaveToDiskLocked();
            return true;
        }
    }

    public bool MarkFailed(string commandId, string error)
    {
        var now = _now();
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => string.Equals(i.CommandId, commandId, StringComparison.Ordinal));
            if (item is null) return false;
            item.Status = RemoteHostCommandStatuses.Failed;
            item.CompletedAt = now;
            item.Error = error.Length > 200 ? error[..200] : error;
            SaveToDiskLocked();
            return true;
        }
    }

    public IReadOnlyList<HostCommandDto> ListRecent(int limit = 50)
    {
        var cap = Math.Clamp(limit, 1, _maxEntries);
        var now = _now();
        lock (_gate)
        {
            if (ExpireLocked(now))
                SaveToDiskLocked();
            return _items
                .AsEnumerable()
                .Reverse()
                .Take(cap)
                .Select(ToDto)
                .ToList();
        }
    }

    bool ExpireLocked(DateTimeOffset now)
    {
        var changed = false;
        foreach (var item in _items)
        {
            if (item.Status is RemoteHostCommandStatuses.Queued or RemoteHostCommandStatuses.Dispatched
                && item.ExpiresAt <= now)
            {
                item.Status = RemoteHostCommandStatuses.Expired;
                item.CompletedAt = now;
                item.Error = "Command TTL elapsed.";
                changed = true;
            }
        }
        return changed;
    }

    List<CommandRecord> LoadFromDisk()
    {
        if (_filePath is null || !File.Exists(_filePath)) return [];
        try
        {
            var raw = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            var loaded = JsonSerializer.Deserialize<List<CommandRecord>>(raw, JsonOptions) ?? [];
            return loaded
                .Where(c => RemoteHostCommandKinds.IsAllowed(c.Kind))
                .TakeLast(_maxEntries)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    void SaveToDiskLocked()
    {
        if (_filePath is null) return;
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _filePath + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, JsonOptions));
            if (File.Exists(_filePath))
            {
                try { File.Replace(tmp, _filePath, null, ignoreMetadataErrors: true); return; }
                catch (FileNotFoundException) { }
                catch (PlatformNotSupportedException) { }
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    static HostCommandDto ToDto(CommandRecord c) => new(
        c.CommandId,
        c.Kind,
        c.SessionId,
        c.TargetMac,
        c.Status,
        c.CreatedAt.UtcDateTime.ToString("O"),
        c.CompletedAt?.UtcDateTime.ToString("O"),
        c.Error);
}
