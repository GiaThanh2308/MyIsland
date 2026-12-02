using System.Windows;
using System.Windows.Controls;
using MyIsland.Shell;

namespace MyIsland.Modules.Ai;

public partial class AiTab : UserControl
{
    readonly IShell _shell;
    IDisposable? _hold;

    public AiTab(IShell shell)
    {
        _shell = shell;
        InitializeComponent();
    }

    // Popups are their own window: keep the panel open while the pointer is over them.
    void OnPopupOpened(object? sender, EventArgs e) => _hold ??= _shell.HoldOpen();
    void OnPopupClosed(object? sender, EventArgs e) { _hold?.Dispose(); _hold = null; }
}
