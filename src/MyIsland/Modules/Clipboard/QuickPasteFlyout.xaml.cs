using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using MyIsland.Core;
using MyIsland.Interop;
using MyIsland.Shell;

namespace MyIsland.Modules.Clipboard;

public partial class QuickPasteFlyout : Window
{
    readonly Action<ClipEntry, bool> _onSelect;
    readonly Action<bool> _onPlainTextChanged;
    nint _hwnd;

    public string ItemTip => Loc.T("quickpaste.item_tip");

    public QuickPasteFlyout(Action<ClipEntry, bool> onSelect, Action<bool> onPlainTextChanged)
    {
        _onSelect = onSelect;
        _onPlainTextChanged = onPlainTextChanged;
        InitializeComponent();
        DataContext = this;
        ApplyLocalization();
        Loc.LanguageChanged += ApplyLocalization;
        Closed += (_, _) => Loc.LanguageChanged -= ApplyLocalization;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { HideFlyout(); e.Handled = true; } };
    }

    void ApplyLocalization()
    {
        Title = Loc.T("quickpaste.title");
        HeaderTitle.Text = Loc.T("quickpaste.title");
        CloseBtn.ToolTip = Loc.T("quickpaste.close_tip");
        AutomationProperties.SetName(CloseBtn, Loc.T("quickpaste.close_tip"));
        PlainTextToggle.ToolTip = Loc.T("quickpaste.plain_tip");
        AutomationProperties.SetName(PlainTextToggle, Loc.T("quickpaste.plain_name"));
        EmptyText.Text = Loc.T("quickpaste.empty");
        PlainBadge.Text = Loc.T("quickpaste.plain_badge");
        FooterHint.Text = Loc.T("quickpaste.footer_hint");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, (nint)(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE)
        {
            handled = true;
            return 3; // MA_NOACTIVATE: never steal focus from the target input field
        }
        return 0;
    }

    internal void ShowItems(IReadOnlyList<ClipEntry> items, bool plainTextMode, int cursorPxX, int cursorPxY, bool offscreen = false)
    {
        ApplyLocalization();
        PlainTextToggle.IsChecked = plainTextMode;
        PlainBadge.Visibility = plainTextMode ? Visibility.Visible : Visibility.Collapsed;
        ItemsList.ItemsSource = items;
        EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Measure before positioning so clamping near screen edges is exact
        Left = offscreen ? -20000 : -10000;
        Top = 0;
        if (!IsVisible) Show();
        UpdateLayout();

        if (!offscreen)
        {
            var (left, top) = ComputePositionForScreenPoint(cursorPxX, cursorPxY, new Size(ActualWidth, ActualHeight));
            Left = left;
            Top = top;
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
    }

    internal void HideFlyout()
    {
        if (IsVisible) Hide();
    }

    public bool ContainsScreenPoint(int pxX, int pxY)
    {
        if (!IsVisible || _hwnd == 0) return false;
        return Native.GetWindowRect(_hwnd, out var r) && pxX >= r.Left && pxX <= r.Right && pxY >= r.Top && pxY <= r.Bottom;
    }

    public static (double Left, double Top) ComputePositionDip(double cursorDipX, double cursorDipY, Rect workAreaDip, Size flyoutSizeDip)
    {
        const double offset = 10;
        double x = cursorDipX + offset;
        double y = cursorDipY + offset;

        if (x + flyoutSizeDip.Width > workAreaDip.Right)
            x = cursorDipX - flyoutSizeDip.Width - offset;
        if (y + flyoutSizeDip.Height > workAreaDip.Bottom)
            y = cursorDipY - flyoutSizeDip.Height - offset;

        x = Math.Clamp(x, workAreaDip.Left, Math.Max(workAreaDip.Left, workAreaDip.Right - flyoutSizeDip.Width));
        y = Math.Clamp(y, workAreaDip.Top, Math.Max(workAreaDip.Top, workAreaDip.Bottom - flyoutSizeDip.Height));
        return (x, y);
    }

    static (double Left, double Top) ComputePositionForScreenPoint(int pxX, int pxY, Size flyoutSizeDip)
    {
        var mon = Native.MonitorFromPoint(new POINT { X = pxX, Y = pxY }, 2);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        double scale = 1.0;
        Rect workDip;
        if (mon != 0 && Native.GetMonitorInfo(mon, ref mi))
        {
            if (Native.GetDpiForMonitor(mon, 0, out var dx, out _) == 0 && dx > 0) scale = dx / 96.0;
            workDip = new Rect(mi.rcWork.Left / scale, mi.rcWork.Top / scale, mi.rcWork.Width / scale, mi.rcWork.Height / scale);
        }
        else
        {
            workDip = SystemParameters.WorkArea;
        }
        return ComputePositionDip(pxX / scale, pxY / scale, workDip, flyoutSizeDip);
    }

    void OnItemClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ClipEntry entry)
        {
            e.Handled = true;
            var plain = PlainTextToggle.IsChecked == true;
            HideFlyout();
            _onSelect(entry, plain);
        }
    }

    void OnPlainChanged(object sender, RoutedEventArgs e)
    {
        var on = PlainTextToggle.IsChecked == true;
        PlainBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _onPlainTextChanged(on);
    }

    void OnCloseClick(object sender, RoutedEventArgs e) => HideFlyout();
}
