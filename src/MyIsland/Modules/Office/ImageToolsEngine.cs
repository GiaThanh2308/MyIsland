using System.Buffers.Binary;
using SkiaSharp;

namespace MyIsland.Modules.Office;

public sealed record ImageConvertOptions(
    ImageTargetFormat TargetFormat,
    int Quality = 85);

public sealed record ImageCompressOptions(
    int Quality = 78,
    int? MaxWidth = null,
    int? MaxHeight = null,
    bool KeepExifMetadata = false);

/// <summary>
/// Offline image format conversion &amp; compression powered by <see cref="SkiaSharp"/> (MIT)
/// with pure-C# PNG-framed ICO writer and transparent-to-white flattening for JPEG/BMP.
/// </summary>
public static class ImageToolsEngine
{
    public static OfficeResultRow ConvertImage(
        string inputPath,
        string outputDir,
        ImageConvertOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var inputBytes = File.ReadAllBytes(inputPath);
        using var bitmap = DecodeSkiaBitmap(inputPath, inputBytes);
        ct.ThrowIfCancellationRequested();

        var ext = options.TargetFormat switch
        {
            ImageTargetFormat.Png => ".png",
            ImageTargetFormat.Jpg => ".jpg",
            ImageTargetFormat.Webp => ".webp",
            ImageTargetFormat.Bmp => ".bmp",
            ImageTargetFormat.Ico => ".ico",
            _ => ".png",
        };

        var destPath = OfficeOutputPaths.GetUniquePath(
            outputDir,
            Path.GetFileNameWithoutExtension(inputPath),
            ext,
            forbiddenPaths);

        var quality = Math.Clamp(options.Quality, 10, 100);
        byte[] encoded = options.TargetFormat switch
        {
            ImageTargetFormat.Png => EncodeBitmap(bitmap, SKEncodedImageFormat.Png, 100, flattenWhite: false),
            ImageTargetFormat.Jpg => EncodeBitmap(bitmap, SKEncodedImageFormat.Jpeg, quality, flattenWhite: true),
            ImageTargetFormat.Webp => EncodeBitmap(bitmap, SKEncodedImageFormat.Webp, quality, flattenWhite: false),
            ImageTargetFormat.Bmp => EncodeBmp(bitmap),
            ImageTargetFormat.Ico => EncodeIco(bitmap),
            _ => throw new NotSupportedException($"Định dạng không hỗ trợ: {options.TargetFormat}"),
        };

        ct.ThrowIfCancellationRequested();
        OfficeOutputPaths.WriteBytesAtomic(destPath, encoded);
        return new OfficeResultRow(
            Path.GetFileName(destPath),
            destPath,
            [destPath],
            inputBytes.LongLength,
            encoded.LongLength,
            Succeeded: true,
            DetailText: $"{ext.TrimStart('.').ToUpperInvariant()} · {OfficeOutputPaths.FormatSavedDelta(inputBytes.LongLength, encoded.LongLength)}");
    }

    public static OfficeResultRow CompressImage(
        string inputPath,
        string outputDir,
        ImageCompressOptions options,
        ISet<string>? forbiddenPaths = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var inputBytes = File.ReadAllBytes(inputPath);
        using var sourceBitmap = DecodeSkiaBitmap(inputPath, inputBytes);
        ct.ThrowIfCancellationRequested();

        var resized = ResizeIfNeeded(sourceBitmap, options.MaxWidth, options.MaxHeight);
        try
        {
            var ext = Path.GetExtension(inputPath).ToLowerInvariant();
            if (string.IsNullOrEmpty(ext)) ext = ".jpg";
            var quality = Math.Clamp(options.Quality, 30, 95);

            byte[] encoded;
            string outExt = ext;
            switch (ext)
            {
                case ".jpg":
                case ".jpeg":
                    encoded = EncodeBitmap(resized, SKEncodedImageFormat.Jpeg, quality, flattenWhite: true);
                    outExt = ".jpg";
                    break;
                case ".webp":
                    encoded = EncodeBitmap(resized, SKEncodedImageFormat.Webp, quality, flattenWhite: false);
                    outExt = ".webp";
                    break;
                case ".png":
                    encoded = CompressPng(resized, quality);
                    outExt = ".png";
                    break;
                case ".bmp":
                case ".tif":
                case ".tiff":
                    // Re-encode heavy lossless formats cleanly as high-quality JPEG/PNG
                    encoded = HasAlpha(resized)
                        ? CompressPng(resized, quality)
                        : EncodeBitmap(resized, SKEncodedImageFormat.Jpeg, quality, flattenWhite: true);
                    outExt = HasAlpha(resized) ? ".png" : ".jpg";
                    break;
                default:
                    encoded = EncodeBitmap(resized, SKEncodedImageFormat.Jpeg, quality, flattenWhite: true);
                    outExt = ".jpg";
                    break;
            }

            // Preserve EXIF metadata when requested for JPEG outputs.
            if (options.KeepExifMetadata && outExt == ".jpg" && ext is ".jpg" or ".jpeg")
                encoded = TryPreserveJpegExif(inputBytes, encoded);

            var destPath = OfficeOutputPaths.GetUniquePath(
                outputDir,
                Path.GetFileNameWithoutExtension(inputPath) + "_compressed",
                outExt,
                forbiddenPaths);

            ct.ThrowIfCancellationRequested();
            OfficeOutputPaths.WriteBytesAtomic(destPath, encoded);

            return new OfficeResultRow(
                Path.GetFileName(destPath),
                destPath,
                [destPath],
                inputBytes.LongLength,
                encoded.LongLength,
                Succeeded: true,
                DetailText: OfficeOutputPaths.FormatSavedDelta(inputBytes.LongLength, encoded.LongLength));
        }
        finally
        {
            if (!ReferenceEquals(resized, sourceBitmap))
                resized.Dispose();
        }
    }

    internal static SKBitmap DecodeSkiaBitmap(string path, byte[] rawBytes)
    {
        // Try SkiaSharp direct decode first (PNG, JPG, WebP, BMP, GIF)
        using (var codec = SKCodec.Create(new MemoryStream(rawBytes, writable: false)))
        {
            if (codec is not null)
            {
                var info = codec.Info with { ColorType = SKColorType.Bgra8888, AlphaType = SKAlphaType.Unpremul };
                var bmp = new SKBitmap(info);
                if (codec.GetPixels(info, bmp.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput)
                    return ApplyExifOrientation(bmp, codec.EncodedOrigin);
                bmp.Dispose();
            }
        }

        // Fallback to WPF WIC decoder (handles TIFF, multi-frame ICO, etc.)
        using var ms = new MemoryStream(rawBytes, writable: false);
        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
            ms,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var converted = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = converted.PixelWidth, h = converted.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        converted.CopyPixels(pixels, stride, 0);

        var skBmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, skBmp.GetPixels(), pixels.Length);
        return skBmp;
    }

    static SKBitmap ApplyExifOrientation(SKBitmap bmp, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
            return bmp;

        var rotated = origin switch
        {
            SKEncodedOrigin.RightTop => Rotate(bmp, 90),
            SKEncodedOrigin.BottomRight => Rotate(bmp, 180),
            SKEncodedOrigin.LeftBottom => Rotate(bmp, 270),
            _ => bmp,
        };
        if (!ReferenceEquals(rotated, bmp)) bmp.Dispose();
        return rotated;

        static SKBitmap Rotate(SKBitmap src, int deg)
        {
            bool swap = deg is 90 or 270;
            var dst = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height, src.ColorType, src.AlphaType);
            using var canvas = new SKCanvas(dst);
            canvas.Translate(dst.Width / 2f, dst.Height / 2f);
            canvas.RotateDegrees(deg);
            canvas.Translate(-src.Width / 2f, -src.Height / 2f);
            canvas.DrawBitmap(src, 0, 0);
            return dst;
        }
    }

    internal static SKBitmap ResizeIfNeeded(SKBitmap src, int? maxWidth, int? maxHeight)
    {
        double scale = 1.0;
        if (maxWidth is > 0 && src.Width > maxWidth.Value)
            scale = Math.Min(scale, maxWidth.Value / (double)src.Width);
        if (maxHeight is > 0 && src.Height > maxHeight.Value)
            scale = Math.Min(scale, maxHeight.Value / (double)src.Height);

        if (scale >= 0.999) return src;
        int nw = Math.Max(1, (int)Math.Round(src.Width * scale));
        int nh = Math.Max(1, (int)Math.Round(src.Height * scale));
        var info = new SKImageInfo(nw, nh, SKColorType.Bgra8888, SKAlphaType.Premul);
        var resized = src.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return resized ?? src;
    }

    internal static byte[] EncodeBitmap(SKBitmap bitmap, SKEncodedImageFormat format, int quality, bool flattenWhite)
    {
        SKBitmap toEncode = bitmap;
        SKBitmap? flattened = null;
        try
        {
            if (flattenWhite)
            {
                flattened = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using var canvas = new SKCanvas(flattened);
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(bitmap, 0, 0);
                toEncode = flattened;
            }

            using var image = SKImage.FromBitmap(toEncode);
            using var data = image.Encode(format, quality);
            return data.ToArray();
        }
        finally
        {
            flattened?.Dispose();
        }
    }

    static byte[] CompressPng(SKBitmap bitmap, int quality)
    {
        // For PNGs without transparency at lower quality targets, slight color-depth quantization (RGB565 -> BGRA)
        // reduces PNG entropy substantially while staying valid lossless PNG.
        if (quality < 75 && !HasAlpha(bitmap))
        {
            int step = quality < 50 ? 16 : 8;
            using var quantized = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var srcSpan = bitmap.GetPixelSpan();
            var dstSpan = quantized.GetPixelSpan();
            for (int i = 0; i < srcSpan.Length; i += 4)
            {
                dstSpan[i] = (byte)(srcSpan[i] / step * step);
                dstSpan[i + 1] = (byte)(srcSpan[i + 1] / step * step);
                dstSpan[i + 2] = (byte)(srcSpan[i + 2] / step * step);
                dstSpan[i + 3] = 255;
            }
            return EncodeBitmap(quantized, SKEncodedImageFormat.Png, 100, flattenWhite: false);
        }
        return EncodeBitmap(bitmap, SKEncodedImageFormat.Png, 100, flattenWhite: false);
    }

    static byte[] EncodeBmp(SKBitmap bitmap)
    {
        // Standard 24-bit uncompressed Windows BMP over white background
        int w = bitmap.Width, h = bitmap.Height;
        int rowBytes = ((w * 3 + 3) / 4) * 4;
        int pixelDataSize = rowBytes * h;
        const int headerSize = 54;
        var buf = new byte[headerSize + pixelDataSize];

        // BITMAPFILEHEADER
        buf[0] = (byte)'B';
        buf[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(2, 4), buf.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(10, 4), headerSize);

        // BITMAPINFOHEADER
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(22, 4), h);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(34, 4), pixelDataSize);

        using var flattened = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(flattened))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0);
        }

        var pixels = flattened.GetPixelSpan();
        int srcStride = w * 4;
        for (int y = 0; y < h; y++)
        {
            int srcRow = (h - 1 - y) * srcStride; // bottom-up BMP
            int dstRow = headerSize + y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + x * 3;
                buf[di] = pixels[si];     // B
                buf[di + 1] = pixels[si + 1]; // G
                buf[di + 2] = pixels[si + 2]; // R
            }
        }
        return buf;
    }

    static byte[] EncodeIco(SKBitmap bitmap)
    {
        // Fit into max 256x256 PNG-compressed Windows ICO frame
        using var scaled = ResizeIfNeeded(bitmap, 256, 256);
        int w = Math.Clamp(scaled.Width, 1, 256);
        int h = Math.Clamp(scaled.Height, 1, 256);
        byte[] pngBytes = EncodeBitmap(scaled, SKEncodedImageFormat.Png, 100, flattenWhite: false);

        using var ms = new MemoryStream(22 + pngBytes.Length);
        Span<byte> hdr = stackalloc byte[22];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..2], 0); // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], 1); // Type: ICO
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..6], 1); // Count: 1
        hdr[6] = (byte)(w == 256 ? 0 : w);
        hdr[7] = (byte)(h == 256 ? 0 : h);
        hdr[8] = 0; // ColorCount
        hdr[9] = 0; // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[10..12], 1); // Planes
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[12..14], 32); // BitCount
        BinaryPrimitives.WriteInt32LittleEndian(hdr[14..18], pngBytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[18..22], 22); // Offset
        ms.Write(hdr);
        ms.Write(pngBytes);
        return ms.ToArray();
    }

    static bool HasAlpha(SKBitmap bmp)
    {
        if (bmp.AlphaType == SKAlphaType.Opaque) return false;
        var span = bmp.GetPixelSpan();
        for (int i = 3; i < span.Length; i += 4)
            if (span[i] < 250) return true;
        return false;
    }

    /// <summary>Copies the first APP1 (EXIF) segment from original JPEG into re-encoded JPEG if present.</summary>
    static byte[] TryPreserveJpegExif(byte[] originalJpeg, byte[] reencodedJpeg)
    {
        try
        {
            if (originalJpeg.Length < 4 || originalJpeg[0] != 0xFF || originalJpeg[1] != 0xD8) return reencodedJpeg;
            if (reencodedJpeg.Length < 4 || reencodedJpeg[0] != 0xFF || reencodedJpeg[1] != 0xD8) return reencodedJpeg;

            int pos = 2;
            while (pos + 4 <= originalJpeg.Length)
            {
                if (originalJpeg[pos] != 0xFF) break;
                byte marker = originalJpeg[pos + 1];
                if (marker == 0xDA || marker == 0xD9) break; // SOS or EOI
                int segLen = (originalJpeg[pos + 2] << 8) | originalJpeg[pos + 3];
                if (segLen < 2 || pos + 2 + segLen > originalJpeg.Length) break;
                if (marker == 0xE1 && segLen >= 8 &&
                    originalJpeg[pos + 4] == (byte)'E' && originalJpeg[pos + 5] == (byte)'x' &&
                    originalJpeg[pos + 6] == (byte)'i' && originalJpeg[pos + 7] == (byte)'f')
                {
                    int app1Total = 2 + segLen;
                    var combined = new byte[reencodedJpeg.Length + app1Total];
                    combined[0] = 0xFF;
                    combined[1] = 0xD8;
                    Buffer.BlockCopy(originalJpeg, pos, combined, 2, app1Total);
                    Buffer.BlockCopy(reencodedJpeg, 2, combined, 2 + app1Total, reencodedJpeg.Length - 2);
                    return combined;
                }
                pos += 2 + segLen;
            }
        }
        catch { }
        return reencodedJpeg;
    }
}
