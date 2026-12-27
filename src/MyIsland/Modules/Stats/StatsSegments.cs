using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using MyIsland.Theme;

namespace MyIsland.Modules.Stats;

/// <summary>Pill and game bar views of the Stats module. Built in code: no XAML parse on the cold start path. Minimum widths keep changing digits from resizing the host.</summary>
internal static class StatsSegments
{
    // ---------- pill: CPU, GPU, RAM, battery, clock in one element ----------

    public static FrameworkElement Pill(StatsState st, Action<bool> gpuWanted)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(Pair("CPU", st, nameof(StatsState.CpuText), 48, small: true, gap: true, pill: true));
        var gpu = Pair("GPU", st, nameof(StatsState.GpuText), 48, small: true, gap: true, pill: true);
        UiKit.BindVisible(gpu, st, nameof(StatsState.ShowGpu));
        p.Children.Add(gpu);
        p.IsVisibleChanged += (_, e) => gpuWanted((bool)e.NewValue);
        p.Children.Add(Pair("RAM", st, nameof(StatsState.RamText), 92, small: true, gap: true, pill: true));
        p.Children.Add(Battery(st, 13, gap: true, pill: true));
        p.Children.Add(Clock(st, 13, 36));
        return p;
    }

    public static FrameworkElement CompactClock(StatsState st) => Clock(st, 13, 36);

    // ---------- game bar: one element per segment (the shell sets margins and inherits the bar font size) ----------

    /// <summary>"60 FPS": color-coded numeric FPS readout (green >= 55, yellow 30-54, red &lt; 30). Only sampled while visible.</summary>
    public static FrameworkElement GameFps(StatsState st, Action<bool> wanted)
    {
        var value = new Run { FontWeight = FontWeights.SemiBold };
        UiKit.Bind(value, Run.TextProperty, st, nameof(StatsState.FpsText));
        var label = Label(" FPS");
        var t = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 48 };
        t.Inlines.Add(value);
        t.Inlines.Add(label);

        void ApplyColor() => value.SetResourceReference(TextElement.ForegroundProperty, st.FpsBrushKey);
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StatsState.FpsBrushKey)) ApplyColor();
        };
        ApplyColor();
        // Visibility controls the sampler itself. Keep the segment visible while no reading is available.
        t.IsVisibleChanged += (_, e) => wanted((bool)e.NewValue);
        return t;
    }

    public static FrameworkElement GameCpu(StatsState st) => Pair("CPU", st, nameof(StatsState.CpuText), 44);

    /// <summary>"GPU 34% 61°C": the temperature shows in the game bar only.</summary>
    public static FrameworkElement GameGpu(StatsState st, Action<bool> wanted)
    {
        var t = Gpu(st, wanted, 44);
        t.Inlines.Add(Bound(st, nameof(StatsState.GpuTempText)));
        return t;
    }

    public static FrameworkElement GameRam(StatsState st) => Pair("RAM", st, nameof(StatsState.RamText), 96);
    public static FrameworkElement GameNet(StatsState st) => Net(st, 124);
    public static FrameworkElement GameBattery(StatsState st) => Battery(st, 12);
    public static FrameworkElement GameClock(StatsState st) => Clock(st, null, 34);

    // ---------- parts ----------

    static Run Label(string text, bool label = false, double? size = null, string brushKey = "TextTertiaryBrush")
    {
        var r = new Run(text);
        if (label) r.FontWeight = FontWeights.SemiBold;
        if (size is { } s) r.FontSize = s;
        r.SetResourceReference(TextElement.ForegroundProperty, brushKey);
        return r;
    }

    static Run Bound(StatsState st, string path) => UiKit.Bind(new Run(), Run.TextProperty, st, path);

    /// <summary>"CPU 12%": semibold label, then the bound value. <paramref name="small"/>: 10 pt label (game bar labels inherit the bar size).</summary>
    static TextBlock Pair(string label, StatsState st, string path, double minWidth, bool small = false, bool gap = false, bool pill = false)
    {
        var t = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = minWidth };
        if (gap) t.Margin = new Thickness(0, 0, 12, 0);
        t.Inlines.Add(Label(label, label: true, size: small ? 10 : null, brushKey: pill ? "PillSecondaryBrush" : "TextTertiaryBrush"));
        t.Inlines.Add(new Run(" "));
        t.Inlines.Add(Bound(st, path));
        return t;
    }

    /// <summary>Collapsed while the GPU counter is unusable. <paramref name="wanted"/> follows the visibility so the sampler queries the GPU only while it shows.</summary>
    static TextBlock Gpu(StatsState st, Action<bool> wanted, double minWidth, bool small = false, bool gap = false)
    {
        var t = Pair("GPU", st, nameof(StatsState.GpuText), minWidth, small, gap);
        UiKit.BindVisible(t, st, nameof(StatsState.GpuAvailable));
        t.IsVisibleChanged += (_, e) => wanted((bool)e.NewValue);
        return t;
    }

    static TextBlock Net(StatsState st, double minWidth, bool gap = false)
    {
        var t = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = minWidth };
        if (gap) t.Margin = new Thickness(0, 0, 12, 0);
        t.Inlines.Add(Label("↓"));
        t.Inlines.Add(Bound(st, nameof(StatsState.NetDownText)));
        t.Inlines.Add(new Run("  "));
        t.Inlines.Add(Label("↑"));
        t.Inlines.Add(Bound(st, nameof(StatsState.NetUpText)));
        return t;
    }

    /// <summary>Battery glyph and percentage; collapsed without a battery.</summary>
    static FrameworkElement Battery(StatsState st, double glyphSize, bool gap = false, bool pill = false)
    {
        var glyph = new TextBlock { Style = (Style)Application.Current.FindResource("Glyph"), FontSize = glyphSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        if (pill) glyph.SetResourceReference(TextBlock.ForegroundProperty, "PillSecondaryBrush");
        UiKit.Bind(glyph, TextBlock.TextProperty, st, nameof(StatsState.BatteryGlyph));
        var text = new TextBlock { MinWidth = 28, VerticalAlignment = VerticalAlignment.Center };
        UiKit.Bind(text, TextBlock.TextProperty, st, nameof(StatsState.BatteryText));
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (gap) p.Margin = new Thickness(0, 0, 12, 0);
        p.Children.Add(glyph);
        p.Children.Add(text);
        return UiKit.BindVisible(p, st, nameof(StatsState.HasBattery));
    }

    static TextBlock Clock(StatsState st, double? size, double minWidth)
    {
        var t = new TextBlock { FontWeight = FontWeights.SemiBold, MinWidth = minWidth, VerticalAlignment = VerticalAlignment.Center };
        if (size is { } s) t.FontSize = s;
        return UiKit.Bind(t, TextBlock.TextProperty, st, nameof(StatsState.Clock));
    }
}
