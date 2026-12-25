using MyIsland.Modules.Remote.Core;

namespace MyIsland.Modules.Remote;

public sealed class RemoteProjectSetting
{
    public string Alias { get; set; } = "";
    public string Path { get; set; } = "";
    public List<string> AllowedProviders { get; set; } = ["claude", "codex"];
}

/// <summary>
/// Non-sensitive settings stored in %LocalAppData%\MyIsland\remote.json.
/// Excluded from SetupCode (never shares ports, IPs, or local paths). Contains NO secrets or tokens.
/// </summary>
public sealed class RemoteSettings
{
    /// <summary>Whether the local/Tailscale HTTP+WebSocket bridge listens when the module is loaded.</summary>
    public bool Enabled { get; set; }

    /// <summary>Bind IP: strictly 127.0.0.1 or a user-configured Tailscale IP (never 0.0.0.0).</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>Dedicated port for Remote Companion (never 47821).</summary>
    public int Port { get; set; } = RemoteNetworkGuard.DefaultPort;

    /// <summary>User-chosen PC inbox folder for uploaded files; empty uses %UserProfile%\Downloads\MyIsland Remote Inbox.</summary>
    public string InboxFolder { get; set; } = "";

    /// <summary>User-whitelisted folders available for read-only browsing and HTTP Range pull.</summary>
    public List<string> WhitelistFolders { get; set; } = [];

    /// <summary>User-whitelisted project folders allowed for remote agent sessions (claude / codex).</summary>
    public List<RemoteProjectSetting> ProjectWhitelist { get; set; } = [];

    /// <summary>Maximum number of concurrent remote agent session runs (1..8, default 2).</summary>
    public int MaxConcurrentRuns { get; set; } = SessionRunnerService.DefaultMaxConcurrentRuns;

    /// <summary>Maximum duration for a single remote agent session run in seconds (default 600).</summary>
    public int SessionTimeoutSeconds { get; set; } = (int)SessionRunnerService.DefaultRunTimeout.TotalSeconds;

    /// <summary>Default scope profile granted during QR pairing.</summary>
    public List<string> DefaultScopes { get; set; } = RemoteScopes.DefaultGranted.ToList();

    /// <summary>Maximum upload file size in bytes (default 4 GB).</summary>
    public long MaxUploadBytes { get; set; } = FileAccessService.DefaultMaxUploadBytes;

    /// <summary>Reserved for future relay/tunnel E2EE enforcement (schema v1).</summary>
    public bool RequireE2ee { get; set; }

    /// <summary>Friendly PC label shown after pairing; empty uses machine name.</summary>
    public string PcLabel { get; set; } = "";

    public string ResolveInboxFolder()
    {
        if (!string.IsNullOrWhiteSpace(InboxFolder))
        {
            try { return Path.GetFullPath(InboxFolder.Trim()); }
            catch { }
        }
        return DefaultInboxFolder();
    }

    public static string DefaultInboxFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "MyIsland Remote Inbox");

    public string ResolvePcLabel() =>
        string.IsNullOrWhiteSpace(PcLabel) ? Environment.MachineName : PcLabel.Trim();
}
