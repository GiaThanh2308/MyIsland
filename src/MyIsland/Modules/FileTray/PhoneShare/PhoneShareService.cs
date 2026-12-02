using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.FileTray;

/// <summary>A LAN address the phone can try, with the adapter it belongs to.</summary>
public sealed record ShareAddress(string Ip, string Adapter)
{
    public override string ToString() => $"{Ip}  ({Adapter})";
}

/// <summary>
/// Orchestrates two-way file &amp; text sharing over LAN / Wi-Fi and 4G Cloudflare Quick Tunnel.
/// Server callbacks arrive on thread-pool threads and marshal to the UI thread via <see cref="EventBus"/>.
/// </summary>
public sealed class PhoneShareService : IPhoneShareEvents, IDisposable
{
    static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30), MaxLeft = TimeSpan.FromHours(4);
    static readonly string[] VirtualAdapters =
    [
        "Hyper-V", "VMware", "VirtualBox", "WSL", "vEthernet", "Loopback",
        "Bluetooth", "Teredo", "isatap", "Npcap",
    ];
    const int MaxRows = 50;
    const int GlanceSeconds = 5;

    readonly ModuleContext _ctx;
    readonly FileTrayState _tray;
    readonly FileTrayService _traySvc;
    readonly PhoneShareState _s;
    readonly PhoneShareSettings _cfg;
    readonly TransferHistoryStore _historyStore;
    readonly Dictionary<int, PhoneTransfer> _rows = new();
    readonly HashSet<IPAddress> _devices = new();
    readonly HashSet<string> _unchecked = new(StringComparer.OrdinalIgnoreCase);

    PhoneShareSession? _session;
    ITunnelProcess? _tunnel;
    CancellationTokenSource? _startCts;
    CancellationTokenSource? _downloadCts;
    string? _tunnelBaseUrl;
    int _port, _nextId;
    System.Threading.Timer? _expiry;
    System.Threading.Timer? _idleCheck;
    DispatcherTimer? _tick;
    DispatcherTimer? _glanceTimer;
    long _glanceRemainingMs, _glanceDeadlineMs;
    bool _glancePaused;
    bool _fast, _scanning, _disposed;

    public PhoneShareService(ModuleContext ctx, FileTrayState tray, FileTrayService traySvc)
    {
        _ctx = ctx;
        _tray = tray;
        _traySvc = traySvc;
        _s = tray.Share;
        _cfg = ctx.Settings.Get<PhoneShareSettings>("phoneshare");
        _historyStore = new TransferHistoryStore();
        _s.Mode = _cfg.LastMode;
        _s.TunnelProvider = _cfg.TunnelProvider;

        _s.PropertyChanged += OnStateChanged;
        _tray.Items.CollectionChanged += (_, _) =>
        {
            if (!_s.IsActive) Rebuild();
            else SyncSessionFilesFromChoices();
        };
        ctx.Shell.IslandHoverChanged += OnIslandHoverChanged;

        if (ctx.Settings.ReadOnly)
        {
            Seed();
            return;
        }

        LoadHistory();
        RefreshCloudflaredStatus();
        FindAddresses();
        Rebuild();

        Application.Current.Exit += OnProcessShutdown;
        AppDomain.CurrentDomain.ProcessExit += OnProcessShutdown;
    }

    internal PhoneShareSettings Settings => _cfg;
    internal PhoneShareState State => _s;

    void OnProcessShutdown(object? sender, EventArgs e) => Dispose();

    // ---------- view & mode ----------

    public void Open()
    {
        if (!_s.IsActive) Rebuild();
        _s.IsOpen = true;
        if (!_s.IsActive)
        {
            FindAddresses();
            RefreshCloudflaredStatus();
        }
    }

    public void OpenWith(TrayItem item)
    {
        if (_s.IsActive)
        {
            Open();
            if (!_s.Choices.Any(c => c.Item == item))
                SetStatus($"Đang chia sẻ phiên khác. Tắt phiên hiện tại nếu muốn chỉ chia sẻ {item.Name}.", true);
            return;
        }
        _unchecked.Clear();
        foreach (var it in _tray.Items)
            if (it != item) _unchecked.Add(it.Path);
        Open();
    }

    public void Close() => _s.IsOpen = false;

    public void SetMode(TransferMode mode)
    {
        if (_s.IsActive || _s.IsStarting || _s.Mode == mode) return;
        _s.Mode = mode;
        _s.CanRetry = false;
        _cfg.LastMode = mode;
        SaveSettings();
        if (mode == TransferMode.Tunnel) RefreshCloudflaredStatus();
        else SetStatus(_s.Addresses.Count > 0 ? "" : "Chưa phát hiện kết nối mạng LAN/Wi-Fi.", _s.Addresses.Count == 0);
        UpdateCanStart();
    }

    public void SetTunnelProvider(TunnelProviderPreference provider)
    {
        _cfg.TunnelProvider = provider;
        _s.TunnelProvider = provider;
        SaveSettings();
        UpdateCanStart();
    }

    public void SelectAll(bool on)
    {
        foreach (var c in _s.Choices)
            if (c.CanShare) c.IsChecked = on;
        if (_s.IsActive) SyncSessionFilesFromChoices();
    }

    public void AddFilesToShare(string[] paths)
    {
        if (paths.Length == 0) return;
        _traySvc.Add(paths);
        // Ensure dropped/picked files are checked so the phone sees them immediately.
        foreach (var p in paths) _unchecked.Remove(p);
        Rebuild();
        if (_s.IsActive) SyncSessionFilesFromChoices();
    }

    public void RemoveChoice(ShareChoice choice)
    {
        _traySvc.Remove(choice.Item);
        _unchecked.Remove(choice.Item.Path);
        Rebuild();
        if (_s.IsActive) SyncSessionFilesFromChoices();
    }

    public void ClearSharedList()
    {
        _traySvc.Clear();
        _s.SharedTexts.Clear();
        _session?.ClearFiles();
        _session?.ClearTexts();
        Summarize();
    }

    public void AddSharedText(string rawText)
    {
        var text = rawText?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (_session is not null)
        {
            var added = _session.AddText(text);
            _s.SharedTexts.Insert(0, new SharedTextEntry(added.Id, added.Text, DateTime.Now));
        }
        else
        {
            _s.SharedTexts.Insert(0, new SharedTextEntry(Guid.NewGuid().ToString("N")[..8], text, DateTime.Now));
        }
        Summarize();
        SetStatus("Đã thêm đoạn văn bản để chia sẻ sang điện thoại.", false);
    }

    public void PasteTextFromClipboard()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                var txt = System.Windows.Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(txt)) { AddSharedText(txt); return; }
            }
            SetStatus("Clipboard hiện không có văn bản.", true);
        }
        catch (Exception ex)
        {
            Log.Warn("PhoneShare: clipboard read failed", ex);
            SetStatus("Không đọc được Clipboard.", true);
        }
    }

    public void RemoveSharedText(SharedTextEntry entry)
    {
        _s.SharedTexts.Remove(entry);
        _session?.RemoveText(entry.Id);
        Summarize();
    }

    public void SetCadence(Cadence c)
    {
        _fast = c == Cadence.Fast;
        UpdateTimeLeft();
    }

    void Rebuild()
    {
        foreach (var c in _s.Choices) c.PropertyChanged -= OnChoiceChanged;
        _s.Choices.Clear();
        foreach (var it in _tray.Items)
        {
            var c = new ShareChoice(it);
            if (_unchecked.Contains(it.Path)) c.IsChecked = false;
            c.PropertyChanged += OnChoiceChanged;
            _s.Choices.Add(c);
        }
        Summarize();
    }

    void OnChoiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ShareChoice c || e.PropertyName != nameof(ShareChoice.IsChecked)) return;
        if (c.IsChecked) _unchecked.Remove(c.Item.Path);
        else _unchecked.Add(c.Item.Path);
        if (_s.IsActive) SyncSessionFilesFromChoices();
        Summarize();
    }

    void SyncSessionFilesFromChoices()
    {
        if (_session is null) return;
        var selected = _s.Choices.Where(c => c.IsChecked && c.CanShare).Select(c => c.Item.Path).ToList();
        _session.ClearFiles();
        _session.AddFiles(selected);
        Summarize();
    }

    void Summarize()
    {
        _s.HasChoices = _s.Choices.Count > 0;
        _s.HasSharedTexts = _s.SharedTexts.Count > 0;
        _s.HasSharedContent = _s.HasChoices || _s.HasSharedTexts;
        var n = _s.Choices.Count(c => c.IsChecked && c.CanShare);
        var tn = _s.SharedTexts.Count;
        _s.SelectionText = _s.IsActive
            ? (n == 0 && tn == 0 ? "Chỉ nhận từ điện thoại" : $"Đang chia sẻ {n} tệp" + (tn > 0 ? $" · {tn} văn bản" : ""))
            : (_s.Choices.Count == 0 && tn == 0 ? "Kéo thả tệp vào đây" : $"{n}/{_s.Choices.Count(c => c.CanShare)} tệp" + (tn > 0 ? $" · {tn} văn bản" : ""));
    }

    void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PhoneShareState.Address) && _s.IsActive && _s.Mode == TransferMode.Lan)
            ShowUrl();
    }

    // ---------- network & cloudflared ----------

    public void FindAddresses()
    {
        if (_scanning || _ctx.Settings.ReadOnly) return;
        _scanning = true;
        Task.Run(() =>
        {
            List<ShareAddress> found;
            try { found = Candidates(); }
            catch (Exception ex) { Log.Warn("Phone sharing: listing network adapters failed", ex); found = []; }
            _ctx.Bus.Run(() =>
            {
                _scanning = false;
                var preferred = _cfg.PreferredAdapter;
                var keep = _s.Address?.Ip;
                _s.Addresses.Clear();
                foreach (var a in found) _s.Addresses.Add(a);
                _s.Address =
                    (!string.IsNullOrWhiteSpace(preferred)
                        ? found.FirstOrDefault(a => string.Equals(a.Adapter, preferred, StringComparison.OrdinalIgnoreCase)
                                                    || string.Equals(a.Ip, preferred, StringComparison.OrdinalIgnoreCase))
                        : null)
                    ?? found.FirstOrDefault(a => a.Ip == keep)
                    ?? found.FirstOrDefault();
                _s.HasManyAddresses = found.Count > 1;
                UpdateCanStart();
                if (!_s.IsActive && _s.Mode == TransferMode.Lan)
                    SetStatus(found.Count > 0 ? "" : "Không tìm thấy card mạng Wi-Fi / LAN đang hoạt động.", found.Count == 0);
            });
        });
    }

    public void RefreshCloudflaredStatus()
    {
        if (_ctx.Settings.ReadOnly) return;
        Task.Run(() =>
        {
            var cf = CloudflareToolManager.FindExecutable();
            var ssh = CloudflareToolManager.FindSshExecutable();
            _ctx.Bus.Run(() =>
            {
                _s.CloudflaredAvailable = cf is not null;
                _s.SshAvailable = ssh is not null;
                _s.CloudflaredStatus = cf is not null
                    ? $"Sẵn sàng: {cf}"
                    : ssh is not null
                        ? "Chưa có cloudflared (có sẵn SSH dự phòng lhr.life)"
                        : "Chưa có cloudflared.exe (~40 MB)";
                UpdateCanStart();
                if (!_s.IsActive && _s.Mode == TransferMode.Tunnel && cf is null && ssh is null && !_s.CloudflaredDownloading)
                    SetStatus("Cần tải cloudflared (~40 MB) hoặc bật OpenSSH để mở đường hầm 4G.", false);
            });
        });
    }

    public async Task DownloadCloudflaredAsync()
    {
        if (_s.CloudflaredDownloading || _ctx.Settings.ReadOnly) return;
        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        _s.CloudflaredDownloading = true;
        _s.CloudflaredDownloadPercent = 0;
        _s.CloudflaredStatus = "Đang tải cloudflared từ GitHub...";
        SetStatus("Đang tải cloudflared-windows-amd64.exe (~40 MB)...", false);
        UpdateCanStart();

        var progress = new Progress<int>(pct => _ctx.Bus.Run(() =>
        {
            _s.CloudflaredDownloadPercent = pct;
            _s.CloudflaredStatus = $"Đang tải cloudflared... {pct}%";
        }));

        try
        {
            var path = await CloudflareToolManager.DownloadAsync(progress, ct);
            _s.CloudflaredAvailable = true;
            _s.CloudflaredStatus = $"Sẵn sàng: {path}";
            SetStatus("Tải và xác minh cloudflared.exe thành công!", false);
        }
        catch (OperationCanceledException)
        {
            _s.CloudflaredStatus = "Đã hủy tải cloudflared.";
            SetStatus("Đã hủy tải cloudflared.", false);
        }
        catch (Exception ex)
        {
            Log.Warn("PhoneShare: cloudflared download failed", ex);
            _s.CloudflaredAvailable = false;
            _s.CloudflaredStatus = "Tải thất bại: " + ex.Message;
            SetStatus("Không thể tải cloudflared: " + ex.Message, true);
        }
        finally
        {
            _s.CloudflaredDownloading = false;
            UpdateCanStart();
        }
    }

    public void CancelCloudflaredDownload() => _downloadCts?.Cancel();

    void UpdateCanStart()
    {
        if (_s.IsActive || _s.IsStarting) { _s.CanStart = false; return; }
        if (_s.Mode == TransferMode.Lan)
        {
            _s.CanStart = _s.Address is not null;
            return;
        }
        _s.CanStart = _cfg.TunnelProvider switch
        {
            TunnelProviderPreference.CloudflareOnly => _s.CloudflaredAvailable && !_s.CloudflaredDownloading,
            TunnelProviderPreference.LocalhostRunOnly => _s.SshAvailable,
            _ => (_s.CloudflaredAvailable || _s.SshAvailable) && !_s.CloudflaredDownloading,
        };
    }

    /// <summary>IPv4 addresses of physical adapters: Wi-Fi/Ethernet with a default gateway first, virtual switches &amp; loopback excluded.</summary>
    internal static List<ShareAddress> Candidates()
    {
        var list = new List<(ShareAddress Addr, int Rank)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            if (VirtualAdapters.Any(v => ni.Name.Contains(v, StringComparison.OrdinalIgnoreCase) || ni.Description.Contains(v, StringComparison.OrdinalIgnoreCase)))
                continue;

            var props = ni.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            var isPrimaryType = ni.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet;
            var rank = (hasGateway ? 0 : 10) + (isPrimaryType ? 0 : 2);

            foreach (var ua in props.UnicastAddresses)
            {
                var ip = ua.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) continue;
                var b = ip.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;
                list.Add((new ShareAddress(ip.ToString(), ni.Name), rank));
            }
        }
        return list.OrderBy(x => x.Rank).Select(x => x.Addr).DistinctBy(a => a.Ip).ToList();
    }

    // ---------- session ----------

    public void Start() => _ = StartAsync();

    public async Task StartAsync()
    {
        if (_s.IsActive || _s.IsStarting || _ctx.Settings.ReadOnly) return;
        _s.CanRetry = false;
        if (_s.Mode == TransferMode.Lan && _s.Address is null)
        {
            SetStatus("Chưa có kết nối Wi-Fi / LAN khả dụng.", true);
            _s.CanRetry = true;
            return;
        }

        string? cloudflaredExe = null;
        string? sshExe = null;
        if (_s.Mode == TransferMode.Tunnel)
        {
            cloudflaredExe = CloudflareToolManager.FindExecutable();
            sshExe = CloudflareToolManager.FindSshExecutable();
            _s.CloudflaredAvailable = cloudflaredExe is not null;
            _s.SshAvailable = sshExe is not null;
            if (_cfg.TunnelProvider == TunnelProviderPreference.CloudflareOnly && cloudflaredExe is null)
            {
                UpdateCanStart();
                SetStatus("Chưa có cloudflared.exe. Bấm \"Tải cloudflared (~40 MB)\" hoặc chọn Tự động trong Cài đặt.", true);
                _s.CanRetry = true;
                return;
            }
            if (_cfg.TunnelProvider == TunnelProviderPreference.LocalhostRunOnly && sshExe is null)
            {
                UpdateCanStart();
                SetStatus("Không tìm thấy OpenSSH (ssh.exe) trên Windows để mở kênh dự phòng lhr.life.", true);
                _s.CanRetry = true;
                return;
            }
            if (cloudflaredExe is null && sshExe is null)
            {
                UpdateCanStart();
                SetStatus("Cần tải cloudflared (~40 MB) hoặc bật OpenSSH Windows để mở đường hầm 4G.", true);
                _s.CanRetry = true;
                return;
            }
        }

        _s.IsStarting = true;
        UpdateCanStart();
        _startCts?.Cancel();
        _startCts = new CancellationTokenSource();
        var ct = _startCts.Token;

        var mode = _s.Mode;
        var requirePin = mode == TransferMode.Tunnel || _cfg.RequirePinInLan;
        var idleTimeout = mode == TransferMode.Tunnel && _cfg.TunnelIdleMinutes > 0
            ? TimeSpan.FromMinutes(_cfg.TunnelIdleMinutes)
            : TimeSpan.Zero;
        var sharedPaths = _s.Choices.Where(c => c.IsChecked && c.CanShare).Select(c => c.Item.Path).ToList();
        var folder = _cfg.ResolveReceiveFolder();
        var session = new PhoneShareSession(sharedPaths, folder, DateTime.UtcNow + SessionLifetime, requirePin, mode, idleTimeout);

        // Preserve any queued shared texts before session started.
        var pendingTexts = _s.SharedTexts.ToList();
        _s.SharedTexts.Clear();
        foreach (var pt in pendingTexts.AsEnumerable().Reverse())
        {
            var stItem = session.AddText(pt.Text);
            _s.SharedTexts.Insert(0, new SharedTextEntry(stItem.Id, stItem.Text, pt.Created));
        }

        var server = new PhoneShareServer(session, this);
        try
        {
            server.Start(mode == TransferMode.Tunnel ? IPAddress.Loopback : IPAddress.Any);
        }
        catch (SocketException ex)
        {
            session.Stop();
            _s.IsStarting = false;
            _s.CanRetry = true;
            UpdateCanStart();
            Log.Warn("Phone sharing: could not listen", ex);
            SetStatus("Không thể mở cổng mạng. Vui lòng thử lại.", true);
            return;
        }

        _session = session;
        _port = server.Port;
        _tunnelBaseUrl = null;
        _s.ActiveTunnelChannel = "";
        _s.HasActiveTunnelChannel = false;
        _devices.Clear();
        _rows.Clear();
        _s.Transfers.Clear();
        _s.HasTransfers = false;

        var usedFallback = false;
        if (mode == TransferMode.Tunnel)
        {
            UpdatePillIndicator();
            try
            {
                var result = await TunnelFallbackCoordinator.StartWithFallbackAsync(
                    _cfg.TunnelProvider,
                    () => cloudflaredExe is not null ? new CloudflareTunnelProcess(cloudflaredExe) : null,
                    () => sshExe is not null ? new LocalhostRunTunnelProcess(sshExe) : null,
                    _port,
                    TimeSpan.FromSeconds(25),
                    msg => _ctx.Bus.Run(() => SetStatus(msg, false)),
                    ct);
                _tunnel = result.Process;
                _tunnelBaseUrl = result.Url;
                usedFallback = result.UsedFallback;
                _s.ActiveTunnelChannel = result.Channel == TunnelChannelKind.Cloudflare ? "Cloudflare" : "Dự phòng (lhr.life)";
                _s.HasActiveTunnelChannel = true;
                result.Process.UnexpectedExit += reason => _ctx.Bus.Run(() =>
                {
                    if (_session == session) End(reason, isError: true);
                });
            }
            catch (Exception ex)
            {
                Log.Warn("PhoneShare: 4G tunnel start failed", ex);
                session.Stop();
                if (_session == session) _session = null;
                _s.IsStarting = false;
                _s.CanRetry = ex is not OperationCanceledException;
                _s.ActiveTunnelChannel = "";
                _s.HasActiveTunnelChannel = false;
                UpdateCanStart();
                UpdatePillIndicator();
                SetStatus(ex.Message, true);
                return;
            }
        }

        _s.IsStarting = false;
        _s.CanRetry = false;
        _s.IsActive = true;
        _s.CanExtend = true;
        _s.Pin = session.Pin;
        _s.ShowPin = session.RequirePin;
        _s.PinHint = session.RequirePin
            ? "Quét QR để vào thẳng · Nhập link thủ công cần PIN"
            : "LAN mở trực tiếp (có thể bật PIN trong Cài đặt)";
        Summarize();
        ShowUrl();
        SetStatus(mode == TransferMode.Tunnel
            ? (usedFallback
                ? "Đã tự động chuyển sang kênh dự phòng lhr.life. Quét QR hoặc nhập link + PIN."
                : "Đường hầm 4G đã sẵn sàng. Quét QR hoặc gửi link + PIN.")
            : "Đang chờ điện thoại kết nối qua Wi-Fi / LAN.", false);
        ArmExpiry();
        ArmIdleTimer();
        UpdateTimeLeft();
        UpdatePillIndicator();
        Log.Info($"Phone sharing started ({mode}, channel={_s.ActiveTunnelChannel}) on port {_port}");
    }

    public void Stop() => End("Đã tắt chia sẻ.", isError: false);

    public void Extend()
    {
        if (_session is not { } s) return;
        s.Idle.Touch();
        var now = DateTime.UtcNow;
        var deadline = s.Deadline + SessionLifetime;
        if (deadline - now > MaxLeft) deadline = now + MaxLeft;
        s.Deadline = deadline;
        _s.CanExtend = deadline - now < MaxLeft - TimeSpan.FromMinutes(1);
        ArmExpiry();
        UpdateTimeLeft();
    }

    void End(string reason, bool isError)
    {
        _startCts?.Cancel();
        _s.IsStarting = false;

        var tunnel = _tunnel;
        _tunnel = null;
        try { tunnel?.Dispose(); } catch { }

        if (_session is { } s)
        {
            _session = null;
            s.Stop();
        }
        _tunnelBaseUrl = null;
        _expiry?.Dispose();
        _expiry = null;
        _idleCheck?.Dispose();
        _idleCheck = null;
        _tick?.Stop();

        _s.IsActive = false;
        _s.CanRetry = isError;
        _s.ActiveTunnelChannel = "";
        _s.HasActiveTunnelChannel = false;
        _s.Url = "";
        _s.QrUrl = "";
        _s.Qr = null;
        _s.Pin = "";
        _s.ShowPin = false;
        _s.PinHint = "";
        _s.TimeLeft = "";
        _s.CanExtend = false;
        foreach (var r in _s.Transfers.Where(r => r.IsRunning)) Fail(r, "Đã dừng");
        SetStatus(reason, isError);
        Rebuild();
        UpdateCanStart();
        UpdatePillIndicator();
        if (_s.IsOpen && _s.Mode == TransferMode.Lan) FindAddresses();
        Log.Info("Phone sharing ended: " + reason);
    }

    void ShowUrl()
    {
        if (_session is null) return;
        string baseUrl;
        if (_session.Mode == TransferMode.Tunnel)
        {
            if (string.IsNullOrEmpty(_tunnelBaseUrl)) return;
            baseUrl = _tunnelBaseUrl;
        }
        else
        {
            if (_s.Address is null) return;
            baseUrl = $"http://{_s.Address.Ip}:{_port}";
        }

        if (_session.RequirePin)
        {
            _s.Url = $"{baseUrl}/";
            _s.QrUrl = $"{baseUrl}/s/{_session.Token}/?k={_session.QrSecret}";
        }
        else
        {
            _s.Url = $"{baseUrl}/s/{_session.Token}/";
            _s.QrUrl = _s.Url;
        }
        _s.Qr = QrImage.Create(QrCode.Encode(_s.QrUrl));
    }

    void ArmExpiry()
    {
        if (_session is not { } s) return;
        var due = s.Deadline - DateTime.UtcNow;
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        _expiry ??= new System.Threading.Timer(_ => _ctx.Bus.Run(OnExpiry));
        _expiry.Change(due + TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);
    }

    void OnExpiry()
    {
        if (_session is not { } s) return;
        if (DateTime.UtcNow >= s.Deadline) End("Đã hết thời gian phiên chia sẻ.", false);
        else ArmExpiry();
    }

    void ArmIdleTimer()
    {
        _idleCheck?.Dispose();
        if (_session is not { Idle.Timeout: var t } || t <= TimeSpan.Zero) return;
        _idleCheck = new System.Threading.Timer(_ => _ctx.Bus.Run(() =>
        {
            if (_session is { } s && s.Idle.IsExpired())
                End($"Đã tự tắt đường hầm 4G sau {_cfg.TunnelIdleMinutes} phút không hoạt động.", false);
        }), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    void UpdateTimeLeft()
    {
        _tick?.Stop();
        if (_session is not { } s) return;
        var left = s.Deadline - DateTime.UtcNow;
        var mins = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        _s.TimeLeft = $"Còn {mins} phút";
        if (!_fast) return;
        var next = left - TimeSpan.FromMinutes(mins - 1) + TimeSpan.FromMilliseconds(50);
        if (next < TimeSpan.FromMilliseconds(200)) next = TimeSpan.FromMilliseconds(200);
        if (_tick is null)
        {
            _tick = new DispatcherTimer(DispatcherPriority.Background);
            _tick.Tick += (_, _) => UpdateTimeLeft();
        }
        _tick.Interval = next;
        _tick.Start();
    }

    void SetStatus(string text, bool error)
    {
        _s.Status = text;
        _s.IsError = error;
    }

    void UpdatePillIndicator()
    {
        if (_s.IsStarting && _s.Mode == TransferMode.Tunnel)
        {
            _s.ShowPillIndicator = true;
            _s.PillDotBrushKey = "WarningBrush";
            _s.PillBadgeText = "4G...";
            _s.PillToolTip = "Đang mở đường hầm Cloudflare 4G";
            return;
        }
        if (!_s.IsActive)
        {
            _s.ShowPillIndicator = false;
            _s.PillBadgeText = "";
            return;
        }
        var modeTag = _s.Mode == TransferMode.Tunnel ? "4G" : "LAN";
        var running = _s.Transfers.FirstOrDefault(t => t.IsRunning);
        _s.ShowPillIndicator = true;
        _s.PillDotBrushKey = _s.Mode == TransferMode.Tunnel ? "AccentBrush" : "SuccessBrush";
        _s.PillBadgeText = running is not null ? $"{modeTag} {running.Percent}%" : modeTag;
        _s.PillToolTip = running is not null
            ? $"{modeTag}: {(running.IsUpload ? "Đang nhận" : "Đang gửi")} {running.Name} ({running.Percent}%)"
            : $"Đang chia sẻ qua {modeTag}";
    }

    // ---------- history & quick actions ----------

    void LoadHistory()
    {
        foreach (var entry in _historyStore.Load())
            _s.History.Add(entry);
        _s.HasHistory = _s.History.Count > 0;
    }

    void RecordHistory(TransferHistoryEntry entry)
    {
        _s.History.Insert(0, entry);
        while (_s.History.Count > TransferHistoryStore.MaxEntries)
            _s.History.RemoveAt(_s.History.Count - 1);
        _s.HasHistory = _s.History.Count > 0;
        if (!_ctx.Settings.ReadOnly)
        {
            var snapshot = _s.History.ToList();
            Task.Run(() =>
            {
                try { _historyStore.Save(snapshot); }
                catch (Exception ex) { Log.Warn("PhoneShare: failed to save transfer_history.json", ex); }
            });
        }
    }

    public void ClearHistory()
    {
        _s.History.Clear();
        _s.HasHistory = false;
        if (!_ctx.Settings.ReadOnly)
        {
            Task.Run(() =>
            {
                try { _historyStore.Save([]); }
                catch (Exception ex) { Log.Warn("PhoneShare: failed to clear transfer_history.json", ex); }
            });
        }
    }

    public void OpenHistoryFile(TransferHistoryEntry entry)
    {
        if (entry.IsText) { CopyHistoryItem(entry); return; }
        if (!string.IsNullOrWhiteSpace(entry.FilePath)) OpenPath(entry.FilePath);
    }

    public void RevealHistoryFolder(TransferHistoryEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.FilePath)) RevealPath(entry.FilePath);
    }

    public void CopyHistoryItem(TransferHistoryEntry entry)
    {
        var text = entry.IsText ? entry.TextContent : entry.FilePath;
        if (string.IsNullOrEmpty(text)) return;
        CopyToClipboard(text, entry.IsText ? "Đã sao chép văn bản vào Clipboard" : "Đã sao chép đường dẫn");
    }

    public void Reveal(PhoneTransfer t)
    {
        if (t.SavedPath is { } p) RevealPath(p);
    }

    void OpenPath(string path)
    {
        if (!File.Exists(path)) { SetStatus("Tệp không còn tồn tại trên đĩa.", true); return; }
        Task.Run(() =>
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Warn("PhoneShare: open file failed", ex); }
        });
    }

    void RevealPath(string path)
    {
        Task.Run(() =>
        {
            try
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" })?.Dispose();
                else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                    Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"\"{dir}\"" })?.Dispose();
            }
            catch (Exception ex) { Log.Warn("PhoneShare: reveal failed", ex); }
        });
    }

    void CopyToClipboard(string text, string toastMsg)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            SetStatus(toastMsg, false);
        }
        catch (Exception ex)
        {
            Log.Warn("PhoneShare: copy to clipboard failed", ex);
        }
    }

    // ---------- TransferGlance (5-second pop-up under Dynamic Island) ----------

    void ShowTransferGlance(string title, string meta, string glyph, string? filePath, string? textContent)
    {
        _s.GlanceTitle = title;
        _s.GlanceMeta = meta;
        _s.GlanceGlyph = glyph;
        _s.GlanceFilePath = filePath ?? "";
        _s.GlanceTextContent = textContent ?? "";
        _s.GlanceHasFile = !string.IsNullOrWhiteSpace(filePath);
        _s.GlanceIsText = !string.IsNullOrEmpty(textContent) && string.IsNullOrWhiteSpace(filePath);
        _s.GlancePriority = GlancePriority.TransferToast;
        _s.HasGlance = true;

        _glanceTimer ??= new DispatcherTimer(DispatcherPriority.Normal, _ctx.Dispatcher);
        _glanceTimer.Tick -= OnGlanceTimerTick;
        _glanceTimer.Tick += OnGlanceTimerTick;
        _glanceTimer.Stop();
        _glancePaused = false;
        _glanceRemainingMs = GlanceSeconds * 1000L;
        if (!_ctx.Shell.IsIslandHovered)
        {
            _glanceDeadlineMs = Environment.TickCount64 + _glanceRemainingMs;
            _glanceTimer.Interval = TimeSpan.FromMilliseconds(_glanceRemainingMs);
            _glanceTimer.Start();
        }
        else
        {
            _glancePaused = true;
        }
    }

    void OnGlanceTimerTick(object? sender, EventArgs e)
    {
        _glanceTimer?.Stop();
        DismissGlance();
    }

    void OnIslandHoverChanged(bool hovered)
    {
        if (!_s.HasGlance || _glanceTimer is null) return;
        if (hovered)
        {
            if (!_glancePaused)
            {
                _glanceRemainingMs = Math.Max(400, _glanceDeadlineMs - Environment.TickCount64);
                _glanceTimer.Stop();
                _glancePaused = true;
            }
        }
        else if (_glancePaused)
        {
            _glancePaused = false;
            _glanceDeadlineMs = Environment.TickCount64 + _glanceRemainingMs;
            _glanceTimer.Interval = TimeSpan.FromMilliseconds(_glanceRemainingMs);
            _glanceTimer.Start();
        }
    }

    internal void DismissGlance()
    {
        _glanceTimer?.Stop();
        _glancePaused = false;
        _s.HasGlance = false;
        _s.GlancePriority = GlancePriority.Default;
    }

    internal void OpenGlanceFile()
    {
        if (!string.IsNullOrWhiteSpace(_s.GlanceFilePath)) OpenPath(_s.GlanceFilePath);
        DismissGlance();
    }

    internal void OpenGlanceFolder()
    {
        if (!string.IsNullOrWhiteSpace(_s.GlanceFilePath)) RevealPath(_s.GlanceFilePath);
        DismissGlance();
    }

    internal void CopyGlanceContent()
    {
        var text = _s.GlanceIsText ? _s.GlanceTextContent : _s.GlanceFilePath;
        if (!string.IsNullOrEmpty(text))
        {
            CopyToClipboard(text, _s.GlanceIsText ? "Đã sao chép vào Smart Clipboard" : "Đã sao chép đường dẫn");
            DismissGlance();
            _ctx.Shell.Peek(Glyphs.Copy, _s.GlanceIsText ? "Đã sao chép vào Smart Clipboard" : "Đã sao chép đường dẫn", "SuccessBrush", 2000);
            return;
        }
        DismissGlance();
    }

    // ---------- server events ----------

    void Fail(PhoneTransfer r, string reason)
    {
        if (r.IsDone) return;
        r.IsFailed = true;
        r.Detail = reason;
    }

    void IPhoneShareEvents.Seen(IPAddress device) => _ctx.Bus.Run(() =>
    {
        if (!_s.IsActive || !_devices.Add(device)) return;
        SetStatus(_devices.Count == 1 ? "Điện thoại đã kết nối." : $"{_devices.Count} thiết bị đã kết nối.", false);
    });

    int IPhoneShareEvents.Begin(string name, bool upload, long total)
    {
        var id = Interlocked.Increment(ref _nextId);
        _ctx.Bus.Run(() =>
        {
            var row = new PhoneTransfer(name, upload, total);
            _rows[id] = row;
            _s.Transfers.Insert(0, row);
            while (_s.Transfers.Count > MaxRows)
            {
                var old = _s.Transfers[^1];
                _s.Transfers.RemoveAt(_s.Transfers.Count - 1);
                foreach (var k in _rows.Where(kv => kv.Value == old).Select(kv => kv.Key).ToList()) _rows.Remove(k);
            }
            _s.HasTransfers = true;
            UpdatePillIndicator();
        });
        return id;
    }

    void IPhoneShareEvents.Progress(int id, int percent) => _ctx.Bus.Run(() =>
    {
        if (!_rows.TryGetValue(id, out var r) || !r.IsRunning) return;
        r.Percent = percent;
        r.Detail = $"{percent}% · {FileTrayService.FormatSize(r.Total)}";
        UpdatePillIndicator();
    });

    void IPhoneShareEvents.Done(int id, string? savedPath) => _ctx.Bus.Run(() =>
    {
        var mode = _session?.Mode ?? _s.Mode;
        if (savedPath is not null)
        {
            _traySvc.Add([savedPath]);
        }
        if (_rows.TryGetValue(id, out var r))
        {
            r.Percent = 100;
            r.IsDone = true;
            r.IsFailed = false;
            r.SavedPath = savedPath;
            r.Detail = savedPath is null ? "Đã gửi" : $"Đã lưu: {Path.GetFileName(savedPath)}";

            RecordHistory(new TransferHistoryEntry
            {
                Direction = r.IsUpload ? TransferDirection.Receive : TransferDirection.Send,
                Mode = mode,
                Kind = TransferKind.File,
                Name = savedPath is not null ? Path.GetFileName(savedPath) : r.Name,
                SizeBytes = r.Total,
                FilePath = savedPath ?? _session?.Files.FirstOrDefault(f => f.Name == r.Name)?.Path,
                TimestampUtc = DateTime.UtcNow,
                Success = true,
            });

            if (savedPath is not null)
            {
                var fileName = Path.GetFileName(savedPath);
                var badge = mode == TransferMode.Tunnel ? "4G Tunnel" : "Wi-Fi LAN";
                ShowTransferGlance(fileName, $"{FileTrayService.FormatSize(r.Total)} · {badge}", "\uE896", savedPath, null);
            }
        }
        UpdatePillIndicator();
    });

    void IPhoneShareEvents.Failed(int id, string reason) => _ctx.Bus.Run(() =>
    {
        if (_rows.TryGetValue(id, out var r)) Fail(r, reason);
        UpdatePillIndicator();
    });

    void IPhoneShareEvents.TextReceived(string text) => _ctx.Bus.Run(() =>
    {
        var mode = _session?.Mode ?? _s.Mode;
        var preview = text.ReplaceLineEndings(" ").Trim();
        if (preview.Length > 72) preview = preview[..72] + "…";

        RecordHistory(new TransferHistoryEntry
        {
            Direction = TransferDirection.Receive,
            Mode = mode,
            Kind = TransferKind.Text,
            Name = preview,
            SizeBytes = text.Length,
            TextContent = text,
            TimestampUtc = DateTime.UtcNow,
            Success = true,
        });

        var badge = mode == TransferMode.Tunnel ? "4G Tunnel" : "Wi-Fi LAN";
        ShowTransferGlance(preview, $"Văn bản · {text.Length} ký tự · {badge}", "\uE8C8", null, text);
        SetStatus("Đã nhận đoạn văn bản từ điện thoại.", false);
    });

    internal void SaveSettings() => _ctx.Settings.Save("phoneshare", _cfg);

    // ---------- snapshot demo ----------

    internal void SeedDemoForMode(TransferMode mode)
    {
        _s.Mode = mode;
        _s.IsActive = true;
        _s.IsOpen = true;
        _s.CanRetry = false;
        _s.CloudflaredAvailable = true;
        _s.SshAvailable = true;
        _s.CloudflaredStatus = @"Sẵn sàng: C:\Users\demo\AppData\Local\MyIsland\tools\cloudflared.exe";
        _s.ActiveTunnelChannel = mode == TransferMode.Tunnel ? "Dự phòng (lhr.life)" : "";
        _s.HasActiveTunnelChannel = mode == TransferMode.Tunnel;
        _s.Pin = "482910";
        _s.ShowPin = mode == TransferMode.Tunnel;
        _s.PinHint = mode == TransferMode.Tunnel
            ? "Quét QR để vào thẳng · Link thủ công cần PIN"
            : "LAN mở trực tiếp (có thể bật PIN trong Cài đặt)";
        _s.Url = mode == TransferMode.Tunnel
            ? "https://amber-cloud-river.lhr.life/"
            : "http://192.168.1.24:51327/s/q7LmZ2xV0cRj8sPwK4nYtA/";
        _s.QrUrl = mode == TransferMode.Tunnel
            ? "https://amber-cloud-river.lhr.life/s/q7LmZ2xV0cRj8sPwK4nYtA/?k=9aBcDeFgHiJk"
            : _s.Url;
        _s.Qr = QrImage.Create(QrCode.Encode(_s.QrUrl));
        _s.TimeLeft = "Còn 28 phút";
        _s.CanExtend = true;
        _s.Status = mode == TransferMode.Tunnel
            ? "Đường hầm 4G đã sẵn sàng."
            : "Điện thoại đã kết nối qua Wi-Fi.";
        _s.SelectionText = "Đang chia sẻ 2 tệp · 1 văn bản";
        _s.PillBadgeText = mode == TransferMode.Tunnel ? "4G 64%" : "LAN 64%";
        _s.PillDotBrushKey = mode == TransferMode.Tunnel ? "AccentBrush" : "SuccessBrush";
        _s.ShowPillIndicator = true;
    }

    void Seed()
    {
        TrayItem Item(string path, string size) => new(path) { SizeText = size };
        foreach (var it in new[]
        {
            Item(@"C:\Users\demo\Documents\BaoCao_Q4.pdf", "2.4 MB"),
            Item(@"C:\Users\demo\Pictures\Mockup_UI.png", "840 KB"),
        })
        {
            _s.Choices.Add(new ShareChoice(it));
        }
        _s.SharedTexts.Add(new SharedTextEntry("t1", "https://github.com/cloudflare/cloudflared", DateTime.Now.AddMinutes(-2)));
        _s.HasChoices = true;
        _s.HasSharedTexts = true;
        _s.HasSharedContent = true;

        _s.Address = new ShareAddress("192.168.1.24", "Wi-Fi");
        _s.Addresses.Add(_s.Address);
        _s.Addresses.Add(new ShareAddress("192.168.50.10", "Ethernet"));
        _s.HasManyAddresses = true;
        _s.CanStart = true;

        _s.Transfers.Add(new PhoneTransfer("Video_4K_Demo.mp4", true, 128_900_000) { Percent = 64, Detail = "64% · 122.9 MB" });
        _s.HasTransfers = true;

        _s.History.Add(new TransferHistoryEntry
        {
            Direction = TransferDirection.Receive,
            Mode = TransferMode.Tunnel,
            Kind = TransferKind.File,
            Name = "IMG_2041.HEIC",
            SizeBytes = 2_450_000,
            FilePath = @"C:\Users\demo\Downloads\MyIsland\IMG_2041.HEIC",
            TimestampUtc = DateTime.UtcNow.AddMinutes(-3),
        });
        _s.History.Add(new TransferHistoryEntry
        {
            Direction = TransferDirection.Receive,
            Mode = TransferMode.Lan,
            Kind = TransferKind.Text,
            Name = "Mã xác nhận cuộc họp: 849-210",
            SizeBytes = 30,
            TextContent = "Mã xác nhận cuộc họp: 849-210",
            TimestampUtc = DateTime.UtcNow.AddMinutes(-9),
        });
        _s.History.Add(new TransferHistoryEntry
        {
            Direction = TransferDirection.Send,
            Mode = TransferMode.Lan,
            Kind = TransferKind.File,
            Name = "BaoCao_Q4.pdf",
            SizeBytes = 2_516_582,
            FilePath = @"C:\Users\demo\Documents\BaoCao_Q4.pdf",
            TimestampUtc = DateTime.UtcNow.AddMinutes(-22),
        });
        _s.HasHistory = true;

        SeedDemoForMode(TransferMode.Lan);
        // Keep pill clean in the resting pill snapshot until transfer demo state is shown.
        _s.ShowPillIndicator = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Application.Current.Exit -= OnProcessShutdown;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessShutdown;
        _startCts?.Cancel();
        _downloadCts?.Cancel();
        try { _tunnel?.Dispose(); } catch { }
        _tunnel = null;
        try { _session?.Stop(waitMs: 1000); } catch { }
        _session = null;
        _expiry?.Dispose();
        _idleCheck?.Dispose();
        _tick?.Stop();
        _glanceTimer?.Stop();
    }
}
