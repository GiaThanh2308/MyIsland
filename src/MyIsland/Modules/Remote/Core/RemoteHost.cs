namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Configuration for headless <see cref="RemoteHost"/> (in-process inside MyIsland.exe or standalone Windows Service).
/// Zero WPF dependency.
/// </summary>
public sealed class RemoteHostConfig
{
    public required string DataDir { get; init; }
    public string BindAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = RemoteNetworkGuard.DefaultPort;
    public string PcLabel { get; set; } = Environment.MachineName;
    public bool RequireE2ee { get; set; }
    public long MaxUploadBytes { get; set; } = FileAccessService.DefaultMaxUploadBytes;
    public int MaxConcurrentRuns { get; set; } = SessionRunnerService.DefaultMaxConcurrentRuns;
    public TimeSpan RunTimeout { get; set; } = SessionRunnerService.DefaultRunTimeout;
    public TimeSpan CancelGracePeriod { get; set; } = SessionRunnerService.DefaultCancelGracePeriod;
    public TimeSpan DeltaCoalesceWindow { get; set; } = SessionRunnerService.DefaultDeltaCoalesceWindow;
    /// <summary>
    /// True when running inside an interactive desktop session (MyIsland.exe Session 1+).
    /// False when running headless as a Windows Service (Session 0) or while the desktop app is offline/locked.
    /// </summary>
    public bool IsDesktopOnline { get; set; } = true;
    /// <summary>
    /// When true, uses DPAPI LocalMachine scope for service secrets (requires tight NTFS ACLs on the secret directory).
    /// Keep false for interactive per-user CurrentUser mode.
    /// </summary>
    public bool UseLocalMachineDpapi { get; set; }
}

/// <summary>
/// Headless RemoteHost runtime separated from the WPF shell (MyIsland.exe).
/// Hosts whitelist file serving, durable bounded command queue, Wake-on-LAN sender,
/// whitelisted project session runner, pairing/auth, and the HTTP/1.1 + WebSocket v1 bridge.
/// Suitable for both in-process execution and Phase 5 Windows Service (Session 0) hosting.
/// Zero WPF dependency.
/// </summary>
public sealed class RemoteHost : IRemoteHostControl, IDisposable
{
    readonly RemoteHostConfig _config;
    readonly Func<bool> _isDesktopOnline;
    readonly Func<string> _pcLabel;
    readonly Func<bool> _requireE2ee;

    public IRemoteSecretStore Secrets { get; }
    public JsonDeviceStore DeviceStore { get; }
    public TokenService Tokens { get; }
    public PairingService Pairing { get; }
    public RemoteTransferHistory History { get; }
    public FileAccessService Files { get; }
    public RemoteEventHub Events { get; }
    public RemoteHostCommandQueue Commands { get; }
    public WakeOnLanService WakeOnLan { get; }
    public SessionRunnerService Sessions { get; }
    public RemoteBridgeServer Server { get; }

    public bool IsRunning => Server.IsRunning;
    public string? ActiveBindUrl => Server.ActiveBaseUrl;
    public int BoundPort => Server.BoundPort;
    public bool IsDesktopOnline => _isDesktopOnline();

    public event Action<string>? LogWarning;
    public event Action? DevicesChanged;
    public event Action<RemoteTransferRecord>? TransferRecorded;
    public event Action<int>? ActiveRunsChanged;

    public RemoteHost(
        RemoteHostConfig config,
        IRemoteFileCatalog fileCatalog,
        IRemoteProjectCatalog projectCatalog,
        IRemoteSecretStore? secretStore = null,
        IRemoteSessionProcessFactory? processFactory = null,
        IRemoteAgentBridge? agentBridge = null,
        RemoteWebAssets? webAssets = null,
        WakeOnLanService? wakeOnLan = null,
        Func<bool>? isDesktopOnline = null,
        Func<string>? pcLabel = null,
        Func<bool>? requireE2ee = null)
    {
        _config = config;
        _isDesktopOnline = isDesktopOnline ?? (() => _config.IsDesktopOnline);
        _pcLabel = pcLabel ?? (() => string.IsNullOrWhiteSpace(_config.PcLabel) ? Environment.MachineName : _config.PcLabel.Trim());
        _requireE2ee = requireE2ee ?? (() => _config.RequireE2ee);

        var remoteDir = Path.Combine(config.DataDir, "remote");
        Secrets = secretStore ?? new DpapiSecretStore(Path.Combine(remoteDir, "secrets"), localMachine: config.UseLocalMachineDpapi);
        DeviceStore = new JsonDeviceStore(Path.Combine(remoteDir, "devices.json"));
        Tokens = new TokenService(Secrets);
        Pairing = new PairingService(Tokens, DeviceStore);
        History = new RemoteTransferHistory(Path.Combine(remoteDir, "transfers.json"));
        Events = new RemoteEventHub();
        Commands = new RemoteHostCommandQueue(Path.Combine(remoteDir, "commands.json"));
        WakeOnLan = wakeOnLan ?? new WakeOnLanService();
        Files = new FileAccessService(fileCatalog, History, config.MaxUploadBytes);
        Sessions = new SessionRunnerService(
            projectCatalog,
            Events,
            processFactory: processFactory,
            commandQueue: Commands,
            maxConcurrentRuns: config.MaxConcurrentRuns,
            runTimeout: config.RunTimeout,
            cancelGracePeriod: config.CancelGracePeriod,
            deltaCoalesceWindow: config.DeltaCoalesceWindow);

        Server = new RemoteBridgeServer(
            Pairing,
            DeviceStore,
            Files,
            Events,
            pcLabel: _pcLabel,
            requireE2ee: _requireE2ee,
            agents: agentBridge,
            sessions: Sessions,
            commands: Commands,
            wol: WakeOnLan,
            isDesktopOnline: _isDesktopOnline,
            webAssets: webAssets ?? new RemoteWebAssets(dataDir: config.DataDir));

        Server.LogWarning += msg => LogWarning?.Invoke(msg);
        Sessions.LogWarning += msg => LogWarning?.Invoke(msg);
        Server.DevicesChanged += () => DevicesChanged?.Invoke();
        History.Recorded += rec => TransferRecorded?.Invoke(rec);
        Sessions.ActiveRunsChanged += count => ActiveRunsChanged?.Invoke(count);
    }

    public void Start() => Start(_config.BindAddress, _config.Port);

    public void Start(string bindAddress, int port)
    {
        if (!Server.IsRunning)
            Server.Start(bindAddress, port);
    }

    public void Stop() => Server.Stop();

    /// <summary>
    /// Runs the host headlessly until <paramref name="ct"/> is cancelled (e.g. Windows Service SCM stop signal).
    /// </summary>
    public async Task RunHeadlessAsync(CancellationToken ct)
    {
        Start();
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Stop();
        }
    }

    public void Dispose()
    {
        Server.Dispose();
        Sessions.Dispose();
        Files.Dispose();
    }
}
