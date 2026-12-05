using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Clipboard;

public partial class ClipboardTab : UserControl
{
    readonly ClipboardModule _module;
    readonly ClipboardState _state;

    internal ClipboardTab(ClipboardModule module, ClipboardState state)
    {
        _module = module;
        _state = state;
        InitializeComponent();
        DataContext = state;
        UiKit.Localize(this, ApplyLocalization);
    }

    void ApplyLocalization()
    {
        SearchHint.Text = Loc.T("clipboard.search_hint");
        AutomationProperties.SetName(SearchBox, Loc.T("clipboard.search_name"));
        PlainToggleBtn.ToolTip = Loc.T("clipboard.plain_toggle_tip");
        AutomationProperties.SetName(PlainToggleBtn, Loc.T("clipboard.plain_toggle_name"));
        ClearBtn.Content = Loc.T("clipboard.clear_btn");
        ClearBtn.ToolTip = Loc.T("clipboard.clear_tip");
        AutomationProperties.SetName(ClearBtn, Loc.T("clipboard.clear_tip"));

        FilterAllBtn.Content = Loc.T("clipboard.filter.all");
        FilterTextBtn.Content = Loc.T("clipboard.filter.text");
        FilterImagesBtn.Content = Loc.T("clipboard.filter.images");
        FilterPathsBtn.Content = Loc.T("clipboard.filter.paths");

        UnavailableTitle.Text = Loc.T("clipboard.unavail_title");
        UnavailableDesc.Text = Loc.T("clipboard.unavail_desc");

        foreach (var entry in _state.Entries)
            entry.RefreshLocalizedProperties();
        _state.Recount();
    }

    static ClipEntry? Entry(object sender) => (sender as FrameworkElement)?.DataContext as ClipEntry;

    void OnFilter(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<ClipFilter>(tag, out var f)) _state.Filter = f;
    }

    void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (Entry(sender) is { } en) _module.PasteIntoLastWindow(en, _state.PlainTextMode);
    }

    void OnRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border b && Entry(b) is { } en) b.ContextMenu ??= _module.RowMenu(en);
    }

    void OnCopy(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Entry(sender) is { } en) _module.CopyAgain(en);
    }

    void OnPastePlain(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Entry(sender) is { } en) _module.PasteIntoLastWindow(en, plainText: true);
    }

    void OnPin(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Entry(sender) is { } en) _module.TogglePin(en);
    }

    void OnRemove(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Entry(sender) is { } en) _module.Remove(en);
    }

    void OnClear(object sender, RoutedEventArgs e) => _module.Clear();
}
