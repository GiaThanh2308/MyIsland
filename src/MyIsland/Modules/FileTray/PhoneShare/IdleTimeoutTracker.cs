namespace MyIsland.Modules.FileTray;

/// <summary>
/// Tracks real transfer/user activity to decide when an idle sharing session (especially a 4G tunnel) should auto-close.
/// Never expires while a file transfer is actively running.
/// </summary>
public sealed class IdleTimeoutTracker
{
    readonly object _gate = new();
    readonly Func<DateTimeOffset> _now;
    DateTimeOffset _lastActivity;
    int _activeTransfers;

    public IdleTimeoutTracker(TimeSpan timeout, Func<DateTimeOffset>? now = null)
    {
        Timeout = timeout;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _lastActivity = _now();
    }

    public TimeSpan Timeout { get; }

    public DateTimeOffset LastActivityUtc
    {
        get { lock (_gate) return _lastActivity; }
    }

    public int ActiveTransfers
    {
        get { lock (_gate) return _activeTransfers; }
    }

    public void Touch()
    {
        var t = _now();
        lock (_gate) _lastActivity = t;
    }

    public void BeginTransfer()
    {
        var t = _now();
        lock (_gate)
        {
            _activeTransfers++;
            _lastActivity = t;
        }
    }

    public void EndTransfer()
    {
        var t = _now();
        lock (_gate)
        {
            if (_activeTransfers > 0) _activeTransfers--;
            _lastActivity = t;
        }
    }

    public bool IsExpired()
    {
        if (Timeout <= TimeSpan.Zero) return false;
        var t = _now();
        lock (_gate)
        {
            if (_activeTransfers > 0) return false;
            return t - _lastActivity >= Timeout;
        }
    }

    public TimeSpan Remaining()
    {
        if (Timeout <= TimeSpan.Zero) return TimeSpan.MaxValue;
        var t = _now();
        lock (_gate)
        {
            if (_activeTransfers > 0) return Timeout;
            var rem = Timeout - (t - _lastActivity);
            return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
        }
    }
}
