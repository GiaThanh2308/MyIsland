using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using MyIsland.Core;

namespace MyIsland.Modules.Media;

/// <summary>
/// Configurable 6-style Music Visualizer (ClassicBars, MirrorWave, PulseRing, EqualizerDots, SpectrumLine, None)
/// with 3 color sources (Accent, Artwork, Neutral). Runs at &lt;= 24 fps only while playing and visible,
/// and immediately clears all animations when paused, hidden, or Motion.Enabled is false.
/// </summary>
internal static class MusicVisualizer
{
    const int MaxFps = 24;

    sealed class AnimTarget
    {
        public required DependencyObject Target;
        public required DependencyProperty Property;
        public double Idle;
        public double ActiveIdle;
        public double Min;
        public double Max;
        public int DurationMs;
        public int BeginDelayMs;
    }

    public static FrameworkElement Create(MediaState m, GeneralSettings gs)
    {
        var host = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var targets = new List<AnimTarget>();
        var colorTargets = new List<(FrameworkElement El, DependencyProperty Prop)>();
        var animating = false;

        void ApplyColor()
        {
            foreach (var (el, prop) in colorTargets)
            {
                if (gs.VisualizerColorMode == VisualizerColorMode.Artwork && m.AlbumAccentBrush is { } albumBrush)
                    el.SetValue(prop, albumBrush);
                else if (gs.VisualizerColorMode == VisualizerColorMode.Neutral)
                    el.SetResourceReference(prop, "TextPrimaryBrush");
                else
                    el.SetResourceReference(prop, "AccentBrush");
            }
        }

        void StopAll(bool isPlaying)
        {
            animating = false;
            foreach (var t in targets)
            {
                if (t.Target is Animatable a)
                    a.BeginAnimation(t.Property, null);
                else if (t.Target is UIElement u)
                    u.BeginAnimation(t.Property, null);
                t.Target.SetValue(t.Property, isPlaying ? t.ActiveIdle : t.Idle);
            }
        }

        void Rebuild()
        {
            StopAll(m.IsPlaying);
            host.Children.Clear();
            targets.Clear();
            colorTargets.Clear();

            if (gs.VisualizerStyle == MusicVisualizerStyle.None)
            {
                host.Visibility = Visibility.Collapsed;
                return;
            }
            host.Visibility = Visibility.Visible;
            BuildStyle(gs.VisualizerStyle, host, targets, colorTargets);
            ApplyColor();
            SyncAnim();
        }

        void SyncAnim()
        {
            var want = gs.VisualizerStyle != MusicVisualizerStyle.None
                && m.HasSession
                && m.IsPlaying
                && host.IsVisible
                && Motion.Enabled;

            if (want == animating)
            {
                if (!want) StopAll(m.IsPlaying);
                return;
            }
            animating = want;
            if (!want)
            {
                StopAll(m.IsPlaying);
                return;
            }

            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            foreach (var t in targets)
            {
                var anim = new DoubleAnimation(t.Min, t.Max, TimeSpan.FromMilliseconds(t.DurationMs))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = ease,
                    BeginTime = TimeSpan.FromMilliseconds(t.BeginDelayMs)
                };
                Timeline.SetDesiredFrameRate(anim, MaxFps);
                if (t.Target is Animatable a)
                    a.BeginAnimation(t.Property, anim);
                else if (t.Target is UIElement u)
                    u.BeginAnimation(t.Property, anim);
            }
        }

        m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MediaState.HasSession) or nameof(MediaState.IsPlaying))
                SyncAnim();
            else if (e.PropertyName == nameof(MediaState.AlbumAccentBrush) && gs.VisualizerColorMode == VisualizerColorMode.Artwork)
                ApplyColor();
        };
        gs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GeneralSettings.VisualizerStyle))
                Rebuild();
            else if (e.PropertyName == nameof(GeneralSettings.VisualizerColorMode))
                ApplyColor();
        };
        host.IsVisibleChanged += (_, _) => SyncAnim();
        Motion.Changed += SyncAnim;

        Rebuild();
        return host;
    }

    public static FrameworkElement CreatePreview(GeneralSettings gs)
    {
        var host = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (gs.VisualizerStyle == MusicVisualizerStyle.None)
        {
            var t = new TextBlock { Text = "Off", FontSize = 11 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            host.Children.Add(t);
            return host;
        }
        var targets = new List<AnimTarget>();
        var colorTargets = new List<(FrameworkElement El, DependencyProperty Prop)>();
        BuildStyle(gs.VisualizerStyle, host, targets, colorTargets);
        foreach (var (el, prop) in colorTargets)
            el.SetResourceReference(prop, gs.VisualizerColorMode == VisualizerColorMode.Neutral ? "TextPrimaryBrush" : "AccentBrush");
        foreach (var t in targets)
            t.Target.SetValue(t.Property, t.ActiveIdle);
        return host;
    }

    static void BuildStyle(MusicVisualizerStyle style, Grid host, List<AnimTarget> targets, List<(FrameworkElement El, DependencyProperty Prop)> colorTargets)
    {
        switch (style)
        {
            case MusicVisualizerStyle.ClassicBars:
            {
                var specs = new (double Idle, double Active, double Min, double Max, int Ms)[]
                {
                    (0.32, 0.58, 0.24, 0.92, 340),
                    (0.55, 0.92, 0.30, 1.00, 440),
                    (0.42, 0.72, 0.22, 0.88, 290),
                    (0.28, 0.48, 0.20, 0.80, 390),
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Height = 14, VerticalAlignment = VerticalAlignment.Center };
                for (int i = 0; i < specs.Length; i++)
                {
                    var s = specs[i];
                    var tf = new ScaleTransform(1, s.Idle);
                    var bar = new Border
                    {
                        Width = 2.5, Height = 13, CornerRadius = new CornerRadius(1.25),
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                        RenderTransformOrigin = new Point(0.5, 1.0),
                        RenderTransform = tf
                    };
                    sp.Children.Add(bar);
                    colorTargets.Add((bar, Border.BackgroundProperty));
                    targets.Add(new AnimTarget { Target = tf, Property = ScaleTransform.ScaleYProperty, Idle = s.Idle, ActiveIdle = s.Active, Min = s.Min, Max = s.Max, DurationMs = s.Ms });
                }
                host.Children.Add(sp);
                break;
            }

            case MusicVisualizerStyle.MirrorWave:
            {
                var specs = new (double Idle, double Active, double Min, double Max, int Ms, int Delay)[]
                {
                    (0.30, 0.42, 0.22, 0.68, 360, 120),
                    (0.48, 0.74, 0.30, 0.88, 340, 60),
                    (0.65, 1.00, 0.38, 1.00, 320, 0),
                    (0.48, 0.74, 0.30, 0.88, 340, 60),
                    (0.30, 0.42, 0.22, 0.68, 360, 120),
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Height = 14, VerticalAlignment = VerticalAlignment.Center };
                for (int i = 0; i < specs.Length; i++)
                {
                    var s = specs[i];
                    var tf = new ScaleTransform(1, s.Idle);
                    var bar = new Border
                    {
                        Width = 2, Height = 14, CornerRadius = new CornerRadius(1),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                        RenderTransformOrigin = new Point(0.5, 0.5),
                        RenderTransform = tf
                    };
                    sp.Children.Add(bar);
                    colorTargets.Add((bar, Border.BackgroundProperty));
                    targets.Add(new AnimTarget { Target = tf, Property = ScaleTransform.ScaleYProperty, Idle = s.Idle, ActiveIdle = s.Active, Min = s.Min, Max = s.Max, DurationMs = s.Ms, BeginDelayMs = s.Delay });
                }
                host.Children.Add(sp);
                break;
            }

            case MusicVisualizerStyle.PulseRing:
            {
                var container = new Grid { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
                var ringTf = new ScaleTransform(0.75, 0.75);
                var ring = new Ellipse
                {
                    Width = 14, Height = 14, StrokeThickness = 1.5,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = ringTf,
                    Opacity = 0.55
                };
                var core = new Ellipse { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                container.Children.Add(ring);
                container.Children.Add(core);
                host.Children.Add(container);
                colorTargets.Add((ring, Shape.StrokeProperty));
                colorTargets.Add((core, Shape.FillProperty));
                targets.Add(new AnimTarget { Target = ringTf, Property = ScaleTransform.ScaleXProperty, Idle = 0.75, ActiveIdle = 0.92, Min = 0.68, Max = 1.08, DurationMs = 650 });
                targets.Add(new AnimTarget { Target = ringTf, Property = ScaleTransform.ScaleYProperty, Idle = 0.75, ActiveIdle = 0.92, Min = 0.68, Max = 1.08, DurationMs = 650 });
                targets.Add(new AnimTarget { Target = ring, Property = UIElement.OpacityProperty, Idle = 0.4, ActiveIdle = 0.65, Min = 0.25, Max = 0.85, DurationMs = 650 });
                break;
            }

            case MusicVisualizerStyle.EqualizerDots:
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Height = 14, VerticalAlignment = VerticalAlignment.Center };
                var colSpeeds = new[] { (310, 0), (420, 80), (280, 40), (370, 120) };
                for (int c = 0; c < colSpeeds.Length; c++)
                {
                    var col = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(c == 0 ? 0 : 2, 0, 0, 0) };
                    for (int r = 0; r < 3; r++)
                    {
                        var dot = new Ellipse { Width = 2.8, Height = 2.8, Margin = new Thickness(0, r == 0 ? 0 : 1.8, 0, 0), Opacity = r == 2 ? 0.95 : 0.35 };
                        col.Children.Add(dot);
                        colorTargets.Add((dot, Shape.FillProperty));
                        if (r < 2)
                        {
                            targets.Add(new AnimTarget
                            {
                                Target = dot, Property = UIElement.OpacityProperty,
                                Idle = r == 1 ? 0.45 : 0.15, ActiveIdle = r == 1 ? 0.85 : 0.55,
                                Min = 0.15, Max = 0.95,
                                DurationMs = colSpeeds[c].Item1 + r * 70, BeginDelayMs = colSpeeds[c].Item2
                            });
                        }
                    }
                    sp.Children.Add(col);
                }
                host.Children.Add(sp);
                break;
            }

            case MusicVisualizerStyle.SpectrumLine:
            {
                var heights = new[] { 0.35, 0.65, 0.45, 0.95, 0.55, 0.78, 0.38 };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Height = 14, VerticalAlignment = VerticalAlignment.Center };
                for (int i = 0; i < heights.Length; i++)
                {
                    var h = heights[i];
                    var tf = new ScaleTransform(1, h);
                    var seg = new Border
                    {
                        Width = 1.5, Height = 12, CornerRadius = new CornerRadius(0.75),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(i == 0 ? 0 : 1.5, 0, 0, 0),
                        RenderTransformOrigin = new Point(0.5, 0.5),
                        RenderTransform = tf
                    };
                    sp.Children.Add(seg);
                    colorTargets.Add((seg, Border.BackgroundProperty));
                    targets.Add(new AnimTarget
                    {
                        Target = tf, Property = ScaleTransform.ScaleYProperty,
                        Idle = h * 0.6, ActiveIdle = h,
                        Min = 0.20, Max = Math.Min(1.0, h + 0.15),
                        DurationMs = 260 + (i % 3) * 85, BeginDelayMs = (i % 4) * 55
                    });
                }
                host.Children.Add(sp);
                break;
            }
        }
    }
}
