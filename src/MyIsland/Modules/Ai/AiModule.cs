using System.Diagnostics;
using System.Net.Http;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Ai;

/// <summary>
/// AI apps (detect, icons, Alt+1..6 launch) and AI usage (per-provider readings).
/// Idle cost while collapsed: one 10 minute one-shot timer. All I/O runs on the thread pool or a short-lived STA thread and is posted back through the bus.
/// </summary>
public sealed partial class AiModule : INotchModule, ICadenceAware
{
    sealed record AppsScanned(List<DetectedApp> Apps);
    sealed record ProviderResult(string Id, UsageResult Result);
    sealed record RefreshDone(DateTime At);
    sealed record IconLoaded(string Id, ImageSource? Icon);
    sealed record AntigravityChecked(AntigravityStatusInfo Info, AntigravityQuotaSnapshot? Quota);

    ModuleContext _ctx = null!;
    AiSettings _s = null!;
    readonly AiState St = new();
    IUsageProvider[] _providers = [];
    readonly AntigravityQuotaProvider _antigravityQuota = new();
    readonly Dictionary<string, AiProviderItem> _items = new();
    readonly Dictionary<string, UsageResult> _results = new();
    string _claudeId = "claude";
    readonly Shell.Shortcut[] _keys = new Shell.Shortcut[AiSettings.SlotCount];
    bool _applying;
    Timer? _startTimer, _usageTimer, _antigravityTimer;
    bool _refreshing, _refreshAgain, _scanning, _antigravityRefreshing;
    DateTime _lastAntigravityFetchUtc;
    AntigravityQuotaSnapshot? _lastAntigravitySnapshot;
    AntigravityStatusInfo _lastAntigravityInfo = new(false, false, false, 0);

    /// <summary>Raised (UI thread) when apps, slots or conflicts change, so an open settings section can rebuild.</summary>
    internal event Action? Changed;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _s = ctx.Settings.Get<AiSettings>("ai");
        _s.Normalize();
        _consumerIdentity = new Core.Consumers.ConsumerIdentity(ctx.Settings);
        ctx.Consumers.Register("usage", CaptureUsage);

        St.RefreshCommand = new RelayCommand(RefreshUsage);
        St.LaunchCommand = new RelayCommand<AiAppItem>(Launch);
        St.RescanCommand = new RelayCommand(Rescan);
        St.OpenSettingsCommand = new RelayCommand(() => ctx.Shell.OpenSettings("ai"));

        // Every Claude account is fetched, but they share one row: the dropdown picks which reading it shows.
        var claude = ClaudeCodeProvider.Discover(ctx.Settings.ReadOnly);
        _providers = [.. claude, new CodexProvider()];
        List<AiAccount> accounts = [.. claude.Select(p => new AiAccount(p.Id, _s.AccountNames.GetValueOrDefault(p.Id) ?? p.Account, p.Dir))];
        var shown = accounts.FirstOrDefault(a => a.Id == _s.ClaudeAccount) ?? accounts[0];
        _claudeId = shown.Id;
        foreach (var p in _providers) _items.TryAdd(Group(p), new AiProviderItem(Group(p), p.Name));
        _items["claude"] = new AiProviderItem("claude", claude[0].Name) { Accounts = accounts, Account = shown, AccountChanged = ShowClaudeAccount };
        St.ClaudeProviderItem = _items["claude"];
        St.CodexProviderItem = _items.GetValueOrDefault("codex");
        ApplyProviderSelection();
        UpdateAppFlags();
        St.AppsEmptyText = Loc.T("ai.looking_apps");
        Loc.LanguageChanged += OnLanguageChanged;

        ctx.Cards.Register(new CardDescriptor("ai-usage", "AI usage", 40, () => new AiUsageCard(ctx.Shell) { DataContext = St }, DefaultVisible: false));
        ctx.Cards.Register(new CardDescriptor("ai-apps", "AI apps", 70, () => new AiAppsCard { DataContext = St }, DefaultVisible: false));
        ctx.Tabs.Register(new TabDescriptor("ai", "AI", Glyphs.Robot, 30, () => new AiTab(ctx.Shell) { DataContext = St }));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor("ai", "AI", Glyphs.Robot, 40, () => AiSettingsSection.Create(this, _ctx)));

        // One shortcut per slot, off until the slot holds an app: an empty slot leaves its key to other apps.
        for (var i = 0; i < AiSettings.SlotCount; i++)
        {
            var slot = i + 1;
            _keys[i] = ctx.Shortcuts.Add($"ai.slot{slot}", $"Launch AI app {slot}", "The app in that slot (Settings, AI).", $"Alt+{slot}", () => LaunchSlot(slot), 30 + i, enabled: false);
        }
        ctx.Shortcuts.Changed += ApplySlots;

        ctx.Search.Register(new SearchSource("ai-apps", "AI apps", Glyphs.Apps, 60, q => St.Apps
            .Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(a => new SearchHit(a.Name, "opens the app", () => Launch(a)))));

        ctx.Bus.Subscribe<AppsScanned>(OnScanned);
        ctx.Bus.Subscribe<ProviderResult>(OnProviderResult);
        ctx.Bus.Subscribe<RefreshDone>(OnRefreshDone);
        ctx.Bus.Subscribe<IconLoaded>(e => St.Apps.FirstOrDefault(a => a.Id == e.Id)?.Icon = e.Icon);
        ctx.Bus.Subscribe<AntigravityChecked>(e => ApplyAntigravityState(e.Info, e.Quota));

        // Both start after the shell is up and idle; nothing runs on a steady cadence except the usage timers.
        _startTimer = new Timer(_ => ctx.Bus.Run(Rescan), null, 1500, Timeout.Infinite);
        if (ctx.Settings.ReadOnly) { DemoUsage(); return; } // snapshot run: sample readings, no credentials, no requests
        _usageTimer = new Timer(_ => ctx.Bus.Run(RefreshUsage), null, 4000, Timeout.Infinite);
        _antigravityTimer = new Timer(_ => ctx.Bus.Run(RefreshAntigravityQuota), null, 2200, Timeout.Infinite);
    }

    void DemoUsage()
    {
        var now = DateTime.Now;
        var nowUtc = DateTime.UtcNow;
        OnProviderResult(new(_claudeId, UsageResult.Ok([new("5-hour", 42, now.AddHours(2.4)), new("Weekly", 18, now.AddDays(3.2))], "Max", now)));
        OnProviderResult(new("codex", UsageResult.Ok([new("5-hour", 12, now.AddHours(4.1)), new("Weekly", 31, now.AddDays(5.5))], "Plus", now)));
        var demoQuota = new AntigravityQuotaSnapshot(
            nowUtc,
            "Pro",
            new AntigravityPromptCredits(450, 500, 10, 90),
            [
                new AntigravityModelQuota("Gemini 4 Hydrogen (High)", "MODEL_PLACEHOLDER_M525", 0.32, 68, 32, nowUtc.AddMinutes(38), false),
                new AntigravityModelQuota("Gemini 3.8 Flash (High)", "MODEL_PLACEHOLDER_M318", 0.76, 24, 76, nowUtc.AddMinutes(38), false),
                new AntigravityModelQuota("Claude Sonnet 4.6 (Thinking)", "MODEL_PLACEHOLDER_M35", 0.0, 100, 0, nowUtc.AddDays(2), true),
                new AntigravityModelQuota("GPT-OSS 120B (Medium)", "MODEL_OPENAI_GPT_OSS_120B_MEDIUM", 0.85, 15, 85, nowUtc.AddDays(2), false),
            ]);
        ApplyAntigravityState(new(Installed: true, Running: true, HooksConnected: true, ActiveSessions: 1), demoQuota);
        OnRefreshDone(new(now));
    }

    void RefreshAntigravityQuota()
    {
        if (_ctx.Settings.ReadOnly) return;
        if (_antigravityRefreshing) return;
        _antigravityRefreshing = true;
        _antigravityTimer?.Change(Timeout.Infinite, Timeout.Infinite);

        var cachedFallback = _lastAntigravitySnapshot ?? AntigravityQuotaProvider.LoadCache();
        if (_lastAntigravitySnapshot is null && cachedFallback is not null)
            _lastAntigravitySnapshot = cachedFallback;

        Task.Run(async () =>
        {
            AntigravityStatusInfo info;
            try { info = AntigravityLocalStatus.Read(); }
            catch { info = new AntigravityStatusInfo(false, false, false, 0); }

            AntigravityQuotaSnapshot? live = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                live = await _antigravityQuota.FetchAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Warn("Checking Antigravity quota failed", ex); }

            _ctx.Bus.Run(() =>
            {
                _antigravityRefreshing = false;
                _lastAntigravityFetchUtc = DateTime.UtcNow;
                if (live is not null) _lastAntigravitySnapshot = live;
                var shown = live ?? (_lastAntigravitySnapshot is { } s ? s with { IsFromCache = true } : null);
                ApplyAntigravityState(info, shown);
                ArmAntigravityTimer();
            });
        });
    }

    void ArmAntigravityTimer()
    {
        if (_antigravityTimer is null || _antigravityRefreshing || _ctx.Settings.ReadOnly) return;
        var seconds = Math.Max(30, _s.AntigravityRefreshSeconds);
        _antigravityTimer.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
    }

    void ApplyAntigravityState(AntigravityStatusInfo info, AntigravityQuotaSnapshot? quota)
    {
        _lastAntigravityInfo = info;
        if (quota is not null) _lastAntigravitySnapshot = quota;
        var prevLabels = St.AntigravityModels.Select(x => x.FullLabel).ToList();

        St.HasAntigravityStatus = info.Installed || info.Running || info.HooksConnected || quota is not null;
        St.AntigravityRunning = info.Running;
        St.AntigravityBadgeText = info.Running
            ? Loc.T("ai.badge.running")
            : quota is { IsFromCache: true }
                ? Loc.T("ai.badge.cache")
                : info.HooksConnected ? Loc.T("ai.badge.connected") : Loc.T("ai.badge.waiting");

        var plan = quota?.PlanName ?? "";
        var badgeTip = new List<string>
        {
            info.Running
                ? Loc.T("ai.badge.running")
                : quota is { IsFromCache: true }
                    ? Loc.T("ai.badge.cache")
                    : info.Installed
                        ? Loc.T("ai.badge.connected")
                        : Loc.T("ai.badge.waiting")
        };
        if (plan.Length > 0) badgeTip.Add($"Plan: {plan}");
        if (quota?.PromptCredits is { } cr)
            badgeTip.Add($"Credits: {(int)Math.Round(cr.Available):N0} / {(int)Math.Round(cr.Monthly):N0} ({Loc.F("ai.left", (int)Math.Round(cr.RemainingPercent))})");
        badgeTip.Add($"Hook: {(info.HooksConnected ? Loc.T("ai.badge.connected") : Loc.T("ai.badge.waiting"))}");
        St.AntigravityBadgeTooltip = string.Join("\n", badgeTip);

        if (quota is not null && (quota.Models.Count > 0 || quota.PromptCredits is not null))
        {
            St.HasAntigravityQuota = true;
            St.NoAntigravityQuota = false;
            St.AntigravityIsCached = quota.IsFromCache;
            St.AntigravityPlan = plan;
            St.HasAntigravityPlan = plan.Length > 0;
            St.AntigravityUpdatedText = Loc.F("ai.updated_at", AiFormat.When(quota.TimestampUtc.ToLocalTime()));

            St.AntigravityModels.Clear();
            foreach (var m in quota.Models.Where(x => x.UsedPercent.HasValue && !x.IsDisabled))
            {
                var item = new AiWindowItem();
                item.Set(new UsageWindow(AntigravityQuotaSnapshot.FormatShortLabel(m.Label), m.UsedPercent!.Value, m.ResetTimeUtc?.ToLocalTime(), m.ModelId), m.Label);
                St.AntigravityModels.Add(item);
            }

            St.AntigravityWindows.Clear();
            var (line1, line2) = quota.PickDisplayPair(_s.AntigravityLine1, _s.AntigravityLine2, DateTime.UtcNow);
            void AddDisplayLine(AntigravityModelQuota? m)
            {
                if (m is not { UsedPercent: { } used }) return;
                var wItem = new AiWindowItem();
                wItem.Set(new UsageWindow(AntigravityQuotaSnapshot.FormatShortLabel(m.Label), used, m.ResetTimeUtc?.ToLocalTime(), m.ModelId), m.Label);
                St.AntigravityWindows.Add(wItem);
            }
            AddDisplayLine(line1);
            AddDisplayLine(line2);

            if (St.AntigravityWindows.Count == 0 && quota.PromptCredits is { } pc)
            {
                var pcItem = new AiWindowItem();
                pcItem.Set(new UsageWindow("Prompt credits", pc.UsedPercent, null, "prompt_credits"));
                pcItem.ResetText = $"{(int)Math.Round(pc.Available):N0} / {(int)Math.Round(pc.Monthly):N0}";
                pcItem.ResetTip = pcItem.ResetText;
                St.AntigravityWindows.Add(pcItem);
            }

            var tipLines = new List<string>(badgeTip);
            foreach (var w in St.AntigravityModels)
            {
                var reset = w.ResetText.Length > 0 ? $" · {w.ResetText}" : "";
                tipLines.Add($"• {w.FullLabel}: {w.UsedText} used ({w.LeftText}){reset}");
            }
            St.AntigravityTooltip = string.Join("\n", tipLines);
        }
        else
        {
            St.HasAntigravityQuota = false;
            St.NoAntigravityQuota = true;
            St.AntigravityIsCached = false;
            St.AntigravityPlan = "";
            St.HasAntigravityPlan = false;
            St.AntigravityUpdatedText = "";
            St.AntigravityModels.Clear();
            St.AntigravityWindows.Clear();
            St.AntigravityWaitTitle = info.Running ? Loc.T("ai.wait_detecting") : Loc.T("ai.wait_no_data");
            St.AntigravityWaitDetail = info.Running
                ? Loc.T("ai.wait_detecting_detail")
                : Loc.T("ai.wait_no_data_detail");
            St.AntigravityTooltip = St.AntigravityWaitDetail;
        }

        if (!prevLabels.SequenceEqual(St.AntigravityModels.Select(x => x.FullLabel)))
            Changed?.Invoke();
    }

    /// <summary>Panel opened: relative "resets in" texts and local Antigravity status are refreshed.</summary>
    public void SetCadence(Cadence cadence)
    {
        if (cadence != Cadence.Fast) return;
        foreach (var i in _items.Values) i.RefreshTexts();
        foreach (var w in St.AntigravityModels) w.RefreshReset();
        foreach (var w in St.AntigravityWindows) w.RefreshReset();
        if (!_ctx.Settings.ReadOnly && DateTime.UtcNow - _lastAntigravityFetchUtc >= TimeSpan.FromSeconds(30))
            RefreshAntigravityQuota();
    }

    // ---------- settings API (UI thread) ----------

    /// <summary>One entry per usage row: Claude accounts share the "claude" toggle.</summary>
    internal IReadOnlyList<IUsageProvider> Providers => [.. _providers.Where(p => p.Id == Group(p))];
    internal bool IsProviderEnabled(string id) => _s.IsEnabled(id);
    internal IReadOnlyList<AiAccount> ClaudeAccounts => _items["claude"].Accounts;

    /// <summary>An empty name goes back to the folder's own name.</summary>
    internal void RenameAccount(AiAccount a, string name)
    {
        name = name.Trim();
        if (name.Length == 0) { _s.AccountNames.Remove(a.Id); name = _providers.OfType<ClaudeCodeProvider>().First(p => p.Id == a.Id).Account; }
        else _s.AccountNames[a.Id] = name;
        if (a.Name == name) return;
        a.Name = name;
        Save();
    }
    internal IReadOnlyList<CustomApp> CustomApps => _s.Custom;
    internal IReadOnlyList<string> Slots => _s.Slots;
    internal AiState State => St;

    internal int RefreshMinutes
    {
        get => _s.RefreshMinutes;
        set { _s.RefreshMinutes = value; Save(); ArmUsageTimer(); }
    }

    internal int AntigravityRefreshSeconds
    {
        get => _s.AntigravityRefreshSeconds;
        set { _s.AntigravityRefreshSeconds = Math.Max(30, value); Save(); ArmAntigravityTimer(); }
    }

    internal string AntigravityLine1
    {
        get => _s.AntigravityLine1;
        set
        {
            var v = value ?? "";
            if (_s.AntigravityLine1 == v) return;
            _s.AntigravityLine1 = v;
            Save();
            if (_lastAntigravitySnapshot is not null) ApplyAntigravityState(_lastAntigravityInfo, _lastAntigravitySnapshot);
        }
    }

    internal string AntigravityLine2
    {
        get => _s.AntigravityLine2;
        set
        {
            var v = value ?? "";
            if (_s.AntigravityLine2 == v) return;
            _s.AntigravityLine2 = v;
            Save();
            if (_lastAntigravitySnapshot is not null) ApplyAntigravityState(_lastAntigravityInfo, _lastAntigravitySnapshot);
        }
    }

    internal IReadOnlyList<string> AntigravityModelChoices
    {
        get
        {
            if (St.AntigravityModels.Count > 0)
                return [.. St.AntigravityModels.Select(x => x.FullLabel)];
            var snap = _lastAntigravitySnapshot ?? (_ctx.Settings.ReadOnly ? null : AntigravityQuotaProvider.LoadCache());
            if (snap is null) return [];
            var active = snap.Models.Where(m => m.UsedPercent.HasValue && !m.IsDisabled).Select(m => m.Label).ToList();
            return active.Count > 0 ? active : [.. snap.Models.Where(m => m.UsedPercent.HasValue).Select(m => m.Label)];
        }
    }

    internal void SetProviderEnabled(string id, bool on)
    {
        _s.Providers[id] = on;
        Save();
        ApplyProviderSelection();
        if (on) RefreshUsage(); else ArmUsageTimer();
    }

    internal void SetSlot(int index, string appId)
    {
        for (var j = 0; j < _s.Slots.Count; j++) if (appId.Length > 0 && _s.Slots[j] == appId) _s.Slots[j] = "";
        _s.Slots[index] = appId;
        if (appId.Length > 0 && !_s.AutoPlaced.Contains(appId)) _s.AutoPlaced.Add(appId);
        Save();
        ApplySlots();
    }

    internal void AddCustom(string path)
    {
        var c = new CustomApp { Id = "custom:" + Guid.NewGuid().ToString("N")[..8], Name = Path.GetFileNameWithoutExtension(path), Path = path };
        _s.Custom.Add(c);
        var item = new AiAppItem(c.Id, c.Name, c.Path, true);
        St.Apps.Add(item);
        UpdateAppFlags();
        AutoPlace();
        ApplySlots();
        ShellIcons.LoadAsync(path).ContinueWith(t => _ctx.Bus.Post(new IconLoaded(c.Id, t.Result)));
    }

    internal void RenameCustom(string id, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || _s.Custom.FirstOrDefault(c => c.Id == id) is not { } c || c.Name == name) return;
        c.Name = name;
        if (St.Apps.FirstOrDefault(a => a.Id == id) is { } a) a.Name = name;
        Save();
        Changed?.Invoke();
    }

    internal void RemoveCustom(string id)
    {
        _s.Custom.RemoveAll(c => c.Id == id);
        for (var j = 0; j < _s.Slots.Count; j++) if (_s.Slots[j] == id) _s.Slots[j] = "";
        if (St.Apps.FirstOrDefault(a => a.Id == id) is { } a) St.Apps.Remove(a);
        UpdateAppFlags();
        Save();
        ApplySlots();
    }

    void Save() => _ctx.Settings.Save("ai", _s);

    // ---------- apps ----------

    void Rescan()
    {
        if (_scanning) return;
        _scanning = true;
        St.IsScanning = true;
        if (!St.HasApps) St.AppsEmptyText = Loc.T("ai.looking_apps");
        Changed?.Invoke();
        AppDetector.ScanAsync(_s.Custom.ToList()).ContinueWith(t => _ctx.Bus.Post(new AppsScanned(t.Result)));
        if (!_ctx.Settings.ReadOnly) RefreshAntigravityQuota();
    }

    void OnScanned(AppsScanned e)
    {
        _scanning = false;
        St.IsScanning = false;
        // Reuse items for unchanged apps so icons and tiles do not flicker on a rescan.
        var existing = St.Apps.ToDictionary(a => a.Id);
        St.Apps.Clear();
        foreach (var d in e.Apps)
        {
            if (!existing.TryGetValue(d.Id, out var item) || item.Target != d.Target) item = new AiAppItem(d.Id, d.Name, d.Target, d.IsCustom);
            if (d.Icon is not null) item.Icon = d.Icon;
            St.Apps.Add(item);
        }
        St.AppsEmptyText = Loc.T("ai.apps_none_detail");
        UpdateAppFlags();
        AutoPlace();
        ApplySlots();
    }

    void UpdateAppFlags()
    {
        St.HasApps = St.Apps.Count > 0;
        St.NoApps = !St.HasApps;
    }

    /// <summary>Each app is offered a free slot exactly once; clearing a slot later sticks.</summary>
    void AutoPlace()
    {
        var changed = false;
        foreach (var a in St.Apps)
        {
            if (_s.AutoPlaced.Contains(a.Id)) continue;
            _s.AutoPlaced.Add(a.Id);
            changed = true;
            var free = _s.Slots.FindIndex(x => x.Length == 0);
            if (free >= 0) _s.Slots[free] = a.Id;
        }
        if (changed) Save();
    }

    /// <summary>Applies slot ids to items and turns each slot's shortcut on or off: only slots that hold an app own a hotkey.</summary>
    void ApplySlots()
    {
        if (_applying) return; // Enable below raises Shortcuts.Changed
        _applying = true;
        foreach (var a in St.Apps) { a.Slot = 0; a.HotkeyConflict = false; a.Hotkey = ""; }
        var slotted = new List<AiAppItem>();
        var conflicts = new List<string>();
        for (var i = 0; i < AiSettings.SlotCount; i++)
        {
            var app = _s.Slots[i].Length > 0 ? St.Apps.FirstOrDefault(a => a.Id == _s.Slots[i] && a.Slot == 0) : null;
            _ctx.Shortcuts.Enable(_keys[i], app is not null);
            if (app is null) continue;
            app.Slot = i + 1;
            app.Hotkey = _keys[i].Gesture;
            slotted.Add(app);
            if (_keys[i].Taken) { app.HotkeyConflict = true; conflicts.Add(_keys[i].Gesture); }
        }
        _applying = false;
        if (!St.Slotted.SequenceEqual(slotted))
        {
            St.Slotted.Clear();
            foreach (var a in slotted) St.Slotted.Add(a);
        }
        St.HotkeyWarning = conflicts.Count == 0 ? "" : $"{string.Join(", ", conflicts)} already in use, so {(conflicts.Count == 1 ? "it" : "they")} will not launch anything.";
        Changed?.Invoke();
    }

    void LaunchSlot(int slot) => Launch(St.Apps.FirstOrDefault(a => a.Slot == slot));

    void Launch(AiAppItem? app)
    {
        if (app is null) return;
        app.Error = "";
        var target = app.Target;
        // ShellExecute can take tens of ms (and runs AppX activation), so keep it off the UI thread.
        Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo(target) { UseShellExecute = true };
                if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(target) is { Length: > 0 } dir) psi.WorkingDirectory = dir;
                Process.Start(psi)?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"Launching '{app.Name}' failed", ex);
                _ctx.Bus.Run(() => app.Error = "Could not launch: " + ex.Message);
            }
        });
        if (!_ctx.Shell.IsPinned) _ctx.Shell.ClosePanel();
    }

    // ---------- usage ----------

    static string Group(IUsageProvider p) => p is ClaudeCodeProvider ? "claude" : p.Id;

    void ShowClaudeAccount(AiAccount a)
    {
        if (a.Id == _claudeId) return;
        _claudeId = _s.ClaudeAccount = a.Id;
        Save();
        if (_results.TryGetValue(a.Id, out var r)) _items["claude"].Apply(r);
    }

    void ApplyProviderSelection()
    {
        St.Providers.Clear();
        foreach (var id in _providers.Select(Group).Distinct()) if (_s.IsEnabled(id)) St.Providers.Add(_items[id]);
        St.ClaudeEnabled = _s.IsEnabled("claude");
        St.CodexEnabled = _s.IsEnabled("codex");
        St.HasProviders = St.Providers.Count > 0;
        St.NoProviders = !St.HasProviders;
        if (!St.HasProviders) St.LastUpdatedText = "";
    }

    void RefreshUsage()
    {
        if (_ctx.Settings.ReadOnly) { DemoUsage(); return; }
        RefreshAntigravityQuota();
        var enabled = _providers.Where(p => _s.IsEnabled(Group(p))).ToList();
        if (enabled.Count == 0) { ArmUsageTimer(); return; }
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        St.IsRefreshing = true;
        _usageTimer?.Change(Timeout.Infinite, Timeout.Infinite);

        var bus = _ctx.Bus;
        Task.Run(async () =>
        {
            // Every provider runs in parallel with its own timeout and try/catch; one failing never affects another.
            await Task.WhenAll(enabled.Select(async p =>
            {
                UsageResult r;
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    r = await p.FetchAsync(cts.Token).WaitAsync(cts.Token);
                }
                catch (OperationCanceledException) { r = UsageResult.Unavailable("Timed out. Will retry on the next refresh.", "timeout"); }
                catch (HttpRequestException) { r = UsageResult.Unavailable("Network unavailable. Will retry on the next refresh.", "network_unavailable"); }
                catch (Exception ex) { Log.Warn($"Usage provider {p.Id} failed", ex); r = UsageResult.Unavailable("Unexpected error. See the log for details.", "internal_error"); }
                bus.Post(new ProviderResult(p.Id, r with { CheckedAt = r.CheckedAt ?? DateTime.UtcNow }));
            }));
            bus.Post(new RefreshDone(DateTime.Now));
        });
    }

    void OnProviderResult(ProviderResult e)
    {
        _results[e.Id] = e.Result;
        var claude = e.Id.StartsWith("claude", StringComparison.Ordinal);
        if (claude && e.Id != _claudeId) return;
        if (_items.TryGetValue(claude ? "claude" : e.Id, out var item)) item.Apply(e.Result);
    }

    DateTime? _lastCheckedAt;

    void OnLanguageChanged()
    {
        St.RefreshLabels();
        foreach (var i in _items.Values) i.RefreshTexts();
        ApplyAntigravityState(_lastAntigravityInfo, _lastAntigravitySnapshot);
        St.AppsEmptyText = _scanning ? Loc.T("ai.looking_apps") : Loc.T("ai.apps_none_detail");
        if (_lastCheckedAt is { } at && St.HasProviders)
            St.LastUpdatedText = Loc.F("ai.checked_at", AiFormat.When(at));
    }

    void OnRefreshDone(RefreshDone e)
    {
        _refreshing = false;
        St.IsRefreshing = false;
        _lastCheckedAt = e.At;
        St.LastUpdatedText = Loc.F("ai.checked_at", AiFormat.When(e.At));
        if (_refreshAgain) { _refreshAgain = false; RefreshUsage(); }
        else ArmUsageTimer();
    }

    void ArmUsageTimer()
    {
        if (_usageTimer is null || _refreshing) return;
        var any = _providers.Any(p => _s.IsEnabled(Group(p)));
        _usageTimer.Change(any ? TimeSpan.FromMinutes(_s.RefreshMinutes) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}
