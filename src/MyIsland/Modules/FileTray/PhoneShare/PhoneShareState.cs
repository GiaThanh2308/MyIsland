using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;

namespace MyIsland.Modules.FileTray;

/// <summary>A tray item offered for a sharing session. Folders and missing files are listed but cannot be picked.</summary>
public sealed partial class ShareChoice(TrayItem item) : ObservableObject
{
    public TrayItem Item { get; } = item;
    public bool CanShare => !Item.IsFolder && !Item.IsMissing;
    [ObservableProperty] bool _isChecked = !item.IsFolder && !item.IsMissing;
}

/// <summary>A shared text snippet or link offered from PC to phone.</summary>
public sealed class SharedTextEntry(string id, string text, DateTime created)
{
    public string Id { get; } = id;
    public string Text { get; } = text;
    public DateTime Created { get; } = created;
    public string Preview => Text.ReplaceLineEndings(" ").Trim();
    public string Meta => Loc.F("transfer.chars_meta", Text.Length, Created.ToString("HH:mm"));
}

/// <summary>One live download to or upload from the phone. Written on the UI thread.</summary>
public sealed partial class PhoneTransfer : ObservableObject
{
    public PhoneTransfer(string name, bool isUpload, long total)
    {
        Name = name;
        IsUpload = isUpload;
        Total = total;
        _detail = Loc.T(isUpload ? "transfer.receiving" : "transfer.sending");
    }

    public string Name { get; }
    /// <summary>True: phone to PC. False: PC to phone.</summary>
    public bool IsUpload { get; }
    public long Total { get; }
    public string Glyph => IsUpload ? "\uE896" : "\uE898";

    [ObservableProperty] int _percent;
    [ObservableProperty] string _detail;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRunning))] bool _isDone;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRunning))] bool _isFailed;
    [ObservableProperty] string? _savedPath;

    public bool IsRunning => !IsDone && !IsFailed;
}

/// <summary>Phone sharing state: mode (LAN / 4G Tunnel), QR, PIN, shared files &amp; texts, live transfers, history, and Dynamic Island glance/pill.</summary>
public sealed partial class PhoneShareState : ObservableObject
{
    public ObservableCollection<ShareChoice> Choices { get; } = new();
    public ObservableCollection<SharedTextEntry> SharedTexts { get; } = new();
    public ObservableCollection<PhoneTransfer> Transfers { get; } = new();
    public ObservableCollection<TransferHistoryEntry> History { get; } = new();
    public ObservableCollection<ShareAddress> Addresses { get; } = new();

    [ObservableProperty] bool _isOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLanMode), nameof(IsTunnelMode), nameof(ModeLabel), nameof(NeedsCloudflaredDownload))]
    TransferMode _mode = TransferMode.Lan;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsCloudflaredDownload))]
    TunnelProviderPreference _tunnelProvider = TunnelProviderPreference.Auto;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanSwitchMode))] bool _isActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSwitchMode))] bool _isStarting;
    [ObservableProperty] bool _canRetry;

    [ObservableProperty] string _url = "";
    [ObservableProperty] string _qrUrl = "";
    [ObservableProperty] ImageSource? _qr;
    [ObservableProperty] string _pin = "";
    [ObservableProperty] bool _showPin;
    [ObservableProperty] string _pinHint = "";

    [ObservableProperty] string _activeTunnelChannel = "";
    [ObservableProperty] bool _hasActiveTunnelChannel;

    [ObservableProperty] string _timeLeft = "";
    [ObservableProperty] string _status = "";
    [ObservableProperty] bool _isError;
    [ObservableProperty] string _selectionText = "";
    [ObservableProperty] ShareAddress? _address;
    [ObservableProperty] bool _hasManyAddresses;
    [ObservableProperty] bool _canStart;
    [ObservableProperty] bool _hasTransfers;
    [ObservableProperty] bool _hasHistory;
    [ObservableProperty] bool _hasChoices;
    [ObservableProperty] bool _hasSharedTexts;
    [ObservableProperty] bool _hasSharedContent;
    [ObservableProperty] bool _canExtend;

    // cloudflared & SSH tool state
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsCloudflaredDownload))] bool _cloudflaredAvailable;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsCloudflaredDownload))] bool _cloudflaredDownloading;
    [ObservableProperty] int _cloudflaredDownloadPercent;
    [ObservableProperty] string _cloudflaredStatus = "";
    [ObservableProperty] bool _sshAvailable;

    // Dynamic Island Pill & Compact indicator
    [ObservableProperty] bool _showPillIndicator;
    [ObservableProperty] string _pillBadgeText = "";
    [ObservableProperty] string _pillDotBrushKey = "SuccessBrush";
    [ObservableProperty] string _pillToolTip = "";

    // Dynamic Island TransferGlance (5-second toast)
    [ObservableProperty] bool _hasGlance;
    [ObservableProperty] GlancePriority _glancePriority = GlancePriority.Default;
    [ObservableProperty] string _glanceTitle = "";
    [ObservableProperty] string _glanceMeta = "";
    [ObservableProperty] string _glanceGlyph = "\uE896";
    [ObservableProperty] string _glanceFilePath = "";
    [ObservableProperty] string _glanceTextContent = "";
    [ObservableProperty] bool _glanceHasFile;
    [ObservableProperty] bool _glanceIsText;

    public bool IsIdle => !IsActive;
    public bool IsLanMode => Mode == TransferMode.Lan;
    public bool IsTunnelMode => Mode == TransferMode.Tunnel;
    public bool CanSwitchMode => !IsActive && !IsStarting;
    public string ModeLabel => Loc.T(Mode == TransferMode.Tunnel ? "transfer.mode_tunnel" : "transfer.mode_lan");
    public string RemoveTextTip => Loc.T("transfer.remove_text");
    public string RemoveFileTip => Loc.T("transfer.remove_file");
    public string OpenFileTip => Loc.T("transfer.open_file");
    public string OpenFolderTip => Loc.T("transfer.open_folder");
    public string CopyItemTip => Loc.T("transfer.copy_item");

    public void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(RemoveTextTip));
        OnPropertyChanged(nameof(RemoveFileTip));
        OnPropertyChanged(nameof(OpenFileTip));
        OnPropertyChanged(nameof(OpenFolderTip));
        OnPropertyChanged(nameof(CopyItemTip));
    }
    public bool NeedsCloudflaredDownload => IsTunnelMode && TunnelProvider != TunnelProviderPreference.LocalhostRunOnly && !CloudflaredAvailable && !CloudflaredDownloading;
}
