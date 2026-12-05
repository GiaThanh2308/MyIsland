using System.Windows;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

/// <summary>Behaviour shared by the tab and the card: empty / unavailable switching, session picker, seek.</summary>
internal static class MediaViews
{
    /// <summary>Shows <paramref name="live"/> while a session exists, otherwise a placeholder: "nothing playing" (also while the first
    /// query is still running) or "unavailable" when the OS media API failed.</summary>
    public static void WireStates(MediaState m, UIElement live, ContentControl host, Func<FrameworkElement> nothing, Func<FrameworkElement> unavailable)
    {
        void Refresh()
        {
            live.Visibility = m.HasSession ? Visibility.Visible : Visibility.Collapsed;
            host.Visibility = m.HasSession ? Visibility.Collapsed : Visibility.Visible;
            host.Content = m.IsAvailable || !m.IsReady ? nothing() : unavailable();
        }
        m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MediaState.HasSession) or nameof(MediaState.IsAvailable) or nameof(MediaState.IsReady)) Refresh();
        };
        UiKit.Localize(host, Refresh);
    }

    public static FrameworkElement Nothing(bool compact) => Placeholder.Create(Glyphs.Music, Loc.T("media.nothing_title"),
        compact ? Loc.T("media.nothing_compact") : Loc.T("media.nothing_full"));

    public static FrameworkElement Unavailable(bool compact) => Placeholder.Create(Glyphs.Warning, Loc.T("media.unavailable_title"),
        compact ? Loc.T("media.unavailable_compact") : Loc.T("media.unavailable_full"));

    /// <summary>Source switcher for choosing a session. Hidden unless more than one session exists.</summary>
    public static void WirePicker(ListBox box, MediaState m)
    {
        var sync = false;
        void Sync()
        {
            sync = true;
            try
            {
                box.Visibility = m.Sessions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                box.SelectedValue = m.SelectedSessionId;
            }
            finally { sync = false; }
        }
        box.ItemsSource = m.Sessions;
        box.SelectedValuePath = nameof(MediaSessionInfo.Id);
        box.SelectionChanged += (_, _) =>
        {
            if (!sync && box.SelectedValue is string id && id != m.SelectedSessionId) m.SelectSessionCommand.Execute(id);
        };
        m.Sessions.CollectionChanged += (_, _) => Sync();
        m.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MediaState.SelectedSessionId)) Sync(); };
        Sync();
    }
}
