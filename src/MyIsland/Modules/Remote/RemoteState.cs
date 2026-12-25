using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MyIsland.Modules.Remote;

public sealed class RemoteDeviceViewItem
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string ScopesText { get; init; }
    public required string MetaText { get; init; }
    public required bool IsRevoked { get; init; }
}

public sealed class RemoteWhitelistViewItem
{
    public required string RootId { get; init; }
    public required string Label { get; init; }
    public required string Path { get; init; }
}

public sealed class RemoteProjectViewItem
{
    public required string ProjectId { get; init; }
    public required string Alias { get; init; }
    public required string Path { get; init; }
    public required string ProvidersText { get; init; }
}

public sealed class RemoteTransferViewItem
{
    public required string Glyph { get; init; }
    public required string Name { get; init; }
    public required string MetaText { get; init; }
}

/// <summary>Observable state for the Remote Companion Settings UI. Updated on the UI thread only.</summary>
public sealed partial class RemoteState : ObservableObject
{
    [ObservableProperty] bool _isRunning;
    [ObservableProperty] string _statusText = "Stopped";
    [ObservableProperty] string _bindSummary = "127.0.0.1:47831";
    [ObservableProperty] string _errorText = "";
    [ObservableProperty] bool _hasError;
    [ObservableProperty] bool _isPairingOpen;
    [ObservableProperty] string _pairingUrl = "";
    [ObservableProperty] string _pairingExpiresText = "";
    [ObservableProperty] ImageSource? _pairingQrImage;
    [ObservableProperty] bool _hasDevices;
    [ObservableProperty] bool _hasWhitelist;
    [ObservableProperty] bool _hasProjects;
    [ObservableProperty] bool _hasTransfers;
    [ObservableProperty] int _activeSessionRuns;
    [ObservableProperty] string _tailscaleHint = "No Tailscale IP detected";

    public ObservableCollection<RemoteDeviceViewItem> Devices { get; } = [];
    public ObservableCollection<RemoteWhitelistViewItem> Whitelist { get; } = [];
    public ObservableCollection<RemoteProjectViewItem> Projects { get; } = [];
    public ObservableCollection<RemoteTransferViewItem> Transfers { get; } = [];
    public ObservableCollection<string> DetectedTailscaleIps { get; } = [];
}
