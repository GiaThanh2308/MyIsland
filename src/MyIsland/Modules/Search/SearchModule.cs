using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Theme;
using InlineRun = System.Windows.Documents.Run;

namespace MyIsland.Modules.Search;

/// <summary>
/// One search box over everything the other modules registered in <c>ctx.Search</c>, plus tabs and settings pages.
/// Costs nothing while idle: sources are asked on each keystroke and only filter what they already hold in memory.
/// </summary>
public sealed class SearchModule : INotchModule, ICadenceAware
{
    const string Id = "search", Glyph = "\uE721";
    const int PerSource = 5;
    /// <summary>The default Search shortcut, also for the welcome tour's tip before the module exists.</summary>
    internal const string DefaultKey = "Ctrl+Alt+F";

    ModuleContext _ctx = null!;
    TextBox? _box;
    ListBox _list = null!;
    FrameworkElement _hint = null!;
    TextBlock _none = null!, _about = null!, _hintTitle = null!, _prompt = null!, _shortcutText = null!;
    Border _shortcutBadge = null!;
    Shell.Shortcut _key = null!;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        ctx.Tabs.Register(new TabDescriptor(Id, "Search", Glyph, 35, View));
        ctx.Search.Register(new SearchSource("tabs", "Tabs", "\uE72A", 80, q => ctx.Tabs.Items
            .Where(t => t.Id != Id && ctx.Shell.IsTabVisible(t.Id)
                     && (Loc.TabTitle(t.Id, t.Title).Contains(q, StringComparison.OrdinalIgnoreCase)
                         || t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new SearchHit(Loc.TabTitle(t.Id, t.Title), "", () => ctx.Shell.SelectTab(t.Id)))));
        ctx.Search.Register(new SearchSource("settings", "Settings", Glyphs.Settings, 90, q => ctx.SettingsSections.Items
            .Where(s => Loc.SettingsTitle(s.Id, s.Title).Contains(q, StringComparison.OrdinalIgnoreCase)
                     || s.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(s => new SearchHit(Loc.SettingsTitle(s.Id, s.Title), "", () => ctx.Shell.OpenSettings(s.Id)))));
        ctx.Shell.TabChanged += id => { if (id == Id) _box?.Focus(); };
        _key = ctx.Shortcuts.Add(Id, "Open search", "Opens the Search tab with the cursor in the box.", DefaultKey, Summon, 20);
        var presentation = ctx.Settings.Get<WindowsPresentationSettings>("windows-presentation");
        void SyncPresentation()
        {
            ctx.Shortcuts.Enable(_key, ctx.Shell.IsTabVisible(Id));
            if (_box is not null) Find(_box.Text.Trim());
        }
        presentation.Changed += SyncPresentation;
        SyncPresentation();
        ctx.Shortcuts.Changed += About;
        ctx.Search.Changed += Refresh;
    }

    void Refresh()
    {
        if (_box is not null && _list.SelectedIndex <= 0) Find(_box.Text.Trim());
    }

    /// <summary>The empty state and top box shortcut hint reflect current sources and active Shortcut binding.</summary>
    void About()
    {
        if (_box is null) return;
        var places = string.Join(", ", _ctx.Search.Items.Select(SourceDisplayName));
        var shortcutReady = _key.Gesture.Length > 0 && !_key.Taken;
        _about.Text = Loc.F("search.looks_in", places) + (shortcutReady ? Loc.F("search.shortcut_hint", _key.Gesture) : "");
        _shortcutText.Text = _key.Gesture;
        _shortcutBadge.Visibility = shortcutReady ? Visibility.Visible : Visibility.Collapsed;
    }

    static string SourceDisplayName(SearchSource src) => src.Id switch
    {
        "tabs" => Loc.T("search.tabs_source"),
        "settings" => Loc.T("search.settings_source"),
        _ => src.Title,
    };

    /// <summary>Panel closed: the next search starts empty.</summary>
    public void SetCadence(Cadence cadence)
    {
        if (cadence == Cadence.Slow && !_ctx.Settings.ReadOnly) _box?.Clear();
    }

    void Summon()
    {
        if (_box is { IsKeyboardFocused: true } && _ctx.Shell.ActiveTab == Id) { _ctx.Shell.ClosePanel(); return; }
        if (!_ctx.Shell.OpenPanelWithKeyboard(Id)) return;
        _ctx.Dispatcher.BeginInvoke(() => { Keyboard.Focus(_box); _box?.SelectAll(); });
    }

    FrameworkElement View()
    {
        var box = _box = new TextBox
        {
            FontSize = 13.5,
            MinHeight = 38,
            Padding = new Thickness(24, 6, 94, 6),
            MaxLength = 200,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(box, "Search");
        AutomationProperties.SetAutomationId(box, "search-field");

        var icon = UiKit.Glyph(Glyph, 14, "TextTertiaryBrush");
        icon.Margin = new Thickness(12, 0, 0, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.IsHitTestVisible = false;

        _prompt = new TextBlock { FontSize = 13, Margin = new Thickness(38, 0, 96, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis };
        _prompt.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

        _shortcutText = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _shortcutText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _shortcutBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = _shortcutText,
        };
        _shortcutBadge.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        _shortcutBadge.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");

        var top = new Grid { Margin = new Thickness(0, 4, 0, 8) };
        top.Children.Add(box);
        top.Children.Add(icon);
        top.Children.Add(_prompt);
        top.Children.Add(_shortcutBadge);

        // Never focusable: the keyboard stays in the box, arrows and Enter are handled there.
        _list = new ListBox { Focusable = false, Padding = new Thickness(0, 0, 0, 12) };
        var hint = (StackPanel)(_hint = Placeholder.Create(Glyph, "", ""));
        _hintTitle = (TextBlock)hint.Children[1];
        _about = (TextBlock)hint.Children[^1];
        _none = UiKit.Text("", "Muted");
        _none.HorizontalAlignment = HorizontalAlignment.Center;
        _none.Margin = new Thickness(0, 24, 0, 0);

        var root = new Grid { Margin = new Thickness(19, 4, 19, 0) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(top);
        foreach (var e in new[] { _list, _hint, _none }) { Grid.SetRow(e, 1); root.Children.Add(e); }

        UiKit.Localize(root, () =>
        {
            _prompt.Text = Loc.T("search.placeholder");
            _hintTitle.Text = Loc.T("search.title");
            About();
            Find(box.Text.Trim());
        });

        box.TextChanged += (_, _) => { _prompt.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Find(box.Text.Trim()); };
        box.PreviewKeyDown += OnKey;
        if (_ctx.Settings.ReadOnly) box.Text = "clip"; // snapshot run: show results
        else Find("");
        return root;
    }

    void Find(string q)
    {
        _list.Items.Clear();
        int firstHitIndex = -1;
        if (q.Length > 0)
        {
            foreach (var src in _ctx.Search.Items)
            {
                List<SearchHit> hits;
                try { hits = [.. src.Find(q).Take(PerSource)]; }
                catch (Exception ex) { Log.Error($"Search source '{src.Id}' failed", ex); continue; }
                if (hits.Count == 0) continue;

                _list.Items.Add(GroupHeader(src));
                foreach (var hit in hits)
                {
                    if (firstHitIndex < 0) firstHitIndex = _list.Items.Count;
                    _list.Items.Add(Row(src, hit, q));
                }
            }
        }
        var any = firstHitIndex >= 0;
        if (any) _list.SelectedIndex = firstHitIndex;
        _none.Text = Loc.F("search.nothing_matches", q);
        _list.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _hint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _none.Visibility = q.Length > 0 && !any ? Visibility.Visible : Visibility.Collapsed;
    }

    static ListBoxItem GroupHeader(SearchSource src)
    {
        var label = new TextBlock
        {
            Text = SourceDisplayName(src),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 6, 4, 2),
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        return new ListBoxItem
        {
            Content = label,
            Focusable = false,
            IsHitTestVisible = false,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
        };
    }

    static ListBoxItem Row(SearchSource src, SearchHit hit, string query)
    {
        var glyph = UiKit.Glyph(src.Glyph, 12.5, "AccentBrush");
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var tile = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(6), Child = glyph, Margin = new Thickness(0, 0, 10, 0) };
        tile.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");

        var title = HighlightMatch(hit.Title, query);
        title.VerticalAlignment = VerticalAlignment.Center;

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(tile, 0);
        Grid.SetColumn(title, 1);
        row.Children.Add(tile);
        row.Children.Add(title);

        if (hit.Subtitle.Length > 0)
        {
            var sub = UiKit.Text(hit.Subtitle, "Muted");
            sub.FontSize = 11;
            sub.MaxWidth = 220;
            sub.TextWrapping = TextWrapping.NoWrap;
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            sub.VerticalAlignment = VerticalAlignment.Center;
            sub.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(sub, 2);
            row.Children.Add(sub);
        }

        var item = new ListBoxItem
        {
            Content = row,
            Tag = hit,
            Height = 36,
            Focusable = false,
            Cursor = Cursors.Hand,
            Padding = new Thickness(8, 4, 10, 4),
            Margin = new Thickness(0, 0, 0, 2),
        };
        item.PreviewMouseLeftButtonUp += (_, _) => Run(hit);
        return item;
    }

    static TextBlock HighlightMatch(string text, string query)
    {
        var tb = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var idx = query.Length > 0 ? text.IndexOf(query, StringComparison.OrdinalIgnoreCase) : -1;
        if (idx < 0)
        {
            tb.Text = text;
            return tb;
        }
        if (idx > 0) tb.Inlines.Add(new InlineRun(text[..idx]));
        var match = new InlineRun(text[idx..(idx + query.Length)]) { FontWeight = FontWeights.SemiBold };
        match.SetResourceReference(InlineRun.ForegroundProperty, "AccentBrush");
        tb.Inlines.Add(match);
        if (idx + query.Length < text.Length) tb.Inlines.Add(new InlineRun(text[(idx + query.Length)..]));
        return tb;
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        var n = _list.Items.Count;
        if (n == 0 || e.Key is not (Key.Down or Key.Up or Key.Enter)) return;
        e.Handled = true;
        if (e.Key == Key.Enter) { if (_list.SelectedItem is ListBoxItem { Tag: SearchHit hit }) Run(hit); return; }
        MoveSelection(e.Key == Key.Down ? 1 : -1);
    }

    void MoveSelection(int dir)
    {
        var n = _list.Items.Count;
        var idx = _list.SelectedIndex;
        for (int next = idx + dir; next >= 0 && next < n; next += dir)
        {
            if (_list.Items[next] is ListBoxItem { Tag: SearchHit })
            {
                _list.SelectedIndex = next;
                _list.ScrollIntoView(_list.Items[next]);
                return;
            }
        }
    }

    static void Run(SearchHit hit)
    {
        try { hit.Run(); }
        catch (Exception ex) { Log.Error("Search action failed", ex); }
    }
}
