using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Theme;

namespace MyIsland.Modules.Office;

internal static class OfficeSettingsSection
{
    public static FrameworkElement Create(OfficeSettings cfg, Action saveSettings)
    {
        var page = UiKit.Page("Office");
        page.Children.Add(UiKit.SettingsIntro("Cấu hình thư mục lưu kết quả, chất lượng nén mặc định và hành vi sau khi xử lý bộ công cụ Office offline."));

        // 1. Output location group
        var modeBox = new ComboBox { Width = 220 };
        modeBox.Items.Add("Documents\\MyIsland\\Office");
        modeBox.Items.Add("Cùng thư mục tệp gốc");
        modeBox.SelectedIndex = cfg.OutputFolderMode == OfficeOutputFolderMode.NextToSource ? 1 : 0;

        var pathText = new TextBlock
        {
            Text = OfficeOutputPaths.ResolveOutputDir(cfg),
            FontSize = 11.5,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        pathText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        pathText.ToolTip = pathText.Text;

        var pickBtn = new Button { Content = "Chọn...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
        AutomationProperties.SetName(pickBtn, "Chọn thư mục lưu Office");
        pickBtn.Click += (_, _) =>
        {
            var current = OfficeOutputPaths.ResolveOutputDir(cfg);
            var dlg = new OpenFolderDialog
            {
                Title = "Chọn thư mục xuất Office",
                InitialDirectory = Directory.Exists(current) ? current : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                cfg.CustomOutputFolder = dlg.FolderName;
                cfg.OutputFolderMode = OfficeOutputFolderMode.DocumentsOffice;
                modeBox.SelectedIndex = 0;
                pathText.Text = OfficeOutputPaths.ResolveOutputDir(cfg);
                pathText.ToolTip = pathText.Text;
                saveSettings();
            }
        };

        var openBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = Glyphs.Folder,
            ToolTip = "Mở thư mục xuất Office",
            Width = 28,
            Height = 28,
        };
        openBtn.Click += (_, _) =>
        {
            var dir = OfficeOutputPaths.ResolveOutputDir(cfg);
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true })?.Dispose();
            }
            catch { }
        };

        void SyncFolderControls()
        {
            bool custom = cfg.OutputFolderMode == OfficeOutputFolderMode.DocumentsOffice;
            pickBtn.IsEnabled = custom;
            pathText.Text = custom ? OfficeOutputPaths.ResolveOutputDir(cfg) : "Lưu ngay cạnh từng tệp gốc (không ghi đè)";
            pathText.ToolTip = pathText.Text;
        }

        modeBox.SelectionChanged += (_, _) =>
        {
            cfg.OutputFolderMode = modeBox.SelectedIndex == 1
                ? OfficeOutputFolderMode.NextToSource
                : OfficeOutputFolderMode.DocumentsOffice;
            SyncFolderControls();
            saveSettings();
        };
        SyncFolderControls();

        var folderControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        folderControls.Children.Add(pathText);
        folderControls.Children.Add(pickBtn);
        folderControls.Children.Add(openBtn);

        var autoOpenToggle = UiKit.Toggle(cfg.AutoOpenOutputFolder, v =>
        {
            cfg.AutoOpenOutputFolder = v;
            saveSettings();
        });

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Vị trí lưu kết quả", "Luôn ghi tệp mới qua cơ chế nguyên tử, tự đổi tên chống trùng.", modeBox),
            UiKit.SettingsRow("Thư mục mặc định", "Áp dụng khi chọn lưu tập trung trong Documents.", folderControls),
            UiKit.SettingsRow("Tự mở thư mục khi xong", "Mở Explorer chọn tệp kết quả ngay sau khi tác vụ hoàn thành.", autoOpenToggle),
        ], title: "Xuất tệp & Lưu trữ"));

        // 2. Default compression group
        var imgQualLabel = new TextBlock
        {
            Text = $"{Math.Clamp(cfg.DefaultImageQuality, 30, 95)}%",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Width = 42,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var imgSlider = new Slider
        {
            Width = 150,
            Minimum = 30,
            Maximum = 95,
            TickFrequency = 5,
            IsSnapToTickEnabled = false,
            Value = Math.Clamp(cfg.DefaultImageQuality, 30, 95),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(imgSlider, "Chất lượng nén ảnh mặc định");
        imgSlider.ValueChanged += (_, e) =>
        {
            var q = (int)Math.Round(e.NewValue);
            cfg.DefaultImageQuality = q;
            imgQualLabel.Text = $"{q}%";
            saveSettings();
        };

        var imgGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        imgGroup.Children.Add(imgQualLabel);
        imgGroup.Children.Add(imgSlider);

        var pdfCompBox = new ComboBox { Width = 170 };
        pdfCompBox.Items.Add("Nhẹ (ưu tiên nét)");
        pdfCompBox.Items.Add("Cân bằng");
        pdfCompBox.Items.Add("Mạnh (nhỏ nhất)");
        pdfCompBox.SelectedIndex = cfg.DefaultPdfCompression switch
        {
            PdfCompressionLevel.Light => 0,
            PdfCompressionLevel.Strong => 2,
            _ => 1,
        };
        pdfCompBox.SelectionChanged += (_, _) =>
        {
            cfg.DefaultPdfCompression = pdfCompBox.SelectedIndex switch
            {
                0 => PdfCompressionLevel.Light,
                2 => PdfCompressionLevel.Strong,
                _ => PdfCompressionLevel.Balanced,
            };
            saveSettings();
        };

        page.Children.Add(UiKit.SettingsGroup(
        [
            UiKit.SettingsRow("Chất lượng nén ảnh mặc định", "Khuyến nghị 75–85% cho ảnh tài liệu và chia sẻ nhanh.", imgGroup),
            UiKit.SettingsRow("Mức nén PDF mặc định", "Tối ưu luồng nội dung và tái nén ảnh nhúng trong PDF.", pdfCompBox),
        ], title: "Nén mặc định"));

        return page;
    }
}
