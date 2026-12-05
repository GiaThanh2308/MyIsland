using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MyIsland.Core;
using static MyIsland.Shell.EditModeController;

namespace MyIsland.Shell;

/// <summary>
/// Edit mode for the vertical tab menu: tabs jiggle like the cards and are dragged vertically to reorder (ShellController.MoveTab saves it).
/// A press without a drag still opens the tab. Transforms are removed as soon as edit mode ends.
/// </summary>
internal sealed class TabReorderController
{
    const double Lift = 1.03, Threshold = 4, Angle = 1.2;
    const int ReorderCooldownMs = 140;

    sealed class Fx
    {
        public readonly ScaleTransform Scale = new(1, 1);
        public readonly RotateTransform Rot = new();
        public readonly TranslateTransform Move = new();
        public int Gen;
    }

    readonly ShellController _shell;
    readonly NotchWindow _w;
    readonly Dictionary<RadioButton, Fx> _fx = new();
    bool _editing;

    RadioButton? _press;
    double _pressY, _grab;
    bool _dragging;
    long _lastReorder;
    IDisposable? _hold;

    internal TabReorderController(ShellController shell, NotchWindow window)
    {
        _shell = shell;
        _w = window;
        shell.EditModeChanged += () => { if (shell.IsEditMode) Start(); else Stop(); };
    }

    Panel Strip => _w.TabStrip;

    void Start()
    {
        if (_editing) return;
        _editing = true;
        foreach (var rb in Strip.Children.OfType<RadioButton>())
        {
            var f = new Fx();
            var g = new TransformGroup();
            g.Children.Add(f.Scale);
            g.Children.Add(f.Rot);
            g.Children.Add(f.Move);
            rb.RenderTransformOrigin = new Point(0.5, 0.5);
            rb.RenderTransform = g;
            _fx[rb] = f;
            Jiggle(f.Rot, Id(rb), Angle);
        }
        Strip.PreviewMouseLeftButtonDown += OnDown;
        Strip.PreviewMouseMove += OnMove;
        Strip.PreviewMouseLeftButtonUp += OnUp;
        Strip.LostMouseCapture += OnLostCapture;
    }

    void Stop()
    {
        if (!_editing) return;
        _editing = false;
        Strip.PreviewMouseLeftButtonDown -= OnDown;
        Strip.PreviewMouseMove -= OnMove;
        Strip.PreviewMouseLeftButtonUp -= OnUp;
        Strip.LostMouseCapture -= OnLostCapture;
        if (Strip.IsMouseCaptured) Strip.ReleaseMouseCapture();
        EndDrag(false);
        foreach (var (rb, f) in _fx)
        {
            f.Gen++;
            Snap(f.Rot, RotateTransform.AngleProperty);
            Snap(f.Scale, ScaleTransform.ScaleXProperty);
            Snap(f.Scale, ScaleTransform.ScaleYProperty);
            Snap(f.Move, TranslateTransform.YProperty);
            rb.ClearValue(UIElement.RenderTransformProperty);
            rb.ClearValue(UIElement.RenderTransformOriginProperty);
            rb.ClearValue(Panel.ZIndexProperty);
        }
        _fx.Clear();
    }

    static string Id(RadioButton rb) => (string)rb.Tag;

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        var rb = Ancestor<RadioButton>(e.OriginalSource as DependencyObject);
        if (rb == null || !_fx.ContainsKey(rb) || _press != null) return;
        e.Handled = true; // a click opens the tab on release, unless it turned into a drag
        _press = rb;
        _pressY = e.GetPosition(Strip).Y;
        Strip.CaptureMouse();
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (_press == null) return;
        if (!_dragging)
        {
            if (Math.Abs(e.GetPosition(Strip).Y - _pressY) < Threshold) return;
            BeginDrag();
        }
        Update();
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_press == null) return;
        e.Handled = true;
        var click = _dragging ? null : Id(_press);
        Strip.ReleaseMouseCapture(); // raises LostMouseCapture, which settles the tab
        if (click != null) _shell.SelectTab(click);
    }

    void OnLostCapture(object sender, MouseEventArgs e) => EndDrag(true);

    void BeginDrag()
    {
        var rb = _press!;
        var f = _fx[rb];
        _dragging = true;
        _hold = _shell.HoldOpen();
        f.Gen++;
        Snap(f.Move, TranslateTransform.YProperty);
        _grab = _pressY - (VisualTreeHelper.GetOffset(rb).Y + f.Move.Y);
        Panel.SetZIndex(rb, 10);
        Tween(f.Rot, RotateTransform.AngleProperty, f.Rot.Angle, 0, 120);
        Tween(f.Scale, ScaleTransform.ScaleXProperty, f.Scale.ScaleX, Lift, 140);
        Tween(f.Scale, ScaleTransform.ScaleYProperty, f.Scale.ScaleY, Lift, 140);
    }

    /// <summary>Keeps the dragged tab under the pointer (inside the vertical list) and reorders when its center enters another tab's slot.</summary>
    void Update()
    {
        var rb = _press!;
        var y = Place(rb);
        if (Environment.TickCount64 - _lastReorder < ReorderCooldownMs) return;
        var center = y + rb.ActualHeight / 2;
        foreach (var o in Strip.Children.OfType<RadioButton>())
        {
            var oy = VisualTreeHelper.GetOffset(o).Y;
            if (o == rb || o.Visibility != Visibility.Visible || center < oy || center > oy + o.ActualHeight) continue;
            Reorder(rb, o);
            Place(rb);
            return;
        }
    }

    /// <summary>Moves the tab vertically to the pointer and returns its top edge in strip coordinates.</summary>
    double Place(RadioButton rb)
    {
        var y = Math.Clamp(Mouse.GetPosition(Strip).Y - _grab, 0, Math.Max(0, Strip.ActualHeight - rb.ActualHeight));
        _fx[rb].Move.Y = y - VisualTreeHelper.GetOffset(rb).Y;
        return y;
    }

    void Reorder(RadioButton dragged, RadioButton target)
    {
        var before = _fx.Keys.ToDictionary(x => x, x => VisualTreeHelper.GetOffset(x).Y);
        _shell.MoveTab(Id(dragged), Id(target));
        Strip.UpdateLayout();
        _lastReorder = Environment.TickCount64;
        foreach (var (o, f) in _fx)
        {
            if (o == dragged) continue;
            var d = before[o] - VisualTreeHelper.GetOffset(o).Y;
            if (d != 0) Tween(f.Move, TranslateTransform.YProperty, f.Move.Y + d, 0, 220);
        }
    }

    void EndDrag(bool settle)
    {
        _hold?.Dispose();
        _hold = null;
        var rb = _press;
        var was = _dragging;
        _press = null;
        _dragging = false;
        if (!settle || !was || rb == null || !_fx.TryGetValue(rb, out var f)) return;

        var gen = ++f.Gen;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        Tween(f.Scale, ScaleTransform.ScaleXProperty, f.Scale.ScaleX, 1, 240, ease);
        Tween(f.Scale, ScaleTransform.ScaleYProperty, f.Scale.ScaleY, 1, 240, ease);
        Tween(f.Move, TranslateTransform.YProperty, f.Move.Y, 0, 240, ease, () =>
        {
            if (f.Gen != gen) return;
            rb.ClearValue(Panel.ZIndexProperty);
            if (_editing) Jiggle(f.Rot, Id(rb), Angle);
        });
    }
}
