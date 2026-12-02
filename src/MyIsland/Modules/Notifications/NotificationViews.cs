using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Notifications;

/// <summary>Pill, glance and game bar views of the Notifications module. Built in code: no XAML parse on the cold start path.</summary>
internal static class NotificationSegments
{
    public static string LevelBrush(NoteLevel level) => level switch
    {
        NoteLevel.Success => "SuccessBrush", NoteLevel.Warning => "WarningBrush", NoteLevel.Error => "DangerBrush", _ => "AccentBrush",
    };

    /// <summary>Pill and game bar: bell and unread count. Collapsed while everything is read.</summary>
    public static FrameworkElement Unread(NotificationsState st)
    {
        var bell = UiKit.Glyph(NotifyIcons.Bell, 12, "AccentBrush");
        bell.VerticalAlignment = VerticalAlignment.Center;
        var count = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        UiKit.Bind(count, TextBlock.TextProperty, st, nameof(NotificationsState.UnreadText));
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(bell);
        p.Children.Add(count);
        var muted = UiKit.Glyph(NotificationMuteViews.MutedGlyph, 12, "WarningBrush");
        muted.ToolTip = "Notifications muted";
        AutomationProperties.SetName(muted, "Notifications muted");
        p.Children.Add(muted);
        void Sync()
        {
            muted.Visibility = st.Muted ? Visibility.Visible : Visibility.Collapsed;
            bell.Visibility = count.Visibility = st.HasUnread ? Visibility.Visible : Visibility.Collapsed;
            muted.Margin = new Thickness(st.HasUnread ? 6 : 0, 0, 0, 0);
            p.Visibility = st.HasUnread || st.Muted ? Visibility.Visible : Visibility.Collapsed;
        }
        st.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(NotificationsState.HasUnread) or nameof(NotificationsState.Muted)) Sync(); };
        Sync();
        return p;
    }

    /// <summary>
    /// Glance strip: switches between the compact 1-line alert ("App: Title") and the rounded 2-line Chat Message Pop-up card
    /// with app badge/icon, bold sender + muted app name, 2-line preview (or privacy fallback), +N burst badge, and quick close button.
    /// </summary>
    public static FrameworkElement Glance(NotificationsState st, Action<Note>? onClickChat = null, Action<Note>? onDismissToast = null)
    {
        // ----- 1. Standard 1-line toast -----
        var stdImage = new Image { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
        RenderOptions.SetBitmapScalingMode(stdImage, BitmapScalingMode.HighQuality);
        var stdGlyph = UiKit.Glyph("", 11);
        stdGlyph.VerticalAlignment = VerticalAlignment.Center;
        stdGlyph.Margin = new Thickness(0, 0, 7, 0);
        var stdText = new TextBlock { FontSize = 11, MaxWidth = 340, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var stdRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, Height = 22 };
        stdRow.Children.Add(stdImage);
        stdRow.Children.Add(stdGlyph);
        stdRow.Children.Add(stdText);

        // ----- 2. Chat Message Pop-up card -----
        var chatImageClip = new RectangleGeometry(new Rect(0, 0, 26, 26), 6, 6);
        chatImageClip.Freeze();
        var chatImage = new Image
        {
            Width = 26, Height = 26, Stretch = Stretch.Uniform, Clip = chatImageClip,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(chatImage, BitmapScalingMode.HighQuality);
        var badgeText = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var chatBadgeBg = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Child = badgeText };
        var chatIconTile = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 10, 2),
        };
        chatIconTile.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        chatIconTile.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        var iconGrid = new Grid();
        iconGrid.Children.Add(chatBadgeBg);
        iconGrid.Children.Add(chatImage);
        chatIconTile.Child = iconGrid;

        var senderText = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, MaxWidth = 175, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        senderText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var appText = new TextBlock { FontSize = 11, MaxWidth = 95, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        appText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        var line1 = new StackPanel { Orientation = Orientation.Horizontal };
        line1.Children.Add(senderText);
        line1.Children.Add(appText);

        var bodyText = new TextBlock
        {
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 32, LineHeight = 16, Margin = new Thickness(0, 2, 0, 0),
        };
        bodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var centerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 10, 2), MinWidth = 190, MaxWidth = 265 };
        centerStack.Children.Add(line1);
        centerStack.Children.Add(bodyText);

        var burstLabel = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        burstLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        var burstChip = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Child = burstLabel };
        burstChip.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");

        var closeBtn = new Button
        {
            Width = 22, Height = 22, Padding = new Thickness(0), Cursor = Cursors.Hand,
            Content = NotifyIcons.Dismiss, ToolTip = "Đóng",
        };
        AutomationProperties.SetName(closeBtn, "Close chat popup");
        closeBtn.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        closeBtn.Template = BuildDismissTemplate();
        closeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (st.Toast is { } cur) onDismissToast?.Invoke(cur);
        };

        var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        rightPanel.Children.Add(burstChip);
        rightPanel.Children.Add(closeBtn);

        var chatCard = new Grid { Margin = new Thickness(2, 6, 0, 6), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        chatCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        chatCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        chatCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(chatIconTile, 0);
        Grid.SetColumn(centerStack, 1);
        Grid.SetColumn(rightPanel, 2);
        chatCard.Children.Add(chatIconTile);
        chatCard.Children.Add(centerStack);
        chatCard.Children.Add(rightPanel);
        chatCard.MouseLeftButtonDown += (_, e) => e.Handled = true;
        chatCard.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (st.Toast is { IsChatMessage: true } cur) onClickChat?.Invoke(cur);
        };

        var root = new Grid();
        root.Children.Add(stdRow);
        root.Children.Add(chatCard);

        Note? wiredIconNote = null;
        void RefreshIcon(Note n)
        {
            if (n.IsChatMessage)
            {
                chatImage.Source = n.Icon;
                chatImage.Visibility = n.HasIcon ? Visibility.Visible : Visibility.Collapsed;
                chatBadgeBg.Visibility = n.HasIcon ? Visibility.Collapsed : Visibility.Visible;
                chatBadgeBg.Background = TryFrozenHexBrush(n.ChatAccentHex);
                badgeText.Text = n.App.Length > 0 ? char.ToUpperInvariant(n.App[0]).ToString() : "C";
            }
            else
            {
                stdImage.Source = n.Icon;
                stdImage.Visibility = n.HasIcon ? Visibility.Visible : Visibility.Collapsed;
                stdGlyph.Visibility = n.HasIcon ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        void OnNotePropertyChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (s is Note n && n == st.Toast && e.PropertyName is nameof(Note.Icon) or nameof(Note.HasIcon))
                RefreshIcon(n);
        }

        void Sync()
        {
            if (wiredIconNote is not null)
            {
                wiredIconNote.PropertyChanged -= OnNotePropertyChanged;
                wiredIconNote = null;
            }

            var n = st.Toast;
            if (n is null)
            {
                root.Visibility = Visibility.Collapsed;
                stdImage.Source = null;
                chatImage.Source = null;
                GlanceSlot.SetPriority(root, GlancePriority.Default);
                GlanceSlot.SetSuppressHoverOpen(root, false);
                return;
            }

            wiredIconNote = n;
            n.PropertyChanged += OnNotePropertyChanged;

            if (n.IsChatMessage)
            {
                var wasHidden = chatCard.Visibility != Visibility.Visible || root.Visibility != Visibility.Visible;
                stdRow.Visibility = Visibility.Collapsed;
                chatCard.Visibility = Visibility.Visible;
                senderText.Text = n.Title;
                appText.Text = $"· {n.App}";
                if (st.ChatPrivacyMode)
                {
                    bodyText.Text = "Có tin nhắn mới";
                    bodyText.FontStyle = FontStyles.Italic;
                    bodyText.Visibility = Visibility.Visible;
                }
                else if (n.Body.Length > 0)
                {
                    bodyText.Text = n.Body;
                    bodyText.FontStyle = FontStyles.Normal;
                    bodyText.Visibility = Visibility.Visible;
                }
                else
                {
                    bodyText.Text = "";
                    bodyText.Visibility = Visibility.Collapsed;
                }
                burstChip.Visibility = st.ChatBurstCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                burstLabel.Text = $"+{st.ChatBurstCount}";
                RefreshIcon(n);
                // Set priority before showing so ShellController.UpdateGlance immediately hides lower-priority Glance strips (e.g. Media).
                GlanceSlot.SetPriority(root, GlancePriority.ChatPopup);
                GlanceSlot.SetSuppressHoverOpen(root, true);
                root.Visibility = Visibility.Visible;
                if (wasHidden && Motion.Enabled)
                    chatCard.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
            }
            else
            {
                chatCard.Visibility = Visibility.Collapsed;
                stdRow.Visibility = Visibility.Visible;
                stdText.Text = $"{n.App}: {n.Title}";
                stdGlyph.Text = n.Glyph;
                stdGlyph.SetResourceReference(TextBlock.ForegroundProperty, LevelBrush(n.Level));
                RefreshIcon(n);
                var prio = n.Pending || n.Priority >= GlancePriority.AgentPriority ? GlancePriority.AgentPriority : n.Priority;
                GlanceSlot.SetPriority(root, prio);
                GlanceSlot.SetSuppressHoverOpen(root, false);
                root.Visibility = Visibility.Visible;
            }
        }

        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NotificationsState.Toast) or nameof(NotificationsState.ChatBurstCount) or nameof(NotificationsState.ChatPrivacyMode))
                Sync();
        };
        Sync();
        return root;
    }

    static Brush TryFrozenHexBrush(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }
        }
        catch { }
        var fallback = new SolidColorBrush(Color.FromRgb(0x5B, 0x9D, 0xFF));
        fallback.Freeze();
        return fallback;
    }

    static ControlTemplate BuildDismissTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        var glyph = new FrameworkElementFactory(typeof(TextBlock));
        glyph.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        glyph.SetValue(TextBlock.FontSizeProperty, 10.0);
        glyph.SetValue(TextBlock.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        glyph.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        glyph.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(glyph);

        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = bd };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ControlHoverBrush"), "Bd"));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush")));
        tpl.Triggers.Add(hover);
        return tpl;
    }
}

/// <summary>Home card body: the three newest notifications, one line each. A click opens the Notifications tab. Redraws only when the history changes.</summary>
internal sealed class NotificationsCard : Grid
{
    readonly NotificationsState _st;
    readonly IShell _shell;
    readonly StackPanel _rows = new() { VerticalAlignment = VerticalAlignment.Top };
    readonly FrameworkElement _empty = Placeholder.Create(NotifyIcons.Bell, "", "No notifications.");

    public NotificationsCard(NotificationsState st, IShell shell)
    {
        _st = st;
        _shell = shell;
        Children.Add(_rows);
        Children.Add(_empty);
        st.Items.CollectionChanged += (_, _) => Refresh();
        // Read flags change the row weight; UnreadText changes exactly when they do.
        st.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(NotificationsState.UnreadText)) Refresh(); };
        Refresh();
    }

    void Refresh()
    {
        _rows.Children.Clear();
        foreach (var n in _st.Items.Take(3)) _rows.Children.Add(Row(n));
        _empty.Visibility = _st.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _rows.Visibility = _st.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    UIElement Row(Note n)
    {
        var line = new DockPanel();
        var g = UiKit.Glyph(n.Glyph, 12, NotificationSegments.LevelBrush(n.Level));
        g.Width = 14;
        g.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(g, Dock.Left);
        var t = new TextBlock { Text = n.Title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (!n.Read) t.FontWeight = FontWeights.SemiBold;
        t.SetResourceReference(TextBlock.ForegroundProperty, n.Read ? "TextSecondaryBrush" : "TextPrimaryBrush");
        line.Children.Add(g);
        line.Children.Add(t);

        var b = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(-6, 0, -6, 1), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = line, ToolTip = $"{n.App}: {n.Title}" };
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => _shell.SelectTab(NotificationsModule.TabId);
        return b;
    }
}
