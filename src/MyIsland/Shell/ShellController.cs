using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Interop;
using MyIsland.Modules;
using MyIsland.Shell.GameMode;
using MyIsland.Theme;

namespace MyIsland.Shell;

public enum ShellMode { Collapsed, Expanded, GameBar }

/// <summary>
/// Owns the shell state machine (Collapsed / Expanded / GameBar), hover timing, hotkeys, cadence and settings reactions.
/// The window is a dumb view; providers never see any of this except through <see cref="IShell"/>.
/// </summary>
public sealed class ShellController : IShell
{
    const int HoverCollapseDelayMs = 300;

    readonly NotchWindow _w;
    readonly SettingsStore _store;
    readonly Registry<TabDescriptor> _tabs;
    readonly Registry<SettingsSectionDescriptor> _sections;
    readonly Registry<SegmentDescriptor> _segments;
    // Kept alive for their event subscriptions.
    readonly EditModeController _editMode;
    readonly TabReorderController _tabReorder;
    readonly Dictionary<string, Border> _tabViews = new();
    readonly Dictionary<string, RadioButton> _tabButtons = new();
    DispatcherTimer? _dwell, _leave, _hoverCollapse;
    ICadenceAware[] _cadenceAware = [];
    ShellMode _mode;
    bool _hovering, _fileDrag, _built, _wasExpandedBeforeGame, _hoverQuiet, _glancePressed;
    int _holds;
    string _activeTab = "home";

    public ShellController(NotchWindow window, GeneralSettings settings, SettingsStore store, Shortcuts shortcuts, ForegroundWatcher foreground,
        CardLayout layout, Registry<TabDescriptor> tabs, Registry<SettingsSectionDescriptor> sections, Registry<SegmentDescriptor> segments,
        Registry<QuickActionDescriptor>? quickActions = null, Registry<DropSourceDescriptor>? drops = null)
    {
        _w = window; _general = settings; _store = store; _shortcuts = shortcuts; _foreground = foreground;
        _layout = layout; _tabs = tabs; _sections = sections; _segments = segments;
        QuickActions = quickActions ?? new();
        Drops = drops ?? new();
        Presentation = store.Get<WindowsPresentationSettings>("windows-presentation");
        Presentation.Changed += ApplyPresentation;
        _vm = new ShellViewModel(settings, () => OpenSettings());
        _w.DataContext = _vm;
        GameMode = new GameModeController(this, store, foreground, segments);
        GameMode.LyricsEnabledChanged += on => GameModeLyricsChanged?.Invoke(on);
        _editMode = new EditModeController(this, layout);
        _tabReorder = new TabReorderController(this, window);
        Nudge = new NotchNudge(window, this, settings, store, foreground);
    }

    readonly ShellViewModel _vm;
    readonly Shortcuts _shortcuts;
    readonly CardLayout _layout;
    readonly GeneralSettings _general;
    readonly ForegroundWatcher _foreground;
    public nint Hwnd => _w.Hwnd;
    public nint Monitor => _w.MonitorHandle;
    public ShellMode Mode => _mode;
    public string ActiveTab => _activeTab;
    public WindowsPresentationSettings Presentation { get; }
    internal Registry<QuickActionDescriptor> QuickActions { get; }
    internal Registry<DropSourceDescriptor> Drops { get; }
    DropScreen? _drop;
    public bool IsTabVisible(string id) => _tabs.Find(id) is not null && Presentation.TabVisible(id);
    public event Action<ShellMode>? ModeChanged;
    public event Action? EditModeChanged;
    public event Action<string>? TabChanged;
    public event Action? FileDragEntered;
    public event Action<string[]>? FilesDropped;

    /// <summary>Game mode: detection, override and the game bar. Started by App after the first frame.</summary>
    internal GameModeController GameMode { get; }
    /// <summary>Moving the notch sideways (grab and fling, remembered per app).</summary>
    internal NotchNudge Nudge { get; }
    internal System.Windows.Threading.Dispatcher Dispatcher => _w.Dispatcher;

    public bool IsPinned => _general.Pinned;
    public bool IsGameMode => _mode == ShellMode.GameBar;
    public bool IsGameModeLyricsEnabled => GameMode.IsLyricsEnabled;
    public event Action<bool>? GameModeLyricsChanged;
    public bool IsIslandHovered => _w.IsIslandHovered;
    public event Action<bool>? IslandHoverChanged;
    public bool IsEditMode { get => _vm.IsEditMode; set => _vm.IsEditMode = value && _mode == ShellMode.Expanded; }

    // ---------- startup ----------

    bool _started;

    /// <summary>Declares the shell's own shortcuts. Called before the welcome tour (it shows and changes the toggle gesture) and before any
    /// module, so the shell's keys win a clash. They do nothing until <see cref="Start"/>.</summary>
    public void AddShortcuts()
    {
        _shortcuts.Add("toggle", "Toggle panel", "Opens or closes the panel and takes the keyboard.", _general.ToggleHotkey, ToggleFromUser, 0, allowDuringInput: true);
        _shortcuts.Add("gamemode", "Cycle Game mode", "Auto, Force on, Force off.", _general.GameModeHotkey, () => { if (_started) GameMode.CycleOverride(); }, 10, allowDuringInput: true);
    }

    static readonly ShortcutGroup TabKeys = new("Tabs", "Opens the panel on that tab. Press it again to close the panel.");
    readonly List<(string Tab, Shortcut Key)> _tabKeys = [];
    bool _keepEmptyTab;

    /// <summary>Declares an unbound shortcut per tab, in strip order. Called once, after every module registered its tabs. A tab whose
    /// module declared a shortcut under the tab's own id already has one.</summary>
    internal void AddTabShortcuts()
    {
        var order = 1000;
        foreach (var t in OrderedTabs())
        {
            if (_shortcuts.Find(t.Id) is not null) continue;
            var id = t.Id;
            _tabKeys.Add((id, _shortcuts.Add($"tab.{id}", $"Open {t.Title}", "", "", () => ToggleTabFromHotkey(id), order++, IsTabVisible(id), allowDuringInput: true, group: TabKeys)));
        }
    }

    /// <summary>Opens the panel on the tab with the keyboard, even when the tab is empty because the user asked for it by name. On that tab already, closes.</summary>
    void ToggleTabFromHotkey(string id)
    {
        if (!_started || _mode == ShellMode.GameBar || _drop is { IsShown: true } || !IsTabVisible(id)) return;
        if (_mode == ShellMode.Expanded && _activeTab == id) { ClosePanel(); return; }
        _keepEmptyTab = true;
        try { OpenPanelWithKeyboard(id); }
        finally { _keepEmptyTab = false; }
    }

    public void Start()
    {
        BuildPill();
        BuildGlance();
        _w.PillStrip.SizeChanged += (_, _) => _w.InvalidatePill(); // content changed (segment data): re-measure once, coalesced
        _w.CompactLeftHost.SizeChanged += (_, _) => _w.InvalidatePill();
        _w.CompactRightHost.SizeChanged += (_, _) => _w.InvalidatePill();
        _w.InitPill(_general.IslandStyle);
        _w.SetMonitor(_general.MonitorIndex);
        _w.SetUiScale(_general.UiScale);
        Nudge.Start();
        LoadProfile();
        _ = RefreshBackgroundAsync();
        _vm.MotionEnabled = Motion.Enabled;

        _w.SurfaceHoverEntered += OnSurfaceHoverEnter;
        _w.SurfaceHoverLeft += OnSurfaceHoverLeave;
        _w.HoverEntered += OnHoverEnter;
        _w.HoverLeft += OnHoverLeave;
        _w.IslandHoverChanged += h => IslandHoverChanged?.Invoke(h);
        _w.EscPressed += ClosePanel;
        _w.KeyboardFocusLost += KeyboardFocusLost;
        // The glance strip opens on a click too: a press and its release on it.
        _w.Glance.MouseLeftButtonDown += (_, e) => _glancePressed = !e.Handled;
        _w.Glance.MouseLeftButtonUp += (_, e) =>
        {
            if (!_glancePressed || e.Handled) return;
            _glancePressed = false;
            e.Handled = true;
            OpenFromClick();
        };
        _w.Glance.MouseLeave += (_, _) => _glancePressed = false;
        _w.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
            _shortcuts.InputCaptured = _w.HasKeyboard && e.NewFocus is IExclusiveKeyboardInput));
        _w.FileDragOver += OnFileDragOver;
        _w.DragLeft += OnHoverLeave;
        _w.FilesDropped += files =>
        {
            _fileDrag = false;
            try { FilesDropped?.Invoke(files); } catch (Exception ex) { Log.Error("FilesDropped handler failed", ex); }
        };
        _w.DragEnded += () => { _fileDrag = false; HideDropScreen(); };

        _general.PropertyChanged += OnSetting;
        Loc.LanguageChanged += RefreshLocalization;
        _w.Closed += (_, _) =>
        {
            Loc.LanguageChanged -= RefreshLocalization;
            _general.PropertyChanged -= OnSetting;
            DisposeBackdrop();
        };
        Motion.Changed += OnBackdropMotionChanged;
        _power = new PowerAndSessionWatcher(_w.Source);
        _power.Changed += UpdateBackdropPlayback;
        _backdrop = new AnimatedBackdropController(_w.Dispatcher);
        _backdrop.FramePresented += OnBackdropFramePresented;
        _backdrop.MediaFailed += (p, err) => Log.Warn($"Backdrop media failed ({Path.GetFileName(p)}): {err}");
        RefreshLocalization();
        _layout.Changed += () => _store.Save("general", _general);
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.IsEditMode)) return;
            if (_built) SpaceTabs();
            EditModeChanged?.Invoke();
            if (!_vm.IsEditMode && !_hovering) StartLeave();
        };
        Motion.Changed += () => { _vm.MotionEnabled = Motion.Enabled; if (!Motion.Enabled) IsEditMode = false; };
        _foreground.Changed += h => { if (h != _w.Hwnd) _w.ReassertTopmost(); };
        _w.Source.AddHook(SettingsHook);
        _started = true;

        _w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            EnsurePanelBuilt();
            if (_general.Pinned) OpenPanel();
            MemoryTrim.Schedule(4000);
        });
    }

    public void SetCadenceAware(IEnumerable<ICadenceAware> modules)
    {
        _cadenceAware = modules.ToArray();
        NotifyCadence();
    }

    void NotifyCadence()
    {
        var c = _mode == ShellMode.Expanded ? Cadence.Fast : Cadence.Slow;
        foreach (var m in _cadenceAware)
        {
            try { m.SetCadence(c); } catch (Exception ex) { Log.Error($"SetCadence failed in {m.GetType().Name}", ex); }
        }
    }

    void SetMode(ShellMode m)
    {
        if (_mode == m) return;
        _mode = m;
        if (m != ShellMode.Expanded) _shortcuts.InputCaptured = false;
        _peek?.Dispose(); // the panel or the game bar takes over the pill: a peek never comes back afterwards
        UpdateGlance();
        UpdateBackdropPlayback();
        ModeChanged?.Invoke(m);
        NotifyCadence();
    }

    // ---------- pill and glance: hosted segments ----------

    readonly List<(Border Host, FrameworkElement Inner, SegmentDescriptor Desc, SegmentSlot Slot)> _pillSegments = new();
    readonly List<(Border Host, FrameworkElement Inner, SegmentDescriptor Desc, SegmentSlot Slot)> _compactSegments = new();
    readonly List<(Border Host, FrameworkElement Inner, SegmentDescriptor Desc)> _glanceSegments = new();
    static readonly DependencyPropertyDescriptor _glanceVisDesc = DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(UIElement));
    static readonly DependencyPropertyDescriptor _glancePrioDesc = DependencyPropertyDescriptor.FromProperty(GlanceSlot.PriorityProperty, typeof(FrameworkElement));
    static readonly DependencyPropertyDescriptor _pillPrioDesc = DependencyPropertyDescriptor.FromProperty(PillSlot.PriorityProperty, typeof(FrameworkElement));
    int _lastPillPriority, _lastCompactPriority;

    /// <summary>Pill = PillLeft segments, then PillRight segments, each by Order; plus CompactLeft/CompactRight for Dynamic Island Compact state.</summary>
    void BuildPill()
    {
        var strip = _w.PillStrip;
        strip.Children.Clear();
        _pillSegments.Clear();
        foreach (var slot in new[] { SegmentSlot.PillLeft, SegmentSlot.PillRight })
        {
            foreach (var d in _segments.Items)
            {
                if (d.Slot != slot || BuildPresentedSegment(d, hookDefaultSync: false) is not Border host) continue;
                var inner = (FrameworkElement)host.Child;
                _pillSegments.Add((host, inner, d, slot));
                _glanceVisDesc.AddValueChanged(inner, (_, _) => UpdatePillCluster(_pillSegments, isCompact: false));
                _pillPrioDesc.AddValueChanged(inner, (_, _) => UpdatePillCluster(_pillSegments, isCompact: false));
                strip.Children.Add(host);
            }
        }
        UpdatePillCluster(_pillSegments, isCompact: false);

        _compactSegments.Clear();
        BuildCompactCluster(_w.CompactLeftHost, SegmentSlot.CompactLeft);
        BuildCompactCluster(_w.CompactRightHost, SegmentSlot.CompactRight);
        UpdatePillCluster(_compactSegments, isCompact: true);
    }

    void BuildCompactCluster(StackPanel hostPanel, SegmentSlot slot)
    {
        hostPanel.Children.Clear();
        foreach (var d in _segments.Items)
        {
            if (d.Slot != slot || BuildPresentedSegment(d, hookDefaultSync: false) is not Border host) continue;
            var inner = (FrameworkElement)host.Child;
            _compactSegments.Add((host, inner, d, slot));
            _glanceVisDesc.AddValueChanged(inner, (_, _) => UpdatePillCluster(_compactSegments, isCompact: true));
            _pillPrioDesc.AddValueChanged(inner, (_, _) => UpdatePillCluster(_compactSegments, isCompact: true));
            hostPanel.Children.Add(host);
        }
    }

    void UpdatePillCluster(List<(Border Host, FrameworkElement Inner, SegmentDescriptor Desc, SegmentSlot Slot)> items, bool isCompact)
    {
        var maxPriority = 0;
        foreach (var (_, inner, d, _) in items)
        {
            var eligible = (d.Presented is not null || Presentation.SegmentVisible(d.Id)) && inner.Visibility == Visibility.Visible;
            if (!eligible) continue;
            var p = PillSlot.GetPriority(inner);
            if (p > maxPriority) maxPriority = p;
        }

        if (isCompact)
        {
            ApplyHostMargins(items.Where(x => x.Slot == SegmentSlot.CompactLeft), maxPriority, _ => 10);
            ApplyHostMargins(items.Where(x => x.Slot == SegmentSlot.CompactRight), maxPriority, _ => 10);
            var anyLeftVisible = items.Any(x => x.Slot == SegmentSlot.CompactLeft && x.Host.Visibility == Visibility.Visible);
            _w.CompactFallbackLeft.Visibility = anyLeftVisible ? Visibility.Collapsed : Visibility.Visible;
            var changed = maxPriority != _lastCompactPriority;
            _lastCompactPriority = maxPriority;
            if (HasHighPriorityLiveActivity && _w.IsMorphAlertActive)
            {
                _w.ClearMorphAlert(animate: false);
                UpdateGlance();
            }
            if (changed) _w.InvalidatePill(exact: true);
        }
        else
        {
            ApplyHostMargins(items, maxPriority, slot => slot == SegmentSlot.PillLeft ? 18 : 12);
            var changed = maxPriority != _lastPillPriority;
            _lastPillPriority = maxPriority;
            if (HasHighPriorityLiveActivity && _w.IsMorphAlertActive)
            {
                _w.ClearMorphAlert(animate: false);
                UpdateGlance();
            }
            if (changed) _w.InvalidatePill(exact: true);
        }
    }

    void ApplyHostMargins(IEnumerable<(Border Host, FrameworkElement Inner, SegmentDescriptor Desc, SegmentSlot Slot)> items, int maxPriority, Func<SegmentSlot, double> gapOf)
    {
        Border? lastVisible = null;
        foreach (var (host, inner, d, slot) in items)
        {
            var eligible = (d.Presented is not null || Presentation.SegmentVisible(d.Id)) && inner.Visibility == Visibility.Visible;
            var show = eligible && (maxPriority == 0 || PillSlot.GetPriority(inner) == maxPriority);
            host.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;
            host.Margin = new Thickness(0, 0, gapOf(slot), 0);
            lastVisible = host;
        }
        if (lastVisible is not null) lastVisible.Margin = new Thickness(0);
    }

    /// <summary>The glance strip shows while collapsed and at least one Glance segment is visible. Hooked once per element: no polling.</summary>
    void BuildGlance()
    {
        var strip = _w.GlanceStrip;
        strip.Children.Clear();
        _glanceSegments.Clear();
        foreach (var d in _segments.Items)
        {
            if (d.Slot != SegmentSlot.Glance || BuildPresentedSegment(d) is not { } host) continue;
            var inner = (FrameworkElement)((Border)host).Child;
            _glanceSegments.Add(((Border)host, inner, d));
            _glanceVisDesc.AddValueChanged(inner, (_, _) => UpdateGlance());
            _glancePrioDesc.AddValueChanged(inner, (_, _) => UpdateGlance());
            strip.Children.Add(host);
        }
        UpdateGlance();
    }

    readonly List<Action> _syncSegments = new();
    FrameworkElement? BuildPresentedSegment(SegmentDescriptor d, bool hookDefaultSync = true)
    {
        if (SegmentHost.Build(d) is not { } el) return null;
        if (d.Slot is SegmentSlot.PillLeft or SegmentSlot.PillRight) el.Margin = new Thickness(0);
        var host = new Border { Child = el, Tag = d.Id };
        if (hookDefaultSync && d.Slot != SegmentSlot.Glance)
        {
            void Sync() => host.Visibility = (d.Presented is not null || Presentation.SegmentVisible(d.Id)) && el.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            _glanceVisDesc.AddValueChanged(el, (_, _) => Sync());
            _syncSegments.Add(Sync);
            Sync();
        }
        return host;
    }

    void ApplyPresentation()
    {
        _store.Save("windows-presentation", Presentation);
        foreach (var (tab, key) in _tabKeys) _shortcuts.Enable(key, IsTabVisible(tab));
        foreach (var sync in _syncSegments) sync();
        UpdatePillCluster(_pillSegments, isCompact: false);
        UpdatePillCluster(_compactSegments, isCompact: true);
        UpdateGlance();
        _w.InvalidatePill(exact: true);
        if (!_built) return;
        foreach (var (id, button) in _tabButtons) button.Visibility = IsTabVisible(id) ? Visibility.Visible : Visibility.Collapsed;
        SpaceTabs();
        if (!IsTabVisible(_activeTab)) SelectTab("home");
        if (!IsTabVisible(_general.LastTab)) _general.LastTab = "home";
    }

    void UpdateGlance()
    {
        // Enforce Glance priority: GameMode (handled via _mode) > Agent/Priority > ChatPopup > Default.
        var maxPriority = GlancePriority.Default;
        foreach (var (host, inner, d) in _glanceSegments)
        {
            var eligible = (d.Presented is not null || Presentation.SegmentVisible(d.Id)) && inner.Visibility == Visibility.Visible;
            if (!eligible) continue;
            var p = GlanceSlot.GetPriority(inner);
            if (p > maxPriority) maxPriority = p;
        }

        // While the pill is morphed for an alert, temporarily suppress Default glance strips (e.g. LyricsBarMode), restoring immediately when collapsed.
        if (_w.IsMorphAlertActive && maxPriority == GlancePriority.Default)
        {
            foreach (var (host, _, _) in _glanceSegments) host.Visibility = Visibility.Collapsed;
            _vm.ShowGlance = false;
            return;
        }

        // The shell owns the gap between glance segments: only between visible ones.
        var any = false;
        foreach (var (host, inner, d) in _glanceSegments)
        {
            var eligible = (d.Presented is not null || Presentation.SegmentVisible(d.Id)) && inner.Visibility == Visibility.Visible;
            var show = eligible && (maxPriority == GlancePriority.Default || GlanceSlot.GetPriority(inner) == maxPriority);
            host.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;
            host.Margin = new Thickness(any ? 14 : 0, 0, 0, 0);
            any = true;
        }
        _vm.ShowGlance = _mode == ShellMode.Collapsed && any;

        if (any && maxPriority == GlancePriority.ChatPopup)
        {
            _w.Glance.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
            _w.Glance.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");
            _w.Glance.CornerRadius = new CornerRadius(16);
            _w.Glance.Padding = new Thickness(12, 9, 12, 9);
        }
        else
        {
            _w.Glance.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            _w.Glance.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            _w.Glance.CornerRadius = new CornerRadius(12);
            _w.Glance.Padding = new Thickness(10, 0, 12, 0);
        }
    }

    // ---------- panel open / close ----------

    public void OpenPanel()
    {
        if (_mode != ShellMode.Collapsed) return;
        EnsurePanelBuilt();
        // Never reopen on a tab with nothing to show (a file drag selects the empty Files tab on purpose).
        if (!_fileDrag && !_keepEmptyTab && IsTabEmpty(_activeTab)) SelectTab("home");
        StopTimers();
        MemoryTrim.Cancel();
        var now = DateTime.Now;
        _vm.DateText = now.ToString(Loc.T("panel.date_format"), UiCulture.Value);
        SetMode(ShellMode.Expanded);
        _w.SetOpen(true);
    }

    bool IsTabEmpty(string id)
    {
        try { return _tabs.Find(id)?.IsEmpty?.Invoke() == true; }
        catch (Exception ex) { Log.Error($"Tab '{id}' IsEmpty failed", ex); return false; }
    }

    public void ClosePanel()
    {
        if (_mode != ShellMode.Expanded) return;
        StopTimers();
        IsEditMode = false;
        HideDropScreen();
        _w.DisableKeyboard();
        _w.SetHoverExpanded(false, animate: false);
        SetMode(ShellMode.Collapsed);
        _w.SetOpen(false);
        MemoryTrim.AfterPanelClose();
    }

    public bool TryOpenPanel(string? tabId = null, int lingerMs = 0)
    {
        if (_mode == ShellMode.GameBar) return false;
        if (tabId is not null && !IsTabVisible(tabId)) return false;
        var open = _mode == ShellMode.Collapsed;
        if (open) EnsurePanelBuilt();
        if (tabId is not null) SelectTab(tabId);
        if (!open) return true;
        OpenPanel();
        // Nobody hovered: without this the panel would stay open until the pointer visits it.
        if (!_w.IsPointerOver()) StartLeave(Math.Max(lingerMs, _general.LeaveDelayMs));
        return true;
    }

    public IDisposable? Peek(string glyph, string text, string brushKey, int ms = 4000)
    {
        if (_mode == ShellMode.GameBar) return null;
        if (_mode != ShellMode.Collapsed) return new PeekHandle(null);
        // A newer peek takes over the shown one in place (no flash back to the segments): the old handle just goes stale.
        PeekHandle h = null!;
        h = _peek = new PeekHandle(() =>
        {
            if (_peek != h) return;
            _peekTimer!.Stop();
            _peek = null;
            _w.ShowPeek("", null, "");
        });
        if (_peekTimer is null)
        {
            _peekTimer = new DispatcherTimer(DispatcherPriority.Normal, _w.Dispatcher);
            _peekTimer.Tick += (_, _) => _peek?.Dispose();
        }
        _peekTimer.Stop();
        _peekTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(ms, 1000, 10000));
        _w.ShowPeek(glyph, text, brushKey);
        _peekTimer.Start();
        return h;
    }

    PeekHandle? _peek;
    DispatcherTimer? _peekTimer;

    sealed class PeekHandle(Action? end) : IDisposable
    {
        Action? _end = end;
        public void Dispose() { var e = _end; _end = null; e?.Invoke(); }
    }

    public bool OpenPanelWithKeyboard(string? tabId = null)
    {
        if (!TryOpenPanel(tabId)) return false;
        _leave?.Stop();
        _w.EnableKeyboard();
        FocusActiveInput();
        return true;
    }

    /// <summary>Hotkey and tray: an explicit summon also takes keyboard focus, so Esc works and a click elsewhere dismisses.</summary>
    internal void ToggleFromUser()
    {
        if (!_started || _mode == ShellMode.GameBar) return;
        if (_mode == ShellMode.Expanded) { ClosePanel(); return; }
        OpenPanel();
        _w.EnableKeyboard();
        FocusActiveInput();
    }

    void FocusActiveInput()
    {
        if (_tabViews.TryGetValue(_activeTab, out var slot) && slot.Child is IPanelKeyboardInput input) input.FocusInput();
        _shortcuts.InputCaptured = _w.HasKeyboard && Keyboard.FocusedElement is IExclusiveKeyboardInput;
    }

    public void RequestKeyboardFocus() => _w.EnableKeyboard();

    public void OpenSettings(string? sectionId = null) => SettingsWindow.Show(_sections, _general, sectionId);

    public IDisposable HoldOpen()
    {
        _holds++;
        _leave?.Stop();
        return new Hold(this);
    }

    int _captureHides;

    public IDisposable HideForCapture()
    {
        if (_captureHides++ == 0) _w.SetCaptureHidden(true);
        return new CaptureHide(this);
    }

    bool HasHighPriorityLiveActivity => _lastCompactPriority >= 100 || _lastPillPriority >= 100;

    public void SetExcludeFromCapture(bool exclude) => _w.SetExcludeFromCapture(exclude);
    public void InvalidatePill(bool exact = false) => _w.InvalidatePill(exact);

    public bool SetMorphAlert(MorphAlertRequest? alert)
    {
        if (alert is null)
        {
            _w.SetMorphAlert(null);
            UpdateGlance();
            return false;
        }
        if (_mode != ShellMode.Collapsed || HasHighPriorityLiveActivity)
        {
            if (_w.IsMorphAlertActive)
            {
                _w.ClearMorphAlert(animate: false);
                UpdateGlance();
            }
            return false;
        }
        _hoverCollapse?.Stop();
        _dwell?.Stop();
        _w.SetMorphAlert(alert);
        UpdateGlance();
        return true;
    }

    public void UpdateMorphAlertCountdown(bool paused, long remainingMs = 0) =>
        _w.UpdateMorphAlertCountdown(paused, remainingMs);

    sealed class CaptureHide(ShellController s) : IDisposable
    {
        bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            if (--s._captureHides <= 0)
            {
                s._captureHides = 0;
                s._w.SetCaptureHidden(false);
            }
        }
    }

    sealed class Hold(ShellController s) : IDisposable
    {
        bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            s._holds--;
            // WPF hover state is stale after a drag or modal dialog: ask the OS where the pointer is.
            s._hovering = s._w.IsPointerOver();
            if (!s._hovering) s.StartLeave();
        }
    }

    // ---------- hover ----------

    bool OpensOnClick => _general.OpenOn == PanelOpenTrigger.Click;
    long _focusClosedAt = long.MinValue / 2;

    /// <summary>Tray left click. With Open on Click the press on the tray already took the focus and closed the panel
    /// (<see cref="KeyboardFocusLost"/>), so this release must not open it again.</summary>
    internal void ToggleFromTray()
    {
        if (_mode == ShellMode.Collapsed && Environment.TickCount64 - _focusClosedAt < 1000) return;
        ToggleFromUser();
    }

    /// <summary>The window gave up the keyboard (it was deactivated). The smoke test calls it after <see cref="NotchWindow.DisableKeyboard"/>, as Deactivated does.</summary>
    internal void KeyboardFocusLost()
    {
        _shortcuts.InputCaptured = false;
        if (OpensOnClick || _general.IslandStyle == IslandStyle.DynamicIsland)
        {
            // Focus went elsewhere (a click outside, another app): close now, without the leave grace period, wherever the pointer is.
            _hovering = false;
            if (!CanAutoClose) return;
            ClosePanel();
            _focusClosedAt = Environment.TickCount64;
        }
        else if (!_w.IsPointerOver()) { _hovering = false; StartLeave(); }
    }

    /// <summary>A plain click on the pill or the glance strip (a release without a drag). In Dynamic Island mode or Open on Click,
    /// opening takes keyboard focus so clicking outside or pressing Esc cleanly collapses back to State 1.</summary>
    internal void OpenFromClick()
    {
        if (!_started || _mode != ShellMode.Collapsed) return;
        _hoverCollapse?.Stop();
        if (OpensOnClick || _general.IslandStyle == IslandStyle.DynamicIsland) OpenPanelWithKeyboard();
        else OpenPanel();
    }

    void OnSurfaceHoverEnter()
    {
        _hoverCollapse?.Stop();
        if (_mode == ShellMode.Collapsed && !_hoverQuiet && !_w.IsMorphAlertActive && _general.IslandStyle == IslandStyle.DynamicIsland)
            _w.SetHoverExpanded(true);
    }

    void OnSurfaceHoverLeave()
    {
        if (_mode == ShellMode.Collapsed && _general.IslandStyle == IslandStyle.DynamicIsland && _w.IsHoverExpanded)
        {
            Start(ref _hoverCollapse, HoverCollapseDelayMs, () =>
            {
                if (_mode == ShellMode.Collapsed && _general.IslandStyle == IslandStyle.DynamicIsland && !_w.IsPointerOver())
                    _w.SetHoverExpanded(false);
            });
        }
    }

    void OnHoverEnter()
    {
        _hovering = true;
        _leave?.Stop();
        if (_mode == ShellMode.Collapsed && !_hoverQuiet && !_w.IsMorphAlertActive && !OpensOnClick && _general.IslandStyle == IslandStyle.Notch)
            Start(ref _dwell, _general.HoverDwellMs, OpenPanel);
    }

    /// <summary>While the pill is pressed or sliding (NotchNudge), the pointer being over it does not open or expand the panel.</summary>
    internal void SuppressHover(bool on)
    {
        _hoverQuiet = on;
        if (on)
        {
            _dwell?.Stop();
            _hoverCollapse?.Stop();
        }
    }

    /// <summary>Smoke test: the pointer entered or left the surface, as the window reports it.</summary>
    internal void Hover(bool over)
    {
        if (over) { OnSurfaceHoverEnter(); OnHoverEnter(); }
        else { OnSurfaceHoverLeave(); OnHoverLeave(); }
    }

    internal bool IsHoverExpanded => _w.IsHoverExpanded;

    void OnHoverLeave()
    {
        _hovering = false;
        _dwell?.Stop();
        StartLeave();
    }

    /// <summary>Files are over the notch. With drop sources registered the drop screen lists where they can go and only its tiles take the
    /// drop; without any, a drop anywhere goes to <see cref="FilesDropped"/>. Returns whether an untaken drop goes there.</summary>
    bool OnFileDragOver(bool enter, string[] files)
    {
        var screen = Drops.Items.Count > 0;
        if ((!screen && FilesDropped is null) || _mode == ShellMode.GameBar) return false;
        _hovering = true;
        _leave?.Stop();
        if (_mode == ShellMode.Collapsed && _dwell?.IsEnabled != true) Start(ref _dwell, _general.HoverDwellMs, OpenPanel);
        if (!_fileDrag)
        {
            _fileDrag = true;
            if (screen) ShowDropScreen(files);
            try { FileDragEntered?.Invoke(); } catch (Exception ex) { Log.Error("FileDragEntered handler failed", ex); }
        }
        // The source app may name the files only after the first enter.
        else if (screen && enter && files.Length > 0 && _drop is { IsShown: true } d && d.FileCount == 0) ShowDropScreen(files);
        return !screen && FilesDropped is not null;
    }

    /// <summary>Shows the drop screen for <paramref name="files"/> (built on first use). It shows inside the panel, so it is seen once the panel opens.</summary>
    internal void ShowDropScreen(IReadOnlyList<string> files)
    {
        _leave?.Stop();
        EnsurePanelBuilt();
        if (_drop is null)
        {
            _drop = new DropScreen(Drops);
            _drop.Dropped += (target, paths) =>
            {
                _fileDrag = false;
                IsEditMode = false;
                try { target.Drop(paths); } catch (Exception ex) { Log.Error($"Drop target '{target.Id}' failed", ex); }
            };
            _drop.ShownChanged += _w.CoverPanel;
            _w.DropLayer.Children.Add(_drop);
        }
        _drop.Show(files);
    }

    internal void HideDropScreen() => _drop?.Hide();

    /// <summary>Smoke test: what the window reports for a file drag entering, and for one that ended without a drop.</summary>
    internal void FileDrag(string[] files) => OnFileDragOver(true, files);
    internal void FileDragEnd() { _fileDrag = false; HideDropScreen(); OnHoverLeave(); }
    internal DropScreen? DropView => _drop;

    bool CanAutoClose => _mode == ShellMode.Expanded && !_general.Pinned && !_w.HasKeyboard && _holds == 0 && !_vm.IsEditMode;

    void StartLeave(int? ms = null)
    {
        if (!CanAutoClose) return;
        Start(ref _leave, ms ?? _general.LeaveDelayMs, () =>
        {
            _fileDrag = false;
            if (!_hovering && CanAutoClose && !_w.IsPointerOver()) ClosePanel();
        });
    }

    void Start(ref DispatcherTimer? t, int ms, Action action)
    {
        if (t is null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Input);
            timer.Tick += (_, _) => { timer.Stop(); ((Action)timer.Tag!)(); };
            t = timer;
        }
        t.Stop();
        t.Interval = TimeSpan.FromMilliseconds(Math.Max(1, ms));
        t.Tag = action;
        t.Start();
    }

    void StopTimers() { _dwell?.Stop(); _leave?.Stop(); _hoverCollapse?.Stop(); }

    // ---------- game bar plumbing ----------

    internal void SetGameBarActive(bool active)
    {
        if (active == (_mode == ShellMode.GameBar)) return;
        if (active)
        {
            _wasExpandedBeforeGame = _mode == ShellMode.Expanded;
            StopTimers();
            IsEditMode = false;
            _w.DisableKeyboard();
            _w.EnterGameBar();
            _w.SetClickThrough(true);
            SetMode(ShellMode.GameBar);
        }
        else
        {
            _w.SetClickThrough(false);
            _w.ExitGameBar();
            SetMode(ShellMode.Collapsed);
            if (_wasExpandedBeforeGame && _general.Pinned) OpenPanel();
        }
    }

    internal void SetGameBarView(UIElement? view) => _w.SetGameBarView(view);
    internal void SetGameBarLyricsView(UIElement? view) => _w.SetGameBarLyricsView(view);
    internal void SetGameBarLyricsVisible(bool visible) => _w.SetGameBarLyricsVisible(visible);
    internal void SetGameBarLayout(double height, double opacity, double offsetX, double offsetY) => _w.SetGameBarLayout(height, opacity, offsetX, offsetY);
    public void AddHwndHook(HwndSourceHook hook) => _w.Source.AddHook(hook);

    // ---------- tabs ----------

    void EnsurePanelBuilt()
    {
        if (_built) return;
        _built = true;
        foreach (var action in QuickActions.Items.Reverse())
        {
            try { _w.PanelActions.Children.Insert(0, action.Factory()); }
            catch (Exception ex) { Log.Error($"Quick action '{action.Id}' failed", ex); }
        }
        var strip = _w.TabStrip;
        foreach (var t in OrderedTabs())
        {
            var id = t.Id;
            var label = TabNavLabel(t);
            var rb = new RadioButton
            {
                Style = (Style)Application.Current.FindResource("TabButton"),
                Content = label,
                ToolTip = label,
                GroupName = "tabs",
                Tag = id,
            };
            TabSlot.SetGlyph(rb, t.Glyph);
            System.Windows.Automation.AutomationProperties.SetAutomationId(rb, $"tab-{id}");
            System.Windows.Automation.AutomationProperties.SetName(rb, label);
            rb.Click += (_, _) => SelectTab(id);
            rb.Checked += (_, _) => SelectTab(id);
            strip.Children.Add(rb);
            _tabButtons[id] = rb;
            rb.Visibility = IsTabVisible(id) ? Visibility.Visible : Visibility.Collapsed;
        }
        RefreshLocalization();
        _tabs.Changed += UpdateTabBadges;
        UpdateTabBadges();
        SpaceTabs();
        SelectTab(IsTabVisible(_general.LastTab) ? _general.LastTab : "home");
        _w.WarmUpPanel();
        _w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, PrebuildNext);
    }

    /// <summary>Builds one remaining tab per idle slot; when all exist, lays the whole panel out once (inactive tabs are Hidden, so they get layout).</summary>
    void PrebuildNext()
    {
        var next = _tabs.Items.FirstOrDefault(t => !_tabViews.ContainsKey(t.Id));
        if (next is null) { if (_mode != ShellMode.Expanded) _w.WarmUpPanel(); return; }
        EnsureView(next);
        _w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, PrebuildNext);
    }

    Border EnsureView(TabDescriptor t)
    {
        if (_tabViews.TryGetValue(t.Id, out var slot)) return slot;
        FrameworkElement v;
        try { v = t.Factory(); }
        catch (Exception ex)
        {
            Log.Error($"Tab '{t.Id}' failed to build", ex);
            v = Placeholder.Create(Glyphs.Warning, t.Title, "This tab failed to load. See logs.");
        }
        // Shell-owned slot: the fade/slide transition never touches the module's own element.
        slot = new Border { Child = v, Visibility = Visibility.Hidden, RenderTransform = new TranslateTransform() };
        _tabViews[t.Id] = slot;
        _w.TabHost.Children.Add(slot);
        return slot;
    }

    public void SelectTab(string id)
    {
        if (!IsTabVisible(id)) return;
        var t = _tabs.Find(id);
        if (t is null) return;
        var slot = EnsureView(t);
        var changed = id != _activeTab || slot.Visibility != Visibility.Visible;
        if (id != _activeTab && _tabViews.TryGetValue(_activeTab, out var previous) && previous.IsKeyboardFocusWithin)
        {
            if (_w.HasKeyboard) Keyboard.Focus(_w); else Keyboard.ClearFocus();
        }
        foreach (var (k, el) in _tabViews) el.Visibility = k == id ? Visibility.Visible : Visibility.Hidden;
        if (_tabButtons.TryGetValue(id, out var rb) && rb.IsChecked != true) rb.IsChecked = true;
        _vm.ActiveTabTitle = TabNavLabel(t);
        if (changed && _mode == ShellMode.Expanded && Motion.Enabled) FadeIn(slot);
        _vm.IsHomeSelected = id == "home";
        if (id != "home") IsEditMode = false;
        _general.LastTab = id;
        if (id == _activeTab) return;
        _activeTab = id;
        TabChanged?.Invoke(id);
        if (_mode == ShellMode.Expanded && !_store.ReadOnly && slot.Child is IPanelKeyboardInput) { _w.EnableKeyboard(); FocusActiveInput(); }
    }

    void UpdateTabBadges()
    {
        foreach (var (id, rb) in _tabButtons)
        {
            var badge = false;
            try { badge = _tabs.Find(id)?.HasBadge?.Invoke() == true; }
            catch (Exception ex) { Log.Error($"Tab '{id}' HasBadge failed", ex); }
            TabSlot.SetHasBadge(rb, badge);
        }
    }

    /// <summary>Registered tabs in strip order: the saved order first, then the rest by their default Order.</summary>
    IEnumerable<TabDescriptor> OrderedTabs()
    {
        var byId = _tabs.Items.ToDictionary(t => t.Id);
        foreach (var id in _general.TabOrder)
            if (byId.Remove(id, out var t)) yield return t;
        foreach (var t in _tabs.Items)
            if (byId.ContainsKey(t.Id)) yield return t;
    }

    static string TabNavLabel(TabDescriptor t) => Loc.TabTitle(t.Id, t.Title);

    void RefreshLocalization()
    {
        if (!_w.Dispatcher.CheckAccess()) { _w.Dispatcher.BeginInvoke(RefreshLocalization); return; }
        _vm.DateText = DateTime.Now.ToString(Loc.T("panel.date_format"), UiCulture.Value);
        _w.EditBtn.ToolTip = Loc.T("panel.edit_layout");
        _w.PinBtn.ToolTip = Loc.T("panel.keep_open");
        _w.SettingsBtn.ToolTip = Loc.T("panel.settings");
        foreach (var (id, rb) in _tabButtons)
        {
            var label = Loc.TabTitle(id, _tabs.Find(id)?.Title ?? id);
            rb.Content = label;
            rb.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(rb, label);
        }
        if (_tabs.Find(_activeTab) is { } active)
            _vm.ActiveTabTitle = TabNavLabel(active);
        else
            _vm.ActiveTabTitle = Loc.TabTitle(_activeTab, _activeTab);
    }

    static int TabGroup(string id) => id switch
    {
        "home" or "agents" or "media" => 0,
        "clipboard" or "notes" or "bookmarks" or "ai" or "capture" or "search" => 1,
        _ => 2,
    };

    void SpaceTabs()
    {
        var strip = _w.TabStrip.Children;
        var buttons = strip.OfType<RadioButton>().ToList();
        strip.Clear();

        int? prevGroup = null;
        foreach (var rb in buttons)
        {
            var id = (string)rb.Tag;
            var visible = rb.Visibility == Visibility.Visible;
            if (visible && !_vm.IsEditMode)
            {
                var group = TabGroup(id);
                if (prevGroup is { } pg && pg != group)
                {
                    var sep = new Border
                    {
                        Tag = "nav-divider",
                        Height = 1,
                        Margin = new Thickness(6, 4, 6, 6),
                        IsHitTestVisible = false,
                    };
                    sep.SetResourceReference(Border.BackgroundProperty, "StrokeBrush");
                    strip.Add(sep);
                }
                prevGroup = group;
            }
            rb.Margin = new Thickness(0, 0, 0, 2);
            strip.Add(rb);
        }
    }

    /// <summary>Edit mode: moves tab <paramref name="id"/> into the slot held by <paramref name="targetId"/> and saves the order
    /// (ids of tabs that are gone, module off, keep their slot).</summary>
    internal void MoveTab(string id, string targetId)
    {
        var order = _general.TabOrder.ToList();
        foreach (var t in OrderedTabs()) if (!order.Contains(t.Id)) order.Add(t.Id);
        var from = order.IndexOf(id);
        var to = order.IndexOf(targetId);
        if (from < 0 || to < 0 || from == to) return;
        order.RemoveAt(from);
        order.Insert(to, id);
        _general.TabOrder = order;
        _store.Save("general", _general);
        var keyOrder = 1000;
        foreach (var t in OrderedTabs())
            if (_tabKeys.FirstOrDefault(k => k.Tab == t.Id).Key is { } key) _shortcuts.SetOrder(key, keyOrder++);

        var strip = _w.TabStrip.Children;
        var rb = _tabButtons[id];
        var slot = strip.IndexOf(_tabButtons[targetId]);
        strip.Remove(rb);
        strip.Insert(slot, rb);
        SpaceTabs();
    }

    static void FadeIn(Border slot)
    {
        var d = TimeSpan.FromMilliseconds(180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        slot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        ((TranslateTransform)slot.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6, 0, d) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    // ---------- settings reactions ----------

    CancellationTokenSource? _bgCts;
    System.Windows.Media.Imaging.BitmapSource? _bgBitmap;
    AnimatedBackdropController? _backdrop;
    PowerAndSessionWatcher? _power;
    bool _usingAnimatedBackdrop;

    void OnBackdropMotionChanged()
    {
        if (!_w.Dispatcher.CheckAccess()) { _w.Dispatcher.BeginInvoke(OnBackdropMotionChanged); return; }
        UpdateBackdropPlayback();
    }

    void OnBackdropFramePresented(WriteableBitmap? frame)
    {
        if (!_usingAnimatedBackdrop) return;
        _bgBitmap = frame;
        _w.SetBackground(frame, _general.BackgroundScope, _general.BackgroundFocalX, _general.BackgroundFocalY, _general.BackgroundScrimOpacity);
    }

    void UpdateBackdropPlayback()
    {
        if (_backdrop is null) return;
        if (!_w.Dispatcher.CheckAccess()) { _w.Dispatcher.BeginInvoke(UpdateBackdropPlayback); return; }

        var decision = MyIsland.Theme.BackdropMedia.BackdropPlaybackPolicy.Decide(new(
            HasMedia: _usingAnimatedBackdrop && _backdrop.HasMedia,
            IsAnimated: _backdrop.IsAnimated,
            IsExpanded: _mode == ShellMode.Expanded,
            IsGameBar: _mode == ShellMode.GameBar,
            Scope: _general.BackgroundScope,
            AnimateInPill: _general.AnimateBackgroundInPill,
            MotionEnabled: Motion.Enabled,
            IsSessionLocked: _power?.IsSessionLocked == true,
            IsSuspended: _power?.IsSuspended == true,
            IsBatterySaver: _power?.IsBatterySaver == true,
            IsOffscreen: _w.Offscreen));

        _backdrop.ApplyDecision(decision);
    }

    void DisposeBackdrop()
    {
        Motion.Changed -= OnBackdropMotionChanged;
        _bgCts?.Cancel();
        _bgCts?.Dispose();
        _bgCts = null;
        if (_power is not null)
        {
            _power.Changed -= UpdateBackdropPlayback;
            _power.Dispose();
            _power = null;
        }
        if (_backdrop is not null)
        {
            _backdrop.FramePresented -= OnBackdropFramePresented;
            _backdrop.Dispose();
            _backdrop = null;
        }
    }

    async Task RefreshBackgroundAsync()
    {
        _bgCts?.Cancel();
        _bgCts?.Dispose();
        var cts = _bgCts = new CancellationTokenSource();

        var path = _general.BackgroundImagePath;
        var hasFile = !string.IsNullOrWhiteSpace(path) && File.Exists(path);

        if (!hasFile)
        {
            _usingAnimatedBackdrop = false;
            _backdrop?.Clear();
            _bgBitmap = null;
            _w.SetBackground(null, _general.BackgroundScope, _general.BackgroundFocalX, _general.BackgroundFocalY, _general.BackgroundScrimOpacity);
            return;
        }

        // Route all potentially animated files (GIF, WebP, MP4) through the streaming Skia/MF pipeline.
        if (MyIsland.Theme.BackdropMedia.BackdropMediaProbe.IsPotentiallyAnimatedExtension(path))
        {
            _usingAnimatedBackdrop = true;

            if (_backdrop is null) return;
            var ok = await _backdrop.LoadAsync(
                path,
                _general.BackgroundBlur,
                _general.BackgroundFocalX,
                _general.BackgroundFocalY,
                offscreen: _w.Offscreen,
                ct: cts.Token);

            if (cts.IsCancellationRequested) return;
            if (!ok)
            {
                _usingAnimatedBackdrop = false;
                _bgBitmap = null;
                _w.SetBackground(null, _general.BackgroundScope, _general.BackgroundFocalX, _general.BackgroundFocalY, _general.BackgroundScrimOpacity);
                return;
            }

            _bgBitmap = _backdrop.TargetBitmap;
            _w.SetBackground(_bgBitmap, _general.BackgroundScope, _general.BackgroundFocalX, _general.BackgroundFocalY, _general.BackgroundScrimOpacity);
            UpdateBackdropPlayback();
            return;
        }

        // Static image (PNG/JPG/BMP): zero decoder retained in memory.
        _usingAnimatedBackdrop = false;
        _backdrop?.Clear();
        var bmp = await ThemeManager.BakeBackgroundAsync(path, _general.BackgroundBlur, cts.Token);
        if (cts.IsCancellationRequested) return;
        _bgBitmap = bmp;
        _w.SetBackground(_bgBitmap, _general.BackgroundScope, _general.BackgroundFocalX, _general.BackgroundFocalY, _general.BackgroundScrimOpacity);
    }

    void OnSetting(object? s, PropertyChangedEventArgs e)
    {
        _store.Save("general", _general);
        switch (e.PropertyName)
        {
            case nameof(GeneralSettings.Language): Loc.SetLanguage(_general.Language); break;
            case nameof(GeneralSettings.UiScale): _w.SetUiScale(_general.UiScale); break;
            case nameof(GeneralSettings.MonitorIndex): _w.SetMonitor(_general.MonitorIndex); break;
            case nameof(GeneralSettings.AccentColor) or nameof(GeneralSettings.Theme)
                or nameof(GeneralSettings.VisualPreset) or nameof(GeneralSettings.UseWindowsAccent)
                or nameof(GeneralSettings.AdaptiveAlbumAccent):
                ThemeManager.Apply(_general);
                _w.RefreshBackgroundTheme();
                break;
            case nameof(GeneralSettings.BackgroundImagePath):
                ThemeManager.Apply(_general);
                _ = RefreshBackgroundAsync();
                break;
            case nameof(GeneralSettings.BackgroundBlur):
                if (_usingAnimatedBackdrop)
                    _backdrop?.UpdateVisualParams(_general.BackgroundBlur, _general.BackgroundFocalX, _general.BackgroundFocalY);
                else
                    _ = RefreshBackgroundAsync();
                break;
            case nameof(GeneralSettings.BackgroundScope) or nameof(GeneralSettings.BackgroundFocalX)
                or nameof(GeneralSettings.BackgroundFocalY) or nameof(GeneralSettings.BackgroundScrimOpacity):
                if (e.PropertyName == nameof(GeneralSettings.BackgroundScope))
                {
                    ThemeManager.Apply(_general);
                    UpdateBackdropPlayback();
                }
                if (_usingAnimatedBackdrop)
                    _backdrop?.UpdateVisualParams(_general.BackgroundBlur, _general.BackgroundFocalX, _general.BackgroundFocalY);
                _w.SetBackground(_bgBitmap, _general.BackgroundScope, _general.BackgroundFocalX, _general.BackgroundFocalY, _general.BackgroundScrimOpacity);
                break;
            case nameof(GeneralSettings.AnimateBackgroundInPill):
                UpdateBackdropPlayback();
                break;
            case nameof(GeneralSettings.IslandStyle):
                _dwell?.Stop();
                _hoverCollapse?.Stop();
                _w.SetIslandStyle(_general.IslandStyle);
                break;
            case nameof(GeneralSettings.ReduceMotion): Motion.Refresh(_general.ReduceMotion); break;
            case nameof(GeneralSettings.ProfileName) or nameof(GeneralSettings.ProfileImagePath): LoadProfile(); break;
            case nameof(GeneralSettings.StartWithWindows): if (!_store.ReadOnly) Autostart.Set(_general.StartWithWindows); break; // never in a snapshot run
            case nameof(GeneralSettings.OpenOn): if (OpensOnClick && !_fileDrag) _dwell?.Stop(); break; // a file drag still opens after the dwell
            case nameof(GeneralSettings.Pinned):
                if (_general.Pinned) _leave?.Stop();
                else if (!_hovering) StartLeave();
                break;
        }
    }

    const int WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

    nint SettingsHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Native.WM_SETTINGCHANGE)
        {
            Motion.Refresh(_general.ReduceMotion);
            if (_general.Theme == ThemeChoice.System && lParam != 0 &&
                System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
            {
                ThemeManager.Apply(_general);
                _w.RefreshBackgroundTheme();
            }
        }
        else if (msg == WM_DWMCOLORIZATIONCOLORCHANGED && _general.UseWindowsAccent)
        {
            ThemeManager.Apply(_general);
        }
        return 0;
    }

    void LoadProfile()
    {
        var name = _general.ProfileName?.Trim() ?? "";
        _vm.ProfileInitial = name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
        _vm.ProfileImage = null;
        var p = _general.ProfileImagePath;
        if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(p);
            bmp.DecodePixelWidth = 96;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            _vm.ProfileImage = bmp;
        }
        catch (Exception ex) { Log.Warn("Profile image unreadable", ex); }
    }
}
