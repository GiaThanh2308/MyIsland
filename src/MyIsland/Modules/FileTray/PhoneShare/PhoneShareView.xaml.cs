using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Shell;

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
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Chọn tệp chia sẻ sang điện thoại" };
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
