using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Ai;

/// <summary>Settings page: provider toggles, refresh interval, slot bindings for Alt+1..6, custom shortcuts, rescan.</summary>
internal static class AiSettingsSection
{
    static readonly int[] Intervals = [5, 10, 15, 30, 60];
    static readonly int[] AntigravityIntervals = [30, 60, 120, 300];

    public static FrameworkElement Create(AiModule m, ModuleContext ctx)
    {
        var st = m.State;
        var page = UiKit.Page(Loc.T("settings.ai.title"));

        // ----- usage -----
        page.Children.Add(Sub(Loc.T("settings.ai.providers")));
        foreach (var p in m.Providers)
        {
            var hint = p is ClaudeCodeProvider ? Loc.T("settings.ai.claude_hint") : Loc.T("settings.ai.codex_hint");
            var id = p.Id;
            page.Children.Add(UiKit.Row(p.Name, hint, UiKit.Toggle(m.IsProviderEnabled(id), on => m.SetProviderEnabled(id, on))));
        }

        if (m.ClaudeAccounts.Count > 1)
            foreach (var a in m.ClaudeAccounts)
            {
                var name = new TextBox { Text = a.Name, Width = 170 };
                void Commit() { m.RenameAccount(a, name.Text); name.Text = a.Name; }
                name.LostFocus += (_, _) => Commit();
                name.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Commit(); };
                page.Children.Add(UiKit.Row(Loc.T("settings.ai.claude_name"), a.Dir, name));
            }

        var interval = new ComboBox { Width = 140 };
        foreach (var i in Intervals) interval.Items.Add(Loc.F("settings.ai.minutes", i));
        interval.SelectedIndex = Math.Max(0, Array.IndexOf(Intervals, m.RefreshMinutes));
        interval.SelectionChanged += (_, _) => { if (interval.SelectedIndex >= 0) m.RefreshMinutes = Intervals[interval.SelectedIndex]; };
        page.Children.Add(UiKit.Row(Loc.T("settings.ai.refresh_every"), Loc.T("settings.ai.refresh_every_hint"), interval));

        var agyInterval = new ComboBox { Width = 140 };
        foreach (var sec in AntigravityIntervals) agyInterval.Items.Add(Loc.F("settings.ai.seconds", sec));
        agyInterval.SelectedIndex = Array.IndexOf(AntigravityIntervals, AntigravityIntervals.MinBy(v => Math.Abs(v - m.AntigravityRefreshSeconds)));
        agyInterval.SelectionChanged += (_, _) => { if (agyInterval.SelectedIndex >= 0) m.AntigravityRefreshSeconds = AntigravityIntervals[agyInterval.SelectedIndex]; };
        page.Children.Add(UiKit.Row(Loc.T("settings.ai.agy_refresh"), Loc.T("settings.ai.agy_refresh_hint"), agyInterval));

        var agyLine1 = new ComboBox { Width = 220 };
        var agyLine2 = new ComboBox { Width = 220 };
        page.Children.Add(UiKit.Row(Loc.T("settings.ai.agy_line1"), Loc.T("settings.ai.agy_line1_hint"), agyLine1));
        page.Children.Add(UiKit.Row(Loc.T("settings.ai.agy_line2"), Loc.T("settings.ai.agy_line2_hint"), agyLine2));

        var refresh = new Button { Content = Loc.T("settings.ai.refresh_now"), Padding = new Thickness(12, 6, 12, 6) };
        refresh.Click += (_, _) => {  st.RefreshCommand?.Execute(null); };
        page.Children.Add(UiKit.Row(Loc.T("settings.ai.usage_readings"), Loc.T("settings.ai.usage_readings_hint"), refresh));

        // ----- slots -----
        page.Children.Add(Sub(Loc.T("settings.ai.slots")));
        page.Children.Add(UiKit.Text(Loc.T("settings.ai.slots_hint")).Also(t => t.Margin = new Thickness(0, -4, 0, 16)));
        var slots = new StackPanel();
        page.Children.Add(slots);

        // ----- custom -----
        page.Children.Add(Sub(Loc.T("settings.ai.custom_apps")));
        var customs = new StackPanel();
        page.Children.Add(customs);
        var add = new Button { Content = Loc.T("settings.ai.add_app"), Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 16) };
        add.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Title = Loc.T("settings.ai.choose_app"), Filter = "Apps and shortcuts|*.exe;*.lnk;*.bat;*.cmd|All files|*.*" };
            using (ctx.Shell.HoldOpen())
                if (dlg.ShowDialog() == true) m.AddCustom(dlg.FileName);
        };
        page.Children.Add(add);

        // ----- detection -----
        page.Children.Add(Sub(Loc.T("settings.ai.detection")));
        var status = new TextBlock { Style = (Style)Application.Current.FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var rescan = new Button { Content = Loc.T("settings.ai.scan_again"), Padding = new Thickness(12, 6, 12, 6) };
        rescan.Click += (_, _) => {  st.RescanCommand?.Execute(null); };
        var scanRow = new StackPanel { Orientation = Orientation.Horizontal };
        scanRow.Children.Add(status);
        scanRow.Children.Add(rescan);
        page.Children.Add(UiKit.Row(Loc.T("settings.ai.ai_apps"), Loc.T("settings.ai.ai_apps_hint"), scanRow));

        bool building = false;
        void PopulateAntigravityPicker(ComboBox box, string autoLabel, string currentValue, IReadOnlyList<string> choices)
        {
            box.Items.Clear();
            box.Items.Add(autoLabel);
            foreach (var c in choices) box.Items.Add(c);
            if (!string.IsNullOrWhiteSpace(currentValue) && !choices.Any(c => c.Equals(currentValue, StringComparison.OrdinalIgnoreCase)))
                box.Items.Add(currentValue);
            var idx = string.IsNullOrWhiteSpace(currentValue)
                ? 0
                : Enumerable.Range(1, box.Items.Count - 1).FirstOrDefault(i => string.Equals(box.Items[i] as string, currentValue, StringComparison.OrdinalIgnoreCase), 0);
            box.SelectedIndex = idx;
        }

        agyLine1.SelectionChanged += (_, _) =>
        {
            if (building || agyLine1.SelectedIndex < 0) return;
            m.AntigravityLine1 = agyLine1.SelectedIndex == 0 ? "" : (agyLine1.SelectedItem as string ?? "");
        };
        agyLine2.SelectionChanged += (_, _) =>
        {
            if (building || agyLine2.SelectedIndex < 0) return;
            m.AntigravityLine2 = agyLine2.SelectedIndex == 0 ? "" : (agyLine2.SelectedItem as string ?? "");
        };

        void Rebuild()
        {
            building = true;
            status.Text = st.IsScanning ? Loc.T("settings.ai.scanning") : Loc.F("settings.ai.found_count", st.Apps.Count);
            var agyChoices = m.AntigravityModelChoices;
            PopulateAntigravityPicker(agyLine1, Loc.T("settings.ai.agy_auto1"), m.AntigravityLine1, agyChoices);
            PopulateAntigravityPicker(agyLine2, Loc.T("settings.ai.agy_auto2"), m.AntigravityLine2, agyChoices);

            slots.Children.Clear();
            for (var i = 0; i < AiSettings.SlotCount; i++)
            {
                var index = i;
                var combo = new ComboBox { Width = 200 };
                combo.Items.Add(Loc.T("settings.ai.none"));
                foreach (var a in st.Apps) combo.Items.Add(a.Name);
                var current = st.Apps.ToList().FindIndex(a => a.Id == m.Slots[index]);
                combo.SelectedIndex = current + 1;
                combo.SelectionChanged += (_, _) =>
                { if (combo.IsKeyboardFocusWithin) {  }
                    if (building || combo.SelectedIndex < 0) return;
                    m.SetSlot(index, combo.SelectedIndex == 0 ? "" : st.Apps[combo.SelectedIndex - 1].Id);
                };
                var conflict = current >= 0 && st.Apps[current].HotkeyConflict;
                var key = ctx.Shortcuts.Find($"ai.slot{i + 1}")?.Gesture ?? "";
                slots.Children.Add(UiKit.Row(Loc.F("settings.ai.slot_n", i + 1) + (key.Length > 0 ? $": {key}" : ""), conflict ? Loc.T("settings.ai.slot_conflict") : null, combo));
            }

            customs.Children.Clear();
            if (m.CustomApps.Count == 0) customs.Children.Add(UiKit.Text(Loc.T("settings.ai.no_custom")).Also(t => { t.Style = (Style)Application.Current.FindResource("Muted"); t.Margin = new Thickness(0, 0, 0, 8); }));
            foreach (var c in m.CustomApps.ToList()) customs.Children.Add(CustomRow(m, c));
            building = false;
        }

        // Subscribe only while the page is in the tree: the settings window is recreated on every open and must not be kept alive.
        void OnState(object? _, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(st.IsScanning)) Rebuild(); }
        page.Loaded += (_, _) => { m.Changed += Rebuild; st.PropertyChanged += OnState; Rebuild(); };
        page.Unloaded += (_, _) => { m.Changed -= Rebuild; st.PropertyChanged -= OnState; };
        Rebuild();
        return page;
    }

    static TextBlock Sub(string text) =>
        new() { Text = text, Style = (Style)Application.Current.FindResource("Title"), Margin = new Thickness(0, 8, 0, 14) };

    static FrameworkElement CustomRow(AiModule m, CustomApp c)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new TextBox { Text = c.Name, VerticalAlignment = VerticalAlignment.Center };
        name.LostFocus += (_, _) => m.RenameCustom(c.Id, name.Text);
        name.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) m.RenameCustom(c.Id, name.Text); };

        var path = new TextBlock { Text = c.Path, Style = (Style)Application.Current.FindResource("Muted"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = c.Path, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        var remove = new Button { Style = (Style)Application.Current.FindResource("IconButton"), Content = Glyphs.Delete, ToolTip = "Remove" };
        remove.Click += (_, _) => {  m.RemoveCustom(c.Id); };

        Grid.SetColumn(path, 1);
        Grid.SetColumn(remove, 2);
        g.Children.Add(name);
        g.Children.Add(path);
        g.Children.Add(remove);
        return g;
    }

    static T Also<T>(this T t, Action<T> f) { f(t); return t; }
}
