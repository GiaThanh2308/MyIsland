using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Documents;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using PdfPigDocument = UglyToad.PdfPig.PdfDocument;
using PdfSharpDocument = PdfSharp.Pdf.PdfDocument;
using WpBold = DocumentFormat.OpenXml.Wordprocessing.Bold;
using WpItalic = DocumentFormat.OpenXml.Wordprocessing.Italic;
using WpParagraph = DocumentFormat.OpenXml.Wordprocessing.Paragraph;
using WpRun = DocumentFormat.OpenXml.Wordprocessing.Run;
using WpRunProperties = DocumentFormat.OpenXml.Wordprocessing.RunProperties;
using WpTable = DocumentFormat.OpenXml.Wordprocessing.Table;
using WpTableCell = DocumentFormat.OpenXml.Wordprocessing.TableCell;
using WpTableRow = DocumentFormat.OpenXml.Wordprocessing.TableRow;
using WpText = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace MyIsland.Modules.Office;

public sealed record ToPdfOptions(bool PreferExternalOffice = true);

public sealed record ImagesToPdfOptions(
    ImagePdfPageSize PageSize = ImagePdfPageSize.FitImage,
    double MarginPt = 18);

public sealed record PdfToImagesOptions(
    bool UseJpg = false,
    int Dpi = 200,
    string PageRange = "",
    int JpgQuality = 90);

public sealed record PdfToWordOptions(
    bool EmbedImagesForScanPages = true,
    bool EmbedAllPagesAsImages = false);

/// <summary>
/// Group A (Tools 1–4):
/// 1. ToPdf (.docx/.xlsx/.pptx/.txt/.md/.rtf -> PDF via hidden MS Office COM / LibreOffice / pure-.NET fallback)
/// 2. ImagesToPdf (multiple images -> 1 PDF)
/// 3. PdfToImages (PDF -> PNG/JPG at 150/200/300 DPI via Windows.Data.Pdf)
/// 4. PdfToWord (PDF -> UTF-8 .docx via UglyToad.PdfPig + scan-image fallback via Windows.Data.Pdf)
/// </summary>
public static class OfficeConvertEngine
{
    // ---------- Tool 1: ToPdf ----------

    public static OfficeResultRow ConvertToPdf(
        string inputPath,
        string outputDir,
        ToPdfOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fullIn = Path.GetFullPath(inputPath);
        if (!File.Exists(fullIn))
            throw new FileNotFoundException("Không tìm thấy tệp nguồn.", fullIn);

        var ext = Path.GetExtension(fullIn).ToLowerInvariant();
        var inputBytes = new FileInfo(fullIn).Length;
        var destPath = OfficeOutputPaths.GetUniquePath(
            outputDir,
            Path.GetFileNameWithoutExtension(fullIn),
            ".pdf",
            forbiddenPaths);

        string methodUsed = "Pure .NET";
        OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
        {
            ct.ThrowIfCancellationRequested();

            if (options.PreferExternalOffice && ext is ".docx" or ".xlsx" or ".pptx" or ".rtf")
            {
                if (TryExportViaMsOfficeCom(fullIn, ext, tmpPdf, ct))
                {
                    methodUsed = "MS Office";
                    return;
                }
                if (TryExportViaLibreOffice(fullIn, tmpPdf, ct))
                {
                    methodUsed = "LibreOffice";
                    return;
                }
            }

            ct.ThrowIfCancellationRequested();
            ConvertToPdfPureDotNet(fullIn, ext, tmpPdf, ct);
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            inputBytes,
            outBytes,
            Succeeded: true,
            DetailText: $"PDF ({methodUsed}) · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    static bool TryExportViaMsOfficeCom(string inputPath, string ext, string tempPdfPath, CancellationToken ct)
    {
        string? progId = ext switch
        {
            ".docx" or ".rtf" => "Word.Application",
            ".xlsx" => "Excel.Application",
            ".pptx" => "PowerPoint.Application",
            _ => null,
        };
        if (progId is null) return false;
        var comType = Type.GetTypeFromProgID(progId, throwOnError: false);
        if (comType is null) return false;

        bool ok = false;
        Exception? failure = null;
        var sta = new Thread(() =>
        {
            dynamic? app = null;
            dynamic? doc = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                app = Activator.CreateInstance(comType);
                if (app is null) return;

                if (progId == "Word.Application")
                {
                    app.Visible = false;
                    app.DisplayAlerts = 0; // wdAlertsNone
                    doc = app.Documents.Open(inputPath, ReadOnly: true, Visible: false);
                    doc.ExportAsFixedFormat(tempPdfPath, 17); // wdExportFormatPDF = 17
                    doc.Close(false);
                    ok = File.Exists(tempPdfPath);
                }
                else if (progId == "Excel.Application")
                {
                    app.Visible = false;
                    app.DisplayAlerts = false;
                    doc = app.Workbooks.Open(inputPath, ReadOnly: true);
                    doc.ExportAsFixedFormat(0, tempPdfPath); // xlTypePDF = 0
                    doc.Close(false);
                    ok = File.Exists(tempPdfPath);
                }
                else if (progId == "PowerPoint.Application")
                {
                    doc = app.Presentations.Open(inputPath, -1, 0, 0); // ReadOnly=msoTrue, WithWindow=msoFalse
                    doc.SaveAs(tempPdfPath, 32); // ppSaveAsPDF = 32
                    doc.Close();
                    ok = File.Exists(tempPdfPath);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                ok = false;
            }
            finally
            {
                try { doc?.Close(false); } catch { }
                try { app?.Quit(false); } catch { }
                if (doc is not null) try { Marshal.FinalReleaseComObject(doc); } catch { }
                if (app is not null) try { Marshal.FinalReleaseComObject(app); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "OfficeComPdf",
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        while (!sta.Join(100))
        {
            if (ct.IsCancellationRequested) break;
        }
        _ = failure;
        return ok;
    }

    static bool TryExportViaLibreOffice(string inputPath, string tempPdfPath, CancellationToken ct)
    {
        var soffice = FindLibreOfficePath();
        if (soffice is null) return false;

        var tempWorkDir = Path.Combine(Path.GetTempPath(), "MyIsland_lo_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempWorkDir);
        try
        {
            var psi = new ProcessStartInfo(soffice)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--headless");
            psi.ArgumentList.Add("--norestore");
            psi.ArgumentList.Add("--convert-to");
            psi.ArgumentList.Add("pdf");
            psi.ArgumentList.Add("--outdir");
            psi.ArgumentList.Add(tempWorkDir);
            psi.ArgumentList.Add(inputPath);

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            while (!proc.WaitForExit(150))
            {
                if (ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return false;
                }
            }

            var expected = Path.Combine(tempWorkDir, Path.GetFileNameWithoutExtension(inputPath) + ".pdf");
            if (!File.Exists(expected)) return false;
            File.Move(expected, tempPdfPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(tempWorkDir, recursive: true); } catch { }
        }
    }

    static string? FindLibreOfficePath()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LibreOffice", "program", "soffice.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static void ConvertToPdfPureDotNet(string inputPath, string ext, string destPdfPath, CancellationToken ct)
    {
        PdfFontResolver.EnsureInstalled();
        switch (ext)
        {
            case ".txt":
            case ".md":
                RenderLinesToPdf(ReadTextLines(inputPath, isMarkdown: ext == ".md"), destPdfPath, ct);
                break;
            case ".rtf":
                var plainRtf = ExtractRtfPlainText(inputPath);
                RenderLinesToPdf(plainRtf.Split(["\r\n", "\n"], StringSplitOptions.None)
                    .Select(l => new StyledLine(l, 11, false, false, false)).ToList(), destPdfPath, ct);
                break;
            case ".docx":
                RenderDocxToPdf(inputPath, destPdfPath, ct);
                break;
            case ".xlsx":
                RenderXlsxToPdf(inputPath, destPdfPath, ct);
                break;
            case ".pptx":
                RenderPptxToPdf(inputPath, destPdfPath, ct);
                break;
            default:
                throw new NotSupportedException($"Chưa hỗ trợ chuyển định dạng {ext} sang PDF.");
        }
    }

    sealed record StyledLine(string Text, double FontSize, bool Bold, bool Italic, bool IsCode, double SpaceAfter = 3);

    static List<StyledLine> ReadTextLines(string path, bool isMarkdown)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8);
        var lines = new List<StyledLine>();
        bool inCode = false;
        foreach (var rawLine in raw.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var l = rawLine;
            if (isMarkdown && l.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                lines.Add(new StyledLine(l, 9.5, false, false, true, 1.5));
                continue;
            }
            if (isMarkdown && l.StartsWith("### ", StringComparison.Ordinal))
                lines.Add(new StyledLine(l[4..], 13, true, false, false, 5));
            else if (isMarkdown && l.StartsWith("## ", StringComparison.Ordinal))
                lines.Add(new StyledLine(l[3..], 15, true, false, false, 6));
            else if (isMarkdown && l.StartsWith("# ", StringComparison.Ordinal))
                lines.Add(new StyledLine(l[2..], 18, true, false, false, 8));
            else if (isMarkdown && (l.StartsWith("- ", StringComparison.Ordinal) || l.StartsWith("* ", StringComparison.Ordinal)))
                lines.Add(new StyledLine("  • " + l[2..], 11, false, false, false, 3));
            else
                lines.Add(new StyledLine(l, 11, false, false, false, 3));
        }
        return lines;
    }

    static string ExtractRtfPlainText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var result = "";
        var sta = new Thread(() =>
        {
            try
            {
                var doc = new FlowDocument();
                var range = new TextRange(doc.ContentStart, doc.ContentEnd);
                using var ms = new MemoryStream(bytes, writable: false);
                range.Load(ms, System.Windows.DataFormats.Rtf);
                result = range.Text;
            }
            catch
            {
                result = Encoding.UTF8.GetString(bytes);
            }
        })
        { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        return result;
    }

    static void RenderLinesToPdf(IReadOnlyList<StyledLine> lines, string destPdfPath, CancellationToken ct)
    {
        using var pdf = new PdfSharpDocument();
        pdf.Info.Creator = "MyIsland Office";
        const double margin = 48;
        PdfPage? page = null;
        XGraphics? gfx = null;
        double y = 0, maxY = 0, usableW = 0;

        void NewPage()
        {
            gfx?.Dispose();
            page = pdf.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            gfx = XGraphics.FromPdfPage(page);
            usableW = page.Width.Point - margin * 2;
            y = margin;
            maxY = page.Height.Point - margin;
        }

        NewPage();
        try
        {
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                var style = (line.Bold, line.Italic) switch
                {
                    (true, true) => XFontStyleEx.BoldItalic,
                    (true, false) => XFontStyleEx.Bold,
                    (false, true) => XFontStyleEx.Italic,
                    _ => XFontStyleEx.Regular,
                };
                var font = new XFont(line.IsCode ? "Consolas" : "Segoe UI", line.FontSize, style);
                var lineHeight = line.FontSize * 1.4;

                if (string.IsNullOrEmpty(line.Text))
                {
                    y += lineHeight * 0.65;
                    if (y > maxY) NewPage();
                    continue;
                }

                foreach (var wrapped in WrapText(gfx!, line.Text, font, usableW))
                {
                    if (y + lineHeight > maxY) NewPage();
                    gfx!.DrawString(wrapped, font, XBrushes.Black, new XPoint(margin, y + line.FontSize));
                    y += lineHeight;
                }
                y += line.SpaceAfter;
            }
        }
        finally
        {
            gfx?.Dispose();
        }
        pdf.Save(destPdfPath);
    }

    static void RenderDocxToPdf(string docxPath, string destPdfPath, CancellationToken ct)
    {
        using var wordDoc = WordprocessingDocument.Open(docxPath, isEditable: false);
        var main = wordDoc.MainDocumentPart;
        var body = main?.Document?.Body;
        if (body is null)
        {
            RenderLinesToPdf([new StyledLine("", 11, false, false, false)], destPdfPath, ct);
            return;
        }

        using var pdf = new PdfSharpDocument();
        pdf.Info.Creator = "MyIsland Office";
        const double margin = 48;
        PdfPage? page = null;
        XGraphics? gfx = null;
        double y = 0, maxY = 0, usableW = 0;

        void NewPage()
        {
            gfx?.Dispose();
            page = pdf.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            gfx = XGraphics.FromPdfPage(page);
            usableW = page.Width.Point - margin * 2;
            y = margin;
            maxY = page.Height.Point - margin;
        }

        NewPage();
        try
        {
            foreach (var child in body.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                if (child is WpParagraph p)
                {
                    var text = p.InnerText;
                    var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
                    bool isHeading = styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase);
                    double fontSize = styleId.Equals("Heading1", StringComparison.OrdinalIgnoreCase) ? 17
                        : styleId.Equals("Heading2", StringComparison.OrdinalIgnoreCase) ? 14
                        : isHeading ? 12.5 : 11;
                    bool isBold = isHeading || p.Descendants<WpRun>().Any(r => r.RunProperties?.Bold is not null);
                    bool isItalic = p.Descendants<WpRun>().Any(r => r.RunProperties?.Italic is not null);

                    // Draw embedded images inside paragraph if any
                    foreach (var blip in p.Descendants<A.Blip>())
                    {
                        var relId = blip.Embed?.Value;
                        if (relId is not null && main!.GetPartById(relId) is ImagePart imgPart)
                        {
                            using var imgStream = imgPart.GetStream();
                            using var ms = new MemoryStream();
                            imgStream.CopyTo(ms);
                            var png = EnsurePdfCompatibleImageBytes(ms.ToArray());
                            if (png is not null)
                            {
                                using var xImgStream = new MemoryStream(png, writable: false);
                                using var xImg = XImage.FromStream(xImgStream);
                                double w = Math.Min(usableW, xImg.PointWidth);
                                double h = w * (xImg.PointHeight / Math.Max(1, xImg.PointWidth));
                                if (h > maxY - margin)
                                {
                                    h = maxY - margin;
                                    w = h * (xImg.PointWidth / Math.Max(1, xImg.PointHeight));
                                }
                                if (y + h > maxY) NewPage();
                                gfx!.DrawImage(xImg, margin, y, w, h);
                                y += h + 6;
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var fontStyle = (isBold, isItalic) switch
                        {
                            (true, true) => XFontStyleEx.BoldItalic,
                            (true, false) => XFontStyleEx.Bold,
                            (false, true) => XFontStyleEx.Italic,
                            _ => XFontStyleEx.Regular,
                        };
                        var font = new XFont("Segoe UI", fontSize, fontStyle);
                        var lh = fontSize * 1.4;
                        foreach (var wline in WrapText(gfx!, text, font, usableW))
                        {
                            if (y + lh > maxY) NewPage();
                            gfx!.DrawString(wline, font, XBrushes.Black, new XPoint(margin, y + fontSize));
                            y += lh;
                        }
                        y += isHeading ? 5 : 3;
                    }
                    else
                    {
                        y += 6;
                    }
                }
                else if (child is WpTable tbl)
                {
                    var font = new XFont("Segoe UI", 10, XFontStyleEx.Regular);
                    var headerFont = new XFont("Segoe UI", 10, XFontStyleEx.Bold);
                    var pen = new XPen(XColors.Gray, 0.5);
                    int rowIdx = 0;
                    foreach (var row in tbl.Elements<WpTableRow>())
                    {
                        var cells = row.Elements<WpTableCell>().Select(c => c.InnerText.Trim()).ToList();
                        if (cells.Count == 0) continue;
                        double colW = usableW / cells.Count;
                        double rowH = 20;
                        if (y + rowH > maxY) NewPage();
                        for (int c = 0; c < cells.Count; c++)
                        {
                            var cellRect = new XRect(margin + c * colW, y, colW, rowH);
                            if (rowIdx == 0)
                                gfx!.DrawRectangle(new XSolidBrush(XColor.FromArgb(240, 242, 245)), cellRect);
                            gfx!.DrawRectangle(pen, cellRect);
                            var f = rowIdx == 0 ? headerFont : font;
                            var txt = ClipToWidth(gfx, cells[c], f, colW - 8);
                            gfx.DrawString(txt, f, XBrushes.Black, new XPoint(cellRect.X + 4, cellRect.Y + 13));
                        }
                        y += rowH;
                        rowIdx++;
                    }
                    y += 8;
                }
            }
        }
        finally
        {
            gfx?.Dispose();
        }
        pdf.Save(destPdfPath);
    }

    static void RenderXlsxToPdf(string xlsxPath, string destPdfPath, CancellationToken ct)
    {
        using var wb = new XLWorkbook(xlsxPath);
        using var pdf = new PdfSharpDocument();
        pdf.Info.Creator = "MyIsland Office";
        const double margin = 36;
        var titleFont = new XFont("Segoe UI", 13, XFontStyleEx.Bold);
        var headerFont = new XFont("Segoe UI", 9.5, XFontStyleEx.Bold);
        var cellFont = new XFont("Segoe UI", 9.5, XFontStyleEx.Regular);
        var borderPen = new XPen(XColor.FromArgb(200, 204, 210), 0.5);
        var headerFill = new XSolidBrush(XColor.FromArgb(236, 240, 245));

        foreach (var ws in wb.Worksheets)
        {
            ct.ThrowIfCancellationRequested();
            var range = ws.RangeUsed();
            var page = pdf.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            page.Orientation = PdfSharp.PageOrientation.Landscape;
            var gfx = XGraphics.FromPdfPage(page);
            try
            {
                double usableW = page.Width.Point - margin * 2;
                double maxY = page.Height.Point - margin;
                double y = margin;
                gfx.DrawString(ws.Name, titleFont, XBrushes.Black, new XPoint(margin, y + 12));
                y += 24;

                if (range is null)
                {
                    gfx.DrawString("(Trang tính trống)", cellFont, XBrushes.Gray, new XPoint(margin, y + 12));
                    continue;
                }

                int cols = Math.Min(range.ColumnCount(), 14);
                double colW = usableW / Math.Max(1, cols);
                const double rowH = 18;
                int firstRow = range.FirstRow().RowNumber();
                int lastRow = range.LastRow().RowNumber();
                int firstCol = range.FirstColumn().ColumnNumber();

                for (int r = firstRow; r <= lastRow; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (y + rowH > maxY)
                    {
                        gfx.Dispose();
                        page = pdf.AddPage();
                        page.Size = PdfSharp.PageSize.A4;
                        page.Orientation = PdfSharp.PageOrientation.Landscape;
                        gfx = XGraphics.FromPdfPage(page);
                        y = margin;
                    }
                    bool isHeader = r == firstRow;
                    for (int c = 0; c < cols; c++)
                    {
                        var rect = new XRect(margin + c * colW, y, colW, rowH);
                        if (isHeader) gfx.DrawRectangle(headerFill, rect);
                        gfx.DrawRectangle(borderPen, rect);
                        var text = ws.Cell(r, firstCol + c).GetFormattedString();
                        var f = isHeader ? headerFont : cellFont;
                        var clipped = ClipToWidth(gfx, text, f, colW - 6);
                        gfx.DrawString(clipped, f, XBrushes.Black, new XPoint(rect.X + 3, rect.Y + 12));
                    }
                    y += rowH;
                }
            }
            finally
            {
                gfx.Dispose();
            }
        }
        pdf.Save(destPdfPath);
    }

    static void RenderPptxToPdf(string pptxPath, string destPdfPath, CancellationToken ct)
    {
        using var pres = PresentationDocument.Open(pptxPath, isEditable: false);
        var presPart = pres.PresentationPart;
        var slideIds = presPart?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>().ToList() ?? [];

        using var pdf = new PdfSharpDocument();
        pdf.Info.Creator = "MyIsland Office";
        var headingFont = new XFont("Segoe UI", 18, XFontStyleEx.Bold);
        var bodyFont = new XFont("Segoe UI", 12.5, XFontStyleEx.Regular);

        if (slideIds.Count == 0)
        {
            var p = pdf.AddPage();
            p.Size = PdfSharp.PageSize.A4;
            p.Orientation = PdfSharp.PageOrientation.Landscape;
        }
        else
        {
            int idx = 1;
            foreach (var sid in slideIds)
            {
                ct.ThrowIfCancellationRequested();
                var slidePart = (SlidePart)presPart!.GetPartById(sid.RelationshipId!);
                var page = pdf.AddPage();
                page.Size = PdfSharp.PageSize.A4;
                page.Orientation = PdfSharp.PageOrientation.Landscape;
                using var gfx = XGraphics.FromPdfPage(page);
                const double margin = 48;
                double usableW = page.Width.Point - margin * 2;
                double y = margin;

                var paragraphs = (slidePart.Slide?.Descendants<A.Paragraph>() ?? [])
                    .Select(p => string.Concat(p.Descendants<A.Text>().Select(t => t.Text)).Trim())
                    .Where(t => !string.IsNullOrEmpty(t))
                    .ToList();

                for (int i = 0; i < paragraphs.Count; i++)
                {
                    var font = i == 0 ? headingFont : bodyFont;
                    var lh = (i == 0 ? 18 : 12.5) * 1.4;
                    foreach (var line in WrapText(gfx, paragraphs[i], font, usableW))
                    {
                        if (y + lh > page.Height.Point - margin) break;
                        gfx.DrawString(line, font, XBrushes.Black, new XPoint(margin, y + (i == 0 ? 18 : 12.5)));
                        y += lh;
                    }
                    y += i == 0 ? 14 : 6;
                }
                gfx.DrawString($"Slide {idx++}", new XFont("Segoe UI", 9, XFontStyleEx.Regular), XBrushes.Gray,
                    new XPoint(page.Width.Point - margin - 45, page.Height.Point - 20));
            }
        }
        pdf.Save(destPdfPath);
    }

    // ---------- Tool 2: ImagesToPdf ----------

    public static OfficeResultRow ImagesToPdf(
        IReadOnlyList<string> imagePaths,
        string outputDir,
        ImagesToPdfOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null)
    {
        if (imagePaths.Count == 0)
            throw new ArgumentException("Chưa có ảnh nào để gộp sang PDF.");

        var baseName = imagePaths.Count == 1
            ? Path.GetFileNameWithoutExtension(imagePaths[0])
            : Path.GetFileNameWithoutExtension(imagePaths[0]) + "_images";
        var destPath = OfficeOutputPaths.GetUniquePath(outputDir, baseName, ".pdf", forbiddenPaths);
        long totalIn = 0;

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
        {
            using var pdf = new PdfSharpDocument();
            pdf.Info.Creator = "MyIsland Office";
            double margin = Math.Clamp(options.MarginPt, 0, 72);

            for (int i = 0; i < imagePaths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var imgPath = Path.GetFullPath(imagePaths[i]);
                onProgress?.Invoke(i + 1, imagePaths.Count, Path.GetFileName(imgPath));

                var raw = File.ReadAllBytes(imgPath);
                totalIn += raw.LongLength;
                var compatible = EnsurePdfCompatibleImageBytes(raw)
                    ?? throw new InvalidDataException($"Không đọc được tệp ảnh: {Path.GetFileName(imgPath)}");

                using var ms = new MemoryStream(compatible, writable: false);
                using var xImg = XImage.FromStream(ms);
                var page = pdf.AddPage();

                if (options.PageSize == ImagePdfPageSize.FitImage)
                {
                    page.Width = XUnit.FromPoint(xImg.PointWidth + margin * 2);
                    page.Height = XUnit.FromPoint(xImg.PointHeight + margin * 2);
                }
                else
                {
                    page.Size = PdfSharp.PageSize.A4;
                    page.Orientation = options.PageSize == ImagePdfPageSize.A4Landscape
                        ? PdfSharp.PageOrientation.Landscape
                        : PdfSharp.PageOrientation.Portrait;
                }

                double availW = Math.Max(10, page.Width.Point - margin * 2);
                double availH = Math.Max(10, page.Height.Point - margin * 2);
                double scale = Math.Min(availW / Math.Max(1, xImg.PointWidth), availH / Math.Max(1, xImg.PointHeight));
                double drawW = xImg.PointWidth * scale;
                double drawH = xImg.PointHeight * scale;
                double x = margin + (availW - drawW) / 2.0;
                double y = margin + (availH - drawH) / 2.0;

                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawImage(xImg, x, y, drawW, drawH);
            }

            pdf.Save(tmpPdf);
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            totalIn,
            outBytes,
            Succeeded: true,
            DetailText: $"{imagePaths.Count} ảnh -> PDF · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    // ---------- Tool 3: PdfToImages ----------

    public static async Task<OfficeResultRow> PdfToImagesAsync(
        string pdfPath,
        string outputDir,
        PdfToImagesOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        var fullIn = Path.GetFullPath(pdfPath);
        var pdfBytes = await File.ReadAllBytesAsync(fullIn, ct).ConfigureAwait(false);
        using var ms = new MemoryStream(pdfBytes, writable: false);
        using var ras = ms.AsRandomAccessStream();
        var doc = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(ras).AsTask(ct).ConfigureAwait(false);

        int pageCount = (int)doc.PageCount;
        var indices = string.IsNullOrWhiteSpace(options.PageRange)
            ? Enumerable.Range(0, pageCount).ToList()
            : PdfToolsEngine.ParsePageRangeList(options.PageRange, pageCount);

        if (indices.Count == 0)
            throw new InvalidOperationException("Không có trang hợp lệ trong khoảng đã chọn.");

        var ext = options.UseJpg ? ".jpg" : ".png";
        var stem = Path.GetFileNameWithoutExtension(fullIn);
        int dpi = options.Dpi is 150 or 200 or 300 ? options.Dpi : 200;

        var outputFiles = new List<string>(indices.Count);
        long totalOut = 0;

        foreach (var pageIdx in indices)
        {
            ct.ThrowIfCancellationRequested();
            var pngBytes = await PdfRenderHelper.RenderPageFromDocAsync(doc, pageIdx, dpi, null, ct).ConfigureAwait(false);
            byte[] finalBytes = pngBytes;
            if (options.UseJpg)
            {
                using var sk = ImageToolsEngine.DecodeSkiaBitmap("page.png", pngBytes);
                finalBytes = ImageToolsEngine.EncodeBitmap(sk, SKEncodedImageFormat.Jpeg, Math.Clamp(options.JpgQuality, 50, 100), flattenWhite: true);
            }

            var outPath = OfficeOutputPaths.GetUniquePath(outputDir, $"{stem}_p{pageIdx + 1}", ext, forbiddenPaths);
            OfficeOutputPaths.WriteBytesAtomic(outPath, finalBytes);
            outputFiles.Add(outPath);
            totalOut += finalBytes.LongLength;
        }

        return new OfficeResultRow(
            outputFiles.Count == 1 ? Path.GetFileName(outputFiles[0]) : $"{stem} ({outputFiles.Count} ảnh)",
            outputFiles[0],
            outputFiles,
            pdfBytes.LongLength,
            totalOut,
            Succeeded: true,
            DetailText: $"{outputFiles.Count} trang · {dpi} DPI · {ext.TrimStart('.').ToUpperInvariant()}");
    }

    // ---------- Tool 4: PdfToWord ----------

    public static async Task<OfficeResultRow> PdfToWordAsync(
        string pdfPath,
        string outputDir,
        PdfToWordOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        var fullIn = Path.GetFullPath(pdfPath);
        var pdfBytes = await File.ReadAllBytesAsync(fullIn, ct).ConfigureAwait(false);
        var destPath = OfficeOutputPaths.GetUniquePath(
            outputDir,
            Path.GetFileNameWithoutExtension(fullIn),
            ".docx",
            forbiddenPaths);

        Windows.Data.Pdf.PdfDocument? renderDoc = null;
        if (options.EmbedImagesForScanPages || options.EmbedAllPagesAsImages)
        {
            var ms = new MemoryStream(pdfBytes, writable: false);
            var ras = ms.AsRandomAccessStream();
            renderDoc = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(ras).AsTask(ct).ConfigureAwait(false);
        }

        int extractedPages = 0;
        int imagePages = 0;

        using var msPig = new MemoryStream(pdfBytes, writable: false);
        using var pig = PdfPigDocument.Open(msPig);

        var pageData = new List<(int PageNumber, List<ExtractedLine> Lines, bool IsScan)>();
        var allFontSizes = new List<double>();

        foreach (var page in pig.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var words = page.GetWords().ToList();
            if (words.Count == 0 || options.EmbedAllPagesAsImages)
            {
                pageData.Add((page.Number, [], true));
                continue;
            }

            var lines = GroupWordsIntoLines(words);
            foreach (var l in lines)
                if (l.FontSize > 0) allFontSizes.Add(l.FontSize);
            pageData.Add((page.Number, lines, false));
        }

        double bodySize = allFontSizes.Count > 0
            ? allFontSizes.OrderBy(s => s).ElementAt(allFontSizes.Count / 2)
            : 11.0;

        // Pre-render scan pages asynchronously before writing OpenXML synchronously
        var renderedImages = new Dictionary<int, (byte[] PngBytes, double WidthPt, double HeightPt)>();
        if (renderDoc is not null)
        {
            foreach (var p in pageData.Where(x => x.IsScan))
            {
                ct.ThrowIfCancellationRequested();
                var png = await PdfRenderHelper.RenderPageFromDocAsync(renderDoc, p.PageNumber - 1, 150, null, ct).ConfigureAwait(false);
                using var wpage = renderDoc.GetPage((uint)(p.PageNumber - 1));
                renderedImages[p.PageNumber] = (png, wpage.Size.Width * 72.0 / 96.0, wpage.Size.Height * 72.0 / 96.0);
            }
        }

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpDocx =>
        {
            using var doc = WordprocessingDocument.Create(tmpDocx, WordprocessingDocumentType.Document);
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body());
            var body = main.Document.Body!;

            for (int i = 0; i < pageData.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p = pageData[i];

                if (i > 0)
                    body.AppendChild(new WpParagraph(new WpRun(new Break { Type = BreakValues.Page })));

                if (p.IsScan && renderedImages.TryGetValue(p.PageNumber, out var imgInfo))
                {
                    imagePages++;
                    AppendEmbeddedPngParagraph(main, body, imgInfo.PngBytes, imgInfo.WidthPt, imgInfo.HeightPt);
                    continue;
                }

                extractedPages++;
                double? prevBottom = null;
                foreach (var line in p.Lines)
                {
                    bool isHeading = line.FontSize >= bodySize * 1.22;
                    bool isGap = prevBottom.HasValue && (prevBottom.Value - line.Top) > Math.Max(14, line.FontSize * 1.6);

                    var runProps = new WpRunProperties(
                        new RunFonts { Ascii = "Segoe UI", HighAnsi = "Segoe UI", ComplexScript = "Segoe UI" },
                        new FontSize { Val = Math.Clamp((int)Math.Round(line.FontSize * 2), 16, 56).ToString() });
                    if (isHeading || line.IsBold) runProps.AppendChild(new WpBold());
                    if (line.IsItalic) runProps.AppendChild(new WpItalic());

                    var pProps = new ParagraphProperties(
                        new SpacingBetweenLines
                        {
                            Before = isGap ? "120" : "0",
                            After = isHeading ? "120" : "60",
                        });

                    var run = new WpRun(runProps, new WpText(line.Text) { Space = SpaceProcessingModeValues.Preserve });
                    body.AppendChild(new WpParagraph(pProps, run));
                    prevBottom = line.Bottom;
                }
            }
            main.Document.Save();
        });

        var outBytes = new FileInfo(destPath).Length;
        var modeNote = imagePages > 0 && extractedPages == 0
            ? $"{imagePages} trang ảnh"
            : imagePages > 0
                ? $"{extractedPages} trang chữ · {imagePages} trang scan"
                : $"{extractedPages} trang văn bản";

        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            pdfBytes.LongLength,
            outBytes,
            Succeeded: true,
            DetailText: $"DOCX ({modeNote}) · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    sealed record ExtractedLine(string Text, double Top, double Bottom, double FontSize, bool IsBold, bool IsItalic);

    static List<ExtractedLine> GroupWordsIntoLines(IReadOnlyList<Word> words)
    {
        var sorted = words.OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left).ToList();
        var groups = new List<List<Word>>();

        foreach (var w in sorted)
        {
            double midY = (w.BoundingBox.Bottom + w.BoundingBox.Top) / 2.0;
            double tol = Math.Max(3.5, w.BoundingBox.Height * 0.55);
            var match = groups.FirstOrDefault(g =>
            {
                double gMid = (g[0].BoundingBox.Bottom + g[0].BoundingBox.Top) / 2.0;
                return Math.Abs(gMid - midY) <= tol;
            });
            if (match is not null) match.Add(w);
            else groups.Add([w]);
        }

        var lines = new List<ExtractedLine>(groups.Count);
        foreach (var g in groups.OrderByDescending(gr => gr.Average(w => w.BoundingBox.Bottom)))
        {
            var ordered = g.OrderBy(w => w.BoundingBox.Left).ToList();
            var sb = new StringBuilder();
            double? prevRight = null;
            foreach (var w in ordered)
            {
                if (prevRight.HasValue && w.BoundingBox.Left - prevRight.Value > 1.5)
                    sb.Append(' ');
                sb.Append(w.Text);
                prevRight = w.BoundingBox.Right;
            }
            var letters = ordered.SelectMany(w => w.Letters).ToList();
            double avgSize = letters.Count > 0 ? letters.Average(l => l.PointSize > 0 ? l.PointSize : 11.0) : 11.0;
            bool bold = letters.Any(l => l.FontName?.Contains("Bold", StringComparison.OrdinalIgnoreCase) == true);
            bool italic = letters.Any(l => l.FontName?.Contains("Italic", StringComparison.OrdinalIgnoreCase) == true
                                        || l.FontName?.Contains("Oblique", StringComparison.OrdinalIgnoreCase) == true);
            lines.Add(new ExtractedLine(
                sb.ToString().Trim(),
                ordered.Max(w => w.BoundingBox.Top),
                ordered.Min(w => w.BoundingBox.Bottom),
                avgSize,
                bold,
                italic));
        }
        return lines;
    }

    static void AppendEmbeddedPngParagraph(MainDocumentPart main, Body body, byte[] pngBytes, double widthPt, double heightPt)
    {
        var imagePart = main.AddImagePart(ImagePartType.Png);
        using (var imgStream = new MemoryStream(pngBytes, writable: false))
            imagePart.FeedData(imgStream);
        string relId = main.GetIdOfPart(imagePart);

        const double maxWidthPt = 468.0; // 6.5 inches inside A4 margins
        double scale = widthPt > maxWidthPt ? maxWidthPt / widthPt : 1.0;
        long cx = (long)Math.Round(widthPt * scale * 12700.0); // 1 pt = 12700 EMUs
        long cy = (long)Math.Round(heightPt * scale * 12700.0);

        var drawing = new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = cx, Cy = cy },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = 1U, Name = "PageImage" },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = 0U, Name = "page.png" },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relId, CompressionState = A.BlipCompressionValues.Print },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = cx, Cy = cy }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }))
                    )
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })
            ));

        body.AppendChild(new WpParagraph(new WpRun(drawing)));
    }

    // ---------- Shared Helpers ----------

    internal static byte[]? EnsurePdfCompatibleImageBytes(byte[] rawBytes)
    {
        try
        {
            using var sk = ImageToolsEngine.DecodeSkiaBitmap("img", rawBytes);
            // PDFsharp natively handles PNG and JPEG streams directly
            return ImageToolsEngine.EncodeBitmap(sk, SKEncodedImageFormat.Png, 100, flattenWhite: false);
        }
        catch
        {
            return null;
        }
    }

    static List<string> WrapText(XGraphics gfx, string text, XFont font, double maxWidth)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            result.Add("");
            return result;
        }

        var words = text.Split(' ');
        var current = new StringBuilder();
        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (gfx.MeasureString(candidate, font).Width <= maxWidth)
            {
                current.Clear();
                current.Append(candidate);
                continue;
            }

            if (current.Length > 0)
            {
                result.Add(current.ToString());
                current.Clear();
            }

            // Hard-break a single very long token if needed
            if (gfx.MeasureString(word, font).Width > maxWidth)
            {
                var part = new StringBuilder();
                foreach (var ch in word)
                {
                    if (gfx.MeasureString(part.ToString() + ch, font).Width > maxWidth && part.Length > 0)
                    {
                        result.Add(part.ToString());
                        part.Clear();
                    }
                    part.Append(ch);
                }
                current.Append(part);
            }
            else
            {
                current.Append(word);
            }
        }
        if (current.Length > 0)
            result.Add(current.ToString());
        return result;
    }

    static string ClipToWidth(XGraphics gfx, string text, XFont font, double maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 8) return "";
        if (gfx.MeasureString(text, font).Width <= maxWidth) return text;
        int len = text.Length;
        while (len > 1 && gfx.MeasureString(text[..len] + "…", font).Width > maxWidth)
            len--;
        return text[..len] + "…";
    }
}
