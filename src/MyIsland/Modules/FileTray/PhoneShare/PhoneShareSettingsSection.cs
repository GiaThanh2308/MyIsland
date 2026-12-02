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
        var page = UiKit.Page("Transfer (LAN & 4G)");
        page.Children.Add(UiKit.SettingsIntro("Truyền tệp và văn bản hai chiều không giới hạn dung lượng qua Wi-Fi nội bộ hoặc đường hầm Cloudflare 4G."));

        // 1. Thư mục nhận tệp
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

        var chooseBtn = new Button { Content = "Chọn...", Padding = new Thickness(10, 4, 10, 4), ToolTip = "Chọn thư mục lưu tệp nhận từ điện thoại" };
        AutomationProperties.SetName(chooseBtn, "Chọn thư mục lưu tệp nhận về");
        chooseBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dlg = new OpenFolderDialog { Title = "Chọn thư mục nhận tệp MyIsland", InitialDirectory = cfg.ResolveReceiveFolder() };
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
            ToolTip = "Mở thư mục nhận tệp",
        };
        AutomationProperties.SetName(openFolderBtn, "Mở thư mục nhận tệp");
        openFolderBtn.Click += (_, _) =>
        {
            if (readOnly) return;
            var dir = cfg.ResolveReceiveFolder();
            try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
            catch { }
        };

        var resetFolderBtn = new Button { Content = "Mặc định", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(4, 0, 0, 0), ToolTip = "Khôi phục về Downloads\\MyIsland" };
        AutomationProperties.SetName(resetFolderBtn, "Khôi phục thư mục mặc định");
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
            UiKit.SettingsRow("Thư mục lưu tệp nhận về", "Mặc định lưu qua tệp tạm .part rồi chuyển nguyên tử vào Downloads\\MyIsland\\.", folderCtrl),
        ], title: "Lưu trữ"));

        // 2. Bảo mật & Đường hầm 4G
        var lanPinToggle = UiKit.Toggle(cfg.RequirePinInLan, on =>
        {
            cfg.RequirePinInLan = on;
            svc.SaveSettings();
        });

        var providerOptions = new (string Label, TunnelProviderPreference Value)[]
        {
            ("Tự động (Cloudflare → Dự phòng lhr.life)", TunnelProviderPreference.Auto),
            ("Chỉ Cloudflare Quick Tunnel", TunnelProviderPreference.CloudflareOnly),
            ("Chỉ kênh dự phòng (lhr.life / SSH)", TunnelProviderPreference.LocalhostRunOnly),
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
            ("10 phút", 10),
            ("15 phút", 15),
            ("30 phút (Mặc định)", 30),
            ("60 phút", 60),
            ("Không tự tắt", 0),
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

        var cfActionBtn = new Button { Padding = new Thickness(10, 4, 10, 4), ToolTip = "Tải hoặc kiểm tra công cụ cloudflared.exe" };
        void SyncCfBtn()
        {
            cfActionBtn.Content = st.CloudflaredDownloading
                ? $"Đang tải {st.CloudflaredDownloadPercent}%"
                : st.CloudflaredAvailable ? "Kiểm tra lại" : "Tải cloudflared (~40 MB)";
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
            UiKit.SettingsRow("Yêu cầu PIN 6 số cho LAN", "Chế độ 4G luôn bắt buộc Token + PIN 6 số (QR quét 1 chạm vào thẳng, mở link tay phải nhập PIN).", lanPinToggle),
            UiKit.SettingsRow("Nguồn đường hầm 4G", "Tự động thử Cloudflare trước; nếu gặp lỗi 429 hoặc nghẽn IP sẽ tự chuyển ngay sang localhost.run (OpenSSH).", providerCombo),
            UiKit.SettingsRow("Tự tắt đường hầm 4G khi rảnh", "Tự đóng tiến trình đường hầm và giải phóng cổng khi không có hoạt động truyền tải.", idleCombo),
            UiKit.SettingsRow("Công cụ Cloudflare (cloudflared.exe)", "Lưu tại %LocalAppData%\\MyIsland\\tools\\cloudflared.exe hoặc dùng bản có sẵn trong PATH.", cfCtrl),
        ], title: "Bảo mật & Đường hầm 4G"));

        // 3. Mạng LAN & Tường lửa Windows
        var adapterCombo = new ComboBox { Width = 210 };
        void PopulateAdapters()
        {
            adapterCombo.Items.Clear();
            adapterCombo.Items.Add("Tự động (Tốt nhất)");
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
            Text = readOnly ? "Đã cho phép kết nối LAN (Private)" : "Chưa kiểm tra",
            FontSize = 11.5,
            MaxWidth = 175,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        fwStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var fwBtn = new Button { Content = "Kiểm tra / Mở cổng", Padding = new Thickness(10, 4, 10, 4), ToolTip = "Kiểm tra và thêm quy tắc Windows Firewall cho LAN" };
        AutomationProperties.SetName(fwBtn, "Kiểm tra và mở cổng Windows Firewall cho LAN");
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
            UiKit.SettingsRow("Card mạng LAN mặc định", "Tự lọc bỏ card ảo (WSL, Hyper-V, VMware, Loopback) và ưu tiên Wi-Fi/Ethernet chính.", adapterCombo),
            UiKit.SettingsRow("Tường lửa Windows (LAN)", "Mở quy tắc cho MyIsland.exe nhận kết nối từ điện thoại trong mạng nội bộ.", fwCtrl),
        ], title: "Mạng cục bộ (LAN)"));

        return page;
    }
}
