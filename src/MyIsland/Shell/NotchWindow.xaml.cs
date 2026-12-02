using System.Diagnostics;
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
    public const double WinW = 760, WinH = 430, PanelW = 720, PanelH = 380, PillH = 38, PillR = 16, PanelR = Theme.PanelMetrics.Radius;
    public const double DynamicIslandTopGap = 8, DynamicIslandPillR = 22, DynamicIslandPanelR = 26, CompactMinW = 220, CompactMaxW = 320;
    const double OpenMs = 220, CloseMs = 160;
    internal const double TabW = 40, TabGap = 2;

    nint _hwnd, _prevForeground;
    HwndSource _src = null!;
    bool _kb, _gameBar, _pillDirty, _pillExact, _hoverExpanded;
    IslandStyle _islandStyle = IslandStyle.DynamicIsland;
    int _monitorIndex;
    double _offX, _offY, _gameH = 22, _gameOpacity = 0.7, _shift, _notchX;
    MonitorInfo _mon = new(0, default, true, 1);

    // Animation state. Frames come from CompositionTarget.Rendering (vsync paced), de-duplicated by RenderingTime because the
    // event fires several times per frame for layered windows. The hook exists only while an animation runs. Measured on a
    // 144 Hz display: about 95 fps average; each frame re-renders the whole layered surface (roughly 5 ms of CPU).
    bool _animating, _islandHovered;
    double _open, _from, _to, _durMs, _pillW = 260;
    long _t0;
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
        Glance.SizeChanged += (_, _) => ClampShift();
        BgHost.Clip = _bgClip;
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
    internal double SurfaceTopOffset => _gameBar ? 0 : (_islandStyle == IslandStyle.DynamicIsland ? DynamicIslandTopGap : 0);
    internal double GlanceTopOffset => SurfaceTopOffset + PillH + 6;
    internal bool IsCompactDynamicIsland => !_gameBar && _islandStyle == IslandStyle.DynamicIsland && !_hoverExpanded && PeekStrip.Visibility != Visibility.Visible;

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

    /// <summary>Re-reads the chosen monitor, then anchors the window on it (see <see cref="Place"/>).</summary>
    public void Reposition()
    {
        _mon = Monitors.Get(_monitorIndex);
        MonitorHandle = _mon.Handle;
        Place();
    }

    /// <summary>
    /// Anchors the fixed-size window at the top of the monitor (full monitor bounds, physical pixels), centered plus the
    /// sideways offset: the game bar's offsets in game bar mode, the notch offset otherwise. Whatever the monitor edge
    /// prevents is applied as a shift of the surface inside the window, so the pill and the bar can reach the corners.
    /// </summary>
    void Place()
    {
        var m = _mon;
        var s = m.Scale;
        int w = (int)Math.Round(WinW * s), h = (int)Math.Round(WinH * s);
        double ox = _gameBar ? _offX : _notchX;
        double oy = _gameBar ? (_offY > 0 ? _offY : (_islandStyle == IslandStyle.DynamicIsland ? DynamicIslandTopGap : 0)) : 0;
        var center = m.Bounds.Left + m.Bounds.Width / 2.0 + ox * s;
        var x = Math.Clamp((int)Math.Round(center - w / 2.0), m.Bounds.Left, Math.Max(m.Bounds.Left, m.Bounds.Right - w));
        var y = m.Bounds.Top + Math.Clamp((int)Math.Round(oy * s), 0, Math.Max(0, m.Bounds.Height - (int)Math.Round(_gameH * s)));
        _shift = (center - (x + w / 2.0)) / s;
        ClampShift();
        if (Offscreen) { x = -20000; y = 0; }
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, w, h, Native.SWP_NOACTIVATE);
    }

    /// <summary>The open panel gets less room than the pill, so it stays on screen wherever the pill was.</summary>
    void ClampShift()
    {
        SurfaceShift.X = Fit(_shift, Surface.ActualWidth * SurfaceSquash.ScaleX);
        GlanceShift.X = _gameBar ? 0 : Fit(_shift, Glance.ActualWidth);
    }

    static double Fit(double shift, double width) { var room = Math.Max(0, (WinW - width) / 2); return Math.Clamp(shift, -room, room); }

    /// <summary>The surface's settled rectangle in window DIPs, as the pill or as the open panel, whichever is shown now.</summary>
    internal Rect SettledFrame(bool open)
    {
        double w = open ? PanelW : _pillW, h = open ? PanelH : PillH;
        return new Rect((Root.ActualWidth - w) / 2 + Fit(_shift, w), SurfaceTopOffset, w, h);
    }

    public void SetMonitor(int index) { _monitorIndex = index; Reposition(); }

    // ---------- sideways offset (NotchNudge) ----------

    /// <summary>Monitor scale (physical pixels per DIP).</summary>
    public double Scale => _mon.Scale;

    /// <summary>Horizontal center of the monitor, in physical pixels.</summary>
    public double CenterPx => _mon.Bounds.Left + _mon.Bounds.Width / 2.0;

    /// <summary>The farthest the collapsed pill can go from the monitor center, in DIPs.</summary>
    public double MaxNotchX => Math.Max(0, (_mon.Bounds.Width / _mon.Scale - _pillW) / 2);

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

    double MeasurePill()
    {
        if (PeekStrip.Visibility == Visibility.Visible)
        {
            PeekStrip.Measure(new Size(double.PositiveInfinity, PillH));
            return Math.Ceiling(PeekStrip.DesiredSize.Width / 4) * 4 + 2;
        }
        if (CompactPillStrip.Visibility == Visibility.Visible)
        {
            CompactPillStrip.Measure(new Size(double.PositiveInfinity, PillH));
            return Math.Clamp(Math.Ceiling(CompactPillStrip.DesiredSize.Width / 4) * 4 + 2, CompactMinW, CompactMaxW);
        }
        PillStrip.Measure(new Size(double.PositiveInfinity, PillH));
        return Math.Ceiling(PillStrip.DesiredSize.Width / 4) * 4 + 2;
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
    }

    internal void SetIslandStyle(IslandStyle style)
    {
        if (_islandStyle == style) return;
        _islandStyle = style;
        if (style == IslandStyle.Notch) _hoverExpanded = false;
        SyncPillStrips();
        ApplyChrome();
        if (_gameBar) ApplyGameLayout();
        else if (_open == 0 && !_animating)
        {
            _pillW = MeasurePill();
            SetCollapsedWidth(_pillW, Motion.Enabled);
        }
        Place();
    }

    internal void SetHoverExpanded(bool expanded, bool animate = true)
    {
        if (_islandStyle != IslandStyle.DynamicIsland) expanded = false;
        if (_hoverExpanded == expanded) return;
        _hoverExpanded = expanded;
        SyncPillStrips();
        if (_gameBar || _open > 0 || _animating) return;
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
                Surface.CornerRadius = new CornerRadius(_open > 0.5 ? DynamicIslandPanelR : DynamicIslandPillR);
        }
        else
        {
            Surface.Margin = new Thickness(0);
            Surface.BorderThickness = new Thickness(1, 0, 1, 1);
            Glance.Margin = new Thickness(0, GlanceTopOffset, 0, 0);
            if (!_animating)
            {
                var r = _open > 0.5 ? PanelR : PillR;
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
            if (_gameBar || _open > 0 || _animating) return;
            var w = MeasurePill();
            var threshold = IsCompactDynamicIsland ? 6 : 24;
            if (w > _pillW || w < _pillW - threshold || (_pillExact && w != _pillW)) { _pillW = w; SetCollapsedWidth(w, true); }
            _pillExact = false;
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
            // Always a bit wider than the pill was, however full it is, so the change catches the eye.
            if (PeekStrip.Visibility != Visibility.Visible) PeekStrip.MinWidth = Math.Clamp(Surface.ActualWidth + 48, 220, PanelW - 60);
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
        Surface.Width = w;
        if (animate && Motion.Enabled && from > 0 && Math.Abs(from - w) > 1)
            Surface.BeginAnimation(WidthProperty, new DoubleAnimation(from, w, TimeSpan.FromMilliseconds(220))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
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

    // ---------- tab indicator ----------

    public void MoveTabIndicator(int index, bool animate) => MoveTabIndicator(index * (TabW + TabGap), animate);

    public void MoveTabIndicator(double x, bool animate)
    {
        TabIndicatorShift.BeginAnimation(TranslateTransform.XProperty, null);
        var from = TabIndicatorShift.X;
        TabIndicatorShift.X = x;
        if (animate && Motion.Enabled && _open > 0 && Math.Abs(from - x) > 0.5)
            TabIndicatorShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, x, TimeSpan.FromMilliseconds(220))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
    }

    // ---------- open / close animation ----------

    public void SetOpen(bool open, bool animate = true)
    {
        if (_gameBar) return;
        Surface.BeginAnimation(WidthProperty, null);
        if (open)
        {
            PanelLayer.Visibility = Visibility.Visible;
            if (Surface.ActualWidth > 0) _pillW = Surface.ActualWidth;
        }
        else
        {
            PillLayer.Visibility = Visibility.Visible;
            SyncPillStrips();
            _pillW = MeasurePill();
        }
        _from = _open;
        _to = open ? 1 : 0;
        if (!animate || !Motion.Enabled) { StopAnimation(); Apply(_to); Finish(); return; }
        _durMs = (open ? OpenMs : CloseMs) * Math.Max(0.35, Math.Abs(_to - _from));
        _t0 = Stopwatch.GetTimestamp();
        if (!_animating) { _animating = true; CompositionTarget.Rendering += OnRendering; }
    }

    void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    void OnRendering(object? s, EventArgs e)
    {
        var rt = ((RenderingEventArgs)e).RenderingTime;
        if (rt == _lastFrame) return; // same frame: nothing new to draw
        _lastFrame = rt;
        var t = (Stopwatch.GetTimestamp() - _t0) * 1000.0 / Stopwatch.Frequency;
        var p = Math.Clamp(t / _durMs, 0, 1);
        var eased = _to > _from ? EaseOutQuint(p) : EaseOutCubic(p);
        Apply(_from + (_to - _from) * eased);
        if (p >= 1) { StopAnimation(); Apply(_to); Finish(); }
    }

    // Crisp ease-out quintic on open (instant initial response, no bouncy overshoot); quick cubic settle on close.
    static double EaseOutQuint(double p) { var q = 1 - p; return 1 - q * q * q * q * q; }
    static double EaseOutCubic(double p) { var q = 1 - p; return 1 - q * q * q; }
    static double Lerp(double a, double b, double t) => a + (b - a) * t;
    static double Clamp01(double v) => Math.Clamp(v, 0, 1);

    /// <summary>o: 0 = pill, 1 = full panel (may overshoot slightly for the spring feel).</summary>
    void Apply(double o)
    {
        _open = o;
        Surface.Width = Math.Min(Lerp(_pillW, PanelW, o), WinW - 2);
        Surface.Height = Math.Min(Lerp(PillH, PanelH, o), WinH - SurfaceTopOffset - 4);
        if (_islandStyle == IslandStyle.DynamicIsland)
        {
            var r = Math.Max(0, Lerp(DynamicIslandPillR, DynamicIslandPanelR, Clamp01(o)));
            Surface.CornerRadius = new CornerRadius(r);
        }
        else
        {
            var r = Math.Max(0, Lerp(PillR, PanelR, Clamp01(o)));
            Surface.CornerRadius = new CornerRadius(0, 0, r, r);
        }
        PillLayer.Opacity = 1 - Clamp01(o / 0.3);
        var po = Clamp01((o - 0.3) / 0.55);
        PanelLayer.Opacity = po;
        PanelShift.Y = (1 - po) * -8;
        ClampShift();
        UpdateBackgroundClipAndLayout();
    }

    // ---------- Glass custom background ----------

    readonly RectangleGeometry _bgClip = new();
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
        double w = Surface.ActualWidth, h = Surface.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double r = _islandStyle == IslandStyle.DynamicIsland
            ? Math.Max(0, Lerp(DynamicIslandPillR, DynamicIslandPanelR, Clamp01(_open)))
            : Math.Max(0, Lerp(PillR, PanelR, Clamp01(_open)));

        if (_islandStyle == IslandStyle.DynamicIsland)
        {
            _bgClip.Rect = new Rect(0, 0, w, h);
            _bgClip.RadiusX = r;
            _bgClip.RadiusY = r;
        }
        else
        {
            _bgClip.Rect = new Rect(0, -r, w, h + r);
            _bgClip.RadiusX = r;
            _bgClip.RadiusY = r;
        }

        if (_bgBitmap is null) return;

        double bgAlpha = _bgScope == BackgroundScope.PillOnly ? 1 - Clamp01(_open / 0.45) : 1;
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
