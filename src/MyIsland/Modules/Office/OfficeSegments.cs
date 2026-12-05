using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Office;

/// <summary>
/// Dynamic Island segments for Office:
/// - Compact &amp; Pill Live Activity indicator (<c>Office · 65%</c>) while background batch jobs run
/// - <c>OfficeGlance</c> 5-second completion pop-up under the collapsed pill with 3 quick actions:
///   Mở tệp, Mở thư mục, Gửi sang Transfer.
/// </summary>
internal static class OfficeSegments
{
    const string OfficeGlyph = "\uE8A5";

    public static FrameworkElement CompactIndicator(OfficeState st) =>
        CreateProgressChip(st, compact: true);

    public static FrameworkElement PillIndicator(OfficeState st) =>
        CreateProgressChip(st, compact: false);

    static FrameworkElement CreateProgressChip(OfficeState st, bool compact)
    {
        var icon = new TextBlock
        {
            Style = (Style)Application.Current.FindResource("Glyph"),
            Text = OfficeGlyph,
            FontSize = compact ? 11 : 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var label = new TextBlock
        {
            FontSize = compact ? 11 : 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(label, TextBlock.TextProperty, st, nameof(OfficeState.PillProgressText));

        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        inner.Children.Add(icon);
        inner.Children.Add(label);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(99),
            Padding = compact ? new Thickness(6, 2, 7, 2) : new Thickness(7, 2, 8, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = inner,
        };
        chip.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        chip.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        UiKit.Bind(chip, FrameworkElement.ToolTipProperty, st, nameof(OfficeState.ProgressSummary));
        UiKit.Bind(chip, AutomationProperties.NameProperty, st, nameof(OfficeState.PillProgressText));
        PillSlot.SetPriority(chip, 15);
        return UiKit.BindVisible(chip, st, nameof(OfficeState.IsRunning));
    }

    public static FrameworkElement Glance(
        OfficeState st,
        Action onOpenFile,
        Action onOpenFolder,
        Action onSendToTransfer,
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
        UiKit.Bind(glyph, TextBlock.TextProperty, st, nameof(OfficeState.GlanceGlyph));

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
            MaxWidth = 210,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(title, TextBlock.TextProperty, st, nameof(OfficeState.GlanceTitle));

        var meta = new TextBlock
        {
            FontSize = 11,
            MaxWidth = 210,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Bind(meta, TextBlock.TextProperty, st, nameof(OfficeState.GlanceMeta));

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4) };
        textCol.Children.Add(title);
        textCol.Children.Add(meta);

        var openFileBtn = MakeGlanceButton(Loc.T("glance.open_file"), Loc.T("glance.open_file_tip"), onOpenFile, accent: true);
        var openFolderBtn = MakeGlanceButton(Loc.T("glance.folder"), Loc.T("glance.open_folder_tip"), onOpenFolder);
        var transferBtn = MakeGlanceButton(Loc.T("glance.send_transfer"), Loc.T("glance.send_transfer_tip"), onSendToTransfer);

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
        actions.Children.Add(transferBtn);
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
            transferBtn.Content = Loc.T("glance.send_transfer");
            transferBtn.ToolTip = Loc.T("glance.send_transfer_tip");
            AutomationProperties.SetName(transferBtn, Loc.T("glance.send_transfer_tip"));
            dismissBtn.ToolTip = Loc.T("glance.dismiss");
            AutomationProperties.SetName(dismissBtn, Loc.T("glance.dismiss"));
        });

        GlanceSlot.SetSuppressHoverOpen(row, true);
        UiKit.Bind(row, GlanceSlot.PriorityProperty, st, nameof(OfficeState.GlancePriority));
        return UiKit.BindVisible(row, st, nameof(OfficeState.HasGlance));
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
