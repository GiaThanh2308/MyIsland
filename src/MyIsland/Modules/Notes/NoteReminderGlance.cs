using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Notes;

/// <summary>
/// Glance strip reminder pop-up card shown under the Dynamic Island when a note reminder is due.
/// Priority <see cref="GlancePriority.NoteReminder"/> overrides Lyrics (<see cref="GlancePriority.Default"/>)
/// and provides 3 quick actions: Hoàn thành, Hoãn 10 phút, and Mở ghi chú.
/// </summary>
internal static class NoteReminderGlance
{
    public static FrameworkElement Create(NoteState state, Action<NoteItem> onComplete, Action<NoteItem> onSnooze, Action<NoteItem> onOpen)
    {
        var iconGlyph = UiKit.Glyph("\uEA8F", 13, "OnAccentBrush");
        iconGlyph.HorizontalAlignment = HorizontalAlignment.Center;
        iconGlyph.VerticalAlignment = VerticalAlignment.Center;
        var iconTile = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 9, 2),
            Child = iconGlyph,
        };
        iconTile.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

        var titleText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 170,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var timeBadge = new TextBlock
        {
            FontSize = 10.5,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        timeBadge.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var line1 = new StackPanel { Orientation = Orientation.Horizontal };
        line1.Children.Add(titleText);
        line1.Children.Add(timeBadge);

        var bodyText = new TextBlock
        {
            FontSize = 11,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        };
        bodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var centerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 10, 2) };
        centerStack.Children.Add(line1);
        centerStack.Children.Add(bodyText);

        var btnComplete = ActionButton(Loc.T("glance.note.complete"), Loc.T("glance.note.complete_tip"), accent: true, () => { if (state.ActiveReminder is { } n) onComplete(n); });
        var btnSnooze = ActionButton(Loc.T("glance.note.snooze"), Loc.T("glance.note.snooze_tip"), accent: false, () => { if (state.ActiveReminder is { } n) onSnooze(n); });
        var btnOpen = ActionButton(Loc.T("glance.note.open"), Loc.T("glance.note.open_tip"), accent: false, () => { if (state.ActiveReminder is { } n) onOpen(n); });

        void ApplyLang()
        {
            btnComplete.Content = Loc.T("glance.note.complete");
            btnComplete.ToolTip = Loc.T("glance.note.complete_tip");
            AutomationProperties.SetName(btnComplete, (string)btnComplete.Content);
            btnSnooze.Content = Loc.T("glance.note.snooze");
            btnSnooze.ToolTip = Loc.T("glance.note.snooze_tip");
            AutomationProperties.SetName(btnSnooze, (string)btnSnooze.Content);
            btnOpen.Content = Loc.T("glance.note.open");
            btnOpen.ToolTip = Loc.T("glance.note.open_tip");
            AutomationProperties.SetName(btnOpen, (string)btnOpen.Content);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(btnComplete);
        actions.Children.Add(btnSnooze);
        actions.Children.Add(btnOpen);

        var root = new Grid { Margin = new Thickness(2, 5, 0, 5), Background = Brushes.Transparent };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconTile, 0);
        Grid.SetColumn(centerStack, 1);
        Grid.SetColumn(actions, 2);
        root.Children.Add(iconTile);
        root.Children.Add(centerStack);
        root.Children.Add(actions);

        root.MouseLeftButtonDown += (_, e) => e.Handled = true;
        root.MouseLeftButtonUp += (_, e) => e.Handled = true;

        void Sync()
        {
            var n = state.ActiveReminder;
            if (n is null)
            {
                root.Visibility = Visibility.Collapsed;
                GlanceSlot.SetPriority(root, GlancePriority.Default);
                GlanceSlot.SetSuppressHoverOpen(root, false);
                return;
            }

            var wasHidden = root.Visibility != Visibility.Visible;
            titleText.Text = n.DisplayTitle;
            timeBadge.Text = n.ReminderText.Length > 0 ? $"· {n.ReminderText}" : $"· {Loc.T("glance.note.badge")}";
            bodyText.Text = n.Snippet;

            GlanceSlot.SetPriority(root, GlancePriority.NoteReminder);
            GlanceSlot.SetSuppressHoverOpen(root, true);
            root.Visibility = Visibility.Visible;
            if (wasHidden && Motion.Enabled)
                root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
        }

        state.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NoteState.ActiveReminder)) Sync();
        };
        UiKit.Localize(root, () => { ApplyLang(); Sync(); });
        return root;
    }

    static Button ActionButton(string label, string tip, bool accent, Action click)
    {
        var btn = new Button
        {
            Content = label,
            ToolTip = tip,
            FontSize = 11,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
        };
        AutomationProperties.SetName(btn, label);
        if (accent) btn.Style = (Style)Application.Current.FindResource("AccentButton");
        btn.Click += (_, e) => { e.Handled = true; click(); };
        return btn;
    }
}
