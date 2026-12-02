using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyIsland.Core;

namespace MyIsland.Modules.Capture;

/// <summary>
/// Frameless topmost floating image window ("Pin to Screen"):
/// drag to move, scroll wheel to zoom (0.25x-4x), double-click or Esc to close, right-click for Copy / Save / Reset / Close.
/// </summary>
internal sealed class PinnedImageWindow : Window
{
    readonly BitmapSource _image;
    readonly Action<BitmapSource> _onCopy;
    readonly Action<BitmapSource> _onSave;
    readonly double _baseW;
    readonly double _baseH;
    double _zoom = 1.0;

    public PinnedImageWindow(BitmapSource image, Action<BitmapSource> onCopy, Action<BitmapSource> onSave)
    {
        _image = image;
        _onCopy = onCopy;
        _onSave = onSave;

        // Initial logical size matches 1:1 physical pixels divided by primary DPI so it looks exact on screen
        var dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (dpiScale <= 0) dpiScale = 1.0;
        _baseW = Math.Max(48, image.PixelWidth / dpiScale);
        _baseH = Math.Max(48, image.PixelHeight / dpiScale);

        Title = "MyIsland Pin";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = _baseW + 4;
        Height = _baseH + 4;

        var img = new Image
        {
            Source = _image,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(1),
            ClipToBounds = true,
            Child = img,
            Cursor = Cursors.SizeAll,
            ToolTip = "Kéo để di chuyển · Cuộn chuột để phóng to/thu nhỏ · Double-click hoặc Esc để đóng",
        };
        frame.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");

        frame.ContextMenu = BuildContextMenu();
        Content = frame;

        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseWheel += OnMouseWheel;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
            else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                CopyImage();
            }
        };
    }

    ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = "Sao chép ảnh (Ctrl+C)" };
        copyItem.Click += (_, _) => CopyImage();
        menu.Items.Add(copyItem);

        var saveItem = new MenuItem { Header = "Lưu tệp (.png)" };
        saveItem.Click += (_, _) => _onSave(_image);
        menu.Items.Add(saveItem);

        var resetItem = new MenuItem { Header = "Kích thước gốc (100%)" };
        resetItem.Click += (_, _) => SetZoom(1.0);
        menu.Items.Add(resetItem);

        menu.Items.Add(new Separator());

        var closeItem = new MenuItem { Header = "Đóng (Esc)" };
        closeItem.Click += (_, _) => Close();
        menu.Items.Add(closeItem);

        return menu;
    }

    void CopyImage()
    {
        try { _onCopy(_image); }
        catch (Exception ex) { Log.Warn("PinnedImageWindow copy failed", ex); }
    }

    void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            Close();
            return;
        }
        try { DragMove(); } catch { }
    }

    void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        SetZoom(_zoom * factor);
        e.Handled = true;
    }

    void SetZoom(double nextZoom)
    {
        _zoom = Math.Clamp(nextZoom, 0.25, 4.0);
        double newW = Math.Max(48, _baseW * _zoom + 4);
        double newH = Math.Max(48, _baseH * _zoom + 4);
        double cx = Left + Width / 2.0;
        double cy = Top + Height / 2.0;
        Width = newW;
        Height = newH;
        Left = cx - newW / 2.0;
        Top = cy - newH / 2.0;
    }
}
