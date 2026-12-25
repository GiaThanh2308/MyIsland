using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyIsland.Core;

namespace MyIsland.Theme;

/// <summary>
/// Manages custom Glass background images: safely copies files into %LocalAppData%\MyIsland\backgrounds\,
/// removes replaced files, and pre-bakes blurred BitmapSources on a background thread (always frozen).
/// </summary>
public static class BackgroundBlur
{
    public static string BackgroundsDir => Directory.CreateDirectory(Path.Combine(Paths.DataDir, "backgrounds")).FullName;

    /// <summary>Copies <paramref name="sourceFile"/> into the app's backgrounds folder and deletes any previous managed file.</summary>
    public static string ImportImage(string sourceFile, string? previousManagedPath = null)
    {
        var ext = Path.GetExtension(sourceFile).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" or ".mp4")) ext = ".png";
        var dest = Path.Combine(BackgroundsDir, $"bg-{Guid.NewGuid():N}{ext}");
        File.Copy(sourceFile, dest, overwrite: true);
        DeleteManagedFile(previousManagedPath);
        return dest;
    }

    public static void DeleteManagedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetFullPath(BackgroundsDir);
            if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                File.Delete(full);
        }
        catch { }
    }

    /// <summary>Loads and pre-bakes a frozen, blurred BitmapSource on a background thread.</summary>
    public static Task<BitmapSource?> BakeAsync(string path, int blurRadius, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Task.FromResult<BitmapSource?>(null);

        blurRadius = Math.Clamp(blurRadius, 0, 24);
        return Task.Run(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                int targetWidth = blurRadius == 0 ? 1728 : (blurRadius >= 8 ? 720 : 1080);
                int naturalWidth = 0;
                using (var probe = File.OpenRead(path))
                {
                    var decoder = BitmapDecoder.Create(probe, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0) naturalWidth = decoder.Frames[0].PixelWidth;
                }

                var bmp = new BitmapImage();
                using (var stream = File.OpenRead(path))
                {
                    bmp.BeginInit();
                    bmp.StreamSource = stream;
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    if (naturalWidth == 0 || naturalWidth > targetWidth)
                        bmp.DecodePixelWidth = targetWidth;
                    bmp.EndInit();
                }
                bmp.Freeze();

                if (blurRadius == 0) return (BitmapSource)bmp;

                var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                int w = conv.PixelWidth, h = conv.PixelHeight;
                if (w < 2 || h < 2) return (BitmapSource)conv;

                int stride = w * 4;
                var src = new byte[stride * h];
                var tmp = new byte[stride * h];
                conv.CopyPixels(src, stride, 0);

                // Scale radius relative to decoded width (540px vs 960px) and apply 3-pass separable box blur (Gaussian approximation).
                int r = Math.Max(1, blurRadius >= 8 ? blurRadius : blurRadius * 2);
                for (int pass = 0; pass < 3; pass++)
                {
                    ct.ThrowIfCancellationRequested();
                    BoxBlurH(src, tmp, w, h, r);
                    BoxBlurV(tmp, src, w, h, r);
                }

                var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, src, stride);
                result.Freeze();
                return result;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) { Log.Warn("Background blur failed", ex); return null; }
        }, ct);
    }

    static void BoxBlurH(byte[] src, byte[] dst, int w, int h, int r)
    {
        double inv = 1.0 / (r + r + 1);
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            int bSum = 0, gSum = 0, rSum = 0, aSum = 0;
            int first = row;
            int last = row + (w - 1) * 4;

            bSum += src[first] * (r + 1);
            gSum += src[first + 1] * (r + 1);
            rSum += src[first + 2] * (r + 1);
            aSum += src[first + 3] * (r + 1);

            for (int j = 1; j <= r; j++)
            {
                int idx = row + Math.Min(j, w - 1) * 4;
                bSum += src[idx]; gSum += src[idx + 1]; rSum += src[idx + 2]; aSum += src[idx + 3];
            }

            for (int x = 0; x < w; x++)
            {
                int outIdx = row + x * 4;
                dst[outIdx] = (byte)(bSum * inv);
                dst[outIdx + 1] = (byte)(gSum * inv);
                dst[outIdx + 2] = (byte)(rSum * inv);
                dst[outIdx + 3] = (byte)(aSum * inv);

                int addIdx = row + Math.Min(x + r + 1, w - 1) * 4;
                int subIdx = row + Math.Max(x - r, 0) * 4;
                bSum += src[addIdx] - src[subIdx];
                gSum += src[addIdx + 1] - src[subIdx + 1];
                rSum += src[addIdx + 2] - src[subIdx + 2];
                aSum += src[addIdx + 3] - src[subIdx + 3];
            }
        }
    }

    static void BoxBlurV(byte[] src, byte[] dst, int w, int h, int r)
    {
        int stride = w * 4;
        double inv = 1.0 / (r + r + 1);
        for (int x = 0; x < w; x++)
        {
            int col = x * 4;
            int bSum = 0, gSum = 0, rSum = 0, aSum = 0;

            bSum += src[col] * (r + 1);
            gSum += src[col + 1] * (r + 1);
            rSum += src[col + 2] * (r + 1);
            aSum += src[col + 3] * (r + 1);

            for (int j = 1; j <= r; j++)
            {
                int idx = Math.Min(j, h - 1) * stride + col;
                bSum += src[idx]; gSum += src[idx + 1]; rSum += src[idx + 2]; aSum += src[idx + 3];
            }

            for (int y = 0; y < h; y++)
            {
                int outIdx = y * stride + col;
                dst[outIdx] = (byte)(bSum * inv);
                dst[outIdx + 1] = (byte)(gSum * inv);
                dst[outIdx + 2] = (byte)(rSum * inv);
                dst[outIdx + 3] = (byte)(aSum * inv);

                int addIdx = Math.Min(y + r + 1, h - 1) * stride + col;
                int subIdx = Math.Max(y - r, 0) * stride + col;
                bSum += src[addIdx] - src[subIdx];
                gSum += src[addIdx + 1] - src[subIdx + 1];
                rSum += src[addIdx + 2] - src[subIdx + 2];
                aSum += src[addIdx + 3] - src[subIdx + 3];
            }
        }
    }
}
