using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MyIsland.Core;
using MyIsland.Interop;
using MyIsland.Modules;
using MyIsland.Theme;

namespace MyIsland.Shell;

/// <summary>Normal activatable window. Left nav lists every registered settings section; section views are created lazily, once.</summary>
public partial class SettingsWindow : Window
{
    static SettingsWindow? _instance;
    readonly Dictionary<string, FrameworkElement> _views = new();
    readonly Dictionary<string, RadioButton> _buttons = new();
    readonly Dictionary<string, TextBlock> _navLabels = new();
    readonly Registry<SettingsSectionDescriptor> _sections;
    string? _currentSectionId;
    bool _noAnim;

    /// <summary>The open settings window, if any (debug channel).</summary>
    internal static SettingsWindow? Current => _instance;

    SettingsWindow(Registry<SettingsSectionDescriptor> sections)
    {
        _sections = sections;
        InitializeComponent();
        Title = Loc.T("settings.window_title");
        Icon = AppIcon.Render(32);
        foreach (var s in sections.Items)
        {
            var id = s.Id;
            if (id == "about")
            {
                var separator = new Border { Height = 1, Margin = new Thickness(12, 12, 12, 12) };
                separator.SetResourceReference(Border.BackgroundProperty, "StrokeBrush");
                Nav.Children.Add(separator);
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var glyph = new TextBlock { Text = s.Glyph, Style = (Style)FindResource("Glyph"), FontSize = 15, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(glyph);
            var label = new TextBlock { Text = Loc.SettingsTitle(id, s.Title), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(label);
            _navLabels[id] = label;
            var rb = new RadioButton { Style = (Style)FindResource("NavButton"), Content = row, GroupName = "nav", Margin = new Thickness(0, 0, 0, 4) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(rb, "settings-nav-" + id);
            rb.Checked += (_, _) => { Select(id); rb.BringIntoView(); };
            Nav.Children.Add(rb);
            _buttons[id] = rb;
        }
        SourceInitialized += (_, _) => ApplyTitleBar();
        Loc.LanguageChanged += RefreshLocalization;
        Closed += (_, _) => Loc.LanguageChanged -= RefreshLocalization;
    }

    void RefreshLocalization()
    {
        Title = Loc.T("settings.window_title");
        foreach (var s in _sections.Items)
            if (_navLabels.TryGetValue(s.Id, out var lbl))
                lbl.Text = Loc.SettingsTitle(s.Id, s.Title);
        _views.Clear();
        if (_currentSectionId is not null)
        {
            var prevAnim = _noAnim;
            _noAnim = true;
            var offset = Scroll.VerticalOffset;
            Select(_currentSectionId);
            Scroll.ScrollToVerticalOffset(offset);
            _noAnim = prevAnim;
        }
    }

    /// <summary>Shows the single settings window (creating it on first use) and optionally jumps to a section.</summary>
    public static void Show(Registry<SettingsSectionDescriptor> sections, GeneralSettings gs, string? sectionId)
    {
        if (_instance is null)
        {
            var w = new SettingsWindow(sections);
            PropertyChangedEventHandler onTheme = (_, e) =>
            {
                if (e.PropertyName is nameof(GeneralSettings.Theme) or nameof(GeneralSettings.VisualPreset))
                    w.ApplyTitleBar();
            };
            gs.PropertyChanged += onTheme;
            w.Closed += (_, _) => { gs.PropertyChanged -= onTheme; _instance = null; };
            _instance = w;
        }
        var win = _instance;
        ((Window)win).Show();
        win.WindowState = WindowState.Normal;
        win.Activate();
        var first = sectionId is not null && win._buttons.ContainsKey(sectionId) ? sectionId : win._sections.Items.FirstOrDefault()?.Id;
        if (first is not null) win._buttons[first].IsChecked = true;
    }

    void Select(string id)
    {
        _currentSectionId = id;
        if (!_views.TryGetValue(id, out var v))
        {
            var d = _sections.Find(id)!;
            try { v = d.Factory(); }
            catch (Exception ex)
            {
                Log.Error($"Settings section '{id}' failed", ex);
                v = Placeholder.Create(Glyphs.Warning, Loc.SettingsTitle(id, d.Title), Loc.T("settings.section_failed"));
            }
            _views[id] = v;
        }
        Scroll.Content = v;
        Scroll.ScrollToTop();
        if (IsLoaded && Motion.Enabled && !_noAnim)
            v.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
    }

    /// <summary>Dark or light caption matching the theme (also re-applied when the theme changes).</summary>
    void ApplyTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        int dark = ThemeManager.IsDark ? 1 : 0;
        Native.DwmSetWindowAttribute(hwnd, 20, ref dark, 4); // DWMWA_USE_IMMERSIVE_DARK_MODE
        if (FindResource("WindowBrush") is SolidColorBrush b)
        {
            int bgr = b.Color.R | (b.Color.G << 8) | (b.Color.B << 16);
            Native.DwmSetWindowAttribute(hwnd, 35, ref bgr, 4); // caption color
            Native.DwmSetWindowAttribute(hwnd, 34, ref bgr, 4); // border color
        }
    }

    /// <summary>Snapshot tool: renders off-screen, through <paramref name="save"/>, every section <paramref name="wants"/> by id (and
    /// <c>&lt;id&gt;-end</c>, the bottom of a page taller than the window).</summary>
    internal static void Snapshot(Registry<SettingsSectionDescriptor> sections, Func<string, bool> wants, Action<FrameworkElement, string> save)
    {
        if (!sections.Items.Any(s => wants(s.Id) || wants(s.Id + "-end"))) return;
        var w = new SettingsWindow(sections) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false, _noAnim = true };
        w.Show();
        try
        {
            foreach (var s in sections.Items)
            {
                if (!wants(s.Id) && !wants(s.Id + "-end")) continue;
                w._buttons[s.Id].IsChecked = true;
                w.UpdateLayout();
                if (wants(s.Id)) save((FrameworkElement)w.Content, s.Id);
                if (w.Scroll.ScrollableHeight <= 0 || !wants(s.Id + "-end")) continue;
                w.Scroll.ScrollToEnd(); // tall pages (Game mode segments): a second shot of the bottom
                w.UpdateLayout();
                save((FrameworkElement)w.Content, s.Id + "-end");
                w.Scroll.ScrollToHome();
            }
        }
        finally { w.Close(); }
    }
}
