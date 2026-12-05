using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Core;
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

        UiKit.Localize(this, () =>
        {
            ApplyLocalization();
            RebuildCatalogCards();
            if (_state.IsToolView)
                RefreshActiveToolStrings();
            RefreshQueueUi();
            RefreshResultsUi();
        });
        SyncStateToUi();
    }

    void ApplyLocalization()
    {
        AutomationProperties.SetName(SearchBox, Loc.T("office.search_name"));
        SearchPlaceholder.Text = Loc.T("office.search_placeholder");
        ClearSearchBtn.ToolTip = Loc.T("office.clear_search_tip");
        CatalogSettingsBtn.ToolTip = Loc.T("office.settings_tip");
        FilterAll.Content = Loc.T("office.filter.all");
        FilterConvert.Content = Loc.T("office.filter.convert");
        FilterPdf.Content = Loc.T("office.filter.pdf");
        FilterImage.Content = Loc.T("office.filter.image");
        FilterWordExcel.Content = Loc.T("office.filter.word_excel");

        BackBtn.ToolTip = Loc.T("office.back_tip");
        AddFilesBtn.Content = Loc.T("office.add_files");
        AutomationProperties.SetName(AddFilesBtn, Loc.T("office.add_files_name"));
        ToolSettingsBtn.ToolTip = Loc.T("office.settings_tip");
        ClearQueueBtn.Content = Loc.T("office.clear_all");
        AutomationProperties.SetName(ClearQueueBtn, Loc.T("office.clear_all_name"));
        DropHereText.Text = Loc.T("office.drop_here");
        ResultsEmptyHint.Text = Loc.T("office.no_results");
        CancelBtn.Content = Loc.T("office.cancel");
        RunBtn.Content = Loc.T("office.run");
    }

    void RefreshActiveToolStrings()
    {
        var tool = OfficeToolRegistry.Get(_state.ActiveTool);
        ToolHeaderIconHost.Content = OfficeIcons.Create(tool.Id, 30);
        ToolHeaderTitle.Text = tool.LocalizedTitle;
        ToolHeaderSubtitle.Text = tool.LocalizedSubtitle;
        AcceptedExtHint.Text = Loc.F("office.supported_ext", string.Join(", ", tool.AcceptedExtensions));
        BuildOptionsFor(tool.Id);
        RefreshOutputDirLabel();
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
             || t.LocalizedTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
             || t.LocalizedSubtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
             || t.LocalizedGroupLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
             || t.Title.Contains(query, StringComparison.OrdinalIgnoreCase)));

        foreach (var tool in filtered)
            ToolsGrid.Children.Add(BuildToolCard(tool));
    }

    FrameworkElement BuildToolCard(OfficeToolDescriptor tool)
    {
        var iconTile = OfficeIcons.Create(tool.Id, 36);
        iconTile.Margin = new Thickness(0, 0, 10, 0);
        iconTile.VerticalAlignment = VerticalAlignment.Center;

        var title = new TextBlock
        {
            Text = tool.LocalizedTitle,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var badgeText = tool.IsWorkspace ? Loc.T("office.tag.workspace") : tool.LocalizedGroupLabel;
        var badgeLabel = new TextBlock
        {
            Text = badgeText,
            FontSize = 10,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        badgeLabel.SetResourceReference(TextBlock.ForegroundProperty, tool.IsWorkspace ? "AccentBrush" : "TextSecondaryBrush");

        var badge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(6, 0, 0, 0),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeLabel,
        };
        badge.SetResourceReference(Border.BackgroundProperty, tool.IsWorkspace ? "AccentSoftBrush" : "SurfaceRaisedBrush");
        badge.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(title, 0);
        Grid.SetColumn(badge, 1);
        topRow.Children.Add(title);
        topRow.Children.Add(badge);

        var sub = new TextBlock
        {
            Text = tool.LocalizedSubtitle,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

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
            Style = (Style)FindResource("OfficeToolCardButton"),
            Content = grid,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(10, 8, 10, 8),
            ToolTip = $"{tool.LocalizedTitle}: {tool.LocalizedSubtitle}",
            AllowDrop = true,
        };
        AutomationProperties.SetName(btn, tool.LocalizedTitle);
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
                    Title = Loc.F("office.pick_pdf_for", tool.LocalizedTitle),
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

        QueueTabBtn.IsChecked = true;
        RefreshActiveToolStrings();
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
                Title = Loc.F("office.pick_files_for", tool.LocalizedTitle),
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
            System.Windows.Documents.Typography.SetNumeralAlignment(sizeBlock, FontNumeralAlignment.Tabular);

            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            infoStack.Children.Add(nameBlock);
            infoStack.Children.Add(sizeBlock);

            var row = new Grid();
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
                    ToolTip = Loc.T("office.page_range_tip"),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                AutomationProperties.SetName(rangeBox, Loc.T("office.page_range_tip"));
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
                    ToolTip = Loc.T("office.move_up"),
                    IsEnabled = idx > 0 && !_state.IsRunning,
                };
                upBtn.Click += (_, _) => MoveQueueItem(idx, idx - 1);

                var downBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 22,
                    Height = 22,
                    Content = "\uE70D",
                    ToolTip = Loc.T("office.move_down"),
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
                ToolTip = Loc.T("office.remove_item"),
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
        QueueTabBtn.Content = hasItems ? Loc.F("office.queue_count", _state.Queue.Count) : Loc.T("office.queue");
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
            System.Windows.Documents.Typography.SetNumeralAlignment(detail, FontNumeralAlignment.Tabular);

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
                    ToolTip = Loc.T("office.open_file"),
                };
                openBtn.Click += (_, _) => OfficeJobRunner.OpenFile(r.PrimaryOutputPath);

                var folderBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 24,
                    Height = 24,
                    Content = Glyphs.Folder,
                    ToolTip = Loc.T("office.open_folder"),
                };
                folderBtn.Click += (_, _) => OfficeJobRunner.OpenFolderFor(r.PrimaryOutputPath);

                var transferBtn = new Button
                {
                    Style = (Style)FindResource("IconButton"),
                    Width = 24,
                    Height = 24,
                    Content = "\uE8EA",
                    ToolTip = Loc.T("office.send_transfer"),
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
        ResultsTabBtn.Content = hasResults ? Loc.F("office.results_count", _state.Results.Count) : Loc.T("office.results");
        ResultsEmptyHint.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;
        ResultsScroll.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- Tool Options Builder ----------

    void BuildOptionsFor(OfficeToolId toolId)
    {
        OptionsHost.Children.Clear();
        var heading = new TextBlock
        {
            Text = Loc.T("office.options_title"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        OptionsHost.Children.Add(heading);

        switch (toolId)
        {
            case OfficeToolId.ToPdf:
            {
                var cb = MakeCheck(Loc.T("office.opt.prefer_office"), _options.PreferExternalOffice, v => _options.PreferExternalOffice = v);
                OptionsHost.Children.Add(cb);
                OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.prefer_office_hint")));
                break;
            }
            case OfficeToolId.ImagesToPdf:
            {
                var sizeBox = MakeCombo([Loc.T("office.opt.page_size_fit"), Loc.T("office.opt.page_size_a4p"), Loc.T("office.opt.page_size_a4l")], (int)_options.ImagePdfPageSize, i => _options.ImagePdfPageSize = (ImagePdfPageSize)i, Loc.T("office.opt.page_size"));
                var marginBox = MakeCombo([Loc.T("office.opt.margin_0"), Loc.T("office.opt.margin_18"), Loc.T("office.opt.margin_36")],
                    _options.ImagePdfMarginPt <= 1 ? 0 : _options.ImagePdfMarginPt >= 30 ? 2 : 1,
                    i => _options.ImagePdfMarginPt = i == 0 ? 0 : i == 2 ? 36 : 18, Loc.T("office.opt.margin"));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.page_size"), sizeBox));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.margin"), marginBox));
                break;
            }
            case OfficeToolId.PdfToImages:
            {
                var fmtBox = MakeCombo([Loc.T("office.opt.png_sharp"), Loc.T("office.opt.jpg_small")], _options.PdfToImagesUseJpg ? 1 : 0, i => _options.PdfToImagesUseJpg = i == 1, Loc.T("office.opt.format"));
                var dpiBox = MakeCombo(["150 DPI", "200 DPI", "300 DPI"], _options.PdfToImagesDpi switch { 150 => 0, 300 => 2, _ => 1 },
                    i => _options.PdfToImagesDpi = i switch { 0 => 150, 2 => 300, _ => 200 }, Loc.T("office.opt.dpi"));
                var rangeBox = MakeTextBox(_options.PdfToImagesPageRange, Loc.T("office.opt.range_tip"), v => _options.PdfToImagesPageRange = v, Loc.T("office.opt.range"));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.format"), fmtBox));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.dpi"), dpiBox));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.range"), rangeBox));
                break;
            }
            case OfficeToolId.PdfToWord:
            {
                var scanCb = MakeCheck(Loc.T("office.opt.scan_img"), _options.PdfToWordEmbedScanImages, v => _options.PdfToWordEmbedScanImages = v);
                var allImgCb = MakeCheck(Loc.T("office.opt.all_img"), _options.PdfToWordAllPagesAsImages, v => _options.PdfToWordAllPagesAsImages = v);
                OptionsHost.Children.Add(scanCb);
                OptionsHost.Children.Add(allImgCb);
                OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.utf8_hint")));
                break;
            }
            case OfficeToolId.PdfMerge:
            {
                OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.merge_hint")));
                break;
            }
            case OfficeToolId.PdfSplit:
            {
                var modeBox = MakeCombo([Loc.T("office.opt.split_custom"), Loc.T("office.opt.split_every_n"), Loc.T("office.opt.split_single")], (int)_options.SplitMode, i =>
                {
                    _options.SplitMode = (PdfSplitMode)i;
                    BuildOptionsFor(OfficeToolId.PdfSplit);
                }, Loc.T("office.opt.split_mode"));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.split_mode"), modeBox));

                if (_options.SplitMode == PdfSplitMode.CustomRanges)
                {
                    var rangeBox = MakeTextBox(_options.SplitCustomRanges, Loc.T("office.opt.range_example"), v => _options.SplitCustomRanges = v, Loc.T("office.opt.range"));
                    var combineCb = MakeCheck(Loc.T("office.opt.combine_ranges"), _options.SplitCombineCustomRanges, v => _options.SplitCombineCustomRanges = v);
                    OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.range"), rangeBox));
                    OptionsHost.Children.Add(combineCb);
                }
                else if (_options.SplitMode == PdfSplitMode.EveryNPages)
                {
                    var nBox = MakeTextBox(_options.SplitEveryNPages.ToString(), Loc.T("office.opt.pages_per_file"), v =>
                    {
                        if (int.TryParse(v, out int n) && n >= 1) _options.SplitEveryNPages = n;
                    }, Loc.T("office.opt.pages_per_file"));
                    OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.pages_per_file"), nBox));
                }
                break;
            }
            case OfficeToolId.PdfCompress:
            {
                var levelBox = MakeCombo([Loc.T("settings.office.pdf_light"), Loc.T("settings.office.pdf_balanced"), Loc.T("settings.office.pdf_strong")], (int)_options.PdfCompression,
                    i => _options.PdfCompression = (PdfCompressionLevel)i, Loc.T("office.opt.compress_level"));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.compress_level"), levelBox));
                OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.compress_hint")));
                break;
            }
            case OfficeToolId.ImageConvert:
            {
                var fmtBox = MakeCombo(["PNG", "JPG", "WebP", "BMP", "ICO"], (int)_options.ImageFormat,
                    i => _options.ImageFormat = (ImageTargetFormat)i, Loc.T("office.opt.target_fmt"));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.target_fmt"), fmtBox));
                OptionsHost.Children.Add(MakeQualitySlider());
                OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.jpg_white_hint")));
                break;
            }
            case OfficeToolId.ImageCompress:
            {
                OptionsHost.Children.Add(MakeQualitySlider());
                var maxWBox = MakeTextBox(_options.ImageMaxWidth?.ToString() ?? "", Loc.T("office.opt.max_px_tip"), v =>
                {
                    _options.ImageMaxWidth = int.TryParse(v, out int w) && w > 0 ? w : null;
                    _options.ImageMaxHeight = _options.ImageMaxWidth;
                }, Loc.T("office.opt.max_px"));
                var exifCb = MakeCheck(Loc.T("office.opt.keep_exif"), _options.ImageKeepExif, v => _options.ImageKeepExif = v);
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.max_px"), maxWBox));
                OptionsHost.Children.Add(exifCb);
                break;
            }
            case OfficeToolId.WordMerge:
            {
                var breakCb = MakeCheck(Loc.T("office.opt.page_break"), _options.WordInsertPageBreak, v => _options.WordInsertPageBreak = v);
                OptionsHost.Children.Add(breakCb);
                OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.word_hint")));
                break;
            }
            case OfficeToolId.ExcelMerge:
            {
                var modeBox = MakeCombo([Loc.T("office.opt.excel_sep"), Loc.T("office.opt.excel_append")], (int)_options.ExcelMergeMode, i =>
                {
                    _options.ExcelMergeMode = (ExcelMergeMode)i;
                    BuildOptionsFor(OfficeToolId.ExcelMerge);
                }, Loc.T("office.opt.excel_mode"));
                OptionsHost.Children.Add(MakeLabeled(Loc.T("office.opt.excel_mode"), modeBox));
                if (_options.ExcelMergeMode == ExcelMergeMode.AppendRowsSingleSheet)
                {
                    var hdrCb = MakeCheck(Loc.T("office.opt.keep_header"), _options.ExcelKeepFirstHeaderOnly, v => _options.ExcelKeepFirstHeaderOnly = v);
                    OptionsHost.Children.Add(hdrCb);
                }
                else
                {
                    OptionsHost.Children.Add(MakeHint(Loc.T("office.opt.excel_hint")));
                }
                break;
            }
        }
    }

    FrameworkElement MakeQualitySlider()
    {
        var label = new TextBlock { Text = Loc.F("office.opt.quality", _options.ImageQuality), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 2) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        System.Windows.Documents.Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        var slider = new Slider
        {
            Minimum = 30,
            Maximum = 95,
            Value = Math.Clamp(_options.ImageQuality, 30, 95),
            Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetName(slider, Loc.F("office.opt.quality", _options.ImageQuality));
        slider.ValueChanged += (_, e) =>
        {
            _options.ImageQuality = (int)Math.Round(e.NewValue);
            label.Text = Loc.F("office.opt.quality", _options.ImageQuality);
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
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 4),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        return tb;
    }

    void RefreshOutputDirLabel()
    {
        var sample = _state.Queue.FirstOrDefault()?.FullPath;
        var dir = OfficeOutputPaths.ResolveOutputDir(_settings, sample);
        OutputDirLabel.Text = _settings.OutputFolderMode == OfficeOutputFolderMode.NextToSource
            ? Loc.T("office.output_next")
            : Loc.F("office.output_docs", dir);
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
