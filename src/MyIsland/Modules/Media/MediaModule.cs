using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

/// <summary>
/// Now playing from Windows media sessions. The provider (thread pool, event driven) posts typed events; this class applies them
/// to <see cref="MediaState"/> on the UI thread, interpolates progress locally at 1 Hz while visible, and synchronizes LRC lyrics.
/// </summary>
public sealed class MediaModule : INotchModule, ICadenceAware, IDisposable
{
    const string SettingsFile = "media";

    ModuleContext _ctx = null!;
    MediaSettings _cfg = null!;
    readonly MediaState _m;
    MediaProvider _provider = null!;
    MediaVolumeCom? _appVolume;
    LyricsProvider _lyrics = null!;
    DispatcherTimer _ticker = null!;
    DispatcherTimer _lyricTimer = null!;
    CancellationTokenSource? _lyricsCts;
    LyricsDocument? _doc;
    string _activeTrackKey = "";
    string _selectedAumid = "";
    bool _hasRealTitle, _fast, _canSeekCap;
    double _rate = 1;

    public MediaModule() => _m = new MediaState(this);

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _cfg = ctx.Settings.Get<MediaSettings>(SettingsFile);
        _m.ShowTitleInPill = _cfg.ShowTitleInPill;
        _m.ShowArtistInPill = _cfg.ShowArtistInPill;
        _m.ShowLyricsInPill = _cfg.ShowLyricsInPill;
        _m.LyricsBarMode = _cfg.LyricsBarMode;
        _cfg.PropertyChanged += OnSettingsPropertyChanged;

        _provider = new MediaProvider(ctx.Bus);
        _lyrics = new LyricsProvider(ctx.Bus);
        _ticker = new DispatcherTimer(DispatcherPriority.Background, ctx.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _ticker.Tick += (_, _) => RefreshProgress();
        _lyricTimer = new DispatcherTimer(DispatcherPriority.Background, ctx.Dispatcher);
        _lyricTimer.Tick += (_, _) => { _lyricTimer.Stop(); SyncLyrics(); };

        ctx.Tabs.Register(new TabDescriptor("media", "Media", Glyphs.Music, 10, () => new MediaTab(_m, ctx.Shell), () => !_m.HasSession));
        ctx.Cards.Register(new CardDescriptor("media", "Now playing", 20, () => new MediaCard(_m, ctx.Shell), DefaultSize: CardSize.Medium));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor("media", "Now playing", Glyphs.Music, 25, () => MediaSettingsSection.Create(this, _cfg)));
        var gs = ctx.Settings.Get<GeneralSettings>("general");
        ctx.Segments.Register(new SegmentDescriptor("media.pill", SegmentSlot.PillLeft, 10, () => MediaSegments.Pill(_m)));
        ctx.Segments.Register(new SegmentDescriptor("media.compact", SegmentSlot.CompactLeft, 10, () => MediaSegments.Compact(_m, gs)));
        ctx.Segments.Register(new SegmentDescriptor("media.glance", SegmentSlot.Glance, 10, () => MediaSegments.Glance(_m)));
        ctx.Segments.Register(new SegmentDescriptor("media.game", SegmentSlot.GameBar, 10, () => MediaSegments.Game(_m),
            "Now playing", "Title and artist, only while something plays."));
        ctx.Segments.Register(new SegmentDescriptor("media.game.lyrics", SegmentSlot.GameBarLyrics, 10, () => MediaSegments.GameLyrics(_m),
            "Game bar lyrics"));

        ctx.Bus.Subscribe<MediaUnavailable>(_ => { Clear(); _m.IsAvailable = false; _m.IsReady = true; });
        ctx.Bus.Subscribe<MediaSessions>(Apply);
        ctx.Bus.Subscribe<MediaProps>(Apply);
        ctx.Bus.Subscribe<MediaPlayback>(Apply);
        ctx.Bus.Subscribe<MediaTimeline>(Apply);
        ctx.Bus.Subscribe<LyricsLoaded>(Apply);

        _m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MediaState.HasSession) or nameof(MediaState.IsPlaying) or nameof(MediaState.HasTimeline))
            {
                UpdateTicker();
                SyncLyrics();
            }
        };
        ctx.Shell.TabChanged += _ => { UpdateTicker(); SyncLyrics(); };
        ctx.Shell.GameModeLyricsChanged += _ => SyncLyrics();

        if (ctx.Settings.ReadOnly) { SeedDemo(); return; } // snapshot run: demo track & demo lyrics, never touch OS media sessions or network
        _appVolume = new MediaVolumeCom();
        _appVolume.Changed += (avail, level, muted) => ctx.Bus.Run(() => ApplyAppVolume(avail, level, muted));
        _provider.Start();
    }

    public void Dispose() => _appVolume?.Dispose();

    void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaSettings.ShowTitleInPill) or nameof(MediaSettings.ShowArtistInPill)
            or nameof(MediaSettings.LyricsBarMode) or nameof(MediaSettings.ShowLyricsInPill))
        {
            _m.ShowTitleInPill = _cfg.ShowTitleInPill;
            _m.ShowArtistInPill = _cfg.ShowArtistInPill;
            _m.ShowLyricsInPill = _cfg.ShowLyricsInPill;
            _m.LyricsBarMode = _cfg.LyricsBarMode;
            SyncLyrics();
            _ctx.Shell.InvalidatePill(exact: true);
        }
    }

    internal void SaveSettings()
    {
        _ctx.Settings.Save(SettingsFile, _cfg);
        _m.ShowTitleInPill = _cfg.ShowTitleInPill;
        _m.ShowArtistInPill = _cfg.ShowArtistInPill;
        _m.ShowLyricsInPill = _cfg.ShowLyricsInPill;
        _m.LyricsBarMode = _cfg.LyricsBarMode;
        if (_cfg.OnlineLyricsEnabled && _doc is null && _m.HasSession) RequestLyrics(force: true);
        SyncLyrics();
        _ctx.Shell.InvalidatePill(exact: true);
    }

    void SeedDemo()
    {
        _m.IsAvailable = _m.IsReady = _m.HasTimeline = true;
        _m.Title = "Midnight City";
        _m.Artist = "M83";
        _m.Album = "Hurry Up, We're Dreaming";
        _hasRealTitle = true;
        _m.IsPlaying = true;
        _m.Position = TimeSpan.FromSeconds(72);
        _m.Duration = TimeSpan.FromSeconds(243);
        _m.LastTimelineUpdate = DateTimeOffset.Now;
        _rate = 0; // frozen at 1:12 so snapshots are stable
        _m.AppName = "Spotify";
        _m.Sessions.Add(new("spotify", "Spotify", "Spotify"));
        _m.Sessions.Add(new("ytm", "YouTube Music", "YouTube Music"));
        _m.Sessions.Add(new("chrome", "Chrome", "Chrome"));
        _m.SelectedSessionId = "spotify";
        _m.HasSession = true;
        _m.HasAppVolume = true;
        _m.AppVolumeLevel = 72;
        _m.IsAppMuted = false;

        var demoDoc = LrcParser.Parse(
            "[00:58.00]Waiting in a car\n" +
            "[01:04.50]Waiting for a ride in the dark\n" +
            "[01:10.00]The night city grows\n" +
            "[01:16.50]Look at the horizon glow\n" +
            "[01:23.00]Waiting in a car\n" +
            "[01:29.50]Waiting for a ride in the dark");
        _activeTrackKey = new TrackLookupKey(_m.Title, _m.Artist, _m.Album, _m.Duration, true, _m.AppName).CacheKey;
        Apply(new LyricsLoaded(_activeTrackKey, LyricsStatus.Synced, demoDoc));
        RefreshProgress();
    }

    public void SetCadence(Cadence cadence)
    {
        _fast = cadence == Cadence.Fast;
        _provider.SetFast(_fast);
        if (_fast)
        {
            RefreshProgress(); // interpolates from the last known timeline, so the first frame is already right
            if (_m.HasSession && !_ctx.Settings.ReadOnly) _appVolume?.Refresh();
        }
        UpdateTicker();
        SyncLyrics();
    }

    // ---------- transport commands, called by MediaState (UI thread) ----------

    public void PlayPause() { _m.IsPlaying = !_m.IsPlaying; _provider.PlayPause(); } // optimistic, corrected by the next playback event
    public void Next() { _provider.Next(); }
    public void Previous() { _provider.Previous(); }
    public void SelectSession(string sessionId) { _provider.Select(sessionId); }

    public void Seek(TimeSpan position)
    {
        _m.Position = position;
        _m.LastTimelineUpdate = DateTimeOffset.Now;
        RefreshProgress();
        SyncLyrics();
        _provider.Seek(position);
    }

    public void SetAppVolume(double level)
    {
        if (!_m.HasAppVolume) return;
        level = Math.Clamp(Math.Round(level), 0, 100);
        if (Math.Abs(level - _m.AppVolumeLevel) < 0.5)
        {
            if (_m.IsAppMuted && level > 0)
            {
                _m.IsAppMuted = false;
                _appVolume?.SetMute(false);
            }
            return;
        }
        _m.AppVolumeLevel = level;
        _appVolume?.SetLevel((float)(level / 100.0));
        if (_m.IsAppMuted && level > 0)
        {
            _m.IsAppMuted = false;
            _appVolume?.SetMute(false);
        }
    }

    public void StepAppVolume(double delta)
    {
        if (!_m.HasAppVolume) return;
        SetAppVolume(_m.AppVolumeLevel + delta);
    }

    public void ToggleAppMute()
    {
        if (!_m.HasAppVolume) return;
        _m.IsAppMuted = !_m.IsAppMuted;
        _appVolume?.SetMute(_m.IsAppMuted);
    }

    // ---------- apply events (UI thread) ----------

    void ApplyAppVolume(bool available, float level, bool muted)
    {
        _m.HasAppVolume = available;
        if (available)
        {
            _m.AppVolumeLevel = Math.Clamp(Math.Round(level * 100), 0, 100);
            _m.IsAppMuted = muted;
        }
        else
        {
            _m.AppVolumeLevel = 0;
            _m.IsAppMuted = false;
        }
    }

    void Apply(MediaSessions e)
    {
        _m.IsAvailable = true;
        _m.IsReady = true;
        SyncSessions(e.List);
        _m.SelectedSessionId = e.SelectedId;
        _selectedAumid = e.SelectedAumid ?? "";
        if (e.SelectedId is null) Clear();
        _m.HasSession = e.SelectedId is not null;
        if (_m.HasSession) _appVolume?.SetTarget(_selectedAumid, _m.AppName);
    }

    void Apply(MediaProps e)
    {
        _m.Title = e.Title;
        _m.Artist = e.Artist;
        _m.Album = e.Album;
        _m.AppName = e.App;
        _m.Artwork = e.Artwork;
        UpdateAlbumAccent(e.Artwork as System.Windows.Media.Imaging.BitmapSource);
        _hasRealTitle = e.HasRealTitle;
        if (_m.HasSession) _appVolume?.SetTarget(_selectedAumid, _m.AppName);
        RequestLyrics();
    }

    void Apply(MediaPlayback e)
    {
        _m.IsPlaying = e.Playing;
        _m.CanPlayPause = e.CanPlayPause;
        _m.CanNext = e.CanNext;
        _m.CanPrevious = e.CanPrevious;
        _canSeekCap = e.CanSeek;
        _rate = e.Rate > 0 ? e.Rate : 1;
        _m.CanSeek = _canSeekCap && _m.HasTimeline;
        RefreshProgress();
        SyncLyrics();
    }

    void Apply(MediaTimeline e)
    {
        _m.Position = e.Position;
        _m.Duration = e.Duration;
        _m.LastTimelineUpdate = e.Updated;
        _m.HasTimeline = e.Duration > TimeSpan.Zero;
        _m.CanSeek = _canSeekCap && _m.HasTimeline;
        RefreshProgress();
        RequestLyrics();
        SyncLyrics();
    }

    void Apply(LyricsLoaded e)
    {
        if (e.CacheKey != _activeTrackKey) return;
        _m.IsLyricsLoading = false;
        _doc = e.Document;
        _m.LyricsLines.Clear();
        _m.CurrentLyricIndex = -1;
        _m.CurrentLyricLine = "";
        _m.NextLyricLine = "";

        if (_doc is null || _doc.Lines.Count == 0)
        {
            _m.HasLyrics = false;
            _m.HasSyncedLyrics = false;
            _m.LyricsSourceText = "";
            _m.LyricsStatusText = e.Status == LyricsStatus.Skipped ? "" : "No lyrics found";
            _lyricTimer.Stop();
            return;
        }

        for (var i = 0; i < _doc.Lines.Count; i++)
        {
            var l = _doc.Lines[i];
            if (!string.IsNullOrWhiteSpace(l.Text)) _m.LyricsLines.Add(new LyricLineItem(l.Time, l.Text, i));
        }
        _m.HasLyrics = _m.LyricsLines.Count > 0;
        _m.HasSyncedLyrics = _doc.IsSynced && _m.HasLyrics;
        _m.LyricsSourceText = _m.HasLyrics ? (_doc.Source ?? "") : "";
        _m.LyricsStatusText = _m.HasSyncedLyrics ? "" : (_m.HasLyrics ? "Plain lyrics (unsynced)" : "No lyrics found");
        SyncLyrics();
    }

    /// <summary>Back to the empty defaults so a closed player does not keep its artwork or lyrics alive.</summary>
    void Clear()
    {
        _m.HasSession = false;
        _m.IsPlaying = false;
        _m.Title = _m.Artist = _m.Album = _m.AppName = "";
        _hasRealTitle = false;
        _m.Artwork = null;
        UpdateAlbumAccent(null);
        _m.Position = _m.Duration = TimeSpan.Zero;
        _m.HasTimeline = _m.CanSeek = false;
        _canSeekCap = false;
        _m.SelectedSessionId = null;
        _selectedAumid = "";
        _m.HasAppVolume = false;
        _m.AppVolumeLevel = 0;
        _m.IsAppMuted = false;
        _appVolume?.SetTarget(null, null);
        ResetLyrics();
        RefreshProgress();
    }

    void ResetLyrics()
    {
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _lyricsCts = null;
        _activeTrackKey = "";
        _doc = null;
        _lyricTimer.Stop();
        _m.LyricsLines.Clear();
        _m.HasLyrics = false;
        _m.HasSyncedLyrics = false;
        _m.IsLyricsLoading = false;
        _m.CurrentLyricIndex = -1;
        _m.CurrentLyricLine = "";
        _m.NextLyricLine = "";
        _m.LyricsSourceText = "";
        _m.LyricsStatusText = "";
    }

    void RequestLyrics(bool force = false)
    {
        if (_ctx.Settings.ReadOnly) return;

        var query = new TrackLookupKey(_m.Title, _m.Artist, _m.Album, _m.Duration, _hasRealTitle, _m.AppName);
        if (!LyricsProvider.IsEligible(query))
        {
            if (_activeTrackKey.Length > 0 || _doc is not null) ResetLyrics();
            return;
        }

        if (!force && query.CacheKey == _activeTrackKey) return;

        ResetLyrics();
        _activeTrackKey = query.CacheKey;
        _m.IsLyricsLoading = true;
        _m.LyricsStatusText = "Searching lyrics...";

        var cts = _lyricsCts = new CancellationTokenSource();
        var online = _cfg.OnlineLyricsEnabled;
        var allowAutoCaptions = _cfg.AllowYouTubeAutoCaptions;
        _ = Task.Run(() => _lyrics.LookupAsync(query, online, cts.Token, allowAutoCaptions), cts.Token);
    }

    void SyncSessions(IReadOnlyList<MediaSessionInfo> list)
    {
        var col = _m.Sessions;
        for (var i = 0; i < list.Count; i++)
        {
            if (i >= col.Count) col.Add(list[i]);
            else if (col[i] != list[i]) col[i] = list[i];
        }
        while (col.Count > list.Count) col.RemoveAt(col.Count - 1);
    }

    // ---------- local progress & lyrics sync ----------

    TimeSpan CurrentPosition()
    {
        if (!_m.HasSession || !_m.HasTimeline) return TimeSpan.Zero;
        var pos = _m.Position;
        if (_m.IsPlaying)
        {
            var dt = DateTimeOffset.Now - _m.LastTimelineUpdate;
            if (dt > TimeSpan.Zero) pos += dt * _rate;
        }
        if (pos > _m.Duration) pos = _m.Duration;
        if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
        return pos;
    }

    void RefreshProgress()
    {
        if (!_m.HasSession || !_m.HasTimeline)
        {
            _m.Progress = 0;
            _m.ElapsedText = _m.DurationText = "0:00";
            return;
        }
        var pos = CurrentPosition();
        var dur = _m.Duration;
        _m.Progress = pos / dur;
        _m.ElapsedText = Fmt(pos);
        _m.DurationText = Fmt(dur);
    }

    void SyncLyrics()
    {
        if (!_m.HasSession || _doc is not { IsSynced: true } doc || doc.Lines.Count == 0)
        {
            _lyricTimer.Stop();
            return;
        }

        var pos = CurrentPosition();
        var idx = LrcParser.FindActiveIndex(doc.Lines, pos);
        if (idx != _m.CurrentLyricIndex)
        {
            _m.CurrentLyricIndex = idx;
            _m.CurrentLyricLine = idx >= 0 ? doc.Lines[idx].Text : "";

            var nextText = "";
            for (var i = idx + 1; i < doc.Lines.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(doc.Lines[i].Text)) { nextText = doc.Lines[i].Text; break; }
            }
            _m.NextLyricLine = nextText;

            foreach (var item in _m.LyricsLines)
            {
                item.IsActive = item.SourceIndex == idx;
                item.IsPast = idx >= 0 && item.SourceIndex < idx;
            }
        }

        // Schedule a single one-shot wake-up for the next timestamp only when someone is looking at synced lyrics.
        var gameLyricsOn = _ctx.Shell.IsGameModeLyricsEnabled;
        var needLive = _m.IsPlaying && _m.HasTimeline && _rate > 0
            && ((_fast && _ctx.Shell.ActiveTab is "home" or "media") || _cfg.ShowLyricsInPill || _cfg.LyricsBarMode != LyricsBarMode.Off || gameLyricsOn);
        if (!needLive || idx + 1 >= doc.Lines.Count)
        {
            _lyricTimer.Stop();
            return;
        }

        var remaining = (doc.Lines[idx + 1].Time - pos).TotalMilliseconds / _rate;
        // Collapsed mode strictly honors the >= 1 s idle rule; expanded Home/Media and active GameMode lyrics get crisp timestamp precision.
        var minMs = _fast ? 50.0 : (gameLyricsOn ? 150.0 : 1000.0);
        var delayMs = Math.Clamp(remaining + 20, minMs, 60_000);
        _lyricTimer.Stop();
        _lyricTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _lyricTimer.Start();
    }

    void UpdateTicker()
    {
        var want = _fast && _m.HasSession && _m.IsPlaying && _m.HasTimeline && _ctx.Shell.ActiveTab is "home" or "media";
        if (want == _ticker.IsEnabled) return;
        if (want) { RefreshProgress(); _ticker.Start(); }
        else _ticker.Stop();
    }

    void UpdateAlbumAccent(System.Windows.Media.Imaging.BitmapSource? artwork)
    {
        var color = ThemeManager.ExtractAlbumAccent(artwork);
        ThemeManager.SetAlbumAccent(color);
        if (color is { } c)
        {
            var b = new System.Windows.Media.SolidColorBrush(c);
            b.Freeze();
            _m.AlbumAccentBrush = b;
        }
        else
        {
            _m.AlbumAccentBrush = null;
        }
        var gs = _ctx.Settings.Get<GeneralSettings>("general");
        if (gs.AdaptiveAlbumAccent) ThemeManager.Apply(gs);
    }

    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}
