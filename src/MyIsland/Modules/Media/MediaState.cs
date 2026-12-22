using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyIsland.Core;

namespace MyIsland.Modules.Media;

/// <summary>Title is the label (app, plus the track when two sessions share an app); AppName picks the icon.</summary>
public sealed record MediaSessionInfo(string Id, string Title, string AppName);

/// <summary>Now playing. The Media module writes it (on the UI thread); only Media's own views and segments bind to it. Artwork must be a frozen ImageSource.</summary>
public sealed partial class MediaState : ObservableObject
{
    /// <summary>False when the OS media API cannot be used at all (render "unavailable"). True when it works even if nothing plays.</summary>
    [ObservableProperty] bool _isAvailable;
    [ObservableProperty] bool _hasSession;
    /// <summary>HasSession, playing and a title: what the glance strip and the game bar show. Kept in sync by the partials below.</summary>
    [ObservableProperty] bool _isNowPlaying;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NowPlayingText), nameof(PillTitleText), nameof(GlanceBarText), nameof(ShowCompactTitle), nameof(ShowPillTitle))] string _title = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NowPlayingText), nameof(ShowPillArtist), nameof(GlanceBarText))] string _artist = "";
    [ObservableProperty] ImageSource? _artwork;
    [ObservableProperty] Brush? _albumAccentBrush;
    [ObservableProperty] bool _isPlaying;
    [ObservableProperty] TimeSpan _position;
    [ObservableProperty] TimeSpan _duration;
    /// <summary>When Position was last reported; interpolate with (now - LastTimelineUpdate) while IsPlaying.</summary>
    [ObservableProperty] DateTimeOffset _lastTimelineUpdate;
    [ObservableProperty] string? _selectedSessionId;

    // Added by the Media module (all set-if-changed, written on the UI thread).
    /// <summary>True once the first query to the OS finished. Before that views show "nothing playing", never "unavailable".</summary>
    [ObservableProperty] bool _isReady;
    [ObservableProperty] string _album = "";
    /// <summary>Friendly name of the app that owns the selected session ("Spotify", "Chrome").</summary>
    [ObservableProperty] string _appName = "";
    [ObservableProperty] bool _canPlayPause = true;
    [ObservableProperty] bool _canNext = true;
    [ObservableProperty] bool _canPrevious = true;
    [ObservableProperty] bool _canSeek;
    /// <summary>False for live streams or apps that report no duration: views hide the progress row.</summary>
    [ObservableProperty] bool _hasTimeline;
    /// <summary>0..1, interpolated locally by the Media module (1 Hz while the panel shows Home or Media, otherwise only on events).</summary>
    [ObservableProperty] double _progress;
    [ObservableProperty] string _elapsedText = "0:00";
    [ObservableProperty] string _durationText = "0:00";

    // Pill & lyrics display state (UI thread only).
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowCompactTitle), nameof(ShowPillTitle))]
    bool _showTitleInPill = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPillArtist))]
    bool _showArtistInPill = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPillLyrics), nameof(PillTitleText), nameof(ShowPillTitle), nameof(ShowPillArtist))]
    bool _showLyricsInPill = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowGlanceBar), nameof(GlanceBarText))]
    LyricsBarMode _lyricsBarMode = LyricsBarMode.OnlyWhenLyricsFound;
    [ObservableProperty] bool _hasLyrics;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSyncedLyricLine), nameof(ShowPillLyrics), nameof(PillTitleText), nameof(ShowPillTitle), nameof(ShowPillArtist), nameof(ShowCompactLyrics), nameof(ShowLyricsFallback), nameof(ShowGlanceBar), nameof(GlanceBarText))]
    bool _hasSyncedLyrics;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSyncedLyricLine), nameof(ShowPillLyrics), nameof(PillTitleText), nameof(ShowPillTitle), nameof(ShowPillArtist), nameof(ShowCompactLyrics), nameof(ShowGlanceBar), nameof(GlanceBarText))]
    string _currentLyricLine = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNextLyricLine))]
    string _nextLyricLine = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLyricsFallback), nameof(ShowCompactLyrics))]
    string _lyricsStatusText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLyricsSource))]
    string _lyricsSourceText = "";
    [ObservableProperty] bool _isLyricsLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowCompactLyrics))]
    bool _isFullLyricsOpen;
    [ObservableProperty] int _currentLyricIndex = -1;

    // Per-app audio session volume (0..100, independent of Windows master volume).
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AppVolumeText), nameof(AppVolumeGlyph), nameof(AppVolumeChipText))]
    bool _hasAppVolume;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AppVolumeText), nameof(AppVolumeGlyph), nameof(AppVolumeChipText))]
    double _appVolumeLevel;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AppVolumeText), nameof(AppVolumeGlyph), nameof(AppVolumeChipText))]
    bool _isAppMuted;

    public ObservableCollection<MediaSessionInfo> Sessions { get; } = new();
    public ObservableCollection<LyricLineItem> LyricsLines { get; } = new();

    partial void OnHasSessionChanged(bool value) => UpdateNowPlaying();
    partial void OnIsPlayingChanged(bool value) => UpdateNowPlaying();
    partial void OnTitleChanged(string value) => UpdateNowPlaying();

    void UpdateNowPlaying()
    {
        IsNowPlaying = HasSession && IsPlaying && Title.Length > 0;
        OnPropertyChanged(nameof(HasSyncedLyricLine));
        OnPropertyChanged(nameof(ShowPillLyrics));
        OnPropertyChanged(nameof(PillTitleText));
        OnPropertyChanged(nameof(ShowCompactTitle));
        OnPropertyChanged(nameof(ShowPillTitle));
        OnPropertyChanged(nameof(ShowPillArtist));
        OnPropertyChanged(nameof(ShowCompactLyrics));
        OnPropertyChanged(nameof(ShowGlanceBar));
        OnPropertyChanged(nameof(GlanceBarText));
    }

    public string NowPlayingText => string.IsNullOrEmpty(Artist) ? Title : $"{Title}  ·  {Artist}";
    public bool HasSyncedLyricLine => HasSession && IsPlaying && HasSyncedLyrics && CurrentLyricLine.Length > 0;
    public bool HasNextLyricLine => NextLyricLine.Length > 0;
    public bool ShowPillLyrics => ShowLyricsInPill && HasSyncedLyricLine;
    public bool ShowCompactTitle => ShowTitleInPill && Title.Length > 0;
    public bool ShowPillTitle => ShowPillLyrics || (ShowTitleInPill && Title.Length > 0);
    public bool ShowPillArtist => ShowArtistInPill && !ShowPillLyrics && Artist.Length > 0;
    public string PillTitleText => ShowPillLyrics ? CurrentLyricLine : Title;
    public bool ShowGlanceBar => LyricsBarMode switch
    {
        LyricsBarMode.OnlyWhenLyricsFound => HasSyncedLyricLine,
        LyricsBarMode.AlwaysWithFallback => IsNowPlaying || HasSyncedLyricLine,
        LyricsBarMode.Off => false,
        _ => false,
    };
    public string GlanceBarText => HasSyncedLyricLine ? CurrentLyricLine : NowPlayingText;
    public bool ShowLyricsFallback => !HasSyncedLyrics && LyricsStatusText.Length > 0;
    public bool HasLyricsSource => LyricsSourceText.Length > 0;
    public bool ShowCompactLyrics => !IsFullLyricsOpen && (HasSyncedLyricLine || ShowLyricsFallback);
    public string AppVolumeText => !HasAppVolume ? "--" : IsAppMuted ? Loc.T("volume.muted") : $"{AppVolumeLevel:0}%";
    public string AppVolumeChipText => !HasAppVolume ? "--" : $"{AppVolumeLevel:0}%";
    public string AppVolumeGlyph => !HasAppVolume ? "\uE767" : (IsAppMuted || AppVolumeLevel <= 0 ? "\uE74F" : "\uE767");

    public IRelayCommand PlayPauseCommand { get; }
    public IRelayCommand NextCommand { get; }
    public IRelayCommand PreviousCommand { get; }
    public IRelayCommand<string> SelectSessionCommand { get; }
    public IRelayCommand ToggleAppMuteCommand { get; }
    public IRelayCommand IncreaseAppVolumeCommand { get; }
    public IRelayCommand DecreaseAppVolumeCommand { get; }

    readonly MediaModule _controls;

    public MediaState(MediaModule controls)
    {
        _controls = controls;
        PlayPauseCommand = new RelayCommand(controls.PlayPause);
        NextCommand = new RelayCommand(controls.Next);
        PreviousCommand = new RelayCommand(controls.Previous);
        SelectSessionCommand = new RelayCommand<string>(id => { if (id is not null) controls.SelectSession(id); });
        ToggleAppMuteCommand = new RelayCommand(controls.ToggleAppMute);
        IncreaseAppVolumeCommand = new RelayCommand(() => controls.StepAppVolume(5));
        DecreaseAppVolumeCommand = new RelayCommand(() => controls.StepAppVolume(-5));
    }

    public void RefreshAppVolumeText()
    {
        OnPropertyChanged(nameof(AppVolumeText));
        OnPropertyChanged(nameof(AppVolumeChipText));
    }

    /// <summary>Seek to a fraction (0..1) of the duration.</summary>
    public void Seek(double fraction) => _controls.Seek(Duration * fraction);
    public void SeekTo(TimeSpan position) => _controls.Seek(position);
    public void SetAppVolume(double level) => _controls.SetAppVolume(level);
    public void StepAppVolume(double delta) => _controls.StepAppVolume(delta);
    public void ToggleAppMute() => _controls.ToggleAppMute();
}
