using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Ai;

public partial class AiTab : UserControl
{
    readonly IShell _shell;
    IDisposable? _hold;

    public AiTab(IShell shell)
    {
        _shell = shell;
        InitializeComponent();
        UiKit.Localize(this, () =>
        {
            UsageHeader.Text = Loc.T("ai.usage");
            AppsHeader.Text = Loc.T("ai.apps");
            SettingsBtn.ToolTip = Loc.T("ai.settings_tip");
            AutomationProperties.SetName(SettingsBtn, Loc.T("ai.settings_tip"));
            RefreshBtn.ToolTip = Loc.T("ai.refresh_tip");
            AutomationProperties.SetName(RefreshBtn, Loc.T("ai.refresh_name"));
            ScanBtn.ToolTip = Loc.T("ai.scan_tip");
            AutomationProperties.SetName(ScanBtn, Loc.T("ai.scan_name"));
            ClaudeDisabledText.Text = CodexDisabledText.Text = Loc.T("ai.disabled_in_settings");
            Tag = Loc.T("ai.account_tip");
        });
    }

    // Popups are their own window: keep the panel open while the pointer is over them.
    void OnPopupOpened(object? sender, EventArgs e) => _hold ??= _shell.HoldOpen();
    void OnPopupClosed(object? sender, EventArgs e) { _hold?.Dispose(); _hold = null; }
}
