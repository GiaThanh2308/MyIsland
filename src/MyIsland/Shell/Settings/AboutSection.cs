using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyIsland.Theme;

namespace MyIsland.Shell.Settings;

internal static class AboutSection
{
    public static FrameworkElement Create(Action showTour, Action quit)
    {
        var page = UiKit.Page("About");
        var identity = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 22) };
        identity.Children.Add(new Image { Source = AppIcon.Render(120), Width = 60, Height = 60, Margin = new Thickness(0, 0, 14, 0) });
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "MyIsland", FontSize = 20, FontWeight = FontWeights.Bold });
        var version = typeof(AboutSection).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.4.0";
        title.Children.Add(UiKit.Text($"Version {version}", "Muted"));
        identity.Children.Add(title);
        page.Children.Add(identity);

        var exit = new Button { Content = "Quit MyIsland" };
        AutomationProperties.SetAutomationId(exit, "quit-myisland");
        exit.Click += (_, _) => quit();
        page.Children.Add(UiKit.SettingsGroup([
            UiKit.SettingsRow("Quit MyIsland", "Stops MyIsland and its running features.", exit)
        ]));

        var tour = new Button { Content = "Show welcome tour" };
        AutomationProperties.SetAutomationId(tour, "about-welcome-tour");
        tour.Click += (_, _) => showTour();
        page.Children.Add(UiKit.SettingsGroup([
            UiKit.SettingsRow("Welcome tour", "What MyIsland does, your features and accounts, in a few steps.", tour),
            UiKit.SettingsRow("Hover the notch", "Opens the panel without taking the keyboard. Set Open on to Click in General to open it only by clicking.", new TextBlock()),
            UiKit.SettingsRow("Click the notch", "Opens the panel with keyboard control.", new TextBlock()),
            UiKit.SettingsRow("Escape or click outside", "Closes the panel and returns focus to your app.", new TextBlock())
        ], title: "Using MyIsland"));
        return page;
    }
}
