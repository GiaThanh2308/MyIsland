using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIsland.Modules.Capture;

public partial class CaptureTab : UserControl
{
    readonly CaptureModule _module;
    readonly CaptureState _st;

    internal CaptureTab(CaptureModule module, CaptureState state, CaptureLibrary library)
    {
        _module = module;
        _st = state;
        InitializeComponent();
        DataContext = state;
        RecentList.ItemsSource = library.Items;
    }

    void OnCaptureRegion(object sender, RoutedEventArgs e) => _ = _module.StartRegionScreenshotAsync(closePanelFirst: true);
    void OnCaptureWindow(object sender, RoutedEventArgs e) => _ = _module.StartWindowScreenshotAsync(closePanelFirst: true);
    void OnCaptureFullScreen(object sender, RoutedEventArgs e) => _ = _module.CaptureFullScreenAsync(closePanelFirst: true);
    void OnRecordRegion(object sender, RoutedEventArgs e) => _ = _module.StartRegionRecordingAsync(closePanelFirst: true);
    void OnRecordFullScreen(object sender, RoutedEventArgs e) => _module.StartFullScreenRecording(closePanelFirst: true);
    void OnPauseResumeClick(object sender, RoutedEventArgs e) => _module.TogglePauseResume();
    void OnStopClick(object sender, RoutedEventArgs e) => _module.StopRecording();
    void OnOpenSettings(object sender, RoutedEventArgs e) => _module.OpenCaptureSettings();
    void OnClearRecent(object sender, RoutedEventArgs e) => _module.ClearRecent();

    static CaptureRecord? RecordOf(object sender) => (sender as FrameworkElement)?.DataContext as CaptureRecord;

    void OnItemThumbClick(object sender, MouseButtonEventArgs e)
    {
        if (RecordOf(sender) is { } r) _module.OpenRecord(r);
    }

    void OnOpenItemClick(object sender, RoutedEventArgs e)
    {
        if (RecordOf(sender) is { } r) _module.OpenRecord(r);
    }

    void OnCopyItemClick(object sender, RoutedEventArgs e)
    {
        if (RecordOf(sender) is { } r) _module.CopyRecord(r);
    }

    void OnOpenFolderItemClick(object sender, RoutedEventArgs e)
    {
        if (RecordOf(sender) is { } r) _module.OpenRecordFolder(r);
    }

    void OnDeleteItemClick(object sender, RoutedEventArgs e)
    {
        if (RecordOf(sender) is { } r) _module.RemoveRecord(r);
    }
}
