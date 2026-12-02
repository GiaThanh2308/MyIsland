using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MyIsland.Shell;

namespace MyIsland.Modules.Notes;

public partial class NoteCard : UserControl
{
    readonly NoteState _s;
    readonly IShell? _shell;

    public NoteCard(NoteState state, IShell? shell = null)
    {
        _s = state;
        _shell = shell;
        DataContext = state;
        InitializeComponent();
        _s.PropertyChanged += OnChanged;
        Box.IsKeyboardFocusedChanged += (_, _) => Update();
        Update();
    }

    void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NoteState.NoteText) or nameof(NoteState.NoteWordsText) or nameof(NoteState.NoteDateText)) Update();
    }

    void Update()
    {
        Hint.Visibility = _s.NoteText.Length == 0 && !Box.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
        Meta.Text = $"{_s.NoteDateText} · {_s.NoteWordsText}";
    }

    void OnOpenNotesTab(object sender, RoutedEventArgs e) => _shell?.SelectTab(NoteModule.TabId);
}
