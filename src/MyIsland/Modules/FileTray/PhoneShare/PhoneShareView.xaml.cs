using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.FileTray;

public partial class PhoneShareView : UserControl
{
    readonly PhoneShareService _svc;
    readonly PhoneShareState _state;
    readonly IShell _shell;

    public PhoneShareView(PhoneShareService svc, PhoneShareState state, IShell shell)
    {
        _svc = svc;
        _state = state;
        _shell = shell;
        DataContext = state;
        InitializeComponent();
        UiKit.Localize(this, ApplyLocalization);
    }

    void ApplyLocalization()
    {
        LanModeBtn.Content = Loc.T("transfer.mode_lan");
        LanModeBtn.ToolTip = Loc.T("transfer.mode_lan_tip");
        TunnelModeBtn.Content = Loc.T("transfer.mode_tunnel");
        TunnelModeBtn.ToolTip = Loc.T("transfer.mode_tunnel_tip");

        AdapterCombo.ToolTip = Loc.T("transfer.adapter_tip");
        AutomationProperties.SetName(AdapterCombo, Loc.T("transfer.adapter_tip"));

        StartBtnText.Text = Loc.T("transfer.start");
        StartBtn.ToolTip = Loc.T("transfer.start_tip");
        IdleStartBtnText.Text = Loc.T("transfer.start");
        IdleStartBtn.ToolTip = Loc.T("transfer.start_tip");
        StopBtnText.Text = Loc.T("transfer.stop");
        StopBtn.ToolTip = Loc.T("transfer.stop_tip");
        SettingsBtn.ToolTip = Loc.T("transfer.settings_tip");
        AutomationProperties.SetName(SettingsBtn, Loc.T("transfer.settings_tip"));

        LanIdleTitle.Text = Loc.T("transfer.lan_title");
        LanIdleDesc.Text = Loc.T("transfer.lan_desc");
        TunnelIdleTitle.Text = Loc.T("transfer.tunnel_title");
        TunnelIdleDesc.Text = Loc.T("transfer.tunnel_desc");

        DownloadCfText.Text = Loc.T("transfer.cf_btn");
        DownloadCfBtn.ToolTip = Loc.T("transfer.cf_tip");
        CancelCfBtn.Content = Loc.T("transfer.cancel");
        CancelCfBtn.ToolTip = Loc.T("transfer.cancel");
        StartingText.Text = Loc.T("transfer.starting");
        RetryBtnText.Text = Loc.T("transfer.retry");
        RetryBtn.ToolTip = Loc.T("transfer.retry_tip");

        ExtendBtn.ToolTip = Loc.T("transfer.extend_tip");
        ChannelLabel.Text = Loc.T("transfer.channel");
        AutomationProperties.SetName(QrImage, Loc.T("tab.transfer"));
        PinLabel.Text = Loc.T("transfer.pin_label");
        CopyLinkText.Text = Loc.T("transfer.copy_link");
        CopyLinkBtn.ToolTip = Loc.T("transfer.copy_link_tip");

        SharedTitleText.Text = Loc.T("transfer.shared_pc");
        PickFilesText.Text = Loc.T("transfer.pick_files");
        PickFilesBtn.ToolTip = Loc.T("transfer.pick_files_tip");
        PasteTextBtnText.Text = Loc.T("transfer.paste_text");
        PasteTextBtn.ToolTip = Loc.T("transfer.paste_text_tip");
        ClearSharedBtn.Content = Loc.T("transfer.clear");
        ClearSharedBtn.ToolTip = Loc.T("transfer.clear_tip");
        DropHintText.Text = Loc.T("transfer.drop_hint");

        HistoryTitleText.Text = Loc.T("transfer.history_title");
        ClearHistoryBtn.Content = Loc.T("transfer.clear_history");
        ClearHistoryBtn.ToolTip = Loc.T("transfer.clear_history_tip");
        EmptyHistoryText.Text = Loc.T("transfer.empty_history");
        DropOverlayText.Text = Loc.T("transfer.drop_overlay");

        _state.RefreshLocalizedProperties();
    }

    void OnSelectLan(object sender, RoutedEventArgs e) => _svc.SetMode(TransferMode.Lan);
    void OnSelectTunnel(object sender, RoutedEventArgs e) => _svc.SetMode(TransferMode.Tunnel);

    void OnStart(object sender, RoutedEventArgs e) => _svc.Start();
    void OnStop(object sender, RoutedEventArgs e) => _svc.Stop();
    void OnExtend(object sender, RoutedEventArgs e) => _svc.Extend();
    void OnOpenSettings(object sender, RoutedEventArgs e) => _shell.OpenSettings("transfer");

    async void OnDownloadCloudflared(object sender, RoutedEventArgs e) => await _svc.DownloadCloudflaredAsync();
    void OnCancelDownload(object sender, RoutedEventArgs e) => _svc.CancelCloudflaredDownload();

    void OnCopyLink(object sender, RoutedEventArgs e)
    {
        if (_state.Url.Length == 0) return;
        try { System.Windows.Clipboard.SetText(_state.Url); }
        catch (Exception ex) { Log.Warn("Phone sharing: copy link failed", ex); }
    }

    void OnPickFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = Loc.T("transfer.pick_files_tip") };
        bool ok;
        using (_shell.HoldOpen()) ok = dlg.ShowDialog() == true;
        if (ok && dlg.FileNames.Length > 0) _svc.AddFilesToShare(dlg.FileNames);
    }

    void OnPasteText(object sender, RoutedEventArgs e) => _svc.PasteTextFromClipboard();
    void OnClearShared(object sender, RoutedEventArgs e) => _svc.ClearSharedList();

    void OnRemoveChoice(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ShareChoice c) _svc.RemoveChoice(c);
    }

    void OnRemoveText(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SharedTextEntry t) _svc.RemoveSharedText(t);
    }

    void OnReveal(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PhoneTransfer t) _svc.Reveal(t);
    }

    void OnHistoryOpen(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TransferHistoryEntry h) _svc.OpenHistoryFile(h);
    }

    void OnHistoryReveal(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TransferHistoryEntry h) _svc.RevealHistoryFolder(h);
    }

    void OnHistoryCopy(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TransferHistoryEntry h) _svc.CopyHistoryItem(h);
    }

    void OnClearHistory(object sender, RoutedEventArgs e) => _svc.ClearHistory();

    // ---------- Direct Drag & Drop inside Transfer Tab ----------

    void OnDrag(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        DropOverlay.Visibility = Visibility.Visible;
        e.Effects = DragDropEffects.Copy | DragDropEffects.Link;
        e.Handled = true;
    }

    void OnDragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            _svc.AddFilesToShare(files);
            e.Handled = true;
        }
    }
}
