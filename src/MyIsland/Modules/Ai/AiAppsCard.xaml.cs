using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Ai;

public partial class AiAppsCard : UserControl
{
    public AiAppsCard()
    {
        InitializeComponent();
        UiKit.Localize(this, () => ScanAgainBtn.Content = Loc.T("ai.scan_again"));
    }
}
