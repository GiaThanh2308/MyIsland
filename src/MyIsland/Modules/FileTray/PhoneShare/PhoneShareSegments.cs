using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.FileTray;

/// <summary>
/// Dynamic Island segments for PhoneShare / Transfer:
/// - Compact &amp; Pill status indicator (LAN / 4G + transfer %)
/// - TransferGlance 5-second pop-up when a file or text is received from the phone (temporarily supersedes Lyrics).
/// </summary>
internal static class PhoneShareSegments
{
    public static FrameworkElement CompactIndicator(PhoneShareState st) =>
        CreatePillBadge(st, compact: true);

    public static FrameworkElement PillIndicator(PhoneShareState st) =>
        CreatePillBadge(st, compact: false);

    static FrameworkElement CreatePillBadge(PhoneShareState st, bool compact)
    {
        var dot = new Ellipse
        {
            Width = compact ? 6 : 7,
            Height = compact ? 6 : 7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        void SyncDotBrush() => dot.SetResourceReference(Shape.FillProperty, st.PillDotBrushKey);
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PhoneShareState.PillDotBrushKey)) SyncDotBrush();
        };
        SyncDotBrush();

        var label = new TextBlock
        {
            FontSize = compact ? 11 : 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(label, TextBlock.TextProperty, st, nameof(PhoneShareState.PillBadgeText));

        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        inner.Children.Add(dot);
        inner.Children.Add(label);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(99),
            Padding = compact ? new Thickness(6, 2, 6, 2) : new Thickness(7, 2, 8, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = inner,
        };
        chip.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        chip.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        UiKit.Bind(chip, FrameworkElement.ToolTipProperty, st, nameof(PhoneShareState.PillToolTip));
        UiKit.Bind(chip, AutomationProperties.NameProperty, st, nameof(PhoneShareState.PillToolTip));
        return UiKit.BindVisible(chip, st, nameof(PhoneShareState.ShowPillIndicator));
    }

    public static FrameworkElement Glance(
        PhoneShareState st,
        Action onOpenFile,
        Action onOpenFolder,
        Action onCopy,
        Action onDismiss)
    {
        var glyph = new TextBlock
        {
            Style = (Style)Application.Current.FindResource("Glyph"),
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        UiKit.Bind(glyph, TextBlock.TextProperty, st, nameof(PhoneShareState.GlanceGlyph));

        var iconFrame = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = glyph,
        };
        iconFrame.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        iconFrame.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");

        var title = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(title, TextBlock.TextProperty, st, nameof(PhoneShareState.GlanceTitle));

        var meta = new TextBlock
        {
            FontSize = 11,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Bind(meta, TextBlock.TextProperty, st, nameof(PhoneShareState.GlanceMeta));

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4) };
        textCol.Children.Add(title);
        textCol.Children.Add(meta);

        var openFileBtn = MakeGlanceButton(Loc.T("glance.open_file"), Loc.T("glance.open_file_tip"), onOpenFile, accent: true);
        var openFolderBtn = MakeGlanceButton(Loc.T("glance.folder"), Loc.T("glance.open_folder_tip"), onOpenFolder);
        var copyBtn = MakeGlanceButton(Loc.T("glance.copy"), Loc.T("glance.copy_text_tip"), onCopy);

        UiKit.BindVisible(openFileBtn, st, nameof(PhoneShareState.GlanceHasFile));
        UiKit.BindVisible(openFolderBtn, st, nameof(PhoneShareState.GlanceHasFile));

        void SyncCopyButtonStyle()
        {
            copyBtn.Style = (Style)Application.Current.FindResource(st.GlanceIsText ? "AccentButton" : (object)typeof(Button));
            copyBtn.ToolTip = Loc.T(st.GlanceIsText ? "glance.copy_text_tip" : "glance.copy_path_tip");
            AutomationProperties.SetName(copyBtn, (string)copyBtn.ToolTip);
        }
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PhoneShareState.GlanceIsText))
                SyncCopyButtonStyle();
        };
        SyncCopyButtonStyle();

        var dismissBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = 24,
            Height = 24,
            Content = Glyphs.Close,
            ToolTip = Loc.T("glance.dismiss"),
            Margin = new Thickness(4, 0, 0, 0),
        };
        AutomationProperties.SetName(dismissBtn, Loc.T("glance.dismiss"));
        dismissBtn.Click += (_, e) => { e.Handled = true; onDismiss(); };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(openFileBtn);
        actions.Children.Add(openFolderBtn);
        actions.Children.Add(copyBtn);
        actions.Children.Add(dismissBtn);

        var row = new Grid { Margin = new Thickness(0, 2, 0, 2), Background = Brushes.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconFrame, 0);
        Grid.SetColumn(textCol, 1);
        Grid.SetColumn(actions, 2);
        row.Children.Add(iconFrame);
        row.Children.Add(textCol);
        row.Children.Add(actions);

        row.MouseLeftButtonDown += (_, e) => e.Handled = true;
        row.MouseLeftButtonUp += (_, e) => e.Handled = true;

        UiKit.Localize(row, () =>
        {
            openFileBtn.Content = Loc.T("glance.open_file");
            openFileBtn.ToolTip = Loc.T("glance.open_file_tip");
            AutomationProperties.SetName(openFileBtn, Loc.T("glance.open_file_tip"));
            openFolderBtn.Content = Loc.T("glance.folder");
            openFolderBtn.ToolTip = Loc.T("glance.open_folder_tip");
            AutomationProperties.SetName(openFolderBtn, Loc.T("glance.open_folder_tip"));
            copyBtn.Content = Loc.T("glance.copy");
            SyncCopyButtonStyle();
            dismissBtn.ToolTip = Loc.T("glance.dismiss");
            AutomationProperties.SetName(dismissBtn, Loc.T("glance.dismiss"));
        });

        GlanceSlot.SetSuppressHoverOpen(row, true);
        UiKit.Bind(row, GlanceSlot.PriorityProperty, st, nameof(PhoneShareState.GlancePriority));
        return UiKit.BindVisible(row, st, nameof(PhoneShareState.HasGlance));
    }

    static Button MakeGlanceButton(string label, string tip, Action onClick, bool accent = false)
    {
        var b = new Button
        {
            Content = label,
            ToolTip = tip,
            FontSize = 11,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (accent) b.Style = (Style)Application.Current.FindResource("AccentButton");
        AutomationProperties.SetName(b, tip);
        b.Click += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }
}
