using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using MyIsland.Shell;
using MyIsland.Shell.Settings;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

internal static class CaptureSettingsSection
{
    public static FrameworkElement Create(CaptureModule module, CaptureSettings cfg, CaptureState st, Shortcuts shortcuts, Shortcut screenshotKey, Shortcut recordKey)
    {
        var page = UiKit.Page("Capture & Screen Recording");
        page.Children.Add(UiKit.SettingsIntro("Cấu hình phím tắt chụp ảnh, chất lượng quay MP4 H.264/AAC (Media Foundation), âm thanh WASAPI và thư mục lưu."));

        // 1. Hotkeys group (synced with Settings -> Hotkeys + conflict checking)
        var (shotRec, shotRefresh) = HotkeyBox(shortcuts, screenshotKey);
        var (recRec, recRefresh) = HotkeyBox(shortcuts, recordKey);
        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Chụp vùng màn hình", "Phím tắt toàn cục mở lớp phủ chọn vùng & chú thích nhanh.", shotRec),
            UiKit.SettingsRow("Bắt đầu / Dừng quay", "Phím tắt toàn cục bắt đầu hoặc dừng quay toàn màn hình.", recRec),
        ], title: "Phím tắt"));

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
        qualBox.Items.Add("Chuẩn");
        qualBox.Items.Add("Cao");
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
            UiKit.SettingsRow("Tốc độ khung hình (FPS)", "60 fps mượt hơn khi quay chuyển động nhanh.", fpsBox),
            UiKit.SettingsRow("Chất lượng video", "Chuẩn (bitrate cân bằng) hoặc Cao (nét hơn, tệp lớn hơn).", qualBox),
            UiKit.SettingsRow("Ghi con trỏ chuột", "Hiển thị con trỏ chuột trong video quay màn hình.", cursorToggle),
            UiKit.SettingsRow("Đếm ngược 3-2-1", "Đếm ngược ngắn trên Dynamic Island trước khi bắt đầu ghi.", countdownToggle),
            UiKit.SettingsRow("Ẩn MyIsland khỏi video quay", "Áp dụng WDA_EXCLUDEFROMCAPTURE để thanh nổi & viền quay không lọt vào video.", excludeToggle),
        ], title: "Quay màn hình (MP4 H.264)"));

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
            UiKit.SettingsRow("Âm thanh hệ thống (Loopback)", "Ghi lại âm thanh phát ra từ Windows qua WASAPI Loopback.", sysAudioToggle),
            UiKit.SettingsRow("Microphone", "Ghi âm từ micro mặc định và trộn sạch vào track AAC.", micAudioToggle),
        ], title: "Âm thanh (WASAPI)"));

        // 4. Output folders group
        var shotDirRow = FolderPickerRow(
            "Thư mục ảnh chụp",
            () => cfg.ResolveScreenshotsDir(),
            dir => { cfg.ScreenshotsDir = dir; module.SaveSettings(); });

        var videoDirRow = FolderPickerRow(
            "Thư mục video quay",
            () => cfg.ResolveVideosDir(),
            dir => { cfg.VideosDir = dir; module.SaveSettings(); });

        page.Children.Add(UiKit.SettingsGroup(
        [
            shotDirRow,
            videoDirRow,
        ], title: "Thư mục lưu trữ"));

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

        var pickBtn = new Button { Content = "Chọn...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
        AutomationProperties.SetName(pickBtn, $"Chọn {label}");
        pickBtn.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = $"Chọn {label}",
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
            ToolTip = $"Mở {label}",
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
            ToolTip = "Nhấp vào đây rồi nhấn tổ hợp phím mới (Esc để hủy, Backspace để tắt)",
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
            if (!box.IsKeyboardFocused) box.Text = s.Gesture.Length > 0 ? s.Gesture : "None";
            note.Text = clash.Length > 0 ? clash : s.UsedBy is { } u ? $"Trùng với {u.Title}" : s.Taken ? "Đang bị ứng dụng khác dùng" : "";
            reset.ToolTip = s.Default.Length > 0 ? $"Khôi phục {s.Default}" : "Tắt phím tắt";
            reset.Visibility = s.Gesture == s.Default ? Visibility.Hidden : Visibility.Visible;
        }
        void Set(string gesture)
        {
            clash = keys.Set(s, gesture) is { } other ? $"Trùng với {other.Title}" : "";
            Update();
        }

        reset.Click += (_, _) => Set(s.Default);
        box.GotKeyboardFocus += (_, _) => { keys.Suspended = true; clash = ""; box.Text = "Nhấn phím tắt..."; };
        box.LostKeyboardFocus += (_, _) => { keys.Suspended = false; Update(); };
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            switch (HotkeysSection.Read(e, out var gesture))
            {
                case HotkeysSection.Chord.Incomplete: return;
                case HotkeysSection.Chord.Clear: Set(""); break;
                case HotkeysSection.Chord.NeedsModifier: box.Text = "Cần Ctrl hoặc Alt"; return;
                case HotkeysSection.Chord.Unsupported: box.Text = "Không hỗ trợ"; return;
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
