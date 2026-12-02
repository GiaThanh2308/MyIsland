using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using Windows.UI;

namespace MyIsland.Modules.Office;

/// <summary>
/// Renders PDF pages natively using <see cref="Windows.Data.Pdf.PdfDocument"/> (zero C++ third-party binaries).
/// </summary>
public static class PdfRenderHelper
{
    public static async Task<int> GetPageCountAsync(string pdfPath, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(pdfPath, ct).ConfigureAwait(false);
        using var ms = new MemoryStream(bytes, writable: false);
        using var ras = ms.AsRandomAccessStream();
        var doc = await PdfDocument.LoadFromStreamAsync(ras).AsTask(ct).ConfigureAwait(false);
        return (int)doc.PageCount;
    }

    public static async Task<byte[]> RenderPageToPngBytesAsync(
        string pdfPath,
        int pageIndexZeroBased,
        int dpi = 150,
        int? maxWidthPx = null,
        CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(pdfPath, ct).ConfigureAwait(false);
        using var ms = new MemoryStream(bytes, writable: false);
        using var ras = ms.AsRandomAccessStream();
        var doc = await PdfDocument.LoadFromStreamAsync(ras).AsTask(ct).ConfigureAwait(false);
        return await RenderPageFromDocAsync(doc, pageIndexZeroBased, dpi, maxWidthPx, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> RenderPageFromDocAsync(
        PdfDocument doc,
        int pageIndexZeroBased,
        int dpi = 150,
        int? maxWidthPx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (pageIndexZeroBased < 0 || pageIndexZeroBased >= (int)doc.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndexZeroBased));

        using var page = doc.GetPage((uint)pageIndexZeroBased);
        // Windows.Data.Pdf page.Size is in DIPs (96 DPI = 1 inch).
        var scale = dpi / 96.0;
        var targetW = Math.Max(1u, (uint)Math.Round(page.Size.Width * scale));
        var targetH = Math.Max(1u, (uint)Math.Round(page.Size.Height * scale));
        if (maxWidthPx is > 0 && targetW > (uint)maxWidthPx.Value)
        {
            var ratio = maxWidthPx.Value / (double)targetW;
            targetW = (uint)maxWidthPx.Value;
            targetH = Math.Max(1u, (uint)Math.Round(targetH * ratio));
        }

        using var outRas = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = targetW,
            DestinationHeight = targetH,
            BackgroundColor = Color.FromArgb(255, 255, 255, 255),
        };
        await page.RenderToStreamAsync(outRas, options).AsTask(ct).ConfigureAwait(false);
        outRas.Seek(0);
        using var readStream = outRas.AsStreamForRead();
        using var result = new MemoryStream();
        await readStream.CopyToAsync(result, ct).ConfigureAwait(false);
        return result.ToArray();
    }

    public static BitmapSource DecodeFrozenBitmap(byte[] encodedBytes, int? decodePixelWidth = null)
    {
        using var ms = new MemoryStream(encodedBytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (decodePixelWidth is > 0) bmp.DecodePixelWidth = decodePixelWidth.Value;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
