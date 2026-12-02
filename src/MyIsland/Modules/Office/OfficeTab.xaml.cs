using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Office;

public partial class OfficeTab : UserControl
{
    readonly ModuleContext _ctx;
    readonly OfficeState _state;
    readonly OfficeSettings _settings;
    readonly OfficeJobRunner _runner;
    readonly Action<OfficeToolId, string?> _openWorkspace;
    readonly OfficeBatchOptions _options = new();

    OfficeGroup _filter = OfficeGroup.All;
    string _searchQuery = "";

    public OfficeTab(
        ModuleContext ctx,
        OfficeState state,
        OfficeSettings settings,
        OfficeJobRunner runner,
        Action<OfficeToolId, string?> openWorkspace)
    {
        InitializeComponent();
        _ctx = ctx;
        _state = state;
        _settings = settings;
        _runner = runner;
        _openWorkspace = openWorkspace;

        _options.ImageQuality = Math.Clamp(settings.DefaultImageQuality, 30, 95);
        _options.PdfCompression = settings.DefaultPdfCompression;

        _state.PropertyChanged += OnStatePropertyChanged;
        _state.Queue.CollectionChanged += (_, _) => RefreshQueueUi();
        _state.Results.CollectionChanged += (_, _) => RefreshResultsUi();

        RebuildCatalogCards();
        SyncStateToUi();
    }

    // ---------- Catalog View ----------

    void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchBox.Text?.Trim() ?? "";
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        RebuildCatalogCards();
    }

    void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<OfficeGroup>(tag, out var g))
        {
            _filter = g;
            RebuildCatalogCards();
        }
    }

    void RebuildCatalogCards()
    {
        if (ToolsGrid is null) return;
        ToolsGrid.Children.Clear();

        var query = _searchQuery;
        var filtered = OfficeToolRegistry.All.Where(t =>
            (_filter == OfficeGroup.All || t.Group == _filter) &&
            (string.IsNullOrEmpty(query)
             || t.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
             || t.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
             || t.GroupLabel.Contains(query, StringComparison.OrdinalIgnoreCase)));

        foreach (var tool in filtered)
            ToolsGrid.Children.Add(BuildToolCard(tool));
    }

    FrameworkElement BuildToolCard(OfficeToolDescriptor tool)
    {
        var icon = new TextBlock
        {
            Text = tool.Glyph,
            Style = (Style)FindResource("Glyph"),
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var iconTile = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon,
        };
        iconTile.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        iconTile.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");

        var title = new TextBlock
        {
            Text = tool.Title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var badgeText = tool.IsWorkspace ? "Workspace" : tool.GroupLabel;
        var badgeLabel = new TextBlock
        {
            Text = badgeText,
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        badgeLabel.SetResourceReference(TextBlock.ForegroundProperty, tool.IsWorkspace ? "AccentBrush" : "TextTertiaryBrush");

        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeLabel,
        };
        badge.SetResourceReference(Border.BackgroundProperty, tool.IsWorkspace ? "AccentSoftBrush" : "ControlBrush");

        var topRow = new StackPanel { Orientation = Orientation.Horizontal };
        topRow.Children.Add(title);
        topRow.Children.Add(badge);

        var sub = new TextBlock
        {
            Text = tool.Subtitle,
            Style = (Style)FindResource("Caption"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(topRow);
        textCol.Children.Add(sub);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(iconTile, 0);
        Grid.SetColumn(textCol, 1);
        grid.Children.Add(iconTile);
        grid.Children.Add(textCol);

        var btn = new Button
        {
            Content = grid,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(10, 8, 10, 8),
            ToolTip = tool.Subtitle,
            AllowDrop = true,
        };
        AutomationProperties.SetName(btn, tool.Title);
        btn.Click += (_, _) => ActivateTool(tool);
        btn.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        btn.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                ActivateToolWithFiles(tool, files);
            }
        };
        return btn;
    }

    public void ActivateToolById(OfficeToolId toolId, string[]? files = null)
    {
        var tool = OfficeToolRegistry.Get(toolId);
        if (files is { Length: > 0 }) ActivateToolWithFiles(tool, files);
        else ActivateTool(tool);
    }

    void ActivateTool(OfficeToolDescriptor tool)
    {
        if (tool.IsWorkspace)
        {
            string? picked = null;
            using (_ctx.Shell.HoldOpen())
            {
                var dlg = new OpenFileDialog
                {
                    Title = $"Chọn tệp PDF cho {tool.Title}",
                    Filter = tool.FileDialogFilter,
                    Multiselect = false,
                };
                if (dlg.ShowDialog() == true)
                    picked = dlg.FileName;
            }
            if (!string.IsNullOrWhiteSpace(picked))
                _openWorkspace(tool.Id, picked);
            return;
        }

        SwitchToBatchTool(tool);
    }

    void ActivateToolWithFiles(OfficeToolDescriptor tool, string[] files)
    {
        var accepted = FilterAcceptedFiles(tool, files);
        if (tool.IsWorkspace)
        {
            var first = accepted.FirstOrDefault() ?? files.FirstOrDefault(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(first))
                _openWorkspace(tool.Id, first);
            return;
        }

        SwitchToBatchTool(tool);
        AddFilesToQueue(accepted);
    }

    internal void SwitchToBatchTool(OfficeToolDescriptor tool)
    {
        _state.ActiveTool = tool.Id;
        _state.Queue.Clear();
        _state.Results.Clear();
        _state.HasResults = false;
        _state.StatusMessage = "";
        _state.HasError = false;
        _state.IsToolView = true;

        ToolHeaderGlyph.Text = tool.Glyph;
        ToolHeaderTitle.Text = tool.Title;
        ToolHeaderSubtitle.Text = tool.Subtitle;
        AcceptedExtHint.Text = $"Hỗ trợ: {string.Join(", ", tool.AcceptedExtensions)}";
        QueueTabBtn.IsChecked = true;

        BuildOptionsFor(tool.Id);
        RefreshOutputDirLabel();
        RefreshQueueUi();
        RefreshResultsUi();
    }

    void OnBackToCatalogClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsRunning) return;
        _state.IsToolView = false;
    }

    void OnOpenSettingsClick(object sender, RoutedEventArgs e) =>
        _ctx.Shell.OpenSettings(OfficeModule.ModuleId);

    // ---------- Drag & Drop & Queue ----------

    void OnRootDragOver(object sender, DragEventArgs e)
    {
        if (_state.IsToolView && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    void OnRootDrop(object sender, DragEventArgs e)
    {
        if (!_state.IsToolView || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled = true;
        var tool = OfficeToolRegistry.Get(_state.ActiveTool);
        AddFilesToQueue(FilterAcceptedFiles(tool, files));
    }

    void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsRunning) return;
        var tool = OfficeToolRegistry.Get(_state.ActiveTool);
        string[] picked = [];
        using (_ctx.Shell.HoldOpen())
        {
            var dlg = new OpenFileDialog
            {
                Title = $"Chọn tệp cho {tool.Title}",
                Filter = tool.FileDialogFilter,
                Multiselect = true,
            };
            if (dlg.ShowDialog() == true)
                picked = dlg.FileNames;
        }
        if (picked.Length > 0)
            AddFilesToQueue(FilterAcceptedFiles(tool, picked));
    }

    static List<string> FilterAcceptedFiles(OfficeToolDescriptor tool, IEnumerable<string> rawPaths)
    {
        var accepted = new List<string>();
        foreach (var raw in rawPaths)
        {
            if (File.Exists(raw))
            {
                var ext = Path.GetExtension(raw).ToLowerInvariant();
                if (tool.AcceptedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    accepted.Add(Path.GetFullPath(raw));
            }
            else if (Directory.Exists(raw))
            {
                foreach (var f in Directory.EnumerateFiles(raw))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (tool.AcceptedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                        accepted.Add(Path.GetFullPath(f));
                }
            }
        }
        return accepted;
    }

    void AddFilesToQueue(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (_state.Queue.Any(q => string.Equals(q.FullPath, p, StringComparison.OrdinalIgnoreCase)))
                continue;
            _state.Queue.Add(new OfficeQueueItem(p));
        }
        _state.NotifyQueueChanged();
        QueueTabBtn.IsChecked = true;
        RefreshOutputDirLabel();
        RefreshQueueUi();
    }

    void OnClearQueueClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsRunning) return;
        _state.Queue.Clear();
        _state.NotifyQueueChanged();
        RefreshQueueUi();
    }

    void OnSubListTabChanged(object sender, RoutedEventArgs e)
    {
        if (QueuePanel is null || ResultsPanel is null) return;
        bool showQueue = QueueTabBtn.IsChecked == true;
        QueuePanel.Visibility = showQueue ? Visibility.Visible : Visibility.Collapsed;
        ResultsPanel.Visibility = showQueue ? Visibility.Collapsed : Visibility.Visible;
        ClearQueueBtn.Visibility = showQueue && _state.Queue.Count > 0 && !_state.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshQueueUi()
    {
        if (QueueListControl is null) return;
        QueueListControl.Items.Clear();
        bool isPdfMerge = _state.ActiveTool == OfficeToolId.PdfMerge;

        for (int i = 0; i < _state.Queue.Count; i++)
        {
            var item = _state.Queue[i];
            int idx = i;

            var nameBlock = new TextBlock
            {
                Text = item.FileName,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = item.FullPath,
                VerticalAlignment = VerticalAlignment.Center,
            };
            nameBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var sizeBlock = new TextBlock
            {
                Text = item.SizeText,
                Style = (Style)FindResource("Muted"),
                FontSize = 10.5,
                Margin = new Thickness(0, 1, 0, 0),
            };

            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            infoStack.Children.Add(nameBlock);
            infoStack.Children.Add(sizeBlock);

            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(infoStack, 0);
            row.Children.Add(infoStack);

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            if (isPdfMerge)
            {
                var rangeBox = new TextBox
                {
                    Width = 64,
                    Padding = new Thickness(6, 3, 6, 3),
                    FontSize = 11,
                    Text = item.PageRange,
                    ToolTip = "Khoảng trang (trống = tất cả, ví dụ 1-3, 5)",
                    Margin = new Thickness(0, 0, 4, 0),
                };
                AutomationProperties.SetName(rangeBox, $"Khoảng trang cho {item.FileName}");
                rangeBox.TextChanged += (_, _) => item.PageRange = rangeBox.Text;
                right.Children.Add(rangeBox);
            }

            if (_state.Queue.Count > 1)
            {
                var upBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 22,
                    Height = 22,
                    Content = "\uE70E",
                    ToolTip = "Di chuyển lên",
                    IsEnabled = idx > 0 && !_state.IsRunning,
                };
                upBtn.Click += (_, _) => MoveQueueItem(idx, idx - 1);

                var downBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 22,
                    Height = 22,
                    Content = "\uE70D",
                    ToolTip = "Di chuyển xuống",
                    IsEnabled = idx < _state.Queue.Count - 1 && !_state.IsRunning,
                };
                downBtn.Click += (_, _) => MoveQueueItem(idx, idx + 1);

                right.Children.Add(upBtn);
                right.Children.Add(downBtn);
            }

            var delBtn = new Button
            {
                Style = (Style)FindResource("IconButton"),
                Width = 22,
                Height = 22,
                Content = Glyphs.Close,
                ToolTip = "Xóa khỏi hàng đợi",
                IsEnabled = !_state.IsRunning,
            };
            delBtn.Click += (_, _) =>
            {
                _state.Queue.Remove(item);
                _state.NotifyQueueChanged();
                RefreshQueueUi();
            };
            right.Children.Add(delBtn);

            Grid.SetColumn(right, 1);
            row.Children.Add(right);

            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 6, 5),
                Margin = new Thickness(0, 0, 0, 4),
                Child = row,
            };
            border.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            QueueListControl.Items.Add(border);
        }

        bool hasItems = _state.Queue.Count > 0;
        DropEmptyHint.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        QueueScroll.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        QueueTabBtn.Content = hasItems ? $"Hàng đợi ({_state.Queue.Count})" : "Hàng đợi";
        ClearQueueBtn.Visibility = hasItems && QueueTabBtn.IsChecked == true && !_state.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        RunBtn.IsEnabled = hasItems && !_state.IsRunning;
    }

    void MoveQueueItem(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || toIndex < 0 || fromIndex >= _state.Queue.Count || toIndex >= _state.Queue.Count)
            return;
        _state.Queue.Move(fromIndex, toIndex);
        RefreshQueueUi();
    }

    void RefreshResultsUi()
    {
        if (ResultsListControl is null) return;
        ResultsListControl.Items.Clear();

        foreach (var r in _state.Results)
        {
            var title = new TextBlock
            {
                Text = r.DisplayName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = r.PrimaryOutputPath,
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, r.Succeeded ? "TextPrimaryBrush" : "DangerBrush");

            var detail = new TextBlock
            {
                Text = r.DetailText,
                Style = (Style)FindResource("Caption"),
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0),
            };

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(title);
            textStack.Children.Add(detail);

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(textStack, 0);
            row.Children.Add(textStack);

            if (r.Succeeded)
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

                var openBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 24,
                    Height = 24,
                    Content = "\uE8A7",
                    ToolTip = "Mở tệp kết quả",
                };
                openBtn.Click += (_, _) => OfficeJobRunner.OpenFile(r.PrimaryOutputPath);

                var folderBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 24,
                    Height = 24,
                    Content = Glyphs.Folder,
                    ToolTip = "Mở thư mục chứa tệp",
                };
                folderBtn.Click += (_, _) => OfficeJobRunner.OpenFolderFor(r.PrimaryOutputPath);

                var transferBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 24,
                    Height = 24,
                    Content = "\uE8EA",
                    ToolTip = "Gửi sang Transfer",
                };
                transferBtn.Click += (_, _) => _runner.SendFilesToTransfer(r.AllOutputPaths.ToArray());

                actions.Children.Add(openBtn);
                actions.Children.Add(folderBtn);
                actions.Children.Add(transferBtn);
                Grid.SetColumn(actions, 1);
                row.Children.Add(actions);
            }

            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 6, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Child = row,
            };
            border.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            ResultsListControl.Items.Add(border);
        }

        bool hasResults = _state.Results.Count > 0;
        ResultsTabBtn.Content = hasResults ? $"Kết quả ({_state.Results.Count})" : "Kết quả";
        ResultsEmptyHint.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;
        ResultsScroll.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- Tool Options Builder ----------

    void BuildOptionsFor(OfficeToolId toolId)
    {
        OptionsHost.Children.Clear();
        OptionsHost.Children.Add(new TextBlock
        {
            Text = "Tùy chọn xử lý",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });

        switch (toolId)
        {
            case OfficeToolId.ToPdf:
            {
                var cb = MakeCheck("Ưu tiên MS Office / LibreOffice", _options.PreferExternalOffice, v => _options.PreferExternalOffice = v);
                OptionsHost.Children.Add(cb);
                OptionsHost.Children.Add(MakeHint("Tự động chuyển bằng engine thuần .NET offline nếu máy không cài Office."));
                break;
            }
            case OfficeToolId.ImagesToPdf:
            {
                var sizeBox = MakeCombo(["Tự khớp ảnh", "A4 dọc", "A4 ngang"], (int)_options.ImagePdfPageSize, i => _options.ImagePdfPageSize = (ImagePdfPageSize)i, "Khổ giấy PDF");
                var marginBox = MakeCombo(["Không lề (0 pt)", "Lề nhỏ (18 pt)", "Lề vừa (36 pt)"],
                    _options.ImagePdfMarginPt <= 1 ? 0 : _options.ImagePdfMarginPt >= 30 ? 2 : 1,
                    i => _options.ImagePdfMarginPt = i == 0 ? 0 : i == 2 ? 36 : 18, "Lề trang PDF");
                OptionsHost.Children.Add(MakeLabeled("Khổ giấy", sizeBox));
                OptionsHost.Children.Add(MakeLabeled("Lề trang", marginBox));
                break;
            }
            case OfficeToolId.PdfToImages:
            {
                var fmtBox = MakeCombo(["PNG (nét nhất)", "JPG (nhẹ hơn)"], _options.PdfToImagesUseJpg ? 1 : 0, i => _options.PdfToImagesUseJpg = i == 1, "Định dạng ảnh xuất");
                var dpiBox = MakeCombo(["150 DPI", "200 DPI", "300 DPI"], _options.PdfToImagesDpi switch { 150 => 0, 300 => 2, _ => 1 },
                    i => _options.PdfToImagesDpi = i switch { 0 => 150, 2 => 300, _ => 200 }, "Độ phân giải DPI");
                var rangeBox = MakeTextBox(_options.PdfToImagesPageRange, "Để trống = tất cả (hoặc 1-3, 5)", v => _options.PdfToImagesPageRange = v, "Khoảng trang PDF sang Ảnh");
                OptionsHost.Children.Add(MakeLabeled("Định dạng", fmtBox));
                OptionsHost.Children.Add(MakeLabeled("Độ phân giải", dpiBox));
                OptionsHost.Children.Add(MakeLabeled("Khoảng trang", rangeBox));
                break;
            }
            case OfficeToolId.PdfToWord:
            {
                var scanCb = MakeCheck("Nhúng ảnh cho trang dạng scan", _options.PdfToWordEmbedScanImages, v => _options.PdfToWordEmbedScanImages = v);
                var allImgCb = MakeCheck("Xuất tất cả trang dạng ảnh", _options.PdfToWordAllPagesAsImages, v => _options.PdfToWordAllPagesAsImages = v);
                OptionsHost.Children.Add(scanCb);
                OptionsHost.Children.Add(allImgCb);
                OptionsHost.Children.Add(MakeHint("Giữ chuẩn Unicode UTF-8 tiếng Việt khi mở trên Word."));
                break;
            }
            case OfficeToolId.PdfMerge:
            {
                OptionsHost.Children.Add(MakeHint("Dùng mũi tên lên/xuống ở danh sách bên trái để sắp xếp thứ tự tệp, và nhập khoảng trang (nếu cần) cho từng tệp."));
                break;
            }
            case OfficeToolId.PdfSplit:
            {
                var modeBox = MakeCombo(["Khoảng trang tùy chỉnh", "Mỗi N trang thành 1 tệp", "Tách từng trang đơn lẻ"], (int)_options.SplitMode, i =>
                {
                    _options.SplitMode = (PdfSplitMode)i;
                    BuildOptionsFor(OfficeToolId.PdfSplit);
                }, "Chế độ tách PDF");
                OptionsHost.Children.Add(MakeLabeled("Chế độ tách", modeBox));

                if (_options.SplitMode == PdfSplitMode.CustomRanges)
                {
                    var rangeBox = MakeTextBox(_options.SplitCustomRanges, "Ví dụ: 1-3, 5, 8-10", v => _options.SplitCustomRanges = v, "Khoảng trang tách PDF");
                    var combineCb = MakeCheck("Gộp các khoảng vào 1 tệp", _options.SplitCombineCustomRanges, v => _options.SplitCombineCustomRanges = v);
                    OptionsHost.Children.Add(MakeLabeled("Khoảng trang", rangeBox));
                    OptionsHost.Children.Add(combineCb);
                }
                else if (_options.SplitMode == PdfSplitMode.EveryNPages)
                {
                    var nBox = MakeTextBox(_options.SplitEveryNPages.ToString(), "Số trang mỗi tệp", v =>
                    {
                        if (int.TryParse(v, out int n) && n >= 1) _options.SplitEveryNPages = n;
                    }, "Số trang mỗi tệp");
                    OptionsHost.Children.Add(MakeLabeled("Số trang mỗi tệp (N)", nBox));
                }
                break;
            }
            case OfficeToolId.PdfCompress:
            {
                var levelBox = MakeCombo(["Nhẹ (ưu tiên nét)", "Cân bằng", "Mạnh (giảm sâu)"], (int)_options.PdfCompression,
                    i => _options.PdfCompression = (PdfCompressionLevel)i, "Mức nén PDF");
                OptionsHost.Children.Add(MakeLabeled("Mức nén", levelBox));
                OptionsHost.Children.Add(MakeHint("Tối ưu luồng nội dung và tái nén ảnh nhúng theo mức đã chọn."));
                break;
            }
            case OfficeToolId.ImageConvert:
            {
                var fmtBox = MakeCombo(["PNG", "JPG", "WebP", "BMP", "ICO"], (int)_options.ImageFormat,
                    i => _options.ImageFormat = (ImageTargetFormat)i, "Định dạng ảnh đích");
                OptionsHost.Children.Add(MakeLabeled("Định dạng đích", fmtBox));
                OptionsHost.Children.Add(MakeQualitySlider());
                OptionsHost.Children.Add(MakeHint("Ảnh trong suốt chuyển sang JPG tự động lót nền trắng."));
                break;
            }
            case OfficeToolId.ImageCompress:
            {
                OptionsHost.Children.Add(MakeQualitySlider());
                var maxWBox = MakeTextBox(_options.ImageMaxWidth?.ToString() ?? "", "Ví dụ: 1920 (trống = giữ nguyên)", v =>
                {
                    _options.ImageMaxWidth = int.TryParse(v, out int w) && w > 0 ? w : null;
                    _options.ImageMaxHeight = _options.ImageMaxWidth;
                }, "Giới hạn chiều rộng hoặc cao tối đa");
                var exifCb = MakeCheck("Giữ siêu dữ liệu EXIF", _options.ImageKeepExif, v => _options.ImageKeepExif = v);
                OptionsHost.Children.Add(MakeLabeled("Kích thước tối đa (px)", maxWBox));
                OptionsHost.Children.Add(exifCb);
                break;
            }
            case OfficeToolId.WordMerge:
            {
                var breakCb = MakeCheck("Ngắt trang giữa các tệp (Page Break)", _options.WordInsertPageBreak, v => _options.WordInsertPageBreak = v);
                OptionsHost.Children.Add(breakCb);
                OptionsHost.Children.Add(MakeHint("Bảo toàn chữ tiếng Việt, định dạng, bảng biểu và hình ảnh nhúng."));
                break;
            }
            case OfficeToolId.ExcelMerge:
            {
                var modeBox = MakeCombo(["Mỗi tệp/sheet thành Sheet riêng", "Nối tiếp vào chung 1 Sheet"], (int)_options.ExcelMergeMode, i =>
                {
                    _options.ExcelMergeMode = (ExcelMergeMode)i;
                    BuildOptionsFor(OfficeToolId.ExcelMerge);
                }, "Chế độ gộp Excel");
                OptionsHost.Children.Add(MakeLabeled("Chế độ gộp", modeBox));
                if (_options.ExcelMergeMode == ExcelMergeMode.AppendRowsSingleSheet)
                {
                    var hdrCb = MakeCheck("Giữ 1 dòng tiêu đề đầu tiên", _options.ExcelKeepFirstHeaderOnly, v => _options.ExcelKeepFirstHeaderOnly = v);
                    OptionsHost.Children.Add(hdrCb);
                }
                else
                {
                    OptionsHost.Children.Add(MakeHint("Tự xử lý trùng tên sheet và giới hạn 31 ký tự."));
                }
                break;
            }
        }
    }

    FrameworkElement MakeQualitySlider()
    {
        var label = new TextBlock { Text = $"Chất lượng: {_options.ImageQuality}%", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 2) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var slider = new Slider
        {
            Minimum = 30,
            Maximum = 95,
            Value = Math.Clamp(_options.ImageQuality, 30, 95),
            Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetName(slider, "Chất lượng nén ảnh");
        slider.ValueChanged += (_, e) =>
        {
            _options.ImageQuality = (int)Math.Round(e.NewValue);
            label.Text = $"Chất lượng: {_options.ImageQuality}%";
        };
        var sp = new StackPanel();
        sp.Children.Add(label);
        sp.Children.Add(slider);
        return sp;
    }

    FrameworkElement MakeLabeled(string label, FrameworkElement control)
    {
        var tb = new TextBlock { Text = label, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(tb);
        sp.Children.Add(control);
        return sp;
    }

    static ComboBox MakeCombo(string[] items, int selectedIndex, Action<int> onChanged, string automationName)
    {
        var cb = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 11.5 };
        AutomationProperties.SetName(cb, automationName);
        foreach (var it in items) cb.Items.Add(it);
        cb.SelectedIndex = Math.Clamp(selectedIndex, 0, items.Length - 1);
        cb.SelectionChanged += (_, _) => onChanged(cb.SelectedIndex);
        return cb;
    }

    static TextBox MakeTextBox(string initial, string tip, Action<string> onChanged, string automationName)
    {
        var tb = new TextBox { Text = initial, ToolTip = tip, FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5) };
        AutomationProperties.SetName(tb, automationName);
        tb.TextChanged += (_, _) => onChanged(tb.Text);
        return tb;
    }

    static CheckBox MakeCheck(string label, bool initial, Action<bool> onChanged)
    {
        var cb = new CheckBox { Content = label, IsChecked = initial, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 8) };
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    FrameworkElement MakeHint(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("Muted"),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 4),
        };
        return tb;
    }

    void RefreshOutputDirLabel()
    {
        var sample = _state.Queue.FirstOrDefault()?.FullPath;
        var dir = OfficeOutputPaths.ResolveOutputDir(_settings, sample);
        OutputDirLabel.Text = $"Lưu vào: {dir}";
        OutputDirLabel.ToolTip = dir;
    }

    // ---------- Execution & State Sync ----------

    async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (_state.IsRunning || _state.Queue.Count == 0) return;
        await _runner.RunBatchAsync(_state.ActiveTool, _state.Queue.ToList(), _options);
        if (_state.Results.Count > 0)
            ResultsTabBtn.IsChecked = true;
    }

    void OnCancelClick(object sender, RoutedEventArgs e) => _runner.CancelCurrent();

    void OnStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OfficeState.IsToolView)
            or nameof(OfficeState.IsRunning)
            or nameof(OfficeState.ProgressPercent)
            or nameof(OfficeState.ProgressSummary)
            or nameof(OfficeState.StatusMessage)
            or nameof(OfficeState.HasError))
        {
            SyncStateToUi();
        }
    }

    void SyncStateToUi()
    {
        if (CatalogLayer is null || ToolLayer is null) return;
        CatalogLayer.Visibility = _state.IsToolView ? Visibility.Collapsed : Visibility.Visible;
        ToolLayer.Visibility = _state.IsToolView ? Visibility.Visible : Visibility.Collapsed;

        JobProgressBar.Value = _state.ProgressPercent;
        ProgressLabel.Text = _state.ProgressSummary;
        ProgressPanel.Visibility = _state.IsRunning || !string.IsNullOrEmpty(_state.ProgressSummary) ? Visibility.Visible : Visibility.Collapsed;

        StatusLabel.Text = _state.StatusMessage;
        StatusLabel.Visibility = string.IsNullOrWhiteSpace(_state.StatusMessage) ? Visibility.Collapsed : Visibility.Visible;
        StatusLabel.SetResourceReference(TextBlock.ForegroundProperty, _state.HasError ? "DangerBrush" : "TextSecondaryBrush");

        CancelBtn.Visibility = _state.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        RunBtn.IsEnabled = !_state.IsRunning && _state.Queue.Count > 0;
        AddFilesBtn.IsEnabled = !_state.IsRunning;
        ClearQueueBtn.Visibility = _state.Queue.Count > 0 && QueueTabBtn.IsChecked == true && !_state.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }
}
