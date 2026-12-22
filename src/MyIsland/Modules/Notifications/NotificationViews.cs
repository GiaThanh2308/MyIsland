using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Notifications;

/// <summary>Pill, Morph Alert, and game bar views of the Notifications module. Built in code: no XAML parse on the cold start path.</summary>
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
        count.SetResourceReference(TextBlock.ForegroundProperty, "PillSecondaryBrush");
        UiKit.Bind(count, TextBlock.TextProperty, st, nameof(NotificationsState.UnreadText));
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(bell);
        p.Children.Add(count);
        var muted = UiKit.Glyph(NotificationMuteViews.MutedGlyph, 12, "WarningBrush");
        UiKit.Localize(muted, () =>
        {
            muted.ToolTip = Loc.T("glance.notif.muted_tip");
            AutomationProperties.SetName(muted, Loc.T("glance.notif.muted_tip"));
        });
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
    /// Minimalist 3-cluster True Morph alert hosted directly inside NotchWindow.Surface:
    /// Left: 36x36 avatar + 14x14 brand badge (or vector brand logo / system icon).
    /// Center: vertical stack (2 DIP gap) with sender/title + 2-line message body + optional Row 3 action buttons.
    /// Right: high-contrast +N burst chip + 22x22 dismiss button.
    /// Never displays app name or timestamp ("Vừa xong" / "Just now").
    /// </summary>
    public static FrameworkElement MorphAlert(
        NotificationsState st,
        Action<Note>? onClickNote = null,
        Action<Note>? onDismissToast = null,
        Action<NoteAction>? onInvokeAction = null,
        Action? onChanged = null)
    {
        var morphRoot = new Border
        {
            Padding = new Thickness(12, 9, 12, 9),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 1. Left (36 x 36 DIPs): circular avatar + 14x14 brand badge, or crisp vector brand logo
        var avatarView = new NotificationAvatarView
        {
            AvatarSize = 36,
            TileCornerRadius = 10,
            BadgeSize = 14,
            BadgeBorderBrushKey = "SurfaceBrush",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };

        // 2. Center (Vertical stack, 2 DIP spacing)
        var senderText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        senderText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var bodyText = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 17,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 34,
            Opacity = 0.94,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };
        bodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        var centerStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        centerStack.Children.Add(senderText);
        centerStack.Children.Add(bodyText);
        centerStack.Children.Add(actionsRow);

        // 3. Right (compact, vertically centered): high-contrast +N burst chip + 22x22 close button
        var burstLabel = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        burstLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(burstLabel, FontNumeralAlignment.Tabular);

        var burstChip = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = burstLabel,
            Visibility = Visibility.Collapsed,
        };

        var closeBtn = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = NotifyIcons.Dismiss,
            VerticalAlignment = VerticalAlignment.Center,
            Template = BuildDismissTemplate(morphRoot),
        };
        closeBtn.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Localize(closeBtn, () =>
        {
            closeBtn.ToolTip = Loc.T("glance.dismiss");
            AutomationProperties.SetName(closeBtn, Loc.T("glance.chat.close_name"));
        });
        closeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (st.Toast is { } cur) onDismissToast?.Invoke(cur);
        };

        var rightPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        rightPanel.Children.Add(burstChip);
        rightPanel.Children.Add(closeBtn);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(avatarView, 0);
        Grid.SetColumn(centerStack, 1);
        Grid.SetColumn(rightPanel, 2);
        grid.Children.Add(avatarView);
        grid.Children.Add(centerStack);
        grid.Children.Add(rightPanel);

        morphRoot.Child = grid;
        morphRoot.MouseLeftButtonDown += (_, e) => e.Handled = true;
        morphRoot.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (st.Toast is { } cur) onClickNote?.Invoke(cur);
        };

        Note? wiredNote = null;

        void ApplyBurstStyle(string? accentHex)
        {
            if (ThemeManager.TryParseHex(accentHex, out var col))
            {
                var bg = new SolidColorBrush(Color.FromArgb(ThemeManager.IsDark ? (byte)0x42 : (byte)0x26, col.R, col.G, col.B));
                bg.Freeze();
                var bd = new SolidColorBrush(Color.FromArgb(ThemeManager.IsDark ? (byte)0x78 : (byte)0x55, col.R, col.G, col.B));
                bd.Freeze();
                burstChip.Background = bg;
                burstChip.BorderBrush = bd;
            }
            else
            {
                burstChip.SetResourceReference(Border.BackgroundProperty, "ControlHoverBrush");
                burstChip.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");
            }
        }

        void RebuildActions(Note n)
        {
            actionsRow.Children.Clear();
            if (!n.HasActions)
            {
                actionsRow.Visibility = Visibility.Collapsed;
                return;
            }
            var actionTpl = BuildMorphActionTemplate();
            foreach (var a in n.Actions)
            {
                var action = a;
                var btn = new Button
                {
                    Content = action.Label,
                    ToolTip = action.Label,
                    Padding = new Thickness(10, 3, 10, 3),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0),
                    Cursor = Cursors.Hand,
                    Template = actionTpl,
                };
                btn.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
                AutomationProperties.SetName(btn, action.Label);
                btn.Click += (_, e) =>
                {
                    e.Handled = true;
                    onInvokeAction?.Invoke(action);
                };
                actionsRow.Children.Add(btn);
            }
            actionsRow.Visibility = Visibility.Visible;
        }

        void OnNotePropertyChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (s is Note n && ReferenceEquals(n, st.Toast))
            {
                if (e.PropertyName is nameof(Note.Icon) or nameof(Note.HasIcon) or nameof(Note.HasSenderAvatar))
                {
                    avatarView.Note = n;
                    avatarView.Rebuild();
                }
                else if (e.PropertyName is nameof(Note.Actions) or nameof(Note.HasActions))
                {
                    RebuildActions(n);
                    onChanged?.Invoke();
                }
            }
        }

        void Sync(bool notifyChanged)
        {
            if (wiredNote is not null)
            {
                wiredNote.PropertyChanged -= OnNotePropertyChanged;
                wiredNote = null;
            }

            var n = st.Toast;
            if (n is null)
            {
                avatarView.Note = null;
                actionsRow.Children.Clear();
                actionsRow.Visibility = Visibility.Collapsed;
                burstChip.Visibility = Visibility.Collapsed;
                if (notifyChanged) onChanged?.Invoke();
                return;
            }

            wiredNote = n;
            n.PropertyChanged += OnNotePropertyChanged;

            var model = NotificationFormatter.FormatMorphPopup(n, st.ChatPrivacyMode, st.ChatBurstCount);
            senderText.Text = model.SenderTitle;
            if (model.HasMessageBody)
            {
                bodyText.Text = model.MessageBody;
                bodyText.Opacity = n.IsChatMessage && st.ChatPrivacyMode ? 0.78 : 0.94;
                bodyText.Visibility = Visibility.Visible;
            }
            else
            {
                bodyText.Text = "";
                bodyText.Visibility = Visibility.Collapsed;
            }

            if (model.BurstText is { } burst)
            {
                burstLabel.Text = burst;
                ApplyBurstStyle(model.AccentHex);
                burstChip.Visibility = Visibility.Visible;
            }
            else
            {
                burstChip.Visibility = Visibility.Collapsed;
            }

            avatarView.Note = n;
            avatarView.Rebuild();
            RebuildActions(n);

            if (notifyChanged) onChanged?.Invoke();
        }

        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NotificationsState.Toast) or nameof(NotificationsState.ChatBurstCount) or nameof(NotificationsState.ChatPrivacyMode))
                Sync(notifyChanged: true);
        };
        UiKit.Localize(morphRoot, () => Sync(notifyChanged: false));
        Sync(notifyChanged: false);
        return morphRoot;
    }

    static ControlTemplate BuildMorphActionTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        bd.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);

        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = bd };
        var over = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ControlHoverBrush"), "Bd"));
        over.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("StrokeStrongBrush"), "Bd"));
        tpl.Triggers.Add(over);

        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ControlPressedBrush"), "Bd"));
        tpl.Triggers.Add(pressed);
        return tpl;
    }

    static ControlTemplate BuildDismissTemplate(FrameworkElement hoverHost)
    {
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(UIElement.OpacityProperty, 0.52);

        var glyph = new FrameworkElementFactory(typeof(TextBlock));
        glyph.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        glyph.SetValue(TextBlock.FontSizeProperty, 10.0);
        glyph.SetValue(TextBlock.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        glyph.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        glyph.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(glyph);

        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = bd };

        var hostHover = new DataTrigger
        {
            Binding = new Binding(nameof(UIElement.IsMouseOver)) { Source = hoverHost },
            Value = true,
        };
        hostHover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85, "Bd"));
        tpl.Triggers.Add(hostHover);

        var over = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "Bd"));
        over.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ControlHoverBrush"), "Bd"));
        over.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush")));
        tpl.Triggers.Add(over);
        return tpl;
    }
}

/// <summary>Home card body: the three newest notifications, one line each. A click opens the Notifications tab. Redraws only when the history changes.</summary>
internal sealed class NotificationsCard : Grid
{
    readonly NotificationsState _st;
    readonly IShell _shell;
    readonly StackPanel _rows = new() { VerticalAlignment = VerticalAlignment.Top };
    readonly FrameworkElement _empty = Placeholder.Create(NotifyIcons.Bell, "", "Chưa có thông báo.");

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
        FrameworkElement iconEl;
        if (NotificationFormatter.IsChatBrand(n.Brand))
        {
            iconEl = ChatBrandIcons.CreateBrandLogo(n.Brand, 16, cornerRadius: 4, isBadge: false);
            iconEl.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            var g = UiKit.Glyph(n.Glyph, 12, NotificationSegments.LevelBrush(n.Level));
            g.Width = 14;
            g.VerticalAlignment = VerticalAlignment.Center;
            iconEl = g;
        }
        DockPanel.SetDock(iconEl, Dock.Left);

        var t = new TextBlock { Text = n.DisplayTitle, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (!n.Read) t.FontWeight = FontWeights.SemiBold;
        t.SetResourceReference(TextBlock.ForegroundProperty, n.Read ? "TextSecondaryBrush" : "TextPrimaryBrush");
        line.Children.Add(iconEl);
        line.Children.Add(t);

        var b = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(-6, 0, -6, 1), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = line, ToolTip = $"{n.DisplayApp} · {n.DisplayTitle}" };
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => _shell.SelectTab(NotificationsModule.TabId);
        return b;
    }
}
