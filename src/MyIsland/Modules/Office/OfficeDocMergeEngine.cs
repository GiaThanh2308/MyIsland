using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;

namespace MyIsland.Modules.Office;

public sealed record WordMergeOptions(bool InsertPageBreakBetweenDocs = true);

public sealed record ExcelMergeOptions(
    ExcelMergeMode Mode = ExcelMergeMode.SeparateSheets,
    bool KeepFirstHeaderOnly = true);

/// <summary>
/// Group D (Tools 13–14):
/// 13. WordMerge (.docx -> merged .docx preserving paragraphs, tables, styles, hyperlinks, and embedded images)
/// 14. ExcelMerge (.xlsx -> merged .xlsx in SeparateSheets or AppendRowsSingleSheet mode)
/// </summary>
public static class OfficeDocMergeEngine
{
    // ---------- Tool 13: WordMerge ----------

    public static OfficeResultRow MergeWordDocuments(
        IReadOnlyList<string> docxPaths,
        string outputDir,
        WordMergeOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null)
    {
        if (docxPaths.Count == 0)
            throw new ArgumentException("Chưa có tệp Word (.docx) nào để gộp.");

        var baseName = Path.GetFileNameWithoutExtension(docxPaths[0]) + "_merged";
        var destPath = OfficeOutputPaths.GetUniquePath(outputDir, baseName, ".docx", forbiddenPaths);
        long totalIn = docxPaths.Sum(p => new FileInfo(Path.GetFullPath(p)).Length);

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpDocx =>
        {
            // Clone first document atomically as the base so theme/styles/margins stay intact
            File.Copy(Path.GetFullPath(docxPaths[0]), tmpDocx, overwrite: true);
            onProgress?.Invoke(1, docxPaths.Count, Path.GetFileName(docxPaths[0]));

            if (docxPaths.Count == 1) return;

            using var targetDoc = WordprocessingDocument.Open(tmpDocx, isEditable: true);
            var targetMain = targetDoc.MainDocumentPart ?? targetDoc.AddMainDocumentPart();
            targetMain.Document ??= new Document(new Body());
            var targetBody = targetMain.Document.Body ?? targetMain.Document.AppendChild(new Body());

            // Keep target SectionProperties at the very end of Body
            var sectPr = targetBody.Elements<SectionProperties>().LastOrDefault();
            sectPr?.Remove();

            for (int i = 1; i < docxPaths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var srcPath = Path.GetFullPath(docxPaths[i]);
                onProgress?.Invoke(i + 1, docxPaths.Count, Path.GetFileName(srcPath));

                if (options.InsertPageBreakBetweenDocs)
                    targetBody.AppendChild(new Paragraph(new Run(new Break { Type = BreakValues.Page })));

                using var srcDoc = WordprocessingDocument.Open(srcPath, isEditable: false);
                var srcMain = srcDoc.MainDocumentPart;
                var srcBody = srcMain?.Document?.Body;
                if (srcMain is null || srcBody is null) continue;

                // Map relationship IDs for embedded images and external hyperlinks
                var relMap = CopySupportingRelationships(srcMain, targetMain);

                foreach (var child in srcBody.ChildElements)
                {
                    if (child is SectionProperties) continue;
                    var cloned = (OpenXmlElement)child.CloneNode(deep: true);
                    RemapRelationshipIds(cloned, relMap);
                    targetBody.AppendChild(cloned);
                }
            }

            if (sectPr is not null)
                targetBody.AppendChild(sectPr);

            targetMain.Document.Save();
        });

        var outBytes = new FileInfo(destPath).Length;
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            totalIn,
            outBytes,
            Succeeded: true,
            DetailText: $"{docxPaths.Count} tệp Word · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    static Dictionary<string, string> CopySupportingRelationships(MainDocumentPart srcMain, MainDocumentPart targetMain)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var imgPart in srcMain.ImageParts)
        {
            var oldId = srcMain.GetIdOfPart(imgPart);
            var newPart = targetMain.AddImagePart(imgPart.ContentType);
            using (var s = imgPart.GetStream())
                newPart.FeedData(s);
            map[oldId] = targetMain.GetIdOfPart(newPart);
        }

        foreach (var link in srcMain.HyperlinkRelationships)
        {
            var added = targetMain.AddHyperlinkRelationship(link.Uri, link.IsExternal);
            map[link.Id] = added.Id;
        }

        return map;
    }

    static void RemapRelationshipIds(OpenXmlElement root, Dictionary<string, string> relMap)
    {
        if (relMap.Count == 0) return;

        foreach (var blip in root.Descendants<A.Blip>())
        {
            if (blip.Embed?.Value is { } oldEmbed && relMap.TryGetValue(oldEmbed, out var newEmbed))
                blip.Embed.Value = newEmbed;
        }
        foreach (var hl in root.Descendants<Hyperlink>())
        {
            if (hl.Id?.Value is { } oldId && relMap.TryGetValue(oldId, out var newId))
                hl.Id.Value = newId;
        }
    }

    // ---------- Tool 14: ExcelMerge ----------

    public static OfficeResultRow MergeExcelWorkbooks(
        IReadOnlyList<string> xlsxPaths,
        string outputDir,
        ExcelMergeOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default,
        Action<int, int, string>? onProgress = null)
    {
        if (xlsxPaths.Count == 0)
            throw new ArgumentException("Chưa có tệp Excel (.xlsx) nào để gộp.");

        var baseName = Path.GetFileNameWithoutExtension(xlsxPaths[0]) + "_merged";
        var destPath = OfficeOutputPaths.GetUniquePath(outputDir, baseName, ".xlsx", forbiddenPaths);
        long totalIn = xlsxPaths.Sum(p => new FileInfo(Path.GetFullPath(p)).Length);
        int summaryCount = 0;

        OfficeOutputPaths.WriteViaTempFile(destPath, tmpXlsx =>
        {
            using var dstWb = new XLWorkbook();

            if (options.Mode == ExcelMergeMode.SeparateSheets)
            {
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < xlsxPaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var srcPath = Path.GetFullPath(xlsxPaths[i]);
                    onProgress?.Invoke(i + 1, xlsxPaths.Count, Path.GetFileName(srcPath));

                    using var srcWb = new XLWorkbook(srcPath);
                    foreach (var ws in srcWb.Worksheets)
                    {
                        ct.ThrowIfCancellationRequested();
                        var sheetName = MakeUniqueSheetName(ws.Name, usedNames);
                        ws.CopyTo(dstWb, sheetName);
                        usedNames.Add(sheetName);
                        summaryCount++;
                    }
                }
            }
            else
            {
                var dstWs = dstWb.AddWorksheet("Merged");
                int dstRow = 1;
                bool headerWritten = false;

                for (int i = 0; i < xlsxPaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var srcPath = Path.GetFullPath(xlsxPaths[i]);
                    onProgress?.Invoke(i + 1, xlsxPaths.Count, Path.GetFileName(srcPath));

                    using var srcWb = new XLWorkbook(srcPath);
                    foreach (var ws in srcWb.Worksheets)
                    {
                        var range = ws.RangeUsed();
                        if (range is null) continue;

                        int firstRow = range.FirstRow().RowNumber();
                        int lastRow = range.LastRow().RowNumber();
                        int firstCol = range.FirstColumn().ColumnNumber();
                        int lastCol = range.LastColumn().ColumnNumber();

                        int startRow = (options.KeepFirstHeaderOnly && headerWritten) ? firstRow + 1 : firstRow;
                        if (startRow > lastRow) continue;

                        for (int r = startRow; r <= lastRow; r++)
                        {
                            ct.ThrowIfCancellationRequested();
                            int dstCol = 1;
                            for (int c = firstCol; c <= lastCol; c++)
                            {
                                var srcCell = ws.Cell(r, c);
                                var dstCell = dstWs.Cell(dstRow, dstCol++);
                                dstCell.Value = srcCell.Value;
                                if (!headerWritten && r == firstRow)
                                    dstCell.Style.Font.Bold = true;
                            }
                            dstRow++;
                            summaryCount++;
                        }
                        headerWritten = true;
                    }
                }

                dstWs.Columns().AdjustToContents(1, 40);
            }

            if (dstWb.Worksheets.Count == 0)
                dstWb.AddWorksheet("Sheet1");

            dstWb.SaveAs(tmpXlsx);
        });

        var outBytes = new FileInfo(destPath).Length;
        var unitLabel = options.Mode == ExcelMergeMode.SeparateSheets
            ? $"{summaryCount} sheet"
            : $"{summaryCount} dòng";
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            totalIn,
            outBytes,
            Succeeded: true,
            DetailText: $"{xlsxPaths.Count} tệp · {unitLabel} · {OfficeOutputPaths.FormatBytes(outBytes)}");
    }

    internal static string MakeUniqueSheetName(string rawName, ISet<string> existingNames)
    {
        // Excel sheet name rules: max 31 chars, cannot contain \ / ? * [ ] :
        char[] invalid = ['\\', '/', '?', '*', '[', ']', ':'];
        var clean = new string((rawName ?? "Sheet").Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('\'');
        if (string.IsNullOrWhiteSpace(clean)) clean = "Sheet";
        if (clean.Length > 31) clean = clean[..31];

        if (!existingNames.Contains(clean)) return clean;

        for (int i = 2; ; i++)
        {
            var suffix = $" ({i})";
            var maxBaseLen = Math.Max(1, 31 - suffix.Length);
            var prefix = clean.Length > maxBaseLen ? clean[..maxBaseLen] : clean;
            var candidate = prefix + suffix;
            if (!existingNames.Contains(candidate)) return candidate;
        }
    }
}
