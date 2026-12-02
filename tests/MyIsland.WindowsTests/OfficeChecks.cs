using System.IO;
using System.Windows;
using System.Windows.Controls;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Media;
using MyIsland.Modules.Office;
using MyIsland.Modules.Stats;
using MyIsland.Shell;
using SkiaSharp;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using MediaState = MyIsland.Modules.Media.MediaState;
using PdfSharpDocument = PdfSharp.Pdf.PdfDocument;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using WpfBorder = System.Windows.Controls.Border;

internal static class OfficeChecks
{
    public static void Run()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "MyIsland_OfficeChecks_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            var outDir = Path.Combine(workDir, "out");
            Directory.CreateDirectory(outDir);

            // Prepare realistic synthetic fixtures
            var pdfTextPath = Path.Combine(workDir, "sample_text.pdf");
            var pdf3PagePath = Path.Combine(workDir, "sample_3pages.pdf");
            var pdfHeavyPath = Path.Combine(workDir, "sample_heavy.pdf");
            var pngAlphaPath = Path.Combine(workDir, "alpha.png");
            var jpgPhotoPath = Path.Combine(workDir, "photo.jpg");
            var txtPath = Path.Combine(workDir, "readme.txt");
            var mdPath = Path.Combine(workDir, "notes.md");
            var docx1Path = Path.Combine(workDir, "doc1.docx");
            var docx2Path = Path.Combine(workDir, "doc2.docx");
            var xlsx1Path = Path.Combine(workDir, "sheet1.xlsx");
            var xlsx2Path = Path.Combine(workDir, "sheet2.xlsx");

            CreateTestPng(pngAlphaPath, 480, 320, withAlpha: true);
            CreateTestJpg(jpgPhotoPath, 640, 480);
            CreateTextPdf(pdfTextPath, ["Báo cáo tài chính quý 4", "Nội dung tiếng Việt UTF-8 đầy đủ dấu ă â đ ê ô ơ ư"]);
            CreateMultiPagePdf(pdf3PagePath, 3);
            CreateHeavyImagePdf(pdfHeavyPath, pngAlphaPath);
            File.WriteAllText(txtPath, "Dòng 1 tiếng Việt UTF-8\nDòng 2 kiểm thử ToPdf");
            File.WriteAllText(mdPath, "# Tiêu đề Markdown\n- Mục một tiếng Việt\n- Mục hai");
            CreateTestDocx(docx1Path, "Tài liệu Word số 1 tiếng Việt", pngAlphaPath);
            CreateTestDocx(docx2Path, "Tài liệu Word số 2 tiếng Việt", null);
            CreateTestXlsx(xlsx1Path, "DoanhThuThang1_TenRatDaiVuotQua31KyTu", [("Sản phẩm", "Số lượng"), ("Cà phê", "10"), ("Trà sữa", "20")]);
            CreateTestXlsx(xlsx2Path, "DoanhThuThang1_TenRatDaiVuotQua31KyTu", [("Sản phẩm", "Số lượng"), ("Bánh mì", "15")]);

            // 1. Unique naming & anti-overwrite check
            TestUniqueNamingAndAtomic(workDir);

            // 2. Group A (Tools 1-4)
            TestToPdf(txtPath, mdPath, docx1Path, xlsx1Path, outDir);
            TestImagesToPdf(pngAlphaPath, jpgPhotoPath, outDir);
            TestPdfToImages(pdf3PagePath, outDir);
            TestPdfToWord(pdfTextPath, outDir);

            // 3. Group B (Tools 5-10)
            TestPdfViewerRenderAndOrganizeAndAnnotate(pdf3PagePath, outDir);
            TestPdfMergeSplitCompress(pdfTextPath, pdf3PagePath, pdfHeavyPath, outDir);

            // 4. Group C (Tools 11-12)
            TestImageConvertAndCompress(pngAlphaPath, jpgPhotoPath, outDir);

            // 5. Group D (Tools 13-14)
            TestWordAndExcelMerge(docx1Path, docx2Path, xlsx1Path, xlsx2Path, outDir);

            // 6. Async batch runner + CancellationToken
            TestAsyncRunnerAndCancel(pdf3PagePath, outDir);

            // 7. Dynamic Island Live Activity, OfficeGlance priority, Dark & Light UI views
            TestDynamicIslandAndThemeViews(pdf3PagePath);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    static void TestUniqueNamingAndAtomic(string workDir)
    {
        var dir = Path.Combine(workDir, "unique");
        Directory.CreateDirectory(dir);
        var p0 = OfficeOutputPaths.GetUniquePath(dir, "output", ".pdf");
        Require(Path.GetFileName(p0) == "output.pdf");
        OfficeOutputPaths.WriteBytesAtomic(p0, "abc"u8);
        var p1 = OfficeOutputPaths.GetUniquePath(dir, "output", ".pdf");
        Require(Path.GetFileName(p1) == "output (1).pdf");
        OfficeOutputPaths.WriteBytesAtomic(p1, "def"u8);
        var p2 = OfficeOutputPaths.GetUniquePath(dir, "output", ".pdf");
        Require(Path.GetFileName(p2) == "output (2).pdf");
    }

    static void TestToPdf(string txtPath, string mdPath, string docxPath, string xlsxPath, string outDir)
    {
        var opts = new ToPdfOptions(PreferExternalOffice: false);
        foreach (var src in new[] { txtPath, mdPath, docxPath, xlsxPath })
        {
            var r = OfficeConvertEngine.ConvertToPdf(src, outDir, opts);
            Require(r.Succeeded && File.Exists(r.PrimaryOutputPath));
            Require(PdfRenderHelper.GetPageCountAsync(r.PrimaryOutputPath).GetAwaiter().GetResult() >= 1);
        }
    }

    static void TestImagesToPdf(string pngPath, string jpgPath, string outDir)
    {
        var r1 = OfficeConvertEngine.ImagesToPdf([pngPath, jpgPath], outDir, new ImagesToPdfOptions(ImagePdfPageSize.FitImage, 10));
        Require(r1.Succeeded && File.Exists(r1.PrimaryOutputPath));
        Require(PdfRenderHelper.GetPageCountAsync(r1.PrimaryOutputPath).GetAwaiter().GetResult() == 2);

        var r2 = OfficeConvertEngine.ImagesToPdf([pngPath, jpgPath], outDir, new ImagesToPdfOptions(ImagePdfPageSize.A4Portrait, 18));
        Require(r2.Succeeded && PdfRenderHelper.GetPageCountAsync(r2.PrimaryOutputPath).GetAwaiter().GetResult() == 2);
    }

    static void TestPdfToImages(string pdf3PagePath, string outDir)
    {
        var rPng = OfficeConvertEngine.PdfToImagesAsync(pdf3PagePath, outDir, new PdfToImagesOptions(UseJpg: false, Dpi: 150, PageRange: "1, 3")).GetAwaiter().GetResult();
        Require(rPng.Succeeded && rPng.AllOutputPaths.Count == 2);
        foreach (var p in rPng.AllOutputPaths)
        {
            Require(Path.GetExtension(p) == ".png" && new FileInfo(p).Length > 100);
        }

        var rJpg = OfficeConvertEngine.PdfToImagesAsync(pdf3PagePath, outDir, new PdfToImagesOptions(UseJpg: true, Dpi: 200, PageRange: "2")).GetAwaiter().GetResult();
        Require(rJpg.Succeeded && rJpg.AllOutputPaths.Count == 1 && Path.GetExtension(rJpg.AllOutputPaths[0]) == ".jpg");
    }

    static void TestPdfToWord(string pdfTextPath, string outDir)
    {
        var r = OfficeConvertEngine.PdfToWordAsync(pdfTextPath, outDir, new PdfToWordOptions(EmbedImagesForScanPages: true)).GetAwaiter().GetResult();
        Require(r.Succeeded && File.Exists(r.PrimaryOutputPath));

        using var doc = WordprocessingDocument.Open(r.PrimaryOutputPath, false);
        var text = doc.MainDocumentPart?.Document?.Body?.InnerText ?? "";
        Require(text.Contains("Báo cáo", StringComparison.Ordinal) && text.Contains("Tiếng Việt", StringComparison.OrdinalIgnoreCase));

        var rScan = OfficeConvertEngine.PdfToWordAsync(pdfTextPath, outDir, new PdfToWordOptions(EmbedImagesForScanPages: true, EmbedAllPagesAsImages: true)).GetAwaiter().GetResult();
        Require(rScan.Succeeded && File.Exists(rScan.PrimaryOutputPath));
        using var scanDoc = WordprocessingDocument.Open(rScan.PrimaryOutputPath, false);
        Require(scanDoc.MainDocumentPart!.ImageParts.Any());
    }

    static void TestPdfViewerRenderAndOrganizeAndAnnotate(string pdf3PagePath, string outDir)
    {
        // Tool 5: Render crisp page PNG via Windows.Data.Pdf
        var pngBytes = PdfRenderHelper.RenderPageToPngBytesAsync(pdf3PagePath, 0, dpi: 150).GetAwaiter().GetResult();
        Require(pngBytes.Length > 200);

        // Tool 6: Organize (reverse, duplicate, rotate 90, delete -> [page 2 rotated 90, page 0, page 0])
        var organized = PdfToolsEngine.SaveOrganizedPdf(
            pdf3PagePath,
            [new OrganizedPageSpec(2, 90), new OrganizedPageSpec(0, 0), new OrganizedPageSpec(0, 180)],
            outDir);
        Require(organized.Succeeded && File.Exists(organized.PrimaryOutputPath));
        using (var checkDoc = PdfReader.Open(organized.PrimaryOutputPath, PdfDocumentOpenMode.Import))
        {
            Require(checkDoc.PageCount == 3);
            Require(checkDoc.Pages[0].Rotate == 90);
            Require(checkDoc.Pages[2].Rotate == 180);
        }

        // Tool 7: Annotate (Freehand, Highlighter, Rect, Arrow, Vietnamese Text)
        var marks = new Dictionary<int, IReadOnlyList<PdfAnnotationItem>>
        {
            [0] =
            [
                new PdfAnnotationItem(PdfAnnotationKind.Freehand, "#E53935", 4, [new(0.1, 0.1), new(0.3, 0.2), new(0.4, 0.25)]),
                new PdfAnnotationItem(PdfAnnotationKind.Highlighter, "#FDD835", 10, [new(0.1, 0.35), new(0.6, 0.35)]),
                new PdfAnnotationItem(PdfAnnotationKind.Rectangle, "#1E88E5", 3, [new(0.15, 0.45), new(0.55, 0.6)]),
                new PdfAnnotationItem(PdfAnnotationKind.Arrow, "#43A047", 4, [new(0.2, 0.7), new(0.7, 0.75)]),
                new PdfAnnotationItem(PdfAnnotationKind.Text, "#8E24AA", 4, [new(0.15, 0.8)], Text: "Đã duyệt · Tiếng Việt UTF-8", FontSize: 16),
            ],
        };
        var annotated = PdfToolsEngine.SaveAnnotatedPdf(pdf3PagePath, marks, outDir);
        Require(annotated.Succeeded && File.Exists(annotated.PrimaryOutputPath));
        Require(PdfRenderHelper.GetPageCountAsync(annotated.PrimaryOutputPath).GetAwaiter().GetResult() == 3);
    }

    static void TestPdfMergeSplitCompress(string pdf1, string pdf3, string pdfHeavy, string outDir)
    {
        // Tool 8: Merge with page ranges
        var merged = PdfToolsEngine.MergePdfs([new PdfMergeInput(pdf1, "1"), new PdfMergeInput(pdf3, "1-2")], outDir);
        Require(merged.Succeeded && PdfRenderHelper.GetPageCountAsync(merged.PrimaryOutputPath).GetAwaiter().GetResult() == 3);

        // Tool 9: Split (custom ranges, every N, single pages)
        var splitCustom = PdfToolsEngine.SplitPdf(pdf3, outDir, new PdfSplitOptions(PdfSplitMode.CustomRanges, "1-2, 3"));
        Require(splitCustom.Succeeded && splitCustom.AllOutputPaths.Count == 2);
        Require(PdfRenderHelper.GetPageCountAsync(splitCustom.AllOutputPaths[0]).GetAwaiter().GetResult() == 2);
        Require(PdfRenderHelper.GetPageCountAsync(splitCustom.AllOutputPaths[1]).GetAwaiter().GetResult() == 1);

        var splitN = PdfToolsEngine.SplitPdf(pdf3, outDir, new PdfSplitOptions(PdfSplitMode.EveryNPages, EveryNPages: 2));
        Require(splitN.Succeeded && splitN.AllOutputPaths.Count == 2);

        var splitSingle = PdfToolsEngine.SplitPdf(pdf3, outDir, new PdfSplitOptions(PdfSplitMode.SinglePages));
        Require(splitSingle.Succeeded && splitSingle.AllOutputPaths.Count == 3);

        // Tool 10: Compress
        var compressed = PdfToolsEngine.CompressPdf(pdfHeavy, outDir, new PdfCompressOptions(PdfCompressionLevel.Strong));
        Require(compressed.Succeeded && File.Exists(compressed.PrimaryOutputPath));
        Require(PdfRenderHelper.GetPageCountAsync(compressed.PrimaryOutputPath).GetAwaiter().GetResult() == 1);
    }

    static void TestImageConvertAndCompress(string pngPath, string jpgPath, string outDir)
    {
        // Tool 11: Convert PNG -> JPG (white background), WebP, BMP, ICO
        foreach (var fmt in new[] { ImageTargetFormat.Jpg, ImageTargetFormat.Webp, ImageTargetFormat.Bmp, ImageTargetFormat.Ico })
        {
            var r = ImageToolsEngine.ConvertImage(pngPath, outDir, new ImageConvertOptions(fmt, 80));
            Require(r.Succeeded && File.Exists(r.PrimaryOutputPath) && r.OutputBytes > 64);
            if (fmt == ImageTargetFormat.Ico)
            {
                var hdr = File.ReadAllBytes(r.PrimaryOutputPath);
                Require(hdr.Length > 22 && hdr[0] == 0 && hdr[1] == 0 && hdr[2] == 1 && hdr[3] == 0);
            }
        }

        // Tool 12: Compress JPG with resize and EXIF strip
        var comp = ImageToolsEngine.CompressImage(jpgPath, outDir, new ImageCompressOptions(Quality: 55, MaxWidth: 320, MaxHeight: 320, KeepExifMetadata: false));
        Require(comp.Succeeded && File.Exists(comp.PrimaryOutputPath));
        Require(comp.OutputBytes < comp.InputBytes);
        using var checkBmp = SKBitmap.Decode(comp.PrimaryOutputPath);
        Require(checkBmp is not null && checkBmp.Width <= 320 && checkBmp.Height <= 320);
    }

    static void TestWordAndExcelMerge(string docx1, string docx2, string xlsx1, string xlsx2, string outDir)
    {
        // Tool 13: WordMerge
        var wm = OfficeDocMergeEngine.MergeWordDocuments([docx1, docx2], outDir, new WordMergeOptions(InsertPageBreakBetweenDocs: true));
        Require(wm.Succeeded && File.Exists(wm.PrimaryOutputPath));
        using (var doc = WordprocessingDocument.Open(wm.PrimaryOutputPath, false))
        {
            var text = doc.MainDocumentPart!.Document!.Body!.InnerText;
            Require(text.Contains("số 1", StringComparison.Ordinal) && text.Contains("số 2", StringComparison.Ordinal));
            Require(doc.MainDocumentPart.ImageParts.Any());
        }

        // Tool 14a: ExcelMerge SeparateSheets (duplicate long >31 char sheet names)
        var emSep = OfficeDocMergeEngine.MergeExcelWorkbooks([xlsx1, xlsx2], outDir, new ExcelMergeOptions(ExcelMergeMode.SeparateSheets));
        Require(emSep.Succeeded && File.Exists(emSep.PrimaryOutputPath));
        using (var wb = new XLWorkbook(emSep.PrimaryOutputPath))
        {
            Require(wb.Worksheets.Count == 2);
            Require(wb.Worksheets.All(ws => ws.Name.Length <= 31));
            Require(wb.Worksheets.Select(ws => ws.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2);
        }

        // Tool 14b: ExcelMerge AppendRowsSingleSheet (KeepFirstHeaderOnly)
        var emApp = OfficeDocMergeEngine.MergeExcelWorkbooks([xlsx1, xlsx2], outDir, new ExcelMergeOptions(ExcelMergeMode.AppendRowsSingleSheet, KeepFirstHeaderOnly: true));
        Require(emApp.Succeeded && File.Exists(emApp.PrimaryOutputPath));
        using (var wb = new XLWorkbook(emApp.PrimaryOutputPath))
        {
            Require(wb.Worksheets.Count == 1);
            var ws = wb.Worksheets.First();
            // File1 has 1 header + 2 rows; File2 has 1 header (skipped) + 1 row => 4 total rows
            Require(ws.LastRowUsed()!.RowNumber() == 4);
            Require(ws.Cell(1, 1).GetString() == "Sản phẩm");
            Require(ws.Cell(4, 1).GetString() == "Bánh mì");
        }
    }

    static void TestAsyncRunnerAndCancel(string pdfPath, string outDir)
    {
        var state = new OfficeState();
        var settings = new OfficeSettings();
        using var runner = new OfficeJobRunner(state, settings);
        var queue = Enumerable.Range(0, 6).Select(_ => new OfficeQueueItem(pdfPath)).ToList();

        // Cancel immediately after launch
        var task = runner.RunBatchAsync(OfficeToolId.PdfCompress, queue, new OfficeBatchOptions(), outDir);
        runner.CancelCurrent();
        var results = task.GetAwaiter().GetResult();
        Require(!state.IsRunning);
        Require(results.Count <= 6);
    }

    static void TestDynamicIslandAndThemeViews(string pdfPath)
    {
        WpfTestApp.Run(app =>
        {
            foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
            {
                app.Resources.MergedDictionaries[0] = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{theme}.xaml"),
                };

                var w = new NotchWindow { Offscreen = true };
                w.InitHandle();
                try
                {
                    var store = new SettingsStore { ReadOnly = true };
                    var gs = store.Get<GeneralSettings>("general");
                    var shortcuts = new Shortcuts(new HotkeyService(w.Source), store);
                    var fg = new ForegroundWatcher();
                    var cards = new Registry<CardDescriptor>();
                    var tabs = new Registry<TabDescriptor>();
                    var sections = new Registry<SettingsSectionDescriptor>();
                    var segments = new Registry<SegmentDescriptor>();
                    var layout = new CardLayout(cards, gs);

                    var mediaState = new MediaState(new MediaModule())
                    {
                        HasSession = true,
                        IsPlaying = true,
                        Title = "Midnight City",
                        Artist = "M83",
                        ShowLyricsInPill = false,
                        LyricsBarMode = LyricsBarMode.AlwaysWithFallback,
                        CurrentLyricLine = "Waiting in a car",
                    };
                    var statsState = new StatsState { Clock = "14:20" };
                    var officeState = new OfficeState();

                    segments.Register(new SegmentDescriptor("media.compact", SegmentSlot.CompactLeft, 10, () => MediaSegments.Compact(mediaState)));
                    segments.Register(new SegmentDescriptor("stats.compact", SegmentSlot.CompactRight, 10, () => StatsSegments.CompactClock(statsState)));
                    segments.Register(new SegmentDescriptor("media.glance", SegmentSlot.Glance, 10, () => MediaSegments.Glance(mediaState)));
                    segments.Register(new SegmentDescriptor("office.compact.right", SegmentSlot.CompactRight, 4, () => OfficeSegments.CompactIndicator(officeState)));
                    segments.Register(new SegmentDescriptor("office.pill.right", SegmentSlot.PillRight, 4, () => OfficeSegments.PillIndicator(officeState)));
                    segments.Register(new SegmentDescriptor("office.glance", SegmentSlot.Glance, 13, () => OfficeSegments.Glance(officeState, () => { }, () => { }, () => { }, () => { })));

                    var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                    shell.Start();

                    WpfBorder HostById(Panel p, string id) => p.Children.OfType<WpfBorder>().Single(b => (string)b.Tag == id);

                    // 1. Live Activity progress indicator on Dynamic Island
                    Require(HostById(w.CompactRightHost, "office.compact.right").Visibility == Visibility.Collapsed);
                    officeState.PillProgressText = "Office · 65%";
                    officeState.IsRunning = true;
                    Require(HostById(w.CompactRightHost, "office.compact.right").Visibility == Visibility.Visible);
                    Require(HostById(w.PillStrip, "office.pill.right").Visibility == Visibility.Visible);
                    officeState.IsRunning = false;

                    // 2. OfficeGlance temporarily supersedes Media Lyrics and restores on dismiss
                    Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Visible);
                    Require(HostById(w.GlanceStrip, "office.glance").Visibility == Visibility.Collapsed);

                    officeState.GlanceTitle = "Nén PDF hoàn tất";
                    officeState.GlanceMeta = "2 tệp · Giảm 54%";
                    officeState.GlancePriority = GlancePriority.OfficeToast;
                    officeState.HasGlance = true;

                    Require(HostById(w.GlanceStrip, "office.glance").Visibility == Visibility.Visible);
                    Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Collapsed);

                    officeState.HasGlance = false;
                    officeState.GlancePriority = GlancePriority.Default;
                    Require(HostById(w.GlanceStrip, "office.glance").Visibility == Visibility.Collapsed);
                    Require(HostById(w.GlanceStrip, "media.glance").Visibility == Visibility.Visible);

                    // 3. OfficeTab, OfficeSettingsSection, and PdfWorkspaceWindow measure cleanly
                    var ctx = new ModuleContext
                    {
                        Bus = new EventBus(app.Dispatcher),
                        Settings = store,
                        Hotkeys = null!,
                        Shortcuts = shortcuts,
                        Sounds = new Sounds(store),
                        Shell = shell,
                        Dispatcher = app.Dispatcher,
                        Cards = cards,
                        Tabs = tabs,
                        SettingsSections = sections,
                        Segments = segments,
                        Search = new Registry<SearchSource>(),
                        Diagnostic = true,
                    };
                    var officeSettings = new OfficeSettings();
                    using var runner = new OfficeJobRunner(ctx, officeState, officeSettings);
                    var tab = new OfficeTab(ctx, officeState, officeSettings, runner, (_, _) => { }) { Width = 712, Height = 322 };
                    tab.Measure(new Size(712, 322));
                    tab.Arrange(new Rect(0, 0, 712, 322));
                    tab.UpdateLayout();

                    var settingsPage = OfficeSettingsSection.Create(officeSettings, () => { });
                    settingsPage.Measure(new Size(560, 900));
                    settingsPage.Arrange(new Rect(0, 0, 560, 900));
                    settingsPage.UpdateLayout();

                    var ws = new PdfWorkspaceWindow(officeSettings, runner, OfficeToolId.PdfViewer)
                    {
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Left = -20000,
                        Top = 0,
                    };
                    ws.Show();
                    ws.UpdateLayout();
                    ws.Close();

                    fg.Dispose();
                }
                finally
                {
                    w.Close();
                }
            }
        });
    }

    // ---------- Fixture Builders ----------

    static void CreateTextPdf(string path, string[] lines)
    {
        PdfFontResolver.EnsureInstalled();
        using var doc = new PdfSharpDocument();
        var p = doc.AddPage();
        p.Size = PdfSharp.PageSize.A4;
        using var gfx = XGraphics.FromPdfPage(p);
        var font = new XFont("Segoe UI", 12, XFontStyleEx.Regular);
        double y = 72;
        foreach (var l in lines)
        {
            gfx.DrawString(l, font, XBrushes.Black, new XPoint(56, y));
            y += 24;
        }
        doc.Save(path);
    }

    static void CreateMultiPagePdf(string path, int pages)
    {
        PdfFontResolver.EnsureInstalled();
        using var doc = new PdfSharpDocument();
        var font = new XFont("Segoe UI", 16, XFontStyleEx.Bold);
        for (int i = 1; i <= pages; i++)
        {
            var p = doc.AddPage();
            p.Size = PdfSharp.PageSize.A4;
            using var gfx = XGraphics.FromPdfPage(p);
            gfx.DrawString($"Trang {i} / {pages}", font, XBrushes.Black, new XPoint(72, 100));
        }
        doc.Save(path);
    }

    static void CreateHeavyImagePdf(string path, string imagePath)
    {
        using var doc = new PdfSharpDocument();
        var p = doc.AddPage();
        p.Size = PdfSharp.PageSize.A4;
        using var xImg = XImage.FromFile(imagePath);
        using var gfx = XGraphics.FromPdfPage(p);
        gfx.DrawImage(xImg, 40, 40, 480, 320);
        doc.Save(path);
    }

    static void CreateTestPng(string path, int w, int h, bool withAlpha)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(withAlpha ? SKColors.Transparent : SKColors.White);
            using var paint = new SKPaint { Color = new SKColor(59, 130, 246, 255), IsAntialias = true };
            canvas.DrawCircle(w / 2f, h / 2f, Math.Min(w, h) / 3f, paint);
            using var paint2 = new SKPaint { Color = new SKColor(16, 185, 129, 255), IsAntialias = true };
            canvas.DrawRect(20, 20, w / 3f, h / 3f, paint2);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    static void CreateTestJpg(string path, int w, int h)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(245, 247, 250));
            for (int i = 0; i < 12; i++)
            {
                using var paint = new SKPaint { Color = new SKColor((byte)(30 + i * 18), (byte)(90 + i * 10), (byte)(220 - i * 12)) };
                canvas.DrawRect(i * 45, i * 32, 120, 90, paint);
            }
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 95);
        File.WriteAllBytes(path, data.ToArray());
    }

    static void CreateTestDocx(string path, string titleText, string? embedImagePath)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var body = main.Document.Body!;
        body.AppendChild(new Paragraph(new Run(new Text(titleText))));

        if (embedImagePath is not null)
        {
            var imgPart = main.AddImagePart(ImagePartType.Png);
            using (var fs = File.OpenRead(embedImagePath))
                imgPart.FeedData(fs);
            var relId = main.GetIdOfPart(imgPart);
            var drawing = new Drawing(
                new DW.Inline(
                    new DW.Extent { Cx = 1905000L, Cy = 1270000L },
                    new DW.EffectExtent(),
                    new DW.DocProperties { Id = 1U, Name = "Img1" },
                    new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                    new A.Graphic(
                        new A.GraphicData(
                            new PIC.Picture(
                                new PIC.NonVisualPictureProperties(
                                    new PIC.NonVisualDrawingProperties { Id = 0U, Name = "img.png" },
                                    new PIC.NonVisualPictureDrawingProperties()),
                                new PIC.BlipFill(
                                    new A.Blip { Embed = relId },
                                    new A.Stretch(new A.FillRectangle())),
                                new PIC.ShapeProperties(
                                    new A.Transform2D(new A.Offset(), new A.Extents { Cx = 1905000L, Cy = 1270000L }),
                                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));
            body.AppendChild(new Paragraph(new Run(drawing)));
        }

        main.Document.Save();
    }

    static void CreateTestXlsx(string path, string sheetName, (string A, string B)[] rows)
    {
        using var wb = new XLWorkbook();
        var safeName = OfficeDocMergeEngine.MakeUniqueSheetName(sheetName, new HashSet<string>());
        var ws = wb.AddWorksheet(safeName);
        for (int i = 0; i < rows.Length; i++)
        {
            ws.Cell(i + 1, 1).Value = rows[i].A;
            ws.Cell(i + 1, 2).Value = rows[i].B;
        }
        wb.SaveAs(path);
    }

    static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("OfficeChecks assertion failed");
    }
}
