using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using MyIsland.Core;
using MyIsland.Theme;
using IOPath = System.IO.Path;

namespace MyIsland.Modules.Office;

public partial class PdfWorkspaceWindow : Window
{
    static readonly int[] ZoomPresets = [50, 75, 100, 125, 150, 200, 250, 300];
    static readonly string[] PaletteHex = ["#E53935", "#FB8C00", "#FDD835", "#43A047", "#1E88E5", "#8E24AA"];
    static readonly double[] ThicknessChoices = [2, 4, 8, 14];

    readonly OfficeSettings _settings;
    readonly OfficeJobRunner? _runner;

    string _pdfPath = "";
    PdfDocument? _winPdfDoc;
    byte[]? _pdfBytes;
    int _pageCount;
    int _currentPage;
    int _zoomPercent = 100;
    int _viewerRotation;
    OfficeToolId _mode = OfficeToolId.PdfViewer;

    // Cached thumbnails (0-based source page index -> BitmapSource)
    readonly Dictionary<int, BitmapSource> _thumbCache = new();

    // Organize state
    sealed class OrganizeTileState
    {
        public int SourcePageIndex { get; set; }
        public int RotationDegrees { get; set; }
    }
    readonly List<OrganizeTileState> _organizeItems = [];
    readonly Stack<List<OrganizeTileState>> _organizeUndo = new();
    int _selectedOrganizeIndex = -1;
    int _dragStartOrganizeIndex = -1;
    Point _dragStartPoint;

    // Annotate state
    readonly Dictionary<int, List<PdfAnnotationItem>> _annotations = new();
    readonly Stack<(int PageIndex, PdfAnnotationItem Item)> _annotateUndo = new();
    PdfAnnotationKind _activeDrawTool = PdfAnnotationKind.Freehand;
    string _activeColorHex = PaletteHex[0];
    double _activeThickness = 4;
    bool _isDrawing;
    List<PdfNormPoint> _activeStroke = [];
    UIElement? _previewElement;
    TextBox? _activeTextInput;

    public PdfWorkspaceWindow(OfficeSettings settings, OfficeJobRunner? runner, OfficeToolId initialMode = OfficeToolId.PdfViewer)
    {
        InitializeComponent();
        _settings = settings;
        _runner = runner;
        _mode = initialMode is OfficeToolId.PdfOrganize or OfficeToolId.PdfAnnotate ? initialMode : OfficeToolId.PdfViewer;

        InitToolbarChoices();
        ApplyLocalization();
        ApplyMode(_mode);
        Loc.LanguageChanged += RefreshLocalization;
        Closed += (_, _) => Loc.LanguageChanged -= RefreshLocalization;
    }

    void RefreshLocalization()
    {
        ApplyLocalization();
        ApplyMode(_mode);
        if (_winPdfDoc is not null)
        {
            FileMetaText.Text = Loc.F("pdf.meta_pages", _pageCount, OfficeOutputPaths.FormatBytes(_pdfBytes?.LongLength ?? 0));
            _ = RenderThumbnailsAsync();
            RebuildOrganizeGrid();
        }
    }

    void ApplyLocalization()
    {
        Title = string.IsNullOrEmpty(_pdfPath) ? Loc.T("pdf.title") : $"{IOPath.GetFileName(_pdfPath)} · {Loc.T("pdf.title")}";
        OpenPdfBtn.Content = Loc.T("pdf.open");
        AutomationProperties.SetName(OpenPdfBtn, Loc.T("pdf.open_name"));
        if (string.IsNullOrEmpty(_pdfPath))
        {
            FileNameText.Text = Loc.T("pdf.no_file");
            StatusFooterText.Text = Loc.T("pdf.ready");
        }

        ModeViewerBtn.Content = Loc.T("pdf.mode.viewer");
        AutomationProperties.SetName(ModeViewerBtn, Loc.T("pdf.mode.viewer"));
        ModeOrganizeBtn.Content = Loc.T("pdf.mode.organize");
        AutomationProperties.SetName(ModeOrganizeBtn, Loc.T("pdf.mode.organize"));
        ModeAnnotateBtn.Content = Loc.T("pdf.mode.annotate");
        AutomationProperties.SetName(ModeAnnotateBtn, Loc.T("pdf.mode.annotate"));

        ExportOrganizeBtn.Content = Loc.T("pdf.save_organized");
        AutomationProperties.SetName(ExportOrganizeBtn, Loc.T("pdf.save_organized"));
        ExportAnnotateBtn.Content = Loc.T("pdf.export_annotated");
        AutomationProperties.SetName(ExportAnnotateBtn, Loc.T("pdf.export_annotated"));

        PrevPageBtn.ToolTip = Loc.T("pdf.prev_page");
        NextPageBtn.ToolTip = Loc.T("pdf.next_page");
        AutomationProperties.SetName(ViewerPageBox, Loc.T("pdf.page_box_name"));
        ZoomOutBtn.ToolTip = Loc.T("pdf.zoom_out");
        AutomationProperties.SetName(ZoomOutBtn, Loc.T("pdf.zoom_out"));
        AutomationProperties.SetName(ZoomCombo, Loc.T("pdf.zoom_name"));
        ZoomInBtn.ToolTip = Loc.T("pdf.zoom_in");
        AutomationProperties.SetName(ZoomInBtn, Loc.T("pdf.zoom_in"));
        FitWidthBtn.Content = Loc.T("pdf.fit_width");
        AutomationProperties.SetName(FitWidthBtn, Loc.T("pdf.fit_width"));
        RotateViewBtn.Content = Loc.T("pdf.rotate_view");
        AutomationProperties.SetName(RotateViewBtn, Loc.T("pdf.rotate_view"));

        OrgRotateLeftBtn.Content = Loc.T("pdf.org.rotate_left");
        AutomationProperties.SetName(OrgRotateLeftBtn, Loc.T("pdf.org.rotate_left"));
        OrgRotateRightBtn.Content = Loc.T("pdf.org.rotate_right");
        AutomationProperties.SetName(OrgRotateRightBtn, Loc.T("pdf.org.rotate_right"));
        OrgDuplicateBtn.Content = Loc.T("pdf.org.duplicate");
        AutomationProperties.SetName(OrgDuplicateBtn, Loc.T("pdf.org.duplicate"));
        OrgDeleteBtn.Content = Loc.T("pdf.org.delete");
        AutomationProperties.SetName(OrgDeleteBtn, Loc.T("pdf.org.delete"));
        OrgUndoBtn.Content = Loc.T("pdf.org.undo");
        AutomationProperties.SetName(OrgUndoBtn, Loc.T("pdf.org.undo"));
        OrgHintText.Text = Loc.T("pdf.org.hint");

        AnnPenBtn.Content = Loc.T("pdf.ann.pen");
        AutomationProperties.SetName(AnnPenBtn, Loc.T("pdf.ann.pen"));
        AnnHiBtn.Content = Loc.T("pdf.ann.highlighter");
        AutomationProperties.SetName(AnnHiBtn, Loc.T("pdf.ann.highlighter"));
        AnnRectBtn.Content = Loc.T("pdf.ann.rect");
        AutomationProperties.SetName(AnnRectBtn, Loc.T("pdf.ann.rect"));
        AnnArrowBtn.Content = Loc.T("pdf.ann.arrow");
        AutomationProperties.SetName(AnnArrowBtn, Loc.T("pdf.ann.arrow"));
        AnnTextBtn.Content = Loc.T("pdf.ann.text");
        AutomationProperties.SetName(AnnTextBtn, Loc.T("pdf.ann.text"));
        AnnStrokeLabel.Text = Loc.T("pdf.ann.stroke");
        AutomationProperties.SetName(ThicknessCombo, Loc.T("pdf.ann.stroke_name"));
        AnnUndoBtn.ToolTip = Loc.T("pdf.ann.undo");
        AnnClearBtn.ToolTip = Loc.T("pdf.ann.clear_page");
        AnnPrevBtn.ToolTip = Loc.T("pdf.prev_page");
        AnnNextBtn.ToolTip = Loc.T("pdf.next_page");
    }

    void InitToolbarChoices()
    {
        foreach (var z in ZoomPresets) ZoomCombo.Items.Add($"{z}%");
        ZoomCombo.SelectedIndex = Array.IndexOf(ZoomPresets, 100);

        ThicknessCombo.Items.Add("2 px");
        ThicknessCombo.Items.Add("4 px");
        ThicknessCombo.Items.Add("8 px");
        ThicknessCombo.Items.Add("14 px");
        ThicknessCombo.SelectedIndex = 1;

        RebuildColorSwatches();
    }

    void RebuildColorSwatches()
    {
        ColorPalettePanel.Children.Clear();
        foreach (var hex in PaletteHex)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            bool selected = string.Equals(hex, _activeColorHex, StringComparison.OrdinalIgnoreCase);

            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = brush,
                BorderThickness = new Thickness(selected ? 2 : 1),
                Margin = new Thickness(2, 0, 2, 0),
                Cursor = Cursors.Hand,
                ToolTip = Loc.F("pdf.color_tip", hex),
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, selected ? "TextPrimaryBrush" : "StrokeStrongBrush");
            swatch.MouseLeftButtonUp += (_, _) =>
            {
                _activeColorHex = hex;
                RebuildColorSwatches();
            };
            ColorPalettePanel.Children.Add(swatch);
        }
    }

    public async Task LoadPdfAsync(string pdfPath)
    {
        var full = IOPath.GetFullPath(pdfPath);
        if (!File.Exists(full)) return;

        try
        {
            StatusFooterText.Text = Loc.T("pdf.loading");
            var bytes = await File.ReadAllBytesAsync(full);
            using var ms = new MemoryStream(bytes, writable: false);
            using var ras = ms.AsRandomAccessStream();
            var doc = await PdfDocument.LoadFromStreamAsync(ras);

            _pdfPath = full;
            _pdfBytes = bytes;
            _winPdfDoc = doc;
            _pageCount = (int)doc.PageCount;
            _currentPage = 0;
            _viewerRotation = 0;
            _thumbCache.Clear();
            _annotations.Clear();
            _annotateUndo.Clear();
            _organizeUndo.Clear();
            _organizeItems.Clear();
            for (int i = 0; i < _pageCount; i++)
                _organizeItems.Add(new OrganizeTileState { SourcePageIndex = i, RotationDegrees = 0 });
            _selectedOrganizeIndex = _pageCount > 0 ? 0 : -1;

            FileNameText.Text = IOPath.GetFileName(full);
            FileNameText.ToolTip = full;
            FileMetaText.Text = Loc.F("pdf.meta_pages", _pageCount, OfficeOutputPaths.FormatBytes(bytes.LongLength));
            Title = $"{IOPath.GetFileName(full)} · {Loc.T("pdf.title")}";

            await RenderThumbnailsAsync();
            await RenderCurrentPageAsync();
            RebuildOrganizeGrid();
            StatusFooterText.Text = Loc.F("pdf.loaded", IOPath.GetFileName(full), _pageCount);
        }
        catch (Exception ex)
        {
            StatusFooterText.Text = Loc.F("pdf.open_failed", ex.Message);
        }
    }

    async Task RenderThumbnailsAsync()
    {
        ThumbnailRail.Children.Clear();
        if (_winPdfDoc is null) return;

        for (int i = 0; i < _pageCount; i++)
        {
            int idx = i;
            var png = await PdfRenderHelper.RenderPageFromDocAsync(_winPdfDoc, idx, 72, maxWidthPx: 140);
            var bmp = PdfRenderHelper.DecodeFrozenBitmap(png, 140);
            _thumbCache[idx] = bmp;

            var img = new Image
            {
                Source = bmp,
                Width = 104,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var lbl = new TextBlock
            {
                Text = Loc.F("pdf.page_n", idx + 1),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
            };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            var sp = new StackPanel();
            sp.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(3), Child = img });
            sp.Children.Add(lbl);

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                Tag = idx,
                Child = sp,
            };
            card.SetResourceReference(Border.BackgroundProperty, idx == _currentPage ? "AccentSoftBrush" : "CardBrush");
            card.SetResourceReference(Border.BorderBrushProperty, idx == _currentPage ? "AccentBrush" : "StrokeBrush");
            card.MouseLeftButtonUp += async (_, _) =>
            {
                _currentPage = idx;
                await RenderCurrentPageAsync();
            };
            ThumbnailRail.Children.Add(card);
        }
    }

    void HighlightActiveThumbnail()
    {
        foreach (var child in ThumbnailRail.Children.OfType<Border>())
        {
            bool active = child.Tag is int i && i == _currentPage;
            child.SetResourceReference(Border.BackgroundProperty, active ? "AccentSoftBrush" : "CardBrush");
            child.SetResourceReference(Border.BorderBrushProperty, active ? "AccentBrush" : "StrokeBrush");
        }
    }

    async Task RenderCurrentPageAsync()
    {
        if (_winPdfDoc is null || _pageCount == 0) return;
        CommitActiveTextBox();
        _currentPage = Math.Clamp(_currentPage, 0, _pageCount - 1);

        int renderDpi = Math.Clamp((int)Math.Round(150 * (_zoomPercent / 100.0)), 96, 360);
        var png = await PdfRenderHelper.RenderPageFromDocAsync(_winPdfDoc, _currentPage, renderDpi);
        var bmp = PdfRenderHelper.DecodeFrozenBitmap(png);

        using var page = _winPdfDoc.GetPage((uint)_currentPage);
        double zoomScale = _zoomPercent / 100.0;
        double displayW = page.Size.Width * zoomScale;
        double displayH = page.Size.Height * zoomScale;

        PageSurfaceGrid.Width = displayW;
        PageSurfaceGrid.Height = displayH;
        PageSurfaceGrid.LayoutTransform = _mode == OfficeToolId.PdfViewer && _viewerRotation != 0
            ? new RotateTransform(_viewerRotation)
            : Transform.Identity;

        PageImage.Source = bmp;
        ViewerPageBox.Text = (_currentPage + 1).ToString();
        ViewerTotalPagesText.Text = $"/ {_pageCount}";
        AnnotatePageText.Text = $"{_currentPage + 1} / {_pageCount}";

        HighlightActiveThumbnail();
        RedrawPageAnnotations();
    }

    // ---------- Mode Switching ----------

    void OnModeButtonChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<OfficeToolId>(tag, out var m))
            ApplyMode(m);
    }

    public void ApplyMode(OfficeToolId mode)
    {
        _mode = mode;
        if (ViewerToolbar is null) return;

        CommitActiveTextBox();

        ModeViewerBtn.IsChecked = mode == OfficeToolId.PdfViewer;
        ModeOrganizeBtn.IsChecked = mode == OfficeToolId.PdfOrganize;
        ModeAnnotateBtn.IsChecked = mode == OfficeToolId.PdfAnnotate;

        ViewerToolbar.Visibility = mode == OfficeToolId.PdfViewer ? Visibility.Visible : Visibility.Collapsed;
        OrganizeToolbar.Visibility = mode == OfficeToolId.PdfOrganize ? Visibility.Visible : Visibility.Collapsed;
        AnnotateToolbar.Visibility = mode == OfficeToolId.PdfAnnotate ? Visibility.Visible : Visibility.Collapsed;

        ExportOrganizeBtn.Visibility = mode == OfficeToolId.PdfOrganize ? Visibility.Visible : Visibility.Collapsed;
        ExportAnnotateBtn.Visibility = mode == OfficeToolId.PdfAnnotate ? Visibility.Visible : Visibility.Collapsed;

        CanvasWorkspaceGrid.Visibility = mode == OfficeToolId.PdfOrganize ? Visibility.Collapsed : Visibility.Visible;
        OrganizeWorkspaceScroll.Visibility = mode == OfficeToolId.PdfOrganize ? Visibility.Visible : Visibility.Collapsed;
        AnnotationCanvas.Visibility = mode == OfficeToolId.PdfAnnotate ? Visibility.Visible : Visibility.Collapsed;

        ModeHintFooterText.Text = mode switch
        {
            OfficeToolId.PdfViewer => Loc.T("pdf.hint.viewer"),
            OfficeToolId.PdfOrganize => Loc.T("pdf.hint.organize"),
            OfficeToolId.PdfAnnotate => Loc.T("pdf.hint.annotate"),
            _ => "",
        };

        if (mode == OfficeToolId.PdfOrganize) RebuildOrganizeGrid();
        else if (_winPdfDoc is not null) _ = RenderCurrentPageAsync();
    }

    // ---------- Viewer Controls ----------

    async void OnOpenPdfClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("pdf.open_dialog_title"),
            Filter = Loc.T("pdf.open_dialog_filter"),
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) == true)
            await LoadPdfAsync(dlg.FileName);
    }

    async void OnPrevPageClick(object sender, RoutedEventArgs e)
    {
        if (_currentPage > 0)
        {
            _currentPage--;
            await RenderCurrentPageAsync();
        }
    }

    async void OnNextPageClick(object sender, RoutedEventArgs e)
    {
        if (_currentPage < _pageCount - 1)
        {
            _currentPage++;
            await RenderCurrentPageAsync();
        }
    }

    async void OnPageBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (int.TryParse(ViewerPageBox.Text, out int pageNum) && pageNum >= 1 && pageNum <= _pageCount)
        {
            _currentPage = pageNum - 1;
            await RenderCurrentPageAsync();
        }
        else
        {
            ViewerPageBox.Text = (_currentPage + 1).ToString();
        }
    }

    async void OnZoomComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ZoomCombo.SelectedIndex < 0 || ZoomCombo.SelectedIndex >= ZoomPresets.Length) return;
        _zoomPercent = ZoomPresets[ZoomCombo.SelectedIndex];
        await RenderCurrentPageAsync();
    }

    async void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        var idx = Array.FindLastIndex(ZoomPresets, z => z < _zoomPercent);
        if (idx >= 0)
        {
            ZoomCombo.SelectedIndex = idx;
            await RenderCurrentPageAsync();
        }
    }

    async void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        var idx = Array.FindIndex(ZoomPresets, z => z > _zoomPercent);
        if (idx >= 0)
        {
            ZoomCombo.SelectedIndex = idx;
            await RenderCurrentPageAsync();
        }
    }

    async void OnFitWidthClick(object sender, RoutedEventArgs e)
    {
        if (_winPdfDoc is null || _pageCount == 0) return;
        using var page = _winPdfDoc.GetPage((uint)_currentPage);
        double availW = Math.Max(200, PageScrollViewer.ActualWidth - 72);
        double pageW = _viewerRotation is 90 or 270 ? page.Size.Height : page.Size.Width;
        _zoomPercent = Math.Clamp((int)Math.Round(availW * 100.0 / Math.Max(1, pageW)), 50, 300);
        await RenderCurrentPageAsync();
    }

    async void OnRotateViewerClick(object sender, RoutedEventArgs e)
    {
        _viewerRotation = (_viewerRotation + 90) % 360;
        await RenderCurrentPageAsync();
    }

    // ---------- Organize Mode ----------

    void PushOrganizeUndo() =>
        _organizeUndo.Push(_organizeItems.Select(x => new OrganizeTileState
        {
            SourcePageIndex = x.SourcePageIndex,
            RotationDegrees = x.RotationDegrees,
        }).ToList());

    void RebuildOrganizeGrid()
    {
        if (OrganizeWrapPanel is null) return;
        OrganizeWrapPanel.Children.Clear();

        for (int i = 0; i < _organizeItems.Count; i++)
        {
            int tileIdx = i;
            var item = _organizeItems[i];
            bool selected = tileIdx == _selectedOrganizeIndex;

            var img = new Image
            {
                Source = _thumbCache.GetValueOrDefault(item.SourcePageIndex),
                MaxWidth = 128,
                MaxHeight = 148,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                LayoutTransform = item.RotationDegrees != 0 ? new RotateTransform(item.RotationDegrees) : Transform.Identity,
            };

            var imgBox = new Border
            {
                Width = 136,
                Height = 152,
                Background = Brushes.White,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4),
                Child = img,
            };

            var captionText = item.RotationDegrees != 0
                ? Loc.F("pdf.page_tile_rot", tileIdx + 1, item.SourcePageIndex + 1, item.RotationDegrees)
                : Loc.F("pdf.page_tile", tileIdx + 1, item.SourcePageIndex + 1);

            var caption = new TextBlock
            {
                Text = captionText,
                FontSize = 11,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 136,
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, selected ? "AccentBrush" : "TextPrimaryBrush");

            var sp = new StackPanel();
            sp.Children.Add(imgBox);
            sp.Children.Add(caption);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(selected ? 2 : 1),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 12, 12),
                Cursor = Cursors.Hand,
                AllowDrop = true,
                Tag = tileIdx,
                Child = sp,
            };
            card.SetResourceReference(Border.BackgroundProperty, selected ? "AccentSoftBrush" : "CardBrush");
            card.SetResourceReference(Border.BorderBrushProperty, selected ? "AccentBrush" : "StrokeBrush");

            card.PreviewMouseLeftButtonDown += (_, e) =>
            {
                _selectedOrganizeIndex = tileIdx;
                _dragStartOrganizeIndex = tileIdx;
                _dragStartPoint = e.GetPosition(OrganizeWrapPanel);
                RebuildOrganizeGrid();
            };
            card.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _dragStartOrganizeIndex < 0) return;
                var delta = e.GetPosition(OrganizeWrapPanel) - _dragStartPoint;
                if (Math.Abs(delta.X) > 6 || Math.Abs(delta.Y) > 6)
                {
                    int from = _dragStartOrganizeIndex;
                    _dragStartOrganizeIndex = -1;
                    DragDrop.DoDragDrop(card, new DataObject("MyIslandOrganizeIndex", from), DragDropEffects.Move);
                }
            };
            card.DragOver += (_, e) =>
            {
                if (e.Data.GetDataPresent("MyIslandOrganizeIndex"))
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                }
            };
            card.Drop += (_, e) =>
            {
                if (e.Data.GetData("MyIslandOrganizeIndex") is int fromIdx && fromIdx != tileIdx
                    && fromIdx >= 0 && fromIdx < _organizeItems.Count)
                {
                    e.Handled = true;
                    PushOrganizeUndo();
                    var moved = _organizeItems[fromIdx];
                    _organizeItems.RemoveAt(fromIdx);
                    _organizeItems.Insert(tileIdx, moved);
                    _selectedOrganizeIndex = tileIdx;
                    RebuildOrganizeGrid();
                }
            };

            OrganizeWrapPanel.Children.Add(card);
        }
    }

    void OnOrganizeRotateLeftClick(object sender, RoutedEventArgs e) => RotateSelectedOrganize(-90);
    void OnOrganizeRotateRightClick(object sender, RoutedEventArgs e) => RotateSelectedOrganize(90);

    void RotateSelectedOrganize(int delta)
    {
        if (_selectedOrganizeIndex < 0 || _selectedOrganizeIndex >= _organizeItems.Count) return;
        PushOrganizeUndo();
        var item = _organizeItems[_selectedOrganizeIndex];
        item.RotationDegrees = ((item.RotationDegrees + delta) % 360 + 360) % 360;
        RebuildOrganizeGrid();
    }

    void OnOrganizeDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (_selectedOrganizeIndex < 0 || _selectedOrganizeIndex >= _organizeItems.Count) return;
        PushOrganizeUndo();
        var src = _organizeItems[_selectedOrganizeIndex];
        _organizeItems.Insert(_selectedOrganizeIndex + 1, new OrganizeTileState
        {
            SourcePageIndex = src.SourcePageIndex,
            RotationDegrees = src.RotationDegrees,
        });
        _selectedOrganizeIndex++;
        RebuildOrganizeGrid();
    }

    void OnOrganizeDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_organizeItems.Count <= 1 || _selectedOrganizeIndex < 0 || _selectedOrganizeIndex >= _organizeItems.Count) return;
        PushOrganizeUndo();
        _organizeItems.RemoveAt(_selectedOrganizeIndex);
        _selectedOrganizeIndex = Math.Clamp(_selectedOrganizeIndex, 0, _organizeItems.Count - 1);
        RebuildOrganizeGrid();
    }

    void OnOrganizeUndoClick(object sender, RoutedEventArgs e)
    {
        if (_organizeUndo.Count == 0) return;
        _organizeItems.Clear();
        _organizeItems.AddRange(_organizeUndo.Pop());
        _selectedOrganizeIndex = Math.Clamp(_selectedOrganizeIndex, 0, _organizeItems.Count - 1);
        RebuildOrganizeGrid();
    }

    async void OnSaveOrganizedClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_pdfPath) || _organizeItems.Count == 0) return;
        try
        {
            StatusFooterText.Text = Loc.T("pdf.saving_organized");
            var specs = _organizeItems.Select(x => new OrganizedPageSpec(x.SourcePageIndex, x.RotationDegrees)).ToList();
            var dir = OfficeOutputPaths.ResolveOutputDir(_settings, _pdfPath);
            var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { IOPath.GetFullPath(_pdfPath) };
            var result = await Task.Run(() => PdfToolsEngine.SaveOrganizedPdf(_pdfPath, specs, dir, forbidden));
            _runner?.NotifyWorkspaceSaved(OfficeToolId.PdfOrganize, result);
            StatusFooterText.Text = Loc.F("pdf.saved", result.PrimaryOutputPath);
        }
        catch (Exception ex)
        {
            StatusFooterText.Text = Loc.F("pdf.save_failed", ex.Message);
        }
    }

    // ---------- Annotate Mode ----------

    void OnAnnotateToolChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<PdfAnnotationKind>(tag, out var kind))
        {
            CommitActiveTextBox();
            _activeDrawTool = kind;
        }
    }

    void OnThicknessChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThicknessCombo.SelectedIndex >= 0 && ThicknessCombo.SelectedIndex < ThicknessChoices.Length)
            _activeThickness = ThicknessChoices[ThicknessCombo.SelectedIndex];
    }

    void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_mode != OfficeToolId.PdfAnnotate || _winPdfDoc is null) return;
        var pos = e.GetPosition(AnnotationCanvas);
        double w = Math.Max(1, AnnotationCanvas.ActualWidth);
        double h = Math.Max(1, AnnotationCanvas.ActualHeight);
        var norm = new PdfNormPoint(Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));

        if (_activeDrawTool == PdfAnnotationKind.Text)
        {
            CommitActiveTextBox();
            SpawnInlineTextBox(pos, norm);
            return;
        }

        _isDrawing = true;
        _activeStroke = [norm];
        _previewElement = null;
        AnnotationCanvas.CaptureMouse();
    }

    void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDrawing || _mode != OfficeToolId.PdfAnnotate) return;
        var pos = e.GetPosition(AnnotationCanvas);
        double w = Math.Max(1, AnnotationCanvas.ActualWidth);
        double h = Math.Max(1, AnnotationCanvas.ActualHeight);
        var norm = new PdfNormPoint(Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));

        if (_activeDrawTool is PdfAnnotationKind.Freehand or PdfAnnotationKind.Highlighter)
            _activeStroke.Add(norm);
        else if (_activeStroke.Count >= 2)
            _activeStroke[1] = norm;
        else
            _activeStroke.Add(norm);

        if (_previewElement is not null)
            AnnotationCanvas.Children.Remove(_previewElement);

        var previewItem = new PdfAnnotationItem(_activeDrawTool, _activeColorHex, _activeThickness, _activeStroke);
        _previewElement = CreateAnnotationElement(previewItem, w, h);
        if (_previewElement is not null)
            AnnotationCanvas.Children.Add(_previewElement);
    }

    void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDrawing) return;
        _isDrawing = false;
        AnnotationCanvas.ReleaseMouseCapture();

        if (_previewElement is not null)
        {
            AnnotationCanvas.Children.Remove(_previewElement);
            _previewElement = null;
        }

        if (_activeStroke.Count >= 2)
        {
            var item = new PdfAnnotationItem(_activeDrawTool, _activeColorHex, _activeThickness, _activeStroke.ToList());
            AddAnnotationItem(_currentPage, item);
        }
        _activeStroke.Clear();
    }

    void SpawnInlineTextBox(Point canvasPos, PdfNormPoint normPos)
    {
        var tb = new TextBox
        {
            MinWidth = 120,
            MaxWidth = 300,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_activeColorHex)),
            Background = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)),
            AcceptsReturn = false,
            Tag = normPos,
            Padding = new Thickness(6, 3, 6, 3),
        };
        AutomationProperties.SetName(tb, Loc.T("pdf.text_input_name"));
        Canvas.SetLeft(tb, canvasPos.X);
        Canvas.SetTop(tb, canvasPos.Y);
        tb.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter) { CommitActiveTextBox(); ke.Handled = true; }
            else if (ke.Key == Key.Escape)
            {
                AnnotationCanvas.Children.Remove(tb);
                _activeTextInput = null;
                ke.Handled = true;
            }
        };
        tb.LostKeyboardFocus += (_, _) => CommitActiveTextBox();
        AnnotationCanvas.Children.Add(tb);
        _activeTextInput = tb;
        tb.Focus();
    }

    void CommitActiveTextBox()
    {
        var tb = _activeTextInput;
        if (tb is null) return;
        _activeTextInput = null;
        var text = tb.Text?.Trim() ?? "";
        var norm = tb.Tag is PdfNormPoint p ? p : new PdfNormPoint(0.1, 0.1);
        AnnotationCanvas.Children.Remove(tb);

        if (!string.IsNullOrEmpty(text))
        {
            var item = new PdfAnnotationItem(PdfAnnotationKind.Text, _activeColorHex, _activeThickness, [norm], text, FontSize: 15);
            AddAnnotationItem(_currentPage, item);
        }
    }

    void AddAnnotationItem(int pageIndex, PdfAnnotationItem item)
    {
        if (!_annotations.TryGetValue(pageIndex, out var list))
        {
            list = [];
            _annotations[pageIndex] = list;
        }
        list.Add(item);
        _annotateUndo.Push((pageIndex, item));
        RedrawPageAnnotations();
    }

    void RedrawPageAnnotations()
    {
        AnnotationCanvas.Children.Clear();
        if (!_annotations.TryGetValue(_currentPage, out var list) || list.Count == 0) return;

        double w = PageSurfaceGrid.Width;
        double h = PageSurfaceGrid.Height;
        foreach (var item in list)
        {
            var el = CreateAnnotationElement(item, w, h);
            if (el is not null) AnnotationCanvas.Children.Add(el);
        }
    }

    static UIElement? CreateAnnotationElement(PdfAnnotationItem item, double w, double h)
    {
        var c = (Color)ColorConverter.ConvertFromString(item.HexColor);
        double scale = w / 600.0;
        double strokeW = Math.Max(1.0, item.Thickness * scale);

        switch (item.Kind)
        {
            case PdfAnnotationKind.Freehand when item.Points.Count >= 2:
            {
                var poly = new Polyline
                {
                    Stroke = new SolidColorBrush(c),
                    StrokeThickness = strokeW,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Points = new PointCollection(item.Points.Select(p => new Point(p.X * w, p.Y * h))),
                };
                return poly;
            }
            case PdfAnnotationKind.Highlighter when item.Points.Count >= 2:
            {
                var poly = new Polyline
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(95, c.R, c.G, c.B)),
                    StrokeThickness = Math.Max(10, strokeW * 3.2),
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Points = new PointCollection(item.Points.Select(p => new Point(p.X * w, p.Y * h))),
                };
                return poly;
            }
            case PdfAnnotationKind.Rectangle when item.Points.Count >= 2:
            {
                var p1 = item.Points[0];
                var p2 = item.Points[^1];
                var rect = new Rectangle
                {
                    Stroke = new SolidColorBrush(c),
                    StrokeThickness = strokeW,
                    Width = Math.Max(2, Math.Abs(p2.X - p1.X) * w),
                    Height = Math.Max(2, Math.Abs(p2.Y - p1.Y) * h),
                };
                Canvas.SetLeft(rect, Math.Min(p1.X, p2.X) * w);
                Canvas.SetTop(rect, Math.Min(p1.Y, p2.Y) * h);
                return rect;
            }
            case PdfAnnotationKind.Arrow when item.Points.Count >= 2:
            {
                var a = new Point(item.Points[0].X * w, item.Points[0].Y * h);
                var b = new Point(item.Points[^1].X * w, item.Points[^1].Y * h);
                var g = new GeometryGroup();
                g.Children.Add(new LineGeometry(a, b));
                double dx = b.X - a.X, dy = b.Y - a.Y;
                if (Math.Sqrt(dx * dx + dy * dy) > 4)
                {
                    double head = Math.Max(8, strokeW * 3.8);
                    double ang = Math.Atan2(dy, dx);
                    var p1 = new Point(b.X - head * Math.Cos(ang - Math.PI / 6.5), b.Y - head * Math.Sin(ang - Math.PI / 6.5));
                    var p2 = new Point(b.X - head * Math.Cos(ang + Math.PI / 6.5), b.Y - head * Math.Sin(ang + Math.PI / 6.5));
                    g.Children.Add(new LineGeometry(b, p1));
                    g.Children.Add(new LineGeometry(b, p2));
                }
                return new System.Windows.Shapes.Path
                {
                    Stroke = new SolidColorBrush(c),
                    StrokeThickness = strokeW,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = g,
                };
            }
            case PdfAnnotationKind.Text when item.Points.Count >= 1 && !string.IsNullOrWhiteSpace(item.Text):
            {
                var pt = item.Points[0];
                var tb = new TextBlock
                {
                    Text = item.Text,
                    Foreground = new SolidColorBrush(c),
                    FontSize = Math.Max(10, item.FontSize * scale),
                    FontWeight = FontWeights.SemiBold,
                };
                Canvas.SetLeft(tb, pt.X * w);
                Canvas.SetTop(tb, pt.Y * h);
                return tb;
            }
        }
        return null;
    }

    void OnAnnotateUndoClick(object sender, RoutedEventArgs e)
    {
        if (_annotateUndo.Count == 0) return;
        var (pageIdx, item) = _annotateUndo.Pop();
        if (_annotations.TryGetValue(pageIdx, out var list))
            list.Remove(item);
        if (pageIdx == _currentPage) RedrawPageAnnotations();
    }

    void OnAnnotateClearPageClick(object sender, RoutedEventArgs e)
    {
        CommitActiveTextBox();
        if (_annotations.Remove(_currentPage))
            RedrawPageAnnotations();
    }

    async void OnSaveAnnotatedClick(object sender, RoutedEventArgs e)
    {
        CommitActiveTextBox();
        if (string.IsNullOrEmpty(_pdfPath)) return;
        try
        {
            StatusFooterText.Text = Loc.T("pdf.saving_annotated");
            var dict = _annotations.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<PdfAnnotationItem>)kv.Value.ToList());
            var dir = OfficeOutputPaths.ResolveOutputDir(_settings, _pdfPath);
            var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { IOPath.GetFullPath(_pdfPath) };
            var result = await Task.Run(() => PdfToolsEngine.SaveAnnotatedPdf(_pdfPath, dict, dir, forbidden));
            _runner?.NotifyWorkspaceSaved(OfficeToolId.PdfAnnotate, result);
            StatusFooterText.Text = Loc.F("pdf.exported", result.PrimaryOutputPath);
        }
        catch (Exception ex)
        {
            StatusFooterText.Text = Loc.F("pdf.export_failed", ex.Message);
        }
    }

    void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (_mode == OfficeToolId.PdfAnnotate && _activeTextInput is null)
            {
                OnAnnotateUndoClick(sender, e);
                e.Handled = true;
            }
            else if (_mode == OfficeToolId.PdfOrganize)
            {
                OnOrganizeUndoClick(sender, e);
                e.Handled = true;
            }
        }
    }
}
