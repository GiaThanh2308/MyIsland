using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using MyIsland.Theme;

namespace MyIsland.Modules.Office;

/// <summary>
/// Phase 6: 14 offline Office tools across 4 groups (Convert, PDF, Image, Word/Excel),
/// dedicated PDF Workspace window (Viewer, Organize, Annotate), Dynamic Island Live Activity &amp; OfficeGlance.
/// </summary>
public sealed class OfficeModule : INotchModule, ISnapshotViews, IDisposable
{
    internal const string ModuleId = "office";
    internal const string TabId = "office";

    ModuleContext? _ctx;
    OfficeSettings? _settings;
    OfficeState? _state;
    OfficeJobRunner? _runner;
    OfficeTab? _tab;
    PdfWorkspaceWindow? _workspace;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _settings = ctx.Settings.Get<OfficeSettings>(ModuleId);
        _state = new OfficeState();
        _runner = new OfficeJobRunner(ctx, _state, _settings);

        ctx.Tabs.Register(new TabDescriptor(TabId, "Office", "\uE8A5", 44, GetOrCreateTab));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor(ModuleId, "Office", "\uE8A5", 44,
            () => OfficeSettingsSection.Create(_settings, SaveSettings)));

        // Dynamic Island Live Activity (Office · 65%) and 5-second OfficeGlance pop-up.
        ctx.Segments.Register(new SegmentDescriptor("office.compact.right", SegmentSlot.CompactRight, 4,
            () => OfficeSegments.CompactIndicator(_state)));
        ctx.Segments.Register(new SegmentDescriptor("office.pill.right", SegmentSlot.PillRight, 4,
            () => OfficeSegments.PillIndicator(_state)));
        ctx.Segments.Register(new SegmentDescriptor("office.glance", SegmentSlot.Glance, 13,
            () => OfficeSegments.Glance(
                _state,
                onOpenFile: _runner.OpenGlanceFile,
                onOpenFolder: _runner.OpenGlanceFolder,
                onSendToTransfer: _runner.SendGlanceToTransfer,
                onDismiss: _runner.DismissGlance)));

        ctx.Search.Register(new SearchSource("office", "Office", "\uE8A5", 25, q =>
            OfficeToolRegistry.All
                .Where(t => t.LocalizedTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                         || t.LocalizedSubtitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                         || t.LocalizedGroupLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                         || t.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(t => new SearchHit(t.LocalizedTitle, t.LocalizedSubtitle, () =>
                {
                    ctx.Shell.SelectTab(TabId);
                    GetOrCreateTab().ActivateToolById(t.Id);
                }))));

        ctx.Drops.Register(new DropSourceDescriptor("office", "Office offline", "\uE8A5", 25, BuildDropTargets));
    }

    OfficeTab GetOrCreateTab() => _tab ??= new OfficeTab(_ctx!, _state!, _settings!, _runner!, OpenWorkspace);

    IReadOnlyList<DropTarget> BuildDropTargets(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return [];
        var exts = files.Select(f => Path.GetExtension(f).ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (exts.Any(e => e == ".pdf"))
        {
            return
            [
                new DropTarget("office.pdf.view", "Xem PDF", "\uE890", paths => OpenWorkspace(OfficeToolId.PdfViewer, paths[0]), "Mở trong Office Workspace"),
                new DropTarget("office.pdf.merge", "Gộp PDF", "\uE8F1", paths => OpenToolWith(OfficeToolId.PdfMerge, paths), "Ghép các tệp PDF"),
                new DropTarget("office.pdf.compress", "Nén PDF", "\uE7B8", paths => OpenToolWith(OfficeToolId.PdfCompress, paths), "Giảm dung lượng PDF"),
            ];
        }
        if (exts.Any(e => e is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tif" or ".tiff"))
        {
            return
            [
                new DropTarget("office.img.pdf", "Ảnh sang PDF", Glyphs.Photo, paths => OpenToolWith(OfficeToolId.ImagesToPdf, paths), "Gom ảnh thành 1 PDF"),
                new DropTarget("office.img.compress", "Nén ảnh", "\uE740", paths => OpenToolWith(OfficeToolId.ImageCompress, paths), "Giảm dung lượng ảnh"),
                new DropTarget("office.img.convert", "Đổi định dạng ảnh", "\uE8AB", paths => OpenToolWith(OfficeToolId.ImageConvert, paths), "PNG / JPG / WebP / BMP / ICO"),
            ];
        }
        if (exts.Any(e => e == ".docx"))
        {
            return
            [
                new DropTarget("office.word.merge", "Gộp Word", "\uF0E3", paths => OpenToolWith(OfficeToolId.WordMerge, paths), "Ghép nhiều .docx"),
                new DropTarget("office.word.pdf", "Sang PDF", "\uE8A5", paths => OpenToolWith(OfficeToolId.ToPdf, paths), "Xuất PDF từ tài liệu"),
            ];
        }
        if (exts.Any(e => e == ".xlsx"))
        {
            return
            [
                new DropTarget("office.excel.merge", "Gộp Excel", "\uE9F9", paths => OpenToolWith(OfficeToolId.ExcelMerge, paths), "Gộp sheet hoặc nối dòng"),
                new DropTarget("office.excel.pdf", "Sang PDF", "\uE8A5", paths => OpenToolWith(OfficeToolId.ToPdf, paths), "Xuất PDF từ bảng tính"),
            ];
        }
        if (exts.Any(e => e is ".pptx" or ".txt" or ".md" or ".rtf"))
        {
            return
            [
                new DropTarget("office.doc.pdf", "Sang PDF", "\uE8A5", paths => OpenToolWith(OfficeToolId.ToPdf, paths), "Chuyển sang PDF offline"),
            ];
        }
        return [];
    }

    void OpenToolWith(OfficeToolId toolId, string[] files)
    {
        _ctx?.Shell.SelectTab(TabId);
        GetOrCreateTab().ActivateToolById(toolId, files);
    }

    async void OpenWorkspace(OfficeToolId mode, string? pdfPath)
    {
        if (_settings is null || _runner is null) return;
        if (_workspace is null || !_workspace.IsLoaded)
        {
            _workspace = new PdfWorkspaceWindow(_settings, _runner, mode);
            _workspace.Closed += (_, _) => _workspace = null;
            _workspace.Show();
        }
        else
        {
            _workspace.ApplyMode(mode);
            if (_workspace.WindowState == WindowState.Minimized)
                _workspace.WindowState = WindowState.Normal;
            _workspace.Activate();
        }

        if (!string.IsNullOrWhiteSpace(pdfPath))
            await _workspace.LoadPdfAsync(pdfPath);
    }

    void SaveSettings()
    {
        if (_ctx is not null && _settings is not null)
            _ctx.Settings.Save(ModuleId, _settings);
    }

    // ---------- Snapshots ----------

    public void RenderSnapshots(Action<FrameworkElement, string> save)
    {
        if (_state is null || _settings is null || _runner is null || _ctx is null) return;

        // 1. OfficeGlance 5-second completion card
        _state.GlanceToolName = "Nén PDF";
        _state.GlanceTitle = "Nén PDF hoàn tất";
        _state.GlanceMeta = "2 tệp · Giảm 54% (840 KB)";
        _state.GlanceGlyph = "\uE7B8";
        _state.GlancePrimaryFile = @"C:\Users\demo\Documents\MyIsland\Office\BaoCao_compressed.pdf";
        _state.GlanceAllFiles = [_state.GlancePrimaryFile];
        _state.GlancePriority = GlancePriority.OfficeToast;
        _state.HasGlance = true;

        var glanceView = OfficeSegments.Glance(_state, () => { }, () => { }, () => { }, () => { });
        var glanceHost = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4, 12, 4),
            Child = glanceView,
        };
        glanceHost.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        glanceHost.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        RenderStandalone(glanceHost, el => save(el, "office-glance"));

        _state.HasGlance = false;
        _state.GlancePriority = GlancePriority.Default;

        // 2. Office tool detail view (PdfCompress with sample result)
        var detailTab = new OfficeTab(_ctx, _state, _settings, _runner, (_, _) => { }) { Width = 712, Height = 322 };
        detailTab.SwitchToBatchTool(OfficeToolRegistry.Get(OfficeToolId.PdfCompress));
        _state.Queue.Add(new OfficeQueueItem(@"C:\Users\demo\Documents\BaoCao_TaiChinh_2026.pdf"));
        _state.Results.Add(new OfficeResultRow(
            "BaoCao_TaiChinh_2026_compressed.pdf",
            @"C:\Users\demo\Documents\MyIsland\Office\BaoCao_TaiChinh_2026_compressed.pdf",
            [],
            2_450_000,
            1_120_000,
            Succeeded: true,
            DetailText: "2.3 MB -> 1.1 MB (-54%)"));
        _state.HasResults = true;
        _state.ProgressPercent = 100;
        _state.ProgressSummary = "1/1 hoàn thành · 100%";
        _state.StatusMessage = "Hoàn tất Nén PDF: 1 kết quả.";
        detailTab.ResultsTabBtn.IsChecked = true;

        var detailHost = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            Child = detailTab,
        };
        detailHost.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        detailHost.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        RenderStandalone(detailHost, el => save(el, "office-tool-detail"));

        // Reset shared state back to clean catalog view for tab-office
        _state.Queue.Clear();
        _state.Results.Clear();
        _state.HasResults = false;
        _state.ProgressPercent = 0;
        _state.ProgressSummary = "";
        _state.StatusMessage = "";
        _state.IsToolView = false;

        // 3. Standalone PDF Workspace window snapshot using a temporary synthetic UTF-8 PDF
        var tempPdf = Path.Combine(Path.GetTempPath(), $"myisland_snap_{Guid.NewGuid():N}.pdf");
        try
        {
            CreateDemoPdf(tempPdf);
            var ws = new PdfWorkspaceWindow(_settings, null, OfficeToolId.PdfViewer)
            {
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = 0,
            };
            ws.Show();
            try
            {
                // Run WinRT/IO steps safely on worker or pump Dispatcher while LoadPdfAsync completes
                var loadTask = ws.LoadPdfAsync(tempPdf);
                var frame = new System.Windows.Threading.DispatcherFrame();
                loadTask.ContinueWith(_ => ws.Dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                ws.UpdateLayout();
                save(ws, "office-workspace");
            }
            finally
            {
                ws.Close();
            }
        }
        catch (Exception ex)
        {
            Core.Log.Warn("Office workspace snapshot failed", ex);
        }
        finally
        {
            try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
        }
    }

    static void CreateDemoPdf(string path)
    {
        PdfFontResolver.EnsureInstalled();
        using var doc = new PdfDocument();
        var page1 = doc.AddPage();
        page1.Size = PdfSharp.PageSize.A4;
        using (var gfx = XGraphics.FromPdfPage(page1))
        {
            gfx.DrawString("MyIsland Office Workspace", new XFont("Segoe UI", 22, XFontStyleEx.Bold), XBrushes.Black, new XPoint(56, 84));
            gfx.DrawString("Tài liệu mẫu tiếng Việt UTF-8 · Xem, Sắp xếp và Tô vẽ PDF 100% offline", new XFont("Segoe UI", 12, XFontStyleEx.Regular), XBrushes.DimGray, new XPoint(56, 114));
            gfx.DrawRectangle(new XPen(XColor.FromArgb(91, 157, 255), 1.5), new XRect(56, 145, 480, 110));
            gfx.DrawString("Báo cáo tiến độ Giai đoạn 6 · Bộ 14 công cụ Office", new XFont("Segoe UI", 13, XFontStyleEx.Bold), XBrushes.Black, new XPoint(74, 184));
            gfx.DrawString("Xử lý hàng loạt bất đồng bộ · Lưu tệp nguyên tử · Chống ghi đè", new XFont("Segoe UI", 11, XFontStyleEx.Regular), XBrushes.DarkSlateGray, new XPoint(74, 212));
        }
        var page2 = doc.AddPage();
        page2.Size = PdfSharp.PageSize.A4;
        using (var gfx = XGraphics.FromPdfPage(page2))
        {
            gfx.DrawString("Trang 2 · Phụ lục biểu đồ", new XFont("Segoe UI", 16, XFontStyleEx.Bold), XBrushes.Black, new XPoint(56, 84));
        }
        doc.Save(path);
    }

    static void RenderStandalone(FrameworkElement content, Action<FrameworkElement> render)
    {
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = 0,
            Content = content,
        };
        win.SetResourceReference(Window.ForegroundProperty, "TextPrimaryBrush");
        win.Show();
        try
        {
            win.UpdateLayout();
            render((FrameworkElement)win.Content);
        }
        finally
        {
            win.Close();
        }
    }

    public void Dispose()
    {
        _runner?.Dispose();
        if (_workspace is not null)
        {
            try { _workspace.Close(); } catch { }
            _workspace = null;
        }
    }
}
