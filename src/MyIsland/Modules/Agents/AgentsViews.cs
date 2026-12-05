using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Agents;

internal static class AgentsViews
{
    const string ShowGlyph = "";

    public static string StatusBrush(AgentStatus s) => s switch
    {
        AgentStatus.NeedsYou => "WarningBrush",
        AgentStatus.Working => "AccentBrush",
        AgentStatus.Done => "TextSecondaryBrush",
        _ => "TextTertiaryBrush",
    };

    public static string Meta(AgentSession s) => string.Join(" · ", new[]
    {
        s.T3Thread is not null ? "T3 Code" : "",
        s.Agent is "codex" or "antigravity" && s.Status != AgentStatus.NeedsYou ? AgentHook.DisplayName(s.Agent) : "",
        s.Title.Length > 0 ? s.Name : "",
        Status(s),
    }.Where(t => t.Length > 0));

    static string Status(AgentSession s) => s.Status switch
    {
        AgentStatus.NeedsYou => s.Message,
        AgentStatus.Working => DateTime.UtcNow - s.Since < TimeSpan.FromMinutes(1)
            ? Loc.T("agents.status.working")
            : Loc.F("agents.status.working_for", Span(DateTime.UtcNow - s.Since)),
        AgentStatus.Done => DateTime.UtcNow - s.Since < TimeSpan.FromMinutes(1)
            ? Loc.T("agents.status.done_now")
            : Loc.F("agents.status.done_ago", Span(DateTime.UtcNow - s.Since)),
        _ => Loc.T("agents.status.ready"),
    };

    static string Span(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h" : $"{Math.Max(1, (int)t.TotalMinutes)}m";

    /// <summary>Pill and game bar: status dot + text, plus a small green indicator dot while any finished session is unseen.</summary>
    public static FrameworkElement Segment(AgentsState st)
    {
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var text = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis };
        UiKit.Bind(text, TextBlock.TextProperty, st, nameof(AgentsState.PillText));
        var doneDot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        doneDot.SetResourceReference(Shape.FillProperty, "SuccessBrush");

        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(dot);
        p.Children.Add(text);
        p.Children.Add(doneDot);
        UiKit.Localize(doneDot, () => doneDot.ToolTip = Loc.T("glance.agents.done_tip"));

        void Sync()
        {
            var doneOnly = !st.NeedsYou && st.HasUnseenDone && st.PillText.EndsWith(" xong", StringComparison.Ordinal);
            dot.SetResourceReference(Shape.FillProperty, st.NeedsYou ? "WarningBrush" : doneOnly ? "SuccessBrush" : "AccentBrush");
            text.SetResourceReference(TextBlock.ForegroundProperty, st.NeedsYou ? "WarningBrush" : doneOnly ? "SuccessBrush" : "TextPrimaryBrush");
            doneDot.Visibility = st.HasUnseenDone && !doneOnly ? Visibility.Visible : Visibility.Collapsed;
        }
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AgentsState.NeedsYou) or nameof(AgentsState.HasUnseenDone) or nameof(AgentsState.PillText))
                Sync();
        };
        Sync();
        return UiKit.BindVisible(p, st, nameof(AgentsState.PillVisible));
    }

    /// <summary>
    /// Interactive Glance strip segment (<see cref="GlancePriority.AgentPriority"/>):
    /// Situation A shows Agent badge, project name, tool/command summary, and Allow / Deny / Focus buttons (with 700ms safety lock).
    /// Situation B shows completion banner for 7s (hover pauses countdown), clickable to focus the IDE/Terminal.
    /// </summary>
    public static FrameworkElement Glance(AgentsModule module, AgentsState st)
    {
        // ----- Situation A: 2-way approval card -----
        var appDot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        appDot.SetResourceReference(Shape.FillProperty, "WarningBrush");
        var appAgentName = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        appAgentName.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var queueLabel = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        queueLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        var appBadgeStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        appBadgeStack.Children.Add(appDot);
        appBadgeStack.Children.Add(appAgentName);
        appBadgeStack.Children.Add(queueLabel);
        var appBadge = new Border
        {
            CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 7, 10, 7),
            VerticalAlignment = VerticalAlignment.Center, Child = appBadgeStack,
        };
        appBadge.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        appBadge.SetResourceReference(Border.BorderBrushProperty, "WarningBrush");

        var appProject = new TextBlock
        {
            FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        };
        appProject.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var appSummary = new TextBlock
        {
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 15.5, MaxHeight = 32, Margin = new Thickness(0, 2, 0, 0),
        };
        appSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var appCenter = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 12, 6), MinWidth = 160, MaxWidth = 265 };
        appCenter.Children.Add(appProject);
        appCenter.Children.Add(appSummary);

        var allowBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("AccentButton"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var denyBtn = new Button
        {
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(6, 0, 0, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        denyBtn.SetResourceReference(Control.ForegroundProperty, "DangerBrush");

        var focusContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var focusGlyph = UiKit.Glyph(ShowGlyph, 11, "TextPrimaryBrush");
        focusGlyph.VerticalAlignment = VerticalAlignment.Center;
        focusGlyph.Margin = new Thickness(0, 0, 5, 0);
        var focusLabel = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        focusContent.Children.Add(focusGlyph);
        focusContent.Children.Add(focusLabel);
        var focusBtn = new Button
        {
            Content = focusContent,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var dismissAppBtn = new Button
        {
            Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Close,
        };

        allowBtn.Click += (_, e) => { e.Handled = true; if (st.ActiveApproval is { } req) module.RespondApproval(req, "allow"); };
        denyBtn.Click += (_, e) => { e.Handled = true; if (st.ActiveApproval is { } req) module.RespondApproval(req, "deny"); };
        focusBtn.Click += (_, e) => { e.Handled = true; if (st.ActiveApproval is { } req) module.RespondApproval(req, "ask"); };
        dismissAppBtn.Click += (_, e) => { e.Handled = true; if (st.ActiveApproval is { } req) module.RespondApproval(req, "ask"); };

        var appButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) };
        appButtons.Children.Add(allowBtn);
        appButtons.Children.Add(denyBtn);
        appButtons.Children.Add(focusBtn);
        appButtons.Children.Add(dismissAppBtn);

        var approvalCard = new Grid { Margin = new Thickness(2, 2, 0, 2), Background = Brushes.Transparent };
        approvalCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        approvalCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        approvalCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(appBadge, 0);
        Grid.SetColumn(appCenter, 1);
        Grid.SetColumn(appButtons, 2);
        approvalCard.Children.Add(appBadge);
        approvalCard.Children.Add(appCenter);
        approvalCard.Children.Add(appButtons);
        approvalCard.MouseLeftButtonDown += (_, e) => e.Handled = true;
        approvalCard.MouseLeftButtonUp += (_, e) => e.Handled = true;

        // ----- Situation B: Done notification card -----
        var doneGlyph = UiKit.Glyph(Glyphs.Accept, 11, "SuccessBrush");
        doneGlyph.VerticalAlignment = VerticalAlignment.Center;
        doneGlyph.Margin = new Thickness(0, 0, 6, 0);
        var doneAgentName = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        doneAgentName.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var doneBadgeStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        doneBadgeStack.Children.Add(doneGlyph);
        doneBadgeStack.Children.Add(doneAgentName);
        var doneBadge = new Border
        {
            CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 7, 10, 7),
            VerticalAlignment = VerticalAlignment.Center, Child = doneBadgeStack,
        };
        doneBadge.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        doneBadge.SetResourceReference(Border.BorderBrushProperty, "SuccessBrush");

        var doneProject = new TextBlock
        {
            FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        };
        doneProject.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var doneStatus = new TextBlock
        {
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 15.5, MaxHeight = 32, Margin = new Thickness(0, 2, 0, 0),
        };
        doneStatus.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
        var doneCenter = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 12, 6), MinWidth = 170, MaxWidth = 280 };
        doneCenter.Children.Add(doneProject);
        doneCenter.Children.Add(doneStatus);

        var doneOpenBtn = new Button
        {
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        doneOpenBtn.Click += (_, e) => { e.Handled = true; module.OpenDoneNotice(); };

        var doneCloseBtn = new Button
        {
            Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Close,
        };
        doneCloseBtn.Click += (_, e) => { e.Handled = true; module.DismissDoneNotice(); };

        var doneRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) };
        doneRight.Children.Add(doneOpenBtn);
        doneRight.Children.Add(doneCloseBtn);

        var doneCard = new Grid { Margin = new Thickness(2, 2, 0, 2), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        doneCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        doneCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        doneCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(doneBadge, 0);
        Grid.SetColumn(doneCenter, 1);
        Grid.SetColumn(doneRight, 2);
        doneCard.Children.Add(doneBadge);
        doneCard.Children.Add(doneCenter);
        doneCard.Children.Add(doneRight);
        doneCard.MouseLeftButtonDown += (_, e) => e.Handled = true;
        doneCard.MouseLeftButtonUp += (_, e) => { e.Handled = true; module.OpenDoneNotice(); };

        var root = new Grid();
        root.Children.Add(approvalCard);
        root.Children.Add(doneCard);

        void ApplyLang()
        {
            allowBtn.Content = Loc.T("glance.agents.allow");
            allowBtn.ToolTip = Loc.T("glance.agents.allow_tip");
            AutomationProperties.SetName(allowBtn, (string)allowBtn.Content);
            denyBtn.Content = Loc.T("glance.agents.deny");
            denyBtn.ToolTip = Loc.T("glance.agents.deny_tip");
            AutomationProperties.SetName(denyBtn, (string)denyBtn.Content);
            focusLabel.Text = Loc.T("glance.agents.open");
            focusBtn.ToolTip = Loc.T("glance.agents.open_tip");
            AutomationProperties.SetName(focusBtn, Loc.T("glance.agents.open_window"));
            dismissAppBtn.ToolTip = Loc.T("glance.dismiss");
            AutomationProperties.SetName(dismissAppBtn, Loc.T("glance.dismiss"));
            doneOpenBtn.Content = Loc.T("glance.agents.open_window");
            doneOpenBtn.ToolTip = Loc.T("glance.agents.open_window_tip");
            AutomationProperties.SetName(doneOpenBtn, (string)doneOpenBtn.Content);
            doneCloseBtn.ToolTip = Loc.T("glance.dismiss");
            AutomationProperties.SetName(doneCloseBtn, Loc.T("glance.dismiss"));
        }

        void Sync()
        {
            var req = st.ActiveApproval;
            var done = req is null ? st.ActiveDone : null;
            if (req is not null)
            {
                var wasHidden = root.Visibility != Visibility.Visible || approvalCard.Visibility != Visibility.Visible;
                root.Visibility = Visibility.Visible;
                approvalCard.Visibility = Visibility.Visible;
                doneCard.Visibility = Visibility.Collapsed;

                appAgentName.Text = AgentHook.DisplayName(req.Agent);
                queueLabel.Text = st.QueuedApprovalsCount > 0 ? $"+{st.QueuedApprovalsCount}" : "";
                queueLabel.Visibility = st.QueuedApprovalsCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                appProject.Text = string.IsNullOrWhiteSpace(req.Project) ? AgentHook.DisplayName(req.Agent) : req.Project;
                appSummary.Text = string.IsNullOrWhiteSpace(req.Summary) ? Loc.T("glance.agents.confirm_prompt") : req.Summary;
                appSummary.ToolTip = appSummary.Text;

                allowBtn.Visibility = denyBtn.Visibility = req.CanRespond2Way ? Visibility.Visible : Visibility.Collapsed;
                dismissAppBtn.Visibility = req.CanRespond2Way ? Visibility.Collapsed : Visibility.Visible;
                allowBtn.IsEnabled = denyBtn.IsEnabled = req.CanRespond2Way && st.ApprovalButtonsEnabled;

                GlanceSlot.SetPriority(root, GlancePriority.AgentPriority);
                GlanceSlot.SetSuppressHoverOpen(root, true);
                if (wasHidden && Motion.Enabled)
                    approvalCard.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
            }
            else if (done is not null)
            {
                var wasHidden = root.Visibility != Visibility.Visible || doneCard.Visibility != Visibility.Visible;
                root.Visibility = Visibility.Visible;
                approvalCard.Visibility = Visibility.Collapsed;
                doneCard.Visibility = Visibility.Visible;

                doneAgentName.Text = done.AgentName;
                doneProject.Text = string.IsNullOrWhiteSpace(done.Project) ? done.AgentName : done.Project;
                doneStatus.Text = string.IsNullOrWhiteSpace(done.Detail) ? Loc.T("glance.agents.done_default") : Loc.F("glance.agents.done_detail", done.Detail);
                doneStatus.ToolTip = doneStatus.Text;

                GlanceSlot.SetPriority(root, GlancePriority.AgentPriority);
                GlanceSlot.SetSuppressHoverOpen(root, true);
                if (wasHidden && Motion.Enabled)
                    doneCard.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { FillBehavior = FillBehavior.Stop });
            }
            else
            {
                root.Visibility = Visibility.Collapsed;
                approvalCard.Visibility = Visibility.Collapsed;
                doneCard.Visibility = Visibility.Collapsed;
                GlanceSlot.SetPriority(root, GlancePriority.Default);
                GlanceSlot.SetSuppressHoverOpen(root, false);
            }
        }

        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AgentsState.ActiveApproval) or nameof(AgentsState.QueuedApprovalsCount)
                or nameof(AgentsState.ApprovalButtonsEnabled) or nameof(AgentsState.ActiveDone))
                Sync();
        };
        UiKit.Localize(root, () => { ApplyLang(); Sync(); });
        return root;
    }

    public static Border Hover(UIElement child)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 4),
            Child = child,
        };
        b.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        b.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        b.MouseEnter += (_, _) =>
        {
            b.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            b.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");
        };
        b.MouseLeave += (_, _) =>
        {
            b.SetResourceReference(Border.BackgroundProperty, "CardBrush");
            b.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        };
        return b;
    }

    public static Button IconButton(string glyph, string tip, Action click)
    {
        var b = new Button { Content = glyph, ToolTip = tip, Width = 26, Height = 26, Margin = new Thickness(4, 0, 0, 0), Style = (Style)Application.Current.FindResource("IconButton") };
        AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    const string PriceNote = "At API list prices. A Pro or Max plan is not billed per token.";

    static FrameworkElement? UsageColumn(AgentsState st, AgentSession s)
    {
        if (!st.Usage.TryGetValue(s.Id, out var u) || u.Today.Tokens == 0) return null;
        var cost = new TextBlock { Text = Usage.FormatCost(u.Today), FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        System.Windows.Documents.Typography.SetNumeralAlignment(cost, FontNumeralAlignment.Tabular);
        var tokens = UiKit.Text(Loc.F("agents.tokens", Usage.FormatTokens(u.Today.Tokens)), "Muted");
        tokens.FontSize = 10.5;
        System.Windows.Documents.Typography.SetNumeralAlignment(tokens, FontNumeralAlignment.Tabular);
        tokens.HorizontalAlignment = HorizontalAlignment.Right;
        tokens.Margin = new Thickness(0, 1, 0, 0);
        var tip = $"{Loc.T("agents.today")}: {u.Today}";
        if (u.Total.Tokens != u.Today.Tokens) tip += $"\nWhole session: {u.Total}";
        if (st.ProjectToday(s.Cwd) is var p && p.Tokens != u.Today.Tokens) tip += $"\n{Loc.T("agents.today")} ({s.Name}): {p}";
        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Background = Brushes.Transparent, ToolTip = $"{tip}\n{PriceNote}" };
        col.Children.Add(cost);
        col.Children.Add(tokens);
        return col;
    }

    public static FrameworkElement? TodayLine(AgentsState st)
    {
        var today = st.Today;
        if (today.Tokens == 0) return null;
        var label = UiKit.Text(Loc.T("agents.today"), "Muted");
        label.FontWeight = FontWeights.SemiBold;
        var value = UiKit.Text(today.ToString(), "Muted");
        System.Windows.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        var g = new Grid { Margin = new Thickness(10, 0, 10, 6), Background = Brushes.Transparent, ToolTip = PriceNote };
        g.Children.Add(label);
        g.Children.Add(value);
        return g;
    }

    public static UIElement Row(AgentsModule module, AgentsState st, AgentSession s, UIElement? below = null)
    {
        var icon = UiKit.Glyph(s.Status == AgentStatus.Done ? Glyphs.Accept : AgentsModule.Icon, 13.5,
            s.Status == AgentStatus.Done && s.HasUnseenDone ? "SuccessBrush" : StatusBrush(s.Status));
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var tile = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(7), Child = icon };
        tile.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");

        var statusDot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        statusDot.SetResourceReference(Shape.FillProperty,
            s.Status == AgentStatus.Done && s.HasUnseenDone ? "SuccessBrush" : StatusBrush(s.Status));

        var titleText = s.Title.Length > 0 ? s.Title : s.Name;
        var name = new TextBlock
        {
            Text = titleText,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = s.Cwd.Length > 0 ? s.Cwd : null,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleLine.Children.Add(statusDot);
        titleLine.Children.Add(name);

        var meta = UiKit.Text(Meta(s), "Muted");
        meta.FontSize = 11;
        meta.TextWrapping = TextWrapping.NoWrap;
        meta.TextTrimming = TextTrimming.CharacterEllipsis;
        meta.Margin = new Thickness(0, 1.5, 0, 0);
        if (s.Status == AgentStatus.NeedsYou) meta.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");

        var text = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(titleLine);
        text.Children.Add(meta);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

        if (s.Status == AgentStatus.NeedsYou && st.ActiveApproval is { CanRespond2Way: true } req && ReferenceEquals(req.Session, s))
        {
            var allowBtn = new Button
            {
                Style = (Style)Application.Current.FindResource("AccentButton"),
                Content = Loc.T("glance.agents.allow"),
                ToolTip = Loc.T("glance.agents.allow_tip"),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11,
                IsEnabled = st.ApprovalButtonsEnabled,
            };
            AutomationProperties.SetName(allowBtn, Loc.T("glance.agents.allow"));
            allowBtn.Click += (_, _) => module.RespondApproval(req, "allow");

            var denyBtn = new Button
            {
                Content = Loc.T("glance.agents.deny"),
                ToolTip = Loc.T("glance.agents.deny_tip"),
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(5, 0, 2, 0),
                FontSize = 11,
                IsEnabled = st.ApprovalButtonsEnabled,
            };
            denyBtn.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
            AutomationProperties.SetName(denyBtn, Loc.T("glance.agents.deny"));
            denyBtn.Click += (_, _) => module.RespondApproval(req, "deny");

            void OnApprovalSync(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName is nameof(AgentsState.ApprovalButtonsEnabled) or nameof(AgentsState.ActiveApproval))
                {
                    var active = ReferenceEquals(st.ActiveApproval, req) && st.ApprovalButtonsEnabled;
                    allowBtn.IsEnabled = active;
                    denyBtn.IsEnabled = active;
                }
            }
            st.PropertyChanged += OnApprovalSync;
            buttons.Unloaded += (_, _) => st.PropertyChanged -= OnApprovalSync;

            buttons.Children.Add(allowBtn);
            buttons.Children.Add(denyBtn);
        }

        if (s.Window != 0 || s.Link.Length > 0 || s.Agent == "antigravity")
        {
            var showTip = s.Link.Length > 0 ? Loc.T("agents.show_session")
                : s.T3Thread is not null ? Loc.T("agents.show_t3")
                : s.Agent == "antigravity" ? Loc.T("agents.show_agy")
                : Loc.T("agents.show_term");
            buttons.Children.Add(IconButton(ShowGlyph, showTip, () => module.Show(s)));
        }
        if (s.Status is AgentStatus.Done or AgentStatus.Ready)
            buttons.Children.Add(IconButton(Glyphs.Close, Loc.T("agents.clear"), () => module.Dismiss(s)));

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(tile, 0);
        Grid.SetColumn(text, 1);
        Grid.SetColumn(buttons, 3);
        g.Children.Add(tile);
        g.Children.Add(text);
        g.Children.Add(buttons);
        if (UsageColumn(st, s) is { } usage)
        {
            Grid.SetColumn(usage, 2);
            g.Children.Add(usage);
        }
        if (below is null) return Hover(g);
        var all = new StackPanel();
        all.Children.Add(g);
        all.Children.Add(below);
        return Hover(all);
    }
}

/// <summary>The tab: every session, the ones that need you first, then what agents left running.</summary>
internal sealed class AgentsTab : Grid
{
    const string Expand = "\uE76C", Collapse = "\uE70D";

    readonly AgentsModule _module;
    readonly AgentsState _st;
    readonly StackPanel _rows = new() { Margin = new Thickness(0, 0, 0, 12) };
    readonly FrameworkElement _empty;
    readonly Button? _openSettingsBtn;
    readonly Dictionary<int, TextBlock> _metas = [];
    readonly Dictionary<string, TextBlock> _summaries = [];
    string _shape = "";
    int _confirm;

    public AgentsTab(AgentsModule module, AgentsState st)
    {
        _module = module;
        _st = st;
        Margin = new Thickness(19, 6, 19, 0);
        _empty = Placeholder.Create(AgentsModule.Icon, Loc.T("agents.empty_title"), "");
        if (_empty is Panel p)
        {
            _openSettingsBtn = new Button
            {
                Content = Loc.T("agents.open_settings"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(12, 4, 12, 4),
            };
            _openSettingsBtn.Click += (_, _) => module.OpenSettings();
            p.Children.Add(_openSettingsBtn);
        }
        var texts = ((Panel)_empty).Children.OfType<TextBlock>().Skip(1).ToList();
        void Empty()
        {
            (texts[0].Text, texts[1].Text) = AgentsStatus.Empty(module.ConnectedKinds());
            if (_openSettingsBtn is not null) _openSettingsBtn.Content = Loc.T("agents.open_settings");
        }
        module.HooksChanged += Empty;
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) Empty(); };
        Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = _rows });
        Children.Add(_empty);
        st.Changed += Render;
        st.GroupsChanged += () =>
        {
            if (Shape() != _shape) { Render(); return; }
            foreach (var g in _st.Groups) if (_metas.TryGetValue(g.Root, out var t)) t.Text = Meta(g);
            foreach (var (id, t) in _summaries) t.Text = Summary(Groups(id));
        };
        UiKit.Localize(this, () => { Empty(); Render(); });
    }

    string Shape() => string.Join(",", _st.Groups.Select(g => $"{g.Session}:{g.Root}:{g.LeftRunning}"));

    IEnumerable<ProcGroup> Groups(string session) => _st.Groups.Where(g => g.Session == session && !g.LeftRunning);

    void Render()
    {
        _shape = Shape();
        if (!_st.Groups.Exists(g => g.Root == _confirm)) _confirm = 0;
        _metas.Clear();
        _summaries.Clear();
        var left = _st.Groups.Where(g => g.LeftRunning).ToList();
        _empty.Visibility = _st.Sessions.Count == 0 && left.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _rows.Children.Clear();
        if (_st.Sessions.Count > 0 && AgentsViews.TodayLine(_st) is { } today) _rows.Children.Add(today);
        foreach (var s in _st.Sessions) _rows.Children.Add(AgentsViews.Row(_module, _st, s, Processes(s)));
        if (left.Count == 0) return;
        var header = new TextBlock { Text = Loc.T("agents.left_running"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 8, 0, 0) };
        _rows.Children.Add(header);
        var hint = UiKit.Text(Loc.T("agents.left_hint"), "Muted");
        hint.Margin = new Thickness(2, 2, 0, 6);
        _rows.Children.Add(hint);
        foreach (var g in left) _rows.Children.Add(AgentsViews.Hover(GroupRow(g)));
    }

    UIElement? Processes(AgentSession s)
    {
        var groups = Groups(s.Id).ToList();
        if (groups.Count == 0) return null;
        var chevron = UiKit.Glyph(s.Expanded ? Collapse : Expand, 10, "TextSecondaryBrush");
        chevron.VerticalAlignment = VerticalAlignment.Center;
        chevron.Margin = new Thickness(0, 0, 6, 0);
        var text = UiKit.Text(Summary(groups), "Muted");
        text.TextWrapping = TextWrapping.NoWrap;
        System.Windows.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        _summaries[s.Id] = text;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(chevron);
        line.Children.Add(text);
        var toggle = new Button
        {
            Content = line, Padding = new Thickness(8, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = Loc.T(s.Expanded ? "agents.proc_hide" : "agents.proc_show"),
        };
        AutomationProperties.SetName(toggle, (string)toggle.ToolTip);
        toggle.Click += (_, _) => { s.Expanded = !s.Expanded; Render(); };

        var panel = new StackPanel { Margin = new Thickness(32, 4, 0, 0) };
        panel.Children.Add(toggle);
        if (s.Expanded)
            foreach (var g in groups)
            {
                var row = GroupRow(g);
                row.Margin = new Thickness(6, 5, 0, 0);
                panel.Children.Add(row);
            }
        return panel;
    }

    static string Summary(IEnumerable<ProcGroup> groups)
    {
        var list = groups.ToList();
        var count = list.Sum(g => g.Members.Length);
        return string.Join(" · ", new[]
        {
            count == 1 ? Loc.T("agents.proc_one") : Loc.F("agents.proc_many", count),
            ProcessTracker.Size(list.Sum(g => g.Memory)),
            ProcessTracker.PortText([.. list.SelectMany(g => g.Ports).Distinct().Order()]),
        }.Where(t => t.Length > 0));
    }

    static string Meta(ProcGroup g) => g.LeftRunning ? string.Join(" · ", new[] { g.Project, g.Meta }.Where(t => t.Length > 0)) : g.Meta;

    FrameworkElement GroupRow(ProcGroup g)
    {
        var label = new TextBlock { Text = g.Label, FontSize = 11.5, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = g.Label };
        var meta = UiKit.Text(Meta(g), "Muted");
        meta.FontSize = 10.5;
        System.Windows.Documents.Typography.SetNumeralAlignment(meta, FontNumeralAlignment.Tabular);
        meta.TextWrapping = TextWrapping.NoWrap;
        meta.TextTrimming = TextTrimming.CharacterEllipsis;
        meta.Margin = new Thickness(0, 1, 0, 0);
        _metas[g.Root] = meta;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(label);
        text.Children.Add(meta);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (_confirm == g.Root)
        {
            var ask = UiKit.Text(g.Members.Length == 1 ? Loc.T("agents.end_one") : Loc.F("agents.end_many", g.Members.Length), "Muted");
            ask.VerticalAlignment = VerticalAlignment.Center;
            ask.TextWrapping = TextWrapping.NoWrap;
            var stop = new Button { Content = Loc.T("agents.stop"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2), Style = (Style)Application.Current.FindResource("AccentButton") };
            stop.Click += (_, _) => { _confirm = 0; _module.Stop(g); Render(); };
            buttons.Children.Add(ask);
            buttons.Children.Add(stop);
            buttons.Children.Add(AgentsViews.IconButton(Glyphs.Close, Loc.T("agents.cancel"), () => { _confirm = 0; Render(); }));
        }
        else
        {
            var stop = new Button { Content = Loc.T("agents.stop"), Padding = new Thickness(10, 2, 10, 2), FontSize = 11, ToolTip = Loc.T("agents.stop_tip") };
            stop.Click += (_, _) => { _confirm = g.Root; Render(); };
            buttons.Children.Add(stop);
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(text);
        grid.Children.Add(buttons);
        return grid;
    }
}

/// <summary>Settings, Agents: connect Claude Code, Codex, and Antigravity hooks, configure 2-way Glance popups, sounds, and quick tests.</summary>
internal static class AgentsSettings
{
    static readonly int[] DonePopupSeconds = [4, 5, 7, 10, 12, 15];

    public static FrameworkElement Create(AgentsModule m, AgentsConfig cfg, bool readOnly)
    {
        var page = UiKit.Page(Loc.T("settings.agents.title"));
        page.Children.Add(UiKit.SettingsIntro(Loc.T("settings.agents.intro")));

        // ----- hook connections -----
        var syncs = new List<Action>();
        var hookRows = new List<FrameworkElement>();
        var discovered = (readOnly ? ClaudeHooks.Discover().Take(1) : ClaudeHooks.Discover())
            .Append<HookFile?>(CodexHooks.Find(always: readOnly))
            .Concat(AntigravityHooks.Discover(always: readOnly))
            .OfType<HookFile>();

        foreach (var hooks in discovered)
        {
            if (readOnly) hooks.Demo = hooks is AntigravityHooks ? HookStatus.NotInstalled : HookStatus.Connected;
            var button = new Button { MinWidth = 96, IsEnabled = !readOnly };
            AutomationProperties.SetName(button, Loc.F("settings.agents.connect", hooks.Title));
            var row = UiKit.SettingsRow(hooks.Title, "", button);
            var hint = (TextBlock)((StackPanel)row.Children[0]).Children[1];
            hookRows.Add(row);
            var connected = false;

            void Sync()
            {
                var (status, detail) = hooks.Check();
                connected = status == HookStatus.Connected;
                button.Content = connected ? Loc.T("settings.agents.disconnect") : status == HookStatus.OtherCopy ? Loc.T("settings.agents.use_copy") : Loc.F("settings.agents.connect", hooks.Title);
                if (connected) button.ClearValue(FrameworkElement.StyleProperty);
                else button.Style = (Style)Application.Current.FindResource("AccentButton");
                var (text, brush) = status switch
                {
                    HookStatus.Connected => AgentsStatus.Connected(hooks.Kind, readOnly ? hooks is ClaudeHooks : m.Seen(hooks.Kind)),
                    HookStatus.OtherCopy => (Loc.F("settings.agents.other_copy", detail), "WarningBrush"),
                    HookStatus.Error => (Loc.F("settings.agents.read_err", hooks.FileName, detail), "DangerBrush"),
                    _ => (Loc.F("settings.agents.add_hint", hooks.ShownPath), "TextSecondaryBrush"),
                };
                hint.Text = text;
                hint.SetResourceReference(TextBlock.ForegroundProperty, brush);
            }
            syncs.Add(Sync);

            button.Click += async (_, _) =>
            {
                button.IsEnabled = false;
                string? error = null;
                try { await Task.Run(connected ? hooks.Disconnect : hooks.Connect); }
                catch (Exception ex) { error = ex.Message; Core.Log.Warn($"Changing {hooks.Title} hooks failed", ex); }
                if (error is null) m.ConnectionChanged(hooks.Kind);
                Sync();
                if (error is not null) { hint.Text = Loc.F("settings.agents.change_err", hooks.FileName, error); hint.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush"); }
                button.IsEnabled = true;
            };
            Sync();
        }
        page.Children.Add(UiKit.SettingsGroup(hookRows, Loc.T("settings.agents.group_hooks")));

        void SyncAll() { foreach (var sync in syncs) sync(); }
        page.Loaded += (_, _) => { m.HooksChanged += SyncAll; SyncAll(); };
        page.Unloaded += (_, _) => m.HooksChanged -= SyncAll;

        // ----- pop-up & 2-way approval -----
        var doneDuration = new ComboBox { Width = 140 };
        foreach (var s in DonePopupSeconds) doneDuration.Items.Add(Loc.F("settings.agents.seconds_n", s));
        doneDuration.SelectedIndex = Array.IndexOf(DonePopupSeconds, DonePopupSeconds.MinBy(v => Math.Abs(v - cfg.DonePopupSeconds)));
        doneDuration.SelectionChanged += (_, _) =>
        {
            if (doneDuration.SelectedIndex >= 0) { cfg.DonePopupSeconds = DonePopupSeconds[doneDuration.SelectedIndex]; m.SaveSettings(); }
        };

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.agents.two_way"),
                Loc.T("settings.agents.two_way_hint"),
                UiKit.Toggle(cfg.TwoWayApproval, on => { cfg.TwoWayApproval = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.agents.popup_done"),
                Loc.T("settings.agents.popup_done_hint"),
                UiKit.Toggle(cfg.PopupDone, on => { cfg.PopupDone = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.agents.done_sec"),
                Loc.T("settings.agents.done_sec_hint"),
                doneDuration),
        ], Loc.T("settings.agents.group_popup")));

        // ----- sounds -----
        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.agents.sound_needs"),
                Loc.T("settings.agents.sound_hint"),
                UiKit.Toggle(cfg.SoundNeedsYou, on => { cfg.SoundNeedsYou = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.agents.sound_done"),
                Loc.T("settings.agents.sound_hint"),
                UiKit.Toggle(cfg.SoundDone, on => { cfg.SoundDone = on; m.SaveSettings(); })),
        ], Loc.T("settings.agents.group_sounds")));

        // ----- quick tests -----
        var testApproval = new Button { Content = Loc.T("settings.agents.test_approval_btn"), Padding = new Thickness(12, 6, 12, 6), IsEnabled = !readOnly };
        AutomationProperties.SetName(testApproval, Loc.T("settings.agents.test_approval_btn"));
        testApproval.Click += (_, _) => m.SendApprovalTest();

        var testDone = new Button { Content = Loc.T("settings.agents.test_done_btn"), Padding = new Thickness(12, 6, 12, 6), IsEnabled = !readOnly };
        AutomationProperties.SetName(testDone, Loc.T("settings.agents.test_done_btn"));
        testDone.Click += (_, _) => m.SendDoneTest();

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.agents.test_approval_row"),
                Loc.T("settings.agents.test_approval_hint"),
                testApproval),
            UiKit.SettingsRow(Loc.T("settings.agents.test_done_row"),
                Loc.T("settings.agents.test_done_hint"),
                testDone),
        ], Loc.T("settings.agents.group_test")));

        return page;
    }
}
