namespace MyIsland.Modules.FileTray;

public enum TransferMode
{
    Lan,
    Tunnel,
}

public enum TunnelProviderPreference
{
    Auto,
    CloudflareOnly,
    LocalhostRunOnly,
}

public sealed class PhoneShareSettings
{
    /// <summary>Custom folder for files received from the phone; empty uses %UserProfile%\Downloads\MyIsland.</summary>
    public string ReceiveFolder { get; set; } = "";

    /// <summary>Optional 6-digit PIN gate for LAN links (4G Tunnel always enforces Token + PIN).</summary>
    public bool RequirePinInLan { get; set; }

    /// <summary>Minutes of inactivity before 4G Tunnel automatically shuts down (0 disables auto-shutdown).</summary>
    public int TunnelIdleMinutes { get; set; } = 30;

    /// <summary>Preferred LAN adapter name or IPv4 address; empty chooses automatically.</summary>
    public string PreferredAdapter { get; set; } = "";

    /// <summary>Last chosen mode in the Transfer tab.</summary>
    public TransferMode LastMode { get; set; } = TransferMode.Lan;

    /// <summary>4G Tunnel provider selection: Auto (Cloudflare -> lhr.life fallback), CloudflareOnly, or LocalhostRunOnly.</summary>
    public TunnelProviderPreference TunnelProvider { get; set; } = TunnelProviderPreference.Auto;

    public string ResolveReceiveFolder()
    {
        if (!string.IsNullOrWhiteSpace(ReceiveFolder))
        {
            try { return Path.GetFullPath(ReceiveFolder.Trim()); }
            catch { /* fall back to Downloads\MyIsland */ }
        }
        return DefaultReceiveFolder();
    }

    public static string DefaultReceiveFolder() =>
        Path.Combine(PhoneShareNative.DownloadsFolder(), "MyIsland");
}
