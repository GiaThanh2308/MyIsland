using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

/// <summary>Pill, glance and game bar views of the Media module. Built in code: no XAML parse on the cold start path.</summary>
internal static class MediaSegments
{
    const string NoteGlyph = "";

    /// <summary>Pill, left cluster: artwork tile, title (or 1-line synced lyric when enabled), artist. Collapsed without a session.</summary>
    public static FrameworkElement Pill(MediaState m)
    {
        var glyph = UiKit.Glyph(NoteGlyph, 11);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var placeholder = new Border { CornerRadius = new CornerRadius(6), Child = glyph };
        placeholder.SetResourceReference(Border.BackgroundProperty, "ControlHoverBrush");
        var art = new ImageBrush { Stretch = Stretch.UniformToFill };
        UiKit.Bind(art, ImageBrush.ImageSourceProperty, m, nameof(MediaState.Artwork));
        var tile = new Grid { Width = 22, Height = 22 };
        tile.Children.Add(placeholder);
        tile.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = art });

        var title = new TextBlock { FontWeight = FontWeights.SemiBold, MaxWidth = 112, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        UiKit.Bind(title, TextBlock.TextProperty, m, nameof(MediaState.PillTitleText));
        var artist = new TextBlock { MaxWidth = 72, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        artist.SetResourceReference(TextBlock.ForegroundProperty, "PillSecondaryBrush");
        UiKit.Bind(artist, TextBlock.TextProperty, m, nameof(MediaState.Artist));

        void SyncPillSlots()
        {
            var lyric = m.ShowPillLyrics;
            var showTitle = m.ShowPillTitle;
            var showArtist = m.ShowPillArtist;
            title.MaxWidth = lyric ? 180 : 112;
            title.Visibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
            artist.Visibility = showArtist ? Visibility.Visible : Visibility.Collapsed;
            artist.Margin = new Thickness(showTitle ? 6 : 8, 0, 0, 0);
        }
        m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MediaState.ShowPillLyrics) or nameof(MediaState.ShowPillTitle) or nameof(MediaState.ShowPillArtist))
                SyncPillSlots();
        };
        SyncPillSlots();

        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(tile);
        p.Children.Add(title);
        p.Children.Add(artist);
        return UiKit.BindVisible(p, m, nameof(MediaState.HasSession));
    }

    /// <summary>Compact Dynamic Island pill (left): configurable music visualizer when playing + optional truncated song title.</summary>
    public static FrameworkElement Compact(MediaState m, GeneralSettings? gs = null)
    {
        var vis = MusicVisualizer.Create(m, gs ?? new GeneralSettings());

        var title = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 175,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(title, TextBlock.TextProperty, m, nameof(MediaState.Title));

        void SyncCompactSlots()
        {
            var showTitle = m.ShowCompactTitle;
            title.Visibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
            vis.Margin = new Thickness(0, 0, showTitle ? 8 : 0, 0);
        }
        m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MediaState.ShowCompactTitle)) SyncCompactSlots();
        };
        SyncCompactSlots();

        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(vis);
        p.Children.Add(title);
        return UiKit.BindVisible(p, m, nameof(MediaState.HasSession));
    }

    /// <summary>Glance strip: accent note glyph and active synced lyric (or "Title  ·  Artist" fallback according to <see cref="LyricsBarMode"/>).</summary>
    public static FrameworkElement Glance(MediaState m)
    {
        var glyph = UiKit.Glyph(NoteGlyph, 11, "AccentBrush");
        glyph.VerticalAlignment = VerticalAlignment.Center;
        glyph.Margin = new Thickness(0, 0, 7, 0);
        var text = new TextBlock { FontSize = 11, MaxWidth = 340, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        UiKit.Bind(text, TextBlock.TextProperty, m, nameof(MediaState.GlanceBarText));
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(glyph);
        p.Children.Add(text);
        return UiKit.BindVisible(p, m, nameof(MediaState.ShowGlanceBar));
    }

    /// <summary>Game bar: the same text line, no artwork. Font size comes from the bar.</summary>
    public static FrameworkElement Game(MediaState m)
    {
        var t = new TextBlock { FontWeight = FontWeights.SemiBold, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        UiKit.Bind(t, TextBlock.TextProperty, m, nameof(MediaState.NowPlayingText));
        return UiKit.BindVisible(t, m, nameof(MediaState.IsNowPlaying));
    }

    /// <summary>Game bar lyrics strip: slim single-line synced lyric tucked below the game bar. Collapsed when paused or no synced lyric exists.</summary>
    public static FrameworkElement GameLyrics(MediaState m)
    {
        var glyph = UiKit.Glyph(NoteGlyph, 10, "AccentBrush");
        glyph.VerticalAlignment = VerticalAlignment.Center;
        glyph.Margin = new Thickness(0, 0, 6, 0);
        var text = new TextBlock
        {
            FontWeight = FontWeights.Medium,
            MaxWidth = 380,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiKit.Bind(text, TextBlock.TextProperty, m, nameof(MediaState.CurrentLyricLine));
        var p = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        p.Children.Add(glyph);
        p.Children.Add(text);
        return UiKit.BindVisible(p, m, nameof(MediaState.HasSyncedLyricLine));
    }
}
