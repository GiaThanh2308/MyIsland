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
        AgentStatus.Working => DateTime.UtcNow - s.Since < TimeSpan.FromMinutes(1) ? "Working" : $"Working for {Span(DateTime.UtcNow - s.Since)}",
        AgentStatus.Done => DateTime.UtcNow - s.Since < TimeSpan.FromMinutes(1) ? "Done just now" : $"Done {Span(DateTime.UtcNow - s.Since)} ago",
        _ => "Ready",
    };

    static string Span(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h" : $"{Math.Max(1, (int)t.TotalMinutes)}m";

    /// <summary>Pill and game bar: status dot + text, plus a small green indicator dot while any finished session is unseen.</summary>
    public static FrameworkElement Segment(AgentsState st)
    {
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var text = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis };
        UiKit.Bind(text, TextBlock.TextProperty, st, nameof(AgentsState.PillText));
        var doneDot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Có tác vụ Agent vừa hoàn thành" };
        doneDot.SetResourceReference(Shape.FillProperty, "SuccessBrush");

        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(dot);
        p.Children.Add(text);
        p.Children.Add(doneDot);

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
            Content = "Đồng ý",
            Style = (Style)Application.Current.FindResource("AccentButton"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Đồng ý cho Agent tiếp tục chạy ngầm (khóa an toàn 700 ms khi mới hiện)",
        };
        AutomationProperties.SetName(allowBtn, "Đồng ý");

        var denyBtn = new Button
        {
            Content = "Từ chối",
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(6, 0, 0, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Từ chối hành động này",
        };
        denyBtn.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
        AutomationProperties.SetName(denyBtn, "Từ chối");

        var focusContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var focusGlyph = UiKit.Glyph(ShowGlyph, 11, "TextPrimaryBrush");
        focusGlyph.VerticalAlignment = VerticalAlignment.Center;
        focusGlyph.Margin = new Thickness(0, 0, 5, 0);
        focusContent.Children.Add(focusGlyph);
        focusContent.Children.Add(new TextBlock { Text = "Mở", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
        var focusBtn = new Button
        {
            Content = focusContent,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Mở cửa sổ IDE / Terminal của phiên Agent này",
        };
        AutomationProperties.SetName(focusBtn, "Mở cửa sổ");

        var dismissAppBtn = new Button
        {
            Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Close, ToolTip = "Đóng",
        };
        AutomationProperties.SetName(dismissAppBtn, "Đóng thẻ");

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
            Content = "Mở cửa sổ",
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Đưa cửa sổ IDE / Terminal của phiên Agent này lên phía trước",
        };
        AutomationProperties.SetName(doneOpenBtn, "Mở cửa sổ");
        doneOpenBtn.Click += (_, e) => { e.Handled = true; module.OpenDoneNotice(); };

        var doneCloseBtn = new Button
        {
            Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Close, ToolTip = "Đóng",
        };
        AutomationProperties.SetName(doneCloseBtn, "Đóng thông báo");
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
                appSummary.Text = string.IsNullOrWhiteSpace(req.Summary) ? "Cần bạn xác nhận thao tác" : req.Summary;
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
                doneStatus.Text = string.IsNullOrWhiteSpace(done.Detail) ? "Đã hoàn thành tác vụ" : $"Hoàn thành · {done.Detail}";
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
        Sync();
        return root;
    }

    public static Border Hover(UIElement child)
    {
        var b = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 4), Child = child };
        b.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "ControlHoverBrush");
        b.MouseLeave += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        return b;
    }

    public static Button IconButton(string glyph, string tip, Action click)
    {
        var b = new Button { Content = glyph, ToolTip = tip, Width = 26, Height = 26, Margin = new Thickness(4, 0, 0, 0), Style = (Style)Application.Current.FindResource("IconButton") };
        b.Click += (_, _) => click();
        return b;
    }

    const string PriceNote = "At API list prices. A Pro or Max plan is not billed per token.";

    static FrameworkElement? UsageColumn(AgentsState st, AgentSession s)
    {
        if (!st.Usage.TryGetValue(s.Id, out var u) || u.Today.Tokens == 0) return null;
        var cost = new TextBlock { Text = Usage.FormatCost(u.Today), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
        var tokens = UiKit.Text($"{Usage.FormatTokens(u.Today.Tokens)} tokens", "Muted");
        tokens.HorizontalAlignment = HorizontalAlignment.Right;
        tokens.Margin = new Thickness(0, 2, 0, 0);
        var tip = $"Today: {u.Today}";
        if (u.Total.Tokens != u.Today.Tokens) tip += $"\nWhole session: {u.Total}";
        if (st.ProjectToday(s.Cwd) is var p && p.Tokens != u.Today.Tokens) tip += $"\nToday in {s.Name}: {p}";
        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Background = Brushes.Transparent, ToolTip = $"{tip}\n{PriceNote}" };
        col.Children.Add(cost);
        col.Children.Add(tokens);
        return col;
    }

    public static FrameworkElement? TodayLine(AgentsState st)
    {
        var today = st.Today;
        if (today.Tokens == 0) return null;
        var label = UiKit.Text("Today", "Muted");
        var value = UiKit.Text(today.ToString(), "Muted");
        value.HorizontalAlignment = HorizontalAlignment.Right;
        var g = new Grid { Margin = new Thickness(10, 0, 10, 6), Background = Brushes.Transparent, ToolTip = $"Every Claude Code session today.\n{PriceNote}" };
        g.Children.Add(label);
        g.Children.Add(value);
        return g;
    }

    public static UIElement Row(AgentsModule module, AgentsState st, AgentSession s, UIElement? below = null)
    {
        var icon = UiKit.Glyph(s.Status == AgentStatus.Done ? Glyphs.Accept : AgentsModule.Icon, 14, s.Status == AgentStatus.Done && s.HasUnseenDone ? "SuccessBrush" : StatusBrush(s.Status));
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var tile = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(6), Child = icon };
        tile.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");

        var titleText = s.Title.Length > 0 ? s.Title : s.Name;
        var name = new TextBlock { Text = titleText, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = s.Cwd.Length > 0 ? s.Cwd : null };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
        titleLine.Children.Add(name);
        if (s.HasUnseenDone)
        {
            var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, "SuccessBrush");
            titleLine.Children.Add(dot);
        }

        var meta = UiKit.Text(Meta(s), "Muted");
        meta.TextWrapping = TextWrapping.NoWrap;
        meta.TextTrimming = TextTrimming.CharacterEllipsis;
        meta.Margin = new Thickness(0, 2, 0, 0);
        if (s.Status == AgentStatus.NeedsYou) meta.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        var text = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(titleLine);
        text.Children.Add(meta);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), MinWidth = 60 };
        if (s.Window != 0 || s.Link.Length > 0 || s.Agent == "antigravity")
            buttons.Children.Add(IconButton(ShowGlyph, s.Link.Length > 0 ? "Open the session" : s.T3Thread is not null ? "Show T3 Code" : s.Agent == "antigravity" ? "Show Antigravity" : "Show its terminal", () => module.Show(s)));
        if (s.Status is AgentStatus.Done or AgentStatus.Ready) buttons.Children.Add(IconButton(Glyphs.Close, "Clear", () => module.Dismiss(s)));

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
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
    const string Expand = "", Collapse = "";

    readonly AgentsModule _module;
    readonly AgentsState _st;
    readonly StackPanel _rows = new() { Margin = new Thickness(0, 0, 0, 12) };
    readonly FrameworkElement _empty;
    readonly Dictionary<int, TextBlock> _metas = [];
    readonly Dictionary<string, TextBlock> _summaries = [];
    string _shape = "";
    int _confirm;

    public AgentsTab(AgentsModule module, AgentsState st)
    {
        _module = module;
        _st = st;
        Margin = new Thickness(19, 2, 19, 0);
        _empty = Placeholder.Create(AgentsModule.Icon, "No agents running", "");
        if (_empty is Panel p)
        {
            var open = new Button { Content = "Open settings", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
            open.Click += (_, _) => module.OpenSettings();
            p.Children.Add(open);
        }
        var texts = ((Panel)_empty).Children.OfType<TextBlock>().Skip(1).ToList();
        void Empty()
        {
            (texts[0].Text, texts[1].Text) = AgentsStatus.Empty(module.ConnectedKinds());
        }
        module.HooksChanged += Empty;
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) Empty(); };
        Empty();
        Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = _rows });
        Children.Add(_empty);
        st.Changed += Render;
        st.GroupsChanged += () =>
        {
            if (Shape() != _shape) { Render(); return; }
            foreach (var g in _st.Groups) if (_metas.TryGetValue(g.Root, out var t)) t.Text = Meta(g);
            foreach (var (id, t) in _summaries) t.Text = Summary(Groups(id));
        };
        Render();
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
        var header = new TextBlock { Text = "Left running", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 8, 0, 0) };
        _rows.Children.Add(header);
        var hint = UiKit.Text("Started by agents whose shell or session has ended. Nothing will stop these for you.", "Muted");
        hint.Margin = new Thickness(2, 2, 0, 8);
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
        _summaries[s.Id] = text;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(chevron);
        line.Children.Add(text);
        var toggle = new Button
        {
            Content = line, Padding = new Thickness(8, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = s.Expanded ? "Hide processes" : "Show processes",
        };
        AutomationProperties.SetName(toggle, toggle.ToolTip as string);
        toggle.Click += (_, _) => { s.Expanded = !s.Expanded; Render(); };

        var panel = new StackPanel { Margin = new Thickness(32, 4, 0, 0) };
        panel.Children.Add(toggle);
        if (s.Expanded)
            foreach (var g in groups)
            {
                var row = GroupRow(g);
                row.Margin = new Thickness(6, 6, 0, 0);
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
            count == 1 ? "1 process" : $"{count} processes",
            ProcessTracker.Size(list.Sum(g => g.Memory)),
            ProcessTracker.PortText([.. list.SelectMany(g => g.Ports).Distinct().Order()]),
        }.Where(t => t.Length > 0));
    }

    static string Meta(ProcGroup g) => g.LeftRunning ? string.Join(" · ", new[] { g.Project, g.Meta }.Where(t => t.Length > 0)) : g.Meta;

    FrameworkElement GroupRow(ProcGroup g)
    {
        var label = new TextBlock { Text = g.Label, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = g.Label };
        var meta = UiKit.Text(Meta(g), "Muted");
        meta.TextWrapping = TextWrapping.NoWrap;
        meta.TextTrimming = TextTrimming.CharacterEllipsis;
        meta.Margin = new Thickness(0, 2, 0, 0);
        _metas[g.Root] = meta;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(label);
        text.Children.Add(meta);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (_confirm == g.Root)
        {
            var ask = UiKit.Text(g.Members.Length == 1 ? "End this process?" : $"End {g.Members.Length} processes?", "Muted");
            ask.VerticalAlignment = VerticalAlignment.Center;
            ask.TextWrapping = TextWrapping.NoWrap;
            var stop = new Button { Content = "Stop", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 2, 12, 2), Style = (Style)Application.Current.FindResource("AccentButton") };
            stop.Click += (_, _) => { _confirm = 0; _module.Stop(g); Render(); };
            buttons.Children.Add(ask);
            buttons.Children.Add(stop);
            buttons.Children.Add(AgentsViews.IconButton(Glyphs.Close, "Cancel", () => { _confirm = 0; Render(); }));
        }
        else
        {
            var stop = new Button { Content = "Stop", Padding = new Thickness(12, 2, 12, 2), ToolTip = "End it and everything it started" };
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
        var page = UiKit.Page("Agents");
        page.Children.Add(UiKit.SettingsIntro("T3 Code tự động đồng bộ khi chạy. Claude Code, Codex và Google Antigravity sử dụng hook cục bộ trỏ về MyIsland.exe (luôn sao lưu .bak trước khi sửa)."));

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
            AutomationProperties.SetName(button, $"Connect {hooks.Title}");
            var row = UiKit.SettingsRow(hooks.Title, "", button);
            var hint = (TextBlock)((StackPanel)row.Children[0]).Children[1];
            hookRows.Add(row);
            var connected = false;

            void Sync()
            {
                var (status, detail) = hooks.Check();
                connected = status == HookStatus.Connected;
                button.Content = connected ? "Disconnect" : status == HookStatus.OtherCopy ? "Use this copy" : $"Connect {hooks.Title}";
                if (connected) button.ClearValue(FrameworkElement.StyleProperty);
                else button.Style = (Style)Application.Current.FindResource("AccentButton");
                var (text, brush) = status switch
                {
                    HookStatus.Connected => AgentsStatus.Connected(hooks.Kind, readOnly ? hooks is ClaudeHooks : m.Seen(hooks.Kind)),
                    HookStatus.OtherCopy => ($"Connected to another copy of MyIsland ({detail}).", "WarningBrush"),
                    HookStatus.Error => ($"Could not read {hooks.FileName}: {detail}", "DangerBrush"),
                    _ => ($"Gắn hook vào {hooks.ShownPath} và sao lưu tệp .bak trước khi sửa.", "TextSecondaryBrush"),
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
                if (error is not null) { hint.Text = $"Could not change {hooks.FileName}: {error}"; hint.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush"); }
                button.IsEnabled = true;
            };
            Sync();
        }
        page.Children.Add(UiKit.SettingsGroup(hookRows, "Kết nối Agent"));

        void SyncAll() { foreach (var sync in syncs) sync(); }
        page.Loaded += (_, _) => { m.HooksChanged += SyncAll; SyncAll(); };
        page.Unloaded += (_, _) => m.HooksChanged -= SyncAll;

        // ----- pop-up & 2-way approval -----
        var doneDuration = new ComboBox { Width = 140 };
        foreach (var s in DonePopupSeconds) doneDuration.Items.Add($"{s} giây");
        doneDuration.SelectedIndex = Array.IndexOf(DonePopupSeconds, DonePopupSeconds.MinBy(v => Math.Abs(v - cfg.DonePopupSeconds)));
        doneDuration.SelectionChanged += (_, _) =>
        {
            if (doneDuration.SelectedIndex >= 0) { cfg.DonePopupSeconds = DonePopupSeconds[doneDuration.SelectedIndex]; m.SaveSettings(); }
        };

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Duyệt lệnh 2 chiều ngay trên thanh nổi",
                "Tự bung thẻ Đồng ý / Từ chối / Mở cửa sổ khi Agent xin phép chạy lệnh (có khóa an toàn 700 ms chống bấm nhầm).",
                UiKit.Toggle(cfg.TwoWayApproval, on => { cfg.TwoWayApproval = on; m.SaveSettings(); })),
            UiKit.SettingsRow("Pop-up khi Agent hoàn thành",
                "Tự bung thẻ thông báo trên Glance khi một phiên Agent chạy xong tác vụ.",
                UiKit.Toggle(cfg.PopupDone, on => { cfg.PopupDone = on; m.SaveSettings(); })),
            UiKit.SettingsRow("Thời gian hiển thị pop-up hoàn thành",
                "Tạm dừng đếm ngược khi rê chuột lên đảo (mặc định 7 giây).",
                doneDuration),
        ], "Pop-up trên thanh nổi"));

        // ----- sounds -----
        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Âm báo khi Agent cần duyệt",
                "Không phát trong Game mode hoặc khi micro đang họp. Đổi âm thanh tại Settings, Sounds.",
                UiKit.Toggle(cfg.SoundNeedsYou, on => { cfg.SoundNeedsYou = on; m.SaveSettings(); })),
            UiKit.SettingsRow("Âm báo khi Agent xong việc",
                "Không phát trong Game mode hoặc khi micro đang họp. Đổi âm thanh tại Settings, Sounds.",
                UiKit.Toggle(cfg.SoundDone, on => { cfg.SoundDone = on; m.SaveSettings(); })),
        ], "Âm báo"));

        // ----- quick tests -----
        var testApproval = new Button { Content = "Thử pop-up Agent xin duyệt", Padding = new Thickness(14, 6, 14, 6), IsEnabled = !readOnly };
        AutomationProperties.SetName(testApproval, "Thử pop-up Agent xin duyệt");
        testApproval.Click += (_, _) => m.SendApprovalTest();

        var testDone = new Button { Content = "Thử pop-up Agent hoàn thành", Padding = new Thickness(14, 6, 14, 6), IsEnabled = !readOnly };
        AutomationProperties.SetName(testDone, "Thử pop-up Agent hoàn thành");
        testDone.Click += (_, _) => m.SendDoneTest();

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Kiểm thử thẻ xin duyệt 2 chiều",
                "Kiểm tra ngay bố cục Đồng ý / Từ chối / Mở cửa sổ và khóa an toàn 700 ms trên Glance.",
                testApproval),
            UiKit.SettingsRow("Kiểm thử thẻ hoàn thành",
                "Kiểm tra ngay thẻ thông báo hoàn thành và cơ chế tạm dừng khi rê chuột.",
                testDone),
        ], "Kiểm thử nhanh"));

        return page;
    }
}
