namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Sliding-window rate limiter with per-key + global thresholds, expired bucket sweep, and hard bucket cap
/// to prevent unbounded memory growth under IP-spray attacks. Thread-safe with injectable clock.
/// </summary>
public sealed class RateLimiter
{
    public const int DefaultMaxBuckets = 2048;

    readonly object _gate = new();
    readonly Dictionary<string, Bucket> _buckets = new(StringComparer.OrdinalIgnoreCase);
    readonly Func<DateTimeOffset> _now;
    readonly int _maxPerKey;
    readonly int _globalMax;
    readonly TimeSpan _window;
    readonly TimeSpan _lockout;
    readonly int _maxBuckets;

    DateTimeOffset _globalWindowStart;
    int _globalCount;
    DateTimeOffset _globalLockedUntil;
    DateTimeOffset _lastSweep;

    sealed class Bucket
    {
        public DateTimeOffset WindowStart;
        public int Count;
        public DateTimeOffset LockedUntil;
        public DateTimeOffset LastTouched;
    }

    public RateLimiter(
        int maxPerKey,
        int globalMax,
        TimeSpan window,
        TimeSpan lockout,
        Func<DateTimeOffset>? now = null,
        int maxBuckets = DefaultMaxBuckets)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _maxPerKey = Math.Max(1, maxPerKey);
        _globalMax = Math.Max(_maxPerKey, globalMax);
        _window = window;
        _lockout = lockout;
        _maxBuckets = Math.Max(8, maxBuckets);
        var t = _now();
        _globalWindowStart = t;
        _lastSweep = t;
    }

    public int BucketCount { get { lock (_gate) return _buckets.Count; } }

    public bool TryCheck(string key, out int retryAfterSeconds)
    {
        var t = _now();
        lock (_gate)
        {
            SweepIfDue(t);
            if (_globalLockedUntil > t)
            {
                retryAfterSeconds = SecondsUntil(_globalLockedUntil, t);
                return false;
            }
            if (_buckets.TryGetValue(key, out var b) && b.LockedUntil > t)
            {
                b.LastTouched = t;
                retryAfterSeconds = SecondsUntil(b.LockedUntil, t);
                return false;
            }
            retryAfterSeconds = 0;
            return true;
        }
    }

    /// <summary>Consumes one hit immediately (used for request-count rate limiting).</summary>
    public bool TryConsume(string key, out int retryAfterSeconds)
    {
        var t = _now();
        lock (_gate)
        {
            SweepIfDue(t);
            if (_globalLockedUntil > t)
            {
                retryAfterSeconds = SecondsUntil(_globalLockedUntil, t);
                return false;
            }
            if (t - _globalWindowStart > _window)
            {
                _globalWindowStart = t;
                _globalCount = 0;
            }
            var b = GetOrCreateBucket(key, t);
            if (b.LockedUntil > t)
            {
                retryAfterSeconds = SecondsUntil(b.LockedUntil, t);
                return false;
            }
            if (t - b.WindowStart > _window)
            {
                b.WindowStart = t;
                b.Count = 0;
            }
            _globalCount++;
            b.Count++;
            b.LastTouched = t;

            if (_globalCount > _globalMax)
            {
                _globalLockedUntil = t + _lockout;
                retryAfterSeconds = SecondsUntil(_globalLockedUntil, t);
                return false;
            }
            if (b.Count > _maxPerKey)
            {
                b.LockedUntil = t + _lockout;
                b.Count = 0;
                retryAfterSeconds = SecondsUntil(b.LockedUntil, t);
                return false;
            }
            retryAfterSeconds = 0;
            return true;
        }
    }

    /// <summary>Records a failure attempt (used for pairing/auth brute-force protection).</summary>
    public int RecordFailure(string key, out int retryAfterSeconds)
    {
        var t = _now();
        lock (_gate)
        {
            SweepIfDue(t);
            if (t - _globalWindowStart > _window)
            {
                _globalWindowStart = t;
                _globalCount = 0;
            }
            _globalCount++;
            if (_globalCount >= _globalMax)
                _globalLockedUntil = t + _lockout;

            var b = GetOrCreateBucket(key, t);
            if (t - b.WindowStart > _window)
            {
                b.WindowStart = t;
                b.Count = 0;
            }
            b.Count++;
            b.LastTouched = t;
            if (b.Count >= _maxPerKey)
            {
                b.LockedUntil = t + _lockout;
                b.Count = 0;
                retryAfterSeconds = SecondsUntil(b.LockedUntil, t);
                return 0;
            }
            if (_globalLockedUntil > t)
            {
                retryAfterSeconds = SecondsUntil(_globalLockedUntil, t);
                return 0;
            }
            retryAfterSeconds = 0;
            return _maxPerKey - b.Count;
        }
    }

    public void RecordSuccess(string key)
    {
        lock (_gate) _buckets.Remove(key);
    }

    public void ForceSweep()
    {
        lock (_gate) Sweep(t: _now());
    }

    Bucket GetOrCreateBucket(string key, DateTimeOffset t)
    {
        if (_buckets.TryGetValue(key, out var existing))
        {
            existing.LastTouched = t;
            return existing;
        }
        if (_buckets.Count >= _maxBuckets)
        {
            Sweep(t);
            if (_buckets.Count >= _maxBuckets)
            {
                // Evict oldest-touched bucket to strictly enforce memory cap.
                string? oldestKey = null;
                var oldestTime = DateTimeOffset.MaxValue;
                foreach (var (k, v) in _buckets)
                {
                    if (v.LastTouched < oldestTime)
                    {
                        oldestTime = v.LastTouched;
                        oldestKey = k;
                    }
                }
                if (oldestKey is not null) _buckets.Remove(oldestKey);
            }
        }
        var created = new Bucket { WindowStart = t, LastTouched = t };
        _buckets[key] = created;
        return created;
    }

    void SweepIfDue(DateTimeOffset t)
    {
        if (t - _lastSweep < TimeSpan.FromSeconds(30) && _buckets.Count < _maxBuckets) return;
        Sweep(t);
    }

    void Sweep(DateTimeOffset t)
    {
        _lastSweep = t;
        List<string>? dead = null;
        foreach (var (k, v) in _buckets)
        {
            var expiredWindow = t - v.WindowStart > _window;
            var expiredLock = v.LockedUntil <= t;
            if (expiredWindow && expiredLock)
            {
                dead ??= [];
                dead.Add(k);
            }
        }
        if (dead is null) return;
        foreach (var k in dead) _buckets.Remove(k);
    }

    static int SecondsUntil(DateTimeOffset until, DateTimeOffset now) =>
        Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds));
}
