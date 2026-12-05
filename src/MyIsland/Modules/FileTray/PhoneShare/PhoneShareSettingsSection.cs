using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.FileTray;

internal static class PhoneShareSettingsSection
{
    public static FrameworkElement Create(PhoneShareService svc, PhoneShareState st, bool readOnly)
    {
        var cfg = svc.Settings;
        var page = UiKit.Page(Loc.T("settings.transfer.title"));
        page.Children.Add(UiKit.SettingsIntro(Loc.T("settings.transfer.intro")));

        // 1. Receive folder
        var folderText = new TextBlock
        {
            Text = cfg.ResolveReceiveFolder(),
            FontSize = 11.5,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        folderText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var chooseBtn = new Button { Content = Loc.T("settings.capture.choose_btn"), Padding = new Thickness(12, 6, 12, 6), ToolTip = Loc.T("settings.transfer.choose_tip") };
        AutomationProperties.SetName(chooseBtn, Loc.T("settings.transfer.choose_tip"));
        chooseBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dlg = new OpenFolderDialog { Title = Loc.T("settings.transfer.choose_dialog"), InitialDirectory = cfg.ResolveReceiveFolder() };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                cfg.ReceiveFolder = dlg.FolderName;
                folderText.Text = cfg.ResolveReceiveFolder();
                svc.SaveSettings();
            }
        };

        var openFolderBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Folder,
            Width = 28,
            Height = 28,
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = Loc.T("settings.transfer.open_tip"),
        };
        AutomationProperties.SetName(openFolderBtn, Loc.T("settings.transfer.open_tip"));
        openFolderBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dir = cfg.ResolveReceiveFolder();
            try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
            catch { }
        };

        var resetFolderBtn = new Button { Content = Loc.T("settings.transfer.default_btn"), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(4, 0, 0, 0), ToolTip = Loc.T("settings.transfer.default_tip") };
        AutomationProperties.SetName(resetFolderBtn, Loc.T("settings.transfer.default_tip"));
        resetFolderBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            cfg.ReceiveFolder = "";
            folderText.Text = cfg.ResolveReceiveFolder();
            svc.SaveSettings();
        };

        var folderCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        folderCtrl.Children.Add(folderText);
        folderCtrl.Children.Add(chooseBtn);
        folderCtrl.Children.Add(openFolderBtn);
        folderCtrl.Children.Add(resetFolderBtn);

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.transfer.folder"), Loc.T("settings.transfer.folder_hint"), folderCtrl),
        ], title: Loc.T("settings.transfer.group_storage")));

        // 2. Security & 4G Tunnel
        var lanPinToggle = UiKit.Toggle(cfg.RequirePinInLan, on =>
        {
            cfg.RequirePinInLan = on;
            svc.SaveSettings();
        });

        var providerOptions = new (string Label, TunnelProviderPreference Value)[]
        {
            (Loc.T("settings.transfer.provider_auto"), TunnelProviderPreference.Auto),
            (Loc.T("settings.transfer.provider_cf"), TunnelProviderPreference.CloudflareOnly),
            (Loc.T("settings.transfer.provider_lhr"), TunnelProviderPreference.LocalhostRunOnly),
        };
        var providerCombo = new ComboBox { Width = 250 };
        foreach (var opt in providerOptions) providerCombo.Items.Add(opt.Label);
        var pIdx = Array.FindIndex(providerOptions, o => o.Value == cfg.TunnelProvider);
        providerCombo.SelectedIndex = pIdx >= 0 ? pIdx : 0;
        providerCombo.SelectionChanged += (_, _) =>
        {
            if (providerCombo.SelectedIndex < 0) return;
            svc.SetTunnelProvider(providerOptions[providerCombo.SelectedIndex].Value);
        };

        var idleOptions = new (string Label, int Minutes)[]
        {
            (Loc.F("settings.transfer.idle_min", 10), 10),
            (Loc.F("settings.transfer.idle_min", 15), 15),
            (Loc.T("settings.transfer.idle_min_default"), 30),
            (Loc.F("settings.transfer.idle_min", 60), 60),
            (Loc.T("settings.transfer.idle_never"), 0),
        };
        var idleCombo = new ComboBox { Width = 175 };
        foreach (var opt in idleOptions) idleCombo.Items.Add(opt.Label);
        var idx = Array.FindIndex(idleOptions, o => o.Minutes == cfg.TunnelIdleMinutes);
        idleCombo.SelectedIndex = idx >= 0 ? idx : 2;
        idleCombo.SelectionChanged += (_, _) =>
        {
            if (idleCombo.SelectedIndex < 0) return;
            cfg.TunnelIdleMinutes = idleOptions[idleCombo.SelectedIndex].Minutes;
            svc.SaveSettings();
        };

        var cfStatus = new TextBlock
        {
            FontSize = 11.5,
            MaxWidth = 185,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        cfStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Bind(cfStatus, TextBlock.TextProperty, st, nameof(PhoneShareState.CloudflaredStatus));

        var cfActionBtn = new Button { Padding = new Thickness(12, 6, 12, 6), ToolTip = Loc.T("settings.transfer.cf_tool") };
        void SyncCfBtn()
        {
            cfActionBtn.Content = st.CloudflaredDownloading
                ? Loc.F("settings.transfer.cf_downloading", st.CloudflaredDownloadPercent)
                : st.CloudflaredAvailable ? Loc.T("settings.transfer.cf_recheck") : Loc.T("settings.transfer.cf_download");
            cfActionBtn.IsEnabled = !st.CloudflaredDownloading;
            AutomationProperties.SetName(cfActionBtn, (string)cfActionBtn.Content);
        }
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PhoneShareState.CloudflaredAvailable) or nameof(PhoneShareState.CloudflaredDownloading) or nameof(PhoneShareState.CloudflaredDownloadPercent))
                SyncCfBtn();
        };
        SyncCfBtn();
        cfActionBtn.Click += async (_, _) =>
        {
            if (readOnly) return;
            if (st.CloudflaredAvailable) svc.RefreshCloudflaredStatus();
            else await svc.DownloadCloudflaredAsync();
        };

        var cfCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        cfCtrl.Children.Add(cfStatus);
        cfCtrl.Children.Add(cfActionBtn);

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.transfer.lan_pin"), Loc.T("settings.transfer.lan_pin_hint"), lanPinToggle),
            UiKit.SettingsRow(Loc.T("settings.transfer.provider"), Loc.T("settings.transfer.provider_hint"), providerCombo),
            UiKit.SettingsRow(Loc.T("settings.transfer.idle"), Loc.T("settings.transfer.idle_hint"), idleCombo),
            UiKit.SettingsRow(Loc.T("settings.transfer.cf_tool"), Loc.T("settings.transfer.cf_tool_hint"), cfCtrl),
        ], title: Loc.T("settings.transfer.group_tunnel")));

        // 3. LAN & Windows Firewall
        var adapterCombo = new ComboBox { Width = 210 };
        void PopulateAdapters()
        {
            adapterCombo.Items.Clear();
            adapterCombo.Items.Add(Loc.T("settings.transfer.adapter_auto"));
            foreach (var a in st.Addresses)
                adapterCombo.Items.Add(a.Adapter);

            if (string.IsNullOrWhiteSpace(cfg.PreferredAdapter))
            {
                adapterCombo.SelectedIndex = 0;
            }
            else
            {
                var foundIdx = -1;
                for (var i = 1; i < adapterCombo.Items.Count; i++)
                {
                    if (string.Equals(adapterCombo.Items[i]?.ToString(), cfg.PreferredAdapter, StringComparison.OrdinalIgnoreCase))
                    {
                        foundIdx = i;
                        break;
                    }
                }
                adapterCombo.SelectedIndex = foundIdx >= 0 ? foundIdx : 0;
            }
        }
        PopulateAdapters();
        st.Addresses.CollectionChanged += (_, _) => PopulateAdapters();
        adapterCombo.SelectionChanged += (_, _) =>
        {
            if (adapterCombo.SelectedIndex < 0) return;
            cfg.PreferredAdapter = adapterCombo.SelectedIndex == 0 ? "" : adapterCombo.SelectedItem?.ToString() ?? "";
            svc.SaveSettings();
            if (!readOnly) svc.FindAddresses();
        };

        var fwStatus = new TextBlock
        {
            Text = readOnly ? Loc.T("settings.transfer.fw_demo") : Loc.T("settings.transfer.fw_unchecked"),
            FontSize = 11.5,
            MaxWidth = 175,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        fwStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var fwBtn = new Button { Content = Loc.T("settings.transfer.fw_btn"), Padding = new Thickness(12, 6, 12, 6), ToolTip = Loc.T("settings.transfer.firewall_hint") };
        AutomationProperties.SetName(fwBtn, Loc.T("settings.transfer.fw_btn"));
        fwBtn.Click += async (_, _) =>
        {
            if (readOnly) return;
            fwBtn.IsEnabled = false;
            try
            {
                var (hasRule, detail) = await PhoneShareNative.CheckLanFirewallRuleAsync();
                if (hasRule)
                {
                    fwStatus.Text = detail;
                }
                else
                {
                    var (_, msg) = await PhoneShareNative.OpenLanFirewallRuleAsync();
                    fwStatus.Text = msg;
                }
            }
            finally
            {
                fwBtn.IsEnabled = true;
            }
        };

        var fwCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        fwCtrl.Children.Add(fwStatus);
        fwCtrl.Children.Add(fwBtn);

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow(Loc.T("settings.transfer.adapter"), Loc.T("settings.transfer.adapter_hint"), adapterCombo),
            UiKit.SettingsRow(Loc.T("settings.transfer.firewall"), Loc.T("settings.transfer.firewall_hint"), fwCtrl),
        ], title: Loc.T("settings.transfer.group_lan")));

        return page;
    }
}
