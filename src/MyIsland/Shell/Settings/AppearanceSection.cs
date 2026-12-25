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
    static readonly int[] ScalePresets = [85, 100, 110, 120];

    static readonly (VisualPreset Preset, string NameKey, string HintKey, string SwatchBg, string SwatchAccent)[] Presets =
    [
        (VisualPreset.Obsidian, "settings.appearance.preset.obsidian", "settings.appearance.preset.obsidian_hint", "#0B0B0D", "#5B9DFF"),
        (VisualPreset.FrostedGlass, "settings.appearance.preset.frosted", "settings.appearance.preset.frosted_hint", "#181B21", "#7DD3FC"),
        (VisualPreset.LinearSlate, "settings.appearance.preset.slate", "settings.appearance.preset.slate_hint", "#0F1115", "#6366F1"),
        (VisualPreset.WarmPaper, "settings.appearance.preset.paper", "settings.appearance.preset.paper_hint", "#F6F2EA", "#C27803"),
        (VisualPreset.FluentMica, "settings.appearance.preset.mica", "settings.appearance.preset.mica_hint", "#1C1D22", "#60CDFF"),
        (VisualPreset.MonochromeInk, "settings.appearance.preset.ink", "settings.appearance.preset.ink_hint", "#09090A", "#F5F5F7"),
    ];

    static readonly (MusicVisualizerStyle Style, string LabelKey)[] VisualizerStyles =
    [
        (MusicVisualizerStyle.ClassicBars, "settings.appearance.vis.classic"),
        (MusicVisualizerStyle.MirrorWave, "settings.appearance.vis.mirror"),
        (MusicVisualizerStyle.PulseRing, "settings.appearance.vis.pulse"),
        (MusicVisualizerStyle.EqualizerDots, "settings.appearance.vis.dots"),
        (MusicVisualizerStyle.SpectrumLine, "settings.appearance.vis.line"),
        (MusicVisualizerStyle.None, "settings.appearance.vis.none"),
    ];

    public static FrameworkElement Create(GeneralSettings gs, CardLayout layout)
    {
        var page = UiKit.Page(Loc.T("settings.appearance.title"));

        // Theme: segmented control
        var seg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (mode, labelKey) in new[]
        {
            (ThemeChoice.System, "settings.appearance.theme_system"),
            (ThemeChoice.Dark, "settings.appearance.theme_dark"),
            (ThemeChoice.Light, "settings.appearance.theme_light"),
        })
        {
            var m = mode;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = Loc.T(labelKey), GroupName = "theme", IsChecked = gs.Theme == m };
            rb.Checked += (_, _) => gs.Theme = m;
            seg.Children.Add(rb);
        }
        var segBox = new Border { CornerRadius = new CornerRadius(8), Child = seg };
        segBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.theme"), Loc.T("settings.appearance.theme_hint"), segBox));

        // Visual Presets (6 presets in a 3x2 grid)
        var presetLabel = new TextBlock { Text = Loc.T("settings.appearance.preset_label"), FontSize = 13, Margin = new Thickness(0, 4, 0, 8) };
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
        foreach (var (preset, nameKey, hintKey, swatchBg, swatchAccent) in Presets)
        {
            var p = preset;
            var presetName = Loc.T(nameKey);
            var hint = Loc.T(hintKey);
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
            var sub = new TextBlock { Text = hint, Style = (Style)Application.Current.FindResource("Caption"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(title);
            textStack.Children.Add(sub);

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(dot);
            row.Children.Add(textStack);

            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 12, 8),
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
        foreach (var (style, labelKey) in new[] { (IslandStyle.DynamicIsland, "settings.appearance.island_dynamic"), (IslandStyle.Notch, "settings.appearance.island_notch") })
        {
            var st = style;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = Loc.T(labelKey), GroupName = "islandStyle", IsChecked = gs.IslandStyle == st };
            rb.Checked += (_, _) => gs.IslandStyle = st;
            styleSeg.Children.Add(rb);
        }
        var styleBox = new Border { CornerRadius = new CornerRadius(8), Child = styleSeg };
        styleBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.island_style"), Loc.T("settings.appearance.island_style_hint"), styleBox));

        // Island zoom (UiScale): slider 85%-120% (step 5%) + quick presets 85%, 100%, 110%, 120%
        var currentScalePct = (int)Math.Round(NotchWindow.ClampUiScale(gs.UiScale) * 100);
        var scaleHost = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Right };
        var scaleTop = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var scaleSlider = new Slider
        {
            Width = 148,
            Minimum = 85,
            Maximum = 120,
            SmallChange = 5,
            LargeChange = 10,
            TickFrequency = 5,
            IsSnapToTickEnabled = true,
            Value = currentScalePct,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(scaleSlider, "island-scale-slider");
        AutomationProperties.SetName(scaleSlider, Loc.T("settings.appearance.island_scale"));
        var scaleReadout = new TextBlock
        {
            Text = $"{currentScalePct}%",
            Width = 44,
            TextAlignment = TextAlignment.Right,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        scaleReadout.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(scaleReadout, FontNumeralAlignment.Tabular);
        scaleTop.Children.Add(scaleSlider);
        scaleTop.Children.Add(scaleReadout);

        var scaleChipsPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var scaleChipButtons = new List<(int Pct, Button Btn)>();
        var syncingScale = false;

        void MarkScaleChips(int pct)
        {
            foreach (var (p, btn) in scaleChipButtons)
            {
                bool active = p == pct;
                btn.Style = (Style)Application.Current.FindResource(active ? "AccentButton" : (object)typeof(Button));
            }
        }

        foreach (var pct in ScalePresets)
        {
            var p = pct;
            var btn = new Button
            {
                Content = $"{p}%",
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 11,
                Margin = new Thickness(scaleChipButtons.Count == 0 ? 0 : 4, 0, 0, 0),
                ToolTip = $"{p}%",
            };
            AutomationProperties.SetAutomationId(btn, $"island-scale-{p}");
            btn.Click += (_, _) =>
            {
                syncingScale = true;
                scaleSlider.Value = p;
                syncingScale = false;
                scaleReadout.Text = $"{p}%";
                gs.UiScale = p / 100.0;
                MarkScaleChips(p);
            };
            scaleChipButtons.Add((p, btn));
            scaleChipsPanel.Children.Add(btn);
        }

        scaleSlider.ValueChanged += (_, e) =>
        {
            var pct = (int)Math.Round(e.NewValue / 5.0) * 5;
            pct = Math.Clamp(pct, 85, 120);
            scaleReadout.Text = $"{pct}%";
            MarkScaleChips(pct);
            if (!syncingScale) gs.UiScale = pct / 100.0;
        };
        MarkScaleChips(currentScalePct);
        scaleHost.Children.Add(scaleTop);
        scaleHost.Children.Add(scaleChipsPanel);
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.island_scale"), Loc.T("settings.appearance.island_scale_hint"), scaleHost));

        // Drop-down panel mode: open at Expanded pill width with a vertical drop-down motion
        var dropToggle = UiKit.Toggle(gs.PanelMatchExpanded, v => gs.PanelMatchExpanded = v);
        AutomationProperties.SetAutomationId(dropToggle, "panel-match-expanded-toggle");
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.panel_match_expanded"), Loc.T("settings.appearance.panel_match_expanded_hint"), dropToggle));

        // Per-state pill widths (0 = Auto)
        var widthGroup = new List<FrameworkElement>
        {
            UiKit.SettingsRow(Loc.T("settings.appearance.pill_width_compact"), Loc.T("settings.appearance.pill_width_compact_hint"),
                StateWidthControl(gs.CompactPillWidth, NotchWindow.CompactWidthMin, NotchWindow.CompactWidthMax, 260,
                    v => gs.CompactPillWidth = v, "compact-pill-width", Loc.T("settings.appearance.pill_width_compact"))),
            UiKit.SettingsRow(Loc.T("settings.appearance.pill_width_expanded"), Loc.T("settings.appearance.pill_width_expanded_hint"),
                StateWidthControl(gs.ExpandedPillWidth, NotchWindow.ExpandedWidthMin, NotchWindow.ExpandedWidthMax, 480,
                    v => gs.ExpandedPillWidth = v, "expanded-pill-width", Loc.T("settings.appearance.pill_width_expanded"))),
            UiKit.SettingsRow(Loc.T("settings.appearance.pill_width_morph"), Loc.T("settings.appearance.pill_width_morph_hint"),
                StateWidthControl(gs.MorphAlertWidth, NotchWindow.MorphWidthMin, NotchWindow.MorphWidthMax, 320,
                    v => gs.MorphAlertWidth = v, "morph-alert-width", Loc.T("settings.appearance.pill_width_morph"))),
            UiKit.SettingsRow(Loc.T("settings.appearance.pill_width_peek"), Loc.T("settings.appearance.pill_width_peek_hint"),
                StateWidthControl(gs.PeekPillWidth, NotchWindow.PeekWidthMin, NotchWindow.PeekWidthMax, 300,
                    v => gs.PeekPillWidth = v, "peek-pill-width", Loc.T("settings.appearance.pill_width_peek"))),
        };
        page.Children.Add(UiKit.SettingsGroup(widthGroup, Loc.T("settings.appearance.pill_widths_group")));

        // Accent swatches + custom HEX input
        var accentPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rings = new List<(Border ring, string hex)>();
        var hexBox = new TextBox { Width = 96, Padding = new Thickness(8, 6, 8, 6), Text = gs.AccentColor, FontSize = 12, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        AutomationProperties.SetName(hexBox, Loc.T("settings.appearance.accent"));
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
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.accent"), Loc.T("settings.appearance.accent_hint"), accentPanel));

        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.win_accent"), Loc.T("settings.appearance.win_accent_hint"), UiKit.Toggle(gs.UseWindowsAccent, v => gs.UseWindowsAccent = v)));
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.album_accent"), Loc.T("settings.appearance.album_accent_hint"), UiKit.Toggle(gs.AdaptiveAlbumAccent, v => gs.AdaptiveAlbumAccent = v)));

        // Music Visualizer
        var visGroup = new List<FrameworkElement>();
        var visRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var visCombo = new ComboBox { Width = 148, Margin = new Thickness(0, 0, 12, 0) };
        AutomationProperties.SetName(visCombo, Loc.T("settings.appearance.vis_style"));
        foreach (var (_, labelKey) in VisualizerStyles) visCombo.Items.Add(Loc.T(labelKey));
        visCombo.SelectedIndex = Math.Max(0, Array.FindIndex(VisualizerStyles, x => x.Style == gs.VisualizerStyle));

        var previewHost = new Border
        {
            Height = 28, MinWidth = 44, Padding = new Thickness(8, 0, 8, 0),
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
        visGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.vis_style"), Loc.T("settings.appearance.vis_style_hint"), visRow));

        var visColorSeg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (mode, labelKey) in new[]
        {
            (VisualizerColorMode.Accent, "settings.appearance.vis_accent"),
            (VisualizerColorMode.Artwork, "settings.appearance.vis_artwork"),
            (VisualizerColorMode.Neutral, "settings.appearance.vis_neutral")
        })
        {
            var m = mode;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = Loc.T(labelKey), GroupName = "visColor", IsChecked = gs.VisualizerColorMode == m };
            rb.Checked += (_, _) => { gs.VisualizerColorMode = m; previewHost.Child = MusicVisualizer.CreatePreview(gs); };
            visColorSeg.Children.Add(rb);
        }
        var visColorBox = new Border { CornerRadius = new CornerRadius(8), Child = visColorSeg };
        visColorBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        visGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.vis_color"), Loc.T("settings.appearance.vis_color_hint"), visColorBox));
        page.Children.Add(UiKit.SettingsGroup(visGroup, Loc.T("settings.appearance.vis_group")));

        // Glass custom background (static images, GIF, Animated WebP, MP4)
        var bgGroup = new List<FrameworkElement>();
        var bgPick = new Button { Content = Loc.T("settings.appearance.bg_choose_media") };
        var bgClear = new Button { Content = Loc.T("settings.appearance.remove"), Margin = new Thickness(8, 0, 0, 0), IsEnabled = !string.IsNullOrEmpty(gs.BackgroundImagePath) };

        var bgStatus = new TextBlock
        {
            Style = (Style)Application.Current.FindResource("Caption"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(bgStatus, "bg-media-status");

        var bgAnimateToggle = UiKit.Toggle(gs.AnimateBackgroundInPill, v => gs.AnimateBackgroundInPill = v);
        AutomationProperties.SetAutomationId(bgAnimateToggle, "bg-animate-pill-toggle");
        var bgAnimateRow = UiKit.SettingsRow(
            Loc.T("settings.appearance.bg_animate_pill"),
            Loc.T("settings.appearance.bg_animate_pill_hint"),
            bgAnimateToggle);
        AutomationProperties.SetAutomationId(bgAnimateRow, "bg-animate-pill-row");

        var bgPillOnlyHint = new TextBlock
        {
            Text = Loc.T("settings.appearance.bg_pill_only_hint"),
            Style = (Style)Application.Current.FindResource("Caption"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
        };
        bgPillOnlyHint.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        AutomationProperties.SetAutomationId(bgPillOnlyHint, "bg-pill-only-hint");

        bool currentBgAnimated = MyIsland.Theme.BackdropMedia.BackdropMediaProbe.ProbeIsAnimated(gs.BackgroundImagePath);

        void SyncAnimatedUi()
        {
            bgAnimateRow.Visibility = currentBgAnimated ? Visibility.Visible : Visibility.Collapsed;
            var showPillHint = currentBgAnimated && gs.BackgroundScope == BackgroundScope.PillOnly && !gs.AnimateBackgroundInPill;
            bgPillOnlyHint.Visibility = showPillHint ? Visibility.Visible : Visibility.Collapsed;
        }
        bgAnimateToggle.Checked += (_, _) => SyncAnimatedUi();
        bgAnimateToggle.Unchecked += (_, _) => SyncAnimatedUi();

        var scopeSeg = new StackPanel { Orientation = Orientation.Horizontal };
        RadioButton? pillAndPanelRadio = null;
        foreach (var (sc, labelKey, autoId) in new[]
        {
            (BackgroundScope.PillOnly, "settings.appearance.bg_pill_only", "bg-scope-pill"),
            (BackgroundScope.PanelOnly, "settings.appearance.bg_panel_only", "bg-scope-panel"),
            (BackgroundScope.PillAndPanel, "settings.appearance.bg_pill_panel", "bg-scope-both"),
        })
        {
            var s = sc;
            var rb = new RadioButton { Style = (Style)Application.Current.FindResource("SegmentButton"), Content = Loc.T(labelKey), GroupName = "bgScope", IsChecked = gs.BackgroundScope == s };
            AutomationProperties.SetAutomationId(rb, autoId);
            rb.Checked += (_, _) => { gs.BackgroundScope = s; SyncAnimatedUi(); };
            if (sc == BackgroundScope.PillAndPanel) pillAndPanelRadio = rb;
            scopeSeg.Children.Add(rb);
        }
        var scopeBox = new Border { CornerRadius = new CornerRadius(8), Child = scopeSeg };
        scopeBox.SetResourceReference(Border.BackgroundProperty, "ControlBrush");

        var (blurControl, blurSlider) = SliderWithReadout(gs.BackgroundBlur, 0, 24, "", v => gs.BackgroundBlur = v, Loc.T("settings.appearance.bg_blur"));

        void ShowBgStatus(string text, bool isError)
        {
            bgStatus.Text = text;
            bgStatus.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : "TextSecondaryBrush");
            bgStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        bgPick.Click += async (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Background media|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.mp4|Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp|Animated (GIF, WebP, MP4)|*.gif;*.webp;*.mp4|All files|*.*",
            };
            if (dlg.ShowDialog() != true) return;

            bgPick.IsEnabled = false;
            try
            {
                var selected = dlg.FileName;
                var probe = await Task.Run(() => MyIsland.Theme.BackdropMedia.BackdropMediaProbe.Probe(selected));
                if (!probe.Ok)
                {
                    ShowBgStatus(Loc.T("settings.appearance.bg_error_unsupported"), isError: true);
                    return;
                }

                string imported;
                try
                {
                    imported = BackgroundBlur.ImportImage(selected, gs.BackgroundImagePath);
                }
                catch (Exception ex)
                {
                    ShowBgStatus(Loc.F("settings.appearance.bg_error_copy", ex.Message), isError: true);
                    return;
                }

                gs.BackgroundImagePath = imported;
                gs.BackgroundBlur = 0;
                gs.BackgroundScope = BackgroundScope.PillAndPanel;
                blurSlider.Value = 0;
                if (pillAndPanelRadio is not null) pillAndPanelRadio.IsChecked = true;
                bgClear.IsEnabled = true;
                currentBgAnimated = probe.IsAnimated;
                ShowBgStatus(
                    probe.IsAnimated
                        ? Loc.F("settings.appearance.bg_status_animated", probe.Width, probe.Height)
                        : Loc.T("settings.appearance.bg_status_static"),
                    isError: false);
                SyncAnimatedUi();
            }
            finally
            {
                bgPick.IsEnabled = true;
            }
        };
        bgClear.Click += (_, _) =>
        {
            BackgroundBlur.DeleteManagedFile(gs.BackgroundImagePath);
            gs.BackgroundImagePath = "";
            gs.AnimateBackgroundInPill = false;
            bgAnimateToggle.IsChecked = false;
            bgClear.IsEnabled = false;
            currentBgAnimated = false;
            ShowBgStatus("", isError: false);
            SyncAnimatedUi();
        };
        var bgBtns = new StackPanel { Orientation = Orientation.Horizontal };
        bgBtns.Children.Add(bgPick);
        bgBtns.Children.Add(bgClear);
        bgGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.bg_image"), Loc.T("settings.appearance.bg_image_hint"), bgBtns));
        bgGroup.Add(bgStatus);
        bgGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.bg_scope"), Loc.T("settings.appearance.bg_scope_hint"), scopeBox));
        bgGroup.Add(bgAnimateRow);
        bgGroup.Add(bgPillOnlyHint);
        bgGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.bg_blur"), Loc.T("settings.appearance.bg_blur_hint"), blurControl));
        bgGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.bg_focal_x"), Loc.T("settings.appearance.bg_focal_x_hint"), SliderWithReadout(gs.BackgroundFocalX, 0, 100, "%", v => gs.BackgroundFocalX = v, Loc.T("settings.appearance.bg_focal_x")).Panel));
        bgGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.bg_focal_y"), Loc.T("settings.appearance.bg_focal_y_hint"), SliderWithReadout(gs.BackgroundFocalY, 0, 100, "%", v => gs.BackgroundFocalY = v, Loc.T("settings.appearance.bg_focal_y")).Panel));
        bgGroup.Add(UiKit.SettingsRow(Loc.T("settings.appearance.bg_scrim"), Loc.T("settings.appearance.bg_scrim_hint"), SliderWithReadout(gs.BackgroundScrimOpacity, 25, 85, "%", v => gs.BackgroundScrimOpacity = v, Loc.T("settings.appearance.bg_scrim")).Panel));
        SyncAnimatedUi();
        page.Children.Add(UiKit.SettingsGroup(bgGroup, Loc.T("settings.appearance.bg_group")));

        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.reduce_motion"), Loc.T("settings.appearance.reduce_motion_hint"), UiKit.Toggle(gs.ReduceMotion, v => gs.ReduceMotion = v)));

        // Profile
        var name = new TextBox { Width = 200, Text = gs.ProfileName };
        name.TextChanged += (_, _) => gs.ProfileName = name.Text;
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.display_name"), Loc.T("settings.appearance.display_name_hint"), name));

        var pick = new Button { Content = Loc.T("settings.appearance.choose_image") };
        var clear = new Button { Content = Loc.T("settings.appearance.remove"), Margin = new Thickness(8, 0, 0, 0) };
        pick.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*" };
            if (dlg.ShowDialog() == true) gs.ProfileImagePath = dlg.FileName;
        };
        clear.Click += (_, _) => gs.ProfileImagePath = "";
        var pp = new StackPanel { Orientation = Orientation.Horizontal };
        pp.Children.Add(pick);
        pp.Children.Add(clear);
        page.Children.Add(UiKit.Row(Loc.T("settings.appearance.profile_image"), Loc.T("settings.appearance.profile_image_hint"), pp));

        // Cards
        var cards = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        cards.Children.Add(new TextBlock { Text = Loc.T("settings.appearance.home_cards"), Style = (Style)Application.Current.FindResource("Title"), Margin = new Thickness(0, 0, 0, 4) });
        cards.Children.Add(new TextBlock { Text = Loc.T("settings.appearance.home_cards_hint"), Style = (Style)Application.Current.FindResource("Caption"), FontSize = 12, Margin = new Thickness(0, 0, 0, 12) });
        foreach (var c in layout.Ordered)
        {
            var id = c.Id;
            cards.Children.Add(UiKit.Row(c.Title, null, UiKit.Toggle(layout.IsVisible(id), v => layout.SetVisible(id, v))));
        }
        page.Children.Add(cards);
        return page;
    }

    static FrameworkElement StateWidthControl(int initial, int min, int max, int autoAnchor, Action<int> onChanged, string id, string name)
    {
        var current = NotchWindow.ClampPillWidth(initial, min, max);
        var autoLabel = Loc.T("settings.appearance.pill_width_auto");
        var resetLabel = Loc.T("settings.appearance.pill_width_reset");
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        var slider = new Slider
        {
            Width = 140,
            Minimum = min,
            Maximum = max,
            SmallChange = NotchWindow.PillWidthStep,
            LargeChange = NotchWindow.PillWidthStep * 4,
            TickFrequency = NotchWindow.PillWidthStep,
            IsSnapToTickEnabled = true,
            Value = current > 0 ? current : Math.Clamp(autoAnchor, min, max),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(slider, id + "-slider");
        AutomationProperties.SetName(slider, name);

        var readout = new TextBlock
        {
            Text = current > 0 ? $"{current} px" : autoLabel,
            Width = 60,
            TextAlignment = TextAlignment.Right,
            FontSize = 12,
            FontWeight = current > 0 ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };
        readout.SetResourceReference(TextBlock.ForegroundProperty, current > 0 ? "TextPrimaryBrush" : "TextSecondaryBrush");
        Typography.SetNumeralAlignment(readout, FontNumeralAlignment.Tabular);

        var autoBtn = new Button
        {
            Content = resetLabel,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 11,
            IsEnabled = current > 0,
            ToolTip = $"{autoLabel} · {name}",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(autoBtn, id + "-auto");

        var syncing = false;
        void ShowState(int val)
        {
            var isCustom = val > 0;
            readout.Text = isCustom ? $"{val} px" : autoLabel;
            readout.FontWeight = isCustom ? FontWeights.SemiBold : FontWeights.Normal;
            readout.SetResourceReference(TextBlock.ForegroundProperty, isCustom ? "TextPrimaryBrush" : "TextSecondaryBrush");
            autoBtn.IsEnabled = isCustom;
        }

        slider.ValueChanged += (_, e) =>
        {
            if (syncing) return;
            var val = NotchWindow.ClampPillWidth((int)Math.Round(e.NewValue), min, max);
            ShowState(val);
            onChanged(val);
        };
        autoBtn.Click += (_, _) =>
        {
            syncing = true;
            slider.Value = Math.Clamp(autoAnchor, min, max);
            syncing = false;
            ShowState(0);
            onChanged(0);
        };

        panel.Children.Add(slider);
        panel.Children.Add(readout);
        panel.Children.Add(autoBtn);
        return panel;
    }

    static (FrameworkElement Panel, Slider Slider) SliderWithReadout(int initial, int min, int max, string suffix, Action<int> onChanged, string name)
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
        return (panel, slider);
    }
}
