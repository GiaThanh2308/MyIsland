using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Shell;

namespace MyIsland.Modules.FileTray;

public partial class FileTrayCard : UserControl
{
    readonly IShell _shell;

    public FileTrayCard(IShell shell)
    {
        _shell = shell;
        InitializeComponent();
    }

    void OnClick(object sender, MouseButtonEventArgs e)
    {
        _shell.SelectTab("files");
    }
}
