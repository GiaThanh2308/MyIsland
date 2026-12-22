using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Shell;

namespace MyIsland.Modules.Notifications;

/// <summary>
/// Notifications that any app or script can post: <c>MyIsland.exe notify</c>, a named pipe, local HTTP (see <see cref="NotifyServer"/>),
/// or Windows chat toast notifications (<see cref="WindowsChatNotificationListener"/>).
/// Priority order on Glance: Game mode &gt; Agent/Priority &gt; Chat Message Popup &gt; Default Glance.
/// </summary>
public sealed partial class NotificationsModule : INotchModule, ICadenceAware, ISnapshotViews, IDisposable
{
    internal const string TabId = "notifications";
    const string SettingsFile = "notifications", HistoryFile = "notifications.history";
    const int MaxItems = 500, MaxTitle = 80, MaxBody = 300, MaxApp = 40, MaxLabel = 24, MaxId = 64, MaxActions = 3;
    /// <summary>Links a button may open. Nothing here can run a program or a file.</summary>
    static readonly string[] Schemes = ["http", "https", "vscode", "vscode-insiders", "cursor", "claude"];

    ModuleContext _ctx = null!;
    NotificationSettings _cfg = null!;
    NotificationLocalSettings _local = null!;
    readonly NotificationsState _st = new();
    readonly Dictionary<string, long> _lastToast = new(StringComparer.OrdinalIgnoreCase);
    NotifyServer? _server;
    WindowsChatNotificationListener? _chatListener;
    CaptureWatch? _micWatch; // only while Quiet during calls is on
    DispatcherTimer? _toastTimer, _ageTimer;
    FrameworkElement? _morphView;
    Sound _sound = null!;
    Note? _transient;       // the toast that is on its timer; waiting notifications show without one
    volatile string _token = "";
    bool _fast, _autoOpened, _openingForError, _saveQueued, _inCall, _toastPaused, _disposed;
    long _toastTotalMs, _toastDeadlineMs, _toastRemainingMs;
    int _chatTestSeq;

    internal NotificationSettings Config => _cfg;
    internal NotificationsState State => _st;
    internal string Token => _token;
    internal bool IsToastPausedForTest => _toastPaused;
    internal long ToastRemainingMsForTest => _toastRemainingMs;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _cfg = ctx.Settings.Get<NotificationSettings>(SettingsFile);
        _cfg.EnsureDefaultChatApps();
        _local = ctx.Settings.Get<NotificationLocalSettings>("notifications.local");
        _st.Muted = _local.Muted;
        _st.ChatPrivacyMode = _cfg.ChatPrivacyMode;

        ctx.QuickActions.Register(new QuickActionDescriptor("notifications.mute", 10,
            () => NotificationMuteViews.Button(this, _st, compact: true), () => NotificationMuteViews.Tray(this, _st)));

        ctx.Tabs.Register(new TabDescriptor(TabId, "Notifications", NotifyIcons.Bell, 50, () => new NotificationsTab(this, _st), () => _st.IsEmpty));
        ctx.Cards.Register(new CardDescriptor("notifications", "Notifications", 60, () => new NotificationsCard(_st, ctx.Shell), DefaultVisible: false));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor("notifications", "Notifications", NotifyIcons.Bell, 60, () => NotificationsSettingsSection.Create(this, _st)));
        _sound = ctx.Sounds.Add("notifications.toast", "New notification", "A notification shows a toast. Turn it on in Settings, Notifications.", "Notification.Default", 10);
        ctx.Segments.Register(new SegmentDescriptor("notifications.pill", SegmentSlot.PillRight, 5, () => NotificationSegments.Unread(_st)));
        _morphView = NotificationSegments.MorphAlert(_st, ActivateMorphToast, DismissTransientToast, Invoke, SyncMorphShell);
        ctx.Segments.Register(new SegmentDescriptor("notifications.game", SegmentSlot.GameBar, 15, () => NotificationSegments.Unread(_st),
            "Notifications", "Unread count, only while something is unread."));
        ctx.Search.Register(new SearchSource("notifications", "Notifications", NotifyIcons.Bell, 40, q => _st.Items
            .Where(n => n.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || n.Body.Contains(q, StringComparison.OrdinalIgnoreCase) || n.App.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(n => new SearchHit(n.Title, n.Meta, () => ctx.Shell.SelectTab(TabId)))));
        ctx.Shell.TabChanged += OnTabChanged;
        ctx.Shell.IslandHoverChanged += OnIslandHoverChanged;
        ctx.Bus.Subscribe<ChatNotificationEvent>(OnChatNotification);

        if (ctx.Settings.ReadOnly) { Seed(); return; } // snapshot run: demo data, no servers or OS toast listeners
        // Early module: the pill needs only the registrations. History and servers wait for the first idle moment.
        ctx.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Start);
    }

    void Start()
    {
        if (_disposed) return;
        Load();
        ApplyQuiet();
        _server = new NotifyServer(HandleAsync, () => _token,
            s => _ctx.Bus.Run(() => _st.PipeStatus = s), s => _ctx.Bus.Run(() => _st.HttpStatus = s));
        _server.StartPipe();
        _chatListener = new WindowsChatNotificationListener(
            _ctx.Bus,
            () => _cfg.ChatApps,
            () => _cfg.ChatPopupEnabled,
            () => _cfg.ShowAllWindowsNotifications,
            () => _cfg.ChatPrivacyMode,
            _ctx.Dispatcher,
            () => _cfg.SuppressWindowsChatBanner,
            () => _cfg.SuppressZaloNativePopup,
            isDebugLogging: () => _cfg.ChatDebugLogging);
        _chatListener.Start();
        Task.Run(() =>
        {
            _token = NotifyToken.Get();
            _server.SetHttp(_cfg.HttpEnabled, _cfg.HttpPort);
        });
    }

    public void SetCadence(Cadence cadence)
    {
        var opened = cadence == Cadence.Fast && !_fast;
        _fast = cadence == Cadence.Fast;
        if (!_fast) _autoOpened = false;
        // Relative times only move while the panel is open.
        if (_fast)
        {
            if (_ageTimer is null)
            {
                _ageTimer = new DispatcherTimer(DispatcherPriority.Background, _ctx.Dispatcher) { Interval = TimeSpan.FromSeconds(30) };
                _ageTimer.Tick += (_, _) => RefreshAges();
            }
            if (opened) RefreshAges();
            _ageTimer.Start();
        }
        else _ageTimer?.Stop();
        MarkReadIfVisible();
    }

    // ---------- Windows chat toast events (UI thread) ----------

    internal void OnChatNotification(ChatNotificationEvent ev)
    {
        if (!_cfg.ChatPopupEnabled)
        {
            if (_cfg.ChatDebugLogging && WindowsChatNotificationListener.IsDebugTargetApp(ev.AppId, ev.AppName, ev.RawAppId, null))
                Log.Info($"[ChatDebug] Stage=ui | Decision=REJECTED | Reason=chat_popup_disabled | AppId={ev.AppId} | RawAppId={ev.RawAppId} | Id={ev.DedupeId}");
            return;
        }

        var rule = _cfg.ChatApps.FirstOrDefault(r => string.Equals(r.Id, ev.AppId, StringComparison.OrdinalIgnoreCase));
        if (!_cfg.ShowAllWindowsNotifications && rule is not { Enabled: true })
        {
            if (_cfg.ChatDebugLogging && WindowsChatNotificationListener.IsDebugTargetApp(ev.AppId, ev.AppName, ev.RawAppId, null))
                Log.Info($"[ChatDebug] Stage=ui | Decision=REJECTED | Reason=rule_disabled_or_missing | AppId={ev.AppId} | RawAppId={ev.RawAppId} | Id={ev.DedupeId}");
            return;
        }

        var sender = Clean(ev.Sender, MaxTitle);
        if (sender.Length == 0) sender = ev.AppName;
        var body = Clean(ev.Message, MaxBody, multiline: true);

        var note = new Note
        {
            Id = ev.DedupeId,
            App = Clean(ev.AppName, MaxApp),
            Title = sender,
            Body = body,
            Level = NoteLevel.Info,
            IconSpec = ev.IconPath,
            Icon = ev.DirectIcon,
            Glyph = NotifyIcons.Glyphs["chat"],
            IsChatMessage = true,
            ChatAppId = ev.AppId,
            ChatAccentHex = ev.AccentHex,
            Priority = GlancePriority.ChatPopup,
            Created = ev.ArrivalTime.LocalDateTime,
        };

        Post(note, Math.Clamp(_cfg.ChatPopupSeconds, 3, 10));

        if (note.Icon is null)
        {
            var iconSpec = ev.IconPath;
            var rawAppId = ev.RawAppId;
            var appId = ev.AppId;
            var appName = ev.AppName;
            var exePath = ev.ExePath;
            var terms = rule?.MatchTerms.ToArray();
            var isChatBrand = NotificationFormatter.IsChatBrand(note.Brand);
            if (!string.IsNullOrWhiteSpace(iconSpec))
            {
                _ = Task.Run(async () =>
                {
                    if (await NotifyIcons.LoadAsync(iconSpec) is { } img)
                    {
                        _ctx.Bus.Run(() =>
                        {
                            note.HasSenderAvatar = true;
                            note.Icon = img;
                        });
                    }
                    else if (!isChatBrand && await NotifyIcons.ResolveChatIconAsync(null, rawAppId, appId, appName, exePath, terms) is { } appImg)
                    {
                        _ctx.Bus.Run(() => note.Icon = appImg);
                    }
                });
            }
            else if (!isChatBrand)
            {
                _ = Task.Run(async () =>
                {
                    if (await NotifyIcons.ResolveChatIconAsync(null, rawAppId, appId, appName, exePath, terms) is { } appImg)
                        _ctx.Bus.Run(() => note.Icon = appImg);
                });
            }
        }
    }

    // ---------- requests (thread pool) ----------

    /// <summary>Validates a request and hands it to the UI thread. A waiting request returns when it is answered, dismissed, timed out or its sender left.</summary>
    async Task<Reply> HandleAsync(NotifyRequest r, Func<Task> gone)
    {
        if (string.Equals(r.Op, "dismiss", StringComparison.OrdinalIgnoreCase))
        {
            var target = Clean(r.Id, MaxId);
            if (target.Length == 0) throw new NotifyException("dismiss needs an id.");
            _ctx.Bus.Run(() => { if (Find(target) is { } n) Dismiss(n); });
            return Reply.Ok(target);
        }
        if (!string.IsNullOrEmpty(r.Op) && !string.Equals(r.Op, "notify", StringComparison.OrdinalIgnoreCase)) throw new NotifyException($"Unknown op '{r.Op}'.");

        var title = Clean(r.Title, MaxTitle);
        if (title.Length == 0) throw new NotifyException("title is required.");
        if (r.Actions?.Count > MaxActions) throw new NotifyException($"At most {MaxActions} actions.");
        var level = NoteLevel.Info;
        if (!string.IsNullOrWhiteSpace(r.Level) && !Enum.TryParse(r.Level.Trim(), true, out level)) throw new NotifyException("level must be info, success, warning or error.");
        var id = Clean(r.Id, MaxId);
        var app = Clean(r.App, MaxApp);
        var icon = r.Icon?.Trim();
        var note = new Note
        {
            Id = id.Length > 0 ? id : Guid.NewGuid().ToString("N")[..12],
            App = app.Length > 0 ? app : "MyIsland",
            Title = title,
            Body = Clean(r.Body, MaxBody, multiline: true),
            Level = level,
            IconSpec = string.IsNullOrEmpty(icon) ? null : icon,
            Glyph = icon is not null && NotifyIcons.Glyphs.TryGetValue(icon, out var g) ? g : NotifyIcons.LevelGlyph(level),
            Priority = r.Wait || level == NoteLevel.Error ? GlancePriority.AgentPriority : GlancePriority.Default,
        };

        var actions = new List<NoteAction>();
        foreach (var a in r.Actions ?? [])
        {
            var label = Clean(a.Label, MaxLabel);
            if (label.Length == 0) throw new NotifyException("Every action needs a label.");
            string? url = null;
            nint hwnd = 0;
            if (!string.IsNullOrWhiteSpace(a.Url))
            {
                if (!Uri.TryCreate(a.Url.Trim(), UriKind.Absolute, out var u) || !Schemes.Contains(u.Scheme))
                    throw new NotifyException($"Action '{label}': only {string.Join(", ", Schemes)} links are allowed.");
                url = u.AbsoluteUri;
            }
            else if (a.FocusPid is { } pid)
            {
                // Resolved now: the sender (a hook, a script) is usually gone by the time the button is clicked.
                hwnd = WindowFinder.Find(pid);
                if (hwnd == 0) continue; // nothing to bring forward: no button
            }
            else if (!r.Wait) throw new NotifyException($"Action '{label}' needs a url or a focusPid, or the request must wait.");
            var actionId = Clean(a.Id, MaxId);
            actions.Add(new NoteAction { Owner = note, Id = actionId.Length > 0 ? actionId : label, Label = label, Url = url, Hwnd = hwnd });
        }
        note.Actions = actions;
        note.Icon = await NotifyIcons.LoadAsync(note.IconSpec);
        note.HasSenderAvatar = note.Icon is not null && NotificationFormatter.IsChatBrand(note.Brand) && NotifyIcons.IsImageFileSpec(note.IconSpec);

        TaskCompletionSource<WaitResult>? waiter = null;
        if (r.Wait)
        {
            waiter = note.Waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            note.Pending = true;
            note.Status = "Waiting for your answer";
        }
        var ttl = r.Ttl;
        _ctx.Bus.Run(() => Post(note, ttl));
        if (waiter is null) return Reply.Ok(note.Id);

        using var cts = new CancellationTokenSource();
        var left = gone();
        var seconds = r.Timeout is > 0 ? Math.Min(r.Timeout.Value, 86400) : 0;
        var timeout = Task.Delay(seconds > 0 ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan, cts.Token);
        var first = await Task.WhenAny(waiter.Task, left, timeout);
        cts.Cancel();
        if (first != waiter.Task)
        {
            var status = first == left ? "Sender stopped waiting" : "Timed out";
            waiter.TrySetResult(new WaitResult("timeout"));
            _ctx.Bus.Run(() => Close(note, status));
        }
        var result = await waiter.Task;
        return Reply.Ok(note.Id, result.Result, result.Action);
    }

    /// <summary>Trimmed, capped and free of control characters, so a sender cannot break the layout.</summary>
    static string Clean(string? s, int max, bool multiline = false)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Trim();
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var c in s)
        {
            if (sb.Length == max) { sb[^1] = '…'; break; }
            if (c == '\r') continue;
            sb.Append(c == '\n' && multiline ? '\n' : char.IsControl(c) ? ' ' : c);
        }
        return sb.ToString();
    }

    // ---------- history (UI thread) ----------

    Note? Find(string id) => _st.Items.FirstOrDefault(n => n.Id == id);
    bool IsMuted(string app) => _cfg.MutedApps.Contains(app, StringComparer.OrdinalIgnoreCase);
    bool TabVisible => _fast && _ctx.Shell.ActiveTab == TabId;
    static GlancePriority EffectivePriority(Note n) => n.Pending ? GlancePriority.AgentPriority : n.IsChatMessage ? GlancePriority.ChatPopup : n.Priority;

    void Post(Note n, double? ttl)
    {
        if (Find(n.Id) is { } old)
        {
            Close(old, "", new WaitResult("dismissed"));
            _st.Items.Remove(old);
            if (_transient == old) _transient = null;
        }
        var muted = IsMuted(n.App);
        n.AlertSuppressed = _st.Muted;
        n.Read = muted || (TabVisible && !_autoOpened);
        _st.Items.Insert(0, n);
        Prune();
        Changed();
        var quiet = muted || _inCall || _st.Muted;
        if (!quiet) Toast(n, ttl);
        UpdateToast();
        if (quiet || n.Level != NoteLevel.Error || !_cfg.OpenOnError || _fast) return;
        // An error opens the panel (never in game mode, never over what the user is doing in an open panel). It stays unread
        // until the pointer reaches the list, so an error nobody saw still shows in the pill after the panel closes again.
        _autoOpened = true;
        _openingForError = true;
        try
        {
            if (!_ctx.Shell.TryOpenPanel(TabId, (int)(Math.Clamp(ttl ?? _cfg.ToastSeconds, 5, 60) * 1000)))
                _autoOpened = false;
        }
        finally
        {
            _openingForError = false;
        }
    }

    void Toast(Note n, double? ttl)
    {
        if (n.Pending)
        {
            _transient = null;
            _toastTotalMs = 0;
            _toastRemainingMs = 0;
            _toastPaused = false;
            _st.ChatBurstCount = 0;
            _toastTimer?.Stop();
            return; // stays up until answered: UpdateToast picks it
        }

        // Priority guard: never let a lower-priority popup overwrite an active Agent/Priority alert.
        if (_st.Toast is { } current && EffectivePriority(current) > EffectivePriority(n))
            return;

        var seconds = n.IsChatMessage
            ? Math.Clamp(ttl ?? _cfg.ChatPopupSeconds, 3, 10)
            : Math.Clamp(ttl ?? _cfg.ToastSeconds, 0, 60);
        if (seconds <= 0) return;

        var now = Environment.TickCount64;
        if (!n.IsChatMessage)
        {
            // One non-chat toast per app per second; the rest of a burst goes straight to the history.
            if (_lastToast.TryGetValue(n.App, out var last) && now - last < 1000 && _st.Toast?.Id != n.Id) return;
            if (_lastToast.Count > 64) _lastToast.Clear();
            _lastToast[n.App] = now;
            _st.ChatBurstCount = 0;
        }
        else
        {
            if (_transient is { IsChatMessage: true } prev && prev.Id != n.Id)
                _st.ChatBurstCount++;
            else if (_transient is not { IsChatMessage: true })
                _st.ChatBurstCount = 0;
        }

        _transient = n;
        if (_cfg.Sound) _ctx.Sounds.Play(_sound);
        if (_toastTimer is null)
        {
            _toastTimer = new DispatcherTimer(DispatcherPriority.Background, _ctx.Dispatcher);
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                _transient = null;
                _toastTotalMs = 0;
                _toastRemainingMs = 0;
                _toastPaused = false;
                _st.ChatBurstCount = 0;
                UpdateToast();
            };
        }

        _toastTotalMs = (long)(seconds * 1000);
        _toastRemainingMs = _toastTotalMs;
        if (_ctx.Shell.IsIslandHovered)
        {
            _toastTimer.Stop();
            _toastPaused = true;
            return;
        }

        _toastPaused = false;
        _toastDeadlineMs = now + _toastRemainingMs;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(_toastRemainingMs);
        _toastTimer.Start();
    }

    internal void OnIslandHoverChanged(bool hovered)
    {
        if (_transient is null) return;
        if (hovered)
        {
            if (_toastTimer?.IsEnabled == true)
            {
                _toastRemainingMs = Math.Max(500, _toastDeadlineMs - Environment.TickCount64);
                _toastTimer.Stop();
                _toastPaused = true;
                _ctx.Shell.UpdateMorphAlertCountdown(paused: true, _toastRemainingMs);
            }
        }
        else if (_toastPaused)
        {
            _toastPaused = false;
            _toastDeadlineMs = Environment.TickCount64 + _toastRemainingMs;
            _toastTimer!.Interval = TimeSpan.FromMilliseconds(_toastRemainingMs);
            _toastTimer.Start();
            _ctx.Shell.UpdateMorphAlertCountdown(paused: false, _toastRemainingMs);
        }
    }

    internal void DismissTransientToast(Note n)
    {
        if (_transient != n && _st.Toast != n) return;
        if (n.Pending && _transient != n)
        {
            n.AlertSuppressed = true;
            UpdateToast();
            return;
        }
        _toastTimer?.Stop();
        _transient = null;
        _toastTotalMs = 0;
        _toastRemainingMs = 0;
        _toastPaused = false;
        _st.ChatBurstCount = 0;
        UpdateToast();
    }

    internal void ActivateMorphToast(Note n)
    {
        if (n.IsChatMessage)
        {
            ActivateChatPopup(n);
            return;
        }
        n.Read = true;
        if (!n.Pending) DismissTransientToast(n);
        Changed();
        _ctx.Shell.OpenPanelWithKeyboard(TabId);
    }

    internal void ActivateChatPopup(Note n)
    {
        var rule = _cfg.ChatApps.FirstOrDefault(r => string.Equals(r.Id, n.ChatAppId, StringComparison.OrdinalIgnoreCase));
        WindowFinder.FocusChatApp(n.ChatAppId, n.App, rule?.MatchTerms);
        n.Read = true;
        DismissTransientToast(n);
        Changed();
    }

    void RefreshAges()
    {
        foreach (var n in _st.Items) n.RefreshMeta();
    }

    /// <summary>A notification waiting for an answer shows even during a call: someone is blocked on it.</summary>
    void UpdateToast()
    {
        var pending = _st.Muted ? null : _st.Items.FirstOrDefault(n => n.Pending && !n.AlertSuppressed && !IsMuted(n.App));
        _st.Toast = _st.Muted ? null : pending ?? _transient;
        SyncMorphShell();
    }

    void SyncMorphShell()
    {
        if (_morphView is null) return;
        var toast = _st.Toast;
        if (toast is null)
        {
            _ctx.Shell.SetMorphAlert(null);
            return;
        }

        var accent = NotificationFormatter.ResolveMorphAccentHex(toast.Brand, toast.ChatAccentHex);
        var totalMs = toast.Pending ? 0 : _toastTotalMs;
        var remMs = toast.Pending ? 0 : _toastRemainingMs;
        var paused = !toast.Pending && _toastPaused;
        _ctx.Shell.SetMorphAlert(new MorphAlertRequest(_morphView, accent, totalMs, remMs, paused));
    }

    internal void SetMuted(bool muted)
    {
        if (_st.Muted == muted) return;
        _st.Muted = _local.Muted = muted;
        if (muted)
        {
            _transient = null;
            _toastTotalMs = 0;
            _toastRemainingMs = 0;
            _toastPaused = false;
            _st.ChatBurstCount = 0;
            _toastTimer?.Stop();
            // Returning from mute never resurrects old waiting alerts. Answers remain available in history.
            foreach (var note in _st.Items) note.AlertSuppressed = true;
        }
        _ctx.Settings.Save("notifications.local", _local);
        UpdateToast();
    }

    /// <summary>Starts or stops watching the microphone to match the Quiet during calls setting.</summary>
    internal void ApplyQuiet()
    {
        if (_cfg.QuietDuringCalls)
        {
            if (_micWatch is not null) return;
            CaptureWatch w = null!;
            // A late report from a watcher that was turned off in the meantime is ignored.
            w = _micWatch = new CaptureWatch(CaptureWatch.Microphone, apps => _ctx.Bus.Run(() => { if (_micWatch == w) SetCall(apps); }));
        }
        else
        {
            _micWatch?.Dispose();
            _micWatch = null;
            SetCall([]);
        }
    }

    void SetCall(IReadOnlyList<string> apps)
    {
        _inCall = apps.Count > 0;
        _st.QuietStatus = _inCall ? $"Quiet now: {string.Join(", ", apps)} {(apps.Count == 1 ? "is" : "are")} using the microphone." : "";
        if (_inCall)
        {
            _transient = null;
            _toastTotalMs = 0;
            _toastRemainingMs = 0;
            _toastPaused = false;
            _st.ChatBurstCount = 0;
            _toastTimer?.Stop();
        }
        UpdateToast();
    }

    /// <summary>Ends a wait: the sender gets <paramref name="result"/> (unless it already left) and the answer-only buttons go away.</summary>
    void Close(Note n, string status, WaitResult? result = null)
    {
        if (!n.Pending) return;
        var delivered = result is null || n.Waiter?.TrySetResult(result) == true;
        n.Waiter = null;
        n.Pending = false;
        n.Status = delivered ? status : "Expired";
        n.Actions = n.Actions.Where(a => !a.AnswersOnly).ToList();
        Changed();
        UpdateToast();
    }

    internal void Invoke(NoteAction a)
    {
        var n = a.Owner;
        if (a.Url is { } url)
            Task.Run(() =>
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception ex) { Log.Warn($"Opening '{url}' failed", ex); }
            });
        else if (a.Hwnd != 0) WindowFinder.Focus(a.Hwnd);
        Close(n, $"Answered: {a.Label}", new WaitResult("clicked", a.Id));
        n.Read = true;
        if (_transient == n) { _toastTimer?.Stop(); _transient = null; _toastTotalMs = 0; _toastRemainingMs = 0; _toastPaused = false; _st.ChatBurstCount = 0; }
        Changed();
        UpdateToast();
        if (!a.AnswersOnly) _ctx.Shell.ClosePanel();
    }

    internal void Dismiss(Note n)
    {
        Close(n, "", new WaitResult("dismissed"));
        _st.Items.Remove(n);
        if (_transient == n) { _toastTimer?.Stop(); _transient = null; _toastTotalMs = 0; _toastRemainingMs = 0; _toastPaused = false; _st.ChatBurstCount = 0; }
        Changed();
        UpdateToast();
    }

    /// <summary>Clears the history. Notifications that still wait for an answer stay.</summary>
    internal void Clear()
    {
        for (var i = _st.Items.Count - 1; i >= 0; i--) if (!_st.Items[i].Pending) _st.Items.RemoveAt(i);
        _toastTimer?.Stop();
        _transient = null;
        _toastTotalMs = 0;
        _toastRemainingMs = 0;
        _toastPaused = false;
        _st.ChatBurstCount = 0;
        Changed();
        UpdateToast();
    }

    internal void OnTabChanged(string id)
    {
        if (id == TabId && !_openingForError)
        {
            _autoOpened = false;
            MarkAllRead();
        }
        else
        {
            MarkReadIfVisible();
        }
    }

    /// <summary>The pointer reached the list: whatever an automatic open showed has now been seen.</summary>
    internal void Seen()
    {
        _autoOpened = false;
        MarkReadIfVisible();
    }

    void MarkAllRead()
    {
        if (!_st.HasUnread) return;
        foreach (var n in _st.Items) n.Read = true;
        Changed();
    }

    void MarkReadIfVisible()
    {
        if (!TabVisible || _autoOpened || !_st.HasUnread) return;
        MarkAllRead();
    }

    /// <summary>Drops what is older than the retention period, then the oldest beyond the cap. Waiting notifications stay.</summary>
    void Prune()
    {
        var items = _st.Items;
        var cutoff = DateTime.Now.AddDays(-Math.Max(1, _cfg.RetentionDays));
        var extra = items.Count - MaxItems;
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i].Pending || (items[i].Created >= cutoff && extra <= 0)) continue;
            items.RemoveAt(i);
            extra--;
        }
    }

    void Changed()
    {
        _st.Recount();
        if (_saveQueued || _ctx.Settings.ReadOnly) return;
        _saveQueued = true; // one write per burst
        _ctx.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _saveQueued = false;
            _ctx.Settings.Save(HistoryFile, new NotificationHistory { Items = _st.Items.Select(Saved).ToList() });
        });
    }

    static SavedNote Saved(Note n) => new()
    {
        Id = n.Id, App = n.App, Title = n.Title, Body = n.Body, Icon = n.IconSpec, Level = n.Level, Created = n.Created, Read = n.Read,
        Status = n.Status, Pending = n.Pending, IsChatMessage = n.IsChatMessage, ChatAppId = n.ChatAppId, ChatAccentHex = n.ChatAccentHex,
        Actions = n.Actions.Where(a => a.Url is not null).Select(a => new NotifyAction { Id = a.Id, Label = a.Label, Url = a.Url }).ToList(),
    };

    internal void Load()
    {
        foreach (var s in _ctx.Settings.Get<NotificationHistory>(HistoryFile).Items)
        {
            if (string.IsNullOrEmpty(s.Id) || string.IsNullOrEmpty(s.Title)) continue;
            var note = new Note
            {
                Id = s.Id, App = s.App, Title = s.Title, Body = s.Body ?? "", Level = s.Level, Created = s.Created, IconSpec = s.Icon,
                Glyph = s.Icon is not null && NotifyIcons.Glyphs.TryGetValue(s.Icon, out var g) ? g : NotifyIcons.LevelGlyph(s.Level),
                Read = true, // Historical items from previous sessions must never inflate the startup bell badge.
                Status = s.Pending ? "Expired" : s.Status ?? "", // its sender did not survive the restart
                IsChatMessage = s.IsChatMessage,
                ChatAppId = s.ChatAppId ?? "",
                ChatAccentHex = s.ChatAccentHex ?? "",
                Priority = s.IsChatMessage ? GlancePriority.ChatPopup : GlancePriority.Default,
            };
            note.Actions = (s.Actions ?? []).Where(a => a.Url is not null && a.Label is not null)
                .Select(a => new NoteAction { Owner = note, Id = a.Id ?? a.Label!, Label = a.Label!, Url = a.Url }).ToList();
            _st.Items.Add(note);
        }
        Prune();
        _st.Recount();

        var byIcon = _st.Items.Where(n => n.IconSpec is not null).GroupBy(n => n.IconSpec!).Select(g => g.ToList()).ToList();
        if (byIcon.Count == 0) return;
        Task.Run(async () =>
        {
            foreach (var notes in byIcon)
            {
                var spec = notes[0].IconSpec;
                if (await NotifyIcons.LoadAsync(spec) is { } img)
                {
                    var isImg = NotifyIcons.IsImageFileSpec(spec);
                    _ctx.Bus.Run(() =>
                    {
                        foreach (var n in notes)
                        {
                            if (isImg && NotificationFormatter.IsChatBrand(n.Brand))
                                n.HasSenderAvatar = true;
                            n.Icon = img;
                        }
                    });
                }
            }
        });
    }

    // ---------- settings (UI thread) ----------

    internal void SaveSettings()
    {
        _cfg.ChatPopupSeconds = Math.Clamp(_cfg.ChatPopupSeconds, 3, 10);
        _st.ChatPrivacyMode = _cfg.ChatPrivacyMode;
        _ctx.Settings.Save(SettingsFile, _cfg);
        _chatListener?.ApplySettings();
        Prune();
        Changed();
        UpdateToast();
    }

    internal void ApplyHttp()
    {
        _ctx.Settings.Save(SettingsFile, _cfg);
        _server?.SetHttp(_cfg.HttpEnabled, _cfg.HttpPort);
    }

    /// <summary>A new token: everything that posts over HTTP needs it from now on.</summary>
    internal void RenewToken() { if (!_ctx.Settings.ReadOnly) _token = NotifyToken.Get(renew: true); } // snapshot run: never the credential store

    internal void SendTest() => Post(new Note { Id = "myisland-test", App = "MyIsland", Title = "Test notification", Body = "This is what a notification looks like.", Glyph = NotifyIcons.Bell }, null);

    internal void SendChatTest()
    {
        var samples = new (string AppId, string App, string Hex, string Title, string Body, bool WithAvatar)[]
        {
            ("messenger", "Messenger", "#0084FF", "Messenger", "cr7 đến thần đằng Cầu Lông: Bn tôi đâu r", false),
            ("zalo", "Zalo", "#0068FF", "Minh Anh", "Chiều nay 5h họp nhé", false),
            ("discord", "Discord", "#5865F2", "Hoàng Nam", "Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé.", true),
        };
        var idx = _chatTestSeq++ % samples.Length;
        var s = samples[idx];
        var note = new Note
        {
            Id = $"chat-test-{_chatTestSeq}",
            App = s.App,
            Title = s.Title,
            Body = s.Body,
            Glyph = NotifyIcons.Glyphs["chat"],
            IsChatMessage = true,
            ChatAppId = s.AppId,
            ChatAccentHex = s.Hex,
            HasSenderAvatar = s.WithAvatar,
            Icon = s.WithAvatar ? CreateDemoAvatar() : null,
            Priority = GlancePriority.ChatPopup,
        };
        Post(note, Math.Clamp(_cfg.ChatPopupSeconds, 3, 10));
    }

    public void Dispose()
    {
        _disposed = true;
        _chatListener?.Dispose();
        _chatListener = null;
        _micWatch?.Dispose();
        _micWatch = null;
        _toastTimer?.Stop();
        _ageTimer?.Stop();
    }

    // ---------- snapshot demo data ----------

    void Seed()
    {
        _st.PipeStatus = $@"Listening on \\.\pipe\{Wire.PipeName}";
        _st.HttpStatus = $"Listening on http://127.0.0.1:{_cfg.HttpPort}";
        _token = "0123456789abcdef0123456789abcdef0123456789abcdef";

        var messenger = new Note
        {
            Id = "demo-msg",
            App = "Messenger",
            Title = "Messenger",
            Body = "cr7 đến thần đằng Cầu Lông: Bn tôi đâu r",
            Glyph = NotifyIcons.Glyphs["chat"],
            Created = DateTime.Today.AddHours(17).AddMinutes(23),
            Read = false,
            IsChatMessage = true,
            ChatAppId = "messenger",
            ChatAccentHex = "#0084FF",
            Priority = GlancePriority.ChatPopup,
        };
        var zalo = new Note
        {
            Id = "demo-zalo",
            App = "Zalo",
            Title = "Minh Anh",
            Body = "Chiều nay 5h họp nhé",
            Glyph = NotifyIcons.Glyphs["chat"],
            Created = DateTime.Today.AddHours(17).AddMinutes(18),
            Read = false,
            IsChatMessage = true,
            ChatAppId = "zalo",
            ChatAccentHex = "#0068FF",
            Priority = GlancePriority.ChatPopup,
        };
        var discord = new Note
        {
            Id = "demo-discord",
            App = "Discord",
            Title = "Hoàng Nam",
            Body = "Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé.",
            Glyph = NotifyIcons.Glyphs["chat"],
            Created = DateTime.Today.AddHours(16).AddMinutes(45),
            Read = true,
            IsChatMessage = true,
            ChatAppId = "discord",
            ChatAccentHex = "#5865F2",
            HasSenderAvatar = true,
            Icon = CreateDemoAvatar(),
            Priority = GlancePriority.ChatPopup,
        };
        var ask = new Note
        {
            Id = "demo-1",
            App = "Claude Code",
            Title = "Permission needed",
            Body = "Run the test suite in F:\\Code\\app?",
            Glyph = NotifyIcons.Glyphs["chat"],
            Created = DateTime.Today.AddHours(9).AddMinutes(41),
            Pending = true,
            Status = "Waiting for your answer",
            Priority = GlancePriority.AgentPriority,
        };
        ask.Actions = [new NoteAction { Owner = ask, Id = "approve", Label = "Approve" }, new NoteAction { Owner = ask, Id = "deny", Label = "Deny" }];
        var build = new Note
        {
            Id = "demo-2",
            App = "Build",
            Title = "Build finished",
            Body = "142 tests passed in 38 s.",
            Level = NoteLevel.Success,
            Glyph = NotifyIcons.LevelGlyph(NoteLevel.Success),
            Created = DateTime.Today.AddHours(9).AddMinutes(35),
            Read = true,
        };
        build.Actions = [new NoteAction { Owner = build, Id = "open", Label = "Open report", Url = "https://example.com/" }];
        var deploy = new Note
        {
            Id = "demo-3",
            App = "Deploy",
            Title = "Deploy to production failed",
            Body = "Health check timed out after 60 s.",
            Level = NoteLevel.Error,
            Glyph = NotifyIcons.LevelGlyph(NoteLevel.Error),
            Created = DateTime.Today.AddHours(9).AddMinutes(12),
            Read = true,
        };

        foreach (var n in new[] { messenger, zalo, discord, ask, build, deploy }) _st.Items.Add(n);
        _st.Recount();
        UpdateToast();
        _ctx.Demos.Register(new DemoState("notifications.idle", "idle", 10, () =>
        {
            var prev = _st.Toast;
            var prevBurst = _st.ChatBurstCount;
            _st.ChatBurstCount = 0;
            _st.Toast = null;
            SyncMorphShell();
            return () =>
            {
                _st.ChatBurstCount = prevBurst;
                _st.Toast = prev;
                SyncMorphShell();
            };
        }));
        _ctx.Demos.Register(new DemoState("notifications.chat", "chat", 10, () =>
        {
            var prev = _st.Toast;
            var prevBurst = _st.ChatBurstCount;
            var prevTotal = _toastTotalMs;
            var prevRem = _toastRemainingMs;
            var prevPaused = _toastPaused;
            _toastTotalMs = 5000;
            _toastRemainingMs = 3600;
            _toastPaused = true;
            _st.ChatBurstCount = 2;
            _st.Toast = discord;
            SyncMorphShell();
            return () =>
            {
                _toastTotalMs = prevTotal;
                _toastRemainingMs = prevRem;
                _toastPaused = prevPaused;
                _st.ChatBurstCount = prevBurst;
                _st.Toast = prev;
                SyncMorphShell();
            };
        }));
        _ctx.Demos.Register(new DemoState("notifications.waiting", "waiting", 10, () =>
        {
            var prev = _st.Toast;
            _st.Toast = null;
            SyncMorphShell();
            return () =>
            {
                _st.Toast = prev;
                SyncMorphShell();
            };
        }));
    }

    public void RenderSnapshots(Action<FrameworkElement, string> save)
    {
        var prevToast = _st.Toast;
        var prevBurst = _st.ChatBurstCount;

        void CapturePopup(Note demoNote, int burstCount, string name)
        {
            var demoSt = new NotificationsState { Toast = demoNote, ChatBurstCount = burstCount };
            var morphView = NotificationSegments.MorphAlert(demoSt);
            var barColor = NotificationFormatter.ResolveMorphAccentHex(demoNote.Brand, demoNote.ChatAccentHex);
            var barBrush = Theme.ThemeManager.TryParseHex(barColor, out var c)
                ? CreateFrozenBrush(c)
                : (System.Windows.Media.Brush)Application.Current.FindResource("AccentBrush");

            morphView.Measure(new Size(NotchWindow.MorphMaxW - 2, double.PositiveInfinity));
            var targetW = Math.Clamp(Math.Ceiling(morphView.DesiredSize.Width + 2), NotchWindow.MorphMinW, NotchWindow.MorphMaxW);
            morphView.Measure(new Size(targetW - 2, double.PositiveInfinity));
            var targetH = Math.Max(NotchWindow.MorphMinH, Math.Ceiling(morphView.DesiredSize.Height + 2));

            var innerW = targetW - 2;
            var innerH = targetH - 2;
            var clip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, innerW, innerH), NotchWindow.MorphCornerR - 1, NotchWindow.MorphCornerR - 1);
            clip.Freeze();

            var bar = new System.Windows.Controls.Border
            {
                Height = 2,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = barBrush,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0, 0.5),
                RenderTransform = new System.Windows.Media.ScaleTransform(demoNote.Pending ? 0 : 0.72, 1),
                Visibility = demoNote.Pending ? Visibility.Collapsed : Visibility.Visible,
            };
            var rim = new System.Windows.Controls.Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0),
                IsHitTestVisible = false,
            };
            rim.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "SpecularRimBrush");

            var layer = new System.Windows.Controls.Grid { Clip = clip };
            layer.Children.Add(rim);
            layer.Children.Add(morphView);
            layer.Children.Add(bar);

            var host = new System.Windows.Controls.Border
            {
                Width = targetW,
                Height = targetH,
                CornerRadius = new CornerRadius(NotchWindow.MorphCornerR),
                BorderThickness = new Thickness(1),
                Child = layer,
            };
            host.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SurfaceBrush");
            host.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "StrokeBrush");

            var win = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = 0,
                Content = host,
            };
            win.Show();
            try
            {
                win.UpdateLayout();
                save((FrameworkElement)win.Content, name);
            }
            finally
            {
                win.Close();
            }
        }

        static System.Windows.Media.SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color c)
        {
            var b = new System.Windows.Media.SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        try
        {
            var msgNote = _st.Items.FirstOrDefault(i => i.Id == "demo-msg") ?? new Note
            {
                Id = "snap-msg",
                App = "Messenger",
                Title = "Messenger",
                Body = "cr7 đến thần đằng Cầu Lông: Bn tôi đâu r",
                IsChatMessage = true,
                ChatAppId = "messenger",
                ChatAccentHex = "#0084FF",
                Priority = GlancePriority.ChatPopup,
                Created = DateTime.Now,
            };
            CapturePopup(msgNote, 2, "notifications-popup-messenger");

            var discordNote = _st.Items.FirstOrDefault(i => i.Id == "demo-discord") ?? new Note
            {
                Id = "snap-discord",
                App = "Discord",
                Title = "Hoàng Nam",
                Body = "Đã đẩy bản cập nhật nhánh main, mọi người pull về test nhé.",
                IsChatMessage = true,
                ChatAppId = "discord",
                ChatAccentHex = "#5865F2",
                HasSenderAvatar = true,
                Icon = CreateDemoAvatar(),
                Priority = GlancePriority.ChatPopup,
                Created = DateTime.Today.AddHours(16).AddMinutes(45),
            };
            CapturePopup(discordNote, 0, "notifications-popup-discord");

            var shortNote = new Note
            {
                Id = "snap-short",
                App = "Zalo",
                Title = "Minh Anh",
                Body = ":))",
                IsChatMessage = true,
                ChatAppId = "zalo",
                ChatAccentHex = "#0068FF",
                Priority = GlancePriority.ChatPopup,
                Created = DateTime.Now,
            };
            CapturePopup(shortNote, 0, "notifications-popup-short");
        }
        finally
        {
            _st.Toast = prevToast;
            _st.ChatBurstCount = prevBurst;
        }
    }

    internal static System.Windows.Media.ImageSource CreateDemoAvatar()
    {
        const int sz = 72;
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new System.Windows.Media.LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(0x3B, 0x82, 0xF6),
                System.Windows.Media.Color.FromRgb(0x1D, 0x4E, 0xD8),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, sz, sz));
            var head = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF));
            dc.DrawEllipse(head, null, new Point(sz / 2.0, 26), 13, 13);
            dc.DrawEllipse(head, null, new Point(sz / 2.0, 62), 23, 20);
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(sz, sz, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        return bmp;
    }
}
