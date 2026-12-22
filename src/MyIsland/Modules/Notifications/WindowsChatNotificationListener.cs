using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using MyIsland.Core;
using Windows.Foundation.Metadata;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace MyIsland.Modules.Notifications;

internal sealed record ChatNotificationEvent(
    string DedupeId,
    string AppId,
    string AppName,
    string AccentHex,
    string Sender,
    string Message,
    string? IconPath,
    ImageSource? DirectIcon,
    DateTimeOffset ArrivalTime,
    string? RawAppId = null,
    string? ExePath = null);

internal static class ChatAppMatcher
{
    static readonly IReadOnlyDictionary<string, string[]> BrowserDomainAliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["zalo"] = ["chat.zalo.me", "zalo.me"],
        ["messenger"] = ["messenger.com", "facebook.com", "fb.com", "fb.me", "m.me"],
        ["whatsapp"] = ["web.whatsapp.com", "whatsapp.com"],
        ["telegram"] = ["web.telegram.org", "t.me"],
        ["discord"] = ["discord.com", "discordapp.com"],
        ["teams"] = ["teams.microsoft.com", "teams.live.com"],
    };

    public static ChatAppRule? Match(
        string? primaryId,
        string? displayName,
        IReadOnlyList<ChatAppRule> rules,
        string? payloadXml = null,
        string? parentId = null)
    {
        var pid = primaryId?.Trim() ?? "";
        var parent = parentId?.Trim() ?? "";
        var name = displayName?.Trim() ?? "";
        var (metadataText, fullPayloadText) = WindowsChatNotificationListener.ExtractPayloadSearchFields(payloadXml);
        if (pid.Length == 0 && parent.Length == 0 && name.Length == 0 && fullPayloadText.Length == 0) return null;

        // Never match Windows system toast handlers or MyIsland itself.
        if (IsIgnoredSystemApp(pid, name)) return null;

        var isBrowser = IsBrowserHandler(pid, name, parent);

        // Pass 1: match app identifiers + toast metadata (launch, attribution, action, header, image)
        // before message body text so chat content mentioning another app name never hijacks the match.
        var byMetadata = MatchAgainst(pid, parent, name, metadataText, rules, isBrowser);
        if (byMetadata is not null) return byMetadata;

        // Pass 2: fallback across all payload text nodes.
        return MatchAgainst(pid, parent, name, fullPayloadText, rules, isBrowser);
    }

    static ChatAppRule? MatchAgainst(
        string pid,
        string parent,
        string name,
        string payloadText,
        IReadOnlyList<ChatAppRule> rules,
        bool isBrowser)
    {
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            if (MatchesTerm(pid, parent, name, payloadText, rule.DisplayName)) return rule;
            foreach (var term in rule.MatchTerms)
            {
                if (MatchesTerm(pid, parent, name, payloadText, term)) return rule;
            }
            if (isBrowser && BrowserDomainAliases.TryGetValue(rule.Id, out var aliases))
            {
                foreach (var alias in aliases)
                {
                    if (MatchesTerm(pid, parent, name, payloadText, alias)) return rule;
                }
            }
        }
        return null;
    }

    public static bool IsSelfApp(string primaryId, string displayName) =>
        primaryId.Equals("MyIsland", StringComparison.OrdinalIgnoreCase)
        || displayName.Equals("MyIsland", StringComparison.OrdinalIgnoreCase);

    public static bool IsIgnoredSystemApp(string primaryId, string displayName) =>
        primaryId.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase)
        || primaryId.StartsWith("Microsoft.Windows.", StringComparison.OrdinalIgnoreCase)
        || IsSelfApp(primaryId, displayName);

    public static bool IsBrowserHandler(string? primaryId, string? displayName, string? parentId = null)
    {
        static bool HasBrowserToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return value.Contains("chrome", StringComparison.OrdinalIgnoreCase)
                || value.Contains("._crx_", StringComparison.OrdinalIgnoreCase)
                || value.Contains("msedge", StringComparison.OrdinalIgnoreCase)
                || value.Contains("microsoft edge", StringComparison.OrdinalIgnoreCase)
                || value.Contains("coccoc", StringComparison.OrdinalIgnoreCase)
                || value.Contains("cốc cốc", StringComparison.OrdinalIgnoreCase)
                || value.Contains("coc coc", StringComparison.OrdinalIgnoreCase)
                || value.Contains("opera", StringComparison.OrdinalIgnoreCase)
                || value.Contains("brave", StringComparison.OrdinalIgnoreCase)
                || value.Contains("firefox", StringComparison.OrdinalIgnoreCase)
                || value.Contains("chromium", StringComparison.OrdinalIgnoreCase)
                || value.Contains("vivaldi", StringComparison.OrdinalIgnoreCase);
        }

        return HasBrowserToken(primaryId) || HasBrowserToken(parentId) || HasBrowserToken(displayName);
    }

    static bool MatchesTerm(string primaryId, string parentId, string displayName, string payloadText, string term)
    {
        if (string.IsNullOrWhiteSpace(term)) return false;
        var t = term.Trim();
        return primaryId.Contains(t, StringComparison.OrdinalIgnoreCase)
            || parentId.Contains(t, StringComparison.OrdinalIgnoreCase)
            || displayName.Contains(t, StringComparison.OrdinalIgnoreCase)
            || payloadText.Contains(t, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Listens for Windows toast notifications from allowed chat apps.
/// Prefers WinRT UserNotificationListener when permitted; falls back automatically to event-driven
/// FileSystemWatcher + lightweight 500ms WAL/DB polling + read-only winsqlite3.dll inspection of wpndatabase.db (+ WAL/SHM),
/// plus a lightweight Win32 SetWinEventHook fallback for Zalo PC's custom pop-up windows and selective Windows 10 toast banner suppression.
/// </summary>
internal sealed class WindowsChatNotificationListener : IDisposable
{
    const int BackupPollMs = 500;
    const int WatcherDebounceMs = 100;
    const int ZaloScanMs = 1000;
    const int ZaloDedupeMs = 3000;
    const int ZaloUiaTimeoutMs = 300;
    const int BannerSuppressMs = 5000;
    const int BannerArmMs = 1500;
    const long MaxWpnRowAgeSeconds = 120;

    static WindowsChatNotificationListener? _hookInstance;

    readonly EventBus _bus;
    readonly Func<IReadOnlyList<ChatAppRule>> _getRules;
    readonly Func<bool> _isChatPopupEnabled;
    readonly Func<bool> _isShowAllEnabled;
    readonly Func<bool> _isPrivacyMode;
    readonly Func<bool> _isSuppressWindowsBanner;
    readonly Func<bool> _isSuppressZaloNativePopup;
    readonly Func<bool> _isDebugLogging;
    readonly Dispatcher? _uiDispatcher;
    readonly object _gate = new();
    readonly HashSet<string> _seenIds = new(StringComparer.Ordinal);
    readonly Queue<string> _seenOrder = new();
    readonly Dictionary<string, long> _recentContent = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<uint, (bool IsZalo, string ExePath, long CheckedTick)> _zaloPidCache = new();
    readonly HashSet<nint> _pendingZaloHwnds = new();
    readonly Dictionary<nint, (string Signature, long EvaluatedTick)> _activeZaloPopups = new();
    readonly Dictionary<nint, string> _loggedZaloStates = new();
    readonly Dictionary<nint, (nint OriginalExStyle, long RestoreTick, bool HadLayered)> _suppressedBanners = new();

    UserNotificationListener? _winrt;
    FileSystemWatcher? _watcher;
    Timer? _debounce;
    Timer? _pollTimer;
    Timer? _zaloScanTimer;
    Timer? _bannerRestoreTimer;
    Timer? _bannerProbeTimer;
    nint _zaloShowHook;
    nint _zaloLocHook;
    nint _zaloUncloakHook;
    long _initialMaxId;
    long _initialMaxArrivalTime;
    long _lastMaxId;
    long _lastMaxArrivalTime;
    long _winrtBaselineUtcTicks;
    bool _baselineReady;
    bool _wasChatPopupEnabled;
    long _lastZaloWpnTick;
    long _lastZaloProcProbeTick;
    long _armBannerSuppressUntilTick;
    int _bannerProbeRemaining;
    uint[] _cachedZaloPids = [];
    int _zaloScanInFlight;
    long _lastReadWarnTick;
    WpnFileStamp _lastStamp;
    bool _disposed;
    readonly string _wpnDir;
    readonly string _tempCopyDir;

    readonly record struct WpnFileStamp(
        bool DbExists, long DbLength, long DbWriteTicks,
        bool WalExists, long WalLength, long WalWriteTicks,
        bool ShmExists, long ShmLength, long ShmWriteTicks, long ShmWalSeqHash);

    internal sealed record ParsedToastPayload(
        string Sender,
        string Body,
        string? LogoSrc,
        string SearchableText,
        IReadOnlyList<string> Lines,
        IReadOnlyList<string> Attribution,
        string Launch,
        bool UsedFallbackParser);

    internal long InitialMaxId => Volatile.Read(ref _initialMaxId);
    internal long InitialMaxArrivalTime => Volatile.Read(ref _initialMaxArrivalTime);

    public WindowsChatNotificationListener(
        EventBus bus,
        Func<IReadOnlyList<ChatAppRule>> getRules,
        Func<bool>? isChatPopupEnabled = null,
        Func<bool>? isShowAllEnabled = null,
        Func<bool>? isPrivacyMode = null,
        Dispatcher? uiDispatcher = null,
        Func<bool>? isSuppressWindowsBanner = null,
        Func<bool>? isSuppressZaloNativePopup = null,
        string? wpnDir = null,
        Func<bool>? isDebugLogging = null)
    {
        _bus = bus;
        _getRules = getRules;
        _isChatPopupEnabled = isChatPopupEnabled ?? (() => true);
        _isShowAllEnabled = isShowAllEnabled ?? (() => false);
        _isPrivacyMode = isPrivacyMode ?? (() => false);
        _isSuppressWindowsBanner = isSuppressWindowsBanner ?? (() => true);
        _isSuppressZaloNativePopup = isSuppressZaloNativePopup ?? (() => true);
        _isDebugLogging = isDebugLogging ?? (() => false);
        _uiDispatcher = uiDispatcher;
        _wasChatPopupEnabled = _isChatPopupEnabled();
        _wpnDir = wpnDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Notifications");
        _tempCopyDir = Path.Combine(Path.GetTempPath(), $"MyIsland-wpn-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}");
    }

    public void Start() => Task.Run(StartAsync);

    public void ApplySettings()
    {
        if (_disposed) return;
        var enabled = _isChatPopupEnabled();
        var reEnabled = enabled && !_wasChatPopupEnabled;
        _wasChatPopupEnabled = enabled;

        if (reEnabled && _winrt is null)
        {
            lock (_gate)
            {
                if (TryReadBaseline(out var maxId, out var maxArrival))
                {
                    _initialMaxId = _lastMaxId = maxId;
                    _initialMaxArrivalTime = _lastMaxArrivalTime = maxArrival;
                    _baselineReady = true;
                }
                else
                {
                    _baselineReady = false;
                }
            }
        }

        if (!enabled || !_isSuppressWindowsBanner())
        {
            Volatile.Write(ref _armBannerSuppressUntilTick, 0);
            RestoreAllSuppressedBanners();
        }

        UpdatePollTimerState(enabled);
        SyncZaloHookState(enabled);
    }

    async Task StartAsync()
    {
        if (_disposed) return;

        var winrtStarted = await TryStartWinRtAsync();
        if (winrtStarted)
        {
            Log.Info("Chat notification listener started via WinRT UserNotificationListener.");
        }
        else
        {
            StartWpnDatabaseFallback();
        }

        SyncZaloHookState(_isChatPopupEnabled());
    }

    async Task<bool> TryStartWinRtAsync()
    {
        try
        {
            if (!ApiInformation.IsTypePresent("Windows.UI.Notifications.Management.UserNotificationListener"))
                return false;

            var listener = UserNotificationListener.Current;
            var status = await listener.RequestAccessAsync();
            if (status != UserNotificationListenerAccessStatus.Allowed)
            {
                Log.Info($"WinRT UserNotificationListener access: {status}; falling back to wpndatabase.db.");
                return false;
            }

            // Seed baseline timestamp + existing notifications so historical notifications never replay on startup.
            _winrtBaselineUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
            var existing = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            foreach (var n in existing)
            {
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var lines = binding?.GetTextElements()
                    .Select(t => t.Text?.Trim() ?? "")
                    .Where(t => t.Length > 0)
                    .ToList() ?? [];
                var searchable = string.Join("\n", lines);
                RememberId($"winrt:{n.Id}:{n.CreationTime.UtcTicks}:{ComputePayloadHash(searchable)}");
            }

            listener.NotificationChanged += OnWinRtNotificationChanged;
            _winrt = listener;
            return true;
        }
        catch (Exception ex)
        {
            Log.Info($"WinRT UserNotificationListener unavailable ({ex.GetType().Name}); falling back to wpndatabase.db.");
            return false;
        }
    }

    void OnWinRtNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (_disposed || args.ChangeKind != UserNotificationChangedKind.Added) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var n = sender.GetNotification(args.UserNotificationId);
                if (n is null)
                {
                    var all = await sender.GetNotificationsAsync(NotificationKinds.Toast);
                    n = all.FirstOrDefault(x => x.Id == args.UserNotificationId);
                }
                if (n is null) return;

                var aumid = n.AppInfo?.AppUserModelId ?? "";
                var display = n.AppInfo?.DisplayInfo?.DisplayName ?? "";
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var contentLines = new List<string>();
                var attrLines = new List<string>();
                if (binding is not null)
                {
                    foreach (var el in binding.GetTextElements())
                    {
                        var text = el.Text?.Trim() ?? "";
                        if (text.Length == 0) continue;
                        if (el.Hints.TryGetValue("placement", out var placement)
                            && string.Equals(placement, "attribution", StringComparison.OrdinalIgnoreCase))
                            attrLines.Add(text);
                        else
                            contentLines.Add(text);
                    }
                }
                var displayLines = contentLines.Count > 0 ? contentLines : attrLines;
                var senderFirst = displayLines.Count > 0 ? displayLines[0] : "";
                var bodyRest = displayLines.Count > 1 ? string.Join("\n", displayLines.Skip(1)) : "";
                var rawXml = "";
                var parsed = new ParsedToastPayload(
                    senderFirst,
                    bodyRest,
                    null,
                    string.Join("\n", displayLines.Concat(attrLines)),
                    displayLines,
                    attrLines,
                    "",
                    false);
                var tag = "";
                var group = "";

                if (_winrtBaselineUtcTicks > 0 && n.CreationTime.UtcTicks <= _winrtBaselineUtcTicks)
                {
                    LogChatDebugIfTarget("winrt", n.Id.ToString(), aumid, "", display, "toast", "xml", tag, group, parsed, rawXml, "REJECTED", "before_baseline");
                    return;
                }
                if (DateTimeOffset.UtcNow - n.CreationTime > TimeSpan.FromSeconds(MaxWpnRowAgeSeconds))
                {
                    LogChatDebugIfTarget("winrt", n.Id.ToString(), aumid, "", display, "toast", "xml", tag, group, parsed, rawXml, "REJECTED", $"stale_age>{MaxWpnRowAgeSeconds}s");
                    return;
                }
                if (parsed.Sender.Length == 0 && parsed.Body.Length == 0)
                {
                    LogChatDebugIfTarget("winrt", n.Id.ToString(), aumid, "", display, "toast", "xml", tag, group, parsed, rawXml, "REJECTED", "empty_payload");
                    return;
                }

                var senderName = parsed.Sender;
                var body = parsed.Body;
                var searchablePayload = !string.IsNullOrWhiteSpace(rawXml) ? rawXml : parsed.SearchableText;

                var idKey = $"winrt:{n.Id}:{n.CreationTime.UtcTicks}:{ComputePayloadHash(searchablePayload)}";
                if (!RememberId(idKey))
                {
                    LogChatDebugIfTarget("winrt", n.Id.ToString(), aumid, "", display, "toast", "xml", tag, group, parsed, rawXml, "REJECTED", "duplicate_id");
                    return;
                }

                if (!ChatAppMatcher.IsIgnoredSystemApp(aumid, display) && RememberContent($"sys:{aumid}", senderName, body, 3000))
                    _bus.Post(new SystemToastObserved(aumid, display, senderName, body, n.CreationTime));

                if (!_isChatPopupEnabled())
                {
                    LogDiagnostic("winrt", n.Id.ToString(), aumid, display, "disabled", false);
                    LogChatDebugIfTarget("winrt", n.Id.ToString(), aumid, "", display, "toast", "xml", tag, group, parsed, rawXml, "REJECTED", "chat_popup_disabled");
                    return;
                }

                var showAll = _isShowAllEnabled();
                if (ChatAppMatcher.IsSelfApp(aumid, display))
                {
                    LogDiagnostic("winrt", n.Id.ToString(), aumid, display, "none", false);
                    return;
                }

                var rule = ChatAppMatcher.Match(aumid, display, _getRules(), searchablePayload);
                var passedFilter = rule is not null || showAll;
                var matchedLabel = rule?.Id ?? (showAll ? "all" : "none");
                LogDiagnostic("winrt", n.Id.ToString(), aumid, display, matchedLabel, passedFilter);
                LogChatDebugIfTarget(
                    "winrt", n.Id.ToString(), aumid, "", display, "toast", "xml", tag, group, parsed, rawXml,
                    passedFilter ? "ACCEPTED" : "REJECTED",
                    rule is not null ? $"matched:{rule.Id}" : (showAll ? "show_all" : "no_rule_match"));
                if (!passedFilter) return;

                var appId = rule?.Id ?? (string.IsNullOrWhiteSpace(aumid) ? "windows" : aumid);
                var accentHex = rule?.AccentHex ?? "#5B9DFF";
                var appLabel = ResolveAppLabel(rule, aumid, null, display);
                if (string.Equals(appId, "zalo", StringComparison.OrdinalIgnoreCase))
                {
                    Volatile.Write(ref _lastZaloWpnTick, Environment.TickCount64);
                    RememberContent("zalo", $"{senderName}\0{body}", "", ZaloDedupeMs);
                }

                if (ShouldSuppressWindowsBanner(_isSuppressWindowsBanner(), isChatNotification: rule is not null))
                    TriggerWindowsBannerSuppression();

                ImageSource? logo = null;
                try
                {
                    if (n.AppInfo?.DisplayInfo is { } info)
                    {
                        var streamRef = info.GetLogo(new Windows.Foundation.Size(48, 48));
                        if (streamRef is not null)
                        {
                            using var rs = await streamRef.OpenReadAsync();
                            if (rs.Size is > 0 and < 1_000_000)
                            {
                                using var ms = new MemoryStream((int)rs.Size);
                                await rs.AsStreamForRead().CopyToAsync(ms);
                                ms.Position = 0;
                                logo = DecodeBytes(ms.ToArray());
                            }
                        }
                    }
                }
                catch { /* logo is optional */ }

                _bus.Post(new ChatNotificationEvent(
                    idKey, appId, appLabel, accentHex, senderName, body, null, logo, n.CreationTime, RawAppId: aumid));
            }
            catch (Exception ex) { Log.Warn("WinRT toast processing failed", ex); }
        });
    }

    // ---------- Unpackaged fallback: FileSystemWatcher + lightweight 500ms WAL polling + read-only winsqlite3.dll on wpndatabase.db ----------

    internal bool StartWpnDatabaseFallback()
    {
        var dbPath = Path.Combine(_wpnDir, "wpndatabase.db");
        if (!Directory.Exists(_wpnDir) || !File.Exists(dbPath))
        {
            Log.Warn("wpndatabase.db not found; Windows chat notification fallback inactive.");
            return false;
        }

        try
        {
            if (TryReadBaseline(out var maxId, out var maxArrival))
            {
                _initialMaxId = _lastMaxId = maxId;
                _initialMaxArrivalTime = _lastMaxArrivalTime = maxArrival;
                _baselineReady = true;
            }
            _lastStamp = ReadWpnStamp();
            _debounce = new Timer(_ => PollWpnChanges(forceQuery: true), null, Timeout.Infinite, Timeout.Infinite);
            _pollTimer = new Timer(_ => CheckWpnStampAndPoll(), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(_wpnDir, "wpndatabase.db*")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnWpnFileChanged;
            _watcher.Created += OnWpnFileChanged;
            _watcher.Renamed += OnWpnFileChanged;
            UpdatePollTimerState(_isChatPopupEnabled());
            Log.Info($"Chat notification listener started via wpndatabase.db fallback (InitialMaxId={_initialMaxId}, InitialMaxArrivalTime={_initialMaxArrivalTime}, baselineReady={_baselineReady}).");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not start wpndatabase.db watcher", ex);
            return false;
        }
    }

    internal void PollWpnChangesForTest(bool forceQuery = true) => PollWpnChanges(forceQuery);

    void UpdatePollTimerState(bool enabled)
    {
        if (_disposed || _pollTimer is null) return;
        try
        {
            _pollTimer.Change(enabled ? BackupPollMs : Timeout.Infinite, enabled ? BackupPollMs : Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    void OnWpnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        try { _debounce?.Change(WatcherDebounceMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    void CheckWpnStampAndPoll()
    {
        if (_disposed || !_isChatPopupEnabled()) return;
        var current = ReadWpnStamp();
        var needsCheck = !_baselineReady
            || current != _lastStamp
            || (current.WalExists && !current.ShmExists);
        _lastStamp = current;
        if (needsCheck)
            PollWpnChanges(forceQuery: false);
    }

    WpnFileStamp ReadWpnStamp()
    {
        var dbPath = Path.Combine(_wpnDir, "wpndatabase.db");
        var walPath = Path.Combine(_wpnDir, "wpndatabase.db-wal");
        var shmPath = Path.Combine(_wpnDir, "wpndatabase.db-shm");

        var dbInfo = new FileInfo(dbPath);
        var walInfo = new FileInfo(walPath);
        var shmInfo = new FileInfo(shmPath);
        var shmHash = shmInfo.Exists ? ReadShmWalHeaderHash(shmPath) : 0L;

        return new WpnFileStamp(
            dbInfo.Exists, dbInfo.Exists ? dbInfo.Length : 0L, dbInfo.Exists ? dbInfo.LastWriteTimeUtc.Ticks : 0L,
            walInfo.Exists, walInfo.Exists ? walInfo.Length : 0L, walInfo.Exists ? walInfo.LastWriteTimeUtc.Ticks : 0L,
            shmInfo.Exists, shmInfo.Exists ? shmInfo.Length : 0L, shmInfo.Exists ? shmInfo.LastWriteTimeUtc.Ticks : 0L, shmHash);
    }

    static long ReadShmWalHeaderHash(string shmPath)
    {
        try
        {
            Span<byte> buf = stackalloc byte[32];
            using var fs = new FileStream(shmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = fs.Read(buf);
            if (read < 20) return read;
            unchecked
            {
                long h = 17;
                for (var i = 0; i < read; i += 4)
                {
                    if (i + 4 <= read)
                    {
                        var v = BitConverter.ToUInt32(buf.Slice(i, 4));
                        h = (h * 31) ^ v;
                    }
                }
                return h;
            }
        }
        catch
        {
            return -1;
        }
    }

    void PollWpnChanges(bool forceQuery)
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (forceQuery) _lastStamp = ReadWpnStamp();

                if (!_baselineReady)
                {
                    if (TryReadBaseline(out var baselineId, out var baselineArrival))
                    {
                        _initialMaxId = _lastMaxId = baselineId;
                        _initialMaxArrivalTime = _lastMaxArrivalTime = baselineArrival;
                        _baselineReady = true;
                        Log.Info($"[ChatListener] Seeded baseline wpndatabase.db InitialMaxId={_initialMaxId}, InitialMaxArrivalTime={_initialMaxArrivalTime}");
                    }
                    return;
                }

                var (ok, rows) = QueryNewWpnRows(_lastMaxId, _lastMaxArrivalTime);
                if (!ok) return;

                if (rows.Count == 0)
                {
                    if (TryReadBaseline(out var currentMaxId, out var currentMaxArrival) && currentMaxId < _lastMaxId)
                    {
                        Log.Info($"[ChatListener] wpndatabase.db Id reset detected ({_lastMaxId} -> {currentMaxId}); resetting baseline.");
                        _initialMaxId = _lastMaxId = currentMaxId;
                        _initialMaxArrivalTime = _lastMaxArrivalTime = currentMaxArrival;
                    }
                    return;
                }

                var nowUtcFileTime = DateTime.UtcNow.ToFileTimeUtc();
                foreach (var row in rows)
                {
                    if (row.Id > _lastMaxId) _lastMaxId = row.Id;
                    if (row.ArrivalTime > _lastMaxArrivalTime) _lastMaxArrivalTime = row.ArrivalTime;
                    ProcessWpnRow(row, nowUtcFileTime);
                }
            }
            catch (Exception ex)
            {
                LogReadFailure("Reading wpndatabase.db failed", ex);
            }
        }
    }

    void ProcessWpnRow(WpnRow row, long nowUtcFileTime)
    {
        var parsed = ParseToastPayload(row.Payload);

        // Strictly ignore historical rows from before app startup (only Id > InitialMaxId or ArrivalTime > InitialMaxArrivalTime).
        // Compare using UTC FileTime directly (never DateTime.Now) so UTC+7 or other local timezones never skew filtering.
        if (!IsNewOrUpdatedWpnRow(row.Id, _initialMaxId, row.ArrivalTime, _initialMaxArrivalTime, nowUtcFileTime, MaxWpnRowAgeSeconds))
        {
            if (row.Id > _initialMaxId || row.ArrivalTime > _initialMaxArrivalTime)
                LogChatDebugIfTarget("wpndb", row.Id.ToString(), row.PrimaryId, row.ParentId, row.DisplayName, row.Type, row.PayloadType, row.Tag, row.Group, parsed, row.Payload, "REJECTED", $"stale_age>{MaxWpnRowAgeSeconds}s");
            return;
        }

        // Composite dedupe key (Id, ArrivalTime, PayloadHash) so in-place toast updates (same Id, new ArrivalTime/Payload) trigger pop-ups.
        var dedupeKey = BuildWpnDedupeKey(row.Id, row.ArrivalTime, row.Payload);
        if (!RememberId(dedupeKey))
        {
            LogChatDebugIfTarget("wpndb", row.Id.ToString(), row.PrimaryId, row.ParentId, row.DisplayName, row.Type, row.PayloadType, row.Tag, row.Group, parsed, row.Payload, "REJECTED", "duplicate_id");
            return;
        }

        var arrival = row.ArrivalTime > 0
            ? new DateTimeOffset(DateTime.FromFileTimeUtc(row.ArrivalTime))
            : DateTimeOffset.UtcNow;

        if (parsed.Sender.Length == 0 && parsed.Body.Length == 0)
        {
            LogChatDebugIfTarget("wpndb", row.Id.ToString(), row.PrimaryId, row.ParentId, row.DisplayName, row.Type, row.PayloadType, row.Tag, row.Group, parsed, row.Payload, "REJECTED", parsed.UsedFallbackParser ? "empty_payload_after_xml_fallback" : "empty_payload");
            return;
        }

        var senderName = parsed.Sender;
        var body = parsed.Body;

        if (!ChatAppMatcher.IsIgnoredSystemApp(row.PrimaryId, row.DisplayName) && RememberContent($"sys:{row.PrimaryId}", senderName, body, 3000))
            _bus.Post(new SystemToastObserved(row.PrimaryId, row.DisplayName, senderName, body, arrival));

        if (!_isChatPopupEnabled())
        {
            LogDiagnostic("wpndb", row.Id.ToString(), row.PrimaryId, row.DisplayName, "disabled", false);
            LogChatDebugIfTarget("wpndb", row.Id.ToString(), row.PrimaryId, row.ParentId, row.DisplayName, row.Type, row.PayloadType, row.Tag, row.Group, parsed, row.Payload, "REJECTED", "chat_popup_disabled");
            return;
        }

        var showAll = _isShowAllEnabled();
        if (ChatAppMatcher.IsSelfApp(row.PrimaryId, row.DisplayName))
        {
            LogDiagnostic("wpndb", row.Id.ToString(), row.PrimaryId, row.DisplayName, "none", false);
            return;
        }

        var rule = ChatAppMatcher.Match(row.PrimaryId, row.DisplayName, _getRules(), row.Payload, row.ParentId);
        var passedFilter = rule is not null || showAll;
        var matchedLabel = rule?.Id ?? (showAll ? "all" : "none");
        LogDiagnostic("wpndb", row.Id.ToString(), row.PrimaryId, row.DisplayName, matchedLabel, passedFilter);
        LogChatDebugIfTarget(
            "wpndb", row.Id.ToString(), row.PrimaryId, row.ParentId, row.DisplayName, row.Type, row.PayloadType, row.Tag, row.Group, parsed, row.Payload,
            passedFilter ? "ACCEPTED" : "REJECTED",
            rule is not null ? $"matched:{rule.Id}" : (showAll ? "show_all" : "no_rule_match"));
        if (!passedFilter) return;

        var appId = rule?.Id ?? (string.IsNullOrWhiteSpace(row.PrimaryId) ? "windows" : row.PrimaryId);
        var accentHex = rule?.AccentHex ?? "#5B9DFF";
        var appLabel = ResolveAppLabel(rule, row.PrimaryId, row.ParentId, row.DisplayName);
        if (senderName.Length == 0) senderName = appLabel;

        if (string.Equals(appId, "zalo", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _lastZaloWpnTick, Environment.TickCount64);
            RememberContent("zalo", $"{senderName}\0{body}", "", ZaloDedupeMs);
        }

        if (ShouldSuppressWindowsBanner(_isSuppressWindowsBanner(), isChatNotification: rule is not null))
            TriggerWindowsBannerSuppression();

        var iconSpec = NormalizeLocalIcon(parsed.LogoSrc) ?? NormalizeLocalIcon(row.IconUri);
        _bus.Post(new ChatNotificationEvent(dedupeKey, appId, appLabel, accentHex, senderName, body, iconSpec, null, arrival, RawAppId: row.PrimaryId));
    }

    internal static bool IsNewWpnRow(long rowId, long lastSeenId, long arrivalFileTimeUtc, long nowUtcFileTime, long maxAgeSeconds = MaxWpnRowAgeSeconds)
    {
        if (rowId <= lastSeenId) return false;
        if (arrivalFileTimeUtc <= 0) return true;
        var maxAgeTicks = maxAgeSeconds * TimeSpan.TicksPerSecond;
        return nowUtcFileTime - arrivalFileTimeUtc <= maxAgeTicks;
    }

    internal static bool IsNewOrUpdatedWpnRow(
        long rowId,
        long baselineId,
        long arrivalFileTimeUtc,
        long baselineArrivalTimeUtc,
        long nowUtcFileTime,
        long maxAgeSeconds = MaxWpnRowAgeSeconds)
    {
        if (rowId <= baselineId && arrivalFileTimeUtc <= baselineArrivalTimeUtc) return false;
        if (arrivalFileTimeUtc <= 0) return rowId > baselineId;
        var maxAgeTicks = maxAgeSeconds * TimeSpan.TicksPerSecond;
        return nowUtcFileTime - arrivalFileTimeUtc <= maxAgeTicks;
    }

    internal static string ComputePayloadHash(string? payload)
    {
        if (string.IsNullOrEmpty(payload)) return "0";
        var bytes = Encoding.UTF8.GetBytes(payload);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    internal static string BuildWpnDedupeKey(long id, long arrivalTime, string? payload) =>
        $"wpn:{id}:{arrivalTime}:{ComputePayloadHash(payload)}";

    internal static bool ShouldSuppressWindowsBanner(bool suppressSettingEnabled, bool isChatNotification) =>
        suppressSettingEnabled && isChatNotification;

    internal static bool IsWindowsToastBannerTitle(string? windowTitle)
    {
        var title = windowTitle?.Trim() ?? "";
        return title.Equals("New notification", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Thông báo mới", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsWindowsToastBannerWindow(
        string? exePathOrName,
        string? className,
        string? windowTitle,
        bool isVisible,
        bool isCloaked,
        bool inBottomCorner)
    {
        if (!isVisible || isCloaked || !inBottomCorner) return false;
        if (!string.Equals(className?.Trim(), "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!IsWindowsToastBannerTitle(windowTitle))
            return false;
        var exeName = string.IsNullOrWhiteSpace(exePathOrName) ? "" : Path.GetFileNameWithoutExtension(exePathOrName.Trim());
        return exeName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase);
    }

    static string ResolveAppLabel(ChatAppRule? rule, string primaryId, string? parentId, string displayName, string? exePath = null)
    {
        if (rule is not null)
        {
            if (ChatAppMatcher.IsBrowserHandler(primaryId, displayName, parentId) || string.IsNullOrWhiteSpace(displayName))
                return rule.DisplayName;
            return displayName.Trim();
        }
        var friendly = NotifyIcons.ResolveFriendlyAppName(primaryId, exePath);
        if (!string.IsNullOrWhiteSpace(friendly)) return friendly;
        if (!string.IsNullOrWhiteSpace(displayName)) return displayName.Trim();
        if (!string.IsNullOrWhiteSpace(primaryId)) return primaryId.Trim();
        return "Windows";
    }

    static void LogDiagnostic(string source, string id, string? handler, string? displayName, string appMatched, bool passedFilter)
    {
        var h = !string.IsNullOrWhiteSpace(handler) ? handler.Trim()
            : (!string.IsNullOrWhiteSpace(displayName) ? displayName.Trim() : "unknown");
        Log.Info($"[ChatListener] Source={source} | Id={id} | Handler={h} | AppMatched={appMatched} | PassedFilter={(passedFilter ? "true" : "false")}");
    }

    bool IsDebugEnabled =>
        _isDebugLogging()
        || string.Equals(Environment.GetEnvironmentVariable("MYISLAND_CHAT_DEBUG"), "1", StringComparison.Ordinal);

    internal static bool IsDebugTargetApp(string? appId, string? appName, string? primaryId, string? payloadOrXml)
    {
        static bool HasTarget(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            return s.Contains("messenger", StringComparison.OrdinalIgnoreCase)
                || s.Contains("zalo", StringComparison.OrdinalIgnoreCase)
                || s.Contains("facebook", StringComparison.OrdinalIgnoreCase)
                || s.Contains("fb.com", StringComparison.OrdinalIgnoreCase)
                || s.Contains("fb.me", StringComparison.OrdinalIgnoreCase)
                || s.Contains("m.me", StringComparison.OrdinalIgnoreCase)
                || s.Contains("meta.messenger", StringComparison.OrdinalIgnoreCase);
        }

        return HasTarget(appId)
            || HasTarget(appName)
            || HasTarget(primaryId)
            || HasTarget(payloadOrXml)
            || ChatAppMatcher.IsBrowserHandler(primaryId, appName);
    }

    void LogChatDebugIfTarget(
        string source,
        string id,
        string? primaryId,
        string? parentId,
        string? displayName,
        string? type,
        string? payloadType,
        string? tag,
        string? group,
        ParsedToastPayload parsed,
        string? rawXml,
        string decision,
        string reason)
    {
        if (!IsDebugEnabled) return;
        if (!IsDebugTargetApp(null, displayName, primaryId, rawXml ?? parsed.SearchableText)) return;

        static string Esc(string? s, int max = 200)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var oneLine = s.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
            return oneLine.Length > max ? oneLine[..max] + "…" : oneLine;
        }

        var linesFmt = parsed.Lines.Count == 0
            ? "[]"
            : "[" + string.Join(", ", parsed.Lines.Select((t, i) => $"[{i}]=\"{Esc(t, 160)}\"")) + "]";
        var attrFmt = parsed.Attribution.Count == 0
            ? "[]"
            : "[" + string.Join(", ", parsed.Attribution.Select(t => $"\"{Esc(t, 120)}\"")) + "]";

        var xmlSnippet = Esc(rawXml, 500);
        var fallbackFlag = parsed.UsedFallbackParser ? " | FallbackXml=true" : "";
        Log.Info(
            $"[ChatDebug] Source={source} | Decision={decision} | Reason={reason} | Id={id} | AppId={Esc(primaryId, 120)} | Parent={Esc(parentId, 100)} | Display={Esc(displayName, 80)} | Type={Esc(type, 24)}/{Esc(payloadType, 16)} | Tag=\"{Esc(tag, 80)}\" | Group=\"{Esc(group, 80)}\" | Title=\"{Esc(parsed.Sender, 120)}\" | Lines={linesFmt} | Attribution={attrFmt} | Launch=\"{Esc(parsed.Launch, 180)}\"{fallbackFlag} | RawXml=\"{xmlSnippet}\"");
    }

    internal static (string Sender, string Body, string? LogoSrc) ParseToastXml(string xml)
    {
        var p = ParseToastPayload(xml);
        return (p.Sender, p.Body, p.LogoSrc);
    }

    internal static string SanitizeXmlControlChars(string xml)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < xml.Length; i++)
        {
            var c = xml[i];
            if (char.IsHighSurrogate(c) && i + 1 < xml.Length && char.IsLowSurrogate(xml[i + 1]))
            {
                var low = xml[++i];
                if (sb is not null)
                {
                    sb.Append(c);
                    sb.Append(low);
                }
                continue;
            }
            var valid = c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD);
            if (!valid)
            {
                sb ??= new StringBuilder(xml, 0, i, xml.Length);
                continue;
            }
            sb?.Append(c);
        }
        return sb is null ? xml : sb.ToString();
    }

    internal static ParsedToastPayload ParseToastPayload(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return new("", "", null, "", [], [], "", false);
        var cleaned = SanitizeXmlControlChars(xml.Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n'));
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true };
            using var sr = new StringReader(cleaned);
            using var xr = XmlReader.Create(sr, settings);
            var doc = XDocument.Load(xr);

            var allTextNodes = doc.Descendants("text").ToList();
            var contentTexts = new List<string>();
            var attributionTexts = new List<string>();
            foreach (var node in allTextNodes)
            {
                var value = node.Value.Trim();
                if (value.Length == 0) continue;
                var placement = (string?)node.Attribute("placement");
                if (string.Equals(placement, "attribution", StringComparison.OrdinalIgnoreCase))
                    attributionTexts.Add(value);
                else
                    contentTexts.Add(value);
            }

            var displayLines = contentTexts.Count > 0 ? contentTexts : attributionTexts;
            var sender = displayLines.Count > 0 ? displayLines[0] : "";
            var body = displayLines.Count > 1 ? string.Join("\n", displayLines.Skip(1)) : "";
            var launch = (string?)doc.Root?.Attribute("launch") ?? "";

            var logo = doc.Descendants("image")
                .FirstOrDefault(i => string.Equals((string?)i.Attribute("placement"), "appLogoOverride", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("src")?.Value;
            if (string.IsNullOrWhiteSpace(logo))
            {
                logo = doc.Descendants("image")
                    .Select(i => (string?)i.Attribute("src"))
                    .FirstOrDefault(src => NormalizeLocalIcon(src) is not null);
            }

            var (_, full) = ExtractSearchableFields(doc);
            return new(sender, body, logo, full, displayLines, attributionTexts, launch, false);
        }
        catch
        {
            // Fallback regex extractor so a quirky XML entity/attribute never silently drops a notification.
            var contentTexts = new List<string>();
            var attributionTexts = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                cleaned, @"<text(?<attrs>[^>]*)>(?<val>.*?)</text>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline))
            {
                var attrs = m.Groups["attrs"].Value;
                var val = System.Net.WebUtility.HtmlDecode(m.Groups["val"].Value).Trim();
                if (val.Length == 0) continue;
                if (attrs.Contains("attribution", StringComparison.OrdinalIgnoreCase))
                    attributionTexts.Add(val);
                else
                    contentTexts.Add(val);
            }
            var launchMatch = System.Text.RegularExpressions.Regex.Match(cleaned, @"launch=""(?<l>[^""]*)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var launch = launchMatch.Success ? System.Net.WebUtility.HtmlDecode(launchMatch.Groups["l"].Value) : "";
            var displayLines = contentTexts.Count > 0 ? contentTexts : attributionTexts;
            var sender = displayLines.Count > 0 ? displayLines[0] : "";
            var body = displayLines.Count > 1 ? string.Join("\n", displayLines.Skip(1)) : "";
            return new(sender, body, null, cleaned, displayLines, attributionTexts, launch, true);
        }
    }

    internal static string ExtractSearchablePayloadText(string? xml) =>
        ExtractPayloadSearchFields(xml).Full;

    internal static (string Metadata, string Full) ExtractPayloadSearchFields(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return ("", "");
        try
        {
            var cleaned = xml.Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true };
            using var sr = new StringReader(cleaned);
            using var xr = XmlReader.Create(sr, settings);
            var doc = XDocument.Load(xr);
            return ExtractSearchableFields(doc);
        }
        catch
        {
            return (xml, xml);
        }
    }

    static (string Metadata, string Full) ExtractSearchableFields(XDocument doc)
    {
        var metadataParts = new List<string>();
        var bodyParts = new List<string>();

        static void AddIfNonEmpty(List<string> list, string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            var trimmed = v.Trim();
            list.Add(trimmed);
            if (trimmed.Contains('%', StringComparison.Ordinal))
            {
                try
                {
                    var unescaped = Uri.UnescapeDataString(trimmed);
                    if (!string.Equals(unescaped, trimmed, StringComparison.Ordinal))
                        list.Add(unescaped);
                }
                catch { }
            }
        }

        if (doc.Root is { } root)
        {
            AddIfNonEmpty(metadataParts, (string?)root.Attribute("launch"));
            AddIfNonEmpty(metadataParts, (string?)root.Attribute("arguments"));
        }
        foreach (var b in doc.Descendants("binding"))
        {
            foreach (var attr in b.Attributes())
                AddIfNonEmpty(metadataParts, attr.Value);
        }
        foreach (var t in doc.Descendants("text"))
        {
            var placement = (string?)t.Attribute("placement");
            if (string.Equals(placement, "attribution", StringComparison.OrdinalIgnoreCase))
            {
                AddIfNonEmpty(metadataParts, placement);
                AddIfNonEmpty(metadataParts, t.Value);
            }
            else
            {
                AddIfNonEmpty(bodyParts, placement);
                AddIfNonEmpty(bodyParts, t.Value);
            }
        }
        foreach (var img in doc.Descendants("image"))
            AddIfNonEmpty(metadataParts, (string?)img.Attribute("src"));
        foreach (var act in doc.Descendants("action"))
        {
            AddIfNonEmpty(metadataParts, (string?)act.Attribute("arguments"));
            AddIfNonEmpty(metadataParts, (string?)act.Attribute("content"));
        }
        foreach (var hdr in doc.Descendants("header"))
        {
            AddIfNonEmpty(metadataParts, (string?)hdr.Attribute("id"));
            AddIfNonEmpty(metadataParts, (string?)hdr.Attribute("title"));
            AddIfNonEmpty(metadataParts, (string?)hdr.Attribute("arguments"));
        }

        var metadata = string.Join("\n", metadataParts);
        var full = bodyParts.Count == 0
            ? metadata
            : metadataParts.Count == 0
                ? string.Join("\n", bodyParts)
                : metadata + "\n" + string.Join("\n", bodyParts);
        return (metadata, full);
    }

    // ---------- Windows 10 toast banner & Zalo native popup transparency suppression ----------

    void TriggerWindowsBannerSuppression()
    {
        if (_disposed || !_isSuppressWindowsBanner()) return;
        Volatile.Write(ref _armBannerSuppressUntilTick, Environment.TickCount64 + BannerArmMs);
        TrySuppressVisibleWindowsToastBanners();
        ScheduleDelayedBannerProbes();
    }

    void ScheduleDelayedBannerProbes()
    {
        if (_disposed) return;
        Volatile.Write(ref _bannerProbeRemaining, 5);
        _bannerProbeTimer ??= new Timer(_ => OnBannerProbeTick(), null, Timeout.Infinite, Timeout.Infinite);
        try { _bannerProbeTimer.Change(70, 180); }
        catch (ObjectDisposedException) { }
    }

    void OnBannerProbeTick()
    {
        if (_disposed || !_isSuppressWindowsBanner())
        {
            try { _bannerProbeTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            return;
        }
        TrySuppressVisibleWindowsToastBanners();
        if (Interlocked.Decrement(ref _bannerProbeRemaining) <= 0
            || Environment.TickCount64 > Volatile.Read(ref _armBannerSuppressUntilTick))
        {
            try { _bannerProbeTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }
    }

    void TrySuppressVisibleWindowsToastBanners()
    {
        if (_disposed || !_isSuppressWindowsBanner()) return;
        foreach (var hwnd in ZaloNative.EnumTopLevelWindows())
        {
            if (IsWindowsToastBannerHwnd(hwnd))
                SuppressWindowTransparent(hwnd, BannerSuppressMs);
        }
    }

    bool IsWindowsToastBannerHwnd(nint hwnd)
    {
        if (hwnd == 0 || !ZaloNative.IsWindowVisible(hwnd)) return false;
        var className = ZaloNative.GetClassName(hwnd);
        if (!string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
            return false;
        var title = ZaloNative.GetWindowTitle(hwnd);
        if (!IsWindowsToastBannerTitle(title))
            return false;
        ZaloNative.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return false;
        var exePath = GetProcessExePathCached(pid);
        var isCloaked = ZaloNative.IsWindowCloaked(hwnd);
        var inCorner = ZaloNative.TryGetMonitorRect(hwnd, out var monRect)
            && ZaloNative.GetWindowRect(hwnd, out var rect)
            && IsInBottomCorner(rect, monRect);
        return IsWindowsToastBannerWindow(exePath, className, title, isVisible: true, isCloaked, inCorner);
    }

    void SuppressWindowTransparent(nint hwnd, int durationMs = BannerSuppressMs)
    {
        if (_disposed || hwnd == 0 || !ZaloNative.IsWindow(hwnd)) return;
        var now = Environment.TickCount64;
        var restoreAt = now + durationMs;

        lock (_gate)
        {
            if (_suppressedBanners.TryGetValue(hwnd, out var existing))
            {
                _suppressedBanners[hwnd] = (existing.OriginalExStyle, Math.Max(existing.RestoreTick, restoreAt), existing.HadLayered);
            }
            else
            {
                var exStyle = ZaloNative.GetWindowLongPtr(hwnd, ZaloNative.GWL_EXSTYLE);
                var hadLayered = (exStyle & (nint)ZaloNative.WS_EX_LAYERED) != 0;
                if (!hadLayered)
                    ZaloNative.SetWindowLongPtr(hwnd, ZaloNative.GWL_EXSTYLE, exStyle | (nint)ZaloNative.WS_EX_LAYERED);

                if (!ZaloNative.SetLayeredWindowAttributes(hwnd, 0, 0, ZaloNative.LWA_ALPHA))
                {
                    if (!hadLayered) ZaloNative.SetWindowLongPtr(hwnd, ZaloNative.GWL_EXSTYLE, exStyle);
                    return;
                }

                _suppressedBanners[hwnd] = (exStyle, restoreAt, hadLayered);
            }
            ScheduleNextBannerRestoreLocked(now);
        }
    }

    void ScheduleNextBannerRestoreLocked(long now)
    {
        if (_disposed || _suppressedBanners.Count == 0) return;
        var earliest = _suppressedBanners.Values.Min(v => v.RestoreTick);
        var delayMs = Math.Clamp(earliest - now, 50, BannerSuppressMs + 500);
        _bannerRestoreTimer ??= new Timer(_ => RestoreExpiredBanners(), null, Timeout.Infinite, Timeout.Infinite);
        try { _bannerRestoreTimer.Change(delayMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    void RestoreExpiredBanners()
    {
        List<(nint Hwnd, nint OriginalExStyle, bool HadLayered)> toRestore = [];
        var now = Environment.TickCount64;
        lock (_gate)
        {
            foreach (var kv in _suppressedBanners.ToList())
            {
                if (kv.Value.RestoreTick <= now || !ZaloNative.IsWindow(kv.Key))
                {
                    _suppressedBanners.Remove(kv.Key);
                    toRestore.Add((kv.Key, kv.Value.OriginalExStyle, kv.Value.HadLayered));
                }
            }
            if (_suppressedBanners.Count > 0)
                ScheduleNextBannerRestoreLocked(now);
        }

        foreach (var item in toRestore)
            RestoreWindowOpacity(item.Hwnd, item.OriginalExStyle, item.HadLayered);
    }

    void RestoreAllSuppressedBanners()
    {
        List<(nint Hwnd, nint OriginalExStyle, bool HadLayered)> toRestore;
        lock (_gate)
        {
            toRestore = _suppressedBanners.Select(kv => (kv.Key, kv.Value.OriginalExStyle, kv.Value.HadLayered)).ToList();
            _suppressedBanners.Clear();
        }
        try { _bannerProbeTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        try { _bannerRestoreTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        foreach (var item in toRestore)
            RestoreWindowOpacity(item.Hwnd, item.OriginalExStyle, item.HadLayered);
    }

    static void RestoreWindowOpacity(nint hwnd, nint originalExStyle, bool hadLayered)
    {
        if (hwnd == 0 || !ZaloNative.IsWindow(hwnd)) return;
        try
        {
            ZaloNative.SetLayeredWindowAttributes(hwnd, 0, 255, ZaloNative.LWA_ALPHA);
            if (!hadLayered)
                ZaloNative.SetWindowLongPtr(hwnd, ZaloNative.GWL_EXSTYLE, originalExStyle);
        }
        catch { }
    }

    // ---------- Zalo PC Electron pop-up fallback (SetWinEventHook SHOW/UNCLOAKED/LOCATIONCHANGE + 1s scan + UIA) ----------

    sealed record ZaloWindowInfo(
        nint Hwnd,
        uint Pid,
        string ExePath,
        string ClassName,
        ZaloNative.RECT Rect,
        double WidthDip,
        double HeightDip,
        nint Style,
        nint ExStyle,
        bool IsVisible,
        bool IsCloaked,
        bool InBottomCorner,
        string WindowTitle);

    void SyncZaloHookState(bool enabled)
    {
        if (_disposed) return;
        UpdateZaloScanTimer(enabled);
        if (_uiDispatcher is not null && !_uiDispatcher.CheckAccess())
        {
            try
            {
                if (!_uiDispatcher.HasShutdownStarted)
                    _uiDispatcher.BeginInvoke(() => ApplyZaloHookUi(enabled));
            }
            catch { }
            return;
        }
        ApplyZaloHookUi(enabled);
    }

    void UpdateZaloScanTimer(bool enabled)
    {
        if (_disposed) return;
        if (!enabled)
        {
            _zaloScanTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }
        _zaloScanTimer ??= new Timer(_ => ScanZaloPopupWindows(), null, Timeout.Infinite, Timeout.Infinite);
        try { _zaloScanTimer.Change(ZaloScanMs, ZaloScanMs); }
        catch (ObjectDisposedException) { }
    }

    unsafe void ApplyZaloHookUi(bool enabled)
    {
        if (_disposed || !enabled)
        {
            UninstallZaloHookUi();
            return;
        }
        if (_zaloShowHook != 0) return;

        _hookInstance = this;
        const uint flags = ZaloNative.WINEVENT_OUTOFCONTEXT | ZaloNative.WINEVENT_SKIPOWNPROCESS;
        _zaloShowHook = ZaloNative.SetWinEventHook(ZaloNative.EVENT_OBJECT_SHOW, ZaloNative.EVENT_OBJECT_SHOW, 0, &OnZaloWinEvent, 0, 0, flags);
        _zaloLocHook = ZaloNative.SetWinEventHook(ZaloNative.EVENT_OBJECT_LOCATIONCHANGE, ZaloNative.EVENT_OBJECT_LOCATIONCHANGE, 0, &OnZaloWinEvent, 0, 0, flags);
        _zaloUncloakHook = ZaloNative.SetWinEventHook(ZaloNative.EVENT_OBJECT_UNCLOAKED, ZaloNative.EVENT_OBJECT_UNCLOAKED, 0, &OnZaloWinEvent, 0, 0, flags);
        if (_zaloShowHook != 0 || _zaloLocHook != 0 || _zaloUncloakHook != 0)
            Log.Info("Zalo PC Win32 SetWinEventHook (SHOW, LOCATIONCHANGE, UNCLOAKED) attached.");
    }

    void UninstallZaloHookUi()
    {
        if (_zaloShowHook != 0) { ZaloNative.UnhookWinEvent(_zaloShowHook); _zaloShowHook = 0; }
        if (_zaloLocHook != 0) { ZaloNative.UnhookWinEvent(_zaloLocHook); _zaloLocHook = 0; }
        if (_zaloUncloakHook != 0) { ZaloNative.UnhookWinEvent(_zaloUncloakHook); _zaloUncloakHook = 0; }
        if (ReferenceEquals(_hookInstance, this)) _hookInstance = null;
    }

    [UnmanagedCallersOnly]
    static void OnZaloWinEvent(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (idObject != 0 || idChild != 0 || hwnd == 0) return;
            if (_hookInstance is not { } self || self._disposed) return;
            self.HandleWinEvent(hwnd);
        }
        catch { /* never throw across native boundary */ }
    }

    void HandleWinEvent(nint hwnd)
    {
        if (!_isChatPopupEnabled()) return;
        if (!ZaloNative.IsWindowVisible(hwnd)) return;

        if (_isSuppressWindowsBanner()
            && Environment.TickCount64 <= Volatile.Read(ref _armBannerSuppressUntilTick)
            && IsWindowsToastBannerHwnd(hwnd))
        {
            SuppressWindowTransparent(hwnd, BannerSuppressMs);
            return;
        }

        ZaloNative.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || !IsZaloProcess(pid, out var exePath)) return;

        lock (_gate)
        {
            if (!_pendingZaloHwnds.Add(hwnd)) return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(85).ConfigureAwait(false);
                await EvaluateZaloPopupCandidateAsync(hwnd, exePath).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                lock (_gate) { _pendingZaloHwnds.Remove(hwnd); }
            }
        });
    }

    void ScanZaloPopupWindows()
    {
        if (_disposed || !_isChatPopupEnabled()) return;
        if (Interlocked.Exchange(ref _zaloScanInFlight, 1) != 0) return;
        try
        {
            var zaloPids = GetRunningZaloPids();
            if (zaloPids.Length == 0)
            {
                lock (_gate)
                {
                    _activeZaloPopups.Clear();
                    _loggedZaloStates.Clear();
                }
                return;
            }

            var pidSet = new HashSet<uint>(zaloPids);
            var windows = CollectZaloWindows(pidSet);
            var visibleSet = new HashSet<nint>(windows.Select(w => w.Hwnd));
            lock (_gate)
            {
                foreach (var stale in _activeZaloPopups.Keys.Where(h => !visibleSet.Contains(h)).ToList())
                    _activeZaloPopups.Remove(stale);
                foreach (var stale in _loggedZaloStates.Keys.Where(h => !visibleSet.Contains(h)).ToList())
                    _loggedZaloStates.Remove(stale);
            }

            if (windows.Count == 0) return;
            var (mainHwnd, mainAreaDip) = FindMainZaloWindow(windows);
            var nowTick = Environment.TickCount64;

            foreach (var w in windows)
            {
                var isMain = w.Hwnd == mainHwnd;
                var accepted = IsZaloPopupWindowProperties(
                    w.WidthDip, w.HeightDip, w.Style, w.ExStyle, w.ClassName,
                    w.IsVisible, w.IsCloaked, w.InBottomCorner, isMain, mainAreaDip);

                LogZaloCandidateIfChanged(w, accepted);
                if (!accepted) continue;

                lock (_gate)
                {
                    if (_pendingZaloHwnds.Contains(w.Hwnd)) continue;
                    if (_activeZaloPopups.TryGetValue(w.Hwnd, out var active) && nowTick - active.EvaluatedTick < 850)
                        continue;
                    _pendingZaloHwnds.Add(w.Hwnd);
                }

                _ = Task.Run(async () =>
                {
                    try { await EvaluateZaloPopupCandidateAsync(w.Hwnd, w.ExePath).ConfigureAwait(false); }
                    catch { }
                    finally { lock (_gate) { _pendingZaloHwnds.Remove(w.Hwnd); } }
                });
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _zaloScanInFlight, 0);
        }
    }

    async Task EvaluateZaloPopupCandidateAsync(nint hwnd, string exePath)
    {
        if (_disposed || !_isChatPopupEnabled()) return;
        if (!TryInspectZaloWindow(hwnd, 0, exePath, out var info)) return;

        var pidSet = new HashSet<uint>(GetRunningZaloPids());
        pidSet.Add(info.Pid);
        var windows = CollectZaloWindows(pidSet);
        var (mainHwnd, mainAreaDip) = FindMainZaloWindow(windows);
        var accepted = IsZaloPopupWindowProperties(
            info.WidthDip, info.HeightDip, info.Style, info.ExStyle, info.ClassName,
            info.IsVisible, info.IsCloaked, info.InBottomCorner, info.Hwnd == mainHwnd, mainAreaDip);

        LogZaloCandidateIfChanged(info, accepted);
        if (!accepted) return;

        var showAll = _isShowAllEnabled();
        var zaloRule = _getRules().FirstOrDefault(r => string.Equals(r.Id, "zalo", StringComparison.OrdinalIgnoreCase));
        var ruleEnabled = zaloRule?.Enabled ?? true;
        var passedFilter = ruleEnabled || showAll;
        var matchedLabel = ruleEnabled ? "zalo" : (showAll ? "all" : "none");
        if (!passedFilter)
        {
            LogDiagnostic("zalo", $"hwnd:0x{hwnd:X}", "Zalo.exe", "Zalo", matchedLabel, false);
            return;
        }

        var nowTick = Environment.TickCount64;
        if (nowTick - Volatile.Read(ref _lastZaloWpnTick) < ZaloDedupeMs)
        {
            if (IsDebugEnabled)
                Log.Info($"[ChatDebug] Source=zalo-win | Decision=REJECTED | Reason=zalo_wpn_dedupe | Hwnd=0x{hwnd:X}");
            return;
        }

        var (uiaLines, rawUiaLines) = await ReadZaloPopupTextsWithRawAsync(hwnd).ConfigureAwait(false);
        var privacy = _isPrivacyMode();
        var (senderName, body, signature) = FormatZaloPopupContent(uiaLines, info.WindowTitle, privacy);

        lock (_gate)
        {
            if (_activeZaloPopups.TryGetValue(hwnd, out var prev) && string.Equals(prev.Signature, signature, StringComparison.Ordinal))
            {
                _activeZaloPopups[hwnd] = (prev.Signature, nowTick);
                return;
            }
            _activeZaloPopups[hwnd] = (signature, nowTick);
        }

        if (signature != "\0" && !RememberContent("zalo", signature, "", ZaloDedupeMs))
        {
            if (IsDebugEnabled)
                Log.Info($"[ChatDebug] Source=zalo-win | Decision=REJECTED | Reason=duplicate_content | Hwnd=0x{hwnd:X} | RawLines=[{string.Join(", ", rawUiaLines.Select((t, i) => $"[{i}]=\"{t.Replace("\n", "\\n")}\""))}]");
            return;
        }

        if (_isSuppressZaloNativePopup())
            SuppressWindowTransparent(hwnd, BannerSuppressMs);
        if (ShouldSuppressWindowsBanner(_isSuppressWindowsBanner(), isChatNotification: ruleEnabled))
            TriggerWindowsBannerSuppression();

        LogDiagnostic("zalo", $"hwnd:0x{hwnd:X}", "Zalo.exe", "Zalo", matchedLabel, true);
        if (IsDebugEnabled)
        {
            var rawFmt = string.Join(", ", rawUiaLines.Select((t, i) => $"[{i}]=\"{t.Replace("\r", "").Replace("\n", "\\n")}\""));
            var filtFmt = string.Join(", ", uiaLines.Select((t, i) => $"[{i}]=\"{t.Replace("\r", "").Replace("\n", "\\n")}\""));
            Log.Info($"[ChatDebug] Source=zalo-win | Decision=ACCEPTED | Reason=matched:{matchedLabel} | Hwnd=0x{hwnd:X} | WindowTitle=\"{info.WindowTitle}\" | RawUiaLines=[{rawFmt}] | FilteredUiaLines=[{filtFmt}] | Title=\"{senderName}\" | Body=\"{body.Replace("\n", "\\n")}\"");
        }
        _bus.Post(new ChatNotificationEvent(
            $"zalo-win:{hwnd:X}:{nowTick}",
            "zalo",
            zaloRule?.DisplayName is { Length: > 0 } dn ? dn : "Zalo",
            zaloRule?.AccentHex is { Length: > 0 } hex ? hex : "#0068FF",
            senderName,
            body,
            null,
            null,
            DateTimeOffset.UtcNow,
            RawAppId: "com.vng.zalo",
            ExePath: string.IsNullOrWhiteSpace(exePath) ? null : exePath));
    }

    uint[] GetRunningZaloPids()
    {
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastZaloProcProbeTick) < 3000 && _cachedZaloPids.Length == 0)
            return _cachedZaloPids;

        if (_cachedZaloPids.Length > 0 && now - Volatile.Read(ref _lastZaloProcProbeTick) < 3000)
            return _cachedZaloPids;

        Volatile.Write(ref _lastZaloProcProbeTick, now);
        var list = new List<uint>();
        foreach (var p in Process.GetProcessesByName("Zalo"))
        {
            try { list.Add((uint)p.Id); }
            catch { }
            finally { p.Dispose(); }
        }
        return _cachedZaloPids = list.ToArray();
    }

    List<ZaloWindowInfo> CollectZaloWindows(HashSet<uint> pids)
    {
        var list = new List<ZaloWindowInfo>();
        if (pids.Count == 0) return list;
        foreach (var hwnd in ZaloNative.EnumTopLevelWindows())
        {
            ZaloNative.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || !pids.Contains(pid)) continue;
            if (!ZaloNative.IsWindowVisible(hwnd)) continue;
            IsZaloProcess(pid, out var exePath);
            if (TryInspectZaloWindow(hwnd, pid, exePath, out var info))
                list.Add(info);
        }
        return list;
    }

    static bool TryInspectZaloWindow(nint hwnd, uint knownPid, string exePath, out ZaloWindowInfo info)
    {
        info = null!;
        if (!ZaloNative.IsWindow(hwnd)) return false;
        var isVisible = ZaloNative.IsWindowVisible(hwnd);
        if (!isVisible) return false;
        var pid = knownPid;
        if (pid == 0) ZaloNative.GetWindowThreadProcessId(hwnd, out pid);
        if (!ZaloNative.GetWindowRect(hwnd, out var rect)) return false;
        var dpi = ZaloNative.GetWindowDpi(hwnd);
        var widthDip = (rect.Right - rect.Left) * 96.0 / dpi;
        var heightDip = (rect.Bottom - rect.Top) * 96.0 / dpi;
        var style = ZaloNative.GetWindowLongPtr(hwnd, ZaloNative.GWL_STYLE);
        var exStyle = ZaloNative.GetWindowLongPtr(hwnd, ZaloNative.GWL_EXSTYLE);
        var className = ZaloNative.GetClassName(hwnd);
        var isCloaked = ZaloNative.IsWindowCloaked(hwnd);
        var inCorner = ZaloNative.TryGetMonitorRect(hwnd, out var monRect) && IsInBottomCorner(rect, monRect);
        var title = ZaloNative.GetWindowTitle(hwnd);
        info = new ZaloWindowInfo(hwnd, pid, exePath, className, rect, widthDip, heightDip, style, exStyle, isVisible, isCloaked, inCorner, title);
        return true;
    }

    static (nint MainHwnd, double MainAreaDip) FindMainZaloWindow(IReadOnlyList<ZaloWindowInfo> windows)
    {
        nint bestHwnd = 0;
        double bestArea = 0;
        foreach (var w in windows)
        {
            if (!w.IsVisible || w.IsCloaked) continue;
            if (w.WidthDip <= 560 && w.HeightDip <= 220) continue;
            var area = w.WidthDip * w.HeightDip;
            if (area > bestArea)
            {
                bestArea = area;
                bestHwnd = w.Hwnd;
            }
        }
        return (bestHwnd, bestArea);
    }

    void LogZaloCandidateIfChanged(ZaloWindowInfo w, bool accepted)
    {
        var safeTitle = w.WindowTitle.Replace('"', '\'').ReplaceLineEndings(" ").Trim();
        var stateKey = $"{accepted}|{w.ClassName}|{w.Rect.Left},{w.Rect.Top},{w.Rect.Right},{w.Rect.Bottom}|{w.Style:X8}|{w.ExStyle:X8}|{safeTitle}";
        lock (_gate)
        {
            if (_loggedZaloStates.TryGetValue(w.Hwnd, out var prev) && string.Equals(prev, stateKey, StringComparison.Ordinal))
                return;
            if (_loggedZaloStates.Count > 64) _loggedZaloStates.Clear();
            _loggedZaloStates[w.Hwnd] = stateKey;
        }
        Log.Info($"[ChatListener] ZaloCandidate HWND=0x{w.Hwnd:X} Class={w.ClassName} Rect=({w.Rect.Left},{w.Rect.Top},{w.Rect.Right},{w.Rect.Bottom}) Style=0x{w.Style:X8} ExStyle=0x{w.ExStyle:X8} Accepted={(accepted ? "true" : "false")} Title=\"{safeTitle}\"");
    }

    static async Task<(IReadOnlyList<string> Filtered, IReadOnlyList<string> Raw)> ReadZaloPopupTextsWithRawAsync(nint hwnd)
    {
        try
        {
            var task = Task.Run<(IReadOnlyList<string>, IReadOnlyList<string>)>(() =>
            {
                try
                {
                    var root = AutomationElement.FromHandle(hwnd);
                    if (root is null) return ([], []);
                    var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
                    var nodes = root.FindAll(TreeScope.Descendants, cond);
                    if (nodes is null || nodes.Count == 0) return ([], []);
                    var rawLines = new List<string>(8);
                    var lines = new List<string>(6);
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < nodes.Count && rawLines.Count < 10; i++)
                    {
                        try
                        {
                            var el = nodes[i];
                            var txt = el.Current.Name?.Trim();
                            if (string.IsNullOrWhiteSpace(txt)) continue;
                            rawLines.Add(txt);
                            if (IsInsideButtonElement(el, root)) continue;
                            if (lines.Count < 6 && seen.Add(txt)) lines.Add(txt);
                        }
                        catch { }
                    }
                    return (lines, rawLines);
                }
                catch { return ([], []); }
            });
            return await task.WaitAsync(TimeSpan.FromMilliseconds(ZaloUiaTimeoutMs)).ConfigureAwait(false);
        }
        catch { return ([], []); }
    }

    static bool IsInsideButtonElement(AutomationElement el, AutomationElement root)
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            var cur = walker.GetParent(el);
            for (var depth = 0; depth < 3 && cur is not null; depth++)
            {
                if (Automation.Compare(cur, root)) return false;
                if (cur.Current.ControlType == ControlType.Button) return true;
                cur = walker.GetParent(cur);
            }
        }
        catch { }
        return false;
    }

    static bool IsZaloArtifactGlyphLine(string s)
    {
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) continue;
            if (ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF') continue;
            if (ch is >= '\uE000' and <= '\uF8FF') continue;
            return false;
        }
        return true;
    }

    internal static (string Sender, string Body, string Signature) FormatZaloPopupContent(
        IReadOnlyList<string>? uiaLines,
        string? windowTitle,
        bool privacyMode)
    {
        static bool IsGenericZaloLabel(string s) =>
            s.Equals("Zalo", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Zalo PC", StringComparison.OrdinalIgnoreCase)
            || s.Equals("ZaloDesktop", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Notification", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Thông báo", StringComparison.OrdinalIgnoreCase);

        var cleaned = new List<string>();
        if (uiaLines is not null)
        {
            foreach (var raw in uiaLines)
            {
                var t = raw?.Trim() ?? "";
                if (t.Length == 0 || IsGenericZaloLabel(t) || IsZaloArtifactGlyphLine(t)) continue;
                if (!cleaned.Contains(t, StringComparer.Ordinal)) cleaned.Add(t);
            }
        }

        // Zalo PC's Electron popup renders an icon-font close/action glyph whose UIA Text node reads as a trailing standalone "b".
        // Strip it only when there is already a sender + at least one real message line so a genuine 1-char message is never lost.
        while (cleaned.Count >= 3 && string.Equals(cleaned[^1], "b", StringComparison.Ordinal))
            cleaned.RemoveAt(cleaned.Count - 1);

        if (cleaned.Count == 0 && !string.IsNullOrWhiteSpace(windowTitle))
        {
            var wt = windowTitle.Trim();
            if (!IsGenericZaloLabel(wt)) cleaned.Add(wt);
        }

        var rawSender = cleaned.Count > 0 ? cleaned[0] : "";
        var rawBody = cleaned.Count > 1 ? string.Join("\n", cleaned.Skip(1)) : "";
        var signature = $"{rawSender}\0{rawBody}";

        if (privacyMode)
            return ("Zalo", "Có tin nhắn mới", signature);
        if (rawSender.Length > 0)
            return (rawSender, rawBody, signature);
        return ("Tin nhắn mới từ Zalo", "", signature);
    }

    internal static bool IsInBottomCorner(ZaloNative.RECT rect, ZaloNative.RECT monitorRect)
    {
        var monW = monitorRect.Right - monitorRect.Left;
        var monH = monitorRect.Bottom - monitorRect.Top;
        if (monW <= 0 || monH <= 0) return false;
        if (rect.Right <= monitorRect.Left || rect.Left >= monitorRect.Right
            || rect.Bottom <= monitorRect.Top || rect.Top >= monitorRect.Bottom)
            return false;

        var inBottomHalf = rect.Top >= monitorRect.Top + monH * 0.45 && rect.Bottom > monitorRect.Top + monH * 0.55;
        if (!inBottomHalf) return false;

        return rect.Right >= monitorRect.Left + monW * 0.60
            || rect.Left <= monitorRect.Left + monW * 0.40;
    }

    internal static bool IsZaloPopupWindowProperties(
        double widthDip,
        double heightDip,
        nint style,
        nint exStyle,
        string? className,
        bool isVisible = true,
        bool isCloaked = false,
        bool inBottomCorner = true,
        bool isMainWindow = false,
        double mainAreaDip = 0)
    {
        _ = exStyle; // Electron popups may omit WS_EX_NOACTIVATE / WS_EX_TOOLWINDOW
        if (!isVisible || isCloaked || isMainWindow) return false;
        if (widthDip is < 220 or > 560 || heightDip is < 55 or > 220) return false;
        if (!inBottomCorner) return false;
        if (mainAreaDip > 0 && (widthDip * heightDip) >= mainAreaDip * 0.65) return false;

        if (!string.IsNullOrEmpty(className))
        {
            if (className.Equals("#32768", StringComparison.OrdinalIgnoreCase)
                || className.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase)
                || className.Equals("SysShadow", StringComparison.OrdinalIgnoreCase)
                || className.Equals("IME", StringComparison.OrdinalIgnoreCase)
                || className.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase)
                || className.Equals("TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        const long disallowStyle = ZaloNative.WS_CHILD | ZaloNative.WS_MINIMIZE | ZaloNative.WS_MAXIMIZE;
        return (style & disallowStyle) == 0;
    }

    internal static (string Sender, string Body) ParseZaloWindowTitle(string? rawTitle)
    {
        var (sender, body, _) = FormatZaloPopupContent(null, rawTitle, privacyMode: false);
        return (sender, body.Length > 0 ? body : "Có tin nhắn mới");
    }

    string GetProcessExePathCached(uint pid)
    {
        var now = Environment.TickCount64;
        lock (_zaloPidCache)
        {
            if (_zaloPidCache.TryGetValue(pid, out var cached) && now - cached.CheckedTick < 30_000)
                return cached.ExePath;
        }

        var exePath = ZaloNative.GetProcessExePath(pid);
        var exeName = exePath.Length > 0 ? Path.GetFileNameWithoutExtension(exePath) : "";
        var isZalo = exeName.Equals("Zalo", StringComparison.OrdinalIgnoreCase);

        lock (_zaloPidCache)
        {
            if (_zaloPidCache.Count > 128) _zaloPidCache.Clear();
            _zaloPidCache[pid] = (isZalo, exePath, now);
        }
        return exePath;
    }

    bool IsZaloProcess(uint pid, out string exePath)
    {
        exePath = GetProcessExePathCached(pid);
        var exeName = exePath.Length > 0 ? Path.GetFileNameWithoutExtension(exePath) : "";
        return exeName.Equals("Zalo", StringComparison.OrdinalIgnoreCase);
    }

    static string? NormalizeLocalIcon(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var s = spec.Trim();
        if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            s = Uri.UnescapeDataString(s[8..]).Replace('/', '\\');
        return s.Length > 3 && s[1] == ':' && File.Exists(s) ? s : null;
    }

    static BitmapImage? DecodeBytes(byte[] bytes)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 48;
            bi.StreamSource = new MemoryStream(bytes);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    bool RememberId(string id)
    {
        lock (_gate)
        {
            if (!_seenIds.Add(id)) return false;
            _seenOrder.Enqueue(id);
            while (_seenOrder.Count > 512) _seenIds.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    bool RememberContent(string appId, string sender, string body, int windowMs = 8000)
    {
        var now = Environment.TickCount64;
        var key = $"{appId}\0{sender}\0{body}";
        lock (_gate)
        {
            if (_recentContent.Count > 64)
            {
                foreach (var k in _recentContent.Where(kv => now - kv.Value > 10_000).Select(kv => kv.Key).ToList())
                    _recentContent.Remove(k);
            }
            if (_recentContent.TryGetValue(key, out var prev) && now - prev < windowMs) return false;
            _recentContent[key] = now;
            return true;
        }
    }

    void LogReadFailure(string message, Exception? ex = null)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastReadWarnTick) < 30_000) return;
        Interlocked.Exchange(ref _lastReadWarnTick, now);
        Log.Warn(message, ex);
    }

    // ---------- Read-only snapshot (db + wal + shm) + winsqlite3.dll P/Invoke ----------

    sealed record WpnRow(long Order, long Id, long ArrivalTime, string PrimaryId, string ParentId, string DisplayName, string IconUri, string Type, string PayloadType, string Tag, string Group, string Payload);

    bool TryReadBaseline(out long maxId, out long maxArrivalTime)
    {
        var (ok, value) = TryWithReadOnlyCopy(db =>
        {
            const string sql = "SELECT IFNULL(MAX(Id), 0), IFNULL(MAX(ArrivalTime), 0) FROM Notification;";
            if (WinSqlite.Prepare(db, sql, out var stmt) != 0) return (false, (0L, 0L));
            try
            {
                return WinSqlite.Step(stmt) == WinSqlite.SQLITE_ROW
                    ? (true, (WinSqlite.ColInt64(stmt, 0), WinSqlite.ColInt64(stmt, 1)))
                    : (false, (0L, 0L));
            }
            finally { WinSqlite.Finalize(stmt); }
        });
        maxId = value.Item1;
        maxArrivalTime = value.Item2;
        return ok;
    }

    (bool Ok, List<WpnRow> Rows) QueryNewWpnRows(long afterId, long afterArrivalTime)
    {
        return TryWithReadOnlyCopy(db =>
        {
            var result = new List<WpnRow>();
            const string sql =
                "SELECT n.[Order], n.Id, n.ArrivalTime, IFNULL(h.PrimaryId, ''), IFNULL(h.ParentId, ''), " +
                "IFNULL((SELECT a.AssetValue FROM HandlerAssets a WHERE a.HandlerId = n.HandlerId AND a.AssetKey = 'DisplayName' LIMIT 1), ''), " +
                "IFNULL((SELECT a.AssetValue FROM HandlerAssets a WHERE a.HandlerId = n.HandlerId AND a.AssetKey = 'IconUri' LIMIT 1), ''), " +
                "IFNULL(n.Type, ''), IFNULL(n.PayloadType, ''), IFNULL(n.Tag, ''), IFNULL(n.[Group], ''), " +
                "n.Payload " +
                "FROM Notification n " +
                "LEFT JOIN NotificationHandler h ON h.RecordId = n.HandlerId " +
                "WHERE (n.Id > ?1 OR n.ArrivalTime > ?2) AND LOWER(n.Type) LIKE 'toast%' AND LOWER(n.PayloadType) = 'xml' " +
                "ORDER BY n.ArrivalTime ASC, n.Id ASC LIMIT 64;";

            if (WinSqlite.Prepare(db, sql, out var stmt) != 0) return (false, result);
            try
            {
                WinSqlite.BindInt64(stmt, 1, afterId);
                WinSqlite.BindInt64(stmt, 2, afterArrivalTime);
                while (WinSqlite.Step(stmt) == WinSqlite.SQLITE_ROW)
                {
                    result.Add(new WpnRow(
                        WinSqlite.ColInt64(stmt, 0),
                        WinSqlite.ColInt64(stmt, 1),
                        WinSqlite.ColInt64(stmt, 2),
                        WinSqlite.ColText(stmt, 3),
                        WinSqlite.ColText(stmt, 4),
                        WinSqlite.ColText(stmt, 5),
                        WinSqlite.ColText(stmt, 6),
                        WinSqlite.ColText(stmt, 7),
                        WinSqlite.ColText(stmt, 8),
                        WinSqlite.ColText(stmt, 9),
                        WinSqlite.ColText(stmt, 10),
                        WinSqlite.ColBlobUtf8(stmt, 11)));
                }
                return (true, result);
            }
            finally { WinSqlite.Finalize(stmt); }
        });
    }

    (bool Ok, T Value) TryWithReadOnlyCopy<T>(Func<nint, (bool Ok, T Value)> query)
    {
        Directory.CreateDirectory(_tempCopyDir);
        var copyDb = Path.Combine(_tempCopyDir, "wpndatabase.db");
        var copyWal = Path.Combine(_tempCopyDir, "wpndatabase.db-wal");
        var copyShm = Path.Combine(_tempCopyDir, "wpndatabase.db-shm");
        try
        {
            CopyShared(Path.Combine(_wpnDir, "wpndatabase.db"), copyDb);
            var hasWal = CopySharedIfExists(Path.Combine(_wpnDir, "wpndatabase.db-wal"), copyWal);
            _ = CopySharedIfExists(Path.Combine(_wpnDir, "wpndatabase.db-shm"), copyShm);

            var rc = WinSqlite.OpenReadOnly(copyDb, out var db);
            if ((rc != 0 || db == 0) && hasWal)
            {
                if (db != 0) WinSqlite.Close(db);
                rc = WinSqlite.OpenReadWriteQueryOnly(copyDb, out db);
            }
            if (rc != 0 || db == 0)
            {
                if (db != 0) WinSqlite.Close(db);
                return (false, default!);
            }

            try { return query(db); }
            finally { WinSqlite.Close(db); }
        }
        finally
        {
            TryDelete(copyDb);
            TryDelete(copyWal);
            TryDelete(copyShm);
        }
    }

    static bool CopySharedIfExists(string src, string dst)
    {
        try
        {
            if (File.Exists(src))
            {
                CopyShared(src, dst);
                return true;
            }
        }
        catch (FileNotFoundException) { }
        TryDelete(dst);
        return false;
    }

    static void CopyShared(string src, string dst)
    {
        using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    public void Dispose()
    {
        _disposed = true;
        Volatile.Write(ref _armBannerSuppressUntilTick, 0);
        RestoreAllSuppressedBanners();

        if (_winrt is not null)
        {
            try { _winrt.NotificationChanged -= OnWinRtNotificationChanged; } catch { }
            _winrt = null;
        }
        if (_zaloShowHook != 0 || _zaloLocHook != 0 || _zaloUncloakHook != 0)
        {
            if (_uiDispatcher is not null && !_uiDispatcher.CheckAccess() && !_uiDispatcher.HasShutdownStarted)
            {
                try { _uiDispatcher.BeginInvoke(UninstallZaloHookUi); }
                catch { UninstallZaloHookUi(); }
            }
            else
            {
                UninstallZaloHookUi();
            }
        }
        _zaloScanTimer?.Dispose();
        _zaloScanTimer = null;
        _watcher?.Dispose();
        _watcher = null;
        _debounce?.Dispose();
        _debounce = null;
        _pollTimer?.Dispose();
        _pollTimer = null;
        _bannerRestoreTimer?.Dispose();
        _bannerRestoreTimer = null;
        _bannerProbeTimer?.Dispose();
        _bannerProbeTimer = null;
        try { if (Directory.Exists(_tempCopyDir)) Directory.Delete(_tempCopyDir, true); } catch { }
    }

    internal static class ZaloNative
    {
        public const uint EVENT_OBJECT_SHOW = 0x8002;
        public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        public const uint MONITOR_DEFAULTTONEAREST = 2;
        public const int DWMWA_CLOAKED = 14;
        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        public const long WS_MAXIMIZE = 0x01000000;
        public const long WS_MINIMIZE = 0x20000000;
        public const long WS_CHILD = 0x40000000;
        public const long WS_THICKFRAME = 0x00040000;
        public const long WS_MINIMIZEBOX = 0x00020000;
        public const long WS_MAXIMIZEBOX = 0x00010000;
        public const long WS_EX_TOPMOST = 0x00000008;
        public const long WS_EX_TOOLWINDOW = 0x00000080;
        public const long WS_EX_LAYERED = 0x00080000;
        public const long WS_EX_NOACTIVATE = 0x08000000;
        public const uint LWA_ALPHA = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

        delegate bool EnumWindowsProc(nint hwnd, nint lParam);

        [DllImport("user32.dll")]
        public static extern unsafe nint SetWinEventHook(
            uint eventMin, uint eventMax, nint hmodWinEventProc,
            delegate* unmanaged<nint, uint, nint, int, int, uint, uint, void> pfnWinEventProc,
            uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(nint hWinEventHook);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
        [DllImport("user32.dll")] public static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hwnd);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out RECT rect);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern nint SetWindowLongPtr(nint hwnd, int index, nint newLong);
        [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
        [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
        [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(nint hProc, uint flags, StringBuilder path, ref int size);

        public static List<nint> EnumTopLevelWindows()
        {
            var result = new List<nint>();
            EnumWindows((h, _) => { result.Add(h); return true; }, 0);
            return result;
        }

        public static bool IsWindowCloaked(nint hwnd)
        {
            try
            {
                return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
            }
            catch { return false; }
        }

        public static bool TryGetMonitorRect(nint hwnd, out RECT monitorRect)
        {
            monitorRect = default;
            var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon == 0) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(hMon, ref mi)) return false;
            monitorRect = mi.rcMonitor;
            return true;
        }

        public static uint GetWindowDpi(nint hwnd)
        {
            try
            {
                var d = GetDpiForWindow(hwnd);
                return d >= 96 ? d : 96;
            }
            catch { return 96; }
        }

        public static string GetWindowTitle(nint hwnd)
        {
            var sb = new StringBuilder(256);
            var n = GetWindowTextW(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : "";
        }

        public static string GetClassName(nint hwnd)
        {
            var sb = new StringBuilder(128);
            var n = GetClassNameW(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : "";
        }

        public static string GetProcessExePath(uint pid)
        {
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == 0) return "";
            try
            {
                var sb = new StringBuilder(512);
                var len = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref len) && len > 0 ? sb.ToString() : "";
            }
            finally { CloseHandle(h); }
        }
    }

    internal static class WinSqlite
    {
        public const int SQLITE_ROW = 100;
        const int SQLITE_OPEN_READONLY = 1;
        const int SQLITE_OPEN_READWRITE = 2;
        const int SQLITE_OPEN_CREATE = 4;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out nint ppDb, int flags, nint zVfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(nint db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string zSql, int nByte, out nint ppStmt, nint pzTail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_bind_int64(nint stmt, int idx, long val);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_step(nint stmt);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(nint stmt);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern nint sqlite3_column_text(nint stmt, int iCol);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern nint sqlite3_column_blob(nint stmt, int iCol);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_column_bytes(nint stmt, int iCol);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern long sqlite3_column_int64(nint stmt, int iCol);

        public static int OpenReadOnly(string path, out nint db) => sqlite3_open_v2(path, out db, SQLITE_OPEN_READONLY, 0);

        public static int OpenReadWriteQueryOnly(string path, out nint db)
        {
            var rc = sqlite3_open_v2(path, out db, SQLITE_OPEN_READWRITE, 0);
            if (rc == 0 && db != 0 && Prepare(db, "PRAGMA query_only = ON;", out var stmt) == 0)
            {
                try { _ = Step(stmt); }
                finally { Finalize(stmt); }
            }
            return rc;
        }

        public static int OpenReadWriteRaw(string path, out nint db) => sqlite3_open_v2(path, out db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, 0);
        public static void Close(nint db) { if (db != 0) _ = sqlite3_close(db); }
        public static int Prepare(nint db, string sql, out nint stmt) => sqlite3_prepare_v2(db, sql, -1, out stmt, 0);
        public static void BindInt64(nint stmt, int idx, long val) => _ = sqlite3_bind_int64(stmt, idx, val);
        public static int Step(nint stmt) => sqlite3_step(stmt);
        public static void Finalize(nint stmt) { if (stmt != 0) _ = sqlite3_finalize(stmt); }
        public static long ColInt64(nint stmt, int col) => sqlite3_column_int64(stmt, col);

        public static string ColText(nint stmt, int col)
        {
            var p = sqlite3_column_text(stmt, col);
            if (p == 0) return "";
            var n = sqlite3_column_bytes(stmt, col);
            return n <= 0 ? "" : Marshal.PtrToStringUTF8(p, n) ?? "";
        }

        public static string ColBlobUtf8(nint stmt, int col)
        {
            var p = sqlite3_column_blob(stmt, col);
            if (p == 0) return "";
            var n = sqlite3_column_bytes(stmt, col);
            if (n <= 0) return "";
            var bytes = new byte[n];
            Marshal.Copy(p, bytes, 0, n);
            return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
        }
    }
}
