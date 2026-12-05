using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

/// <summary>Shared STA host holding the single WPF <see cref="Application"/> permitted per <see cref="AppDomain"/>.</summary>
internal static class WpfTestApp
{
    static readonly object Gate = new();
    static Dispatcher? _dispatcher;
    static Application? _app;

    public static void Run(Action<Application> body)
    {
        EnsureStarted();
        Exception? failure = null;
        _dispatcher!.Invoke(() =>
        {
            try { body(_app!); }
            catch (Exception ex) { failure = ex; }
        });
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_dispatcher is not null) return;
            using var ready = new ManualResetEventSlim(false);
            Exception? initError = null;
            var t = new Thread(() =>
            {
                try
                {
                    var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    if (app.Resources.MergedDictionaries.Count < 2)
                    {
                        app.Resources.MergedDictionaries.Clear();
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary());
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/MyIsland;component/Theme/Styles.xaml") });
                    }
                    app.Resources["AccentBrush"] = Brushes.CornflowerBlue;
                    app.Resources["AccentHoverBrush"] = Brushes.RoyalBlue;
                    app.Resources["AccentSoftBrush"] = new SolidColorBrush(Color.FromArgb(40, 100, 149, 237));
                    app.Resources["OnAccentBrush"] = Brushes.White;
                    _app = app;
                    _dispatcher = Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex) { initError = ex; }
                finally { ready.Set(); }
                if (initError is null) Dispatcher.Run();
            })
            { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.Wait();
            if (initError is not null) throw new InvalidOperationException("WPF test host failed to start", initError);
        }
    }
}
