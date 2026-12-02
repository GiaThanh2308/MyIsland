using System.Windows;

namespace MyIsland.Modules.Capture;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;

    public PixelRect Intersect(PixelRect other)
    {
        int x1 = Math.Max(X, other.X);
        int y1 = Math.Max(Y, other.Y);
        int x2 = Math.Min(Right, other.Right);
        int y2 = Math.Min(Bottom, other.Bottom);
        return x2 > x1 && y2 > y1 ? new PixelRect(x1, y1, x2 - x1, y2 - y1) : default;
    }
}

public sealed record MonitorBoundsInfo(nint Handle, PixelRect Bounds, double DpiScale, bool IsPrimary);

public enum ResizeHandle
{
    None,
    Move,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left,
}

/// <summary>Pure geometry &amp; multi-monitor Per-Monitor DPI coordinate helpers for region selection, resize handles, and H.264 alignment.</summary>
public static class CaptureGeometry
{
    public static PixelRect NormalizeSelection(double x1, double y1, double x2, double y2)
    {
        int left = (int)Math.Round(Math.Min(x1, x2));
        int top = (int)Math.Round(Math.Min(y1, y2));
        int right = (int)Math.Round(Math.Max(x1, x2));
        int bottom = (int)Math.Round(Math.Max(y1, y2));
        return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    public static PixelRect ClampToBounds(PixelRect rect, PixelRect bounds, int minSize = 2)
    {
        if (bounds.IsEmpty) return default;
        int w = Math.Clamp(rect.Width, Math.Min(minSize, bounds.Width), bounds.Width);
        int h = Math.Clamp(rect.Height, Math.Min(minSize, bounds.Height), bounds.Height);
        int x = Math.Clamp(rect.X, bounds.X, bounds.Right - w);
        int y = Math.Clamp(rect.Y, bounds.Y, bounds.Bottom - h);
        return new PixelRect(x, y, w, h);
    }

    /// <summary>Ensures even width &amp; height for H.264 YUV420 encoding while remaining inside <paramref name="bounds"/>.</summary>
    public static PixelRect EnsureEvenSize(PixelRect rect, PixelRect bounds, int minSize = 16)
    {
        if (bounds.Width < 2 || bounds.Height < 2) return default;
        int effMinW = Math.Min(minSize, bounds.Width & ~1);
        int effMinH = Math.Min(minSize, bounds.Height & ~1);
        var clamped = ClampToBounds(rect, bounds, Math.Max(2, Math.Min(effMinW, effMinH)));
        int w = Math.Max(effMinW, clamped.Width & ~1);
        int h = Math.Max(effMinH, clamped.Height & ~1);
        w = Math.Min(w, bounds.Width & ~1);
        h = Math.Min(h, bounds.Height & ~1);
        int x = Math.Clamp(clamped.X, bounds.X, bounds.Right - w);
        int y = Math.Clamp(clamped.Y, bounds.Y, bounds.Bottom - h);
        return new PixelRect(x, y, w, h);
    }

    public static PixelRect ResizeSelection(PixelRect current, ResizeHandle handle, int dx, int dy, PixelRect bounds, int minSize = 8)
    {
        if (handle == ResizeHandle.None || bounds.IsEmpty) return current;
        if (handle == ResizeHandle.Move)
        {
            int nx = Math.Clamp(current.X + dx, bounds.X, bounds.Right - current.Width);
            int ny = Math.Clamp(current.Y + dy, bounds.Y, bounds.Bottom - current.Height);
            return new PixelRect(nx, ny, current.Width, current.Height);
        }

        int l = current.X;
        int t = current.Y;
        int r = current.Right;
        int b = current.Bottom;

        if (handle is ResizeHandle.Left or ResizeHandle.TopLeft or ResizeHandle.BottomLeft)
            l = Math.Clamp(l + dx, bounds.X, r - minSize);
        if (handle is ResizeHandle.Right or ResizeHandle.TopRight or ResizeHandle.BottomRight)
            r = Math.Clamp(r + dx, l + minSize, bounds.Right);
        if (handle is ResizeHandle.Top or ResizeHandle.TopLeft or ResizeHandle.TopRight)
            t = Math.Clamp(t + dy, bounds.Y, b - minSize);
        if (handle is ResizeHandle.Bottom or ResizeHandle.BottomLeft or ResizeHandle.BottomRight)
            b = Math.Clamp(b + dy, t + minSize, bounds.Bottom);

        return new PixelRect(l, t, r - l, b - t);
    }

    public static MonitorBoundsInfo FindMonitorAtPoint(IReadOnlyList<MonitorBoundsInfo> monitors, int px, int py)
    {
        foreach (var m in monitors)
            if (m.Bounds.Contains(px, py)) return m;
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault() ?? new MonitorBoundsInfo(0, new PixelRect(0, 0, 1920, 1080), 1.0, true);
    }

    public static Rect PhysicalToOverlayDip(PixelRect rectPx, PixelRect virtualBoundsPx, double overlayScale)
    {
        double scale = overlayScale > 0 ? overlayScale : 1.0;
        return new Rect(
            (rectPx.X - virtualBoundsPx.X) / scale,
            (rectPx.Y - virtualBoundsPx.Y) / scale,
            rectPx.Width / scale,
            rectPx.Height / scale);
    }

    public static (int X, int Y) OverlayDipToPhysical(Point dipPt, PixelRect virtualBoundsPx, double overlayScale)
    {
        double scale = overlayScale > 0 ? overlayScale : 1.0;
        int px = virtualBoundsPx.X + (int)Math.Round(dipPt.X * scale);
        int py = virtualBoundsPx.Y + (int)Math.Round(dipPt.Y * scale);
        return (
            Math.Clamp(px, virtualBoundsPx.X, virtualBoundsPx.Right),
            Math.Clamp(py, virtualBoundsPx.Y, virtualBoundsPx.Bottom));
    }

    public static Point ComputeSizeLabelPosition(Rect selectionDip, double overlayW, double overlayH, double labelW, double labelH)
    {
        double x = Math.Clamp(selectionDip.Left, 6, Math.Max(6, overlayW - labelW - 6));
        double y = selectionDip.Top - labelH - 8;
        if (y < 6) y = Math.Min(selectionDip.Bottom + 8, Math.Max(6, overlayH - labelH - 6));
        return new Point(x, y);
    }

    public static Point ComputeToolbarPosition(Rect selectionDip, double overlayW, double overlayH, double toolbarW, double toolbarH)
    {
        double x = Math.Clamp(selectionDip.Right - toolbarW, 8, Math.Max(8, overlayW - toolbarW - 8));
        double y = selectionDip.Bottom + 10;
        if (y + toolbarH + 8 > overlayH)
        {
            double above = selectionDip.Top - toolbarH - 10;
            y = above >= 8 ? above : Math.Max(8, overlayH - toolbarH - 8);
        }
        return new Point(x, y);
    }
}
