using MyIsland.Modules.Agents;
using MyIsland.Modules.Remote.Core;

namespace MyIsland.Modules.Remote;

/// <summary>
/// Adapter bridging <see cref="IAgentApprovalBridge"/> and <see cref="AgentsModule"/> into
/// the WPF-free <see cref="IRemoteAgentBridge"/> contract used by <see cref="RemoteHost"/>.
/// Strictly returns DTOs without OS filesystem paths and maps resolution conflicts cleanly to HTTP 409/410/422.
/// </summary>
public sealed class RemoteAgentBridgeAdapter : IRemoteAgentBridge
{
    readonly IAgentApprovalBridge? _approvalBridge;
    readonly AgentsModule? _agentsModule;
    readonly Func<bool> _isDesktopOnline;

    public bool IsDesktopOnline => _approvalBridge is not null && _isDesktopOnline();

    public RemoteAgentBridgeAdapter(
        IAgentApprovalBridge? approvalBridge,
        AgentsModule? agentsModule = null,
        Func<bool>? isDesktopOnline = null)
    {
        _approvalBridge = approvalBridge;
        _agentsModule = agentsModule ?? approvalBridge as AgentsModule;
        _isDesktopOnline = isDesktopOnline ?? (() => true);
    }

    public ApprovalsListResponse GetPendingApprovals()
    {
        if (_approvalBridge is null || !_isDesktopOnline())
            throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Agent approvals bridge is not available.");

        var list = _approvalBridge.GetPendingApprovals()
            .Select(ToApprovalDto)
            .ToList();
        return new ApprovalsListResponse(RemoteJson.SchemaVersion, DesktopOnline: true, list);
    }

    public ApprovalRespondResponse RespondApproval(string requestId, ApprovalRespondRequest request, string deviceId)
    {
        if (_approvalBridge is null || !_isDesktopOnline())
            throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Agent approvals bridge is not available.");

        if (string.IsNullOrWhiteSpace(requestId))
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "request_id is required.");

        IReadOnlyList<AgentQuestionAnswer>? answers = null;
        if (request.Answers is { Count: > 0 })
        {
            answers = request.Answers
                .Select(a => new AgentQuestionAnswer(
                    a.QuestionId,
                    a.SelectedLabels ?? [],
                    a.OtherText))
                .ToList();
        }

        var source = string.IsNullOrWhiteSpace(deviceId) ? "remote" : $"remote:{deviceId}";
        var res = _approvalBridge.TryResolveApproval(new AgentApprovalResponseRequest(
            RequestId: requestId,
            Decision: request.Decision,
            Reason: request.Reason,
            Answers: answers,
            ExpectedVersion: request.ExpectedVersion,
            ConfirmHighRisk: request.ConfirmHighRisk,
            Source: source));

        switch (res.Status)
        {
            case AgentApprovalResolveStatus.Applied:
                return new ApprovalRespondResponse(
                    RemoteJson.SchemaVersion,
                    res.RequestId,
                    res.Resolution ?? request.Decision,
                    res.ResolvedBy ?? source,
                    (res.ResolvedAt ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("O"));

            case AgentApprovalResolveStatus.Conflict:
                if (string.Equals(res.ResolvedBy, "timeout", StringComparison.Ordinal)
                    || string.Equals(res.ResolvedBy, "hook_disconnected", StringComparison.Ordinal))
                {
                    throw new RemoteApiException(
                        RemoteErrorCodes.Gone,
                        res.Message ?? "Approval request is no longer active.",
                        details: new Dictionary<string, object?>
                        {
                            ["resolved_by"] = res.ResolvedBy,
                            ["resolution"] = res.Resolution,
                            ["resolved_at"] = res.ResolvedAt?.UtcDateTime.ToString("O"),
                        });
                }
                throw new RemoteApiException(
                    RemoteErrorCodes.Conflict,
                    res.Message ?? "Approval was already resolved.",
                    details: new Dictionary<string, object?>
                    {
                        ["resolved_by"] = res.ResolvedBy,
                        ["resolution"] = res.Resolution,
                        ["resolved_at"] = res.ResolvedAt?.UtcDateTime.ToString("O"),
                    });

            case AgentApprovalResolveStatus.Expired:
                throw new RemoteApiException(
                    RemoteErrorCodes.Gone,
                    res.Message ?? "Approval request expired.",
                    details: new Dictionary<string, object?>
                    {
                        ["resolved_by"] = res.ResolvedBy ?? "timeout",
                        ["resolution"] = res.Resolution ?? "ask",
                        ["resolved_at"] = res.ResolvedAt?.UtcDateTime.ToString("O"),
                    });

            case AgentApprovalResolveStatus.NotFound:
                throw new RemoteApiException(
                    RemoteErrorCodes.NotFound,
                    res.Message ?? "Approval request not found.");

            case AgentApprovalResolveStatus.InvalidDecision:
                throw new RemoteApiException(
                    RemoteErrorCodes.Unprocessable,
                    res.Message ?? "Decision must be allow, deny, or ask.");

            case AgentApprovalResolveStatus.HighRiskConfirmationRequired:
                throw new RemoteApiException(
                    RemoteErrorCodes.Unprocessable,
                    res.Message ?? "High-risk tool approval requires confirm_high_risk=true.");

            case AgentApprovalResolveStatus.NotTwoWay:
                throw new RemoteApiException(
                    RemoteErrorCodes.Unprocessable,
                    res.Message ?? "This approval does not support 2-way responses.");

            default:
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Unable to process approval response.");
        }
    }

    public IReadOnlyList<SessionSummaryDto> GetSessions()
    {
        if (_agentsModule is null || !_isDesktopOnline()) return [];
        return _agentsModule.GetSessionSnapshots()
            .Select(ToSessionDto)
            .ToList();
    }

    public SessionSummaryDto? GetSession(string sessionId)
    {
        if (_agentsModule is null || !_isDesktopOnline() || string.IsNullOrWhiteSpace(sessionId)) return null;
        var found = _agentsModule.GetSessionSnapshots()
            .FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
        return found is null ? null : ToSessionDto(found);
    }

    public bool HasTranscript(string sessionId) =>
        _agentsModule is not null && _isDesktopOnline() && _agentsModule.HasTranscript(sessionId);

    public async Task<TranscriptPageResponse> ReadTranscriptAsync(
        string sessionId,
        string? cursor = null,
        int limit = AgentTranscriptReader.DefaultLimit,
        string direction = "backward",
        CancellationToken ct = default)
    {
        if (_agentsModule is null || !_isDesktopOnline())
            throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Agent transcript source is not available.");

        var page = await _agentsModule.ReadTranscriptAsync(sessionId, cursor, limit, direction, ct);
        return ToTranscriptResponse(page);
    }

    public static ApprovalDto ToApprovalDto(AgentApprovalSnapshot s)
    {
        ApprovalQuestionPayloadDto? question = null;
        if (s.Questions is { Count: > 0 })
        {
            question = new ApprovalQuestionPayloadDto(
                s.Questions.Select(q => new ApprovalQuestionItemDto(
                    q.Id,
                    q.Header,
                    q.Prompt,
                    q.MultiSelect,
                    q.AllowOther,
                    q.Options.Select(o => new ApprovalQuestionOptionDto(o.Label, o.Description)).ToList())).ToList());
        }

        return new ApprovalDto(
            RequestId: s.RequestId,
            SessionId: s.SessionId,
            Agent: s.Agent,
            ProjectAlias: s.ProjectAlias,
            Kind: s.Kind,
            Tool: s.Tool,
            RiskLevel: s.RiskLevel,
            Summary: s.Summary,
            Detail: s.Detail,
            CanRespond2Way: s.CanRespond2Way,
            Version: s.Version,
            CreatedAt: s.CreatedAt.UtcDateTime.ToString("O"),
            ExpiresAt: s.ExpiresAt.UtcDateTime.ToString("O"),
            Question: question);
    }

    public static TranscriptPageResponse ToTranscriptResponse(TranscriptPage page) =>
        new(
            SchemaVersion: RemoteJson.SchemaVersion,
            SessionId: page.SessionId,
            Provider: page.Provider,
            Direction: page.Direction,
            Status: page.Status,
            Items: page.Items.Select(i => new TranscriptItemDto(
                i.ItemId,
                i.Role,
                i.Kind,
                i.Ts,
                i.Text,
                i.Tool,
                i.Summary,
                i.Truncated,
                i.OriginalBytes)).ToList(),
            PrevCursor: page.PrevCursor,
            NextCursor: page.NextCursor,
            HasMore: page.HasMore,
            SkippedInvalidLines: page.SkippedInvalidLines,
            Error: page.Error);

    static SessionSummaryDto ToSessionDto(AgentsModule.AgentSessionSnapshot s)
    {
        var projectId = "";
        if (!string.IsNullOrWhiteSpace(s.ProjectPath))
        {
            try { projectId = SessionRunnerService.ComputeProjectId(Path.GetFullPath(s.ProjectPath)); }
            catch { projectId = ""; }
        }

        return new SessionSummaryDto(
            SessionId: s.SessionId,
            Provider: s.Provider,
            ProjectId: projectId,
            ProjectAlias: s.ProjectAlias,
            Title: s.Title,
            Status: s.Status,
            TrackingSource: s.TrackingSource,
            UpdatedAt: s.UpdatedAtUtc.UtcDateTime.ToString("O"),
            HasTranscript: s.HasTranscript,
            CanContinue: false,
            ActiveRunCount: s.Status == "working" ? 1 : 0,
            LastError: null);
    }
}
