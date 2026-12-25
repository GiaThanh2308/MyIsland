namespace MyIsland.Modules.Remote.Core;

/// <summary>Standard OAuth-like scopes defined by Remote Companion v1.</summary>
public static class RemoteScopes
{
    public const string FilesRead = "files:read";
    public const string FilesWrite = "files:write";
    public const string AgentsApprove = "agents:approve";
    public const string SessionsRead = "sessions:read";
    public const string SessionsStart = "sessions:start";
    public const string ChatWrite = "chat:write";
    public const string DevicesRead = "devices:read";

    public static readonly IReadOnlyList<string> All =
    [
        FilesRead,
        FilesWrite,
        AgentsApprove,
        SessionsRead,
        SessionsStart,
        ChatWrite,
    ];

    public static readonly IReadOnlyList<string> DefaultGranted =
    [
        FilesRead,
        FilesWrite,
        AgentsApprove,
        SessionsRead,
    ];

    public static bool IsValid(string scope) =>
        scope is FilesRead or FilesWrite or AgentsApprove or SessionsRead or SessionsStart or ChatWrite or DevicesRead;
}

/// <summary>Persisted device record. Never contains plaintext tokens, only HMAC-SHA256 hashes.</summary>
public sealed class RemoteDeviceRecord
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string? DevicePubKey { get; set; }
    public List<string> Scopes { get; set; } = [];
    public string AccessTokenHash { get; set; } = "";
    public DateTimeOffset AccessExpiresAt { get; set; }
    public string RefreshTokenHash { get; set; } = "";
    public DateTimeOffset RefreshExpiresAt { get; set; }
    /// <summary>Previous rotated refresh token hash for reuse detection.</summary>
    public string? PreviousRefreshTokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    public bool IsRevoked => RevokedAt is not null;
}

public sealed record RemotePinnedFile(string Path, string? DisplayName = null);

public sealed record RemoteWhitelistFolder(string RootId, string Label, string Path);

public sealed record RemoteTransferRecord(
    string Id,
    string Direction,
    string Kind,
    string Name,
    long SizeBytes,
    string DeviceId,
    string DeviceName,
    DateTimeOffset TimestampUtc,
    bool Success,
    string? Detail = null);

/// <summary>Stores long-lived server secrets (token pepper, server identity keypair). Never JSON.</summary>
public interface IRemoteSecretStore
{
    bool TryGet(string key, out byte[] value);
    void Set(string key, ReadOnlySpan<byte> value);
    void Delete(string key);
}

/// <summary>Persists paired device records (hashes and metadata only).</summary>
public interface IRemoteDeviceStore
{
    IReadOnlyList<RemoteDeviceRecord> GetAll();
    RemoteDeviceRecord? FindById(string deviceId);
    RemoteDeviceRecord? FindByAccessTokenHash(string tokenHash);
    void Upsert(RemoteDeviceRecord record);
    bool Revoke(string deviceId, DateTimeOffset now);
    void RevokeAll(DateTimeOffset now);
}

/// <summary>Provides pinned FileTray items, whitelisted folders, and the PC Inbox upload folder.</summary>
public interface IRemoteFileCatalog
{
    IReadOnlyList<RemotePinnedFile> GetPinnedFiles();
    IReadOnlyList<RemoteWhitelistFolder> GetWhitelistFolders();
    string? GetInboxFolder();
    string DataDir { get; }
}

/// <summary>Records completed Remote file/text transfers.</summary>
public interface IRemoteTransferHistorySink
{
    void Record(RemoteTransferRecord entry);
}

/// <summary>Publishes realtime events to connected WebSocket clients.</summary>
public interface IRemoteEventSink
{
    long CurrentSeq { get; }
    long Publish(string type, object payload, string? targetDeviceId = null);
    void DisconnectDevice(string deviceId, string reason);
}

/// <summary>Phase 3 contract: two-way agent approvals (returns 503 desktop_offline when not attached).</summary>
public interface IRemoteAgentBridge
{
    bool IsDesktopOnline { get; }
}

/// <summary>Phase 4 contract: read-only paginated transcript source.</summary>
public interface IRemoteTranscriptSource
{
    bool IsAvailable { get; }
}

/// <summary>Phase 4 contract: whitelisted project session runner.</summary>
public interface IRemoteSessionRunner
{
    bool IsAvailable { get; }
}

/// <summary>Local PC UI control interface (never exposed over HTTP).</summary>
public interface IRemoteHostControl
{
    bool IsRunning { get; }
    string? ActiveBindUrl { get; }
    void Stop();
}
