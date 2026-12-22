using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Notifications;

/// <summary>Settings page: chat popups, toast time, error behaviour, retention, the HTTP endpoint with its token, and per-app mute.</summary>
internal static class NotificationsSettingsSection
{
    static readonly int[] ToastSeconds = [0, 4, 6, 10, 15, 30];
    static readonly int[] ChatPopupSeconds = [3, 4, 5, 6, 8, 10];
    static readonly int[] RetentionDays = [1, 3, 7, 14, 30];

    public static FrameworkElement Create(NotificationsModule m, NotificationsState st)
    {
        var cfg = m.Config;
        cfg.EnsureDefaultChatApps();

        var page = UiKit.Page(Loc.T("settings.notifications.title"));
        page.Children.Add(UiKit.SettingsIntro(Loc.T("settings.notifications.intro")));

        // ----- chat message popups -----
        var chatRows = new List<FrameworkElement>
        {
            UiKit.SettingsRow(Loc.T("settings.notifications.chat_enable"), Loc.T("settings.notifications.chat_enable_hint"),
                UiKit.Toggle(cfg.ChatPopupEnabled, on => { cfg.ChatPopupEnabled = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.notifications.chat_privacy"), Loc.T("settings.notifications.chat_privacy_hint"),
                UiKit.Toggle(cfg.ChatPrivacyMode, on => { cfg.ChatPrivacyMode = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.notifications.suppress_win"), Loc.T("settings.notifications.suppress_win_hint"),
                UiKit.Toggle(cfg.SuppressWindowsChatBanner, on => { cfg.SuppressWindowsChatBanner = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.notifications.suppress_zalo"), Loc.T("settings.notifications.suppress_zalo_hint"),
                UiKit.Toggle(cfg.SuppressZaloNativePopup, on => { cfg.SuppressZaloNativePopup = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.notifications.show_all"), Loc.T("settings.notifications.show_all_hint"),
                UiKit.Toggle(cfg.ShowAllWindowsNotifications, on => { cfg.ShowAllWindowsNotifications = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.notifications.chat_debug"), Loc.T("settings.notifications.chat_debug_hint"),
                UiKit.Toggle(cfg.ChatDebugLogging, on => { cfg.ChatDebugLogging = on; m.SaveSettings(); })),
            UiKit.SettingsRow(Loc.T("settings.notifications.chat_sec"), Loc.T("settings.notifications.chat_sec_hint"),
                Choice(ChatPopupSeconds, cfg.ChatPopupSeconds, s => Loc.F("settings.agents.seconds_n", s), v => { cfg.ChatPopupSeconds = v; m.SaveSettings(); })),
        };
        var chatTest = new Button { Content = Loc.T("settings.notifications.chat_test_btn"), Padding = new Thickness(12, 6, 12, 6) };
        AutomationProperties.SetName(chatTest, Loc.T("settings.notifications.chat_test_btn"));
        chatTest.Click += (_, _) => m.SendChatTest();
        chatRows.Add(UiKit.SettingsRow(Loc.T("settings.notifications.chat_test"), Loc.T("settings.notifications.chat_test_hint"), chatTest));
        page.Children.Add(UiKit.SettingsGroup(chatRows, Loc.T("settings.notifications.group_chat")));

        // ----- allowed chat apps -----
        var chatAppsHost = new StackPanel();
        void RebuildChatApps()
        {
            chatAppsHost.Children.Clear();
            var rows = new List<FrameworkElement>();
            foreach (var rule in cfg.ChatApps)
            {
                var r = rule;
                var toggle = UiKit.Toggle(r.Enabled, on => { r.Enabled = on; m.SaveSettings(); });
                AutomationProperties.SetName(toggle, r.DisplayName);
                if (r.IsDefault)
                {
                    rows.Add(UiKit.SettingsRow(r.DisplayName, null, toggle));
                }
                else
                {
                    var remove = new Button
                    {
                        Style = (Style)Application.Current.FindResource("IconButton"),
                        Content = NotifyIcons.Dismiss,
                        ToolTip = $"{Loc.T("settings.gamemode.remove")} {r.DisplayName}",
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    remove.Click += (_, _) =>
                    {
                        cfg.ChatApps.Remove(r);
                        m.SaveSettings();
                        RebuildChatApps();
                    };
                    var right = new StackPanel { Orientation = Orientation.Horizontal };
                    right.Children.Add(toggle);
                    right.Children.Add(remove);
                    rows.Add(UiKit.SettingsRow(r.DisplayName, Loc.T("settings.notifications.custom_app"), right));
                }
            }

            var addBox = new TextBox { Width = 170, MaxLength = 40 };
            AutomationProperties.SetName(addBox, Loc.T("settings.notifications.custom_app"));
            var addBtn = new Button { Content = Loc.T("settings.notifications.add_app_btn"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetName(addBtn, Loc.T("settings.notifications.add_app_btn"));
            void TryAdd()
            {
                var name = addBox.Text.Trim();
                if (name.Length == 0) return;
                if (!cfg.ChatApps.Any(a => string.Equals(a.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                {
                    var id = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
                    if (id.Length == 0) id = Guid.NewGuid().ToString("N")[..8];
                    cfg.ChatApps.Add(new ChatAppRule
                    {
                        Id = id,
                        DisplayName = name,
                        Enabled = true,
                        IsDefault = false,
                        AccentHex = "#5B9DFF",
                        MatchTerms = [name],
                    });
                    m.SaveSettings();
                    addBox.Text = "";
                    RebuildChatApps();
                }
            }
            addBtn.Click += (_, _) => TryAdd();
            addBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) TryAdd(); };
            var addControls = new StackPanel { Orientation = Orientation.Horizontal };
            addControls.Children.Add(addBox);
            addControls.Children.Add(addBtn);
            rows.Add(UiKit.SettingsRow(Loc.T("settings.notifications.add_app_row"), Loc.T("settings.notifications.add_app_hint"), addControls));

            chatAppsHost.Children.Add(UiKit.SettingsGroup(rows, Loc.T("settings.notifications.group_chat_apps")));
        }
        RebuildChatApps();
        page.Children.Add(chatAppsHost);

        // ----- general alerts -----
        var behavior = new List<FrameworkElement>();
        behavior.Add(UiKit.SettingsRow(Loc.T("settings.notifications.mute"), Loc.T("settings.notifications.mute_hint"), NotificationMuteViews.Button(m, st)));

        behavior.Add(UiKit.SettingsRow(Loc.T("settings.notifications.toast_for"), Loc.T("settings.notifications.toast_for_hint"),
            Choice(ToastSeconds, cfg.ToastSeconds, s => s == 0 ? Loc.T("settings.notifications.off") : Loc.F("settings.agents.seconds_n", s), v => { cfg.ToastSeconds = v; m.SaveSettings(); })));
        behavior.Add(UiKit.SettingsRow(Loc.T("settings.notifications.play_sound"), Loc.T("settings.notifications.play_sound_hint"),
            UiKit.Toggle(cfg.Sound, on => { cfg.Sound = on; m.SaveSettings(); })));
        behavior.Add(UiKit.SettingsRow(Loc.T("settings.notifications.open_error"), Loc.T("settings.notifications.open_error_hint"),
            UiKit.Toggle(cfg.OpenOnError, on => { cfg.OpenOnError = on; m.SaveSettings(); })));
        behavior.Add(UiKit.SettingsRow(Loc.T("settings.notifications.quiet_calls"), Loc.T("settings.notifications.quiet_calls_hint"),
            UiKit.Toggle(cfg.QuietDuringCalls, on => { cfg.QuietDuringCalls = on; m.SaveSettings(); m.ApplyQuiet(); })));
        var alerts = UiKit.SettingsGroup(behavior, Loc.T("settings.notifications.group_alerts"));
        var quietStatus = UiKit.BindVisible(Status(st, nameof(NotificationsState.QuietStatus)), st, nameof(NotificationsState.IsQuiet));
        quietStatus.Margin = new Thickness(4, 8, 4, 0);
        alerts.Children.Add(quietStatus);
        page.Children.Add(alerts);

        var history = new List<FrameworkElement>();
        history.Add(UiKit.SettingsRow(Loc.T("settings.notifications.keep_for"), Loc.T("settings.notifications.keep_for_hint"),
            Choice(RetentionDays, cfg.RetentionDays, d => d == 1 ? Loc.T("settings.notifications.one_day") : Loc.F("settings.notifications.n_days", d), v => { cfg.RetentionDays = v; m.SaveSettings(); })));
        var test = new Button { Content = Loc.T("settings.notifications.send_test"), Padding = new Thickness(12, 6, 12, 6) };
        test.Click += (_, _) => m.SendTest();
        history.Add(UiKit.SettingsRow(Loc.T("settings.notifications.try_it"), Loc.T("settings.notifications.try_it_hint"), test));
        page.Children.Add(UiKit.SettingsGroup(history, Loc.T("settings.notifications.group_history")));

        // ----- senders -----
        var cli = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        cli.Children.Add(Note(Loc.T("settings.notifications.cli_note")));
        var pipeStatus = Status(st, nameof(NotificationsState.PipeStatus));
        pipeStatus.Margin = new Thickness(0, 8, 0, 0);
        cli.Children.Add(pipeStatus);
        page.Children.Add(UiKit.SettingsGroup([cli], Loc.T("settings.notifications.group_cli")));

        var http = new List<FrameworkElement>();
        http.Add(UiKit.SettingsRow(Loc.T("settings.notifications.http_enable"), Loc.T("settings.notifications.http_enable_hint"),
            UiKit.Toggle(cfg.HttpEnabled, on => { cfg.HttpEnabled = on; m.ApplyHttp(); })));
        var port = new TextBox { Text = cfg.HttpPort.ToString(), Width = 80, MaxLength = 5 };
        void ApplyPort()
        {
            if (!int.TryParse(port.Text, out var p) || p == cfg.HttpPort) { port.Text = cfg.HttpPort.ToString(); return; }
            cfg.HttpPort = p;
            m.ApplyHttp();
        }
        port.LostFocus += (_, _) => ApplyPort();
        port.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyPort(); };
        http.Add(UiKit.SettingsRow(Loc.T("settings.notifications.port"), Loc.T("settings.notifications.port_hint"), port));

        var shown = new TextBlock { Style = (Style)Application.Current.FindResource("Muted"), FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        void ShowToken() => shown.Text = m.Token.Length > 6 ? m.Token[..6] + "..." : Loc.T("settings.notifications.not_ready");
        ShowToken();
        var copy = new Button { Content = Loc.T("settings.notifications.copy"), Padding = new Thickness(12, 6, 12, 6) };
        copy.Click += (_, _) => { if (m.Token.Length > 0) System.Windows.Clipboard.SetText(m.Token); };
        var renew = new Button { Content = Loc.T("settings.notifications.new_token"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), ToolTip = Loc.T("settings.notifications.new_token_tip") };
        renew.Click += (_, _) => { m.RenewToken(); ShowToken(); };
        var tokenRow = new StackPanel { Orientation = Orientation.Horizontal };
        tokenRow.Children.Add(shown);
        tokenRow.Children.Add(copy);
        tokenRow.Children.Add(renew);
        http.Add(UiKit.SettingsRow(Loc.T("settings.notifications.token"), Loc.T("settings.notifications.token_hint"), tokenRow));
        var local = UiKit.SettingsGroup(http, Loc.T("settings.notifications.group_http"));
        var httpStatus = Status(st, nameof(NotificationsState.HttpStatus));
        httpStatus.Margin = new Thickness(4, 8, 4, 0);
        local.Children.Add(httpStatus);
        page.Children.Add(local);

        // ----- per-app mute -----
        var appRows = new List<FrameworkElement>();
        var apps = st.Items.Select(n => n.App).Concat(cfg.MutedApps).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
        if (apps.Count == 0) appRows.Add(new Border { Padding = new Thickness(16, 12, 16, 12), Child = Note(Loc.T("settings.notifications.apps_empty")) });
        foreach (var app in apps)
            appRows.Add(UiKit.SettingsRow(app, null, UiKit.Toggle(!cfg.MutedApps.Contains(app, StringComparer.OrdinalIgnoreCase), on =>
            {
                cfg.MutedApps.RemoveAll(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase));
                if (!on) cfg.MutedApps.Add(app);
                m.SaveSettings();
            })));
        page.Children.Add(UiKit.SettingsGroup(appRows, Loc.T("settings.notifications.group_apps"), Loc.T("settings.notifications.apps_footer")));
        return page;
    }

    static ComboBox Choice(int[] values, int current, Func<int, string> label, Action<int> set)
    {
        var c = new ComboBox { Width = 140 };
        foreach (var v in values) c.Items.Add(label(v));
        // A hand-edited value that is not in the list shows as the nearest choice until the user picks one.
        c.SelectedIndex = Array.IndexOf(values, values.MinBy(v => Math.Abs(v - current)));
        c.SelectionChanged += (_, _) => { if (c.SelectedIndex >= 0) set(values[c.SelectedIndex]); };
        return c;
    }

    static TextBlock Note(string text)
    {
        var t = UiKit.Text(text);
        t.FontSize = 12;
        return t;
    }

    static TextBlock Status(NotificationsState st, string path)
    {
        var t = UiKit.Text("", "Caption");
        t.FontSize = 12;
        return UiKit.Bind(t, TextBlock.TextProperty, st, path);
    }
}
