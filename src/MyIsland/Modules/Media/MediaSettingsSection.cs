using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

internal static class MediaSettingsSection
{
    static readonly (LyricsBarMode Mode, string Label, string ShortLabel, string Tip)[] LyricsBarModes =
    [
        (LyricsBarMode.OnlyWhenLyricsFound, "Chỉ khi có lời đồng bộ (Mặc định)", "Khi có lời",
            "Chỉ hiện dải bên dưới khi tìm thấy lời bài hát đồng bộ (LRC); tự động ẩn khi mở video YouTube hoặc bài hát không có lời."),
        (LyricsBarMode.AlwaysWithFallback, "Luôn hiện (kèm Tên bài hát · Ca sĩ)", "Luôn hiện",
            "Hiện lời đồng bộ nếu có, nếu không có thì hiện Tên bài hát · Ca sĩ."),
        (LyricsBarMode.Off, "Tắt hẳn", "Tắt",
            "Tắt hoàn toàn dải hiển thị lời bài hát bên dưới thanh nổi."),
    ];

    public static FrameworkElement Create(MediaModule module, MediaSettings cfg)
    {
        var page = UiKit.Page("Now playing");
        page.Children.Add(UiKit.SettingsIntro("Configure synchronized lyrics and how media appears in the collapsed pill."));

        var lyricsBarCombo = CreateLyricsBarModeCombo(cfg, module.SaveSettings);

        var rows = new List<FrameworkElement>
        {
            UiKit.SettingsRow("Dải lời bài hát bên dưới thanh nổi",
                "Chỉ hiện khi có lời đồng bộ (tự ẩn khi mở YouTube/không có lời), luôn hiện kèm tên bài hát dự phòng, hoặc tắt hẳn.",
                lyricsBarCombo),
            UiKit.SettingsRow("Show lyrics in pill",
                "Display the active synced lyric line in place of the track title on the left of the collapsed pill.",
                UiKit.Toggle(cfg.ShowLyricsInPill, on => { cfg.ShowLyricsInPill = on; module.SaveSettings(); })),
            UiKit.SettingsRow("Fetch lyrics online",
                "Look up lyrics from lrclib.net when not found in %LocalAppData%\\MyIsland\\lyrics\\*.lrc.",
                UiKit.Toggle(cfg.OnlineLyricsEnabled, on => { cfg.OnlineLyricsEnabled = on; module.SaveSettings(); })),
            UiKit.SettingsRow("Cho phép dùng phụ đề tự động của YouTube khi không có lời",
                "Khi không tìm thấy lời chuẩn hoặc phụ đề thủ công trên YouTube, thử dùng phụ đề tự động (tắt mặc định để tránh sai chữ).",
                UiKit.Toggle(cfg.AllowYouTubeAutoCaptions, on => { cfg.AllowYouTubeAutoCaptions = on; module.SaveSettings(); })),
        };
        page.Children.Add(UiKit.SettingsGroup(rows, "Lyrics"));
        return page;
    }

    internal static ComboBox CreateLyricsBarModeCombo(MediaSettings cfg, Action save)
    {
        var combo = new ComboBox { Width = 260 };
        AutomationProperties.SetAutomationId(combo, "media-lyrics-bar-mode");
        foreach (var (_, label, _, _) in LyricsBarModes)
            combo.Items.Add(label);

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

        foreach (var (mode, _, shortLabel, tip) in LyricsBarModes)
        {
            var m = mode;
            var rb = new RadioButton
            {
                Style = (Style)Application.Current.FindResource("SegmentButton"),
                Content = shortLabel,
                ToolTip = tip,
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
