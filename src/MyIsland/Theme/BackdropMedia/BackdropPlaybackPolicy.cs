using MyIsland.Core;

namespace MyIsland.Theme.BackdropMedia;

/// <summary>Pure input snapshot for <see cref="BackdropPlaybackPolicy.Decide"/>. Free of WPF types for unit testing.</summary>
internal readonly record struct BackdropPlaybackInput(
    bool HasMedia,
    bool IsAnimated,
    bool IsExpanded,
    bool IsGameBar,
    BackgroundScope Scope,
    bool AnimateInPill,
    bool MotionEnabled,
    bool IsSessionLocked,
    bool IsSuspended,
    bool IsBatterySaver,
    bool IsOffscreen);

/// <summary>Decision returned by <see cref="BackdropPlaybackPolicy.Decide"/>.</summary>
internal readonly record struct BackdropPlaybackDecision(
    bool ShouldPlay,
    bool IsVisibleInCurrentMode,
    int MaxFps,
    int FrameIntervalMs,
    string Reason);

/// <summary>
/// Pure playback policy for animated Glass backgrounds.
/// Collapsed default: 0 FPS, 0 timers, 0 decodes, 0 repaints.
/// </summary>
internal static class BackdropPlaybackPolicy
{
    public const int ExpandedMaxFps = 24;
    public const int ExpandedIntervalMs = 42; // ~23.8 FPS
    public const int CollapsedPillMaxFps = 16;
    public const int CollapsedPillIntervalMs = 62; // ~16.1 FPS (15-18 FPS cap for SoftwareOnly)

    public static BackdropPlaybackDecision Decide(in BackdropPlaybackInput input)
    {
        if (!input.HasMedia)
            return new(false, false, 0, 0, "no-media");

        if (input.IsGameBar)
            return new(false, false, 0, 0, "game-mode");

        var visible = input.IsExpanded
            ? input.Scope is BackgroundScope.PillAndPanel or BackgroundScope.PanelOnly
            : input.Scope is BackgroundScope.PillOnly or BackgroundScope.PillAndPanel;

        if (!visible)
            return new(false, false, 0, 0, "out-of-scope");

        if (!input.IsAnimated)
            return new(false, true, 0, 0, "static-media");

        if (input.IsOffscreen)
            return new(false, true, 0, 0, "offscreen-diagnostic");

        if (!input.MotionEnabled)
            return new(false, true, 0, 0, "reduce-motion");

        if (input.IsSessionLocked)
            return new(false, true, 0, 0, "session-locked");

        if (input.IsSuspended)
            return new(false, true, 0, 0, "system-suspended");

        if (input.IsBatterySaver)
            return new(false, true, 0, 0, "battery-saver");

        if (input.IsExpanded)
            return new(true, true, ExpandedMaxFps, ExpandedIntervalMs, "expanded-panel");

        if (input.AnimateInPill)
            return new(true, true, CollapsedPillMaxFps, CollapsedPillIntervalMs, "collapsed-pill-opt-in");

        return new(false, true, 0, 0, "collapsed-idle");
    }
}
