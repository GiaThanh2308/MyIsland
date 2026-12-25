using System.Windows;
using MyIsland.Core;
using MyIsland.Modules.Agents;
using MyIsland.Modules.FileTray;
using MyIsland.Modules.Remote.Core;

namespace MyIsland.Modules.Remote;

/// <summary>
/// WPF adapter orchestrating the headless <see cref="RemoteHost"/> inside MyIsland.exe.
/// Strictly honors ReadOnly / Diagnostic mode: never instantiates RemoteHost, opens no ports,
/// accesses no Credential Manager / DPAPI secrets, writes nothing to disk, and spawns no threads
/// during --snapshot, --smoke-test, or --measure.
/// </summary>
public sealed class RemoteService : IRemoteHostControl, IDisposable
{
    readonly ModuleContext _ctx;
    readonly RemoteState _state;
    readonly RemoteSettings _settings;
    readonly bool _readOnly;

    RemoteHost? _host;
    Timer? _pairingCountdownTimer;
    DateTimeOffset? _pairingExpiryUtc;
    IDisposable? _approvalCreatedSub;
    IDisposable? _approvalResolvedSub;

    public RemoteSettings Settings => _settings;
    public RemoteState State => _state;
    public bool IsReadOnly => _readOnly;
    public bool IsRunning => _host?.IsRunning ?? false;
    public string? ActiveBindUrl => _host?.ActiveBindUrl;
    public RemoteHost? Host => _host;

    public RemoteService(ModuleContext ctx, RemoteState state)
    {
        _ctx = ctx;
        _state = state;
        _readOnly = ctx.Settings.ReadOnly || ctx.Diagnostic;
        _settings = ctx.Settings.Get<RemoteSettings>("remote");

        if (_readOnly)
        {
            SeedDemoState();
            return;
        }

        RefreshTailscaleIps();
        EnsureCoreInitialized();
        RefreshAllLists();

        if (_settings.Enabled)
            TryStart();
        else
            UpdateStatusText();
    }

    public void RefreshTailscaleIps()
    {
        var ips = _readOnly ? ["100.84.12.34"] : RemoteNetworkGuard.DetectTailscaleIps();
        _state.DetectedTailscaleIps.Clear();
        foreach (var ip in ips) _state.DetectedTailscaleIps.Add(ip);
        _state.TailscaleHint = ips.Count > 0
            ? $"Detected: {string.Join(", ", ips)}"
            : "No Tailscale IP detected (using 127.0.0.1)";
    }

    public void SetEnabled(bool enabled)
    {
        _settings.Enabled = enabled;
        SaveSettings();
        ClearError();
        if (_readOnly)
        {
            _state.IsRunning = enabled;
            _state.StatusText = enabled ? "Listening (demo)" : "Stopped";
            return;
        }
        if (enabled) TryStart();
        else Stop();
    }

    public bool UpdateBindConfig(string bindAddress, int port)
    {
        ClearError();
        if (!RemoteNetworkGuard.TryValidateBind(bindAddress, port, out var ip, out var reason))
        {
            ShowError(reason);
            return false;
        }
        _settings.BindAddress = ip.ToString();
        _settings.Port = port;
        SaveSettings();
        _state.BindSummary = FormatBindSummary(_settings.BindAddress, _settings.Port);

        if (!_readOnly && _settings.Enabled)
        {
            Stop();
            return TryStart();
        }
        UpdateStatusText();
        return true;
    }

    public bool SetInboxFolder(string rawFolder)
    {
        ClearError();
        if (string.IsNullOrWhiteSpace(rawFolder))
        {
            _settings.InboxFolder = "";
            SaveSettings();
            return true;
        }
        if (!PathGuard.TryValidateInboxFolder(rawFolder, Paths.DataDir, out var canonical, out var reason))
        {
            ShowError(reason);
            return false;
        }
        _settings.InboxFolder = canonical;
        SaveSettings();
        return true;
    }

    public bool AddWhitelistFolder(string rawFolder)
    {
        ClearError();
        if (!PathGuard.TryValidateWhitelistRoot(rawFolder, Paths.DataDir, out var canonical, out var reason))
        {
            ShowError(reason);
            return false;
        }
        if (_settings.WhitelistFolders.Any(p => string.Equals(p, canonical, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError("That folder is already in the whitelist.");
            return false;
        }
        _settings.WhitelistFolders.Add(canonical);
        SaveSettings();
        RefreshWhitelistView();
        return true;
    }

    public void RemoveWhitelistFolder(string path)
    {
        if (_settings.WhitelistFolders.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            SaveSettings();
            RefreshWhitelistView();
        }
    }

    public bool AddProjectWhitelist(string rawFolder, string? alias = null)
    {
        ClearError();
        if (!PathGuard.TryValidateWhitelistRoot(rawFolder, Paths.DataDir, out var canonical, out var reason))
        {
            ShowError(reason);
            return false;
        }
        if (_settings.ProjectWhitelist.Any(p => string.Equals(p.Path, canonical, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError("That project folder is already whitelisted.");
            return false;
        }
        var label = string.IsNullOrWhiteSpace(alias)
            ? Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar))
            : alias.Trim();
        if (string.IsNullOrWhiteSpace(label)) label = "Project";
        _settings.ProjectWhitelist.Add(new RemoteProjectSetting
        {
            Alias = label,
            Path = canonical,
            AllowedProviders = ["claude", "codex"],
        });
        SaveSettings();
        RefreshProjectsView();
        return true;
    }

    public void RemoveProjectWhitelist(string path)
    {
        if (_settings.ProjectWhitelist.RemoveAll(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            SaveSettings();
            RefreshProjectsView();
        }
    }

    public void SetDefaultScope(string scope, bool enabled)
    {
        if (!RemoteScopes.IsValid(scope)) return;
        _settings.DefaultScopes.RemoveAll(s => string.Equals(s, scope, StringComparison.Ordinal));
        if (enabled) _settings.DefaultScopes.Add(scope);
        if (_settings.DefaultScopes.Count == 0) _settings.DefaultScopes.Add(RemoteScopes.FilesRead);
        SaveSettings();
    }

    public void StartPairing()
    {
        ClearError();
        if (_readOnly)
        {
            _state.IsPairingOpen = true;
            _state.PairingUrl = "http://100.84.12.34:47831/pair#v1.demoPairId.demoOneTimeCode.demoPubKey.0";
            _state.PairingExpiresText = "Expires in 01:58";
            TryRenderQr(_state.PairingUrl);
            return;
        }

        EnsureCoreInitialized();
        if (!IsRunning && !TryStart())
            return;

        var baseUrl = ActiveBindUrl ?? $"http://{_settings.BindAddress}:{_settings.Port}";
        var info = _host!.Pairing.OpenPairing(baseUrl, _settings.DefaultScopes, _settings.RequireE2ee);
        _pairingExpiryUtc = info.ExpiresAt;
        _state.PairingUrl = info.PairingUrl;
        _state.IsPairingOpen = true;
        TryRenderQr(info.PairingUrl);
        TickPairingCountdown();
        SchedulePairingTick();
    }

    public void CancelPairing()
    {
        StopPairingTimer();
        _host?.Pairing.CancelPairing();
        _pairingExpiryUtc = null;
        _state.IsPairingOpen = false;
        _state.PairingUrl = "";
        _state.PairingExpiresText = "";
        _state.PairingQrImage = null;
    }

    public void RevokeDevice(string deviceId)
    {
        if (_readOnly)
        {
            var found = _state.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
            if (found is not null) _state.Devices.Remove(found);
            _state.HasDevices = _state.Devices.Count > 0;
            return;
        }
        if (_host?.Pairing.RevokeDevice(deviceId) == true)
        {
            _host.Events.DisconnectDevice(deviceId, "revoked");
            RefreshDevicesView();
        }
    }

    public void RevokeAllDevices()
    {
        if (_readOnly)
        {
            _state.Devices.Clear();
            _state.HasDevices = false;
            return;
        }
        _host?.Events.DisconnectAll("revoke_all");
        _host?.Pairing.RevokeAll();
        CancelPairing();
        RefreshDevicesView();
    }

    public void Stop()
    {
        StopPairingTimer();
        _host?.Stop();
        _state.IsRunning = false;
        UpdateStatusText();
    }

    public void SaveSettings() => _ctx.Settings.Save("remote", _settings);

    public void Dispose()
    {
        StopPairingTimer();
        _approvalCreatedSub?.Dispose();
        _approvalCreatedSub = null;
        _approvalResolvedSub?.Dispose();
        _approvalResolvedSub = null;
        _host?.Dispose();
        _host = null;
    }

    bool TryStart()
    {
        EnsureCoreInitialized();
        try
        {
            if (!_host!.IsRunning)
                _host.Start(_settings.BindAddress, _settings.Port);
            _state.IsRunning = true;
            _state.BindSummary = FormatBindSummary(_host.Server.BoundAddress?.ToString() ?? _settings.BindAddress, _host.BoundPort);
            UpdateStatusText();
            return true;
        }
        catch (Exception ex)
        {
            _state.IsRunning = false;
            ShowError($"Could not start Remote bridge: {ex.Message}");
            UpdateStatusText();
            return false;
        }
    }

    void EnsureCoreInitialized()
    {
        if (_host is not null) return;
        var remoteDir = Path.Combine(Paths.DataDir, "remote");
        var timeoutSec = Math.Clamp(_settings.SessionTimeoutSeconds, 30, 3600);
        var config = new RemoteHostConfig
        {
            DataDir = Paths.DataDir,
            BindAddress = _settings.BindAddress,
            Port = _settings.Port,
            PcLabel = _settings.ResolvePcLabel(),
            RequireE2ee = _settings.RequireE2ee,
            MaxUploadBytes = _settings.MaxUploadBytes,
            MaxConcurrentRuns = Math.Clamp(_settings.MaxConcurrentRuns, 1, 8),
            RunTimeout = TimeSpan.FromSeconds(timeoutSec),
            IsDesktopOnline = true,
            UseLocalMachineDpapi = false,
        };
        var secrets = new RemoteSecretStore(Path.Combine(remoteDir, "secrets"));
        var fileCatalog = new RemoteFileCatalogAdapter(_ctx.Settings, _settings, Paths.DataDir);
        var projectCatalog = new RemoteProjectCatalogAdapter(_settings, Paths.DataDir);
        var agentsModule = _ctx.Services.TryGetValue(typeof(AgentsModule), out var am) ? am as AgentsModule : null;
        var approvalBridge = _ctx.Services.TryGetValue(typeof(IAgentApprovalBridge), out var ab) ? ab as IAgentApprovalBridge : agentsModule;
        IRemoteAgentBridge? agentBridge = approvalBridge is not null || agentsModule is not null
            ? new RemoteAgentBridgeAdapter(approvalBridge, agentsModule, isDesktopOnline: () => true)
            : null;

        _host = new RemoteHost(
            config,
            fileCatalog,
            projectCatalog,
            secretStore: secrets,
            agentBridge: agentBridge,
            webAssets: new RemoteWebAssets(dataDir: Paths.DataDir),
            pcLabel: () => _settings.ResolvePcLabel(),
            requireE2ee: () => _settings.RequireE2ee);
        _host.LogWarning += msg => Log.Warn(msg);
        _host.DevicesChanged += () => _ctx.Bus.Run(OnDevicesChanged);
        _host.TransferRecorded += _ => _ctx.Bus.Run(RefreshTransfersView);
        _host.ActiveRunsChanged += count => _ctx.Bus.Run(() => _state.ActiveSessionRuns = count);

        _approvalCreatedSub?.Dispose();
        _approvalCreatedSub = _ctx.Bus.Subscribe<AgentApprovalCreatedEvent>(ev =>
            _host?.Events.Publish("approval.created", RemoteAgentBridgeAdapter.ToApprovalDto(ev.Approval)));
        _approvalResolvedSub?.Dispose();
        _approvalResolvedSub = _ctx.Bus.Subscribe<AgentApprovalResolvedEvent>(ev =>
            _host?.Events.Publish("approval.resolved", new
            {
                request_id = ev.RequestId,
                session_id = ev.SessionId,
                resolution = ev.Resolution,
                resolved_by = ev.ResolvedBy,
                resolved_at = ev.ResolvedAt.UtcDateTime.ToString("O"),
                reason = ev.Reason,
            }));
    }

    void OnDevicesChanged()
    {
        if (_host is not null && !_host.Pairing.IsPairingOpen && _state.IsPairingOpen)
            CancelPairing();
        RefreshDevicesView();
    }

    void RefreshAllLists()
    {
        RefreshDevicesView();
        RefreshWhitelistView();
        RefreshProjectsView();
        RefreshTransfersView();
        _state.BindSummary = FormatBindSummary(_settings.BindAddress, _settings.Port);
    }

    void RefreshDevicesView()
    {
        if (_host is null) return;
        _state.Devices.Clear();
        foreach (var d in _host.DeviceStore.GetAll().Where(x => !x.IsRevoked).OrderByDescending(x => x.LastSeenAt))
        {
            _state.Devices.Add(new RemoteDeviceViewItem
            {
                DeviceId = d.DeviceId,
                DeviceName = d.DeviceName,
                ScopesText = string.Join(", ", d.Scopes),
                MetaText = $"Last seen {d.LastSeenAt.ToLocalTime():HH:mm dd/MM}",
                IsRevoked = d.IsRevoked,
            });
        }
        _state.HasDevices = _state.Devices.Count > 0;
    }

    void RefreshWhitelistView()
    {
        _state.Whitelist.Clear();
        foreach (var raw in _settings.WhitelistFolders)
        {
            if (!PathGuard.TryValidateWhitelistRoot(raw, Paths.DataDir, out var canonical, out _))
                continue;
            var label = Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(label)) label = "Shared Folder";
            _state.Whitelist.Add(new RemoteWhitelistViewItem
            {
                RootId = FileAccessService.ComputeWhitelistRootId(canonical),
                Label = label,
                Path = canonical,
            });
        }
        _state.HasWhitelist = _state.Whitelist.Count > 0;
    }

    void RefreshProjectsView()
    {
        _state.Projects.Clear();
        foreach (var raw in _settings.ProjectWhitelist)
        {
            if (!PathGuard.TryValidateWhitelistRoot(raw.Path, Paths.DataDir, out var canonical, out _))
                continue;
            var alias = string.IsNullOrWhiteSpace(raw.Alias)
                ? Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar))
                : raw.Alias.Trim();
            if (string.IsNullOrWhiteSpace(alias)) alias = "Project";
            var providers = raw.AllowedProviders is { Count: > 0 }
                ? string.Join(", ", raw.AllowedProviders.Where(SessionRunnerService.AllowedProviders.Contains))
                : "claude, codex";
            _state.Projects.Add(new RemoteProjectViewItem
            {
                ProjectId = SessionRunnerService.ComputeProjectId(canonical),
                Alias = alias,
                Path = canonical,
                ProvidersText = providers,
            });
        }
        _state.HasProjects = _state.Projects.Count > 0;
    }

    void RefreshTransfersView()
    {
        if (_host is null) return;
        _state.Transfers.Clear();
        foreach (var t in _host.History.GetAll().Take(25))
        {
            var isReceive = string.Equals(t.Direction, "receive", StringComparison.OrdinalIgnoreCase);
            var glyph = t.Kind == "text" ? "\uE8C8" : isReceive ? "\uE896" : "\uE898";
            var sizeText = t.Kind == "text" ? $"{t.SizeBytes} chars" : FileTrayService.FormatSize(t.SizeBytes);
            var verb = isReceive ? "Received" : "Sent";
            _state.Transfers.Add(new RemoteTransferViewItem
            {
                Glyph = glyph,
                Name = t.Name,
                MetaText = $"{verb} · {sizeText} · {t.DeviceName} · {t.TimestampUtc.ToLocalTime():HH:mm dd/MM}",
            });
        }
        _state.HasTransfers = _state.Transfers.Count > 0;
    }

    void SchedulePairingTick()
    {
        _pairingCountdownTimer ??= new Timer(_ => _ctx.Bus.Run(TickPairingCountdown), null, Timeout.Infinite, Timeout.Infinite);
        _pairingCountdownTimer.Change(1000, Timeout.Infinite);
    }

    void TickPairingCountdown()
    {
        if (_pairingExpiryUtc is not { } exp || !_state.IsPairingOpen)
        {
            StopPairingTimer();
            return;
        }
        var remain = exp - DateTimeOffset.UtcNow;
        if (remain <= TimeSpan.Zero)
        {
            CancelPairing();
            return;
        }
        _state.PairingExpiresText = $"Expires in {(int)remain.TotalMinutes:D2}:{remain.Seconds:D2}";
        SchedulePairingTick();
    }

    void StopPairingTimer() => _pairingCountdownTimer?.Change(Timeout.Infinite, Timeout.Infinite);

    void TryRenderQr(string url)
    {
        try
        {
            var modules = QrCode.Encode(url);
            _state.PairingQrImage = QrImage.Create(modules);
        }
        catch
        {
            _state.PairingQrImage = null;
        }
    }

    void UpdateStatusText()
    {
        _state.StatusText = _state.IsRunning
            ? $"Listening on {_state.BindSummary}"
            : "Stopped";
    }

    void ShowError(string msg)
    {
        _state.ErrorText = msg;
        _state.HasError = true;
    }

    void ClearError()
    {
        _state.ErrorText = "";
        _state.HasError = false;
    }

    void SeedDemoState()
    {
        _state.IsRunning = true;
        _state.BindSummary = "100.84.12.34:47831";
        _state.StatusText = "Listening on 100.84.12.34:47831 (demo)";
        _state.TailscaleHint = "Detected: 100.84.12.34";
        _state.DetectedTailscaleIps.Add("100.84.12.34");

        _state.Devices.Add(new RemoteDeviceViewItem
        {
            DeviceId = "dev_demo01",
            DeviceName = "iPhone 16 Pro",
            ScopesText = "files:read, files:write, agents:approve, sessions:read",
            MetaText = "Last seen 21:14 25/12",
            IsRevoked = false,
        });
        _state.HasDevices = true;

        _state.Whitelist.Add(new RemoteWhitelistViewItem
        {
            RootId = "wl_demo01",
            Label = "SharedDocs",
            Path = @"C:\Users\demo\Documents\SharedDocs",
        });
        _state.HasWhitelist = true;

        _state.Projects.Add(new RemoteProjectViewItem
        {
            ProjectId = "prj_demo01",
            Alias = "MyIsland",
            Path = @"C:\Users\demo\source\MyIsland",
            ProvidersText = "claude, codex",
        });
        _state.HasProjects = true;

        _state.Transfers.Add(new RemoteTransferViewItem
        {
            Glyph = "\uE896",
            Name = "IMG_2041.HEIC",
            MetaText = "Received · 2.4 MB · iPhone 16 Pro · 21:12 25/12",
        });
        _state.Transfers.Add(new RemoteTransferViewItem
        {
            Glyph = "\uE898",
            Name = "Report_Q4.pdf",
            MetaText = "Sent · 1.8 MB · iPhone 16 Pro · 20:45 25/12",
        });
        _state.HasTransfers = true;
    }

    static string FormatBindSummary(string addr, int port) =>
        addr.Contains(':') ? $"[{addr}]:{port}" : $"{addr}:{port}";
}
