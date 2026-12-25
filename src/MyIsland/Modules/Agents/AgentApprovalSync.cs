using System.Text.Json.Serialization;

namespace MyIsland.Modules.Agents;

/// <summary>One option inside an <c>AskUserQuestion</c> prompt. WPF-free so <see cref="AgentHook"/> can use it before WPF loads.</summary>
public sealed record AgentQuestionOption(string Label, string? Description = null);

/// <summary>Structured question extracted from <c>AskUserQuestion</c> tool input for 2-way desktop and remote rendering.</summary>
public sealed record AgentQuestionItem(
    string Id,
    string Header,
    string Prompt,
    bool MultiSelect,
    bool AllowOther,
    IReadOnlyList<AgentQuestionOption> Options);

/// <summary>Structured user answer returned for one <see cref="AgentQuestionItem"/>.</summary>
public sealed record AgentQuestionAnswer(
    string QuestionId,
    IReadOnlyList<string> SelectedLabels,
    string? OtherText = null);

/// <summary>Server-to-hook decision sent back over the duplex <c>MyIsland.Agents</c> pipe when <see cref="AgentEvent.Wait"/> is true.</summary>
internal sealed record AgentDecisionReply(
    string Decision,
    string? Reason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AgentQuestionAnswer>? Answers = null);

/// <summary>Immutable snapshot of a pending approval request matching Remote Companion v1 schema (WPF-free).</summary>
public sealed record AgentApprovalSnapshot(
    string RequestId,
    string SessionId,
    string Agent,
    string ProjectAlias,
    string Kind,
    string? Tool,
    string RiskLevel,
    string Summary,
    string? Detail,
    bool CanRespond2Way,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<AgentQuestionItem>? Questions = null);

public enum AgentApprovalResolveStatus
{
    Applied,
    Conflict,
    Expired,
    NotFound,
    InvalidDecision,
    HighRiskConfirmationRequired,
    NotTwoWay,
}

public sealed record AgentApprovalResolveResult(
    AgentApprovalResolveStatus Status,
    string RequestId,
    string? Resolution = null,
    string? ResolvedBy = null,
    DateTimeOffset? ResolvedAt = null,
    string? Message = null);

public sealed record AgentApprovalResponseRequest(
    string RequestId,
    string Decision,
    string? Reason = null,
    IReadOnlyList<AgentQuestionAnswer>? Answers = null,
    int? ExpectedVersion = null,
    bool ConfirmHighRisk = false,
    string Source = "remote");

/// <summary>Posted on EventBus when an approval or question prompt becomes pending.</summary>
public sealed record AgentApprovalCreatedEvent(AgentApprovalSnapshot Approval);

/// <summary>Posted on EventBus when a pending approval is resolved by PC Glance, remote phone, IDE focus, disconnect, or timeout.</summary>
public sealed record AgentApprovalResolvedEvent(
    string RequestId,
    string SessionId,
    string Resolution,
    string ResolvedBy,
    DateTimeOffset ResolvedAt,
    string? Reason = null);

/// <summary>Posted on EventBus by a paired remote bridge to answer a waiting approval or question prompt.</summary>
public sealed record AgentApprovalRemoteResponse(
    AgentApprovalResponseRequest Request,
    Action<AgentApprovalResolveResult>? Callback = null);

/// <summary>Clean thread-safe contract for remote bridges to query and respond to active agent approvals without touching pipe internals.</summary>
public interface IAgentApprovalBridge
{
    IReadOnlyList<AgentApprovalSnapshot> GetPendingApprovals();
    AgentApprovalResolveResult TryResolveApproval(AgentApprovalResponseRequest request);
}

/// <summary>Classifies agent tool calls into v1 risk levels (<c>low</c> | <c>medium</c> | <c>high</c>).</summary>
public static class AgentApprovalRisk
{
    static readonly HashSet<string> HighRiskTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bash", "PowerShell", "run_command", "Terminal", "Shell", "Execute", "command", "cmd",
        "send_command_input", "WebFetch", "http_request", "delete_file", "remove_file", "rm",
    };

    static readonly HashSet<string> LowRiskTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "AskUserQuestion", "ask_question", "ask_user",
    };

    public static string Classify(string? tool)
    {
        if (string.IsNullOrWhiteSpace(tool)) return "medium";
        var t = tool.Trim();
        if (LowRiskTools.Contains(t) || AgentHook.IsReadOnlyTool(t)) return "low";
        if (HighRiskTools.Contains(t)) return "high";
        if (t.Contains("bash", StringComparison.OrdinalIgnoreCase)
            || t.Contains("shell", StringComparison.OrdinalIgnoreCase)
            || t.Contains("powershell", StringComparison.OrdinalIgnoreCase)
            || t.Contains("command", StringComparison.OrdinalIgnoreCase)
            || t.Contains("exec", StringComparison.OrdinalIgnoreCase)
            || t.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || t.Contains("remove", StringComparison.OrdinalIgnoreCase)
            || t.Contains("terminal", StringComparison.OrdinalIgnoreCase)
            || t.Contains("fetch", StringComparison.OrdinalIgnoreCase)
            || t.Contains("kill", StringComparison.OrdinalIgnoreCase))
            return "high";
        return "medium";
    }
}

/// <summary>
/// Thread-safe, single-winner CAS coordinator for pending 2-way agent approvals and <c>AskUserQuestion</c> prompts.
/// Guarantees that at most one source (PC Glance, remote phone, IDE foreground, disconnect, or timeout) resolves a request,
/// wakes the waiting hook <see cref="TaskCompletionSource{TResult}"/> exactly once, and emits consistent resolution metadata.
/// </summary>
internal sealed class AgentApprovalCoordinator : IDisposable
{
    /// <summary>Hard ceiling strictly below <see cref="AgentHook.ReplyTimeoutMs"/> (295 s) per remote-companion v1 contract.</summary>
    public const int MaxTimeoutSeconds = 290;
    const int MaxHistory = 256;

    sealed class Entry
    {
        public required AgentApprovalSnapshot Snapshot { get; init; }
        public TaskCompletionSource<AgentDecisionReply>? ReplyTcs { get; init; }
        public bool IsTest { get; init; }
        public Timer? TimeoutTimer { get; set; }
    }

    readonly object _gate = new();
    readonly Func<DateTimeOffset> _utcNow;
    readonly Dictionary<string, Entry> _pending = new(StringComparer.Ordinal);
    readonly Dictionary<string, AgentApprovalResolvedEvent> _history = new(StringComparer.Ordinal);
    readonly Queue<string> _historyOrder = new();
    bool _disposed;

    public event Action<AgentApprovalSnapshot>? ApprovalCreated;
    public event Action<AgentApprovalResolvedEvent>? ApprovalResolved;

    public AgentApprovalCoordinator(Func<DateTimeOffset>? utcNow = null) =>
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

    public AgentApprovalSnapshot Register(
        string requestId,
        string sessionId,
        string agent,
        string projectAlias,
        string? tool,
        string summary,
        string? detail,
        bool canRespond2Way,
        TaskCompletionSource<AgentDecisionReply>? replyTcs,
        IReadOnlyList<AgentQuestionItem>? questions = null,
        TimeSpan? timeout = null,
        bool isTest = false,
        bool replaceSameSession = true,
        bool armTimer = true)
    {
        var now = _utcNow();
        var maxSpan = TimeSpan.FromSeconds(MaxTimeoutSeconds);
        var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero && t < maxSpan ? t : maxSpan;
        var expiresAt = now + effectiveTimeout;

        var isQuestion = (questions is { Count: > 0 })
            || string.Equals(tool, "AskUserQuestion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, "ask_question", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, "ask_user", StringComparison.OrdinalIgnoreCase);

        var snapshot = new AgentApprovalSnapshot(
            RequestId: requestId,
            SessionId: sessionId,
            Agent: agent,
            ProjectAlias: projectAlias,
            Kind: isQuestion ? "ask_user_question" : "tool_permission",
            Tool: tool,
            RiskLevel: isQuestion ? "low" : AgentApprovalRisk.Classify(tool),
            Summary: summary,
            Detail: detail,
            CanRespond2Way: canRespond2Way,
            Version: 1,
            CreatedAt: now,
            ExpiresAt: expiresAt,
            Questions: questions is { Count: > 0 } ? questions : null);

        List<(Entry Entry, AgentApprovalResolvedEvent Evt)> superseded = [];

        lock (_gate)
        {
            if (_disposed)
            {
                replyTcs?.TrySetResult(new AgentDecisionReply("ask"));
                return snapshot;
            }

            if (replaceSameSession)
            {
                foreach (var old in _pending.Values.Where(e => string.Equals(e.Snapshot.SessionId, sessionId, StringComparison.Ordinal)).ToList())
                {
                    var ev = CompleteLocked(old, "ask", "superseded", null, now);
                    superseded.Add((old, ev));
                }
            }
            else if (_pending.TryGetValue(requestId, out var dup))
            {
                var ev = CompleteLocked(dup, "ask", "superseded", null, now);
                superseded.Add((dup, ev));
            }

            var entry = new Entry
            {
                Snapshot = snapshot,
                ReplyTcs = replyTcs,
                IsTest = isTest,
            };

            if (armTimer)
            {
                entry.TimeoutTimer = new Timer(_ =>
                {
                    try { ExpireRequest(requestId); }
                    catch { /* never throw on timer thread */ }
                }, null, effectiveTimeout, Timeout.InfiniteTimeSpan);
            }

            _pending[requestId] = entry;
        }

        foreach (var (oldEntry, ev) in superseded)
        {
            oldEntry.ReplyTcs?.TrySetResult(new AgentDecisionReply("ask"));
            ApprovalResolved?.Invoke(ev);
        }

        if (!isTest)
            ApprovalCreated?.Invoke(snapshot);

        return snapshot;
    }

    public IReadOnlyList<AgentApprovalSnapshot> GetPending(bool includeTest = false)
    {
        var now = _utcNow();
        List<(Entry Entry, AgentApprovalResolvedEvent Evt)> expired = [];
        List<AgentApprovalSnapshot> active;

        lock (_gate)
        {
            foreach (var entry in _pending.Values.ToList())
            {
                if (now >= entry.Snapshot.ExpiresAt)
                {
                    var ev = CompleteLocked(entry, "ask", "timeout", "Approval request timed out.", now);
                    expired.Add((entry, ev));
                }
            }
            active = _pending.Values
                .Where(e => includeTest || !e.IsTest)
                .OrderBy(e => e.Snapshot.CreatedAt)
                .Select(e => e.Snapshot)
                .ToList();
        }

        foreach (var (entry, ev) in expired)
        {
            entry.ReplyTcs?.TrySetResult(new AgentDecisionReply("ask", ev.Reason));
            if (!entry.IsTest)
                ApprovalResolved?.Invoke(ev);
        }

        return active;
    }

    public AgentApprovalResolveResult TryResolve(AgentApprovalResponseRequest request)
    {
        var decision = request.Decision?.Trim().ToLowerInvariant() ?? "";
        if (decision is not ("allow" or "deny" or "ask"))
            return new(AgentApprovalResolveStatus.InvalidDecision, request.RequestId, Message: "Decision must be allow, deny, or ask.");

        var now = _utcNow();
        Entry? wonEntry = null;
        AgentApprovalResolvedEvent? resolvedEvt = null;
        bool wasTimeout = false;

        lock (_gate)
        {
            if (!_pending.TryGetValue(request.RequestId, out var entry))
            {
                if (_history.TryGetValue(request.RequestId, out var prev))
                {
                    var status = string.Equals(prev.ResolvedBy, "timeout", StringComparison.Ordinal)
                        ? AgentApprovalResolveStatus.Expired
                        : AgentApprovalResolveStatus.Conflict;
                    return new(status, request.RequestId, prev.Resolution, prev.ResolvedBy, prev.ResolvedAt,
                        status == AgentApprovalResolveStatus.Expired
                            ? "Approval request already expired."
                            : $"Approval was already resolved by {prev.ResolvedBy}.");
                }
                return new(AgentApprovalResolveStatus.NotFound, request.RequestId, Message: "Approval request not found.");
            }

            if (now >= entry.Snapshot.ExpiresAt)
            {
                resolvedEvt = CompleteLocked(entry, "ask", "timeout", "Approval request timed out.", now);
                wonEntry = entry;
                wasTimeout = true;
            }
            else if (request.ExpectedVersion is { } expected && expected != entry.Snapshot.Version)
            {
                return new(AgentApprovalResolveStatus.Conflict, request.RequestId,
                    Message: $"Version mismatch (expected {expected}, current {entry.Snapshot.Version}).");
            }
            else if (!entry.Snapshot.CanRespond2Way && decision is "allow" or "deny")
            {
                return new(AgentApprovalResolveStatus.NotTwoWay, request.RequestId,
                    Message: "This fallback approval does not support 2-way allow/deny; use ask to focus on PC.");
            }
            else if (string.Equals(entry.Snapshot.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                && decision == "allow"
                && !request.ConfirmHighRisk)
            {
                return new(AgentApprovalResolveStatus.HighRiskConfirmationRequired, request.RequestId,
                    Message: "High-risk tool approval requires confirm_high_risk=true.");
            }
            else
            {
                var reason = request.Reason ?? (decision == "deny" ? "Denied from MyIsland" : null);
                var source = string.IsNullOrWhiteSpace(request.Source) ? "remote" : request.Source.Trim();
                resolvedEvt = CompleteLocked(entry, decision, source, reason, now);
                wonEntry = entry;
            }
        }

        var reply = wasTimeout
            ? new AgentDecisionReply("ask", resolvedEvt!.Reason)
            : new AgentDecisionReply(
                resolvedEvt!.Resolution,
                resolvedEvt.Reason,
                request.Answers is { Count: > 0 } ? request.Answers : null);

        wonEntry!.ReplyTcs?.TrySetResult(reply);

        if (!wonEntry.IsTest)
            ApprovalResolved?.Invoke(resolvedEvt!);

        if (wasTimeout)
            return new(AgentApprovalResolveStatus.Expired, request.RequestId, "ask", "timeout", resolvedEvt!.ResolvedAt, "Approval request timed out.");

        return new(AgentApprovalResolveStatus.Applied, request.RequestId, resolvedEvt!.Resolution, resolvedEvt.ResolvedBy, resolvedEvt.ResolvedAt);
    }

    public int ResolveBySession(string sessionId, string decision, string resolvedBy)
    {
        var now = _utcNow();
        List<(Entry Entry, AgentApprovalResolvedEvent Evt)> resolved = [];
        lock (_gate)
        {
            foreach (var entry in _pending.Values.Where(e => string.Equals(e.Snapshot.SessionId, sessionId, StringComparison.Ordinal)).ToList())
            {
                var ev = CompleteLocked(entry, decision, resolvedBy, null, now);
                resolved.Add((entry, ev));
            }
        }
        foreach (var (entry, ev) in resolved)
        {
            entry.ReplyTcs?.TrySetResult(new AgentDecisionReply(ev.Resolution));
            if (!entry.IsTest)
                ApprovalResolved?.Invoke(ev);
        }
        return resolved.Count;
    }

    public int ResolveAll(string decision, string resolvedBy)
    {
        var now = _utcNow();
        List<(Entry Entry, AgentApprovalResolvedEvent Evt)> resolved = [];
        lock (_gate)
        {
            foreach (var entry in _pending.Values.ToList())
            {
                var ev = CompleteLocked(entry, decision, resolvedBy, null, now);
                resolved.Add((entry, ev));
            }
        }
        foreach (var (entry, ev) in resolved)
        {
            entry.ReplyTcs?.TrySetResult(new AgentDecisionReply(ev.Resolution));
            if (!entry.IsTest)
                ApprovalResolved?.Invoke(ev);
        }
        return resolved.Count;
    }

    void ExpireRequest(string requestId)
    {
        var now = _utcNow();
        Entry? entry;
        AgentApprovalResolvedEvent ev;
        lock (_gate)
        {
            if (!_pending.TryGetValue(requestId, out entry)) return;
            ev = CompleteLocked(entry, "ask", "timeout", "Approval request timed out.", now);
        }
        entry.ReplyTcs?.TrySetResult(new AgentDecisionReply("ask", ev.Reason));
        if (!entry.IsTest)
            ApprovalResolved?.Invoke(ev);
    }

    AgentApprovalResolvedEvent CompleteLocked(Entry entry, string resolution, string resolvedBy, string? reason, DateTimeOffset now)
    {
        _pending.Remove(entry.Snapshot.RequestId);
        entry.TimeoutTimer?.Dispose();
        entry.TimeoutTimer = null;

        var ev = new AgentApprovalResolvedEvent(entry.Snapshot.RequestId, entry.Snapshot.SessionId, resolution, resolvedBy, now, reason);
        _history[ev.RequestId] = ev;
        _historyOrder.Enqueue(ev.RequestId);
        while (_historyOrder.Count > MaxHistory)
        {
            var oldest = _historyOrder.Dequeue();
            _history.Remove(oldest);
        }
        return ev;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        ResolveAll("ask", "hook_disconnected");
    }
}
