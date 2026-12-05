using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

public partial class CaptureTab : UserControl
{
    readonly CaptureModule _module;
    readonly CaptureState _st;

    public string OpenTip => Loc.T("capture.open_tip");
    public string CopyTip => Loc.T("capture.copy_tip");
    public string FolderTip => Loc.T("capture.folder_tip");
    public string DeleteTip => Loc.T("capture.delete_tip");

    internal CaptureTab(CaptureModule module, CaptureState state, CaptureLibrary library)
    {
        _module = module;
        _st = state;
        InitializeComponent();
        DataContext = state;
        RecentList.ItemsSource = library.Items;
        UiKit.Localize(this, ApplyLocalization);
    }

    void ApplyLocalization()
    {
        TxtRegion.Text = Loc.T("capture.btn.region");
        BtnRegion.ToolTip = Loc.T("capture.btn.region_tip");
        AutomationProperties.SetName(BtnRegion, Loc.T("capture.btn.region_tip"));

        TxtWindow.Text = Loc.T("capture.btn.window");
        BtnWindow.ToolTip = Loc.T("capture.btn.window_tip");
        AutomationProperties.SetName(BtnWindow, Loc.T("capture.btn.window_tip"));

        TxtFullScreen.Text = Loc.T("capture.btn.fullscreen");
        BtnFullScreen.ToolTip = Loc.T("capture.btn.fullscreen_tip");
        AutomationProperties.SetName(BtnFullScreen, Loc.T("capture.btn.fullscreen_tip"));

        TxtRecRegion.Text = Loc.T("capture.btn.rec_region");
        BtnRecRegion.ToolTip = Loc.T("capture.btn.rec_region_tip");
        AutomationProperties.SetName(BtnRecRegion, Loc.T("capture.btn.rec_region_tip"));

        TxtRecScreen.Text = Loc.T("capture.btn.rec_screen");
        BtnRecScreen.ToolTip = Loc.T("capture.btn.rec_screen_tip");
        AutomationProperties.SetName(BtnRecScreen, Loc.T("capture.btn.rec_screen_tip"));

        TxtSysAudio.Text = Loc.T("capture.sys_audio");
        AutomationProperties.SetName(SysAudioCheck, Loc.T("capture.sys_audio"));
        TxtMicAudio.Text = Loc.T("capture.mic_audio");
        AutomationProperties.SetName(MicAudioCheck, Loc.T("capture.mic_audio"));

        StopRecBtn.ToolTip = Loc.T("glance.capture.stop_tip");
        RecentTitleText.Text = Loc.T("capture.recent_title");
        SettingsLinkBtn.Content = Loc.T("capture.settings");
        ClearListBtn.Content = Loc.T("capture.clear_list");
        EmptyTitleText.Text = Loc.T("capture.empty_title");
        EmptyHintText.Text = Loc.T("capture.empty_hint");

        var n = RecentList.Items.Count;
        _st.RecentCountText = Loc.F("glance.capture.items_count", n);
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
