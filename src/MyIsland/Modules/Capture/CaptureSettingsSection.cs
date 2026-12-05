using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Shell.Settings;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

internal static class CaptureSettingsSection
{
    public static FrameworkElement Create(CaptureModule module, CaptureSettings cfg, CaptureState st, Shortcuts shortcuts, Shortcut screenshotKey, Shortcut recordKey)
    {
        var page = UiKit.Page(Loc.T("settings.capture.title"));
        page.Children.Add(UiKit.SettingsIntro(Loc.T("settings.capture.intro")));

        // 1. Hotkeys group (synced with Settings -> Hotkeys + conflict checking)
        var (shotRec, shotRefresh) = HotkeyBox(shortcuts, screenshotKey);
        var (recRec, recRefresh) = HotkeyBox(shortcuts, recordKey);
        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.capture.key_region"), Loc.T("settings.capture.key_region_hint"), shotRec),
            UiKit.SettingsRow(Loc.T("settings.capture.key_record"), Loc.T("settings.capture.key_record_hint"), recRec),
        ], title: Loc.T("settings.capture.group_keys")));

        void RefreshKeys() { shotRefresh(); recRefresh(); }
        page.Loaded += (_, _) => { shortcuts.Changed += RefreshKeys; RefreshKeys(); };
        page.Unloaded += (_, _) => { shortcuts.Changed -= RefreshKeys; shortcuts.Suspended = false; };

        // 2. Video & Overlay group
        var fpsBox = new ComboBox { Width = 140 };
        fpsBox.Items.Add("30 fps");
        fpsBox.Items.Add("60 fps");
        fpsBox.SelectedIndex = cfg.EffectiveFps >= 60 ? 1 : 0;
        fpsBox.SelectionChanged += (_, _) =>
        {
            cfg.Fps = fpsBox.SelectedIndex == 1 ? 60 : 30;
            module.SaveSettings();
        };

        var qualBox = new ComboBox { Width = 140 };
        qualBox.Items.Add(Loc.T("settings.capture.quality_std"));
        qualBox.Items.Add(Loc.T("settings.capture.quality_high"));
        qualBox.SelectedIndex = cfg.Quality == VideoQuality.High ? 1 : 0;
        qualBox.SelectionChanged += (_, _) =>
        {
            cfg.Quality = qualBox.SelectedIndex == 1 ? VideoQuality.High : VideoQuality.Standard;
            module.SaveSettings();
        };

        var cursorToggle = UiKit.Toggle(cfg.RecordCursor, v => { cfg.RecordCursor = v; module.SaveSettings(); });
        var countdownToggle = UiKit.Toggle(cfg.CountdownEnabled, v => { cfg.CountdownEnabled = v; module.SaveSettings(); });
        var excludeToggle = UiKit.Toggle(cfg.ExcludeMyIslandFromCapture, v =>
        {
            cfg.ExcludeMyIslandFromCapture = v;
            module.SaveSettings();
        });

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.capture.fps"), Loc.T("settings.capture.fps_hint"), fpsBox),
            UiKit.SettingsRow(Loc.T("settings.capture.quality"), Loc.T("settings.capture.quality_hint"), qualBox),
            UiKit.SettingsRow(Loc.T("settings.capture.cursor"), Loc.T("settings.capture.cursor_hint"), cursorToggle),
            UiKit.SettingsRow(Loc.T("settings.capture.countdown"), Loc.T("settings.capture.countdown_hint"), countdownToggle),
            UiKit.SettingsRow(Loc.T("settings.capture.exclude"), Loc.T("settings.capture.exclude_hint"), excludeToggle),
        ], title: Loc.T("settings.capture.group_video")));

        // 3. Audio group
        var sysAudioToggle = UiKit.Toggle(cfg.SystemAudioEnabled, v =>
        {
            cfg.SystemAudioEnabled = v;
            st.SystemAudioEnabled = v;
            module.SaveSettings();
        });
        var micAudioToggle = UiKit.Toggle(cfg.MicAudioEnabled, v =>
        {
            cfg.MicAudioEnabled = v;
            st.MicAudioEnabled = v;
            module.SaveSettings();
        });

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.capture.sys_audio"), Loc.T("settings.capture.sys_audio_hint"), sysAudioToggle),
            UiKit.SettingsRow(Loc.T("settings.capture.mic_audio"), Loc.T("settings.capture.mic_audio_hint"), micAudioToggle),
        ], title: Loc.T("settings.capture.group_audio")));

        // 4. Output folders group
        var shotDirRow = FolderPickerRow(
            Loc.T("settings.capture.shots_dir"),
            () => cfg.ResolveScreenshotsDir(),
            dir => { cfg.ScreenshotsDir = dir; module.SaveSettings(); });

        var videoDirRow = FolderPickerRow(
            Loc.T("settings.capture.videos_dir"),
            () => cfg.ResolveVideosDir(),
            dir => { cfg.VideosDir = dir; module.SaveSettings(); });

        page.Children.Add(UiKit.SettingsGroup(
        [
            shotDirRow,
            videoDirRow,
        ], title: Loc.T("settings.capture.group_folders")));

        return page;
    }

    static FrameworkElement FolderPickerRow(string label, Func<string> getDir, Action<string> setDir)
    {
        var pathText = new TextBlock
        {
            Text = getDir(),
            FontSize = 11.5,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        pathText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var pickBtn = new Button { Content = Loc.T("settings.capture.choose_btn"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(pickBtn, Loc.F("settings.capture.choose_title", label));
        pickBtn.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = Loc.F("settings.capture.choose_title", label),
                InitialDirectory = Directory.Exists(getDir()) ? getDir() : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                setDir(dlg.FolderName);
                pathText.Text = getDir();
                pathText.ToolTip = pathText.Text;
            }
        };

        var openBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Folder,
            ToolTip = Loc.F("settings.capture.open_tip", label),
            Width = 28,
            Height = 28,
        };
        openBtn.Click += (_, _) =>
        {
            var dir = getDir();
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            catch { }
        };

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(pathText);
        controls.Children.Add(pickBtn);
        controls.Children.Add(openBtn);
        pathText.ToolTip = pathText.Text;

        return UiKit.SettingsRow(label, null, controls);
    }

    static (FrameworkElement Control, Action Refresh) HotkeyBox(Shortcuts keys, Shortcut s)
    {
        var box = new TextBox
        {
            Width = 150,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            TextAlignment = TextAlignment.Center,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            Cursor = Cursors.Arrow,
            ToolTip = Loc.T("settings.capture.key_tip"),
        };
        AutomationProperties.SetName(box, s.Title);

        var note = new TextBlock { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5 };
        note.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");

        var reset = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Refresh,
            Margin = new Thickness(4, 0, 0, 0),
        };

        string clash = "";
        void Update()
        {
            if (!box.IsKeyboardFocused) box.Text = s.Gesture.Length > 0 ? s.Gesture : Loc.T("settings.hotkeys.none");
            note.Text = clash.Length > 0 ? clash : s.UsedBy is { } u ? Loc.F("settings.capture.key_clash", u.Title) : s.Taken ? Loc.T("settings.capture.key_taken") : "";
            reset.ToolTip = s.Default.Length > 0 ? Loc.F("settings.capture.key_reset_tip", s.Default) : Loc.T("settings.capture.key_off_tip");
            reset.Visibility = s.Gesture == s.Default ? Visibility.Hidden : Visibility.Visible;
        }
        void Set(string gesture)
        {
            clash = keys.Set(s, gesture) is { } other ? Loc.F("settings.capture.key_clash", other.Title) : "";
            Update();
        }

        reset.Click += (_, _) => Set(s.Default);
        box.GotKeyboardFocus += (_, _) => { keys.Suspended = true; clash = ""; box.Text = Loc.T("settings.capture.key_press"); };
        box.LostKeyboardFocus += (_, _) => { keys.Suspended = false; Update(); };
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            switch (HotkeysSection.Read(e, out var gesture))
            {
                case HotkeysSection.Chord.Incomplete: return;
                case HotkeysSection.Chord.Clear: Set(""); break;
                case HotkeysSection.Chord.NeedsModifier: box.Text = Loc.T("settings.capture.key_need_mod"); return;
                case HotkeysSection.Chord.Unsupported: box.Text = Loc.T("settings.capture.key_unsupported"); return;
                case HotkeysSection.Chord.Gesture: if (gesture != s.Gesture) Set(gesture); break;
            }
            Keyboard.ClearFocus();
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(note);
        panel.Children.Add(box);
        panel.Children.Add(reset);
        Update();
        return (panel, Update);
    }
}
