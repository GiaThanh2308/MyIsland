using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace MyIsland.Modules.Office;

public sealed record OrganizedPageSpec(int SourcePageIndexZeroBased, int RotationDeltaDegrees = 0);

public enum PdfAnnotationKind
{
    Freehand,
    Highlighter,
    Rectangle,
    Arrow,
    Text,
}

public sealed record PdfNormPoint(double X, double Y);

public sealed record PdfAnnotationItem(
    PdfAnnotationKind Kind,
    string HexColor,
    double Thickness,
    IReadOnlyList<PdfNormPoint> Points,
    string Text = "",
    double FontSize = 14);

public sealed record PdfMergeInput(string FilePath, string PageRange = "");

public sealed record PdfSplitOptions(
    PdfSplitMode Mode = PdfSplitMode.CustomRanges,
    string CustomRanges = "1",
    int EveryNPages = 1,
    bool CombineCustomRangesIntoSingleFile = false);

public sealed record PdfCompressOptions(PdfCompressionLevel Level = PdfCompressionLevel.Balanced);

/// <summary>
/// Group B (Tools 6–10) PDF structure engine using pure-.NET <see cref="PdfSharp"/> (MIT):
/// - Organize (reorder / rotate / delete / duplicate)
/// - Annotate (freehand / highlighter / rectangle / arrow / UTF-8 Vietnamese text)
/// - Merge (multi-file + optional per-file page ranges)
/// - Split (custom ranges / every N pages / single pages)
/// - Compress (stream optimization + embedded image downscaling/recompression)
/// </summary>
public static class PdfToolsEngine
{
    // ---------- Page Range Parsing ----------

    /// <summary>
    /// Parses a comma-separated 1-based page specification like <c>"1-3, 5, 8-10"</c> into 0-based page indices.
    /// </summary>
    public static List<int> ParsePageRangeList(string spec, int totalPages)
    {
        var result = new List<int>();
        foreach (var group in SplitRangeGroups(spec, totalPages))
            result.AddRange(group.Indices);
        return result;
    }

    public static List<(string Label, List<int> Indices)> SplitRangeGroups(string spec, int totalPages)
    {
        var groups = new List<(string Label, List<int> Indices)>();
        if (totalPages <= 0) return groups;
        if (string.IsNullOrWhiteSpace(spec))
        {
            groups.Add(($"1-{totalPages}", Enumerable.Range(0, totalPages).ToList()));
            return groups;
        }

        foreach (var rawToken in spec.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = rawToken.IndexOf('-');
            if (dash > 0)
            {
                var leftStr = rawToken[..dash].Trim();
                var rightStr = rawToken[(dash + 1)..].Trim();
                if (!int.TryParse(leftStr, out int start) || !int.TryParse(rightStr, out int end))
                    throw new FormatException($"Khoảng trang không hợp lệ: '{rawToken}'.");
                start = Math.Clamp(start, 1, totalPages);
                end = Math.Clamp(end, 1, totalPages);
                var list = new List<int>();
                if (start <= end)
                {
                    for (int p = start; p <= end; p++) list.Add(p - 1);
                }
                else
                {
                    for (int p = start; p >= end; p--) list.Add(p - 1);
                }
                groups.Add(($"{start}-{end}", list));
            }
            else
            {
                if (!int.TryParse(rawToken, out int single))
                    throw new FormatException($"Số trang không hợp lệ: '{rawToken}'.");
                if (single < 1 || single > totalPages)
                    throw new ArgumentOutOfRangeException(nameof(spec), $"Trang {single} vượt quá tổng số trang ({totalPages}).");
                groups.Add(($"{single}", [single - 1]));
            }
        }
        return groups;
    }

    // ---------- Tool 6: PdfOrganize Save ----------

    public static OfficeResultRow SaveOrganizedPdf(
        string sourcePdfPath,
        IReadOnlyList<OrganizedPageSpec> pageSpecs,
        string outputDir,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        if (pageSpecs.Count == 0)
            throw new InvalidOperationException("Tài liệu phải có ít nhất 1 trang.");

        var fullIn = Path.GetFullPath(sourcePdfPath);
        var inBytes = new FileInfo(fullIn).Length;
        var destPath = OfficeOutputPaths.GetUniquePath(
            outputDir,
            Path.GetFileNameWithoutExtension(fullIn) + "_organized",
            ".pdf",
            forbiddenPaths);

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
        {
            using var srcDoc = PdfReader.Open(fullIn, PdfDocumentOpenMode.Import);
            using var dstDoc = new PdfDocument();
            dstDoc.Info.Creator = "MyIsland Office";

            foreach (var spec in pageSpecs)
            {
                ct.ThrowIfCancellationRequested();
                if (spec.SourcePageIndexZeroBased < 0 || spec.SourcePageIndexZeroBased >= srcDoc.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(pageSpecs));

                var added = dstDoc.AddPage(srcDoc.Pages[spec.SourcePageIndexZeroBased]);
                int rot = ((added.Rotate + spec.RotationDeltaDegrees) % 360 + 360) % 360;
                added.Rotate = rot;
            }
            dstDoc.Save(tmpPdf);
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            inBytes,
            outBytes,
            Succeeded: true,
            DetailText: $"{pageSpecs.Count} trang · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    // ---------- Tool 7: PdfAnnotate Save ----------

    public static OfficeResultRow SaveAnnotatedPdf(
        string sourcePdfPath,
        IReadOnlyDictionary<int, IReadOnlyList<PdfAnnotationItem>> annotationsByPage,
        string outputDir,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        PdfFontResolver.EnsureInstalled();
        var fullIn = Path.GetFullPath(sourcePdfPath);
        var inBytes = new FileInfo(fullIn).Length;
        var destPath = OfficeOutputPaths.GetUniquePath(
            outputDir,
            Path.GetFileNameWithoutExtension(fullIn) + "_annotated",
            ".pdf",
            forbiddenPaths);

        int totalMarks = annotationsByPage.Values.Sum(l => l.Count);

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
        {
            using var doc = PdfReader.Open(fullIn, PdfDocumentOpenMode.Modify);
            doc.Info.Creator = "MyIsland Office";

            foreach (var (pageIndex, items) in annotationsByPage)
            {
                ct.ThrowIfCancellationRequested();
                if (items.Count == 0 || pageIndex < 0 || pageIndex >= doc.PageCount) continue;

                var page = doc.Pages[pageIndex];
                using var gfx = XGraphics.FromPdfPage(page);

                // Visual page dimensions match Windows.Data.Pdf output (accounts for page.Rotate)
                int rot = ((page.Rotate % 360) + 360) % 360;
                double rawW = page.Width.Point;
                double rawH = page.Height.Point;
                double visW = rot is 90 or 270 ? rawH : rawW;
                double visH = rot is 90 or 270 ? rawW : rawH;

                var state = gfx.Save();
                if (rot == 90)
                {
                    gfx.TranslateTransform(rawW, 0);
                    gfx.RotateTransform(90);
                }
                else if (rot == 180)
                {
                    gfx.TranslateTransform(rawW, rawH);
                    gfx.RotateTransform(180);
                }
                else if (rot == 270)
                {
                    gfx.TranslateTransform(0, rawH);
                    gfx.RotateTransform(270);
                }

                foreach (var item in items)
                    DrawAnnotation(gfx, item, visW, visH);

                gfx.Restore(state);
            }

            doc.Save(tmpPdf);
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            inBytes,
            outBytes,
            Succeeded: true,
            DetailText: $"{totalMarks} chú thích · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    static void DrawAnnotation(XGraphics gfx, PdfAnnotationItem item, double pageW, double pageH)
    {
        var color = ParseHexColor(item.HexColor);
        double scaleRef = pageW / 600.0; // proportional thickness scaling relative to ~600pt page
        double strokeW = Math.Max(0.8, item.Thickness * scaleRef);

        switch (item.Kind)
        {
            case PdfAnnotationKind.Freehand when item.Points.Count >= 2:
            {
                var pen = new XPen(color, strokeW) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };
                var pts = item.Points.Select(p => new XPoint(p.X * pageW, p.Y * pageH)).ToArray();
                gfx.DrawLines(pen, pts);
                break;
            }
            case PdfAnnotationKind.Highlighter when item.Points.Count >= 2:
            {
                var hiColor = XColor.FromArgb(95, color.R, color.G, color.B);
                var pen = new XPen(hiColor, Math.Max(8, strokeW * 3.2)) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };
                var pts = item.Points.Select(p => new XPoint(p.X * pageW, p.Y * pageH)).ToArray();
                gfx.DrawLines(pen, pts);
                break;
            }
            case PdfAnnotationKind.Rectangle when item.Points.Count >= 2:
            {
                var p1 = item.Points[0];
                var p2 = item.Points[^1];
                double x = Math.Min(p1.X, p2.X) * pageW;
                double y = Math.Min(p1.Y, p2.Y) * pageH;
                double w = Math.Abs(p2.X - p1.X) * pageW;
                double h = Math.Abs(p2.Y - p1.Y) * pageH;
                var pen = new XPen(color, strokeW) { LineJoin = XLineJoin.Round };
                gfx.DrawRectangle(pen, x, y, Math.Max(1, w), Math.Max(1, h));
                break;
            }
            case PdfAnnotationKind.Arrow when item.Points.Count >= 2:
            {
                var a = new XPoint(item.Points[0].X * pageW, item.Points[0].Y * pageH);
                var b = new XPoint(item.Points[^1].X * pageW, item.Points[^1].Y * pageH);
                var pen = new XPen(color, strokeW) { LineCap = XLineCap.Round };
                gfx.DrawLine(pen, a, b);

                double dx = b.X - a.X;
                double dy = b.Y - a.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 4)
                {
                    double headLen = Math.Max(8, strokeW * 3.8);
                    double angle = Math.Atan2(dy, dx);
                    double a1 = angle - Math.PI / 6.5;
                    double a2 = angle + Math.PI / 6.5;
                    var p1 = new XPoint(b.X - headLen * Math.Cos(a1), b.Y - headLen * Math.Sin(a1));
                    var p2 = new XPoint(b.X - headLen * Math.Cos(a2), b.Y - headLen * Math.Sin(a2));
                    gfx.DrawPolygon(new XSolidBrush(color), [b, p1, p2], XFillMode.Winding);
                }
                break;
            }
            case PdfAnnotationKind.Text when item.Points.Count >= 1 && !string.IsNullOrWhiteSpace(item.Text):
            {
                var pt = item.Points[0];
                var fontSize = Math.Max(8, item.FontSize * scaleRef);
                var font = new XFont("Segoe UI", fontSize, XFontStyleEx.Bold);
                var brush = new XSolidBrush(color);
                double x = pt.X * pageW;
                double y = pt.Y * pageH + fontSize;
                foreach (var line in item.Text.Split(["\r\n", "\n"], StringSplitOptions.None))
                {
                    gfx.DrawString(line, font, brush, new XPoint(x, y));
                    y += fontSize * 1.3;
                }
                break;
            }
        }
    }

    static XColor ParseHexColor(string hex)
    {
        try
        {
            var s = hex.Trim().TrimStart('#');
            if (s.Length == 6)
            {
                return XColor.FromArgb(
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16));
            }
            if (s.Length == 8)
            {
                return XColor.FromArgb(
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16),
                    Convert.ToByte(s[6..8], 16));
            }
        }
        catch { }
        return XColor.FromArgb(229, 57, 53);
    }

    // ---------- Tool 8: PdfMerge ----------

    public static OfficeResultRow MergePdfs(
        IReadOnlyList<PdfMergeInput> inputs,
        string outputDir,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null)
    {
        if (inputs.Count == 0)
            throw new ArgumentException("Chưa có tệp PDF nào để gộp.");

        var baseName = Path.GetFileNameWithoutExtension(inputs[0].FilePath) + "_merged";
        var destPath = OfficeOutputPaths.GetUniquePath(outputDir, baseName, ".pdf", forbiddenPaths);
        long totalIn = 0;
        int totalPages = 0;

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
        {
            using var dstDoc = new PdfDocument();
            dstDoc.Info.Creator = "MyIsland Office";

            for (int i = 0; i < inputs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = inputs[i];
                var full = Path.GetFullPath(item.FilePath);
                totalIn += new FileInfo(full).Length;
                onProgress?.Invoke(i + 1, inputs.Count, Path.GetFileName(full));

                using var srcDoc = PdfReader.Open(full, PdfDocumentOpenMode.Import);
                var indices = string.IsNullOrWhiteSpace(item.PageRange)
                    ? Enumerable.Range(0, srcDoc.PageCount).ToList()
                    : ParsePageRangeList(item.PageRange, srcDoc.PageCount);

                foreach (var idx in indices)
                {
                    ct.ThrowIfCancellationRequested();
                    dstDoc.AddPage(srcDoc.Pages[idx]);
                    totalPages++;
                }
            }

            if (totalPages == 0)
                throw new InvalidOperationException("Không có trang nào được chọn để gộp.");

            dstDoc.Save(tmpPdf);
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            totalIn,
            outBytes,
            Succeeded: true,
            DetailText: $"{inputs.Count} tệp · {totalPages} trang · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    // ---------- Tool 9: PdfSplit ----------

    public static OfficeResultRow SplitPdf(
        string sourcePdfPath,
        string outputDir,
        PdfSplitOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        var fullIn = Path.GetFullPath(sourcePdfPath);
        var inBytes = new FileInfo(fullIn).Length;
        var stem = Path.GetFileNameWithoutExtension(fullIn);

        using var srcDoc = PdfReader.Open(fullIn, PdfDocumentOpenMode.Import);
        int total = srcDoc.PageCount;
        var chunks = new List<(string Suffix, List<int> PageIndices)>();

        switch (options.Mode)
        {
            case PdfSplitMode.SinglePages:
                for (int i = 0; i < total; i++)
                    chunks.Add(($"p{i + 1}", [i]));
                break;

            case PdfSplitMode.EveryNPages:
                int n = Math.Max(1, options.EveryNPages);
                int part = 1;
                for (int start = 0; start < total; start += n)
                {
                    var list = Enumerable.Range(start, Math.Min(n, total - start)).ToList();
                    chunks.Add(($"part{part++}", list));
                }
                break;

            case PdfSplitMode.CustomRanges:
                var groups = SplitRangeGroups(options.CustomRanges, total);
                if (groups.Count == 0)
                    throw new InvalidOperationException("Khoảng trang tách trống.");
                if (options.CombineCustomRangesIntoSingleFile)
                {
                    chunks.Add(("extracted", groups.SelectMany(g => g.Indices).ToList()));
                }
                else
                {
                    foreach (var g in groups)
                        chunks.Add(($"p{g.Label}", g.Indices));
                }
                break;
        }

        var outputPaths = new List<string>(chunks.Count);
        long totalOut = 0;

        foreach (var (suffix, indices) in chunks)
        {
            ct.ThrowIfCancellationRequested();
            if (indices.Count == 0) continue;

            var destPath = OfficeOutputPaths.GetUniquePath(outputDir, $"{stem}_{suffix}", ".pdf", forbiddenPaths);
            OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
            {
                using var outDoc = new PdfDocument();
                outDoc.Info.Creator = "MyIsland Office";
                foreach (var idx in indices)
                    outDoc.AddPage(srcDoc.Pages[idx]);
                outDoc.Save(tmpPdf);
            });
            outputPaths.Add(destPath);
            totalOut += new FileInfo(destPath).Length;
        }

        if (outputPaths.Count == 0)
            throw new InvalidOperationException("Không tạo được tệp tách nào.");

        return new OfficeResultRow(
            outputPaths.Count == 1 ? Path.GetFileName(outputPaths[0]) : $"{stem} ({outputPaths.Count} tệp)",
            outputPaths[0],
            outputPaths,
            inBytes,
            totalOut,
            Succeeded: true,
            DetailText: $"{outputPaths.Count} tệp · {OfficeOutputPaths.FormatBytes(totalOut)}");
    }

    // ---------- Tool 10: PdfCompress ----------

    public static OfficeResultRow CompressPdf(
        string sourcePdfPath,
        string outputDir,
        PdfCompressOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        var fullIn = Path.GetFullPath(sourcePdfPath);
        var inBytes = new FileInfo(fullIn).Length;
        var destPath = OfficeOutputPaths.GetUniquePath(
            outputDir,
            Path.GetFileNameWithoutExtension(fullIn) + "_compressed",
            ".pdf",
            forbiddenPaths);

        var (maxDim, jpegQuality) = options.Level switch
        {
            PdfCompressionLevel.Light => (2200, 82),
            PdfCompressionLevel.Balanced => (1500, 65),
            PdfCompressionLevel.Strong => (1000, 48),
            _ => (1500, 65),
        };

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpPdf =>
        {
            using var doc = PdfReader.Open(fullIn, PdfDocumentOpenMode.Modify);
            doc.Options.NoCompression = false;
            doc.Options.CompressContentStreams = true;
            doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
            doc.Options.UseFlateDecoderForJpegImages = PdfUseFlateDecoderForJpegImages.Automatic;

            var visited = new HashSet<PdfObjectID>();
            foreach (var page in doc.Pages)
            {
                ct.ThrowIfCancellationRequested();
                CompressPageXObjects(page, visited, maxDim, jpegQuality, ct);
            }

            doc.Save(tmpPdf);
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            inBytes,
            outBytes,
            Succeeded: true,
            DetailText: OfficeOutputPaths.FormatSavedDelta(inBytes, outBytes));
    }

    static void CompressPageXObjects(
        PdfPage page,
        HashSet<PdfObjectID> visited,
        int maxDim,
        int jpegQuality,
        CancellationToken ct)
    {
        var resources = page.Elements.GetDictionary("/Resources");
        var xObjects = resources?.Elements.GetDictionary("/XObject");
        if (xObjects is null) return;

        foreach (var key in xObjects.Elements.Keys.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var item = xObjects.Elements[key];
            if (item is PdfReference reference)
            {
                if (!visited.Add(reference.ObjectID)) continue;
                item = reference.Value;
            }
            if (item is not PdfDictionary dict) continue;
            var subtype = dict.Elements.GetName("/Subtype");
            if (subtype != "/Image" || dict.Stream is null) continue;

            TryRecompressImageStream(dict, maxDim, jpegQuality);
        }
    }

    static void TryRecompressImageStream(PdfDictionary dict, int maxDim, int jpegQuality)
    {
        try
        {
            if (dict.Elements.ContainsKey("/SMask") || dict.Elements.ContainsKey("/Mask"))
                return; // Keep alpha/stencil masked images intact

            var filter = dict.Elements.GetName("/Filter");
            var stream = dict.Stream;
            if (stream?.Value is null || stream.Value.Length < 4096) return;

            if (filter == "/DCTDecode")
            {
                using var sk = SKBitmap.Decode(stream.Value);
                if (sk is null) return;
                using var resized = ImageToolsEngine.ResizeIfNeeded(sk, maxDim, maxDim);
                var reencoded = ImageToolsEngine.EncodeBitmap(resized, SKEncodedImageFormat.Jpeg, jpegQuality, flattenWhite: true);
                if (reencoded.Length < stream.Value.Length * 0.92)
                {
                    stream.Value = reencoded;
                    dict.Elements["/Width"] = new PdfInteger(resized.Width);
                    dict.Elements["/Height"] = new PdfInteger(resized.Height);
                    dict.Elements["/Length"] = new PdfInteger(reencoded.Length);
                }
            }
            else if ((filter == "/FlateDecode" || string.IsNullOrEmpty(filter))
                     && dict.Elements.GetName("/ColorSpace") == "/DeviceRGB"
                     && dict.Elements.GetInteger("/BitsPerComponent") == 8
                     && !dict.Elements.ContainsKey("/DecodeParms"))
            {
                int w = dict.Elements.GetInteger("/Width");
                int h = dict.Elements.GetInteger("/Height");
                if (w <= 0 || h <= 0) return;

                byte[] rawRgb = string.IsNullOrEmpty(filter)
                    ? stream.Value
                    : (stream.TryUncompress() ? stream.UnfilteredValue : []);
                if (rawRgb.Length != w * h * 3) return;

                using var sk = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var span = sk.GetPixelSpan();
                for (int i = 0, p = 0; i < rawRgb.Length; i += 3, p += 4)
                {
                    span[p] = rawRgb[i + 2];     // B
                    span[p + 1] = rawRgb[i + 1]; // G
                    span[p + 2] = rawRgb[i];     // R
                    span[p + 3] = 255;
                }

                using var resized = ImageToolsEngine.ResizeIfNeeded(sk, maxDim, maxDim);
                var jpeg = ImageToolsEngine.EncodeBitmap(resized, SKEncodedImageFormat.Jpeg, jpegQuality, flattenWhite: true);
                if (jpeg.Length < stream.Value.Length * 0.85)
                {
                    stream.Value = jpeg;
                    dict.Elements["/Filter"] = new PdfName("/DCTDecode");
                    dict.Elements["/Width"] = new PdfInteger(resized.Width);
                    dict.Elements["/Height"] = new PdfInteger(resized.Height);
                    dict.Elements["/Length"] = new PdfInteger(jpeg.Length);
                }
            }
        }
        catch
        {
            // Keep original stream intact if any unusual PDF image encoding is encountered
        }
    }
}
