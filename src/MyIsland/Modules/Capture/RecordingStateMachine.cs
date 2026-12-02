using System.Diagnostics;

namespace MyIsland.Modules.Capture;

public enum RecordingPhase
{
    Idle,
    Countdown,
    Recording,
    Paused,
    Finalizing,
}

public enum RecordingMode
{
    FullScreen,
    Region,
}

/// <summary>
/// Thread-safe state machine and pause-aware monotonic clock for screen recording:
/// Idle -&gt; Countdown -&gt; Recording &lt;-&gt; Paused -&gt; Finalizing -&gt; Idle.
/// Elapsed time &amp; Media Foundation 100ns timestamps exclude all paused durations.
/// </summary>
public sealed class RecordingStateMachine
{
    readonly object _gate = new();
    readonly Func<long> _nowTicks;
    readonly long _frequency;

    long _accumulatedActiveTicks;
    long _segmentStartTicks;

    public RecordingStateMachine(Func<long>? nowTicks = null, long? frequency = null)
    {
        _nowTicks = nowTicks ?? Stopwatch.GetTimestamp;
        _frequency = frequency is > 0 ? frequency.Value : Stopwatch.Frequency;
    }

    public RecordingPhase Phase { get; private set; } = RecordingPhase.Idle;
    public RecordingMode Mode { get; private set; } = RecordingMode.FullScreen;
    public PixelRect Region { get; private set; }
    public int CountdownRemaining { get; private set; }

    public bool IsActive => Phase is RecordingPhase.Countdown or RecordingPhase.Recording or RecordingPhase.Paused or RecordingPhase.Finalizing;
    public bool IsCapturing => Phase == RecordingPhase.Recording;

    public bool StartCountdown(RecordingMode mode, PixelRect region, int seconds = 3)
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Idle) return false;
            Mode = mode;
            Region = region;
            _accumulatedActiveTicks = 0;
            _segmentStartTicks = 0;
            CountdownRemaining = Math.Max(1, seconds);
            Phase = RecordingPhase.Countdown;
            return true;
        }
    }

    /// <summary>Decrements countdown by 1; returns true if the countdown reached 0 and transitioned to Recording.</summary>
    public bool TickCountdown()
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Countdown) return false;
            CountdownRemaining--;
            if (CountdownRemaining > 0) return false;
            Phase = RecordingPhase.Recording;
            _accumulatedActiveTicks = 0;
            _segmentStartTicks = _nowTicks();
            return true;
        }
    }

    public bool StartDirect(RecordingMode mode, PixelRect region)
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Idle) return false;
            Mode = mode;
            Region = region;
            CountdownRemaining = 0;
            _accumulatedActiveTicks = 0;
            _segmentStartTicks = _nowTicks();
            Phase = RecordingPhase.Recording;
            return true;
        }
    }

    public bool Pause()
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Recording) return false;
            _accumulatedActiveTicks += Math.Max(0, _nowTicks() - _segmentStartTicks);
            _segmentStartTicks = 0;
            Phase = RecordingPhase.Paused;
            return true;
        }
    }

    public bool Resume()
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Paused) return false;
            _segmentStartTicks = _nowTicks();
            Phase = RecordingPhase.Recording;
            return true;
        }
    }

    public bool BeginFinalize()
    {
        lock (_gate)
        {
            if (Phase is not (RecordingPhase.Recording or RecordingPhase.Paused)) return false;
            if (Phase == RecordingPhase.Recording)
            {
                _accumulatedActiveTicks += Math.Max(0, _nowTicks() - _segmentStartTicks);
                _segmentStartTicks = 0;
            }
            Phase = RecordingPhase.Finalizing;
            return true;
        }
    }

    public bool CompleteFinalize()
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Finalizing) return false;
            Phase = RecordingPhase.Idle;
            CountdownRemaining = 0;
            return true;
        }
    }

    public bool Cancel()
    {
        lock (_gate)
        {
            if (Phase == RecordingPhase.Idle) return false;
            Phase = RecordingPhase.Idle;
            CountdownRemaining = 0;
            _accumulatedActiveTicks = 0;
            _segmentStartTicks = 0;
            return true;
        }
    }

    public TimeSpan Elapsed
    {
        get
        {
            lock (_gate)
            {
                long ticks = _accumulatedActiveTicks;
                if (Phase == RecordingPhase.Recording)
                    ticks += Math.Max(0, _nowTicks() - _segmentStartTicks);
                double seconds = (double)ticks / _frequency;
                return TimeSpan.FromSeconds(Math.Max(0, seconds));
            }
        }
    }

    /// <summary>Continuous monotonic 100-nanosecond timestamp for Media Foundation (pauses do not advance this clock).</summary>
    public long Elapsed100Ns
    {
        get
        {
            lock (_gate)
            {
                long ticks = _accumulatedActiveTicks;
                if (Phase == RecordingPhase.Recording)
                    ticks += Math.Max(0, _nowTicks() - _segmentStartTicks);
                return (long)((double)ticks * 10_000_000.0 / _frequency);
            }
        }
    }

    public static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
