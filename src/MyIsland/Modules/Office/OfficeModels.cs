using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Theme;

namespace MyIsland.Modules.Office;

public enum OfficeGroup
{
    All,
    Convert,
    Pdf,
    Image,
    WordExcel,
}

public enum OfficeToolId
{
    ToPdf,
    ImagesToPdf,
    PdfToImages,
    PdfToWord,
    PdfViewer,
    PdfOrganize,
    PdfAnnotate,
    PdfMerge,
    PdfSplit,
    PdfCompress,
    ImageConvert,
    ImageCompress,
    WordMerge,
    ExcelMerge,
}

public enum OfficeOutputFolderMode
{
    DocumentsOffice,
    NextToSource,
}

public enum PdfCompressionLevel
{
    Light,
    Balanced,
    Strong,
}

public enum ImagePdfPageSize
{
    FitImage,
    A4Portrait,
    A4Landscape,
}

public enum PdfSplitMode
{
    CustomRanges,
    EveryNPages,
    SinglePages,
}

public enum ExcelMergeMode
{
    SeparateSheets,
    AppendRowsSingleSheet,
}

public enum ImageTargetFormat
{
    Png,
    Jpg,
    Webp,
    Bmp,
    Ico,
}

public sealed class OfficeSettings
{
    public OfficeOutputFolderMode OutputFolderMode { get; set; } = OfficeOutputFolderMode.DocumentsOffice;
    public string CustomOutputFolder { get; set; } = "";
    public int DefaultImageQuality { get; set; } = 82;
    public PdfCompressionLevel DefaultPdfCompression { get; set; } = PdfCompressionLevel.Balanced;
    public bool AutoOpenOutputFolder { get; set; }
}

public sealed record OfficeToolDescriptor(
    OfficeToolId Id,
    string Title,
    string Subtitle,
    OfficeGroup Group,
    string GroupLabel,
    string Glyph,
    bool IsWorkspace,
    bool SupportsMultipleFiles,
    string[] AcceptedExtensions,
    string FileDialogFilter)
{
    public string LocalizedTitle => MyIsland.Core.Loc.T($"office.tool.{Id}.title");
    public string LocalizedSubtitle => MyIsland.Core.Loc.T($"office.tool.{Id}.sub");
    public string LocalizedGroupLabel => Group switch
    {
        OfficeGroup.Convert => MyIsland.Core.Loc.T("office.filter.convert"),
        OfficeGroup.Pdf => MyIsland.Core.Loc.T("office.filter.pdf"),
        OfficeGroup.Image => MyIsland.Core.Loc.T("office.filter.image"),
        OfficeGroup.WordExcel => MyIsland.Core.Loc.T("office.filter.word_excel"),
        _ => MyIsland.Core.Loc.T("office.filter.all"),
    };
}

public static class OfficeToolRegistry
{
    public static readonly IReadOnlyList<OfficeToolDescriptor> All =
    [
        // Nhóm A - Chuyển đổi định dạng (4)
        new(
            OfficeToolId.ToPdf,
            "Sang PDF",
            "Chuyển .docx, .xlsx, .pptx, .txt, .md, .rtf sang PDF",
            OfficeGroup.Convert,
            "Chuyển đổi",
            "\uE8A5",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".docx", ".xlsx", ".pptx", ".txt", ".md", ".rtf"],
            "Tài liệu văn phòng|*.docx;*.xlsx;*.pptx;*.txt;*.md;*.rtf"),
        new(
            OfficeToolId.ImagesToPdf,
            "Ảnh sang PDF",
            "Gom nhiều ảnh thành 1 tệp PDF theo thứ tự",
            OfficeGroup.Convert,
            "Chuyển đổi",
            Glyphs.Photo,
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".gif", ".ico"],
            "Tệp ảnh|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff;*.gif;*.ico"),
        new(
            OfficeToolId.PdfToImages,
            "PDF sang Ảnh",
            "Xuất trang PDF ra PNG hoặc JPG ở 150/200/300 DPI",
            OfficeGroup.Convert,
            "Chuyển đổi",
            "\uEB9F",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".pdf"],
            "Tệp PDF|*.pdf"),
        new(
            OfficeToolId.PdfToWord,
            "PDF sang Word",
            "Trích xuất nội dung PDF sang .docx chuẩn UTF-8",
            OfficeGroup.Convert,
            "Chuyển đổi",
            "\uE8A1",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".pdf"],
            "Tệp PDF|*.pdf"),

        // Nhóm B - PDF tương tác (6)
        new(
            OfficeToolId.PdfViewer,
            "Xem tài liệu",
            "Đọc PDF mượt mà, thu phóng 50-300%, xoay trang",
            OfficeGroup.Pdf,
            "PDF",
            "\uE890",
            IsWorkspace: true,
            SupportsMultipleFiles: false,
            [".pdf"],
            "Tệp PDF|*.pdf"),
        new(
            OfficeToolId.PdfOrganize,
            "Sắp xếp trang",
            "Kéo đổi vị trí, xoay 90°, xóa hoặc nhân bản trang",
            OfficeGroup.Pdf,
            "PDF",
            "\uE8FD",
            IsWorkspace: true,
            SupportsMultipleFiles: false,
            [".pdf"],
            "Tệp PDF|*.pdf"),
        new(
            OfficeToolId.PdfAnnotate,
            "Tô vẽ lên PDF",
            "Bút vẽ, dạ quang, khung/mũi tên và chữ tiếng Việt",
            OfficeGroup.Pdf,
            "PDF",
            Glyphs.Edit,
            IsWorkspace: true,
            SupportsMultipleFiles: false,
            [".pdf"],
            "Tệp PDF|*.pdf"),
        new(
            OfficeToolId.PdfMerge,
            "Gộp PDF",
            "Ghép nhiều PDF theo thứ tự và khoảng trang tùy chọn",
            OfficeGroup.Pdf,
            "PDF",
            "\uE8F1",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".pdf"],
            "Tệp PDF|*.pdf"),
        new(
            OfficeToolId.PdfSplit,
            "Tách PDF",
            "Tách theo khoảng trang, mỗi N trang hoặc từng trang",
            OfficeGroup.Pdf,
            "PDF",
            "\uE8C6",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".pdf"],
            "Tệp PDF|*.pdf"),
        new(
            OfficeToolId.PdfCompress,
            "Nén PDF",
            "Giảm dung lượng PDF với 3 mức nén tối ưu",
            OfficeGroup.Pdf,
            "PDF",
            "\uE7B8",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".pdf"],
            "Tệp PDF|*.pdf"),

        // Nhóm C - Xử lý Ảnh (2)
        new(
            OfficeToolId.ImageConvert,
            "Đổi định dạng ảnh",
            "Chuyển hàng loạt PNG, JPG, WebP, BMP, ICO",
            OfficeGroup.Image,
            "Ảnh",
            "\uE8AB",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".gif", ".ico"],
            "Tệp ảnh|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff;*.gif;*.ico"),
        new(
            OfficeToolId.ImageCompress,
            "Nén ảnh",
            "Giảm dung lượng, giới hạn kích thước và tùy chọn EXIF",
            OfficeGroup.Image,
            "Ảnh",
            "\uE740",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff"],
            "Tệp ảnh|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff"),

        // Nhóm D - Word & Excel (2)
        new(
            OfficeToolId.WordMerge,
            "Gộp Word",
            "Ghép nhiều tệp .docx giữ định dạng, bảng và ảnh",
            OfficeGroup.WordExcel,
            "Word/Excel",
            "\uF0E3",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".docx"],
            "Tài liệu Word|*.docx"),
        new(
            OfficeToolId.ExcelMerge,
            "Gộp Excel",
            "Tách thành từng Sheet hoặc nối dòng chung 1 Sheet",
            OfficeGroup.WordExcel,
            "Word/Excel",
            "\uE9F9",
            IsWorkspace: false,
            SupportsMultipleFiles: true,
            [".xlsx"],
            "Bảng tính Excel|*.xlsx"),
    ];

    public static OfficeToolDescriptor Get(OfficeToolId id) => All.First(t => t.Id == id);
}

public sealed partial class OfficeQueueItem : ObservableObject
{
    public OfficeQueueItem(string path)
    {
        FullPath = Path.GetFullPath(path);
        FileName = Path.GetFileName(FullPath);
        Extension = Path.GetExtension(FullPath).ToLowerInvariant();
        try
        {
            SizeBytes = File.Exists(FullPath) ? new FileInfo(FullPath).Length : 0;
        }
        catch
        {
            SizeBytes = 0;
        }
        SizeText = OfficeOutputPaths.FormatBytes(SizeBytes);
    }

    public string FullPath { get; }
    public string FileName { get; }
    public string Extension { get; }
    public long SizeBytes { get; }
    public string SizeText { get; }

    [ObservableProperty] string _pageRange = "";
}

public sealed record OfficeResultRow(
    string DisplayName,
    string PrimaryOutputPath,
    IReadOnlyList<string> AllOutputPaths,
    long InputBytes,
    long OutputBytes,
    bool Succeeded,
    string DetailText,
    string? ErrorMessage = null);

public sealed record OfficeJobProgress(
    int CurrentIndex,
    int TotalCount,
    int Percent,
    string CurrentFileName,
    string StatusText);

public sealed partial class OfficeState : ObservableObject
{
    public ObservableCollection<OfficeQueueItem> Queue { get; } = [];
    public ObservableCollection<OfficeResultRow> Results { get; } = [];

    [ObservableProperty] OfficeToolId _activeTool = OfficeToolId.PdfMerge;
    [ObservableProperty] bool _isToolView;
    [ObservableProperty] bool _isRunning;
    [ObservableProperty] int _progressPercent;
    [ObservableProperty] string _progressSummary = "";
    [ObservableProperty] string _pillProgressText = "Office · 0%";
    [ObservableProperty] string _statusMessage = "";
    [ObservableProperty] bool _hasError;
    [ObservableProperty] bool _hasResults;

    // OfficeGlance state (5-second completion card)
    [ObservableProperty] bool _hasGlance;
    [ObservableProperty] string _glanceToolName = "";
    [ObservableProperty] string _glanceTitle = "";
    [ObservableProperty] string _glanceMeta = "";
    [ObservableProperty] string _glanceGlyph = "\uE8A5";
    [ObservableProperty] string _glancePrimaryFile = "";
    [ObservableProperty] string[] _glanceAllFiles = [];
    [ObservableProperty] GlancePriority _glancePriority = GlancePriority.Default;

    public bool HasQueue => Queue.Count > 0;
    public void NotifyQueueChanged() => OnPropertyChanged(nameof(HasQueue));
}
