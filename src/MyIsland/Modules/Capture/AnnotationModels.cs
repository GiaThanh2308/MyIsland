using System.Windows;
using System.Windows.Media;

namespace MyIsland.Modules.Capture;

public enum AnnotationTool
{
    Select,
    Arrow,
    Rectangle,
    Freehand,
    Mosaic,
    Text,
}

public sealed class AnnotationOp
{
    public required AnnotationTool Tool { get; init; }
    public Color Color { get; init; } = Color.FromRgb(0xFF, 0x3B, 0x30);
    public double Thickness { get; init; } = 3.0;
    public Point StartPx { get; set; }
    public Point EndPx { get; set; }
    public List<Point> PointsPx { get; } = new();
    public string Text { get; set; } = "";
    public double FontSizePx { get; init; } = 20.0;
    public int MosaicBlockSizePx { get; init; } = 12;

    public PixelRect GetNormalizedRect(PixelRect clampBounds)
    {
        var raw = CaptureGeometry.NormalizeSelection(StartPx.X, StartPx.Y, EndPx.X, EndPx.Y);
        return raw.Intersect(clampBounds);
    }
}

/// <summary>Undoable stack of quick annotations drawn on the frozen screenshot overlay.</summary>
public sealed class AnnotationStack
{
    readonly List<AnnotationOp> _ops = new();

    public IReadOnlyList<AnnotationOp> Items => _ops;
    public int Count => _ops.Count;
    public bool CanUndo => _ops.Count > 0;

    public void Push(AnnotationOp op) => _ops.Add(op);

    public AnnotationOp? Undo()
    {
        if (_ops.Count == 0) return null;
        var last = _ops[^1];
        _ops.RemoveAt(_ops.Count - 1);
        return last;
    }

    public void Clear() => _ops.Clear();
}

/// <summary>Irreversible pixelation / mosaic processor for hiding sensitive data in BGRA32 buffers.</summary>
public static class MosaicProcessor
{
    public static void ApplyMosaic(byte[] bgraPixels, int stride, int imgW, int imgH, PixelRect region, int blockSize = 12)
    {
        if (bgraPixels.Length == 0 || imgW <= 0 || imgH <= 0 || stride < imgW * 4) return;
        int bs = Math.Clamp(blockSize, 4, 64);
        var clipped = region.Intersect(new PixelRect(0, 0, imgW, imgH));
        if (clipped.IsEmpty) return;

        for (int by = clipped.Y; by < clipped.Bottom; by += bs)
        {
            int bh = Math.Min(bs, clipped.Bottom - by);
            for (int bx = clipped.X; bx < clipped.Right; bx += bs)
            {
                int bw = Math.Min(bs, clipped.Right - bx);
                long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                int count = bw * bh;

                for (int y = by; y < by + bh; y++)
                {
                    int rowOffset = y * stride + bx * 4;
                    for (int x = 0; x < bw; x++)
                    {
                        int i = rowOffset + x * 4;
                        sumB += bgraPixels[i];
                        sumG += bgraPixels[i + 1];
                        sumR += bgraPixels[i + 2];
                        sumA += bgraPixels[i + 3];
                    }
                }

                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);
                byte avgA = (byte)(sumA / count);

                for (int y = by; y < by + bh; y++)
                {
                    int rowOffset = y * stride + bx * 4;
                    for (int x = 0; x < bw; x++)
                    {
                        int i = rowOffset + x * 4;
                        bgraPixels[i] = avgB;
                        bgraPixels[i + 1] = avgG;
                        bgraPixels[i + 2] = avgR;
                        bgraPixels[i + 3] = avgA;
                    }
                }
            }
        }
    }
}
