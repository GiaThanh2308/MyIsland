namespace MyIsland.Modules.FileTray;

/// <summary>
/// Brute-force protection for the 6-digit PIN gate: tracks failed attempts per client IP and globally within a sliding window.
/// Thread-safe and testable with an injected clock.
/// </summary>
public sealed class PinRateLimiter
{
    public const int DefaultMaxAttempts = 5;
    public const int DefaultGlobalMaxAttempts = 20;
    public static readonly TimeSpan DefaultLockout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    readonly object _gate = new();
    readonly Dictionary<string, ClientBucket> _clients = new(StringComparer.OrdinalIgnoreCase);
    readonly Func<DateTimeOffset> _now;
    readonly int _maxAttempts;
    readonly int _globalMaxAttempts;
    readonly TimeSpan _lockout;
    readonly TimeSpan _window;

    DateTimeOffset _globalWindowStart;
    int _globalFailures;
    DateTimeOffset _globalLockedUntil;

    sealed class ClientBucket
    {
        public DateTimeOffset WindowStart;
        public int Failures;
        public DateTimeOffset LockedUntil;
    }

    public PinRateLimiter(
        Func<DateTimeOffset>? now = null,
        int maxAttempts = DefaultMaxAttempts,
        int globalMaxAttempts = DefaultGlobalMaxAttempts,
        TimeSpan? lockout = null,
        TimeSpan? window = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _maxAttempts = Math.Max(1, maxAttempts);
        _globalMaxAttempts = Math.Max(_maxAttempts, globalMaxAttempts);
        _lockout = lockout ?? DefaultLockout;
        _window = window ?? DefaultWindow;
        _globalWindowStart = _now();
    }

    /// <summary>Returns true if the client is allowed to attempt PIN entry; false if rate-limited.</summary>
    public bool TryAllow(string clientKey, out int retryAfterSeconds)
    {
        var t = _now();
        lock (_gate)
        {
            if (_globalLockedUntil > t)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((_globalLockedUntil - t).TotalSeconds));
                return false;
            }
            if (_clients.TryGetValue(clientKey, out var b) && b.LockedUntil > t)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((b.LockedUntil - t).TotalSeconds));
                return false;
            }
            retryAfterSeconds = 0;
            return true;
        }
    }

    /// <summary>Records a failed PIN attempt and returns remaining attempts before lockout (0 means locked now).</summary>
    public int RecordFailure(string clientKey, out int retryAfterSeconds)
    {
        var t = _now();
        lock (_gate)
        {
            if (t - _globalWindowStart > _window)
            {
                _globalWindowStart = t;
                _globalFailures = 0;
            }
            _globalFailures++;
            if (_globalFailures >= _globalMaxAttempts)
                _globalLockedUntil = t + _lockout;

            if (!_clients.TryGetValue(clientKey, out var b))
            {
                b = new ClientBucket { WindowStart = t };
                _clients[clientKey] = b;
            }
            if (t - b.WindowStart > _window)
            {
                b.WindowStart = t;
                b.Failures = 0;
            }
            b.Failures++;
            if (b.Failures >= _maxAttempts)
            {
                b.LockedUntil = t + _lockout;
                b.Failures = 0;
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(_lockout.TotalSeconds));
                return 0;
            }
            if (_globalLockedUntil > t)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((_globalLockedUntil - t).TotalSeconds));
                return 0;
            }
            retryAfterSeconds = 0;
            return _maxAttempts - b.Failures;
        }
    }

    public void RecordSuccess(string clientKey)
    {
        lock (_gate)
        {
            _clients.Remove(clientKey);
        }
    }
}
