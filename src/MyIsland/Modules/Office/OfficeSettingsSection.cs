using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Office;

internal static class OfficeSettingsSection
{
    public static FrameworkElement Create(OfficeSettings cfg, Action saveSettings)
    {
        var page = UiKit.Page(Loc.T("settings.office.title"));
        page.Children.Add(UiKit.SettingsIntro(Loc.T("settings.office.intro")));

        // 1. Output location group
        var modeBox = new ComboBox { Width = 220 };
        modeBox.Items.Add(Loc.T("settings.office.mode_docs"));
        modeBox.Items.Add(Loc.T("settings.office.mode_next"));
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

        var pickBtn = new Button { Content = Loc.T("settings.capture.choose_btn"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(pickBtn, Loc.T("settings.office.choose_title"));
        pickBtn.Click += (_, _) =>
        {
            var current = OfficeOutputPaths.ResolveOutputDir(cfg);
            var dlg = new OpenFolderDialog
            {
                Title = Loc.T("settings.office.choose_title"),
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
            ToolTip = Loc.T("settings.office.open_tip"),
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
            pathText.Text = custom ? OfficeOutputPaths.ResolveOutputDir(cfg) : Loc.T("settings.office.next_to_source_note");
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
            UiKit.SettingsRow(Loc.T("settings.office.output_mode"), Loc.T("settings.office.output_mode_hint"), modeBox),
            UiKit.SettingsRow(Loc.T("settings.office.default_dir"), Loc.T("settings.office.default_dir_hint"), folderControls),
            UiKit.SettingsRow(Loc.T("settings.office.auto_open"), Loc.T("settings.office.auto_open_hint"), autoOpenToggle),
        ], title: Loc.T("settings.office.group_export")));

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
        System.Windows.Documents.Typography.SetNumeralAlignment(imgQualLabel, FontNumeralAlignment.Tabular);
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
        AutomationProperties.SetName(imgSlider, Loc.T("settings.office.img_quality"));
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
        pdfCompBox.Items.Add(Loc.T("settings.office.pdf_light"));
        pdfCompBox.Items.Add(Loc.T("settings.office.pdf_balanced"));
        pdfCompBox.Items.Add(Loc.T("settings.office.pdf_strong"));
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
            UiKit.SettingsRow(Loc.T("settings.office.img_quality"), Loc.T("settings.office.img_quality_hint"), imgGroup),
            UiKit.SettingsRow(Loc.T("settings.office.pdf_level"), Loc.T("settings.office.pdf_level_hint"), pdfCompBox),
        ], title: Loc.T("settings.office.group_compress")));

        return page;
    }
}
