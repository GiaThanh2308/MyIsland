using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Agents;

internal enum AgentStatus { Ready, Working, NeedsYou, Done }

/// <summary>700 ms anti-misclick guard applied when a Situation A approval card first appears.</summary>
internal sealed class ApprovalSafetyLock(long shownAtMs, int lockMs = ApprovalSafetyLock.DefaultLockMs)
{
    public const int DefaultLockMs = 700;
    public long ShownAtMs { get; } = shownAtMs;
    public int LockMs { get; } = lockMs;
    public bool IsLocked(long nowMs) => nowMs - ShownAtMs < LockMs;
    public int RemainingMs(long nowMs) => (int)Math.Max(0, LockMs - (nowMs - ShownAtMs));
}

/// <summary>Pending approval shown in the Glance strip (Situation A).</summary>
internal sealed class AgentApprovalRequest
{
    public required string RequestId { get; init; }
    public required AgentSession Session { get; init; }
    public required string Agent { get; init; }
    public required string Project { get; init; }
    public required string Summary { get; init; }
    public string? Tool { get; init; }
    public IReadOnlyList<AgentQuestionItem>? Questions { get; init; }
    public nint Window { get; init; }
    public string Link { get; init; } = "";
    public bool CanRespond2Way { get; init; }
    public TaskCompletionSource<AgentDecisionReply>? ReplyTcs { get; init; }
    public bool IsTest { get; init; }
    public ApprovalSafetyLock SafetyLock { get; set; } = new(0);
}

/// <summary>Completed-task notification shown in the Glance strip (Situation B).</summary>
internal sealed record AgentDoneNotice(AgentSession Session, string AgentName, string Project, string Detail, DateTime AtUtc, bool IsTest = false);

/// <summary>One agent session. UI thread only.</summary>
internal sealed class AgentSession(string id)
{
    public string Id { get; } = id;
    public string Cwd { get; set; } = "";
    /// <summary>"claude", "codex", or "antigravity".</summary>
    public string Agent { get; set; } = "claude";
    /// <summary>The thread's title in T3 Code, Codex, Antigravity, or Claude Code; empty until it has one.</summary>
    public string Title { get; set; } = "";
    /// <summary>T3 owns this row's status; hooks may still provide its transcript and process.</summary>
    public string? T3Thread { get; set; }
    public string? T3Run { get; set; }
    public string? T3Session { get; set; }
    /// <summary>The project folder name, what the pill shows, and the rows when there is no title.</summary>
    public string Name => Cwd.Length == 0 ? AgentHook.DisplayName(Agent) : Path.GetFileName(Path.TrimEndingDirectorySeparator(Cwd));
    public AgentStatus Status { get; set; }
    /// <summary>What it waits for ("Claude needs your permission to use Bash"), only while it needs you.</summary>
    public string Message { get; set; } = "";
    /// <summary>Concise command/tool summary ("run_command: dotnet build"), kept while waiting.</summary>
    public string Summary { get; set; } = "";
    /// <summary>When the status last changed (UTC).</summary>
    public DateTime Since { get; set; } = DateTime.UtcNow;
    /// <summary>Hook time of the newest event applied: async hooks can arrive out of order.</summary>
    public long At { get; set; }
    public nint Window { get; set; }
    /// <summary>Opens the session itself in the app it runs in, empty in a terminal.</summary>
    public string Link { get; set; } = "";
    public int Pid { get; set; }
    /// <summary>The tool a permission prompt or question waits on, so other tools' events leave "needs you" alone.</summary>
    public string? WaitingTool { get; set; }
    /// <summary>Its processes are listed under the row.</summary>
    public bool Expanded { get; set; }
    /// <summary>True when a completed task has not yet been seen or focused by the user.</summary>
    public bool HasUnseenDone { get; set; }
    /// <summary>True when created/updated via the Windows toast or local DB fallback rather than a live CLI hook.</summary>
    public bool IsFallback { get; set; }
    public DateTime LastHookAtUtc { get; set; }
    /// <summary>The transcript Claude Code writes, where the token usage comes from.</summary>
    public string Transcript { get; set; } = "";
    /// <summary>Owned by the thread pool while <see cref="UsagePending"/> is true.</summary>
    public UsageReader? Reader { get; set; }
    public bool UsagePending { get; set; }
    /// <summary>An event came in while a read ran: read again when it is done.</summary>
    public bool UsageStale { get; set; }
}

/// <summary>A session's usage per local day. Kept after its row goes, so Today does not shrink when a terminal closes.</summary>
internal sealed record SessionUsage(string Cwd, Dictionary<DateOnly, Usage> Days)
{
    public DateTime? CheckedAt { get; init; }
    public bool ReadComplete { get; init; }
    public string Agent { get; init; } = "claude";
    public Usage Total => Days.Values.Aggregate(default(Usage), (a, b) => a + b);
    public Usage Today => Days.GetValueOrDefault(DateOnly.FromDateTime(DateTime.Now));
}

/// <summary>What the views show. The list raises <see cref="Changed"/>; the pill and glance strip bind to observable properties.</summary>
internal sealed partial class AgentsState : ObservableObject
{
    public List<AgentSession> Sessions { get; } = [];
    /// <summary>Usage by session id, for sessions shown now or earlier today.</summary>
    public Dictionary<string, SessionUsage> Usage { get; } = [];
    public event Action? Changed;
    /// <summary>What the agents started, from the last process walk.</summary>
    public List<ProcGroup> Groups { get; private set; } = [];
    public event Action? GroupsChanged;

    public void SetGroups(List<ProcGroup> groups)
    {
        Groups = groups;
        GroupsChanged?.Invoke();
    }

    public Usage Today => Usage.Values.Aggregate(default(Usage), (a, b) => a + b.Today);
    /// <summary>Today across every session in <paramref name="cwd"/>.</summary>
    public Usage ProjectToday(string cwd) => Usage.Values.Where(u => u.Cwd == cwd).Aggregate(default(Usage), (a, b) => a + b.Today);

    /// <summary>"api needs you", "2 working", or "qnotch-main xong", empty while nothing runs.</summary>
    [ObservableProperty] string _pillText = "";
    [ObservableProperty] bool _pillVisible;
    /// <summary>Some session needs you: the pill turns to the warning color.</summary>
    [ObservableProperty] bool _needsYou;
    /// <summary>At least one finished session has not been viewed/focused yet.</summary>
    [ObservableProperty] bool _hasUnseenDone;

    [ObservableProperty] AgentApprovalRequest? _activeApproval;
    [ObservableProperty] int _queuedApprovalsCount;
    [ObservableProperty] bool _approvalButtonsEnabled;
    [ObservableProperty] AgentDoneNotice? _activeDone;

    public void Raise()
    {
        // Needs you first, then working, then the rest; newest change first within each.
        Sessions.Sort((a, b) => Rank(a.Status) != Rank(b.Status) ? Rank(a.Status) - Rank(b.Status) : b.Since.CompareTo(a.Since));
        var waiting = Sessions.Where(s => s.Status == AgentStatus.NeedsYou).ToList();
        var working = Sessions.Count(s => s.Status == AgentStatus.Working);
        var unseen = Sessions.Where(s => s.HasUnseenDone).ToList();
        NeedsYou = waiting.Count > 0;
        HasUnseenDone = unseen.Count > 0;
        PillText = waiting.Count switch
        {
            1 => $"{waiting[0].Name} needs you",
            > 1 => $"{waiting.Count} need you",
            _ => working > 0
                ? $"{working} working"
                : unseen.Count switch
                {
                    1 => $"{unseen[0].Name} xong",
                    > 1 => $"{unseen.Count} xong",
                    _ => "",
                },
        };
        PillVisible = PillText.Length > 0;
        foreach (var id in Usage.Where(u => u.Value.Today.Tokens == 0 && !Sessions.Exists(s => s.Id == u.Key)).Select(u => u.Key).ToList())
            Usage.Remove(id);
        Changed?.Invoke();
    }

    static int Rank(AgentStatus s) => s switch { AgentStatus.NeedsYou => 0, AgentStatus.Working => 1, AgentStatus.Done => 2, _ => 3 };
}

/// <summary>Settings, Agents (agents.json).</summary>
public sealed class AgentsConfig
{
    public bool SoundNeedsYou { get; set; } = true;
    public bool SoundDone { get; set; } = true;
    public bool PopupDone { get; set; } = true;
    public int DonePopupSeconds { get; set; } = 7;
    public bool TwoWayApproval { get; set; } = true;
    /// <summary>Agent kinds ("claude", "codex", "antigravity") a hook has reached since they were last connected. Local: never in setup codes.</summary>
    public List<string> Seen { get; set; } = [];

    /// <summary>Sets or clears a kind. False when nothing changed, so a caller saves only on a change.</summary>
    internal bool MarkSeen(string kind, bool seen)
    {
        if (seen == Seen.Contains(kind)) return false;
        if (seen) Seen.Add(kind); else Seen.Remove(kind);
        return true;
    }
}

/// <summary>One line from the hook (see <see cref="AgentHook"/>).</summary>
internal sealed record AgentEvent(
    string Agent,
    string Event,
    string Session,
    string Cwd,
    string? Message,
    string? Type,
    string? Tool,
    int Pid,
    long Hwnd,
    long At,
    string? Transcript = null,
    string? Link = null,
    string? Summary = null,
    bool Wait = false,
    string? RequestId = null,
    string? Title = null,
    AgentQuestionItem[]? Questions = null);

/// <summary>
/// Live Claude Code, Codex, and Google Antigravity sessions: working, needs you (with 2-way Glance approval), and done.
/// Primary flow uses <c>MyIsland.exe agent</c> over the duplex <c>MyIsland.Agents</c> named pipe; Antigravity also uses a hybrid
/// fallback through Windows toast notifications and <see cref="AntigravityWatch"/>. T3 Code sessions come from its SQLite DB.
/// </summary>
public sealed partial class AgentsModule : INotchModule, ICadenceAware, IDisposable, IAgentApprovalBridge
{
    internal const string TabId = "agents", Icon = "";
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    static readonly JsonSerializerOptions ReplyJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    sealed record PendingHookRequest(string RequestId, TaskCompletionSource<AgentDecisionReply> Tcs);

    readonly AgentsState _st = new();
    readonly HashSet<int> _watched = [];
    readonly HashSet<string> _ended = [];
    readonly HashSet<string> _hooked = [];
    readonly ProcessTracker _procs = new();
    readonly List<AgentApprovalRequest> _approvalQueue = [];
    readonly Dictionary<string, PendingHookRequest> _pendingHooks = new(StringComparer.Ordinal);
    readonly object _pendingLock = new();
    readonly AgentApprovalCoordinator _approvals = new();
    readonly AgentTranscriptRegistry _transcripts = new();
    readonly CancellationTokenSource _listenCts = new();
    IDisposable? _remoteResponseSub;
    volatile IReadOnlyList<AgentSessionSnapshot> _sessionSnapshots = [];

    /// <summary>Thread-safe immutable snapshot of an agent session for remote APIs (no OS path leaked).</summary>
    public sealed record AgentSessionSnapshot(
        string SessionId,
        string Provider,
        string ProjectPath,
        string ProjectAlias,
        string Title,
        string Status,
        string TrackingSource,
        DateTimeOffset UpdatedAtUtc,
        bool HasTranscript);

    public AgentsModule()
    {
        _approvals.ApprovalCreated += OnCoordinatorApprovalCreated;
        _approvals.ApprovalResolved += OnCoordinatorApprovalResolved;
    }

    internal AgentApprovalCoordinator Approvals => _approvals;
    internal AgentTranscriptRegistry Transcripts => _transcripts;

    /// <summary>Thread-safe snapshot of currently pending approvals for remote companions.</summary>
    public IReadOnlyList<AgentApprovalSnapshot> GetPendingApprovals() => _approvals.GetPending();

    /// <summary>Thread-safe snapshot of live and known transcript-backed agent sessions for remote companions.</summary>
    public IReadOnlyList<AgentSessionSnapshot> GetSessionSnapshots()
    {
        var live = _sessionSnapshots;
        var transcripts = _transcripts.List();
        if (transcripts.Count == 0) return live;

        var result = new List<AgentSessionSnapshot>(live.Count + transcripts.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in live)
        {
            seen.Add(s.SessionId);
            var hasTr = s.HasTranscript || _transcripts.TryGet(s.SessionId, out _);
            result.Add(hasTr == s.HasTranscript ? s : s with { HasTranscript = hasTr });
        }
        foreach (var tr in transcripts)
        {
            if (!seen.Add(tr.SessionId)) continue;
            var provider = tr.Provider is "claude" or "codex" or "antigravity" ? tr.Provider : "claude";
            result.Add(new AgentSessionSnapshot(
                tr.SessionId,
                provider,
                "",
                string.IsNullOrWhiteSpace(tr.ProjectAlias) ? provider : tr.ProjectAlias,
                string.IsNullOrWhiteSpace(tr.Title) ? tr.SessionId : tr.Title,
                "done",
                "transcript",
                tr.UpdatedAtUtc,
                HasTranscript: true));
        }
        return result;
    }

    public bool HasTranscript(string sessionId) => _transcripts.TryGet(sessionId, out _);

    void UpdateRemoteSessionSnapshot()
    {
        if (_st.Sessions.Count == 0)
        {
            _sessionSnapshots = [];
            return;
        }
        var arr = new AgentSessionSnapshot[_st.Sessions.Count];
        for (var i = 0; i < _st.Sessions.Count; i++)
        {
            var s = _st.Sessions[i];
            var provider = s.Agent is "claude" or "codex" or "antigravity" ? s.Agent : "claude";
            var status = s.Status switch
            {
                AgentStatus.Ready => "ready",
                AgentStatus.Working => "working",
                AgentStatus.NeedsYou => "needs_you",
                _ => "done",
            };
            var alias = string.IsNullOrWhiteSpace(s.Name) ? provider : s.Name;
            var title = string.IsNullOrWhiteSpace(s.Title) ? alias : s.Title;
            var tracking = s.T3Thread is not null ? "t3" : (s.IsFallback ? "fallback" : "hook");
            var sinceUtc = s.Since.Kind == DateTimeKind.Utc ? s.Since : s.Since.ToUniversalTime();
            arr[i] = new AgentSessionSnapshot(
                s.Id,
                provider,
                s.Cwd,
                alias,
                title,
                status,
                tracking,
                new DateTimeOffset(sinceUtc, TimeSpan.Zero),
                s.Transcript.Length > 0 || _transcripts.TryGet(s.Id, out _));
        }
        _sessionSnapshots = arr;
    }

    /// <summary>
    /// Thread-safe single-winner resolution entrypoint for remote companions.
    /// Wakes the exact waiting <c>MyIsland.Agents</c> pipe request immediately and syncs the PC Glance card on the UI thread.
    /// </summary>
    public AgentApprovalResolveResult TryResolveApproval(AgentApprovalResponseRequest request) =>
        _approvals.TryResolve(request);

    /// <summary>Reads one bounded, redacted page from a collected session transcript on a background thread.</summary>
    public Task<TranscriptPage> ReadTranscriptAsync(
        string sessionId,
        string? cursor = null,
        int limit = AgentTranscriptReader.DefaultLimit,
        string direction = "backward",
        CancellationToken ct = default)
    {
        if (!_transcripts.TryGet(sessionId, out var info))
            return Task.FromResult(new TranscriptPage(sessionId, "claude", direction == "forward" ? "forward" : "backward", "missing", [], null, null, false, Error: "No transcript recorded for this session."));
        return AgentTranscriptReader.ReadPageAsync(info.SessionId, info.Provider, info.TranscriptPath, cursor, limit, direction, ct: ct);
    }

    void OnCoordinatorApprovalCreated(AgentApprovalSnapshot snapshot)
    {
        if (_ctx is null || _ctx.Settings.ReadOnly) return;
        _ctx.Bus.Post(new AgentApprovalCreatedEvent(snapshot));
    }

    void OnCoordinatorApprovalResolved(AgentApprovalResolvedEvent ev)
    {
        if (_ctx is null)
        {
            ApplyApprovalResolutionUi(ev);
            return;
        }
        if (!_ctx.Settings.ReadOnly)
            _ctx.Bus.Post(ev);
        _ctx.Bus.Run(() => ApplyApprovalResolutionUi(ev));
    }

    void OnRemoteApprovalResponse(AgentApprovalRemoteResponse msg)
    {
        var result = TryResolveApproval(msg.Request);
        msg.Callback?.Invoke(result);
    }

    void ApplyApprovalResolutionUi(AgentApprovalResolvedEvent ev)
    {
        var req = _approvalQueue.FirstOrDefault(r => string.Equals(r.RequestId, ev.RequestId, StringComparison.Ordinal));
        if (req is null) return;

        if (!req.IsTest)
        {
            if (ev.Resolution == "ask")
            {
                if (_ctx is not null && ev.ResolvedBy.StartsWith("remote", StringComparison.OrdinalIgnoreCase))
                    Show(req.Session);
                if (req.Session.IsFallback && req.Session.Status == AgentStatus.NeedsYou)
                    req.Session.Status = AgentStatus.Working;
                else if (ev.ResolvedBy is "timeout" or "hook_disconnected" or "session_ended" or "session_progressed" && req.Session.Status == AgentStatus.NeedsYou)
                {
                    req.Session.Status = AgentStatus.Working;
                    req.Session.Message = "";
                    req.Session.Summary = "";
                    req.Session.WaitingTool = null;
                    req.Session.Since = DateTime.UtcNow;
                }
            }
            else
            {
                req.Session.Status = AgentStatus.Working;
                req.Session.Message = "";
                req.Session.Summary = "";
                req.Session.WaitingTool = null;
                req.Session.Since = DateTime.UtcNow;
            }
        }

        RemoveApproval(req);
        EndPeek();
        _st.Raise();
    }

    ModuleContext _ctx = null!;
    AgentsConfig _cfg = null!;
    volatile bool _twoWayApproval = true;
    volatile bool _disposed;
    System.Windows.Threading.DispatcherTimer? _clock, _lockTimer, _doneTimer;
    CaptureWatch? _micWatch;
    bool _inCall, _donePaused;
    long _doneDeadlineMs, _doneRemainingMs;
    IDisposable? _peek;
    Sound _needsYouSound = null!, _doneSound = null!;
    AgentSession? _peekFor;
    Timer? _walkTimer;
    bool _fast, _walking, _again;
    CodexTitles? _codexTitles;
    T3SessionWatch? _t3Watch;
    AntigravityWatch? _antigravityWatch;
    readonly Dictionary<string, string> _t3Dismissed = [];
    bool _titlesPending, _titlesStale;
    Dictionary<string, string> _appTitles = [];
    DateTime _burstUntil;
    Dictionary<AgentSession, AgentStatus> _seeded = [];
    int _testSeq;
    nint _fgHook;
    static AgentsModule? _fgTarget;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _cfg = ctx.Settings.Get<AgentsConfig>(TabId);
        _cfg.DonePopupSeconds = Math.Clamp(_cfg.DonePopupSeconds, 3, 15);
        _twoWayApproval = _cfg.TwoWayApproval;
        _consumerIdentity = new Core.Consumers.ConsumerIdentity(ctx.Settings);
        ctx.Consumers.Register("agents", CaptureAgents);
        ctx.Tabs.Register(new TabDescriptor(
            TabId, "Agents", Icon, 5,
            () => new AgentsTab(this, _st),
            () => _st.Sessions.Count == 0 && !_st.Groups.Any(g => g.LeftRunning),
            HasBadge: () => _st.HasUnseenDone));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor(TabId, "Agents", Icon, 45, () => AgentsSettings.Create(this, _cfg, ctx.Settings.ReadOnly)));
        ctx.Segments.Register(new SegmentDescriptor("agents.pill", SegmentSlot.PillRight, 6, () => AgentsViews.Segment(_st)));
        ctx.Segments.Register(new SegmentDescriptor("agents.glance", SegmentSlot.Glance, 15, () => AgentsViews.Glance(this, _st)));
        ctx.Segments.Register(new SegmentDescriptor("agents.game", SegmentSlot.GameBar, 13, () => AgentsViews.Segment(_st), "Agents", "Working agents, and which one needs you."));
        _needsYouSound = ctx.Sounds.Add("agents.needsyou", "Agent needs you", "An agent waits for your answer.", "Notification.IM", 20);
        _doneSound = ctx.Sounds.Add("agents.done", "Agent finished", "An agent finished its turn.", "Notification.Default", 21);
        ctx.Search.Register(new SearchSource(TabId, "Agents", Icon, 45, q => _st.Sessions
            .Where(s => s.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Cwd.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(s => new SearchHit(s.Title.Length > 0 ? s.Title : s.Name, AgentsViews.Meta(s), () => ctx.Shell.SelectTab(TabId)))));

        if (ctx.Settings.ReadOnly)
        {
            Seed();
            ctx.Demos.Register(new DemoState("agents.idle", "idle", 30, () => Demo(_ => AgentStatus.Done, showApproval: false)));
            ctx.Demos.Register(new DemoState("agents.waiting", "waiting", 30, () => Demo(s => s == AgentStatus.NeedsYou ? s : AgentStatus.Done, showApproval: true)));
            ctx.Demos.Register(new DemoState("agents.agent", "agent", 30, () => Demo(s => s == AgentStatus.Working ? s : AgentStatus.Done, showApproval: false)));
            return;
        }

        _st.Changed += EndStalePeek;
        _st.Changed += UpdateRemoteSessionSnapshot;
        UpdateRemoteSessionSnapshot();
        ApplySounds();
        ctx.Shell.TabChanged += id =>
        {
            if (id == TabId && _fast) MarkAllDoneSeen();
            if (Watching) Walk();
        };
        ctx.Shell.IslandHoverChanged += OnIslandHoverChanged;
        ctx.Bus.Subscribe<SystemToastObserved>(OnSystemToastObserved);
        _remoteResponseSub = ctx.Bus.Subscribe<AgentApprovalRemoteResponse>(OnRemoteApprovalResponse);
        ctx.Services[typeof(IAgentApprovalBridge)] = this;
        ctx.Services[typeof(AgentsModule)] = this;
        Task.Run(Listen);
        if (!ctx.Diagnostic) Task.Run(UpgradeHooks);
        _t3Watch = new((sessions, window) => _ctx.Bus.Run(() => ApplyT3(sessions, window)));
        _antigravityWatch = new((summaries, window) => _ctx.Bus.Run(() => ApplyAntigravityDb(summaries, window)));
    }

    public void SetCadence(Cadence cadence)
    {
        _fast = cadence == Cadence.Fast;
        if (_fast && _ctx.Shell.ActiveTab == TabId) MarkAllDoneSeen();
        if (Watching) Walk();
        if (cadence == Cadence.Fast)
        {
            _clock ??= new(TimeSpan.FromSeconds(30), System.Windows.Threading.DispatcherPriority.Background, (_, _) => _st.Raise(), _ctx.Dispatcher);
            _clock.Start();
            _st.Raise();
        }
        else _clock?.Stop();
    }

    // ---------- commands (UI thread) ----------

    internal void Show(AgentSession s)
    {
        if (s.HasUnseenDone)
        {
            s.HasUnseenDone = false;
            _ctx.Tabs.Invalidate();
            _st.Raise();
        }
        var hwnd = AgentNative.IsWindowValid(s.Window) ? s.Window : AgentNative.FindAppWindow(s.Agent, s.Cwd);
        if (hwnd != 0)
        {
            s.Window = hwnd;
            AgentNative.Focus(hwnd);
        }
        if (s.Link.Length == 0) return;
        try { Process.Start(new ProcessStartInfo(s.Link) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("Opening the agent session failed", ex); }
    }

    internal void OpenSettings() => _ctx.Shell.OpenSettings(TabId);

    internal event Action? HooksChanged;
    internal bool Seen(string kind) => _cfg.Seen.Contains(kind);

    void EventReceived(string kind)
    {
        if (_cfg is null || _ctx is null || !_cfg.MarkSeen(kind, true)) return;
        _ctx.Settings.Save(TabId, _cfg);
        HooksChanged?.Invoke();
    }

    internal void ConnectionChanged(string kind)
    {
        if (_cfg.MarkSeen(kind, false)) _ctx.Settings.Save(TabId, _cfg);
        HooksChanged?.Invoke();
    }

    internal List<(string Kind, bool Seen)> ConnectedKinds() => _ctx.Settings.ReadOnly ? []
        : ClaudeHooks.Discover()
            .Append<HookFile?>(CodexHooks.Find())
            .Concat(AntigravityHooks.Discover())
            .OfType<HookFile>()
            .Where(h => h.Check().Status == HookStatus.Connected)
            .Select(h => (h.Kind, Seen(h.Kind)))
            .ToList();

    static void UpgradeHooks()
    {
        foreach (var h in ClaudeHooks.Discover())
        {
            try { if (h.Upgrade()) Log.Info($"Upgraded the {h.Title} hooks in {h.FilePath}"); }
            catch (Exception ex) { Log.Warn($"Upgrading the {h.Title} hooks failed", ex); }
        }
        if (CodexHooks.Find() is { } codex)
        {
            try { if (codex.Upgrade()) Log.Info($"Upgraded the {codex.Title} hooks in {codex.FilePath}"); }
            catch (Exception ex) { Log.Warn($"Upgrading the {codex.Title} hooks failed", ex); }
        }
        foreach (var agy in AntigravityHooks.Discover())
        {
            try { if (agy.Upgrade()) Log.Info($"Upgraded the {agy.Title} hooks in {agy.FilePath}"); }
            catch (Exception ex) { Log.Warn($"Upgrading the {agy.Title} hooks failed", ex); }
        }
    }

    internal void SaveSettings()
    {
        _cfg.DonePopupSeconds = Math.Clamp(_cfg.DonePopupSeconds, 3, 15);
        _twoWayApproval = _cfg.TwoWayApproval;
        _ctx.Settings.Save(TabId, _cfg);
        ApplySounds();
        if (!_cfg.PopupDone && _st.ActiveDone is not null) DismissDoneNotice();
        if (!_cfg.TwoWayApproval && _st.ActiveApproval is { CanRespond2Way: true, IsTest: false } active)
            RespondApproval(active, "ask");
    }

    internal void Dismiss(AgentSession s)
    {
        if (s.T3Thread is { } thread && s.T3Run is { } run)
        {
            _t3Dismissed[thread] = run;
            if (_t3Dismissed.Count > 100) _t3Dismissed.Remove(_t3Dismissed.Keys.First());
        }
        CancelSessionApprovals(s.Id, "ask", "session_ended");
        if (_st.ActiveDone?.Session == s) DismissDoneNotice();
        _st.Sessions.Remove(s);
        _ctx.Tabs.Invalidate();
        _st.Raise();
        UpdateForegroundHook();
    }

    internal void Stop(ProcGroup g) => Task.Run(() =>
    {
        try { _procs.Stop(g.Root); }
        catch (Exception ex) { Log.Warn("Stopping an agent's process failed", ex); }
        _ctx.Bus.Run(() => Later(300));
    });

    // ---------- Glance interactive approvals & done popups ----------

    internal void RespondApproval(AgentApprovalRequest req, string decision)
    {
        if (decision is "allow" or "deny" && req.SafetyLock.IsLocked(Environment.TickCount64)) return;
        if (!req.IsTest)
        {
            var result = _approvals.TryResolve(new AgentApprovalResponseRequest(
                req.RequestId,
                decision,
                decision == "deny" ? "Denied from MyIsland" : null,
                ConfirmHighRisk: true,
                Source: "pc_glance"));

            if (result.Status == AgentApprovalResolveStatus.Applied)
            {
                if (decision == "ask")
                {
                    Show(req.Session);
                    if (req.Session.IsFallback && req.Session.Status == AgentStatus.NeedsYou)
                        req.Session.Status = AgentStatus.Working;
                }
                else
                {
                    req.Session.Status = AgentStatus.Working;
                    req.Session.Message = "";
                    req.Session.Summary = "";
                    req.Session.WaitingTool = null;
                    req.Session.Since = DateTime.UtcNow;
                }
            }
        }
        else if (decision == "ask")
        {
            var hwnd = AgentNative.FindAppWindow(req.Agent, req.Session.Cwd);
            if (hwnd != 0) AgentNative.Focus(hwnd);
        }

        RemoveApproval(req);
        EndPeek();
        _st.Raise();
    }

    internal void OpenDoneNotice()
    {
        if (_st.ActiveDone is not { } done) return;
        if (!done.IsTest) Show(done.Session);
        else
        {
            var hwnd = AgentNative.FindAppWindow(done.Session.Agent, done.Session.Cwd);
            if (hwnd != 0) AgentNative.Focus(hwnd);
            if (_st.Sessions.Remove(done.Session)) _ctx.Tabs.Invalidate();
        }
        DismissDoneNotice();
    }

    internal void DismissDoneNotice()
    {
        _doneTimer?.Stop();
        _donePaused = false;
        _st.ActiveDone = null;
    }

    internal void SendApprovalTest()
    {
        var samples = new (string Agent, string Project, string Summary)[]
        {
            ("antigravity", "qnotch-main", "run_command: dotnet build MyIsland.sln -c Release"),
            ("claude", "api-gateway", "Bash: npm test -- --watch=false"),
            ("codex", "ui-shell", "edit_file: AgentsViews.cs"),
        };
        var s = samples[_testSeq++ % samples.Length];
        var session = new AgentSession("test-approval-" + _testSeq)
        {
            Agent = s.Agent,
            Cwd = Path.Combine(@"C:\code", s.Project),
            Status = AgentStatus.NeedsYou,
            Message = s.Summary,
            Summary = s.Summary,
        };
        var req = new AgentApprovalRequest
        {
            RequestId = "test-" + _testSeq,
            Session = session,
            Agent = s.Agent,
            Project = s.Project,
            Summary = s.Summary,
            CanRespond2Way = true,
            IsTest = true,
        };
        _approvalQueue.RemoveAll(r => r.IsTest);
        EnqueueApproval(req, playSound: _cfg.SoundNeedsYou);
    }

    internal void SendDoneTest()
    {
        var samples = new (string Agent, string Project, string Title)[]
        {
            ("antigravity", "qnotch-main", "Hoàn thành tích hợp pop-up Glance 2 chiều"),
            ("claude", "api-gateway", "Đã sửa lỗi auth refresh token và pass 42 tests"),
            ("codex", "desktop-app", "Tối ưu render theme Sáng/Tối"),
        };
        var s = samples[_testSeq++ % samples.Length];
        var session = new AgentSession("test-done-" + _testSeq)
        {
            Agent = s.Agent,
            Cwd = Path.Combine(@"C:\code", s.Project),
            Title = s.Title,
            Status = AgentStatus.Done,
            HasUnseenDone = true,
            IsFallback = true,
        };
        _st.Sessions.RemoveAll(x => x.Id.StartsWith("test-done-", StringComparison.Ordinal));
        _st.Sessions.Add(session);
        _ctx.Tabs.Invalidate();
        _st.Raise();
        ShowDoneNotice(session, playSound: true, isTest: true);
    }

    void EnqueueApproval(AgentApprovalRequest req, bool playSound)
    {
        _approvalQueue.RemoveAll(r => r.Session.Id == req.Session.Id && r.RequestId == req.RequestId);
        // Replace any prior request for the same session with the newer prompt.
        foreach (var stale in _approvalQueue.Where(r => r.Session.Id == req.Session.Id).ToList())
        {
            if (!stale.IsTest)
                _approvals.TryResolve(new AgentApprovalResponseRequest(stale.RequestId, "ask", Source: "superseded"));
            else
                stale.ReplyTcs?.TrySetResult(new AgentDecisionReply("ask"));
            _approvalQueue.Remove(stale);
        }
        if (!req.IsTest)
        {
            _approvals.Register(
                req.RequestId,
                req.Session.Id,
                req.Agent,
                req.Project,
                req.Tool ?? req.Session.WaitingTool,
                req.Summary,
                req.Session.Message != req.Summary && req.Session.Message.Length > 0 ? req.Session.Message : null,
                req.CanRespond2Way,
                req.ReplyTcs,
                req.Questions,
                TimeSpan.FromSeconds(AgentApprovalCoordinator.MaxTimeoutSeconds));
        }
        _approvalQueue.Add(req);
        if (_st.ActiveApproval is null || _st.ActiveApproval.Session.Id == req.Session.Id || _st.ActiveApproval.IsTest)
        {
            if (_st.ActiveApproval is { IsTest: true } && !req.IsTest) _approvalQueue.Remove(_st.ActiveApproval);
            ActivateApproval(_approvalQueue[0], playSound);
        }
        else
        {
            _st.QueuedApprovalsCount = Math.Max(0, _approvalQueue.Count - 1);
        }
        UpdateForegroundHook();
    }

    void ActivateApproval(AgentApprovalRequest req, bool playSound)
    {
        req.SafetyLock = new ApprovalSafetyLock(Environment.TickCount64, ApprovalSafetyLock.DefaultLockMs);
        _st.ApprovalButtonsEnabled = false;
        _st.ActiveApproval = req;
        _st.QueuedApprovalsCount = Math.Max(0, _approvalQueue.Count - 1);

        if (_ctx is not null)
        {
            _lockTimer ??= new(TimeSpan.FromMilliseconds(ApprovalSafetyLock.DefaultLockMs), System.Windows.Threading.DispatcherPriority.Input, (_, _) =>
            {
                _lockTimer!.Stop();
                if (_st.ActiveApproval is { } cur && !cur.SafetyLock.IsLocked(Environment.TickCount64))
                    _st.ApprovalButtonsEnabled = true;
                else if (_st.ActiveApproval is { } active)
                {
                    _lockTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, active.SafetyLock.RemainingMs(Environment.TickCount64)));
                    _lockTimer.Start();
                }
            }, _ctx.Dispatcher);
            _lockTimer.Stop();
            _lockTimer.Interval = TimeSpan.FromMilliseconds(ApprovalSafetyLock.DefaultLockMs);
            _lockTimer.Start();
        }

        if (playSound && _cfg is not null && _cfg.SoundNeedsYou && !_inCall && _ctx is not null && !_ctx.Shell.IsGameMode)
            _ctx.Sounds.Play(_needsYouSound);
    }

    void RemoveApproval(AgentApprovalRequest req)
    {
        _approvalQueue.Remove(req);
        if (_st.ActiveApproval != req)
        {
            _st.QueuedApprovalsCount = Math.Max(0, _approvalQueue.Count - (_st.ActiveApproval is null ? 0 : 1));
            UpdateForegroundHook();
            return;
        }
        _lockTimer?.Stop();
        if (_approvalQueue.Count > 0)
        {
            ActivateApproval(_approvalQueue[0], playSound: false);
        }
        else
        {
            _st.ActiveApproval = null;
            _st.ApprovalButtonsEnabled = false;
            _st.QueuedApprovalsCount = 0;
        }
        UpdateForegroundHook();
    }

    void CancelSessionApprovals(string sessionId, string decision, string resolvedBy = "session_updated")
    {
        _approvals.ResolveBySession(sessionId, decision, resolvedBy);
        var matches = _approvalQueue.Where(r => r.Session.Id == sessionId).ToList();
        foreach (var r in matches)
        {
            r.ReplyTcs?.TrySetResult(new AgentDecisionReply(decision));
            RemoveApproval(r);
        }
    }

    void CancelApprovalByRequestId(string requestId, string resolvedBy = "hook_disconnected")
    {
        _approvals.TryResolve(new AgentApprovalResponseRequest(requestId, "ask", Source: resolvedBy));
        if (_approvalQueue.FirstOrDefault(r => r.RequestId == requestId) is not { } req) return;
        RemoveApproval(req);
        if (req.Session.Status == AgentStatus.NeedsYou)
        {
            req.Session.Status = AgentStatus.Working;
            req.Session.Message = "";
            req.Session.Summary = "";
            req.Session.WaitingTool = null;
            _st.Raise();
        }
    }

    void ShowDoneNotice(AgentSession s, bool playSound, bool isTest = false)
    {
        _st.ActiveDone = new AgentDoneNotice(s, AgentHook.DisplayName(s.Agent), s.Name, s.Title, DateTime.UtcNow, isTest);
        if (_ctx is null) return;
        _doneRemainingMs = Math.Clamp(_cfg.DonePopupSeconds, 3, 15) * 1000L;
        _doneTimer ??= new(System.Windows.Threading.DispatcherPriority.Background, _ctx.Dispatcher);
        _doneTimer.Tick -= OnDoneTimerTick;
        _doneTimer.Tick += OnDoneTimerTick;
        _doneTimer.Stop();

        if (_ctx.Shell.IsIslandHovered)
        {
            _donePaused = true;
        }
        else
        {
            _donePaused = false;
            _doneDeadlineMs = Environment.TickCount64 + _doneRemainingMs;
            _doneTimer.Interval = TimeSpan.FromMilliseconds(_doneRemainingMs);
            _doneTimer.Start();
        }
        if (playSound && _cfg.SoundDone && !_inCall && !_ctx.Shell.IsGameMode)
            _ctx.Sounds.Play(_doneSound);
    }

    void OnDoneTimerTick(object? sender, EventArgs e)
    {
        _doneTimer?.Stop();
        _donePaused = false;
        _st.ActiveDone = null;
    }

    void OnIslandHoverChanged(bool hovered)
    {
        if (_st.ActiveDone is null) return;
        if (hovered)
        {
            if (_doneTimer?.IsEnabled == true)
            {
                _doneRemainingMs = Math.Max(500, _doneDeadlineMs - Environment.TickCount64);
                _doneTimer.Stop();
                _donePaused = true;
            }
        }
        else if (_donePaused)
        {
            _donePaused = false;
            _doneDeadlineMs = Environment.TickCount64 + _doneRemainingMs;
            _doneTimer!.Interval = TimeSpan.FromMilliseconds(_doneRemainingMs);
            _doneTimer.Start();
        }
    }

    void MarkAllDoneSeen()
    {
        var any = false;
        foreach (var s in _st.Sessions)
        {
            if (!s.HasUnseenDone) continue;
            s.HasUnseenDone = false;
            any = true;
        }
        if (_st.Sessions.RemoveAll(s => s.Id.StartsWith("test-done-", StringComparison.Ordinal)) > 0) any = true;
        if (!any) return;
        _ctx.Tabs.Invalidate();
        _st.Raise();
        UpdateForegroundHook();
    }

    // ---------- foreground hook (scoped: installed only while an approval or unseen done indicator exists) ----------

    unsafe void EnsureForegroundHook()
    {
        if (_fgHook != 0 || _ctx is null || _ctx.Settings.ReadOnly || _disposed) return;
        _fgTarget = this;
        delegate* unmanaged[Stdcall]<nint, uint, nint, int, int, uint, uint, void> ptr = &OnWinEvent;
        _fgHook = AgentNative.HookForeground((nint)ptr);
    }

    void ReleaseForegroundHook()
    {
        if (_fgHook == 0) return;
        AgentNative.UnhookForeground(_fgHook);
        _fgHook = 0;
        if (ReferenceEquals(_fgTarget, this)) _fgTarget = null;
    }

    void UpdateForegroundHook()
    {
        if (_approvalQueue.Count > 0 || _st.HasUnseenDone) EnsureForegroundHook();
        else ReleaseForegroundHook();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void OnWinEvent(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (_fgTarget is { } m && !m._disposed)
                m._ctx.Bus.Run(() => m.OnForegroundChanged(hwnd));
        }
        catch { /* never throw into native WinEvent hook */ }
    }

    void OnForegroundChanged(nint hwnd)
    {
        if (hwnd == 0 || hwnd == _ctx.Shell.Hwnd) return;

        if (_st.ActiveApproval is { IsTest: false } req)
        {
            var targetWin = req.Window != 0 ? req.Window : req.Session.Window;
            if (AgentNative.MatchesWindowOrAgent(hwnd, targetWin, req.Session.Pid, req.Agent))
            {
                _approvals.TryResolve(new AgentApprovalResponseRequest(req.RequestId, "ask", Source: "ide_foreground"));
                req.ReplyTcs?.TrySetResult(new AgentDecisionReply("ask"));
                if (req.Session.IsFallback && req.Session.Status == AgentStatus.NeedsYou)
                    req.Session.Status = AgentStatus.Working;
                RemoveApproval(req);
                EndPeek();
                _st.Raise();
            }
        }

        var clearedDone = false;
        foreach (var s in _st.Sessions)
        {
            if (!s.HasUnseenDone) continue;
            if (AgentNative.MatchesWindowOrAgent(hwnd, s.Window, s.Pid, s.Agent))
            {
                s.HasUnseenDone = false;
                clearedDone = true;
            }
        }
        if (clearedDone)
        {
            _ctx.Tabs.Invalidate();
            _st.Raise();
            UpdateForegroundHook();
        }
    }

    // ---------- processes ----------

    bool Watching => _fast && _ctx.Shell.ActiveTab == TabId;

    void Walk()
    {
        if (_ctx.Settings.ReadOnly) return;
        if (_walking) { _again = true; return; }
        (_walking, _again) = (true, false);
        var sessions = _st.Sessions.Where(s => s.Pid > 0).Select(s => (s.Id, s.Name, s.Pid)).ToArray();
        var measure = Watching;
        Task.Run(() =>
        {
            List<ProcGroup>? groups = null;
            try { groups = _procs.Walk(sessions, measure); }
            catch (Exception ex) { Log.Warn("Agents process walk failed", ex); }
            _ctx.Bus.Run(() =>
            {
                _walking = false;
                if (groups is not null) _st.SetGroups(groups);
                if (_again) Walk();
                else if (Watching) Later(2000);
                else if (DateTime.UtcNow < _burstUntil) Later(1000);
            });
        });
    }

    void Later(int ms) { if (_ctx is not null) (_walkTimer ??= new(_ => _ctx.Bus.Run(Walk))).Change(ms, Timeout.Infinite); }

    // ---------- pipe listener ----------

    async Task Listen()
    {
        var ct = _listenCts.Token;
        for (var failures = 0; failures < 5 && !_disposed && !ct.IsCancellationRequested;)
        {
            NamedPipeServerStream? s = null;
            try
            {
                s = new NamedPipeServerStream(AgentWire.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                Volatile.Write(ref _hookHealth, "listening");
                await s.WaitForConnectionAsync(ct);
                var client = s;
                s = null;
                failures = 0;
                _ = Task.Run(() => Serve(client));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
            {
                s?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _hookHealth, "unavailable");
                s?.Dispose();
                failures++;
                Log.Warn("Agents pipe failed", ex);
                try { await Task.Delay(1000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        if (!_disposed) Log.Warn("Agents pipe gave up after repeated failures");
    }

    async Task Serve(NamedPipeServerStream s)
    {
        using (s)
        {
            try
            {
                using var readCts = new CancellationTokenSource(2000);
                var line = await ReadLineUtf8Async(s, readCts.Token);
                var e = line is null ? null : JsonSerializer.Deserialize<AgentEvent>(line, Json);
                if (e is not { Session.Length: > 0 }) return;
                FirstHook(e.Session);

                if (!e.Wait)
                {
                    _ctx.Bus.Run(() => Apply(e, null));
                    return;
                }

                if (!_twoWayApproval)
                {
                    await WriteLineUtf8Async(s, JsonSerializer.Serialize(new AgentDecisionReply("ask"), ReplyJson));
                    _ctx.Bus.Run(() => Apply(e with { Wait = false }, null));
                    return;
                }

                var reqId = string.IsNullOrWhiteSpace(e.RequestId) ? Guid.NewGuid().ToString("N") : e.RequestId;
                var pending = new PendingHookRequest(reqId, new(TaskCreationOptions.RunContinuationsAsynchronously));
                lock (_pendingLock) _pendingHooks[reqId] = pending;
                try
                {
                    _ctx.Bus.Run(() => Apply(e with { RequestId = reqId }, pending));
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(AgentApprovalCoordinator.MaxTimeoutSeconds + 5));
                    var disconnectTask = WaitPipeDisconnectAsync(s, waitCts.Token);
                    var first = await Task.WhenAny(pending.Tcs.Task, disconnectTask);
                    waitCts.Cancel();
                    if (first == pending.Tcs.Task)
                    {
                        var reply = await pending.Tcs.Task;
                        await WriteLineUtf8Async(s, JsonSerializer.Serialize(reply, ReplyJson));
                    }
                    else
                    {
                        _approvals.TryResolve(new AgentApprovalResponseRequest(reqId, "ask", "Hook disconnected", Source: "hook_disconnected"));
                        pending.Tcs.TrySetResult(new AgentDecisionReply("ask"));
                        _ctx.Bus.Run(() => CancelApprovalByRequestId(reqId, "hook_disconnected"));
                    }
                }
                finally
                {
                    lock (_pendingLock) _pendingHooks.Remove(reqId);
                }
            }
            catch (Exception ex) when (ex is JsonException or OperationCanceledException or IOException) { /* one bad or slow client */ }
            catch (Exception ex) { Log.Warn("Agents event failed", ex); }
        }
    }

    static async Task<string?> ReadLineUtf8Async(Stream s, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buf = new byte[1];
        while (ms.Length < 64 * 1024)
        {
            var n = await s.ReadAsync(buf, ct);
            if (n == 0) break;
            if (buf[0] == (byte)'\n') break;
            if (buf[0] != (byte)'\r') ms.WriteByte(buf[0]);
        }
        return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
    }

    static async Task WriteLineUtf8Async(Stream s, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await s.WriteAsync(bytes);
        await s.FlushAsync();
    }

    static async Task WaitPipeDisconnectAsync(Stream s, CancellationToken ct)
    {
        var buf = new byte[1];
        try
        {
            while (await s.ReadAsync(buf, ct) > 0) { }
        }
        catch { /* pipe closed or canceled */ }
    }

    /// <summary>True for a session's first hook since start. Pipe clients run concurrently; the set is bounded.</summary>
    internal bool FirstHook(string session)
    {
        lock (_hooked)
        {
            if (_hooked.Count >= 1000) _hooked.Clear();
            return _hooked.Add(session);
        }
    }

    internal AgentsState State => _st;

    internal void ApplyForTest(AgentEvent e, bool twoWay = true)
    {
        _twoWayApproval = twoWay;
        Apply(e, null);
    }

    internal TaskCompletionSource<AgentDecisionReply> ApplyPendingForTest(AgentEvent e)
    {
        _twoWayApproval = true;
        var reqId = string.IsNullOrWhiteSpace(e.RequestId) ? Guid.NewGuid().ToString("N") : e.RequestId;
        var pending = new PendingHookRequest(reqId, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Apply(e with { Wait = true, RequestId = reqId }, pending);
        return pending.Tcs;
    }

    void Apply(AgentEvent e, PendingHookRequest? pending)
    {
        if (e.Agent is "claude" or "codex" or "antigravity") EventReceived(e.Agent);
        var s = _st.Sessions.Find(x => x.Id == e.Session || x.T3Session == e.Session);
        if (s?.T3Thread is not null)
        {
            if (e.Transcript is { Length: > 0 } transcript)
            {
                s.Transcript = transcript;
                _transcripts.Record(s.Id, s.Agent, s.Cwd, s.Title, transcript, DateTimeOffset.UtcNow);
            }
            if (e.Pid > 0 && s.Pid != e.Pid) { s.Pid = e.Pid; Watch(e.Pid); }
            TrackTool(e);
            ReadUsage(s);
            pending?.Tcs.TrySetResult(new AgentDecisionReply("ask"));
            return;
        }
        if (e.Event == "SessionEnd")
        {
            _ended.Add(e.Session);
            if (_ended.Count > 100) _ended.Clear();
            pending?.Tcs.TrySetResult(new AgentDecisionReply("ask"));
            if (s is not null) Dismiss(s);
            Later(2000);
            return;
        }
        if (e.Event == "SessionStart") _ended.Remove(e.Session);
        else if (_ended.Contains(e.Session))
        {
            pending?.Tcs.TrySetResult(new AgentDecisionReply("ask"));
            return;
        }

        if (s is null) _st.Sessions.Add(s = new AgentSession(e.Session));
        else if (e.At < s.At)
        {
            pending?.Tcs.TrySetResult(new AgentDecisionReply("ask"));
            return;
        }
        s.At = e.At;
        s.IsFallback = false;
        s.LastHookAtUtc = DateTime.UtcNow;
        if (e.Cwd.Length > 0) s.Cwd = e.Cwd;
        if (e.Agent is "claude" or "codex" or "antigravity") s.Agent = e.Agent;
        if (e.Title is { Length: > 0 } ttl && s.Title.Length == 0) s.Title = ttl;
        if (e.Transcript is { Length: > 0 } tp)
        {
            s.Transcript = tp;
            _transcripts.Record(s.Id, s.Agent, s.Cwd, s.Title, tp, DateTimeOffset.UtcNow);
        }
        if (e.Hwnd != 0) s.Window = (nint)e.Hwnd;
        else if (s.Window == 0 && s.Agent == "antigravity") s.Window = AgentNative.FindAppWindow("antigravity", s.Cwd);
        if (e.Link is { } link && (link.StartsWith("claude://code/continue?session=local_", StringComparison.Ordinal)
            || (link.StartsWith("codex://threads/", StringComparison.Ordinal) && Guid.TryParseExact(link["codex://threads/".Length..], "D", out _))))
            s.Link = link;
        if (e.Pid > 0 && s.Pid != e.Pid) { s.Pid = e.Pid; Watch(e.Pid); }
        TrackTool(e);

        var isReadOnly = AgentHook.IsReadOnlyTool(e.Tool);
        var waiting = s.Status == AgentStatus.NeedsYou && s.WaitingTool is { } wt && e.Tool is { } tool && tool != wt;
        // PreToolUse / BeforeTool only records Working; never opens an approval popup. Read-only tools are never flagged as NeedsYou.
        AgentStatus? status = e.Event switch
        {
            "SessionStart" => AgentStatus.Ready,
            "UserPromptSubmit" or "PreInvocation" => AgentStatus.Working,
            "PostToolUse" => waiting ? null : AgentStatus.Working,
            "PostInvocation" => waiting ? null : AgentStatus.Working,
            "PreToolUse" => waiting ? null : AgentStatus.Working,
            "PermissionRequest" or "approval_requested" => isReadOnly ? (waiting ? null : AgentStatus.Working) : AgentStatus.NeedsYou,
            "Notification" => e.Type switch
            {
                "permission_prompt" or "ToolPermission" or "elicitation_dialog" or "approval_requested" when !isReadOnly => AgentStatus.NeedsYou,
                null when !isReadOnly && e.Message?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true => AgentStatus.NeedsYou,
                "idle_prompt" when s.Status == AgentStatus.Working => AgentStatus.Done,
                _ => null,
            },
            "Stop" => AgentStatus.Done,
            _ => null,
        };

        var was = s.Status;
        if (status is { } st)
        {
            if (st != s.Status) s.Since = DateTime.UtcNow;
            s.Status = st;
            s.Message = st == AgentStatus.NeedsYou ? e.Message ?? "Waiting for you" : "";
            s.Summary = st == AgentStatus.NeedsYou ? (e.Summary ?? e.Message ?? e.Tool ?? "Cần xác nhận") : "";
            s.WaitingTool = st != AgentStatus.NeedsYou ? null
                : e.Event is "PermissionRequest" or "approval_requested" ? e.Tool
                : PermissionTool().Match(s.Message) is { Success: true } m ? m.Groups[1].Value : null;
        }

        if (s.Status is AgentStatus.Working or AgentStatus.Done or AgentStatus.Ready)
        {
            if (s.HasUnseenDone && s.Status == AgentStatus.Working)
            {
                s.HasUnseenDone = false;
                _ctx?.Tabs.Invalidate();
            }
            // Cancel any pending approval if the turn progressed or completed.
            CancelSessionApprovals(s.Id, "ask", "session_progressed");
        }

        ReadUsage(s);
        ReadAppTitles();

        if (s.Status == AgentStatus.NeedsYou && !isReadOnly && (pending is not null || (was != AgentStatus.NeedsYou)))
        {
            var req = new AgentApprovalRequest
            {
                RequestId = pending?.RequestId ?? Guid.NewGuid().ToString("N"),
                Session = s,
                Agent = s.Agent,
                Project = s.Name,
                Summary = s.Summary.Length > 0 ? s.Summary : s.Message,
                Tool = e.Tool,
                Questions = e.Questions,
                Window = s.Window,
                Link = s.Link,
                CanRespond2Way = pending is not null,
                ReplyTcs = pending?.Tcs,
            };
            EnqueueApproval(req, playSound: true);
            EndPeek();
        }
        else if (s.Status == AgentStatus.Done && e.Event == "Stop" && was == AgentStatus.Working && e.Type != "user_canceled")
        {
            s.HasUnseenDone = true;
            _ctx?.Tabs.Invalidate();
            if (_cfg is null || _cfg.PopupDone) ShowDoneNotice(s, playSound: true);
            EnsureForegroundHook();
        }
        else
        {
            pending?.Tcs.TrySetResult(new AgentDecisionReply("ask"));
        }

        _st.Raise();
    }

    // ---------- hybrid fallback: Antigravity Windows toasts & local DB ----------

    void OnSystemToastObserved(SystemToastObserved toast)
    {
        if (!AntigravityWatch.IsAntigravityToast(toast.AppId, toast.AppName)) return;
        var kind = AntigravityWatch.ClassifyToast(toast.Title, toast.Body);
        if (kind.Kind == AntigravityToastKind.Ignore) return;

        var session = _st.Sessions.Find(s => s.Agent == "antigravity" && !s.IsFallback && DateTime.UtcNow - s.LastHookAtUtc < TimeSpan.FromSeconds(10))
            ?? _st.Sessions.Find(s => s.Id == "antigravity-gui")
            ?? _st.Sessions.Find(s => s.Agent == "antigravity");

        if (kind.Kind == AntigravityToastKind.NeedsYou)
        {
            // If primary hook already opened an interactive approval card for Antigravity just now, don't duplicate.
            if (_st.ActiveApproval is { Agent: "antigravity", CanRespond2Way: true }) return;
            if (session is null)
            {
                session = new AgentSession("antigravity-gui") { Agent = "antigravity", IsFallback = true };
                _st.Sessions.Add(session);
            }
            session.Title = kind.Title.Length > 0 ? kind.Title : session.Title;
            session.Window = session.Window != 0 ? session.Window : AgentNative.FindAppWindow("antigravity", session.Cwd);
            session.Status = AgentStatus.NeedsYou;
            session.Since = DateTime.UtcNow;
            session.Message = kind.Message;
            session.Summary = kind.Message;

            EnqueueApproval(new AgentApprovalRequest
            {
                RequestId = "toast-" + Guid.NewGuid().ToString("N")[..8],
                Session = session,
                Agent = "antigravity",
                Project = session.Name,
                Summary = kind.Message,
                Window = session.Window,
                CanRespond2Way = false,
            }, playSound: true);
            _st.Raise();
        }
        else if (kind.Kind == AntigravityToastKind.Done)
        {
            // Avoid double popup if hook Stop just fired for Antigravity.
            if (session is { IsFallback: false, Status: AgentStatus.Done } && DateTime.UtcNow - session.Since < TimeSpan.FromSeconds(8))
                return;

            if (session is null)
            {
                session = new AgentSession("antigravity-gui") { Agent = "antigravity", IsFallback = true };
                _st.Sessions.Add(session);
            }
            if (kind.Title.Length > 0) session.Title = kind.Title;
            session.Window = session.Window != 0 ? session.Window : AgentNative.FindAppWindow("antigravity", session.Cwd);
            CancelSessionApprovals(session.Id, "ask", "session_progressed");
            session.Status = AgentStatus.Done;
            session.Message = "";
            session.Summary = "";
            session.Since = DateTime.UtcNow;
            session.HasUnseenDone = true;
            _ctx.Tabs.Invalidate();
            if (_cfg.PopupDone) ShowDoneNotice(session, playSound: true);
            EnsureForegroundHook();
            _st.Raise();
        }
    }

    void ApplyAntigravityDb(List<AntigravitySummary> summaries, nint window)
    {
        var changed = false;
        foreach (var sum in summaries)
        {
            var s = _st.Sessions.Find(x => x.Id == sum.Id);
            if (s is null)
            {
                // Import active Antigravity conversations (not old IDLE history) as hybrid fallback rows.
                if (sum.Status is not (AgentStatus.Working or AgentStatus.NeedsYou)) continue;
                s = new AgentSession(sum.Id) { Agent = "antigravity", IsFallback = true, Since = sum.ModifiedUtc };
                _st.Sessions.Add(s);
                changed = true;
            }
            if (sum.Title.Length > 0 && s.Title != sum.Title) { s.Title = sum.Title; changed = true; }
            if (sum.Cwd.Length > 0 && s.Cwd != sum.Cwd) { s.Cwd = sum.Cwd; changed = true; }
            if (window != 0 && s.Window == 0) { s.Window = window; changed = true; }

            // Only advance status from DB fallback when no recent live hook owns this session.
            var hookFresh = !s.IsFallback && DateTime.UtcNow - s.LastHookAtUtc < TimeSpan.FromSeconds(8);
            if (hookFresh) continue;

            var was = s.Status;
            if (was != sum.Status)
            {
                s.Status = sum.Status;
                s.Since = DateTime.UtcNow;
                changed = true;
                if (sum.Status == AgentStatus.NeedsYou)
                {
                    s.Message = "Antigravity cần bạn xác nhận";
                    s.Summary = string.IsNullOrEmpty(sum.Title) ? "Cần xác nhận trong Antigravity" : sum.Title;
                    EnqueueApproval(new AgentApprovalRequest
                    {
                        RequestId = "agydb-" + sum.Id,
                        Session = s,
                        Agent = "antigravity",
                        Project = s.Name,
                        Summary = s.Summary,
                        Window = s.Window,
                        CanRespond2Way = false,
                    }, playSound: true);
                }
                else
                {
                    s.Message = "";
                    s.Summary = "";
                    CancelSessionApprovals(s.Id, "ask", "session_progressed");
                    if (was == AgentStatus.Working && sum.Status == AgentStatus.Done)
                    {
                        s.HasUnseenDone = true;
                        _ctx.Tabs.Invalidate();
                        if (_cfg.PopupDone) ShowDoneNotice(s, playSound: true);
                        EnsureForegroundHook();
                    }
                }
            }
        }
        if (changed) _st.Raise();
    }

    // ---------- alerts ----------

    void TrackTool(AgentEvent e)
    {
        if (e.Tool is not ("Bash" or "PowerShell" or "run_command")) return;
        if (e.Event == "PreToolUse") { _burstUntil = DateTime.UtcNow.AddSeconds(10); Later(200); }
        else if (e.Event == "PostToolUse") { _burstUntil = default; Walk(); }
    }

    void EndPeek()
    {
        _peek?.Dispose();
        _peek = null;
        _peekFor = null;
    }

    /// <summary>Widens the pill for a moment ("api: Needs you") and plays the sound, unless in game mode or a call.</summary>
    void Alert(AgentSession s, string what, string glyph, string brush, Sound? sound)
    {
        _peek?.Dispose();
        _peek = _ctx.Shell.Peek(glyph, $"{s.Name}: {what}", brush);
        _peekFor = s.Status == AgentStatus.NeedsYou ? s : null;
        if (_peek is not null && sound is not null && !_inCall) _ctx.Sounds.Play(sound);
    }

    void EndStalePeek()
    {
        if (_peekFor is not { } p || (p.Status == AgentStatus.NeedsYou && _st.Sessions.Contains(p))) return;
        EndPeek();
    }

    void ApplySounds()
    {
        if (_cfg.SoundNeedsYou || _cfg.SoundDone)
        {
            if (_micWatch is not null) return;
            CaptureWatch w = null!;
            w = _micWatch = new CaptureWatch(CaptureWatch.Microphone, apps => _ctx.Bus.Run(() => { if (_micWatch == w) _inCall = apps.Count > 0; }));
        }
        else
        {
            _micWatch?.Dispose();
            _micWatch = null;
            _inCall = false;
        }
    }

    void ReadUsage(AgentSession s)
    {
        if (_ctx is null || s.Agent != "claude" || s.Transcript.Length == 0) return;
        if (s.UsagePending) { s.UsageStale = true; return; }
        (s.UsagePending, s.UsageStale) = (true, false);
        var (path, reader) = (s.Transcript, s.Reader ??= new UsageReader());
        Task.Run(async () =>
        {
            await Task.Delay(UsageDelay);
            Dictionary<DateOnly, Usage>? days = null;
            string? title = null;
            try { days = reader.Read(path); title = reader.Title; }
            catch (Exception ex) { Log.Warn("Reading agent usage failed", ex); }
            _ctx.Bus.Run(() =>
            {
                s.UsagePending = false;
                if (s.UsageStale && _st.Sessions.Contains(s)) ReadUsage(s);
                if (days is null)
                {
                    _st.Usage[s.Id] = new SessionUsage(s.Cwd, []) { CheckedAt = DateTime.UtcNow, Agent = s.Agent };
                    return;
                }
                if (title is not null && s.T3Thread is null && !_appTitles.ContainsKey(s.Id)) s.Title = title;
                if (reader.BytesRead > 1_000_000) MemoryTrim.AfterActivity();
                _st.Usage[s.Id] = new SessionUsage(s.Cwd, days) { CheckedAt = DateTime.UtcNow, ReadComplete = !reader.HadReadError, Agent = s.Agent };
                _st.Raise();
            });
        });
    }

    void ReadAppTitles()
    {
        if (_ctx is null) return;
        if (_titlesPending) { _titlesStale = true; return; }
        (_titlesPending, _titlesStale) = (true, false);
        var reader = _codexTitles ??= new CodexTitles();
        Task.Run(async () =>
        {
            await Task.Delay(UsageDelay);
            Dictionary<string, string>? names = null;
            try
            {
                names = reader.Read();
                foreach (var (id, title) in T3Titles.Read()) names[id] = title;
            }
            catch (Exception ex) { Log.Warn("Reading thread titles failed", ex); }
            _ctx.Bus.Run(() =>
            {
                _titlesPending = false;
                if (_titlesStale) ReadAppTitles();
                if (names is null) return;
                _appTitles = names;
                foreach (var s in _st.Sessions)
                    if (s.T3Thread is null && names.TryGetValue(s.Id, out var title)) s.Title = title;
                _st.Raise();
            });
        });
    }

    static readonly TimeSpan UsageDelay = TimeSpan.FromSeconds(3);

    [System.Text.RegularExpressions.GeneratedRegex(@"permission to use (\S+)$")]
    private static partial System.Text.RegularExpressions.Regex PermissionTool();

    void Watch(int pid)
    {
        if (!_watched.Add(pid)) return;
        Task.Run(() =>
        {
            Process p;
            try { p = Process.GetProcessById(pid); }
            catch (ArgumentException) { _ctx.Bus.Run(() => Ended(pid)); return; }
            try
            {
                p.EnableRaisingEvents = true;
                p.Exited += (_, _) => { p.Dispose(); _ctx.Bus.Run(() => Ended(pid)); };
                if (p.HasExited) _ctx.Bus.Run(() => Ended(pid));
            }
            catch (Exception ex)
            {
                p.Dispose();
                Log.Warn($"Cannot watch agent process {pid}", ex);
            }
        });
    }

    void Ended(int pid)
    {
        _watched.Remove(pid);
        foreach (var s in _st.Sessions.Where(x => x.Pid == pid && x.T3Thread is null).ToList())
            CancelSessionApprovals(s.Id, "ask", "session_ended");
        if (_st.Sessions.RemoveAll(s => s.Pid == pid && s.T3Thread is null) > 0)
        {
            _ctx.Tabs.Invalidate();
            _st.Raise();
        }
        foreach (var s in _st.Sessions.Where(s => s.Pid == pid)) s.Pid = 0;
        Walk();
    }

    void Seed()
    {
        var now = DateTime.UtcNow;
        _st.Sessions.AddRange(
        [
            new("1") { Cwd = @"C:\code\api", Title = "Rate limit the login endpoint", Status = AgentStatus.NeedsYou, Message = "Claude needs your permission to use Bash", Summary = "Bash: npm test -- --watch=false", Since = now.AddMinutes(-1), Window = 1 },
            new("2") { Cwd = @"C:\code\web", Title = "Dark mode for the settings page", Status = AgentStatus.Working, Since = now.AddMinutes(-6), Window = 1 },
            new("3") { Cwd = @"C:\code\ledge", Agent = "antigravity", Title = "Implement 2-way Glance cards", Status = AgentStatus.Done, Since = now.AddMinutes(-12), Window = 1 },
            new("4") { Cwd = @"C:\code\infra", Agent = "codex", T3Thread = "demo-t3", Title = "Upgrade the Terraform providers", Status = AgentStatus.Working, Since = now.AddMinutes(-3), Window = 1 },
        ]);
        var today = DateOnly.FromDateTime(DateTime.Now);
        _st.Usage["1"] = new(@"C:\code\api", new() { [today] = new(1_940_000, 2.14) });
        _st.Usage["2"] = new(@"C:\code\web", new() { [today] = new(612_000, 0.71), [today.AddDays(-1)] = new(3_200_000, 3.80) });
        _st.Usage["3"] = new(@"C:\code\ledge", new() { [today] = new(88_000, 0.09) });
        _st.Raise();
        _st.SetGroups(
        [
            new(11, "2", "web", "node npm-cli.js run dev", [(11, 0), (12, 0), (13, 0)], 388L << 20, 0.4, [3000], false),
            new(14, "2", "web", "node vitest.mjs --watch", [(14, 0)], 96L << 20, 1.2, [], false),
            new(15, "9", "docs", "node astro.mjs dev", [(15, 0), (16, 0)], 210L << 20, 0.1, [4321], true),
        ]);
        _seeded = _st.Sessions.ToDictionary(s => s, s => s.Status);
    }

    /// <summary>Snapshot: every demo session's status mapped from its seeded one. Returns the undo.</summary>
    Action Demo(Func<AgentStatus, AgentStatus> map, bool showApproval)
    {
        var before = _st.Sessions.ToDictionary(s => s, s => s.Status);
        var prevApproval = _st.ActiveApproval;
        var prevEnabled = _st.ApprovalButtonsEnabled;
        var prevDone = _st.ActiveDone;
        foreach (var s in _st.Sessions) s.Status = map(_seeded.GetValueOrDefault(s, s.Status));

        if (showApproval)
        {
            var demoSession = _st.Sessions.FirstOrDefault(s => s.Agent == "antigravity") ?? _st.Sessions[0];
            _st.ActiveDone = null;
            _st.ActiveApproval = new AgentApprovalRequest
            {
                RequestId = "demo-approval",
                Session = demoSession,
                Agent = "antigravity",
                Project = "qnotch-main",
                Summary = "run_command: dotnet build MyIsland.sln -c Release",
                CanRespond2Way = true,
                IsTest = true,
            };
            _st.ApprovalButtonsEnabled = true;
        }
        else
        {
            _st.ActiveApproval = null;
            _st.ActiveDone = null;
        }
        _st.Raise();
        return () =>
        {
            foreach (var (s, status) in before) s.Status = status;
            _st.ActiveApproval = prevApproval;
            _st.ApprovalButtonsEnabled = prevEnabled;
            _st.ActiveDone = prevDone;
            _st.Raise();
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _listenCts.Cancel(); } catch { }
        _remoteResponseSub?.Dispose();
        _remoteResponseSub = null;
        ReleaseForegroundHook();
        _micWatch?.Dispose();
        _micWatch = null;
        _walkTimer?.Dispose();
        _walkTimer = null;
        _antigravityWatch?.Dispose();
        _antigravityWatch = null;
        _clock?.Stop();
        _lockTimer?.Stop();
        _doneTimer?.Stop();
        _approvals.Dispose();
        lock (_pendingLock)
        {
            foreach (var p in _pendingHooks.Values)
                p.Tcs.TrySetResult(new AgentDecisionReply("ask"));
            _pendingHooks.Clear();
        }
        _listenCts.Dispose();
    }
}
