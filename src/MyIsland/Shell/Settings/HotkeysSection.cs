using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Shell.Settings;

/// <summary>Settings page: every shortcut the shell and the modules declared in <see cref="Shortcuts"/>, each with a recorder.</summary>
public static class HotkeysSection
{
    public static FrameworkElement Create(Shortcuts keys)
    {
        var page = UiKit.Page(Loc.T("settings.hotkeys.title"));
        var intro = UiKit.Text(Loc.T("settings.hotkeys.intro"));
        intro.Margin = new Thickness(0, -4, 0, 16);
        page.Children.Add(intro);

        var refresh = new List<Action>();
        ShortcutGroup? group = null;
        foreach (var s in keys.Items)
        {
            if (s.Group != group && (group = s.Group) is not null)
            {
                var title = UiKit.Text(group.Title, "Title");
                title.Margin = new Thickness(0, 8, 0, 4);
                page.Children.Add(title);
                var hint = UiKit.Text(group.Hint);
                hint.Margin = new Thickness(0, 0, 0, 12);
                page.Children.Add(hint);
            }
            var (row, update) = Recorder(keys, s);
            page.Children.Add(UiKit.Row(s.Title, s.Hint.Length > 0 ? s.Hint : null, row));
            refresh.Add(update);
        }
        void Refresh() { foreach (var r in refresh) r(); }
        // Subscribe only while the page is in the tree: the settings window is recreated on every open.
        page.Loaded += (_, _) => { keys.Changed += Refresh; Refresh(); };
        page.Unloaded += (_, _) => { keys.Changed -= Refresh; keys.Suspended = false; };
        return page;
    }

    /// <summary>A read-only box that turns the next Ctrl/Alt chord into a gesture string. Global hotkeys are suspended while it has focus.</summary>
    static (FrameworkElement, Action) Recorder(Shortcuts keys, Shortcut s)
    {
        var box = new TextBox
        {
            Width = 180, IsReadOnly = true, IsReadOnlyCaretVisible = false, TextAlignment = TextAlignment.Center,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12, Cursor = Cursors.Arrow, ToolTip = Loc.T("settings.hotkeys.box_tip"),
        };
        var note = new TextBlock { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        note.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        var reset = new Button { Style = (Style)Application.Current.FindResource("IconButton"), Content = Glyphs.Refresh, Margin = new Thickness(4, 0, -6, 0) };
        string clash = ""; // "Used by ...": stays until the next attempt

        void Update()
        {
            if (!box.IsKeyboardFocused) box.Text = s.Gesture.Length > 0 ? s.Gesture : Loc.T("settings.hotkeys.none");
            var hidden = clash.Length == 0 && s.Group is not null && !s.Enabled && s.Gesture.Length > 0;
            note.Text = clash.Length > 0 ? clash : s.UsedBy is { } user ? Loc.F("settings.hotkeys.used_by", user.Title) : s.Taken ? Loc.T("settings.hotkeys.taken") : hidden ? Loc.T("settings.hotkeys.hidden") : "";
            note.SetResourceReference(TextBlock.ForegroundProperty, hidden ? "TextSecondaryBrush" : "DangerBrush");
            reset.ToolTip = s.Default.Length > 0 ? Loc.F("settings.hotkeys.reset_tip", s.Default) : Loc.T("settings.hotkeys.off_tip");
            reset.Visibility = s.Gesture == s.Default ? Visibility.Hidden : Visibility.Visible;
        }
        void Set(string gesture)
        {
            clash = keys.Set(s, gesture) is { } other ? Loc.F("settings.hotkeys.used_by", other.Title) : "";
            Update();
        }

        reset.Click += (_, _) => Set(s.Default);
        box.GotKeyboardFocus += (_, _) => { keys.Suspended = true; clash = ""; box.Text = Loc.T("settings.hotkeys.press"); };
        box.LostKeyboardFocus += (_, _) => { keys.Suspended = false; Update(); }; // re-registers and refreshes the "taken" notes
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            switch (Read(e, out var gesture))
            {
                case Chord.Incomplete: return;
                case Chord.Clear: Set(""); break;
                case Chord.NeedsModifier: box.Text = Loc.T("settings.hotkeys.needs_mod"); return;
                case Chord.Unsupported: box.Text = Loc.T("settings.hotkeys.unsupported"); return;
                case Chord.Gesture: if (gesture != s.Gesture) Set(gesture); break;
            }
            Keyboard.ClearFocus();
        };

        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(note);
        p.Children.Add(box);
        p.Children.Add(reset);
        Update();
        return (p, Update);
    }

    /// <summary>What a key press means to a shortcut recorder. Shared with the welcome tour, so both follow the same rules.</summary>
    public enum Chord { Incomplete, Cancel, Clear, NeedsModifier, Unsupported, Gesture }

    /// <summary>Reads one key press: a modifier alone is incomplete, Esc cancels, Backspace or Delete turns the shortcut off, and a gesture
    /// needs Ctrl or Alt. <paramref name="gesture"/> is in KeyGestureConverter syntax ("Ctrl+Alt+N").</summary>
    public static Chord Read(KeyEventArgs e, out string gesture)
    {
        gesture = "";
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.DeadCharProcessed or Key.ImeProcessed) return Chord.Incomplete;
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None && key is Key.Escape) return Chord.Cancel;
        if (mods == ModifierKeys.None && key is Key.Back or Key.Delete) return Chord.Clear;
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) return Chord.NeedsModifier;
        try { gesture = new KeyGestureConverter().ConvertToInvariantString(new KeyGesture(key, mods)) ?? ""; }
        catch { return Chord.Unsupported; }
        return gesture.Length > 0 ? Chord.Gesture : Chord.Unsupported;
    }
}
