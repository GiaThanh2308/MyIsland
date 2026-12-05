using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MyIsland.Modules.Ai;

/// <summary>Observable model for the AI module: detected apps, slot bindings and per-provider usage. UI thread only.</summary>
public sealed partial class AiState : ObservableObject
{
    /// <summary>Every detected and custom app.</summary>
    public ObservableCollection<AiAppItem> Apps { get; } = new();
    /// <summary>Apps bound to a slot 1..6, ordered by slot.</summary>
    public ObservableCollection<AiAppItem> Slotted { get; } = new();
    /// <summary>Enabled usage providers (for the Home Usage card).</summary>
    public ObservableCollection<AiProviderItem> Providers { get; } = new();
    /// <summary>All Antigravity model quotas (live or cached) for Settings pickers and tooltips.</summary>
    public ObservableCollection<AiWindowItem> AntigravityModels { get; } = new();
    /// <summary>Up to 2 Antigravity quota lines shown on the Google Antigravity card.</summary>
    public ObservableCollection<AiWindowItem> AntigravityWindows { get; } = new();

    [ObservableProperty] private AiProviderItem? _claudeProviderItem;
    [ObservableProperty] private AiProviderItem? _codexProviderItem;
    [ObservableProperty] private bool _claudeEnabled = true;
    [ObservableProperty] private bool _codexEnabled = true;

    [ObservableProperty] private bool _hasApps;
    [ObservableProperty] private bool _noApps;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _appsEmptyText = "Looking for AI apps...";
    [ObservableProperty] private bool _hasProviders;
    [ObservableProperty] private bool _noProviders;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string _lastUpdatedText = "";
    [ObservableProperty] private string _hotkeyWarning = "";

    [ObservableProperty] private bool _hasAntigravityStatus;
    [ObservableProperty] private bool _antigravityRunning;
    [ObservableProperty] private bool _hasAntigravityQuota;
    [ObservableProperty] private bool _noAntigravityQuota = true;
    [ObservableProperty] private bool _antigravityIsCached;
    [ObservableProperty] private string _antigravityBadgeText = "";
    [ObservableProperty] private string _antigravityBadgeTooltip = "";
    [ObservableProperty] private string _antigravityPlan = "";
    [ObservableProperty] private bool _hasAntigravityPlan;
    [ObservableProperty] private string _antigravityUpdatedText = "";
    [ObservableProperty] private string _antigravityWaitTitle = "";
    [ObservableProperty] private string _antigravityWaitDetail = "";
    [ObservableProperty] private string _antigravityTooltip = "";

    public string UnavailableLabel => MyIsland.Core.Loc.T("ai.unavailable");
    public string CheckingLabel => MyIsland.Core.Loc.T("ai.checking");
    public void RefreshLabels()
    {
        OnPropertyChanged(nameof(UnavailableLabel));
        OnPropertyChanged(nameof(CheckingLabel));
    }

    public ICommand? RefreshCommand { get; set; }
    public ICommand? LaunchCommand { get; set; }
    public ICommand? RescanCommand { get; set; }
    public ICommand? OpenSettingsCommand { get; set; }
}
