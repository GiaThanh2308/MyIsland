using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using MyIsland.Core;

namespace MyIsland.Modules.FileTray;

/// <summary>A file offered to the phone. Requests name it by <see cref="Id"/> only, never by path.</summary>
public sealed record SharedFile(string Id, string Path, string Name);

/// <summary>A text snippet or URL offered to the phone.</summary>
public sealed record SharedTextItem(string Id, string Text, DateTime CreatedUtc);

/// <summary>Tracks a multi-chunk upload streamed directly into a temporary .part file on disk.</summary>
sealed class ChunkUploadState
{
    public required string Id { get; init; }
    public required string SanitizedName { get; init; }
    public required string PartPath { get; init; }
    public required long ExpectedSize { get; init; }
    public required int TransferEventId { get; init; }
    public readonly object WriteGate = new();
    public long BytesWritten;
    public int LastPercent = -1;
    public bool Completed;
}

/// <summary>
/// One sharing session: random Token + QrSecret + 6-digit PIN, live shared files &amp; texts, deadline, idle tracker,
/// rate limiter, and cancellation that ends the listener and every transfer. Thread safe.
/// </summary>
sealed class PhoneShareSession
{
    readonly CancellationTokenSource _cts = new();
    readonly object _itemsGate = new();
    readonly List<SharedFile> _files = new();
    readonly List<SharedTextItem> _texts = new();
    readonly ConcurrentDictionary<string, byte> _parts = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, ChunkUploadState> _chunkUploads = new(StringComparer.Ordinal);
    long _deadline;
    int _nextFileId;
    int _nextTextId;
    int _uploads;

    public PhoneShareSession(
        IEnumerable<string> paths,
        string uploadFolder,
        DateTime deadlineUtc,
        bool requirePin = false,
        TransferMode mode = TransferMode.Lan,
        TimeSpan? idleTimeout = null,
        Func<DateTimeOffset>? clock = null)
    {
        Token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        QrSecret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(12));
        AuthCookie = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        Pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        UploadFolder = uploadFolder;
        Deadline = deadlineUtc;
        RequirePin = requirePin;
        Mode = mode;
        Idle = new IdleTimeoutTracker(idleTimeout ?? TimeSpan.Zero, clock);
        RateLimiter = new PinRateLimiter(clock);
        AddFiles(paths);
    }

    /// <summary>22 URL-safe characters (128 random bits).</summary>
    public string Token { get; }
    /// <summary>16 URL-safe characters embedded in the QR link for 1-tap access even when PIN is enabled.</summary>
    public string QrSecret { get; }
    /// <summary>HttpOnly cookie secret granted after QR scan or valid 6-digit PIN entry.</summary>
    public string AuthCookie { get; }
    /// <summary>6-digit numeric PIN for manual URL entry.</summary>
    public string Pin { get; }
    public bool RequirePin { get; }
    public TransferMode Mode { get; }
    public string UploadFolder { get; }
    public IdleTimeoutTracker Idle { get; }
    public PinRateLimiter RateLimiter { get; }
    public CancellationToken Stopping => _cts.Token;
    public bool IsStopped => _cts.IsCancellationRequested;

    public DateTime Deadline
    {
        get => new(Interlocked.Read(ref _deadline), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _deadline, value.Ticks);
    }

    public bool IsLive => !IsStopped && DateTime.UtcNow < Deadline;

    public IReadOnlyList<SharedFile> Files
    {
        get { lock (_itemsGate) return _files.ToArray(); }
    }

    public IReadOnlyList<SharedTextItem> Texts
    {
        get { lock (_itemsGate) return _texts.ToArray(); }
    }

    public SharedFile? Find(string id)
    {
        lock (_itemsGate) return _files.FirstOrDefault(f => f.Id == id);
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        lock (_itemsGate)
        {
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (_files.Any(f => string.Equals(f.Path, raw, StringComparison.OrdinalIgnoreCase))) continue;
                var id = Interlocked.Increment(ref _nextFileId).ToString();
                _files.Add(new SharedFile(id, raw, Path.GetFileName(raw)));
            }
        }
        Idle.Touch();
    }

    public void RemoveFileByPath(string path)
    {
        lock (_itemsGate)
            _files.RemoveAll(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    public void ClearFiles()
    {
        lock (_itemsGate) _files.Clear();
    }

    public SharedTextItem AddText(string text)
    {
        var item = new SharedTextItem(Interlocked.Increment(ref _nextTextId).ToString(), text, DateTime.UtcNow);
        lock (_itemsGate) _texts.Insert(0, item);
        Idle.Touch();
        return item;
    }

    public void RemoveText(string id)
    {
        lock (_itemsGate) _texts.RemoveAll(t => t.Id == id);
    }

    public void ClearTexts()
    {
        lock (_itemsGate) _texts.Clear();
    }

    public bool IsAuthorized(HttpHead req)
    {
        if (!RequirePin) return true;
        if (req.QueryValue("k") is { Length: > 0 } k && PhoneShareHttp.TokenMatches(QrSecret, k))
            return true;
        if (PhoneShareHttp.CookieValue(req.Header("Cookie"), "mi_share_auth") is { Length: > 0 } cookie
            && PhoneShareHttp.TokenMatches(AuthCookie, cookie))
            return true;
        return false;
    }

    public bool VerifyPin(string? pin) =>
        PhoneShareHttp.IsValidPinFormat(pin) && PhoneShareHttp.TokenMatches(Pin, pin!);

    // ---------- partial & chunked uploads ----------

    public void BeginUpload(string part)
    {
        Interlocked.Increment(ref _uploads);
        _parts[part] = 0;
        Idle.BeginTransfer();
    }

    /// <summary>The part file is gone: renamed to its final name or deleted.</summary>
    public void EndUpload(string part)
    {
        _parts.TryRemove(part, out _);
        Interlocked.Decrement(ref _uploads);
        Idle.EndTransfer();
    }

    internal void RegisterChunkUpload(ChunkUploadState state)
    {
        _chunkUploads[state.Id] = state;
        BeginUpload(state.PartPath);
    }

    internal ChunkUploadState? GetChunkUpload(string id) => _chunkUploads.GetValueOrDefault(id);

    internal bool TryRemoveChunkUpload(string id, out ChunkUploadState? state)
    {
        if (_chunkUploads.TryRemove(id, out state))
        {
            EndUpload(state.PartPath);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Stops listening and cancels every transfer. Uploads delete their own part files when they see the cancellation; with
    /// <paramref name="waitMs"/> (application exit) this waits briefly for them, then deletes whatever is left.
    /// </summary>
    public void Stop(int waitMs = 0)
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        if (waitMs > 0)
        {
            var until = Environment.TickCount64 + waitMs;
            while (Volatile.Read(ref _uploads) > 0 && Environment.TickCount64 < until) Thread.Sleep(20);
        }
        foreach (var kv in _chunkUploads.ToArray())
        {
            if (_chunkUploads.TryRemove(kv.Key, out var st))
            {
                _parts.TryRemove(st.PartPath, out _);
                try { File.Delete(st.PartPath); }
                catch (Exception ex) { Log.Warn($"Phone sharing: could not delete {st.PartPath}", ex); }
            }
        }
        foreach (var part in _parts.Keys)
        {
            try { File.Delete(part); }
            catch (Exception ex) { Log.Warn($"Phone sharing: could not delete {part}", ex); }
        }
    }
}
