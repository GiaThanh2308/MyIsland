using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Shell.Settings;

internal static class AboutSection
{
    public static FrameworkElement Create(Action showTour, Action quit)
    {
        var page = UiKit.Page(Loc.T("settings.about.title"));
        var identity = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 24) };
        identity.Children.Add(new Image { Source = AppIcon.Render(120), Width = 60, Height = 60, Margin = new Thickness(0, 0, 16, 0) });
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "MyIsland", FontSize = 20, FontWeight = FontWeights.SemiBold });
        var version = typeof(AboutSection).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.4.0";
        title.Children.Add(UiKit.Text(Loc.F("settings.about.version", version), "Caption"));
        identity.Children.Add(title);
        page.Children.Add(identity);

        var exit = new Button { Content = Loc.T("settings.about.quit") };
        AutomationProperties.SetAutomationId(exit, "quit-myisland");
        exit.Click += (_, _) => quit();
        page.Children.Add(UiKit.SettingsGroup([
            UiKit.SettingsRow(Loc.T("settings.about.quit"), Loc.T("settings.about.quit_hint"), exit)
        ]));

        var tour = new Button { Content = Loc.T("settings.about.tour_btn") };
        AutomationProperties.SetAutomationId(tour, "about-welcome-tour");
        tour.Click += (_, _) => showTour();
        page.Children.Add(UiKit.SettingsGroup([
            UiKit.SettingsRow(Loc.T("settings.about.tour_row"), Loc.T("settings.about.tour_hint"), tour),
            UiKit.SettingsRow(Loc.T("settings.about.hover_row"), Loc.T("settings.about.hover_hint"), new TextBlock()),
            UiKit.SettingsRow(Loc.T("settings.about.click_row"), Loc.T("settings.about.click_hint"), new TextBlock()),
            UiKit.SettingsRow(Loc.T("settings.about.esc_row"), Loc.T("settings.about.esc_hint"), new TextBlock())
        ], title: Loc.T("settings.about.tour_group")));
        return page;
    }
}
