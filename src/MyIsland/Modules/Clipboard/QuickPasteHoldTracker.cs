namespace MyIsland.Modules.Clipboard;

/// <summary>
/// Pure state machine for Quick Paste mouse hold detection: validates hold window (400..800ms),
/// cancels if pointer drags beyond 8px, and enforces MyIsland/fullscreen/password exclusions.
/// </summary>
public sealed class QuickPasteHoldTracker
{
    public const int MinHoldMs = 400;
    public const int MaxHoldMs = 800;
    public const double MaxMoveDistancePx = 8.0;

    bool _isHolding;
    int _startX, _startY;
    long _downTickMs;
    bool _cancelled;
    bool _triggered;

    public int HoldDurationMs { get; set; } = 500;
    public bool IsHolding => _isHolding;
    public bool TriggeredThisHold => _triggered;
    public (int X, int Y) StartPoint => (_startX, _startY);

    public static int ClampHoldMs(int ms) => Math.Clamp(ms, MinHoldMs, MaxHoldMs);

    public static bool HasExceededDragDistance(int startX, int startY, int currentX, int currentY, double maxDistancePx = MaxMoveDistancePx)
    {
        long dx = (long)currentX - startX;
        long dy = (long)currentY - startY;
        return dx * dx + dy * dy > maxDistancePx * maxDistancePx;
    }

    public static bool ShouldSuppressTrigger(bool isInsideMyIsland, bool isFullscreenOrGameMode, bool isPasswordField) =>
        isInsideMyIsland || isFullscreenOrGameMode || isPasswordField;

    public void OnButtonDown(int x, int y, long nowTickMs)
    {
        _isHolding = true;
        _cancelled = false;
        _triggered = false;
        _startX = x;
        _startY = y;
        _downTickMs = nowTickMs;
    }

    /// <summary>Returns false if pointer movement exceeded the drag threshold (8px) and cancelled the hold.</summary>
    public bool OnPointerMove(int x, int y)
    {
        if (!_isHolding || _cancelled) return false;
        if (HasExceededDragDistance(_startX, _startY, x, y))
        {
            _cancelled = true;
            _isHolding = false;
            return false;
        }
        return true;
    }

    public bool CanTriggerAt(long nowTickMs)
    {
        if (!_isHolding || _cancelled || _triggered) return false;
        return nowTickMs - _downTickMs >= ClampHoldMs(HoldDurationMs);
    }

    public bool TryMarkTriggered(long nowTickMs)
    {
        if (!CanTriggerAt(nowTickMs)) return false;
        _triggered = true;
        _isHolding = false;
        return true;
    }

    /// <summary>Ends the hold on mouse-up; returns whether Quick Paste already triggered during this press.</summary>
    public bool OnButtonUp()
    {
        var wasTriggered = _triggered;
        _isHolding = false;
        _cancelled = false;
        _triggered = false;
        return wasTriggered;
    }

    public void Cancel()
    {
        _isHolding = false;
        _cancelled = true;
        _triggered = false;
    }
}
