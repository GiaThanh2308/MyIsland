using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Interop;

namespace MyIsland.Shell;

/// <summary>
/// The overlay window. Fixed size (max panel bounds), top-center of the chosen monitor; transparent pixels are hit-test transparent.
/// Per frame during open/close only the Surface size, corner radius and two opacities change; content is never re-measured.
/// Nothing runs while idle: the Rendering hook exists only during an animation.
/// </summary>
public partial class NotchWindow : Window
{
    public const double WinW = 904, WinH = 480, PanelW = 864, PanelH = 430, PillH = 38, PillR = 16, PanelR = Theme.PanelMetrics.Radius;
    public const double DynamicIslandTopGap = 8, DynamicIslandPillR = 22, DynamicIslandPanelR = 26, CompactMinW = 220, CompactMaxW = 320;
    public const double MorphMinW = 230, MorphMaxW = 390, MorphMinH = 58, MorphCornerR = 22;
    public const int CompactWidthMin = 140, CompactWidthMax = 520;
    public const int ExpandedWidthMin = 260, ExpandedWidthMax = 880;
    public const int MorphWidthMin = 200, MorphWidthMax = 600;
    public const int PeekWidthMin = 180, PeekWidthMax = 880;
    public const int PillWidthStep = 10;
    public const double DropPanelMinW = 360, DropPanelDefaultW = 540;
    public const double MinUiScale = 0.85, MaxUiScale = 1.20, UiScaleStep = 0.05;
    const double OpenMs = 220, CloseMs = 160, DropOpenMs = 240, DropCloseMs = 170, MorphExpandMs = 220, MorphCollapseMs = 170, MorphResizeMs = 180, SafeSideMargin = 12, SafeBottomMargin = 12;

    nint _hwnd, _prevForeground;
    HwndSource _src = null!;
    bool _kb, _gameBar, _pillDirty, _pillExact, _hoverExpanded, _panelMatchExpanded;
    IslandStyle _islandStyle = IslandStyle.DynamicIsland;
    int _monitorIndex, _compactPillWidth, _expandedPillWidth, _morphAlertWidth, _peekPillWidth;
    readonly ConditionalWeakTable<TextBlock, BoxedDouble> _savedMaxWidths = new();
    sealed class BoxedDouble(double value) { public double Value { get; } = value; }
    double _offX, _offY, _gameH = 22, _gameOpacity = 0.7, _shift, _notchX, _uiScale = 1.0, _effectiveUiScale = 1.0;
    double _lastExpandedPillW, _activePanelW = PanelW, _activePanelH = PanelH, _activePanelScale = 1.0;
    MonitorInfo _mon = new(0, default, true, 1);

    internal bool PanelMatchExpanded => _panelMatchExpanded;
    internal double EffectivePanelWidth => _activePanelW;
    internal double EffectivePanelHeight => _activePanelH;
    internal double EffectivePanelScale => _activePanelScale;
    double EffectiveDynamicIslandPanelR => _panelMatchExpanded ? Math.Max(18, Math.Round(DynamicIslandPanelR * _activePanelScale)) : DynamicIslandPanelR;
    double EffectiveNotchPanelR => _panelMatchExpanded ? Math.Max(14, Math.Round(PanelR * _activePanelScale)) : PanelR;

    void ComputePanelTargets()
    {
        if (!_panelMatchExpanded)
        {
            _activePanelW = PanelW;
            _activePanelH = PanelH;
            _activePanelScale = 1.0;
            return;
        }
        var maxW = Math.Min(PanelW, WinW - SafeSideMargin * 2);
        var rawW = _expandedPillWidth > 0 ? _expandedPillWidth : (_lastExpandedPillW > 0 ? _lastExpandedPillW : DropPanelDefaultW);
        var w = Math.Clamp(Math.Round(rawW), DropPanelMinW, maxW);
        var s = w / PanelW;
        _activePanelW = w;
        _activePanelH = Math.Round(PanelH * s);
        _activePanelScale = s;
    }

    void ApplyPanelScale()
    {
        var borderV = _islandStyle == IslandStyle.DynamicIsland ? 2.0 : 1.0;
        var scale = _panelMatchExpanded ? Math.Max(0.2, Math.Min((_activePanelW - 2) / PanelW, (_activePanelH - borderV) / PanelH)) : 1.0;
        if (Math.Abs(PanelScale.ScaleX - scale) > 0.0005) PanelScale.ScaleX = scale;
        if (Math.Abs(PanelScale.ScaleY - scale) > 0.0005) PanelScale.ScaleY = scale;
    }

    internal void SetPanelMatchExpanded(bool enabled)
    {
        if (_panelMatchExpanded == enabled) return;
        _panelMatchExpanded = enabled;
        ComputePanelTargets();
        ApplyPanelScale();
        if (_gameBar) return;
        if (_open > 0.5 && !_animating)
        {
            Surface.Width = _activePanelW;
            Surface.Height = _activePanelH;
            ApplyChrome();
            ClampShift();
            UpdateBackgroundClipAndLayout();
            Place();
        }
    }

    public static int ClampPillWidth(int width, int min, int max)
    {
        if (width <= 0) return 0;
        var snapped = (int)Math.Round(width / (double)PillWidthStep) * PillWidthStep;
        return Math.Clamp(snapped, min, max);
    }

    public static double ClampUiScale(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale)) return 1.0;
        var snapped = Math.Round(scale / UiScaleStep) * UiScaleStep;
        return Math.Clamp(Math.Round(snapped, 2), MinUiScale, MaxUiScale);
    }

    internal readonly record struct ScaledFrame(double EffectiveScale, double WindowWidthDip, double WindowHeightDip, double SideMarginDip, double BottomMarginDip);

    internal readonly record struct MorphBounds(double WidthDip, double HeightDip, double SideMarginDip, double BottomMarginDip, double CornerRadiusDip);

    internal static MorphBounds ComputeMorphAlertBounds(double desiredW, double desiredH, double uiScale, double monitorDipW, double monitorDipH, IslandStyle style = IslandStyle.DynamicIsland)
    {
        var topGap = style == IslandStyle.DynamicIsland ? DynamicIslandTopGap : 0;
        var frame = ComputeScaledFrame(uiScale, monitorDipW, monitorDipH, topGap);
        var eff = frame.EffectiveScale;
        var maxLocalW = WinW - SafeSideMargin * 2;
        var maxLocalH = WinH - topGap - SafeBottomMargin;
        var w = Math.Clamp(Math.Ceiling(desiredW), MorphMinW, Math.Min(MorphMaxW, maxLocalW));
        var h = Math.Clamp(Math.Ceiling(desiredH), MorphMinH, maxLocalH);
        var sideMargin = (frame.WindowWidthDip - w * eff) / 2.0;
        var bottomMargin = frame.WindowHeightDip - (topGap + h) * eff;
        return new MorphBounds(w * eff, h * eff, sideMargin, bottomMargin, MorphCornerR * eff);
    }

    internal static ScaledFrame ComputeScaledFrame(double requestedScale, double monitorDipWidth, double monitorDipHeight, double topGapDip = DynamicIslandTopGap)
    {
        var scale = ClampUiScale(requestedScale);
        var rawW = Math.Ceiling(WinW * scale);
        var rawH = Math.Ceiling(WinH * scale);
        var clampedW = monitorDipWidth > 0 ? Math.Min(rawW, Math.Floor(monitorDipWidth)) : rawW;
        var clampedH = monitorDipHeight > 0 ? Math.Min(rawH, Math.Floor(monitorDipHeight)) : rawH;
        var effScale = scale;
        if (clampedW < rawW && WinW > 0) effScale = Math.Min(effScale, clampedW / WinW);
        if (clampedH < rawH && WinH > 0) effScale = Math.Min(effScale, clampedH / WinH);
        effScale = Math.Max(0.5, effScale);
        var winW = Math.Ceiling(WinW * effScale);
        var winH = Math.Ceiling(WinH * effScale);
        var sideMargin = (winW - PanelW * effScale) / 2.0;
        var bottomMargin = winH - (topGapDip + PanelH) * effScale;
        return new ScaledFrame(effScale, winW, winH, sideMargin, bottomMargin);
    }

    // Animation state. Frames come from CompositionTarget.Rendering (vsync paced), de-duplicated by RenderingTime because the
    // event fires several times per frame for layered windows. The hook exists only while an animation runs. Measured on a
    // 144 Hz display: about 95 fps average; each frame re-renders the whole layered surface (roughly 5 ms of CPU).
    enum AnimMode { None, OpenClose, Morph }
    bool _animating, _islandHovered, _morphActive;
    AnimMode _animMode;
    double _open, _from, _to, _durMs, _pillW = 260, _openFromW = 260, _openFromH = PillH;
    double _morph, _morphTo, _morphW = MorphMinW, _morphH = MorphMinH, _morphFromW = 260, _morphFromH = PillH, _morphFromR = DynamicIslandPillR;
    long _t0, _countdownTotalMs;
    TimeSpan _lastFrame;

    public NotchWindow()
    {
        InitializeComponent();
        Surface.MouseEnter += (_, _) => { SurfaceHoverEntered?.Invoke(); HoverEntered?.Invoke(); UpdateIslandHover(); };
        Surface.MouseLeave += (_, _) => { SurfaceHoverLeft?.Invoke(); HoverLeft?.Invoke(); UpdateIslandHover(); };
        Glance.MouseEnter += (_, _) => { if (!IsGlanceHoverOpenSuppressed()) HoverEntered?.Invoke(); UpdateIslandHover(); };
        Glance.MouseLeave += (_, _) => { HoverLeft?.Invoke(); UpdateIslandHover(); };
        // Bubbling KeyDown: an open ComboBox or menu gets Esc first.
        KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled) { EscPressed?.Invoke(); e.Handled = true; } };
        Deactivated += (_, _) => { if (_kb) { DisableKeyboard(); KeyboardFocusLost?.Invoke(); } };
        Glance.IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue && Motion.Enabled)
                Glance.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
        };
        Surface.SizeChanged += (_, _) => { ClampShift(); UpdateBackgroundClipAndLayout(); };
        BgHost.SizeChanged += (_, _) => UpdateBackgroundClipAndLayout();
        MorphAlertLayer.SizeChanged += (_, _) => UpdateBackgroundClipAndLayout();
        Glance.SizeChanged += (_, _) => ClampShift();
        GameBarLyrics.SizeChanged += (_, _) => ClampShift();
        BgHost.Clip = _bgClip;
        MorphAlertLayer.Clip = _morphClip;
        Motion.Changed += OnMotionChanged;
        Closed += (_, _) => { Motion.Changed -= OnMotionChanged; StopAnimation(); StopMorphCountdownAnimation(); };
        // OLE drag: mouse events are suspended during a drag, so the drag events stand in for hover. The preview (tunneling) events
        // reach the surface even when a child (a drop screen tile) handles the drag, so hover keeping never depends on who takes it.
        Surface.PreviewDragEnter += (_, e) => OnDragAlive(e, enter: true);
        Surface.PreviewDragOver += (_, e) => OnDragAlive(e, enter: false);
        Surface.DragEnter += (_, e) => OnDragEffects(e);
        Surface.DragOver += (_, e) => OnDragEffects(e);
        Surface.DragLeave += (_, _) =>
        {
            DragLeft?.Invoke();
            // Leaving one child for another raises DragLeave too: the drag only ended if no drag event follows soon.
            _dragGone ??= NewDragGoneTimer();
            _dragGone.Stop();
            _dragGone.Start();
        };
        Surface.AddHandler(DragDrop.DropEvent, new DragEventHandler((_, e) =>
        {
            _dragGone?.Stop();
            if (!e.Handled && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                e.Handled = true;
                if (_dragAccepted) FilesDropped?.Invoke(files);
            }
            DragEnded?.Invoke();
        }), handledEventsToo: true);
    }

    System.Windows.Threading.DispatcherTimer? _dragGone;
    bool _dragAccepted;

    System.Windows.Threading.DispatcherTimer NewDragGoneTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(150) };
        t.Tick += (_, _) => { t.Stop(); DragEnded?.Invoke(); };
        return t;
    }

    void OnEditAction(object sender, RoutedEventArgs e) { }
    void OnPinAction(object sender, RoutedEventArgs e) { }

    public nint Hwnd => _hwnd;
    public HwndSource Source => _src;
    public bool IsGameBar => _gameBar;
    public bool HasKeyboard => _kb;
    public nint MonitorHandle { get; private set; }

    public event Action? HoverEntered, HoverLeft, SurfaceHoverEntered, SurfaceHoverLeft, EscPressed, KeyboardFocusLost, DragLeft;
    public event Action<bool>? IslandHoverChanged;
    public bool IsIslandHovered => _islandHovered;
    internal IslandStyle CurrentIslandStyle => _islandStyle;
    internal bool IsHoverExpanded => _hoverExpanded;
    internal bool IsMorphAlertActive => _morphActive;
    internal double PillWidth => _pillW;
    internal double MorphWidth => _morphW;
    internal double MorphHeight => _morphH;
    internal double SurfaceTopOffset => _gameBar ? 0 : (_islandStyle == IslandStyle.DynamicIsland ? DynamicIslandTopGap : 0);
    internal double GlanceTopOffset => SurfaceTopOffset + PillH + 6;
    internal bool IsCompactDynamicIsland => !_gameBar && _islandStyle == IslandStyle.DynamicIsland && !_hoverExpanded && !_morphActive && PeekStrip.Visibility != Visibility.Visible;

    void UpdateIslandHover()
    {
        var hovered = Surface.IsMouseOver || Glance.IsMouseOver;
        if (hovered == _islandHovered) return;
        _islandHovered = hovered;
        IslandHoverChanged?.Invoke(hovered);
    }

    bool IsGlanceHoverOpenSuppressed()
    {
        foreach (FrameworkElement item in GlanceStrip.Children)
        {
            if (item.Visibility != Visibility.Visible) continue;
            var inner = item is Border b && b.Child is FrameworkElement fe ? fe : item;
            if (Modules.GlanceSlot.GetSuppressHoverOpen(inner)) return true;
        }
        return false;
    }
    /// <summary>File drag over the surface (any element): true on an enter, and the dragged paths (empty when the source does not say).
    /// The handler returns whether a drop on an element that does not take it itself goes to <see cref="FilesDropped"/>.</summary>
    public event Func<bool, string[], bool>? FileDragOver;
    public event Action<string[]>? FilesDropped;
    /// <summary>The drag left the window (after a short debounce), was cancelled, or dropped.</summary>
    public event Action? DragEnded;
    /// <summary>The drop screen's place: over the header and the tabs.</summary>
    public Grid DropLayer => DropHost;

    /// <summary>Hides the header and the tabs (laid out, not rendered or announced) while the drop screen covers them.</summary>
    public void CoverPanel(bool cover)
    {
        foreach (UIElement child in PanelLayer.Children)
            if (child != DropHost) child.Visibility = cover ? Visibility.Hidden : Visibility.Visible;
    }

    void OnDragAlive(DragEventArgs e, bool enter)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        _dragGone?.Stop();
        var files = e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];
        _dragAccepted = FileDragOver?.Invoke(enter, files) == true;
    }

    void OnDragEffects(DragEventArgs e)
    {
        if (e.Handled) return;
        e.Effects = _dragAccepted && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy | DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Creates the HWND (without showing) and applies the extended styles. Call once, before Show().</summary>
    public void InitHandle()
    {
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        _src = HwndSource.FromHwnd(_hwnd)!;
        _src.AddHook(WndProc);
        // WS_EX_LAYERED comes from AllowsTransparency; topmost is applied through SetWindowPos (Topmost="True").
        SetExStyle(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, 0);
    }

    void SetExStyle(long add, long remove)
    {
        var s = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, (nint)((s | add) & ~remove));
    }

    const int WM_NCHITTEST = 0x0084;
    const nint HTTRANSPARENT = -1;

    nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_DPICHANGED:
            case Native.WM_DISPLAYCHANGE:
                // WPF applies its own suggested rect first; re-anchor afterwards.
                Dispatcher.BeginInvoke(DispatcherPriority.Send, () => { Reposition(); ReassertTopmost(); });
                break;
            case Native.WM_MOUSEACTIVATE when !_kb:
                handled = true;
                return 3; // MA_NOACTIVATE
            case WM_NCHITTEST when !_gameBar && !Offscreen:
                int sx = (short)(lParam.ToInt64() & 0xFFFF);
                int sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (!IsScreenPointInElement(Surface, sx, sy) && !IsScreenPointInElement(Glance, sx, sy))
                {
                    handled = true;
                    return HTTRANSPARENT;
                }
                break;
        }
        return 0;
    }

    static bool IsScreenPointInElement(FrameworkElement el, int sx, int sy)
    {
        if (!el.IsVisible || el.ActualWidth <= 0 || el.ActualHeight <= 0) return false;
        try
        {
            var p = el.PointFromScreen(new Point(sx, sy));
            return p.X >= 0 && p.Y >= 0 && p.X <= el.ActualWidth && p.Y <= el.ActualHeight;
        }
        catch { return false; }
    }

    public void ReassertTopmost() =>
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

    /// <summary>Re-reads the chosen monitor, applies UiScale, then anchors the window on it (see <see cref="Place"/>).</summary>
    public void Reposition()
    {
        _mon = Monitors.Get(_monitorIndex);
        MonitorHandle = _mon.Handle;
        ApplyUiScale();
        Place();
    }

    internal double EffectiveUiScale => _effectiveUiScale;
    internal double ScaledWinW => Math.Ceiling(WinW * _effectiveUiScale);
    internal double ScaledWinH => Math.Ceiling(WinH * _effectiveUiScale);

    public void SetUiScale(double scale)
    {
        var clamped = ClampUiScale(scale);
        if (Math.Abs(_uiScale - clamped) < 0.0001) return;
        _uiScale = clamped;
        Reposition();
        UpdateBackgroundClipAndLayout();
    }

    void ApplyUiScale()
    {
        var monDipW = _mon.Bounds.Width > 0 ? _mon.Bounds.Width / _mon.Scale : 0;
        var monDipH = _mon.Bounds.Height > 0 ? _mon.Bounds.Height / _mon.Scale : 0;
        var frame = ComputeScaledFrame(_uiScale, monDipW, monDipH, SurfaceTopOffset);
        _effectiveUiScale = frame.EffectiveScale;
        RootScale.ScaleX = _effectiveUiScale;
        RootScale.ScaleY = _effectiveUiScale;
        Width = frame.WindowWidthDip;
        Height = frame.WindowHeightDip;
    }

    /// <summary>
    /// Anchors the scaled window at the top of the monitor (full monitor bounds, physical pixels), centered plus the
    /// sideways offset: the game bar's offsets in game bar mode, the notch offset otherwise. Whatever the monitor edge
    /// prevents is applied as a shift of the surface inside the window, so the pill and the bar can reach the corners.
    /// </summary>
    void Place()
    {
        var m = _mon;
        var s = m.Scale;
        var monDipW = m.Bounds.Width > 0 ? m.Bounds.Width / s : 0;
        var monDipH = m.Bounds.Height > 0 ? m.Bounds.Height / s : 0;
        var frame = ComputeScaledFrame(_uiScale, monDipW, monDipH, SurfaceTopOffset);
        _effectiveUiScale = frame.EffectiveScale;
        RootScale.ScaleX = _effectiveUiScale;
        RootScale.ScaleY = _effectiveUiScale;
        int w = (int)Math.Round(frame.WindowWidthDip * s), h = (int)Math.Round(frame.WindowHeightDip * s);
        if (m.Bounds.Width > 0) w = Math.Min(w, m.Bounds.Width);
        if (m.Bounds.Height > 0) h = Math.Min(h, m.Bounds.Height);
        double ox = _gameBar ? _offX : _notchX;
        double oy = _gameBar ? (_offY > 0 ? _offY : (_islandStyle == IslandStyle.DynamicIsland ? DynamicIslandTopGap : 0)) : 0;
        var center = m.Bounds.Left + m.Bounds.Width / 2.0 + ox * s;
        var x = Math.Clamp((int)Math.Round(center - w / 2.0), m.Bounds.Left, Math.Max(m.Bounds.Left, m.Bounds.Right - w));
        var y = m.Bounds.Top + Math.Clamp((int)Math.Round(oy * s), 0, Math.Max(0, m.Bounds.Height - (int)Math.Round(_gameH * _effectiveUiScale * s)));
        _shift = (center - (x + w / 2.0)) / s;
        ClampShift();
        if (_hwnd == 0) return;
        if (Offscreen) { x = -20000; y = 0; }
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, w, h, Native.SWP_NOACTIVATE);
    }

    /// <summary>The open panel gets less room than the pill, so it stays on screen wherever the pill was.</summary>
    void ClampShift()
    {
        var localShift = _shift / Math.Max(0.5, _effectiveUiScale);
        SurfaceShift.X = Fit(localShift, Surface.ActualWidth * SurfaceSquash.ScaleX);
        GlanceShift.X = _gameBar ? 0 : Fit(localShift, Glance.ActualWidth);
        GameBarLyricsShift.X = _gameBar ? Fit(localShift, GameBarLyrics.ActualWidth) : 0;
    }

    static double Fit(double shift, double width) { var room = Math.Max(0, (WinW - width) / 2); return Math.Clamp(shift, -room, room); }

    /// <summary>The surface's settled rectangle in window DIPs, as the pill or as the open panel, whichever is shown now.</summary>
    internal Rect SettledFrame(bool open)
    {
        double w = open ? _activePanelW : _pillW, h = open ? _activePanelH : PillH;
        var eff = _effectiveUiScale;
        return new Rect((Root.ActualWidth - w * eff) / 2 + Fit(_shift / eff, w) * eff, SurfaceTopOffset * eff, w * eff, h * eff);
    }

    public void SetMonitor(int index) { _monitorIndex = index; Reposition(); }

    // ---------- sideways offset (NotchNudge) ----------

    /// <summary>Monitor scale (physical pixels per DIP).</summary>
    public double Scale => _mon.Scale;

    /// <summary>Horizontal center of the monitor, in physical pixels.</summary>
    public double CenterPx => _mon.Bounds.Left + _mon.Bounds.Width / 2.0;

    /// <summary>The farthest the collapsed pill can go from the monitor center, in DIPs.</summary>
    public double MaxNotchX => Math.Max(0, (_mon.Bounds.Width / _mon.Scale - _pillW * _effectiveUiScale) / 2);

    /// <summary>Moves the notch sideways (DIPs from the monitor center; beyond <see cref="MaxNotchX"/> means flush with that edge).
    /// <paramref name="squash"/> stretches the pill horizontally (1 = none).</summary>
    public void SetNotchX(double x, double squash = 1)
    {
        _notchX = x;
        SurfaceSquash.ScaleX = squash;
        SurfaceSquash.ScaleY = 1 / squash;
        if (!_gameBar) Place();
    }

    /// <summary>True when the pointer is over the pill/panel right now (asks the OS: WPF hover state is stale after a drag).</summary>
    public bool IsPointerOver()
    {
        if (!Native.GetCursorPos(out var pt) || !IsVisible) return false;
        var p = Surface.PointFromScreen(new Point(pt.X, pt.Y));
        return p.X >= 0 && p.Y >= 0 && p.X < Surface.ActualWidth && p.Y < Surface.ActualHeight;
    }

    // ---------- keyboard focus (WS_EX_NOACTIVATE toggle) ----------

    /// <summary>Makes the window activatable and takes the foreground so text input and Esc work.</summary>
    public void EnableKeyboard()
    {
        if (_kb) return;
        _kb = true;
        var fg = Native.GetForegroundWindow();
        _prevForeground = fg == _hwnd ? 0 : fg;
        SetExStyle(0, Native.WS_EX_NOACTIVATE);
        Native.SetForegroundWindow(_hwnd);
        Activate();
    }

    /// <summary>Back to non-activating. If we still own the foreground, hand it back to the app that had it.</summary>
    public void DisableKeyboard()
    {
        if (!_kb) return;
        _kb = false;
        SetExStyle(Native.WS_EX_NOACTIVATE, 0);
        if (_prevForeground != 0 && Native.GetForegroundWindow() == _hwnd && Native.IsWindowVisible(_prevForeground))
            Native.SetForegroundWindow(_prevForeground);
        _prevForeground = 0;
    }

    public void SetClickThrough(bool on)
    {
        if (on) SetExStyle(Native.WS_EX_TRANSPARENT, 0);
        else SetExStyle(0, Native.WS_EX_TRANSPARENT);
    }

    const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    const uint WDA_NONE = 0x0, WDA_EXCLUDEFROMCAPTURE = 0x11;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmFlush();

    internal void SetCaptureHidden(bool hidden)
    {
        if (_hwnd == 0 || Offscreen) return;
        ShowWindow(_hwnd, hidden ? SW_HIDE : SW_SHOWNOACTIVATE);
        if (hidden) DwmFlush();
        else ReassertTopmost();
    }

    internal void SetExcludeFromCapture(bool exclude)
    {
        if (_hwnd == 0 || Offscreen) return;
        SetWindowDisplayAffinity(_hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
    }

    // ---------- pill sizing & Dynamic Island 3-state chrome ----------

    internal void SetPillWidths(int compactWidth, int expandedWidth, int morphWidth, int peekWidth)
    {
        var c = ClampPillWidth(compactWidth, CompactWidthMin, CompactWidthMax);
        var ex = ClampPillWidth(expandedWidth, ExpandedWidthMin, ExpandedWidthMax);
        var m = ClampPillWidth(morphWidth, MorphWidthMin, MorphWidthMax);
        var p = ClampPillWidth(peekWidth, PeekWidthMin, PeekWidthMax);
        if (c == _compactPillWidth && ex == _expandedPillWidth && m == _morphAlertWidth && p == _peekPillWidth) return;

        var compactReset = c == 0 && _compactPillWidth != 0;
        var expandedReset = ex == 0 && _expandedPillWidth != 0;
        _compactPillWidth = c;
        _expandedPillWidth = ex;
        _morphAlertWidth = m;
        _peekPillWidth = p;

        if (compactReset) RestoreCompactContentDefaults();
        if (expandedReset) RestoreExpandedContentDefaults();
        if (p == 0) PeekText.MaxWidth = 320;

        if (_gameBar) return;
        if (_morphActive && _open == 0 && MorphAlertHost.Content is FrameworkElement mc)
        {
            (_morphW, _morphH) = MeasureMorphAlert(mc);
            if (!_animating)
            {
                Surface.Width = _morphW;
                Surface.Height = _morphH;
                ClampShift();
                UpdateBackgroundClipAndLayout();
                Place();
            }
        }
        else if (_panelMatchExpanded && _open > 0.5 && !_animating)
        {
            ComputePanelTargets();
            ApplyPanelScale();
            Surface.Width = _activePanelW;
            Surface.Height = _activePanelH;
            ApplyChrome();
            ClampShift();
            UpdateBackgroundClipAndLayout();
            Place();
        }
        else if (_open == 0 && !_animating && !_morphActive && _morph == 0)
        {
            _pillW = MeasurePill();
            SetCollapsedWidth(_pillW, animate: false);
            Place();
        }
    }

    double MeasurePill()
    {
        var maxPill = WinW - SafeSideMargin * 2;
        if (PeekStrip.Visibility == Visibility.Visible)
        {
            if (_peekPillWidth > 0)
            {
                var w = Math.Clamp(_peekPillWidth, PeekWidthMin, maxPill);
                PeekStrip.MinWidth = 0;
                PeekText.MaxWidth = Math.Max(40, w - 76);
                return w;
            }
            PeekText.MaxWidth = 320;
            PeekStrip.Measure(new Size(double.PositiveInfinity, PillH));
            return Math.Min(Math.Ceiling(PeekStrip.DesiredSize.Width / 4) * 4 + 2, maxPill);
        }
        if (CompactPillStrip.Visibility == Visibility.Visible)
        {
            if (_compactPillWidth > 0)
            {
                var w = Math.Clamp(_compactPillWidth, CompactWidthMin, Math.Min(CompactWidthMax, maxPill));
                ApplyCompactContentBounds(w);
                return w;
            }
            RestoreCompactContentDefaults();
            CompactPillStrip.Measure(new Size(double.PositiveInfinity, PillH));
            return Math.Clamp(Math.Ceiling(CompactPillStrip.DesiredSize.Width / 4) * 4 + 2, CompactMinW, CompactMaxW);
        }
        if (_expandedPillWidth > 0)
        {
            var w = Math.Clamp(_expandedPillWidth, ExpandedWidthMin, Math.Min(ExpandedWidthMax, maxPill));
            _lastExpandedPillW = w;
            ApplyExpandedContentBounds(w);
            return w;
        }
        RestoreExpandedContentDefaults();
        PillStrip.Measure(new Size(double.PositiveInfinity, PillH));
        var measured = Math.Min(Math.Ceiling(PillStrip.DesiredSize.Width / 4) * 4 + 2, maxPill);
        if (measured > 0) _lastExpandedPillW = measured;
        return measured;
    }

    void RememberMaxWidth(TextBlock tb)
    {
        if (!_savedMaxWidths.TryGetValue(tb, out _))
            _savedMaxWidths.Add(tb, new BoxedDouble(tb.MaxWidth));
    }

    void RestoreMaxWidthsIn(DependencyObject root)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && _savedMaxWidths.TryGetValue(tb, out var orig))
            {
                if (Math.Abs(tb.MaxWidth - orig.Value) > 0.5) tb.MaxWidth = orig.Value;
                _savedMaxWidths.Remove(tb);
            }
            RestoreMaxWidthsIn(child);
        }
    }

    static void FindTrimmedTextBlocks(DependencyObject root, List<TextBlock> result)
    {
        if (root is UIElement el && el.Visibility != Visibility.Visible) return;
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && tb.Visibility == Visibility.Visible && tb.TextTrimming != TextTrimming.None)
                result.Add(tb);
            else
                FindTrimmedTextBlocks(child, result);
        }
    }

    void RestoreCompactContentDefaults()
    {
        if (CompactPillStrip.Margin != new Thickness(16, 0, 16, 0))
            CompactPillStrip.Margin = new Thickness(16, 0, 16, 0);
        if (CompactPillStrip.ColumnDefinitions.Count > 1 && Math.Abs(CompactPillStrip.ColumnDefinitions[1].Width.Value - 16) > 0.5)
            CompactPillStrip.ColumnDefinitions[1].Width = new GridLength(16);
        RestoreMaxWidthsIn(CompactLeftHost);
    }

    void ApplyCompactContentBounds(double pillW)
    {
        double sidePad = pillW < 220 ? 12 : 16;
        double gap = pillW < 220 ? 8 : 16;
        CompactPillStrip.Margin = new Thickness(sidePad, 0, sidePad, 0);
        if (CompactPillStrip.ColumnDefinitions.Count > 1)
            CompactPillStrip.ColumnDefinitions[1].Width = new GridLength(gap);

        CompactRightHost.Measure(new Size(double.PositiveInfinity, PillH));
        double rightW = CompactRightHost.DesiredSize.Width;
        double availLeft = Math.Max(0, pillW - 2 - sidePad * 2 - (rightW > 0 ? gap + rightW : 0));

        var texts = new List<TextBlock>();
        FindTrimmedTextBlocks(CompactLeftHost, texts);
        if (texts.Count == 0) return;

        var title = texts[0];
        RememberMaxWidth(title);
        var savedTitle = title.MaxWidth;
        title.MaxWidth = 0;
        CompactLeftHost.Measure(new Size(double.PositiveInfinity, PillH));
        double nonTextW = CompactLeftHost.DesiredSize.Width;
        double target = Math.Max(0, Math.Floor(availLeft - nonTextW));
        title.MaxWidth = Math.Abs(savedTitle - target) > 0.5 ? target : savedTitle;
    }

    void RestoreExpandedContentDefaults()
    {
        if (PillStrip.Margin != new Thickness(16, 0, 18, 1))
            PillStrip.Margin = new Thickness(16, 0, 18, 1);
        RestoreMaxWidthsIn(PillStrip);
    }

    void ApplyExpandedContentBounds(double pillW)
    {
        double sidePad = pillW < 340 ? 12 : 16;
        PillStrip.Margin = new Thickness(sidePad, 0, sidePad, 1);

        var texts = new List<TextBlock>();
        FindTrimmedTextBlocks(PillStrip, texts);
        if (texts.Count == 0) return;

        var saved = new double[texts.Count];
        for (int i = 0; i < texts.Count; i++)
        {
            RememberMaxWidth(texts[i]);
            saved[i] = _savedMaxWidths.TryGetValue(texts[i], out var b) ? b.Value : texts[i].MaxWidth;
            texts[i].MaxWidth = 0;
        }
        PillStrip.Measure(new Size(double.PositiveInfinity, PillH));
        double baseW = PillStrip.DesiredSize.Width;
        double availText = Math.Max(0, pillW - 2 - sidePad * 2 - baseW);

        // Give each trimmed text block a proportional share of available width when narrower than natural,
        // or expand the primary text (title) gently when the user widened the pill.
        double origSum = 0;
        for (int i = 0; i < texts.Count; i++) origSum += double.IsInfinity(saved[i]) ? 120 : Math.Max(40, saved[i]);

        if (availText <= origSum)
        {
            for (int i = 0; i < texts.Count; i++)
            {
                double weight = (double.IsInfinity(saved[i]) ? 120 : Math.Max(40, saved[i])) / Math.Max(1, origSum);
                texts[i].MaxWidth = Math.Max(0, Math.Floor(availText * weight));
            }
        }
        else
        {
            double extra = availText - origSum;
            for (int i = 0; i < texts.Count; i++)
            {
                double orig = double.IsInfinity(saved[i]) ? 120 : saved[i];
                texts[i].MaxWidth = i == 0 ? Math.Floor(orig + extra) : orig;
            }
        }
    }

    /// <summary>Call once after the DataContext is set.</summary>
    public void InitPill(IslandStyle style = IslandStyle.DynamicIsland)
    {
        _islandStyle = style;
        _hoverExpanded = false;
        SyncPillStrips();
        ApplyChrome();
        _pillW = MeasurePill();
        Surface.Width = _pillW;
        UpdateBackgroundClipAndLayout();
    }

    internal void SetIslandStyle(IslandStyle style)
    {
        if (_islandStyle == style) return;
        _islandStyle = style;
        if (style == IslandStyle.Notch) _hoverExpanded = false;
        SyncPillStrips();
        ApplyChrome();
        if (_gameBar) ApplyGameLayout();
        else if (_open == 0 && !_animating && !_morphActive && _morph == 0)
        {
            _pillW = MeasurePill();
            SetCollapsedWidth(_pillW, Motion.Enabled);
        }
        else if (_morphActive && _open == 0 && MorphAlertHost.Content is FrameworkElement mc)
        {
            (_morphW, _morphH) = MeasureMorphAlert(mc);
            Surface.Width = _morphW;
            Surface.Height = _morphH;
            UpdateBackgroundClipAndLayout();
        }
        Place();
    }

    internal void SetHoverExpanded(bool expanded, bool animate = true)
    {
        if (_islandStyle != IslandStyle.DynamicIsland || _morphActive) expanded = false;
        if (_hoverExpanded == expanded) return;
        _hoverExpanded = expanded;
        SyncPillStrips();
        if (_gameBar || _open > 0 || _animating || _morphActive) return;
        var w = MeasurePill();
        _pillW = w;
        SetCollapsedWidth(w, animate);
        if (animate && Motion.Enabled && PeekStrip.Visibility != Visibility.Visible)
        {
            var shown = expanded ? (UIElement)PillStrip : CompactPillStrip;
            shown.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
        }
    }

    void SyncPillStrips()
    {
        if (PeekStrip.Visibility == Visibility.Visible)
        {
            PillStrip.Visibility = Visibility.Collapsed;
            CompactPillStrip.Visibility = Visibility.Collapsed;
            return;
        }
        var compact = _islandStyle == IslandStyle.DynamicIsland && !_hoverExpanded;
        CompactPillStrip.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        PillStrip.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    void ApplyChrome()
    {
        if (_gameBar)
        {
            Surface.Margin = new Thickness(0);
            return;
        }
        if (_islandStyle == IslandStyle.DynamicIsland)
        {
            Surface.Margin = new Thickness(0, DynamicIslandTopGap, 0, 0);
            Surface.BorderThickness = new Thickness(1);
            Glance.Margin = new Thickness(0, GlanceTopOffset, 0, 0);
            if (!_animating)
                Surface.CornerRadius = new CornerRadius(_open > 0.5 ? EffectiveDynamicIslandPanelR : (_morph > 0.5 ? MorphCornerR : DynamicIslandPillR));
        }
        else
        {
            Surface.Margin = new Thickness(0);
            Surface.BorderThickness = new Thickness(1, 0, 1, 1);
            Glance.Margin = new Thickness(0, GlanceTopOffset, 0, 0);
            if (!_animating)
            {
                var r = _open > 0.5 ? EffectiveNotchPanelR : (_morph > 0.5 ? MorphCornerR : PillR);
                Surface.CornerRadius = new CornerRadius(0, 0, r, r);
            }
        }
    }

    /// <summary>Data behind the pill changed: re-measure once (coalesced) and grow/shrink the pill with hysteresis.
    /// <paramref name="exact"/> skips the hysteresis (the peek ended: back to the segments' own width).</summary>
    public void InvalidatePill(bool exact = false)
    {
        _pillExact |= exact;
        if (_pillDirty || _gameBar) return;
        _pillDirty = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _pillDirty = false;
            var isExact = _pillExact;
            _pillExact = false;
            if (_gameBar || _open > 0 || _animating || _morphActive || _morph > 0) return;
            var w = MeasurePill();
            var threshold = IsCompactDynamicIsland ? 6 : 24;
            if (w > _pillW || w < _pillW - threshold || (isExact && w != _pillW)) { _pillW = w; SetCollapsedWidth(w, true); }
        });
    }

    /// <summary>Shows one line in place of the pill segments (<paramref name="text"/> set), or the segments again (null).</summary>
    public void ShowPeek(string glyph, string? text, string brushKey)
    {
        var on = text is not null;
        if (on)
        {
            PeekGlyph.Text = glyph;
            PeekGlyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            PeekText.Text = text;
            // Always a bit wider than the pill was, however full it is, so the change catches the eye (unless a custom Peek width is set).
            if (PeekStrip.Visibility != Visibility.Visible)
                PeekStrip.MinWidth = _peekPillWidth > 0 ? 0 : Math.Clamp(Surface.ActualWidth + 48, 220, PanelW - 60);
            if (Motion.Enabled && PeekStrip.Visibility != Visibility.Visible)
                PeekStrip.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
        }
        PeekStrip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SyncPillStrips();
        InvalidatePill(exact: !on);
    }

    void SetCollapsedWidth(double w, bool animate)
    {
        var from = Surface.ActualWidth;
        if (animate && Motion.Enabled && from > 0 && Math.Abs(from - w) > 1)
        {
            Surface.Width = w;
            var anim = new DoubleAnimation(from, w, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            anim.Completed += (_, _) => UpdateBackgroundClipAndLayout();
            Surface.BeginAnimation(WidthProperty, anim);
        }
        else
        {
            Surface.BeginAnimation(WidthProperty, null);
            Surface.Width = w;
        }
        UpdateBackgroundClipAndLayout();
    }

    /// <summary>Lays out the hidden panel (every tab, see ShellController) once so no open or tab switch pays a first layout pass.</summary>
    public void WarmUpPanel()
    {
        PanelLayer.Visibility = Visibility.Visible;
        PanelLayer.Opacity = 0;
        PanelLayer.Measure(new Size(PanelW, PanelH));
        PanelLayer.Arrange(new Rect(0, 0, PanelW, PanelH));
        PanelLayer.Visibility = Visibility.Collapsed;
    }

    // ---------- open / close & Morph Alert animation ----------

    public void SetOpen(bool open, bool animate = true)
    {
        if (_gameBar) return;
        Surface.BeginAnimation(WidthProperty, null);
        if (open)
        {
            StopMorphCountdownAnimation();
            _morphActive = false;
            _morph = 0;
            _morphTo = 0;
            MorphAlertLayer.Visibility = Visibility.Collapsed;
            MorphAlertLayer.Opacity = 1;
            ComputePanelTargets();
            ApplyPanelScale();
            PanelLayer.Visibility = Visibility.Visible;
            _openFromW = Surface.ActualWidth > 0 ? Surface.ActualWidth : (!double.IsNaN(Surface.Width) ? Surface.Width : _pillW);
            _openFromH = Surface.ActualHeight > 0 ? Surface.ActualHeight : (!double.IsNaN(Surface.Height) ? Surface.Height : PillH);
            if (_open == 0 && _openFromH <= PillH + 1) _pillW = _openFromW;
        }
        else
        {
            PillLayer.Visibility = Visibility.Visible;
            SyncPillStrips();
            _pillW = MeasurePill();
            _openFromW = _pillW;
            _openFromH = PillH;
        }
        _from = _open;
        _to = open ? 1 : 0;
        if (!animate || !Motion.Enabled) { StopAnimation(); Apply(_to); Finish(); return; }
        _animMode = AnimMode.OpenClose;
        var baseMs = _panelMatchExpanded ? (open ? DropOpenMs : DropCloseMs) : (open ? OpenMs : CloseMs);
        _durMs = baseMs * Math.Max(0.35, Math.Abs(_to - _from));
        _t0 = Stopwatch.GetTimestamp();
        if (!_animating) { _animating = true; CompositionTarget.Rendering += OnRendering; }
    }

    static void InvalidateMeasureTree(DependencyObject obj)
    {
        if (obj is UIElement el) el.InvalidateMeasure();
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(obj); i < n; i++)
            InvalidateMeasureTree(VisualTreeHelper.GetChild(obj, i));
    }

    internal (double Width, double Height) MeasureMorphAlert(FrameworkElement content)
    {
        const double borderH = 2.0;
        var borderV = _islandStyle == IslandStyle.DynamicIsland ? 2.0 : 1.0;
        var maxLocalW = WinW - SafeSideMargin * 2;
        var maxLocalH = WinH - SurfaceTopOffset - SafeBottomMargin;
        var maxInnerH = Math.Max(MorphMinH - borderV, maxLocalH - borderV);

        if (_morphAlertWidth > 0)
        {
            var fixedW = Math.Clamp(_morphAlertWidth, MorphWidthMin, Math.Min(MorphWidthMax, maxLocalW));
            InvalidateMeasureTree(content);
            content.Measure(new Size(fixedW - borderH, maxInnerH));
            var fixedH = Math.Clamp(Math.Ceiling(content.DesiredSize.Height + borderV), MorphMinH, maxLocalH);
            return (fixedW, fixedH);
        }

        var maxInnerW = MorphMaxW - borderH;
        InvalidateMeasureTree(content);
        content.Measure(new Size(maxInnerW, maxInnerH));
        var targetW = Math.Clamp(Math.Ceiling(content.DesiredSize.Width + borderH), MorphMinW, MorphMaxW);
        InvalidateMeasureTree(content);
        content.Measure(new Size(targetW - borderH, maxInnerH));
        var targetH = Math.Clamp(Math.Ceiling(content.DesiredSize.Height + borderV), MorphMinH, maxLocalH);
        return (targetW, targetH);
    }

    internal void SetMorphAlert(MorphAlertRequest? request, bool animate = true)
    {
        if (_gameBar || _open > 0) return;
        if (request is null)
        {
            ClearMorphAlert(animate);
            return;
        }

        Surface.BeginAnimation(WidthProperty, null);
        _hoverExpanded = false;
        _morphActive = true;
        var wasShowing = MorphAlertLayer.Visibility == Visibility.Visible && _morphTo > 0.5;
        if (!ReferenceEquals(MorphAlertHost.Content, request.Content))
            MorphAlertHost.Content = request.Content;
        MorphAlertLayer.Visibility = Visibility.Visible;
        (_morphW, _morphH) = MeasureMorphAlert(request.Content);
        ApplyMorphCountdown(request);

        _morphFromW = Surface.ActualWidth > 0 ? Surface.ActualWidth : (!double.IsNaN(Surface.Width) ? Surface.Width : _pillW);
        _morphFromH = Surface.ActualHeight > 0 ? Surface.ActualHeight : (!double.IsNaN(Surface.Height) ? Surface.Height : PillH);
        _morphFromR = _islandStyle == IslandStyle.DynamicIsland ? DynamicIslandPillR : (_morph > 0.5 ? MorphCornerR : PillR);
        _morphResizeOnly = wasShowing;
        _morphTo = 1;

        var unchangedSize = wasShowing && Math.Abs(_morphFromW - _morphW) < 1 && Math.Abs(_morphFromH - _morphH) < 1 && _morph >= 0.99;
        if (!animate || !Motion.Enabled || unchangedSize)
        {
            StopAnimation();
            _morph = 1;
            ApplyMorph(1);
            FinishMorph();
            return;
        }

        _animMode = AnimMode.Morph;
        _durMs = wasShowing ? MorphResizeMs : MorphExpandMs;
        _t0 = Stopwatch.GetTimestamp();
        if (!_animating) { _animating = true; CompositionTarget.Rendering += OnRendering; }
    }

    internal void ClearMorphAlert(bool animate = true)
    {
        StopMorphCountdownAnimation();
        if (!_morphActive && _morph == 0 && MorphAlertLayer.Visibility != Visibility.Visible) return;

        Surface.BeginAnimation(WidthProperty, null);
        _morphActive = false;
        _morphResizeOnly = false;
        _pillW = MeasurePill();
        _morphFromW = Surface.ActualWidth > 0 ? Surface.ActualWidth : (!double.IsNaN(Surface.Width) ? Surface.Width : _morphW);
        _morphFromH = Surface.ActualHeight > 0 ? Surface.ActualHeight : (!double.IsNaN(Surface.Height) ? Surface.Height : _morphH);
        _morphFromR = _islandStyle == IslandStyle.DynamicIsland ? DynamicIslandPillR : MorphCornerR;
        PillLayer.Visibility = Visibility.Visible;
        SyncPillStrips();
        _morphTo = 0;

        if (!animate || !Motion.Enabled || _open > 0 || _gameBar)
        {
            StopAnimation();
            _morph = 0;
            ApplyMorph(0);
            FinishMorph();
            return;
        }

        _animMode = AnimMode.Morph;
        _durMs = MorphCollapseMs;
        _t0 = Stopwatch.GetTimestamp();
        if (!_animating) { _animating = true; CompositionTarget.Rendering += OnRendering; }
    }

    internal void UpdateMorphAlertCountdown(bool paused, long remainingMs = 0)
    {
        if (!_morphActive || _countdownTotalMs <= 0 || MorphCountdownTrack.Visibility != Visibility.Visible) return;
        if (paused)
        {
            var current = Math.Clamp(MorphCountdownScale.ScaleX, 0.0, 1.0);
            MorphCountdownScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            MorphCountdownScale.ScaleX = current;
        }
        else
        {
            var rem = remainingMs > 0 ? remainingMs : (long)Math.Round(Math.Clamp(MorphCountdownScale.ScaleX, 0.0, 1.0) * _countdownTotalMs);
            StartOrPauseMorphCountdown(_countdownTotalMs, rem, paused: false);
        }
    }

    void ApplyMorphCountdown(MorphAlertRequest req)
    {
        if (Theme.ThemeManager.TryParseHex(req.AccentHex, out var col))
        {
            var b = new SolidColorBrush(col);
            b.Freeze();
            MorphCountdownBar.Background = b;
        }
        else
        {
            MorphCountdownBar.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        }

        if (req.CountdownTotalMs <= 0)
        {
            StopMorphCountdownAnimation();
            MorphCountdownTrack.Visibility = Visibility.Collapsed;
            return;
        }

        MorphCountdownTrack.Visibility = Visibility.Visible;
        var rem = req.CountdownRemainingMs > 0 ? req.CountdownRemainingMs : req.CountdownTotalMs;
        StartOrPauseMorphCountdown(req.CountdownTotalMs, rem, req.CountdownPaused);
    }

    void StartOrPauseMorphCountdown(long totalMs, long remainingMs, bool paused)
    {
        _countdownTotalMs = totalMs;
        var frac = totalMs > 0 ? Math.Clamp((double)remainingMs / totalMs, 0.0, 1.0) : 1.0;
        MorphCountdownScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        if (paused || !Motion.Enabled || remainingMs <= 0)
        {
            MorphCountdownScale.ScaleX = !Motion.Enabled ? 1.0 : frac;
            return;
        }
        MorphCountdownScale.ScaleX = 0.0;
        var anim = new DoubleAnimation(frac, 0.0, TimeSpan.FromMilliseconds(remainingMs))
        {
            FillBehavior = FillBehavior.Stop,
        };
        Timeline.SetDesiredFrameRate(anim, 20);
        MorphCountdownScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
    }

    void StopMorphCountdownAnimation()
    {
        _countdownTotalMs = 0;
        MorphCountdownScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MorphCountdownScale.ScaleX = 1.0;
        MorphCountdownTrack.Visibility = Visibility.Collapsed;
    }

    void OnMotionChanged()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(OnMotionChanged); return; }
        if (!Motion.Enabled && MorphCountdownTrack.Visibility == Visibility.Visible)
        {
            MorphCountdownScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            MorphCountdownScale.ScaleX = 1.0;
        }
    }

    bool _morphResizeOnly;

    void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        _animMode = AnimMode.None;
        CompositionTarget.Rendering -= OnRendering;
    }

    void OnRendering(object? s, EventArgs e)
    {
        var rt = ((RenderingEventArgs)e).RenderingTime;
        if (rt == _lastFrame) return; // same frame: nothing new to draw
        _lastFrame = rt;
        var t = (Stopwatch.GetTimestamp() - _t0) * 1000.0 / Stopwatch.Frequency;
        var p = Math.Clamp(t / _durMs, 0, 1);
        if (_animMode == AnimMode.Morph)
        {
            var eased = _morphTo > 0.5 ? EaseOutQuint(p) : EaseOutCubic(p);
            _morph = _morphTo > 0.5 ? eased : 1 - eased;
            ApplyMorph(eased);
            if (p >= 1) { StopAnimation(); ApplyMorph(1); FinishMorph(); }
            return;
        }
        var openEased = _to > _from ? EaseOutQuint(p) : EaseOutCubic(p);
        Apply(_from + (_to - _from) * openEased);
        if (p >= 1) { StopAnimation(); Apply(_to); Finish(); }
    }

    // Crisp ease-out quintic on open (instant initial response, no bouncy overshoot); quick cubic settle on close.
    static double EaseOutQuint(double p) { var q = 1 - p; return 1 - q * q * q * q * q; }
    static double EaseOutCubic(double p) { var q = 1 - p; return 1 - q * q * q; }
    static double Lerp(double a, double b, double t) => a + (b - a) * t;
    static double Clamp01(double v) => Math.Clamp(v, 0, 1);

    /// <summary>o: 0 = pill, 1 = full panel.</summary>
    void Apply(double o)
    {
        _open = o;
        var startW = _to > _from ? _openFromW : _pillW;
        var startH = _to > _from ? _openFromH : PillH;
        if (_panelMatchExpanded)
        {
            // Vertical drop-down: width locks to Expanded width immediately (or quickly settles when opening from Compact).
            var wt = _to > _from ? Clamp01(o / 0.35) : Clamp01((o - 0.15) / 0.85);
            Surface.Width = Math.Min(Lerp(startW, _activePanelW, wt), WinW - SafeSideMargin * 2);
            Surface.Height = Math.Min(Lerp(startH, _activePanelH, o), WinH - SurfaceTopOffset - SafeBottomMargin);
        }
        else
        {
            Surface.Width = Math.Min(Lerp(startW, _activePanelW, o), WinW - SafeSideMargin * 2);
            Surface.Height = Math.Min(Lerp(startH, _activePanelH, o), WinH - SurfaceTopOffset - SafeBottomMargin);
        }
        if (_islandStyle == IslandStyle.DynamicIsland)
        {
            var r = Math.Max(0, Lerp(DynamicIslandPillR, EffectiveDynamicIslandPanelR, Clamp01(o)));
            Surface.CornerRadius = new CornerRadius(r);
        }
        else
        {
            var r = Math.Max(0, Lerp(PillR, EffectiveNotchPanelR, Clamp01(o)));
            Surface.CornerRadius = new CornerRadius(0, 0, r, r);
        }
        PillLayer.Opacity = 1 - Clamp01(o / 0.3);
        var po = Clamp01((o - 0.3) / 0.55);
        PanelLayer.Opacity = po;
        PanelShift.Y = (1 - po) * (_panelMatchExpanded ? -18 : -8);
        ClampShift();
        UpdateBackgroundClipAndLayout();
    }

    void ApplyMorph(double progress)
    {
        var t = Clamp01(progress);
        if (_morphTo > 0.5)
        {
            Surface.Width = Math.Min(Lerp(_morphFromW, _morphW, t), WinW - SafeSideMargin * 2);
            Surface.Height = Math.Min(Lerp(_morphFromH, _morphH, t), WinH - SurfaceTopOffset - SafeBottomMargin);
            if (_morphResizeOnly)
            {
                MorphAlertLayer.Opacity = 1;
            }
            else
            {
                PillLayer.Opacity = 1 - Clamp01(t / 0.30);
                MorphAlertLayer.Opacity = Clamp01((t - 0.20) / 0.55);
            }
        }
        else
        {
            Surface.Width = Math.Min(Lerp(_morphFromW, _pillW, t), WinW - SafeSideMargin * 2);
            Surface.Height = Math.Min(Lerp(_morphFromH, PillH, t), WinH - SurfaceTopOffset - SafeBottomMargin);
            MorphAlertLayer.Opacity = 1 - Clamp01(t / 0.35);
            PillLayer.Opacity = Clamp01((t - 0.25) / 0.55);
        }

        if (_islandStyle == IslandStyle.DynamicIsland)
        {
            Surface.CornerRadius = new CornerRadius(MorphCornerR);
        }
        else
        {
            var r = _morphTo > 0.5 ? Lerp(_morphFromR, MorphCornerR, t) : Lerp(MorphCornerR, PillR, t);
            Surface.CornerRadius = new CornerRadius(0, 0, r, r);
        }
        ClampShift();
        UpdateBackgroundClipAndLayout();
    }

    void FinishMorph()
    {
        _morphResizeOnly = false;
        if (_morphTo > 0.5)
        {
            _morph = 1;
            PillLayer.Visibility = Visibility.Collapsed;
            PillLayer.Opacity = 1;
            MorphAlertLayer.Visibility = Visibility.Visible;
            MorphAlertLayer.Opacity = 1;
            Surface.Width = _morphW;
            Surface.Height = _morphH;
        }
        else
        {
            _morph = 0;
            MorphAlertLayer.Visibility = Visibility.Collapsed;
            MorphAlertLayer.Opacity = 1;
            PillLayer.Visibility = Visibility.Visible;
            PillLayer.Opacity = 1;
            Surface.Height = PillH;
            SyncPillStrips();
            _pillW = MeasurePill();
            Surface.Width = _pillW;
        }
        ApplyChrome();
        ClampShift();
        UpdateBackgroundClipAndLayout();
    }

    // ---------- Glass custom background ----------

    readonly RectangleGeometry _bgClip = new();
    readonly RectangleGeometry _morphClip = new();
    BitmapSource? _bgBitmap;
    BackgroundScope _bgScope = BackgroundScope.PillAndPanel;
    int _bgFocalX = 50, _bgFocalY = 50, _bgScrimOpacity = 55;

    internal void SetBackground(BitmapSource? bitmap, BackgroundScope scope, int focalX, int focalY, int scrimOpacity)
    {
        _bgBitmap = bitmap;
        _bgScope = scope;
        _bgFocalX = Math.Clamp(focalX, 0, 100);
        _bgFocalY = Math.Clamp(focalY, 0, 100);
        _bgScrimOpacity = Math.Clamp(scrimOpacity, 25, 85);

        BgImage.Source = bitmap;
        var hasImg = bitmap is not null;
        BgCanvas.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
        BgScrim.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
        RefreshBackgroundTheme();
        UpdateBackgroundClipAndLayout();
    }

    internal void RefreshBackgroundTheme()
    {
        if (_bgBitmap is null) return;
        byte alpha = (byte)Math.Round(_bgScrimOpacity / 100.0 * 255);
        var tint = Theme.ThemeManager.IsDark ? Color.FromArgb(alpha, 0x0B, 0x0B, 0x0D) : Color.FromArgb(alpha, 0xF7, 0xF7, 0xFA);
        var b = new SolidColorBrush(tint);
        b.Freeze();
        BgScrim.Background = b;
    }

    void UpdateBackgroundClipAndLayout()
    {
        double surfaceW = !double.IsNaN(Surface.Width) && Surface.Width > 0 ? Surface.Width : Surface.ActualWidth;
        double surfaceH = !double.IsNaN(Surface.Height) && Surface.Height > 0 ? Surface.Height : Surface.ActualHeight;
        double expectedW = Math.Max(0, surfaceW - 2);
        double expectedH = Math.Max(0, surfaceH - (_islandStyle == IslandStyle.DynamicIsland ? 2 : 1));
        double w = BgHost.ActualWidth > 0 && Math.Abs(BgHost.ActualWidth - expectedW) < 0.5 ? BgHost.ActualWidth : expectedW;
        double h = BgHost.ActualHeight > 0 && Math.Abs(BgHost.ActualHeight - expectedH) < 0.5 ? BgHost.ActualHeight : expectedH;
        if (w <= 0 || h <= 0) return;

        double r = _islandStyle == IslandStyle.DynamicIsland
            ? Math.Max(0, Lerp(DynamicIslandPillR, EffectiveDynamicIslandPanelR, Clamp01(_open)))
            : Math.Max(0, Lerp(_morph > 0 ? Lerp(PillR, MorphCornerR, Clamp01(_morph)) : PillR, EffectiveNotchPanelR, Clamp01(_open)));
        double rInner = Math.Max(0, r - 1);

        if (_islandStyle == IslandStyle.DynamicIsland)
        {
            var rect = new Rect(0, 0, w, h);
            _bgClip.Rect = rect;
            _bgClip.RadiusX = rInner;
            _bgClip.RadiusY = rInner;
            _morphClip.Rect = rect;
            _morphClip.RadiusX = rInner;
            _morphClip.RadiusY = rInner;
        }
        else
        {
            var rect = new Rect(0, -rInner, w, h + rInner);
            _bgClip.Rect = rect;
            _bgClip.RadiusX = rInner;
            _bgClip.RadiusY = rInner;
            _morphClip.Rect = rect;
            _morphClip.RadiusX = rInner;
            _morphClip.RadiusY = rInner;
        }

        if (_bgBitmap is null) return;

        double bgAlpha = _bgScope switch
        {
            BackgroundScope.PillOnly => 1 - Clamp01(_open / 0.45),
            BackgroundScope.PanelOnly => Clamp01((_open - 0.1) / 0.45),
            _ => 1,
        };
        BgCanvas.Opacity = bgAlpha;
        BgScrim.Opacity = bgAlpha;

        double iw = _bgBitmap.PixelWidth, ih = _bgBitmap.PixelHeight;
        if (iw <= 0 || ih <= 0) return;

        double scale = Math.Max(w / iw, h / ih);
        double sw = iw * scale, sh = ih * scale;
        BgImage.Width = sw;
        BgImage.Height = sh;
        Canvas.SetLeft(BgImage, -(sw - w) * (_bgFocalX / 100.0));
        Canvas.SetTop(BgImage, -(sh - h) * (_bgFocalY / 100.0));
    }

    void Finish()
    {
        _open = _to;
        if (_to == 0)
        {
            PanelLayer.Visibility = Visibility.Collapsed;
            PillLayer.Opacity = 1;
            Surface.Width = _pillW;
            ApplyChrome();
            if (PeekStrip.Visibility == Visibility.Visible) InvalidatePill(); // a peek that began during the close: re-measure was skipped
        }
        else
        {
            PillLayer.Visibility = Visibility.Collapsed;
            PanelLayer.Opacity = 1;
            PanelShift.Y = 0;
            ApplyChrome();
        }
    }

    // ---------- game bar ----------

    public void EnterGameBar()
    {
        StopAnimation();
        StopMorphCountdownAnimation();
        _morphActive = false;
        _morph = 0;
        _morphTo = 0;
        MorphAlertLayer.Visibility = Visibility.Collapsed;
        MorphAlertLayer.Opacity = 1;
        Surface.BeginAnimation(WidthProperty, null);
        _open = 0; _to = 0; _gameBar = true;
        PanelLayer.Visibility = Visibility.Collapsed;
        PillLayer.Visibility = Visibility.Collapsed;
        GameBarHost.Visibility = Visibility.Visible;
        ApplyGameLayout();
    }

    public void ExitGameBar()
    {
        _gameBar = false;
        GameBarHost.Visibility = Visibility.Collapsed;
        GameBarLyrics.Visibility = Visibility.Collapsed;
        PillLayer.Visibility = Visibility.Visible;
        PillLayer.Opacity = 1;
        Surface.Height = PillH;
        SyncPillStrips();
        ApplyChrome();
        _pillW = MeasurePill();
        Surface.Width = _pillW;
        Fade(1);
        Reposition();
    }

    public void SetGameBarView(UIElement? view) { GameBarHost.Content = view; }
    public void SetGameBarLyricsView(UIElement? view) { GameBarLyricsHost.Content = view; }
    public void SetGameBarLyricsVisible(bool visible)
    {
        var next = _gameBar && visible ? Visibility.Visible : Visibility.Collapsed;
        if (GameBarLyrics.Visibility == next) return;
        GameBarLyrics.Visibility = next;
        if (next == Visibility.Visible) ClampShift();
    }
    internal double GameBarLyricsTopOffset => _gameH + 4;

    public void SetGameBarLayout(double height, double opacity, double offX, double offY)
    {
        _gameH = Math.Max(12, height); _gameOpacity = Math.Clamp(opacity, 0.1, 1); _offX = offX; _offY = offY;
        if (_gameBar) ApplyGameLayout();
    }

    void ApplyGameLayout()
    {
        Surface.Margin = new Thickness(0);
        Surface.Width = double.NaN;
        Surface.Height = _gameH;
        var r = Math.Min(_gameH / 2, 12);
        // Away from the top edge (or in Dynamic Island mode) the bar is a free-floating capsule: round all corners.
        var floating = _offY > 0 || _islandStyle == IslandStyle.DynamicIsland;
        Surface.CornerRadius = floating ? new CornerRadius(r) : new CornerRadius(0, 0, r, r);
        Surface.BorderThickness = floating ? new Thickness(1) : new Thickness(1, 0, 1, 1);
        GameBarLyrics.Margin = new Thickness(0, _gameH + 4, 0, 0);
        GameBarLyrics.CornerRadius = new CornerRadius(Math.Min(10, _gameH * 0.45));
        GameBarLyrics.Opacity = _gameOpacity;
        Fade(_gameOpacity);
        Reposition();
    }

    void Fade(double to)
    {
        if (!_gameBar) ApplyChrome();
        var from = Surface.Opacity;
        Surface.Opacity = to;
        if (Motion.Enabled && Math.Abs(from - to) > 0.01)
            Surface.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(150)) { FillBehavior = FillBehavior.Stop });
    }

    // ---------- snapshot support (dev tool, see Snapshot.cs) ----------

    /// <summary>Snapshot mode: keep the window off every monitor (a smoke run brings it back for its checks, then calls <see cref="Reposition"/>).</summary>
    internal bool Offscreen { get; set; }
    internal FrameworkElement RootElement => Root;
    /// <summary>The open or close animation is running (the debug channel waits for it).</summary>
    internal bool IsAnimating => _animating;
}
