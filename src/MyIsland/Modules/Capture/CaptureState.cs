using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

internal sealed partial class CaptureState : ObservableObject
{
    // Mic & Camera (existing)
    [ObservableProperty] bool _micInUse;
    [ObservableProperty] bool _cameraInUse;
    [ObservableProperty] bool _anyInUse;
    [ObservableProperty] string _description = "";

    // Recording Live Activity
    [ObservableProperty] RecordingPhase _phase = RecordingPhase.Idle;
    [ObservableProperty] bool _isLiveActivityVisible;
    [ObservableProperty] bool _isRecording;
    [ObservableProperty] bool _isPaused;
    [ObservableProperty] bool _isCountdown;
    [ObservableProperty] bool _isFinalizing;
    [ObservableProperty] bool _canPauseResume;
    [ObservableProperty] int _pillPriority;
    [ObservableProperty] string _liveBadgeText = "REC";
    [ObservableProperty] string _liveElapsedText = "00:00";
    [ObservableProperty] string _liveModeText = Loc.T("glance.capture.fullscreen");
    [ObservableProperty] string _pauseResumeGlyph = Glyphs.Pause;
    [ObservableProperty] string _pauseResumeToolTip = Loc.T("glance.capture.pause_tip");

    // Audio toggles synced between tab and settings
    [ObservableProperty] bool _systemAudioEnabled = true;
    [ObservableProperty] bool _micAudioEnabled;

    // CaptureGlance (5s post-capture card)
    [ObservableProperty] bool _hasGlance;
    [ObservableProperty] ImageSource? _glanceThumbnail;
    [ObservableProperty] string _glanceTitle = "";
    [ObservableProperty] string _glanceMeta = "";
    [ObservableProperty] string _glanceFilePath = "";
    [ObservableProperty] bool _glanceHasFile;
    [ObservableProperty] GlancePriority _glancePriority = GlancePriority.Default;

    // Recent list indicators
    [ObservableProperty] bool _hasRecentItems;
    [ObservableProperty] bool _hasNoRecentItems = true;
    [ObservableProperty] string _recentCountText = Loc.F("glance.capture.items_count", 0);

    public void ApplyPhase(RecordingPhase phase, RecordingMode mode, int countdownRemaining, TimeSpan elapsed)
    {
        Phase = phase;
        IsRecording = phase == RecordingPhase.Recording;
        IsPaused = phase == RecordingPhase.Paused;
        IsCountdown = phase == RecordingPhase.Countdown;
        IsFinalizing = phase == RecordingPhase.Finalizing;
        IsLiveActivityVisible = phase != RecordingPhase.Idle;
        CanPauseResume = phase is RecordingPhase.Recording or RecordingPhase.Paused;
        PillPriority = IsLiveActivityVisible ? 100 : 0;

        LiveModeText = Loc.T(mode == RecordingMode.Region ? "glance.capture.region" : "glance.capture.fullscreen");
        LiveElapsedText = RecordingStateMachine.FormatDuration(elapsed);
        LiveBadgeText = phase switch
        {
            RecordingPhase.Countdown => $"{Math.Max(1, countdownRemaining)}",
            RecordingPhase.Paused => Loc.T("glance.capture.paused"),
            RecordingPhase.Finalizing => Loc.T("glance.capture.saving"),
            _ => "REC",
        };
        PauseResumeGlyph = IsPaused ? Glyphs.Play : Glyphs.Pause;
        PauseResumeToolTip = Loc.T(IsPaused ? "glance.capture.resume_tip" : "glance.capture.pause_tip");
    }
}
