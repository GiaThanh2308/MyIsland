using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Modules.Media;
using MyIsland.Theme;

namespace MyIsland.Shell.Settings;

public static class GeneralSection
{
    public static FrameworkElement Create(GeneralSettings gs, SettingsStore store, IReadOnlyList<SetupCode.Section> share, Action restart, Action resetSpots,
        Action<NotchPositionMode> setNotchPosition)
    {
        var page = UiKit.Page(Loc.T("settings.general.title"));

        // Language selector (English default / Tiếng Việt)
        var langSeg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (lang, label) in new[] { (AppLanguage.English, "English"), (AppLanguage.Vietnamese, "Tiếng Việt") })
        {
            var l = lang;
            var rb = new RadioButton
            {
                Style = (Style)Application.Current.FindResource("SegmentButton"),
                Content = label,
                GroupName = "appLanguage",
                IsChecked = gs.Language == l,
            };
            AutomationProperties.SetAutomationId(rb, "language-" + l.ToString().ToLowerInvariant());
            rb.Checked += (_, _) =>
            {
                if (gs.Language != l) gs.Language = l;
            };
            langSeg.Children.Add(rb);
        }
        var langBox = new Border { CornerRadius = new CornerRadius(8), Child = langSeg };
        langBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        page.Children.Add(UiKit.Row(Loc.T("settings.general.language"), Loc.T("settings.general.language_hint"), langBox));

        var combo = new ComboBox { Width = 260 };
        var mons = Monitors.List();
        for (var i = 0; i < mons.Count; i++) combo.Items.Add(mons[i].Label(i));
        combo.SelectedIndex = Math.Clamp(gs.MonitorIndex, 0, Math.Max(0, mons.Count - 1));
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) gs.MonitorIndex = combo.SelectedIndex; };
        page.Children.Add(UiKit.Row(Loc.T("settings.general.monitor"), Loc.T("settings.general.monitor_hint"), combo));

        // spec/notch-position.md: one spot for every app, or a spot per app; Reset centers it (and forgets the app spots).
        var position = new ComboBox
        {
            Width = 200,
            Items = { Loc.T("settings.general.position_same"), Loc.T("settings.general.position_per_app") },
            SelectedIndex = gs.NotchPosition == NotchPositionMode.PerApp ? 1 : 0
        };
        AutomationProperties.SetAutomationId(position, "notch-position");
        var reset = new Button { Content = Loc.T("settings.general.position_reset"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
        reset.Click += (_, _) => resetSpots();
        var positionControls = new StackPanel { Orientation = Orientation.Horizontal, Children = { position, reset } };
        var positionRow = UiKit.Row(Loc.T("settings.general.position"), "", positionControls);
        page.Children.Add(positionRow);
        void ShowPosition(bool perApp) => UiKit.SetRowHint(positionRow, Loc.T(perApp ? "settings.general.position_hint_per_app" : "settings.general.position_hint_same"));
        ShowPosition(position.SelectedIndex == 1);
        position.SelectionChanged += (_, _) =>
        {
            var perApp = position.SelectedIndex == 1;
            setNotchPosition(perApp ? NotchPositionMode.PerApp : NotchPositionMode.Everywhere);
            ShowPosition(perApp);
        };

        var openOn = new ComboBox
        {
            Width = 160,
            Items = { Loc.T("settings.general.open_on_hover"), Loc.T("settings.general.open_on_click") },
            SelectedIndex = gs.OpenOn == PanelOpenTrigger.Click ? 1 : 0
        };
        AutomationProperties.SetAutomationId(openOn, "open-on");
        page.Children.Add(UiKit.Row(Loc.T("settings.general.open_on"), Loc.T("settings.general.open_on_hint"), openOn));
        var hoverDelay = UiKit.Row(Loc.T("settings.general.hover_delay"), "",
            SliderBox(0, 600, 10, gs.HoverDwellMs, v => gs.HoverDwellMs = v, "ms"));
        page.Children.Add(hoverDelay);
        // Click mode shows only what it uses: a dragged file still waits for the hover delay, and a click outside closes the panel.
        var closeDelay = UiKit.Row(Loc.T("settings.general.close_delay"), Loc.T("settings.general.close_delay_hint"),
            SliderBox(100, 1500, 50, gs.LeaveDelayMs, v => gs.LeaveDelayMs = v, "ms"));
        page.Children.Add(closeDelay);
        void ShowTrigger(bool click)
        {
            UiKit.SetRowHint(hoverDelay, Loc.T(click ? "settings.general.hover_delay_click" : "settings.general.hover_delay_hover"));
            closeDelay.Visibility = click ? Visibility.Collapsed : Visibility.Visible;
        }
        ShowTrigger(gs.OpenOn == PanelOpenTrigger.Click);
        openOn.SelectionChanged += (_, _) =>
        {
            gs.OpenOn = openOn.SelectedIndex == 1 ? PanelOpenTrigger.Click : PanelOpenTrigger.Hover;
            ShowTrigger(gs.OpenOn == PanelOpenTrigger.Click);
        };

        page.Children.Add(UiKit.Row(Loc.T("settings.general.keep_open"), Loc.T("settings.general.keep_open_hint"), BoundToggle(gs, nameof(GeneralSettings.Pinned))));
        page.Children.Add(UiKit.Row(Loc.T("settings.general.autostart"), Loc.T("settings.general.autostart_hint"), BoundToggle(gs, nameof(GeneralSettings.StartWithWindows))));
        var mediaCfg = store.Get<MediaSettings>("media");
        page.Children.Add(UiKit.Row(Loc.T("settings.general.lyrics_bar"),
            Loc.T("settings.general.lyrics_bar_hint"),
            MediaSettingsSection.CreateLyricsBarModeQuickSwitch(mediaCfg, () => store.Save("media", mediaCfg))));
        Share(page, store, share, restart);
        return page;
    }

    /// <summary>Copy and apply a setup code (see <see cref="SetupCode"/>). Applying is two steps: Check shows what changes, then Apply and restart.</summary>
    static void Share(StackPanel page, SettingsStore store, IReadOnlyList<SetupCode.Section> share, Action restart)
    {
        page.Children.Add(new TextBlock { Text = Loc.T("settings.general.share_title"), Style = (Style)Application.Current.FindResource("Title"), Margin = new Thickness(0, 8, 0, 16) });

        var copied = UiKit.Text("", "Muted");
        copied.Margin = new Thickness(0, -8, 0, 16);
        copied.Visibility = Visibility.Collapsed;
        var copy = new Button { Content = Loc.T("settings.general.copy_code_btn"), Padding = new Thickness(12, 6, 12, 6) };
        copy.Click += (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(SetupCode.Export(store, share)); copied.Text = Loc.T("settings.general.copied_ok"); }
            catch (Exception ex) { Log.Warn("Copying the setup code failed", ex); copied.Text = Loc.T("settings.general.copied_err"); }
            copied.Visibility = Visibility.Visible;
        };
        page.Children.Add(UiKit.Row(Loc.T("settings.general.copy_code_title"), Loc.T("settings.general.copy_code_hint"), copy));
        page.Children.Add(copied);

        var box = new TextBox { Width = 260 };
        var check = new Button { Content = Loc.T("settings.general.check_btn"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
        var input = new StackPanel { Orientation = Orientation.Horizontal };
        input.Children.Add(box);
        input.Children.Add(check);
        page.Children.Add(UiKit.Row(Loc.T("settings.general.apply_code_title"), Loc.T("settings.general.apply_code_hint"), input));

        var status = UiKit.Text("", "Caption");
        status.VerticalAlignment = VerticalAlignment.Center;
        var apply = new Button { Content = Loc.T("settings.general.apply_restart_btn"), Style = (Style)Application.Current.FindResource("AccentButton"), Margin = new Thickness(16, 0, 0, 0), Visibility = Visibility.Collapsed };
        var result = new Grid { Margin = new Thickness(0, -8, 0, 16), Visibility = Visibility.Collapsed };
        result.ColumnDefinitions.Add(new ColumnDefinition());
        result.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(apply, 1);
        result.Children.Add(status);
        result.Children.Add(apply);
        page.Children.Add(result);

        SetupCode.Plan? plan = null;
        void Check()
        {
            plan = SetupCode.Read(box.Text, store, share, out var error);
            status.Text = plan is null ? error : Loc.F("settings.general.plan_replaces", string.Join(", ", plan.Titles))
                + (plan.TurnsOn.Count > 0 ? Loc.F("settings.general.plan_turns_on", string.Join(", ", plan.TurnsOn)) : "") + Loc.T("settings.general.plan_restart_note");
            status.SetResourceReference(TextBlock.ForegroundProperty, plan is null ? "DangerBrush" : "TextPrimaryBrush");
            apply.Visibility = plan is null ? Visibility.Collapsed : Visibility.Visible;
            result.Visibility = Visibility.Visible;
        }
        check.Click += (_, _) => { Check(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Check(); };
        box.TextChanged += (_, _) => { plan = null; result.Visibility = Visibility.Collapsed; };
        apply.Click += (_, _) =>
        {
            // Read again: a setting changed since Check (the pin, a hotkey) must not be written back with its old value.
            if (plan is null || SetupCode.Read(box.Text, store, share, out _) is not { } fresh) { Check(); return; }
            apply.Visibility = Visibility.Collapsed;
            var saved = store.Replace(fresh.Files);
            Log.Info($"Applied a setup code: {string.Join(", ", fresh.Files.Keys)}{(saved ? "" : " (some files failed)")}");
            if (!saved) { status.Text = Loc.T("settings.general.apply_partial_err"); return; }
            try { restart(); }
            catch (Exception ex) { Log.Warn("Restart after a setup code failed", ex); status.Text = Loc.T("settings.general.apply_restart_err"); }
        };
    }

    /// <summary>Two-way bound, so a change made elsewhere (the pin button in the panel header) shows up on an open page.</summary>
    static CheckBox BoundToggle(GeneralSettings gs, string prop)
    {
        var t = UiKit.Toggle();
        t.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(prop) { Source = gs, Mode = BindingMode.TwoWay });
        return t;
    }

    public static FrameworkElement SliderBox(int min, int max, int step, int value, Action<int> set, string unit)
    {
        var label = new TextBlock { Width = 64, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Text = $"{value} {unit}" };
        System.Windows.Documents.Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        var s = new Slider { Minimum = min, Maximum = max, Value = value, Width = 180, SmallChange = step, LargeChange = step * 5, TickFrequency = step, IsSnapToTickEnabled = true };
        s.ValueChanged += (_, e) => { var v = (int)e.NewValue; label.Text = $"{v} {unit}"; set(v); };
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(s);
        p.Children.Add(label);
        return p;
    }
}
