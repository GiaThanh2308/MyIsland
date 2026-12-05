using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

internal static class MediaSettingsSection
{
    static readonly (LyricsBarMode Mode, string LabelKey, string ShortKey, string TipKey)[] LyricsBarModes =
    [
        (LyricsBarMode.OnlyWhenLyricsFound, "settings.media.mode_when_found", "settings.media.mode_when_found_short", "settings.media.mode_when_found_tip"),
        (LyricsBarMode.AlwaysWithFallback, "settings.media.mode_always", "settings.media.mode_always_short", "settings.media.mode_always_tip"),
        (LyricsBarMode.Off, "settings.media.mode_off", "settings.media.mode_off_short", "settings.media.mode_off_tip"),
    ];

    public static FrameworkElement Create(MediaModule module, MediaSettings cfg)
    {
        var page = UiKit.Page(Loc.T("settings.media.title"));
        page.Children.Add(UiKit.SettingsIntro(Loc.T("settings.media.intro")));

        var showTitleToggle = UiKit.Toggle(cfg.ShowTitleInPill, on => { cfg.ShowTitleInPill = on; module.SaveSettings(); });
        AutomationProperties.SetAutomationId(showTitleToggle, "media-show-title-in-pill");
        var showArtistToggle = UiKit.Toggle(cfg.ShowArtistInPill, on => { cfg.ShowArtistInPill = on; module.SaveSettings(); });
        AutomationProperties.SetAutomationId(showArtistToggle, "media-show-artist-in-pill");

        var pillRows = new List<FrameworkElement>
        {
            UiKit.SettingsRow(Loc.T("settings.media.show_title"),
                Loc.T("settings.media.show_title_hint"),
                showTitleToggle),
            UiKit.SettingsRow(Loc.T("settings.media.show_artist"),
                Loc.T("settings.media.show_artist_hint"),
                showArtistToggle),
        };
        page.Children.Add(UiKit.SettingsGroup(pillRows, Loc.T("settings.media.pill_group")));

        var lyricsBarCombo = CreateLyricsBarModeCombo(cfg, module.SaveSettings);

        var rows = new List<FrameworkElement>
        {
            UiKit.SettingsRow(Loc.T("settings.media.lyrics_bar"),
                Loc.T("settings.media.lyrics_bar_hint"),
                lyricsBarCombo),
            UiKit.SettingsRow(Loc.T("settings.media.show_lyrics_pill"),
                Loc.T("settings.media.show_lyrics_pill_hint"),
                UiKit.Toggle(cfg.ShowLyricsInPill, on => { cfg.ShowLyricsInPill = on; module.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.media.fetch_online"),
                Loc.T("settings.media.fetch_online_hint"),
                UiKit.Toggle(cfg.OnlineLyricsEnabled, on => { cfg.OnlineLyricsEnabled = on; module.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.media.yt_auto"),
                Loc.T("settings.media.yt_auto_hint"),
                UiKit.Toggle(cfg.AllowYouTubeAutoCaptions, on => { cfg.AllowYouTubeAutoCaptions = on; module.SaveSettings(); })),
        };
        page.Children.Add(UiKit.SettingsGroup(rows, Loc.T("settings.media.lyrics_group")));
        return page;
    }

    internal static ComboBox CreateLyricsBarModeCombo(MediaSettings cfg, Action save)
    {
        var combo = new ComboBox { Width = 260 };
        AutomationProperties.SetAutomationId(combo, "media-lyrics-bar-mode");
        foreach (var (_, labelKey, _, _) in LyricsBarModes)
            combo.Items.Add(Loc.T(labelKey));

        var syncing = false;
        void Sync()
        {
            syncing = true;
            try
            {
                var idx = Array.FindIndex(LyricsBarModes, x => x.Mode == cfg.LyricsBarMode);
                combo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            finally { syncing = false; }
        }

        combo.SelectionChanged += (_, _) =>
        {
            if (syncing || combo.SelectedIndex < 0 || combo.SelectedIndex >= LyricsBarModes.Length) return;
            var mode = LyricsBarModes[combo.SelectedIndex].Mode;
            if (cfg.LyricsBarMode != mode) cfg.LyricsBarMode = mode;
            save();
        };

        BindLyricsBarMode(combo, cfg, Sync);
        return combo;
    }

    internal static FrameworkElement CreateLyricsBarModeQuickSwitch(MediaSettings cfg, Action save)
    {
        var seg = new StackPanel { Orientation = Orientation.Horizontal };
        var buttons = new List<(LyricsBarMode Mode, RadioButton Button)>(LyricsBarModes.Length);
        var syncing = false;

        foreach (var (mode, _, shortKey, tipKey) in LyricsBarModes)
        {
            var m = mode;
            var rb = new RadioButton
            {
                Style = (Style)Application.Current.FindResource("SegmentButton"),
                Content = Loc.T(shortKey),
                ToolTip = Loc.T(tipKey),
                GroupName = "general-lyrics-bar-mode",
            };
            AutomationProperties.SetAutomationId(rb, "general-lyrics-bar-mode-" + m.ToString().ToLowerInvariant());
            rb.Checked += (_, _) =>
            {
                if (syncing) return;
                if (cfg.LyricsBarMode != m) cfg.LyricsBarMode = m;
                save();
            };
            seg.Children.Add(rb);
            buttons.Add((m, rb));
        }

        var box = new Border { CornerRadius = new CornerRadius(8), Child = seg };
        box.SetResourceReference(Border.BackgroundProperty, "ControlBrush");

        void Sync()
        {
            syncing = true;
            try
            {
                foreach (var (mode, rb) in buttons)
                    rb.IsChecked = cfg.LyricsBarMode == mode;
            }
            finally { syncing = false; }
        }

        BindLyricsBarMode(box, cfg, Sync);
        return box;
    }

    static void BindLyricsBarMode(FrameworkElement host, MediaSettings cfg, Action sync)
    {
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(MediaSettings.LyricsBarMode)) sync();
        };
        var hooked = false;
        host.Loaded += (_, _) =>
        {
            sync();
            if (hooked) return;
            cfg.PropertyChanged += handler;
            hooked = true;
        };
        host.Unloaded += (_, _) =>
        {
            if (!hooked) return;
            cfg.PropertyChanged -= handler;
            hooked = false;
        };
        sync();
    }
}
