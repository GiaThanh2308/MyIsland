using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Modules.Media;
using MyIsland.Theme;

namespace MyIsland.Shell.Settings;

public static class AppearanceSection
{
    static readonly string[] Accents = ["#5B9DFF", "#4A7CFF", "#0EA5E9", "#10B981", "#F59E0B", "#EF4444", "#EC4899", "#6366F1"];

    static readonly (VisualPreset Preset, string Name, string Hint, string SwatchBg, string SwatchAccent)[] Presets =
    [
        (VisualPreset.Obsidian, "Obsidian", "Graphite tối lì", "#0B0B0D", "#5B9DFF"),
        (VisualPreset.FrostedGlass, "Frosted Glass", "Kính mờ viền sáng", "#181B21", "#7DD3FC"),
        (VisualPreset.LinearSlate, "Linear Slate", "Xám đá lạnh sắc gọn", "#0F1115", "#6366F1"),
        (VisualPreset.WarmPaper, "Warm Paper", "Giấy ấm dịu mắt", "#F6F2EA", "#C27803"),
        (VisualPreset.FluentMica, "Fluent Mica", "Windows 11 Mica", "#1C1D22", "#60CDFF"),
        (VisualPreset.MonochromeInk, "Monochrome Ink", "Đơn sắc tương phản", "#09090A", "#F5F5F7"),
    ];

    static readonly (MusicVisualizerStyle Style, string Label)[] VisualizerStyles =
    [
        (MusicVisualizerStyle.ClassicBars, "Classic bars"),
        (MusicVisualizerStyle.MirrorWave, "Mirror wave"),
        (MusicVisualizerStyle.PulseRing, "Pulse ring"),
        (MusicVisualizerStyle.EqualizerDots, "Equalizer dots"),
        (MusicVisualizerStyle.SpectrumLine, "Spectrum line"),
        (MusicVisualizerStyle.None, "Tắt"),
    ];

    public static FrameworkElement Create(GeneralSettings gs, CardLayout layout)
    {
        var page = UiKit.Page("Appearance");

        // Theme: segmented control
        var seg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var mode in Enum.GetValues<ThemeChoice>())
        {
            var m = mode;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = m.ToString(), GroupName = "theme", IsChecked = gs.Theme == m };
            rb.Checked += (_, _) => gs.Theme = m;
            seg.Children.Add(rb);
        }
        var segBox = new Border { CornerRadius = new CornerRadius(8), Child = seg };
        segBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        page.Children.Add(UiKit.Row("Theme", "Follow Windows, or force dark or light.", segBox));

        // Visual Presets (6 presets in a 3x2 grid)
        var presetLabel = new TextBlock { Text = "Visual preset", FontSize = 13, Margin = new Thickness(0, 4, 0, 8) };
        presetLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        page.Children.Add(presetLabel);

        var presetGrid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 16) };
        var presetCards = new List<(VisualPreset Preset, Border Card)>();
        void MarkPreset()
        {
            foreach (var (p, card) in presetCards)
            {
                if (p == gs.VisualPreset)
                {
                    card.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                    card.BorderThickness = new Thickness(1.5);
                }
                else
                {
                    card.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
                    card.BorderThickness = new Thickness(1);
                }
            }
        }
        foreach (var (preset, presetName, hint, swatchBg, swatchAccent) in Presets)
        {
            var p = preset;
            var dot = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(swatchBg)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new Border
                {
                    Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(swatchAccent)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            dot.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");

            var title = new TextBlock { Text = presetName, FontSize = 12, FontWeight = FontWeights.SemiBold };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var sub = new TextBlock { Text = hint, Style = (Style)Application.Current.FindResource("Muted"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(title);
            textStack.Children.Add(sub);

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(dot);
            row.Children.Add(textStack);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                ToolTip = $"{presetName} · {hint}",
                Child = row
            };
            card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
            AutomationProperties.SetName(card, presetName);
            card.MouseEnter += (_, _) => { if (gs.VisualPreset != p) card.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush"); };
            card.MouseLeave += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
            card.MouseLeftButtonUp += (_, _) => { gs.VisualPreset = p; MarkPreset(); };
            presetCards.Add((p, card));
            presetGrid.Children.Add(card);
        }
        MarkPreset();
        page.Children.Add(presetGrid);

        // Island style: segmented control
        var styleSeg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (style, label) in new[] { (IslandStyle.DynamicIsland, "Dynamic Island"), (IslandStyle.Notch, "Notch") })
        {
            var st = style;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = label, GroupName = "islandStyle", IsChecked = gs.IslandStyle == st };
            rb.Checked += (_, _) => gs.IslandStyle = st;
            styleSeg.Children.Add(rb);
        }
        var styleBox = new Border { CornerRadius = new CornerRadius(8), Child = styleSeg };
        styleBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        page.Children.Add(UiKit.Row("Island style", "Floating 3-state Dynamic Island (default) or classic top-attached Notch.", styleBox));

        // Accent swatches + custom HEX input
        var accentPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rings = new List<(Border ring, string hex)>();
        var hexBox = new TextBox { Width = 96, Padding = new Thickness(8, 6, 8, 6), Text = gs.AccentColor, FontSize = 12, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        AutomationProperties.SetName(hexBox, "Accent hex color");
        var syncingHex = false;

        void Mark()
        {
            foreach (var (r, h) in rings)
            {
                if (string.Equals(h, gs.AccentColor, StringComparison.OrdinalIgnoreCase))
                    r.SetResourceReference(Border.BorderBrushProperty, "TextPrimaryBrush");
                else
                    r.BorderBrush = Brushes.Transparent;
            }
        }

        foreach (var hex in Accents)
        {
            var h = hex;
            var ring = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(2), Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand,
                Background = Brushes.Transparent, ToolTip = h,
                Child = new Border { CornerRadius = new CornerRadius(9), Margin = new Thickness(2), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h)) },
            };
            ring.MouseEnter += (_, _) => { if (!string.Equals(h, gs.AccentColor, StringComparison.OrdinalIgnoreCase)) ring.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush"); };
            ring.MouseLeave += (_, _) => Mark();
            ring.MouseLeftButtonUp += (_, _) =>
            {
                gs.AccentColor = h;
                syncingHex = true;
                hexBox.Text = h;
                syncingHex = false;
                Mark();
            };
            rings.Add((ring, h));
            accentPanel.Children.Add(ring);
        }
        hexBox.TextChanged += (_, _) =>
        {
            if (syncingHex) return;
            if (ThemeManager.TryParseHex(hexBox.Text, out var c))
            {
                gs.AccentColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                Mark();
            }
        };
        accentPanel.Children.Add(hexBox);
        Mark();
        page.Children.Add(UiKit.Row("Accent color", "Select a curated color or enter a HEX code.", accentPanel));

        page.Children.Add(UiKit.Row("Follow Windows accent", "Use your Windows system accent color.", UiKit.Toggle(gs.UseWindowsAccent, v => gs.UseWindowsAccent = v)));
        page.Children.Add(UiKit.Row("Adaptive album accent", "Match accent color to the currently playing track artwork.", UiKit.Toggle(gs.AdaptiveAlbumAccent, v => gs.AdaptiveAlbumAccent = v)));

        // Music Visualizer
        var visGroup = new List<FrameworkElement>();
        var visRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var visCombo = new ComboBox { Width = 148, Margin = new Thickness(0, 0, 12, 0) };
        AutomationProperties.SetName(visCombo, "Music visualizer style");
        foreach (var (_, label) in VisualizerStyles) visCombo.Items.Add(label);
        visCombo.SelectedIndex = Math.Max(0, Array.FindIndex(VisualizerStyles, x => x.Style == gs.VisualizerStyle));

        var previewHost = new Border
        {
            Height = 26, MinWidth = 44, Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center,
            Child = MusicVisualizer.CreatePreview(gs)
        };
        previewHost.SetResourceReference(Border.BackgroundProperty, "ControlBrush");

        visCombo.SelectionChanged += (_, _) =>
        {
            if (visCombo.SelectedIndex >= 0 && visCombo.SelectedIndex < VisualizerStyles.Length)
            {
                gs.VisualizerStyle = VisualizerStyles[visCombo.SelectedIndex].Style;
                previewHost.Child = MusicVisualizer.CreatePreview(gs);
            }
        };
        visRow.Children.Add(visCombo);
        visRow.Children.Add(previewHost);
        visGroup.Add(UiKit.SettingsRow("Visualizer style", "Shown beside the track title in the collapsed Dynamic Island.", visRow));

        var visColorSeg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (mode, label) in new[] { (VisualizerColorMode.Accent, "Accent"), (VisualizerColorMode.Artwork, "Artwork"), (VisualizerColorMode.Neutral, "Neutral") })
        {
            var m = mode;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = label, GroupName = "visColor", IsChecked = gs.VisualizerColorMode == m };
            rb.Checked += (_, _) => { gs.VisualizerColorMode = m; previewHost.Child = MusicVisualizer.CreatePreview(gs); };
            visColorSeg.Children.Add(rb);
        }
        var visColorBox = new Border { CornerRadius = new CornerRadius(8), Child = visColorSeg };
        visColorBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        visGroup.Add(UiKit.SettingsRow("Visualizer color", "Source color for the audio bars.", visColorBox));
        page.Children.Add(UiKit.SettingsGroup(visGroup, "Music visualizer"));

        // Glass custom background
        var bgGroup = new List<FrameworkElement>();
        var bgPick = new Button { Content = "Choose image" };
        var bgClear = new Button { Content = "Remove", Margin = new Thickness(8, 0, 0, 0), IsEnabled = !string.IsNullOrEmpty(gs.BackgroundImagePath) };
        bgPick.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All files|*.*" };
            if (dlg.ShowDialog() == true)
            {
                gs.BackgroundImagePath = BackgroundBlur.ImportImage(dlg.FileName, gs.BackgroundImagePath);
                bgClear.IsEnabled = true;
            }
        };
        bgClear.Click += (_, _) =>
        {
            BackgroundBlur.DeleteManagedFile(gs.BackgroundImagePath);
            gs.BackgroundImagePath = "";
            bgClear.IsEnabled = false;
        };
        var bgBtns = new StackPanel { Orientation = Orientation.Horizontal };
        bgBtns.Children.Add(bgPick);
        bgBtns.Children.Add(bgClear);
        bgGroup.Add(UiKit.SettingsRow("Background image", "Copied safely into app data so your original file is never locked.", bgBtns));

        var scopeSeg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (sc, label) in new[] { (BackgroundScope.PillOnly, "Pill only"), (BackgroundScope.PillAndPanel, "Pill & Panel") })
        {
            var s = sc;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = label, GroupName = "bgScope", IsChecked = gs.BackgroundScope == s };
            rb.Checked += (_, _) => gs.BackgroundScope = s;
            scopeSeg.Children.Add(rb);
        }
        var scopeBox = new Border { CornerRadius = new CornerRadius(8), Child = scopeSeg };
        scopeBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        bgGroup.Add(UiKit.SettingsRow("Apply to", "Show the Glass background on the collapsed pill only, or both pill and panel.", scopeBox));

        bgGroup.Add(UiKit.SettingsRow("Blur", "Pre-baked once in background (0 to 24).", SliderWithReadout(gs.BackgroundBlur, 0, 24, "", v => gs.BackgroundBlur = v, "Background blur")));
        bgGroup.Add(UiKit.SettingsRow("Focal X", "Horizontal crop focus (0% to 100%).", SliderWithReadout(gs.BackgroundFocalX, 0, 100, "%", v => gs.BackgroundFocalX = v, "Background focal X")));
        bgGroup.Add(UiKit.SettingsRow("Focal Y", "Vertical crop focus (0% to 100%).", SliderWithReadout(gs.BackgroundFocalY, 0, 100, "%", v => gs.BackgroundFocalY = v, "Background focal Y")));
        bgGroup.Add(UiKit.SettingsRow("Contrast scrim", "Protective tint opacity over the image (25% to 85%).", SliderWithReadout(gs.BackgroundScrimOpacity, 25, 85, "%", v => gs.BackgroundScrimOpacity = v, "Background scrim opacity")));
        page.Children.Add(UiKit.SettingsGroup(bgGroup, "Glass background"));

        page.Children.Add(UiKit.Row("Reduce motion", "Skips animations. Always on when Windows animation effects are off.", UiKit.Toggle(gs.ReduceMotion, v => gs.ReduceMotion = v)));

        // Profile
        var name = new TextBox { Width = 200, Text = gs.ProfileName };
        name.TextChanged += (_, _) => gs.ProfileName = name.Text;
        page.Children.Add(UiKit.Row("Display name", "Shown in the panel header.", name));

        var pick = new Button { Content = "Choose image" };
        var clear = new Button { Content = "Remove", Margin = new Thickness(8, 0, 0, 0) };
        pick.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*" };
            if (dlg.ShowDialog() == true) gs.ProfileImagePath = dlg.FileName;
        };
        clear.Click += (_, _) => gs.ProfileImagePath = "";
        var pp = new StackPanel { Orientation = Orientation.Horizontal };
        pp.Children.Add(pick);
        pp.Children.Add(clear);
        page.Children.Add(UiKit.Row("Profile image", "A square image works best.", pp));

        // Cards
        var cards = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        cards.Children.Add(new TextBlock { Text = "Home cards", Style = (Style)Application.Current.FindResource("Title"), Margin = new Thickness(0, 0, 0, 4) });
        cards.Children.Add(new TextBlock { Text = "Hidden cards keep their slot and return to it when shown again.", Style = (Style)Application.Current.FindResource("Muted"), Margin = new Thickness(0, 0, 0, 12) });
        foreach (var c in layout.Ordered)
        {
            var id = c.Id;
            cards.Children.Add(UiKit.Row(c.Title, null, UiKit.Toggle(layout.IsVisible(id), v => layout.SetVisible(id, v))));
        }
        page.Children.Add(cards);
        return page;
    }

    static FrameworkElement SliderWithReadout(int initial, int min, int max, string suffix, Action<int> onChanged, string name)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Width = 140, Minimum = min, Maximum = max, Value = Math.Clamp(initial, min, max), IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(slider, name);
        var readout = new TextBlock { Text = $"{(int)slider.Value}{suffix}", Width = 40, TextAlignment = TextAlignment.Right, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        readout.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Typography.SetNumeralAlignment(readout, FontNumeralAlignment.Tabular);
        slider.ValueChanged += (_, e) =>
        {
            var val = (int)Math.Round(e.NewValue);
            readout.Text = $"{val}{suffix}";
            onChanged(val);
        };
        panel.Children.Add(slider);
        panel.Children.Add(readout);
        return panel;
    }
}
