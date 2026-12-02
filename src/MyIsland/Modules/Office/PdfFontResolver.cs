using System.Collections.Concurrent;
using PdfSharp.Fonts;

namespace MyIsland.Modules.Office;

/// <summary>
/// Thread-safe <see cref="IFontResolver"/> loading standard Windows TrueType fonts (Segoe UI, Arial, Times New Roman, Consolas)
/// so PDFsharp embeds Unicode glyphs cleanly with full Vietnamese UTF-8 support without GDI/WPF font dependencies.
/// </summary>
public sealed class PdfFontResolver : IFontResolver
{
    static readonly object InstallLock = new();
    static bool _installed;

    readonly ConcurrentDictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);
    readonly string _fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

    public static void EnsureInstalled()
    {
        if (_installed) return;
        lock (InstallLock)
        {
            if (_installed) return;
            GlobalFontSettings.FontResolver ??= new PdfFontResolver();
            _installed = true;
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        var key = (familyName ?? "").Trim().ToLowerInvariant();
        var baseName = key switch
        {
            "consolas" or "courier new" or "monospace" => "consola",
            "times new roman" or "serif" => "times",
            "arial" => "arial",
            _ => "segoeui",
        };

        var suffix = (isBold, isItalic) switch
        {
            (true, true) => "bi",
            (true, false) => "b",
            (false, true) => "i",
            _ => "",
        };

        var fileName = (baseName, suffix) switch
        {
            ("segoeui", "") => "segoeui.ttf",
            ("segoeui", "b") => "segoeuib.ttf",
            ("segoeui", "i") => "segoeuii.ttf",
            ("segoeui", "bi") => "segoeuiz.ttf",
            ("arial", "") => "arial.ttf",
            ("arial", "b") => "arialbd.ttf",
            ("arial", "i") => "ariali.ttf",
            ("arial", "bi") => "arialbi.ttf",
            ("times", "") => "times.ttf",
            ("times", "b") => "timesbd.ttf",
            ("times", "i") => "timesi.ttf",
            ("times", "bi") => "timesbi.ttf",
            ("consola", "") => "consola.ttf",
            ("consola", "b") => "consolab.ttf",
            ("consola", "i") => "consolai.ttf",
            ("consola", "bi") => "consolaz.ttf",
            _ => "segoeui.ttf",
        };

        if (!File.Exists(Path.Combine(_fontsDir, fileName)))
            fileName = File.Exists(Path.Combine(_fontsDir, "arial.ttf")) ? "arial.ttf" : "segoeui.ttf";

        return new FontResolverInfo(fileName);
    }

    public byte[]? GetFont(string faceName) =>
        _cache.GetOrAdd(faceName, name =>
        {
            var path = Path.Combine(_fontsDir, name);
            if (!File.Exists(path))
                path = Path.Combine(_fontsDir, "segoeui.ttf");
            if (!File.Exists(path))
                path = Path.Combine(_fontsDir, "arial.ttf");
            return File.ReadAllBytes(path);
        });
}
