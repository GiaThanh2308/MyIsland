using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace MyIsland.Modules.Capture;

/// <summary>
/// Click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE) dashed outline window surrounding the active recording region.
/// Positioned 2 px outside the captured rectangle and excluded from capture via WDA_EXCLUDEFROMCAPTURE.
/// </summary>
internal sealed class RecordingRegionOverlay : Window
{
    const int BorderPadPx = 3;
    readonly PixelRect _regionPx;
    readonly bool _excludeFromCapture;
    readonly Border _outline;

    public RecordingRegionOverlay(PixelRect regionPx, bool excludeFromCapture)
    {
        _regionPx = regionPx;
        _excludeFromCapture = excludeFromCapture;

        Title = "MyIsland Recording Region";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;

        var dash = new System.Windows.Shapes.Rectangle
        {
            StrokeDashArray = [6, 4],
            StrokeThickness = 2,
            RadiusX = 2,
            RadiusY = 2,
            SnapsToDevicePixels = true,
        };
        dash.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "DangerBrush");

        _outline = new Border { Child = dash };
        Content = _outline;

        SourceInitialized += OnSourceInitialized;
    }

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = CaptureNative.GetWindowLongPtr(hwnd, CaptureNative.GWL_EXSTYLE);
        CaptureNative.SetWindowLongPtr(hwnd, CaptureNative.GWL_EXSTYLE, (nint)(ex | CaptureNative.WS_EX_TRANSPARENT | CaptureNative.WS_EX_TOOLWINDOW | CaptureNative.WS_EX_NOACTIVATE));

        if (_excludeFromCapture)
            CaptureNative.SetWindowDisplayAffinity(hwnd, CaptureNative.WDA_EXCLUDEFROMCAPTURE);

        int px = _regionPx.X - BorderPadPx;
        int py = _regionPx.Y - BorderPadPx;
        int pw = _regionPx.Width + BorderPadPx * 2;
        int ph = _regionPx.Height + BorderPadPx * 2;
        CaptureNative.SetWindowPos(hwnd, CaptureNative.HWND_TOPMOST, px, py, pw, ph, CaptureNative.SWP_NOACTIVATE | CaptureNative.SWP_SHOWWINDOW);
    }
}
