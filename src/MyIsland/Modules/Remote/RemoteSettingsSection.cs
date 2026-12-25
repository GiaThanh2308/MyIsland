using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MyIsland.Modules.Remote.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Remote;

internal static class RemoteSettingsSection
{
    public static FrameworkElement Create(RemoteService svc, RemoteState st, bool readOnly)
    {
        var cfg = svc.Settings;
        var page = UiKit.Page("Remote Companion");
        page.Children.Add(UiKit.SettingsIntro(
            "Local and Tailscale REST/WebSocket v1 bridge for QR pairing, whitelisted file pull (HTTP Range), and resumable PC inbox uploads. " +
            "Internal pipes (MyIsland.Agents, MyIsland.Notify) and port 47821 are never exposed."));

        // Inline error banner
        var errorBanner = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 14),
        };
        errorBanner.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        errorBanner.SetResourceReference(Border.BorderBrushProperty, "DangerBrush");
        var errorText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        UiKit.Bind(errorText, TextBlock.TextProperty, st, nameof(RemoteState.ErrorText));
        errorBanner.Child = errorText;
        UiKit.BindVisible(errorBanner, st, nameof(RemoteState.HasError));
        page.Children.Add(errorBanner);

        // 1. Bridge status & network binding
        var statusLine = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        statusLine.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Bind(statusLine, TextBlock.TextProperty, st, nameof(RemoteState.StatusText));

        var enableToggle = UiKit.Toggle(readOnly ? st.IsRunning : cfg.Enabled, on => svc.SetEnabled(on));
        AutomationProperties.SetName(enableToggle, "Enable Remote Bridge");
        var enableCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        enableCtrl.Children.Add(statusLine);
        enableCtrl.Children.Add(enableToggle);

        var bindCombo = new ComboBox { Width = 190 };
        AutomationProperties.SetName(bindCombo, "Bind address");
        void PopulateBindIps()
        {
            var current = cfg.BindAddress;
            bindCombo.Items.Clear();
            bindCombo.Items.Add("127.0.0.1");
            foreach (var ip in st.DetectedTailscaleIps)
            {
                if (!bindCombo.Items.Contains(ip)) bindCombo.Items.Add(ip);
            }
            if (!string.IsNullOrWhiteSpace(current) && !bindCombo.Items.Contains(current))
                bindCombo.Items.Add(current);
            bindCombo.SelectedItem = bindCombo.Items.Contains(current) ? current : "127.0.0.1";
        }
        PopulateBindIps();

        var refreshIpBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Refresh,
            Width = 28,
            Height = 28,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Refresh Tailscale IPs",
        };
        AutomationProperties.SetName(refreshIpBtn, "Refresh Tailscale IPs");
        refreshIpBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            svc.RefreshTailscaleIps();
            PopulateBindIps();
        };

        var portBox = new TextBox { Width = 78, Text = cfg.Port.ToString(), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(portBox, "Bridge port");
        var applyNetBtn = new Button { Content = "Apply", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0), ToolTip = "Apply bind address and port" };
        AutomationProperties.SetName(applyNetBtn, "Apply bind address and port");
        applyNetBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var addr = bindCombo.SelectedItem?.ToString() ?? "127.0.0.1";
            if (!int.TryParse(portBox.Text.Trim(), out var port))
            {
                st.ErrorText = "Port must be a valid number between 1024 and 65535.";
                st.HasError = true;
                return;
            }
            svc.UpdateBindConfig(addr, port);
        };

        var bindCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bindCtrl.Children.Add(bindCombo);
        bindCtrl.Children.Add(refreshIpBtn);
        bindCtrl.Children.Add(new TextBlock { Text = ":", Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
        bindCtrl.Children.Add(portBox);
        bindCtrl.Children.Add(applyNetBtn);

        var inboxText = new TextBlock
        {
            Text = readOnly ? @"C:\Users\demo\Downloads\MyIsland Remote Inbox" : cfg.ResolveInboxFolder(),
            FontSize = 11.5,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        inboxText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var chooseInboxBtn = new Button { Content = "Choose", Padding = new Thickness(12, 5, 12, 5), ToolTip = "Choose PC inbox upload folder" };
        AutomationProperties.SetName(chooseInboxBtn, "Choose PC inbox upload folder");
        chooseInboxBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dlg = new OpenFolderDialog { Title = "Choose Remote Inbox Folder", InitialDirectory = cfg.ResolveInboxFolder() };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                if (svc.SetInboxFolder(dlg.FolderName))
                    inboxText.Text = cfg.ResolveInboxFolder();
            }
        };

        var openInboxBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Folder,
            Width = 28,
            Height = 28,
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "Open inbox folder",
        };
        AutomationProperties.SetName(openInboxBtn, "Open inbox folder");
        openInboxBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dir = cfg.ResolveInboxFolder();
            try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
            catch { }
        };

        var inboxCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        inboxCtrl.Children.Add(inboxText);
        inboxCtrl.Children.Add(chooseInboxBtn);
        inboxCtrl.Children.Add(openInboxBtn);

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Bridge listener", "Bind strictly to 127.0.0.1 or your Tailscale IP (never 0.0.0.0).", enableCtrl),
            UiKit.SettingsRow("Bind address & port", st.TailscaleHint, bindCtrl),
            UiKit.SettingsRow("Inbox upload folder", "Files uploaded from your phone land here atomically.", inboxCtrl),
        ], title: "Network & Storage"));

        // 2. QR Pairing
        var pairBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("AccentButton"),
            Content = "New pairing QR",
            Padding = new Thickness(14, 6, 14, 6),
            ToolTip = "Generate a one-time QR pairing code valid for 2 minutes",
        };
        AutomationProperties.SetName(pairBtn, "New pairing QR");
        pairBtn.Click += (_, _) => svc.StartPairing();

        var cancelPairBtn = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Cancel active pairing challenge",
        };
        AutomationProperties.SetName(cancelPairBtn, "Cancel active pairing challenge");
        UiKit.BindVisible(cancelPairBtn, st, nameof(RemoteState.IsPairingOpen));
        cancelPairBtn.Click += (_, _) => svc.CancelPairing();

        var pairCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        pairCtrl.Children.Add(pairBtn);
        pairCtrl.Children.Add(cancelPairBtn);

        var scopePanel = new WrapPanel { Margin = new Thickness(16, 4, 16, 10) };
        foreach (var scope in RemoteScopes.All)
        {
            var cb = new CheckBox
            {
                Content = scope,
                IsChecked = cfg.DefaultScopes.Contains(scope, StringComparer.Ordinal),
                Margin = new Thickness(0, 0, 14, 6),
                FontSize = 11.5,
            };
            AutomationProperties.SetName(cb, $"Scope {scope}");
            cb.Checked += (_, _) => { if (!readOnly) svc.SetDefaultScope(scope, true); };
            cb.Unchecked += (_, _) => { if (!readOnly) svc.SetDefaultScope(scope, false); };
            scopePanel.Children.Add(cb);
        }

        var qrBox = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Margin = new Thickness(16, 2, 16, 12),
        };
        qrBox.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        qrBox.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        UiKit.BindVisible(qrBox, st, nameof(RemoteState.IsPairingOpen));

        var qrGrid = new Grid();
        qrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        qrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var qrImg = new Image { Width = 116, Height = 116, Stretch = Stretch.Uniform };
        RenderOptions.SetEdgeMode(qrImg, EdgeMode.Aliased);
        UiKit.Bind(qrImg, Image.SourceProperty, st, nameof(RemoteState.PairingQrImage));
        var qrFrame = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(6), Padding = new Thickness(4), Child = qrImg };
        qrGrid.Children.Add(qrFrame);

        var qrInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        var qrTitle = new TextBlock { Text = "Scan with your phone", FontSize = 13, FontWeight = FontWeights.SemiBold };
        var qrExpiry = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 4, 0, 6) };
        qrExpiry.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        UiKit.Bind(qrExpiry, TextBlock.TextProperty, st, nameof(RemoteState.PairingExpiresText));
        var qrUrlText = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
        qrUrlText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        UiKit.Bind(qrUrlText, TextBlock.TextProperty, st, nameof(RemoteState.PairingUrl));
        var copyLinkBtn = new Button { Content = "Copy pairing link", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(10, 4, 10, 4), ToolTip = "Copy pairing link with fragment secret" };
        AutomationProperties.SetName(copyLinkBtn, "Copy pairing link");
        copyLinkBtn.Click += (_, _) =>
        {
            if (readOnly || string.IsNullOrEmpty(st.PairingUrl)) return;
            try { System.Windows.Clipboard.SetText(st.PairingUrl); } catch { }
        };
        qrInfo.Children.Add(qrTitle);
        qrInfo.Children.Add(qrExpiry);
        qrInfo.Children.Add(qrUrlText);
        qrInfo.Children.Add(copyLinkBtn);
        Grid.SetColumn(qrInfo, 1);
        qrGrid.Children.Add(qrInfo);
        qrBox.Child = qrGrid;

        var pairingBody = new StackPanel();
        pairingBody.Children.Add(scopePanel);
        pairingBody.Children.Add(qrBox);

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("One-time pairing", "Secret stays inside URL #fragment and is never logged or stored in plaintext.", pairCtrl),
            pairingBody,
        ], title: "Device Pairing"));

        // 3. Paired devices
        var revokeAllBtn = new Button
        {
            Content = "Revoke all",
            Padding = new Thickness(12, 5, 12, 5),
            ToolTip = "Revoke all paired devices and rotate server token pepper",
        };
        AutomationProperties.SetName(revokeAllBtn, "Revoke all devices");
        revokeAllBtn.Click += (_, _) => svc.RevokeAllDevices();

        var devicesList = new StackPanel();
        void RebuildDevices()
        {
            devicesList.Children.Clear();
            if (!st.HasDevices)
            {
                var empty = Placeholder.Create("\uE8EA", "No paired devices", "Create a one-time QR code above to pair your phone.");
                empty.Margin = new Thickness(16, 12, 16, 12);
                devicesList.Children.Add(empty);
                return;
            }
            foreach (var d in st.Devices)
            {
                var row = new Grid { Margin = new Thickness(16, 8, 16, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                info.Children.Add(new TextBlock { Text = d.DeviceName, FontSize = 13 });
                var meta = new TextBlock { Text = $"{d.MetaText} · {d.ScopesText}", FontSize = 11, TextWrapping = TextWrapping.Wrap };
                meta.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                info.Children.Add(meta);
                var revBtn = new Button { Content = "Revoke", Padding = new Thickness(10, 4, 10, 4), ToolTip = $"Revoke {d.DeviceName}" };
                AutomationProperties.SetName(revBtn, $"Revoke {d.DeviceName}");
                var capturedId = d.DeviceId;
                revBtn.Click += (_, _) => svc.RevokeDevice(capturedId);
                Grid.SetColumn(revBtn, 1);
                row.Children.Add(info);
                row.Children.Add(revBtn);
                devicesList.Children.Add(row);
            }
        }
        RebuildDevices();
        st.Devices.CollectionChanged += (_, _) => RebuildDevices();

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Active tokens", "Only HMAC-SHA256 token hashes are stored on disk. Pepper lives in Windows Credential Manager / DPAPI.", revokeAllBtn),
            devicesList,
        ], title: "Paired Devices"));

        // 4. Whitelist folders
        var addWlBtn = new Button { Content = "Add folder", Padding = new Thickness(12, 5, 12, 5), ToolTip = "Add a whitelisted folder for read-only phone pull" };
        AutomationProperties.SetName(addWlBtn, "Add whitelist folder");
        addWlBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dlg = new OpenFolderDialog { Title = "Add Whitelist Folder" };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                svc.AddWhitelistFolder(dlg.FolderName);
        };

        var wlList = new StackPanel();
        void RebuildWhitelist()
        {
            wlList.Children.Clear();
            if (!st.HasWhitelist)
            {
                var empty = Placeholder.Create(Glyphs.Folder, "No whitelisted folders", "Pinned FileTray files are shared automatically. Add a folder to browse it from your phone.");
                empty.Margin = new Thickness(16, 12, 16, 12);
                wlList.Children.Add(empty);
                return;
            }
            foreach (var w in st.Whitelist)
            {
                var row = new Grid { Margin = new Thickness(16, 8, 16, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                info.Children.Add(new TextBlock { Text = w.Label, FontSize = 13 });
                var pathTxt = new TextBlock { Text = w.Path, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                pathTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                info.Children.Add(pathTxt);
                var rmBtn = new Button { Content = "Remove", Padding = new Thickness(10, 4, 10, 4), ToolTip = $"Remove {w.Label}" };
                AutomationProperties.SetName(rmBtn, $"Remove {w.Label}");
                var capturedPath = w.Path;
                rmBtn.Click += (_, _) => svc.RemoveWhitelistFolder(capturedPath);
                Grid.SetColumn(rmBtn, 1);
                row.Children.Add(info);
                row.Children.Add(rmBtn);
                wlList.Children.Add(row);
            }
        }
        RebuildWhitelist();
        st.Whitelist.CollectionChanged += (_, _) => RebuildWhitelist();

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Allowed folders", "Drive roots, MyIsland data folder, symlinks, and credential files are always blocked.", addWlBtn),
            wlList,
        ], title: "File Vault Whitelist"));

        // 4b. Remote Session Project Whitelist (claude / codex only, no raw shell)
        var addProjBtn = new Button { Content = "Add project", Padding = new Thickness(12, 5, 12, 5), ToolTip = "Add a whitelisted project folder for remote claude/codex sessions" };
        AutomationProperties.SetName(addProjBtn, "Add whitelisted project");
        addProjBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dlg = new OpenFolderDialog { Title = "Add Whitelisted Project Folder" };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                svc.AddProjectWhitelist(dlg.FolderName);
        };

        var projList = new StackPanel();
        void RebuildProjects()
        {
            projList.Children.Clear();
            if (!st.HasProjects)
            {
                var empty = Placeholder.Create(Glyphs.Folder, "No whitelisted projects", "Only folders listed here can start remote claude or codex sessions.");
                empty.Margin = new Thickness(16, 12, 16, 12);
                projList.Children.Add(empty);
                return;
            }
            foreach (var p in st.Projects)
            {
                var row = new Grid { Margin = new Thickness(16, 8, 16, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                info.Children.Add(new TextBlock { Text = $"{p.Alias} ({p.ProvidersText})", FontSize = 13 });
                var pathTxt = new TextBlock { Text = p.Path, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                pathTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                info.Children.Add(pathTxt);
                var rmBtn = new Button { Content = "Remove", Padding = new Thickness(10, 4, 10, 4), ToolTip = $"Remove project {p.Alias}" };
                AutomationProperties.SetName(rmBtn, $"Remove project {p.Alias}");
                var capturedPath = p.Path;
                rmBtn.Click += (_, _) => svc.RemoveProjectWhitelist(capturedPath);
                Grid.SetColumn(rmBtn, 1);
                row.Children.Add(info);
                row.Children.Add(rmBtn);
                projList.Children.Add(row);
            }
        }
        RebuildProjects();
        st.Projects.CollectionChanged += (_, _) => RebuildProjects();

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Allowed projects", "Remote sessions run only in whitelisted projects with claude or codex (never arbitrary shell).", addProjBtn),
            projList,
        ], title: "Session Project Whitelist"));

        // 5. Recent transfers
        var txList = new StackPanel();
        void RebuildTransfers()
        {
            txList.Children.Clear();
            if (!st.HasTransfers)
            {
                var empty = Placeholder.Create("\uE896", "No remote transfers yet", "Files pulled or uploaded through Remote Companion will appear here.");
                empty.Margin = new Thickness(16, 12, 16, 12);
                txList.Children.Add(empty);
                return;
            }
            foreach (var t in st.Transfers.Take(10))
            {
                var row = new Grid { Margin = new Thickness(16, 7, 16, 7) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                var icon = UiKit.Glyph(t.Glyph, 14, "AccentBrush");
                icon.VerticalAlignment = VerticalAlignment.Center;
                icon.Margin = new Thickness(0, 0, 10, 0);
                var info = new StackPanel();
                info.Children.Add(new TextBlock { Text = t.Name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
                var meta = new TextBlock { Text = t.MetaText, FontSize = 11 };
                meta.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                info.Children.Add(meta);
                Grid.SetColumn(info, 1);
                row.Children.Add(icon);
                row.Children.Add(info);
                txList.Children.Add(row);
            }
        }
        RebuildTransfers();
        st.Transfers.CollectionChanged += (_, _) => RebuildTransfers();

        page.Children.Add(UiKit.SettingsGroup([txList], title: "Recent Transfers"));

        return page;
    }
}
