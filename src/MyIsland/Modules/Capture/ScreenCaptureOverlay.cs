using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

internal enum OverlayKind
{
    ScreenshotRegion,
    ScreenshotWindow,
    RecordRegion,
}

internal enum CaptureFinishAction
{
    Cancel,
    Copy,
    Save,
    Pin,
    SendToNotes,
    StartRecording,
}

internal sealed record CaptureOverlayResult(
    CaptureFinishAction Action,
    PixelRect RegionPx,
    BitmapSource? RenderedBitmap,
    byte[]? PngBytes);

/// <summary>
/// Full-virtual-screen frozen desktop overlay for Region Screenshot (+ Quick Annotation), Window Picker, and Region Recording selection.
/// Coordinates are stored in physical screen pixels relative to VirtualBounds so Per-Monitor DPI scaling stays exact across displays.
/// </summary>
internal sealed class ScreenCaptureOverlay : Window
{
    static readonly Color[] Palette =
    [
        Color.FromRgb(0xFF, 0x3B, 0x30),
        Color.FromRgb(0xFF, 0xCC, 0x00),
        Color.FromRgb(0x34, 0xC7, 0x59),
        Color.FromRgb(0x0A, 0x84, 0xFF),
        Color.FromRgb(0xFF, 0xFF, 0xFF),
        Color.FromRgb(0x18, 0x18, 0x1B),
    ];

    readonly OverlayKind _kind;
    readonly PixelRect _virtualPx;
    readonly byte[] _baseBgra;
    readonly int _stride;
    readonly IReadOnlyList<CaptureNative.WindowCandidate> _windows;
    readonly TaskCompletionSource<CaptureOverlayResult> _tcs = new();

    readonly Canvas _rootCanvas = new() { ClipToBounds = true };
    readonly Image _bgImage = new() { Stretch = Stretch.Fill };
    readonly Rectangle _dimTop = new(), _dimBottom = new(), _dimLeft = new(), _dimRight = new();
    readonly Image _mosaicPreview = new() { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };
    readonly Canvas _annotationCanvas = new() { IsHitTestVisible = false };
    readonly Border _selectionBorder = new() { BorderThickness = new Thickness(2), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    readonly Border _sizeBadge = new()
    {
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 4, 8, 4),
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false,
    };
    readonly TextBlock _sizeText = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
    readonly Border _toolbarHost = new() { CornerRadius = new CornerRadius(12), Padding = new Thickness(8, 6, 8, 6), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed };
    readonly Dictionary<ResizeHandle, Border> _handles = new();
    readonly List<Border> _colorDots = new();
    readonly Dictionary<AnnotationTool, Border> _toolFrames = new();
    Button? _undoButton;

    readonly AnnotationStack _stack = new();
    AnnotationTool _tool = AnnotationTool.Select;
    Color _activeColor = Palette[0];
    double _overlayScale = 1.0;
    nint _hwnd;

    bool _hasSelection;
    PixelRect _selectionPx;
    bool _isSelecting;
    Point _dragStartPx;
    ResizeHandle _activeHandle = ResizeHandle.None;
    PixelRect _handleStartRectPx;
    AnnotationOp? _activeStroke;
    TextBox? _inlineTextBox;
    Point _inlineTextPx;
    bool _completed;

    public ScreenCaptureOverlay(
        OverlayKind kind,
        PixelRect virtualBoundsPx,
        byte[] virtualBgra,
        IReadOnlyList<CaptureNative.WindowCandidate> windows)
    {
        _kind = kind;
        _virtualPx = virtualBoundsPx;
        _baseBgra = virtualBgra;
        _stride = virtualBoundsPx.Width * 4;
        _windows = windows;

        Title = Loc.T("capture.overlay.title");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Background = Brushes.Black;
        Cursor = kind == OverlayKind.ScreenshotWindow ? Cursors.Hand : Cursors.Cross;

        var baseBmp = BitmapSource.Create(_virtualPx.Width, _virtualPx.Height, 96, 96, PixelFormats.Bgra32, null, _baseBgra, _stride);
        baseBmp.Freeze();
        _bgImage.Source = baseBmp;
        RenderOptions.SetBitmapScalingMode(_bgImage, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetBitmapScalingMode(_mosaicPreview, BitmapScalingMode.NearestNeighbor);

        var dimBrush = new SolidColorBrush(Color.FromArgb(132, 0, 0, 0));
        dimBrush.Freeze();
        foreach (var r in new[] { _dimTop, _dimBottom, _dimLeft, _dimRight })
        {
            r.Fill = dimBrush;
            r.IsHitTestVisible = false;
        }

        _selectionBorder.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _sizeBadge.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        _sizeBadge.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");
        _sizeText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        System.Windows.Documents.Typography.SetNumeralAlignment(_sizeText, FontNumeralAlignment.Tabular);
        _sizeBadge.Child = _sizeText;

        _toolbarHost.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        _toolbarHost.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");
        BuildToolbar();

        _rootCanvas.Children.Add(_bgImage);
        _rootCanvas.Children.Add(_mosaicPreview);
        _rootCanvas.Children.Add(_dimTop);
        _rootCanvas.Children.Add(_dimBottom);
        _rootCanvas.Children.Add(_dimLeft);
        _rootCanvas.Children.Add(_dimRight);
        _rootCanvas.Children.Add(_annotationCanvas);
        _rootCanvas.Children.Add(_selectionBorder);
        CreateResizeHandles();
        _rootCanvas.Children.Add(_sizeBadge);
        _rootCanvas.Children.Add(_toolbarHost);

        Content = _rootCanvas;

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => { RefreshOverlayScale(); SyncLayoutToVirtualScreen(); Activate(); Focus(); };
        SizeChanged += (_, _) => { RefreshOverlayScale(); SyncLayoutToVirtualScreen(); };
        DpiChanged += (_, _) => { RefreshOverlayScale(); SyncLayoutToVirtualScreen(); };
        PreviewKeyDown += OnOverlayKeyDown;
        _rootCanvas.MouseLeftButtonDown += OnCanvasLeftDown;
        _rootCanvas.MouseMove += OnCanvasMove;
        _rootCanvas.MouseLeftButtonUp += OnCanvasLeftUp;
        _rootCanvas.MouseRightButtonUp += OnCanvasRightUp;
        Closed += (_, _) =>
        {
            if (!_completed) _tcs.TrySetResult(new CaptureOverlayResult(CaptureFinishAction.Cancel, default, null, null));
        };
    }

    public Task<CaptureOverlayResult> WaitForResultAsync() => _tcs.Task;

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        CaptureNative.SetWindowPos(_hwnd, CaptureNative.HWND_TOPMOST, _virtualPx.X, _virtualPx.Y, _virtualPx.Width, _virtualPx.Height, CaptureNative.SWP_SHOWWINDOW);
        RefreshOverlayScale();
        SyncLayoutToVirtualScreen();
    }

    void RefreshOverlayScale()
    {
        if (_hwnd != 0)
        {
            uint dpi = CaptureNative.GetDpiForWindow(_hwnd);
            if (dpi > 0) { _overlayScale = dpi / 96.0; return; }
        }
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget is not null)
            _overlayScale = Math.Max(0.5, src.CompositionTarget.TransformToDevice.M11);
    }

    void SyncLayoutToVirtualScreen()
    {
        double wDip = _virtualPx.Width / _overlayScale;
        double hDip = _virtualPx.Height / _overlayScale;
        _rootCanvas.Width = wDip;
        _rootCanvas.Height = hDip;
        _bgImage.Width = wDip;
        _bgImage.Height = hDip;
        Canvas.SetLeft(_bgImage, 0);
        Canvas.SetTop(_bgImage, 0);
        UpdateVisuals();
    }

    void CreateResizeHandles()
    {
        var specs = new (ResizeHandle Handle, Cursor Cursor)[]
        {
            (ResizeHandle.TopLeft, Cursors.SizeNWSE),
            (ResizeHandle.Top, Cursors.SizeNS),
            (ResizeHandle.TopRight, Cursors.SizeNESW),
            (ResizeHandle.Right, Cursors.SizeWE),
            (ResizeHandle.BottomRight, Cursors.SizeNWSE),
            (ResizeHandle.Bottom, Cursors.SizeNS),
            (ResizeHandle.BottomLeft, Cursors.SizeNESW),
            (ResizeHandle.Left, Cursors.SizeWE),
        };
        foreach (var (handle, cursor) in specs)
        {
            var b = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(4.5),
                BorderThickness = new Thickness(1.5),
                Cursor = cursor,
                Visibility = Visibility.Collapsed,
                Tag = handle,
            };
            b.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            b.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            b.MouseLeftButtonDown += (s, e) =>
            {
                if (!_hasSelection || _tool != AnnotationTool.Select) return;
                e.Handled = true;
                _activeHandle = (ResizeHandle)((Border)s!).Tag;
                _dragStartPx = CursorPhysical();
                _handleStartRectPx = _selectionPx;
                _rootCanvas.CaptureMouse();
            };
            _handles[handle] = b;
            _rootCanvas.Children.Add(b);
        }
    }

    void BuildToolbar()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (_kind == OverlayKind.ScreenshotRegion)
        {
            AddToolBtn(panel, AnnotationTool.Select, Glyphs.Edit, Loc.T("capture.overlay.select"));
            AddToolBtn(panel, AnnotationTool.Arrow, "↗", Loc.T("capture.overlay.arrow"), isGlyphFont: false);
            AddToolBtn(panel, AnnotationTool.Rectangle, "□", Loc.T("capture.overlay.rect"), isGlyphFont: false);
            AddToolBtn(panel, AnnotationTool.Freehand, "✎", Loc.T("capture.overlay.pen"), isGlyphFont: false);
            AddToolBtn(panel, AnnotationTool.Mosaic, "▦", Loc.T("capture.overlay.mosaic"), isGlyphFont: false);
            AddToolBtn(panel, AnnotationTool.Text, "T", Loc.T("capture.overlay.text"), isGlyphFont: false);

            panel.Children.Add(MakeDivider());

            foreach (var color in Palette)
            {
                var c = color;
                var dot = new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(3, 0, 3, 0),
                    Background = new SolidColorBrush(c),
                    BorderThickness = new Thickness(2),
                    Cursor = Cursors.Hand,
                    ToolTip = Loc.T("capture.overlay.color"),
                    Tag = c,
                };
                dot.MouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    _activeColor = c;
                    RefreshToolbarStates();
                };
                _colorDots.Add(dot);
                panel.Children.Add(dot);
            }

            panel.Children.Add(MakeDivider());

            _undoButton = MakeActionIconButton(Glyphs.Undo, Loc.T("capture.overlay.undo"), () =>
            {
                if (_stack.Undo() is not null)
                {
                    RebuildMosaicPreview();
                    RedrawAnnotations();
                    RefreshToolbarStates();
                }
            });
            panel.Children.Add(_undoButton);

            panel.Children.Add(MakeDivider());

            panel.Children.Add(MakeActionTextButton(Glyphs.Photo, Loc.T("capture.overlay.pin"), Loc.T("capture.overlay.pin_tip"), () => Complete(CaptureFinishAction.Pin)));
            panel.Children.Add(MakeActionTextButton(Glyphs.Note, Loc.T("capture.overlay.notes"), Loc.T("capture.overlay.notes_tip"), () => Complete(CaptureFinishAction.SendToNotes)));
            panel.Children.Add(MakeActionTextButton(Glyphs.Save, Loc.T("capture.overlay.save"), Loc.T("capture.overlay.save_tip"), () => Complete(CaptureFinishAction.Save)));
            panel.Children.Add(MakeActionTextButton(Glyphs.Copy, Loc.T("capture.overlay.copy"), Loc.T("capture.overlay.copy_tip"), () => Complete(CaptureFinishAction.Copy), accent: true));
            panel.Children.Add(MakeActionIconButton(Glyphs.Close, Loc.T("capture.overlay.cancel"), () => Complete(CaptureFinishAction.Cancel)));
        }
        else if (_kind == OverlayKind.RecordRegion)
        {
            panel.Children.Add(MakeActionTextButton(Glyphs.Video, Loc.T("capture.overlay.start_rec"), Loc.T("capture.overlay.start_rec_tip"), () => Complete(CaptureFinishAction.StartRecording), accent: true));
            panel.Children.Add(MakeActionIconButton(Glyphs.Close, Loc.T("capture.overlay.cancel"), () => Complete(CaptureFinishAction.Cancel)));
        }

        _toolbarHost.Child = panel;
        RefreshToolbarStates();
    }

    void AddToolBtn(StackPanel panel, AnnotationTool tool, string label, string tip, bool isGlyphFont = true)
    {
        var btn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            ToolTip = tip,
            Content = new TextBlock
            {
                Text = label,
                FontSize = isGlyphFont ? 13 : 14,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        if (isGlyphFont && btn.Content is TextBlock tb) tb.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            CommitInlineText();
            _tool = tool;
            RefreshToolbarStates();
        };
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(2, 0, 2, 0),
            Child = btn,
        };
        _toolFrames[tool] = frame;
        panel.Children.Add(frame);
    }

    static Border MakeDivider()
    {
        var d = new Border { Width = 1, Height = 18, Margin = new Thickness(6, 0, 6, 0) };
        d.SetResourceReference(Border.BackgroundProperty, "StrokeStrongBrush");
        return d;
    }

    static Button MakeActionIconButton(string glyph, string tip, Action onClick)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = 28,
            Height = 28,
            Content = glyph,
            ToolTip = tip,
            Margin = new Thickness(2, 0, 2, 0),
        };
        b.Click += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    static Button MakeActionTextButton(string glyph, string text, string tip, Action onClick, bool accent = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = new TextBlock { Text = glyph, FontSize = 12, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

        var b = new Button
        {
            Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(3, 0, 3, 0),
            ToolTip = tip,
            Content = row,
        };
        if (accent) b.Style = (Style)Application.Current.FindResource("AccentButton");
        b.Click += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    void RefreshToolbarStates()
    {
        foreach (var (tool, frame) in _toolFrames)
        {
            bool active = tool == _tool;
            if (active)
            {
                frame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                frame.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            }
            else
            {
                frame.BorderBrush = Brushes.Transparent;
                frame.Background = Brushes.Transparent;
            }
        }
        foreach (var dot in _colorDots)
        {
            var c = (Color)dot.Tag;
            bool selected = c == _activeColor;
            if (selected) dot.SetResourceReference(Border.BorderBrushProperty, "TextPrimaryBrush");
            else dot.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        }
        if (_undoButton is not null) _undoButton.IsEnabled = _stack.CanUndo;
        Cursor = _kind == OverlayKind.ScreenshotWindow
            ? Cursors.Hand
            : _tool == AnnotationTool.Select ? Cursors.Cross : _tool == AnnotationTool.Text ? Cursors.IBeam : Cursors.Pen;
    }

    // ---------- input handling ----------

    Point CursorPhysical()
    {
        if (CaptureNative.GetCursorPos(out var pt))
            return new Point(Math.Clamp(pt.X, _virtualPx.X, _virtualPx.Right), Math.Clamp(pt.Y, _virtualPx.Y, _virtualPx.Bottom));
        var pos = Mouse.GetPosition(_rootCanvas);
        var (px, py) = CaptureGeometry.OverlayDipToPhysical(pos, _virtualPx, _overlayScale);
        return new Point(px, py);
    }

    void OnOverlayKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_inlineTextBox is not null) { CancelInlineText(); return; }
            Complete(CaptureFinishAction.Cancel);
            return;
        }

        if (_inlineTextBox is not null) return;

        if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && _kind == OverlayKind.ScreenshotRegion)
        {
            e.Handled = true;
            if (_stack.Undo() is not null)
            {
                RebuildMosaicPreview();
                RedrawAnnotations();
                RefreshToolbarStates();
            }
            return;
        }

        if (e.Key == Key.Enter && _hasSelection)
        {
            e.Handled = true;
            if (_kind == OverlayKind.ScreenshotRegion) Complete(CaptureFinishAction.Copy);
            else if (_kind == OverlayKind.RecordRegion) Complete(CaptureFinishAction.StartRecording);
        }
    }

    void OnCanvasLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOverToolbar(e)) return;

        var pt = CursorPhysical();

        if (_kind == OverlayKind.ScreenshotWindow)
        {
            UpdateWindowHover((int)pt.X, (int)pt.Y);
            if (_hasSelection && _selectionPx.Width >= 2 && _selectionPx.Height >= 2)
                Complete(CaptureFinishAction.Copy);
            return;
        }

        if (_inlineTextBox is not null)
        {
            CommitInlineText();
            return;
        }

        int px = (int)pt.X, py = (int)pt.Y;

        if (!_hasSelection)
        {
            _isSelecting = true;
            _dragStartPx = pt;
            _selectionPx = new PixelRect(px, py, 0, 0);
            _rootCanvas.CaptureMouse();
            UpdateVisuals();
            return;
        }

        if (_kind == OverlayKind.ScreenshotRegion && _tool != AnnotationTool.Select && _selectionPx.Contains(px, py))
        {
            if (_tool == AnnotationTool.Text)
            {
                OpenInlineTextBox(pt);
                return;
            }
            _activeStroke = new AnnotationOp
            {
                Tool = _tool,
                Color = _activeColor,
                Thickness = Math.Max(2.5, 3.0 * _overlayScale),
                StartPx = pt,
                EndPx = pt,
                MosaicBlockSizePx = Math.Max(8, (int)Math.Round(12 * _overlayScale)),
            };
            _activeStroke.PointsPx.Add(pt);
            _rootCanvas.CaptureMouse();
            RedrawAnnotations();
            return;
        }

        if (_selectionPx.Contains(px, py) && _tool == AnnotationTool.Select)
        {
            _activeHandle = ResizeHandle.Move;
            _dragStartPx = pt;
            _handleStartRectPx = _selectionPx;
            _rootCanvas.CaptureMouse();
            return;
        }

        // Clicking outside existing selection starts a new selection if no annotations exist yet
        if (_stack.Count == 0)
        {
            _hasSelection = false;
            _isSelecting = true;
            _dragStartPx = pt;
            _selectionPx = new PixelRect(px, py, 0, 0);
            _rootCanvas.CaptureMouse();
            UpdateVisuals();
        }
    }

    void OnCanvasMove(object sender, MouseEventArgs e)
    {
        var pt = CursorPhysical();

        if (_kind == OverlayKind.ScreenshotWindow)
        {
            UpdateWindowHover((int)pt.X, (int)pt.Y);
            return;
        }

        if (_isSelecting)
        {
            var norm = CaptureGeometry.NormalizeSelection(_dragStartPx.X, _dragStartPx.Y, pt.X, pt.Y);
            _selectionPx = norm.Intersect(_virtualPx);
            UpdateVisuals();
            return;
        }

        if (_activeHandle != ResizeHandle.None)
        {
            int dx = (int)Math.Round(pt.X - _dragStartPx.X);
            int dy = (int)Math.Round(pt.Y - _dragStartPx.Y);
            _selectionPx = CaptureGeometry.ResizeSelection(_handleStartRectPx, _activeHandle, dx, dy, _virtualPx, minSize: _kind == OverlayKind.RecordRegion ? 16 : 8);
            if (_kind == OverlayKind.RecordRegion)
                _selectionPx = CaptureGeometry.EnsureEvenSize(_selectionPx, _virtualPx, 16);
            UpdateVisuals();
            return;
        }

        if (_activeStroke is not null)
        {
            var clamped = new Point(Math.Clamp(pt.X, _selectionPx.X, _selectionPx.Right), Math.Clamp(pt.Y, _selectionPx.Y, _selectionPx.Bottom));
            _activeStroke.EndPx = clamped;
            if (_activeStroke.Tool == AnnotationTool.Freehand)
            {
                var last = _activeStroke.PointsPx[^1];
                if ((last - clamped).Length >= 2.0) _activeStroke.PointsPx.Add(clamped);
            }
            RedrawAnnotations();
        }
    }

    void OnCanvasLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_isSelecting)
        {
            _isSelecting = false;
            _rootCanvas.ReleaseMouseCapture();
            if (_selectionPx.Width >= 8 && _selectionPx.Height >= 8)
            {
                if (_kind == OverlayKind.RecordRegion)
                    _selectionPx = CaptureGeometry.EnsureEvenSize(_selectionPx, _virtualPx, 16);
                _hasSelection = true;
            }
            else
            {
                _hasSelection = false;
                _selectionPx = default;
            }
            UpdateVisuals();
            return;
        }

        if (_activeHandle != ResizeHandle.None)
        {
            _activeHandle = ResizeHandle.None;
            _rootCanvas.ReleaseMouseCapture();
            UpdateVisuals();
            return;
        }

        if (_activeStroke is not null)
        {
            _rootCanvas.ReleaseMouseCapture();
            var stroke = _activeStroke;
            _activeStroke = null;
            if (IsMeaningfulStroke(stroke))
            {
                _stack.Push(stroke);
                if (stroke.Tool == AnnotationTool.Mosaic) RebuildMosaicPreview();
            }
            RedrawAnnotations();
            RefreshToolbarStates();
        }
    }

    void OnCanvasRightUp(object sender, MouseButtonEventArgs e)
    {
        if (_inlineTextBox is not null) { CancelInlineText(); return; }
        Complete(CaptureFinishAction.Cancel);
    }

    bool IsOverToolbar(MouseButtonEventArgs e)
    {
        if (_toolbarHost.Visibility != Visibility.Visible) return false;
        var pos = e.GetPosition(_toolbarHost);
        return pos.X >= 0 && pos.Y >= 0 && pos.X <= _toolbarHost.ActualWidth && pos.Y <= _toolbarHost.ActualHeight;
    }

    static bool IsMeaningfulStroke(AnnotationOp op) => op.Tool switch
    {
        AnnotationTool.Freehand => op.PointsPx.Count >= 2,
        AnnotationTool.Text => !string.IsNullOrWhiteSpace(op.Text),
        _ => Math.Abs(op.EndPx.X - op.StartPx.X) >= 4 || Math.Abs(op.EndPx.Y - op.StartPx.Y) >= 4,
    };

    void UpdateWindowHover(int px, int py)
    {
        var hit = _windows.FirstOrDefault(w => w.Bounds.Contains(px, py));
        if (hit is null)
        {
            _hasSelection = false;
            _selectionPx = default;
            _sizeText.Text = Loc.T("capture.overlay.hover_window");
        }
        else
        {
            _selectionPx = hit.Bounds.Intersect(_virtualPx);
            _hasSelection = !_selectionPx.IsEmpty;
            var title = string.IsNullOrWhiteSpace(hit.Title) ? Loc.T("capture.overlay.window_fallback") : hit.Title;
            if (title.Length > 34) title = title[..34].TrimEnd() + "…";
            _sizeText.Text = $"{title} · {_selectionPx.Width} × {_selectionPx.Height} px";
        }
        UpdateVisuals();
    }

    // ---------- inline text annotation ----------

    void OpenInlineTextBox(Point ptPx)
    {
        CommitInlineText();
        _inlineTextPx = ptPx;
        var dipX = (ptPx.X - _virtualPx.X) / _overlayScale;
        var dipY = (ptPx.Y - _virtualPx.Y) / _overlayScale;
        var tb = new TextBox
        {
            MinWidth = 110,
            MaxWidth = 340,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_activeColor),
            BorderBrush = new SolidColorBrush(_activeColor),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 3, 6, 3),
            AcceptsReturn = false,
        };
        tb.SetResourceReference(Control.BackgroundProperty, "SurfaceRaisedBrush");
        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; CommitInlineText(); }
            else if (e.Key == Key.Escape) { e.Handled = true; CancelInlineText(); }
        };
        Canvas.SetLeft(tb, dipX);
        Canvas.SetTop(tb, dipY);
        _inlineTextBox = tb;
        _rootCanvas.Children.Add(tb);
        tb.Focus();
    }

    void CommitInlineText()
    {
        if (_inlineTextBox is null) return;
        var txt = _inlineTextBox.Text.Trim();
        _rootCanvas.Children.Remove(_inlineTextBox);
        _inlineTextBox = null;
        if (txt.Length > 0)
        {
            _stack.Push(new AnnotationOp
            {
                Tool = AnnotationTool.Text,
                Color = _activeColor,
                StartPx = _inlineTextPx,
                Text = txt,
                FontSizePx = 18.0 * _overlayScale,
            });
            RedrawAnnotations();
            RefreshToolbarStates();
        }
        Focus();
    }

    void CancelInlineText()
    {
        if (_inlineTextBox is null) return;
        _rootCanvas.Children.Remove(_inlineTextBox);
        _inlineTextBox = null;
        Focus();
    }

    // ---------- overlay rendering ----------

    void UpdateVisuals()
    {
        double wDip = _virtualPx.Width / _overlayScale;
        double hDip = _virtualPx.Height / _overlayScale;
        if (wDip <= 0 || hDip <= 0) return;

        if (!_hasSelection && !_isSelecting)
        {
            Canvas.SetLeft(_dimTop, 0); Canvas.SetTop(_dimTop, 0);
            _dimTop.Width = wDip; _dimTop.Height = hDip;
            _dimBottom.Width = _dimLeft.Width = _dimRight.Width = 0;
            _dimBottom.Height = _dimLeft.Height = _dimRight.Height = 0;
            _selectionBorder.Visibility = Visibility.Collapsed;
            _toolbarHost.Visibility = Visibility.Collapsed;
            foreach (var h in _handles.Values) h.Visibility = Visibility.Collapsed;

            if (_kind == OverlayKind.ScreenshotWindow)
            {
                _sizeBadge.Visibility = Visibility.Visible;
                _sizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(_sizeBadge, 24);
                Canvas.SetTop(_sizeBadge, 24);
            }
            else
            {
                _sizeBadge.Visibility = Visibility.Collapsed;
            }
            return;
        }

        var selDip = CaptureGeometry.PhysicalToOverlayDip(_selectionPx, _virtualPx, _overlayScale);
        double sx = Math.Clamp(selDip.X, 0, wDip);
        double sy = Math.Clamp(selDip.Y, 0, hDip);
        double sw = Math.Clamp(selDip.Width, 0, wDip - sx);
        double sh = Math.Clamp(selDip.Height, 0, hDip - sy);

        // 4-rect dark cutout around selection
        Canvas.SetLeft(_dimTop, 0); Canvas.SetTop(_dimTop, 0);
        _dimTop.Width = wDip; _dimTop.Height = sy;

        Canvas.SetLeft(_dimBottom, 0); Canvas.SetTop(_dimBottom, sy + sh);
        _dimBottom.Width = wDip; _dimBottom.Height = Math.Max(0, hDip - (sy + sh));

        Canvas.SetLeft(_dimLeft, 0); Canvas.SetTop(_dimLeft, sy);
        _dimLeft.Width = sx; _dimLeft.Height = sh;

        Canvas.SetLeft(_dimRight, sx + sw); Canvas.SetTop(_dimRight, sy);
        _dimRight.Width = Math.Max(0, wDip - (sx + sw)); _dimRight.Height = sh;

        _selectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(_selectionBorder, sx);
        Canvas.SetTop(_selectionBorder, sy);
        _selectionBorder.Width = Math.Max(1, sw);
        _selectionBorder.Height = Math.Max(1, sh);

        // Size badge
        if (_kind != OverlayKind.ScreenshotWindow)
            _sizeText.Text = $"{_selectionPx.Width} × {_selectionPx.Height} px";
        _sizeBadge.Visibility = Visibility.Visible;
        _sizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var badgePos = CaptureGeometry.ComputeSizeLabelPosition(new Rect(sx, sy, sw, sh), wDip, hDip, _sizeBadge.DesiredSize.Width, _sizeBadge.DesiredSize.Height);
        Canvas.SetLeft(_sizeBadge, badgePos.X);
        Canvas.SetTop(_sizeBadge, badgePos.Y);

        // Handles & Toolbar only once selection drag finished
        bool showControls = _hasSelection && !_isSelecting && _kind != OverlayKind.ScreenshotWindow;
        if (showControls)
        {
            PositionHandles(sx, sy, sw, sh);
            _toolbarHost.Visibility = Visibility.Visible;
            _toolbarHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var tbPos = CaptureGeometry.ComputeToolbarPosition(new Rect(sx, sy, sw, sh), wDip, hDip, _toolbarHost.DesiredSize.Width, _toolbarHost.DesiredSize.Height);
            Canvas.SetLeft(_toolbarHost, tbPos.X);
            Canvas.SetTop(_toolbarHost, tbPos.Y);
        }
        else
        {
            foreach (var h in _handles.Values) h.Visibility = Visibility.Collapsed;
            _toolbarHost.Visibility = Visibility.Collapsed;
        }
    }

    void PositionHandles(double x, double y, double w, double h)
    {
        void Place(ResizeHandle key, double cx, double cy)
        {
            var b = _handles[key];
            b.Visibility = Visibility.Visible;
            Canvas.SetLeft(b, cx - 4.5);
            Canvas.SetTop(b, cy - 4.5);
        }
        Place(ResizeHandle.TopLeft, x, y);
        Place(ResizeHandle.Top, x + w / 2, y);
        Place(ResizeHandle.TopRight, x + w, y);
        Place(ResizeHandle.Right, x + w, y + h / 2);
        Place(ResizeHandle.BottomRight, x + w, y + h);
        Place(ResizeHandle.Bottom, x + w / 2, y + h);
        Place(ResizeHandle.BottomLeft, x, y + h);
        Place(ResizeHandle.Left, x, y + h / 2);
    }

    void RebuildMosaicPreview()
    {
        var mosaics = _stack.Items.Where(o => o.Tool == AnnotationTool.Mosaic).ToList();
        if (mosaics.Count == 0)
        {
            _mosaicPreview.Visibility = Visibility.Collapsed;
            _mosaicPreview.Source = null;
            return;
        }

        var copy = (byte[])_baseBgra.Clone();
        foreach (var m in mosaics)
        {
            var rectVirtual = m.GetNormalizedRect(_virtualPx);
            var local = new PixelRect(rectVirtual.X - _virtualPx.X, rectVirtual.Y - _virtualPx.Y, rectVirtual.Width, rectVirtual.Height);
            MosaicProcessor.ApplyMosaic(copy, _stride, _virtualPx.Width, _virtualPx.Height, local, m.MosaicBlockSizePx);
        }
        var bmp = BitmapSource.Create(_virtualPx.Width, _virtualPx.Height, 96, 96, PixelFormats.Bgra32, null, copy, _stride);
        bmp.Freeze();
        _mosaicPreview.Source = bmp;
        _mosaicPreview.Width = _virtualPx.Width / _overlayScale;
        _mosaicPreview.Height = _virtualPx.Height / _overlayScale;
        _mosaicPreview.Visibility = Visibility.Visible;
    }

    void RedrawAnnotations()
    {
        _annotationCanvas.Children.Clear();
        IEnumerable<AnnotationOp> ops = _activeStroke is not null ? _stack.Items.Append(_activeStroke) : _stack.Items;
        foreach (var op in ops)
        {
            switch (op.Tool)
            {
                case AnnotationTool.Rectangle:
                {
                    var rPx = CaptureGeometry.NormalizeSelection(op.StartPx.X, op.StartPx.Y, op.EndPx.X, op.EndPx.Y);
                    var rDip = CaptureGeometry.PhysicalToOverlayDip(rPx, _virtualPx, _overlayScale);
                    var rect = new Rectangle
                    {
                        Width = Math.Max(1, rDip.Width),
                        Height = Math.Max(1, rDip.Height),
                        Stroke = new SolidColorBrush(op.Color),
                        StrokeThickness = Math.Max(2, op.Thickness / _overlayScale),
                        RadiusX = 2,
                        RadiusY = 2,
                    };
                    Canvas.SetLeft(rect, rDip.X);
                    Canvas.SetTop(rect, rDip.Y);
                    _annotationCanvas.Children.Add(rect);
                    break;
                }
                case AnnotationTool.Mosaic when op == _activeStroke:
                {
                    var rPx = CaptureGeometry.NormalizeSelection(op.StartPx.X, op.StartPx.Y, op.EndPx.X, op.EndPx.Y);
                    var rDip = CaptureGeometry.PhysicalToOverlayDip(rPx, _virtualPx, _overlayScale);
                    var rect = new Rectangle
                    {
                        Width = Math.Max(1, rDip.Width),
                        Height = Math.Max(1, rDip.Height),
                        Stroke = Brushes.White,
                        StrokeDashArray = [4, 3],
                        StrokeThickness = 1.5,
                        Fill = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                    };
                    Canvas.SetLeft(rect, rDip.X);
                    Canvas.SetTop(rect, rDip.Y);
                    _annotationCanvas.Children.Add(rect);
                    break;
                }
                case AnnotationTool.Arrow:
                {
                    var p1 = ToDip(op.StartPx);
                    var p2 = ToDip(op.EndPx);
                    var brush = new SolidColorBrush(op.Color);
                    var thick = Math.Max(2, op.Thickness / _overlayScale);
                    var line = new Line { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = brush, StrokeThickness = thick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                    _annotationCanvas.Children.Add(line);
                    AddArrowHead(_annotationCanvas, p1, p2, brush, thick);
                    break;
                }
                case AnnotationTool.Freehand:
                {
                    var poly = new Polyline
                    {
                        Stroke = new SolidColorBrush(op.Color),
                        StrokeThickness = Math.Max(2, op.Thickness / _overlayScale),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                    };
                    foreach (var p in op.PointsPx) poly.Points.Add(ToDip(p));
                    _annotationCanvas.Children.Add(poly);
                    break;
                }
                case AnnotationTool.Text:
                {
                    var p = ToDip(op.StartPx);
                    var tb = new TextBlock
                    {
                        Text = op.Text,
                        FontSize = Math.Max(12, op.FontSizePx / _overlayScale),
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(op.Color),
                    };
                    Canvas.SetLeft(tb, p.X);
                    Canvas.SetTop(tb, p.Y);
                    _annotationCanvas.Children.Add(tb);
                    break;
                }
            }
        }
    }

    Point ToDip(Point ptPx) => new((ptPx.X - _virtualPx.X) / _overlayScale, (ptPx.Y - _virtualPx.Y) / _overlayScale);

    static void AddArrowHead(Canvas canvas, Point p1, Point p2, Brush brush, double thickness)
    {
        var dir = p1 - p2;
        if (dir.Length < 4) return;
        dir.Normalize();
        double len = Math.Max(10, thickness * 4.2);
        var perp = new Vector(-dir.Y, dir.X);
        var left = p2 + dir * len + perp * (len * 0.45);
        var right = p2 + dir * len - perp * (len * 0.45);
        var head = new Polygon { Fill = brush, Points = [p2, left, right] };
        canvas.Children.Add(head);
    }

    // ---------- final 1:1 physical-pixel baking ----------

    void Complete(CaptureFinishAction action)
    {
        if (_completed) return;
        CommitInlineText();

        if (action == CaptureFinishAction.Cancel || !_hasSelection || _selectionPx.IsEmpty)
        {
            _completed = true;
            _tcs.TrySetResult(new CaptureOverlayResult(CaptureFinishAction.Cancel, default, null, null));
            Close();
            return;
        }

        if (action == CaptureFinishAction.StartRecording)
        {
            var evenRect = CaptureGeometry.EnsureEvenSize(_selectionPx, _virtualPx, 16);
            _completed = true;
            _tcs.TrySetResult(new CaptureOverlayResult(CaptureFinishAction.StartRecording, evenRect, null, null));
            Close();
            return;
        }

        var (bmp, png) = RenderAnnotatedCrop(_selectionPx);
        _completed = true;
        _tcs.TrySetResult(new CaptureOverlayResult(action, _selectionPx, bmp, png));
        Close();
    }

    (BitmapSource Bitmap, byte[] PngBytes) RenderAnnotatedCrop(PixelRect cropPx)
    {
        int w = cropPx.Width, h = cropPx.Height;
        int dstStride = w * 4;
        var cropBgra = new byte[dstStride * h];

        int srcX = cropPx.X - _virtualPx.X;
        int srcY = cropPx.Y - _virtualPx.Y;
        for (int row = 0; row < h; row++)
            Buffer.BlockCopy(_baseBgra, (srcY + row) * _stride + srcX * 4, cropBgra, row * dstStride, dstStride);

        // 1. Apply irreversible pixelation (Mosaic) directly into pixel buffer
        foreach (var op in _stack.Items.Where(o => o.Tool == AnnotationTool.Mosaic))
        {
            var rVirtual = op.GetNormalizedRect(cropPx);
            if (rVirtual.IsEmpty) continue;
            var rLocal = new PixelRect(rVirtual.X - cropPx.X, rVirtual.Y - cropPx.Y, rVirtual.Width, rVirtual.Height);
            MosaicProcessor.ApplyMosaic(cropBgra, dstStride, w, h, rLocal, op.MosaicBlockSizePx);
        }

        var baseCrop = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, cropBgra, dstStride);
        baseCrop.Freeze();

        BitmapSource finalBmp = baseCrop;
        var vectorOps = _stack.Items.Where(o => o.Tool != AnnotationTool.Mosaic).ToList();
        if (vectorOps.Count > 0)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(baseCrop, new Rect(0, 0, w, h));
                foreach (var op in vectorOps)
                {
                    var brush = new SolidColorBrush(op.Color);
                    brush.Freeze();
                    var pen = new Pen(brush, op.Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
                    pen.Freeze();

                    Point Local(Point pt) => new(pt.X - cropPx.X, pt.Y - cropPx.Y);

                    switch (op.Tool)
                    {
                        case AnnotationTool.Rectangle:
                        {
                            var rPx = CaptureGeometry.NormalizeSelection(op.StartPx.X, op.StartPx.Y, op.EndPx.X, op.EndPx.Y);
                            dc.DrawRoundedRectangle(null, pen, new Rect(rPx.X - cropPx.X, rPx.Y - cropPx.Y, Math.Max(1, rPx.Width), Math.Max(1, rPx.Height)), 2, 2);
                            break;
                        }
                        case AnnotationTool.Arrow:
                        {
                            var p1 = Local(op.StartPx);
                            var p2 = Local(op.EndPx);
                            dc.DrawLine(pen, p1, p2);
                            var dir = p1 - p2;
                            if (dir.Length >= 4)
                            {
                                dir.Normalize();
                                double len = Math.Max(12, op.Thickness * 4.2);
                                var perp = new Vector(-dir.Y, dir.X);
                                var geo = new StreamGeometry();
                                using (var gc = geo.Open())
                                {
                                    gc.BeginFigure(p2, true, true);
                                    gc.LineTo(p2 + dir * len + perp * (len * 0.45), true, false);
                                    gc.LineTo(p2 + dir * len - perp * (len * 0.45), true, false);
                                }
                                geo.Freeze();
                                dc.DrawGeometry(brush, null, geo);
                            }
                            break;
                        }
                        case AnnotationTool.Freehand when op.PointsPx.Count >= 2:
                        {
                            var geo = new StreamGeometry();
                            using (var gc = geo.Open())
                            {
                                gc.BeginFigure(Local(op.PointsPx[0]), false, false);
                                for (int i = 1; i < op.PointsPx.Count; i++) gc.LineTo(Local(op.PointsPx[i]), true, false);
                            }
                            geo.Freeze();
                            dc.DrawGeometry(null, pen, geo);
                            break;
                        }
                        case AnnotationTool.Text when !string.IsNullOrWhiteSpace(op.Text):
                        {
                            var ft = new FormattedText(
                                op.Text,
                                CultureInfo.CurrentUICulture,
                                FlowDirection.LeftToRight,
                                new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                                Math.Max(14, op.FontSizePx),
                                brush,
                                1.0);
                            dc.DrawText(ft, Local(op.StartPx));
                            break;
                        }
                    }
                }
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            finalBmp = rtb;
        }

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(finalBmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return (finalBmp, ms.ToArray());
    }
}
