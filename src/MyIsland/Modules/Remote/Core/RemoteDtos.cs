using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyIsland.Modules.Remote.Core;

public static class RemoteJson
{
    public const int SchemaVersion = 1;
    public const int MaxDepth = 32;

    public static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = MaxDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static readonly JsonSerializerOptions Relaxed = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        MaxDepth = MaxDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Relaxed);
    public static byte[] SerializeUtf8<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Relaxed);

    public static bool TryDeserializeStrict<T>(ReadOnlySpan<byte> utf8, out T? value, out string? error)
    {
        try
        {
            value = JsonSerializer.Deserialize<T>(utf8, Strict);
            if (value is null)
            {
                error = "Request body cannot be null.";
                return false;
            }
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            value = default;
            error = $"Invalid JSON payload: {ex.Message}";
            return false;
        }
    }
}

public sealed record RemoteErrorEnvelope(
    int SchemaVersion,
    RemoteErrorBody Error);

public sealed record RemoteErrorBody(
    string Code,
    string Message,
    int? RetryAfterSeconds,
    Dictionary<string, object?> Details);

public sealed record HealthResponse(
    int SchemaVersion,
    string Status,
    bool DesktopOnline,
    bool E2eeRequired,
    bool PairingOpen);

public sealed record PairCompleteRequest(
    string PairingId,
    string Code,
    string DeviceName,
    string? DevicePubkey,
    List<string>? RequestedScopes);

public sealed record PairCompleteResponse(
    int SchemaVersion,
    string DeviceId,
    string PcLabel,
    List<string> GrantedScopes,
    string AccessToken,
    string AccessExpiresAt,
    string RefreshToken,
    string RefreshExpiresAt,
    string ServerPubkeyFingerprint);

public sealed record RefreshRequest(
    string DeviceId,
    string RefreshToken);

public sealed record RefreshResponse(
    string AccessToken,
    string AccessExpiresAt,
    string RefreshToken,
    string RefreshExpiresAt);

public sealed record DeviceDto(
    string DeviceId,
    string DeviceName,
    List<string> Scopes,
    string CreatedAt,
    string LastSeenAt,
    string? RevokedAt);

public sealed record DevicesResponse(
    int SchemaVersion,
    List<DeviceDto> Devices);

public sealed record FileRootDto(
    string RootId,
    string Label,
    string Kind,
    int? Count,
    bool Readonly);

public sealed record FileRootsResponse(
    int SchemaVersion,
    List<FileRootDto> Roots,
    bool InboxEnabled);

public sealed record FileEntryDto(
    string Handle,
    string Name,
    bool IsDir,
    long Size,
    string Mime,
    string ModifiedAt,
    string Etag,
    bool Missing);

public sealed record FileEntriesResponse(
    int SchemaVersion,
    string RootId,
    string Path,
    List<FileEntryDto> Entries,
    string? NextCursor);

public sealed record CreateUploadRequest(
    string Name,
    long Size,
    int? ChunkSize,
    string? Sha256,
    string? ClientUploadId);

public sealed record CreateUploadResponse(
    int SchemaVersion,
    string UploadId,
    int ChunkSize,
    long MaxSize,
    string ExpiresAt,
    List<int> ReceivedChunks);

public sealed record UploadStatusResponse(
    int SchemaVersion,
    string UploadId,
    string Name,
    long ExpectedSize,
    int ChunkSize,
    int TotalChunks,
    List<int> ReceivedChunks,
    long BytesReceivedContiguous,
    bool Complete,
    string ExpiresAt);

public sealed record UploadPartResponse(
    int Index,
    long BytesReceivedContiguous,
    bool Complete);

public sealed record CommitUploadResponse(
    string SavedName,
    long Size,
    string Sha256);

public sealed record InboxTextRequest(
    string Text,
    string? Title);

public sealed record InboxTextResponse(
    int SchemaVersion,
    string Id,
    int Length);

/// <summary>Placeholder envelope for future E2EE relay transport (schema v1 reserved).</summary>
public sealed record E2eeEnvelope(
    int E2ee,
    string Kid,
    long Seq,
    string Nonce,
    string Ct);

/// <summary>WebSocket v1 envelope shared by C->S and S->C messages.</summary>
public sealed record WsEnvelope(
    int V,
    string Type,
    long? Seq,
    string? Id,
    string? Ts,
    JsonElement? Payload);

// ---------- Phase 3: Two-way Agent Approvals & Read-only Transcript v1 ----------

public sealed record ApprovalQuestionOptionDto(
    string Label,
    string? Description);

public sealed record ApprovalQuestionItemDto(
    string Id,
    string Header,
    string Prompt,
    bool MultiSelect,
    bool AllowOther,
    List<ApprovalQuestionOptionDto> Options);

public sealed record ApprovalQuestionPayloadDto(
    List<ApprovalQuestionItemDto> Items);

public sealed record ApprovalDto(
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
    string CreatedAt,
    string ExpiresAt,
    ApprovalQuestionPayloadDto? Question);

public sealed record ApprovalsListResponse(
    int SchemaVersion,
    bool DesktopOnline,
    List<ApprovalDto> Approvals);

public sealed record ApprovalQuestionAnswerDto(
    string QuestionId,
    List<string> SelectedLabels,
    string? OtherText = null);

public sealed record ApprovalRespondRequest(
    string Decision,
    string? Reason = null,
    List<ApprovalQuestionAnswerDto>? Answers = null,
    int? ExpectedVersion = null,
    bool ConfirmHighRisk = false);

public sealed record ApprovalRespondResponse(
    int SchemaVersion,
    string RequestId,
    string Resolution,
    string ResolvedBy,
    string ResolvedAt);

public sealed record TranscriptItemDto(
    string ItemId,
    string Role,
    string Kind,
    string? Ts,
    string? Text,
    string? Tool,
    string? Summary,
    bool Truncated,
    int? OriginalBytes);

public sealed record TranscriptPageResponse(
    int SchemaVersion,
    string SessionId,
    string Provider,
    string Direction,
    string Status,
    List<TranscriptItemDto> Items,
    string? PrevCursor,
    string? NextCursor,
    bool HasMore,
    int SkippedInvalidLines,
    string? Error);

// ---------- Phase 4: Whitelisted Project Start & Remote Chat v1 ----------

public sealed record ProjectDto(
    string ProjectId,
    string Alias,
    List<string> AvailableProviders,
    int ActiveRuns);

public sealed record ProjectsResponse(
    int SchemaVersion,
    List<ProjectDto> Projects);

public sealed record StartSessionRequest(
    string ProjectId,
    string Provider,
    string Prompt,
    string? Model,
    string? PermissionMode,
    string? ClientRequestId);

public sealed record StartSessionResponse(
    int SchemaVersion,
    string SessionId,
    string RunId,
    string Status);

public sealed record SendMessageRequest(
    string Text,
    string? ClientMessageId);

public sealed record SendMessageResponse(
    string RunId,
    string Status);

public sealed record CancelSessionResponse(
    string SessionId,
    string Status);

public sealed record SessionSummaryDto(
    string SessionId,
    string Provider,
    string ProjectId,
    string ProjectAlias,
    string Title,
    string Status,
    string TrackingSource,
    string UpdatedAt,
    bool HasTranscript,
    bool CanContinue,
    int ActiveRunCount,
    string? LastError);

public sealed record SessionsListResponse(
    int SchemaVersion,
    string Coverage,
    List<SessionSummaryDto> Sessions,
    string? NextCursor);

// ---------- Phase 5: Headless RemoteHost Command Queue & Wake-on-LAN ----------

public sealed record HostCommandDto(
    string CommandId,
    string Kind,
    string? SessionId,
    string? TargetMac,
    string Status,
    string CreatedAt,
    string? CompletedAt,
    string? Error);

public sealed record HostCommandsResponse(
    int SchemaVersion,
    List<HostCommandDto> Commands);

public sealed record WakeOnLanRequest(
    string MacAddress,
    string? BroadcastAddress,
    int? Port);

public sealed record WakeOnLanResponse(
    int SchemaVersion,
    bool Sent,
    string MacAddress,
    string TargetEndpoint,
    string? CommandId);
