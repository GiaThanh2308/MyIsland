using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MyIsland.Core;
using MyIsland.Shell;

namespace MyIsland.Modules.Media;

public partial class MediaTab : UserControl
{
    readonly MediaState _m;
    long _manualScrollUntilMs;
    double _scrollStart, _scrollTarget;
    long _scrollStartTick;
    bool _scrolling;

    public MediaTab(MediaState m, IShell shell)
    {
        _m = m;
        DataContext = m;
        InitializeComponent();
        MediaViews.WirePicker(Picker, m);
        MediaViews.WireStates(m, Live, Empty, MediaViews.Nothing(false), MediaViews.Unavailable(false));
        Seek.SeekRequested += f => m.Seek(f);

        m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MediaState.CurrentLyricIndex) or nameof(MediaState.IsFullLyricsOpen))
                ScrollToActive(animate: e.PropertyName == nameof(MediaState.CurrentLyricIndex));
        };
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) ScrollToActive(animate: false);
            else StopSmoothScroll();
        };
    }

    void OnLyricsWheel(object sender, MouseWheelEventArgs e)
    {
        _manualScrollUntilMs = Environment.TickCount64 + 4000;
        StopSmoothScroll();
    }

    void OnLyricLineClick(object sender, MouseButtonEventArgs e)
    {
        if (!_m.HasSyncedLyrics || !_m.CanSeek) return;
        if ((sender as FrameworkElement)?.DataContext is LyricLineItem item)
            _m.SeekTo(item.Time);
    }

    void ScrollToActive(bool animate)
    {
        if (!_m.IsFullLyricsOpen || !_m.HasSyncedLyrics || !IsVisible) return;
        if (animate && Environment.TickCount64 < _manualScrollUntilMs) return;

        var active = _m.LyricsLines.FirstOrDefault(l => l.IsActive);
        if (active is null) return;

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (!_m.IsFullLyricsOpen || !IsVisible) return;
            var container = LyricsList.ItemContainerGenerator.ContainerFromItem(active) as FrameworkElement;
            if (container is null) return;

            var pt = container.TranslatePoint(new Point(0, container.ActualHeight / 2), LyricsScroll);
            var target = Math.Clamp(LyricsScroll.VerticalOffset + pt.Y - LyricsScroll.ViewportHeight * 0.38, 0, LyricsScroll.ScrollableHeight);
            if (!animate || !Motion.Enabled || Math.Abs(target - LyricsScroll.VerticalOffset) < 1)
            {
                StopSmoothScroll();
                LyricsScroll.ScrollToVerticalOffset(target);
                return;
            }
            _scrollStart = LyricsScroll.VerticalOffset;
            _scrollTarget = target;
            _scrollStartTick = Environment.TickCount64;
            if (!_scrolling)
            {
                _scrolling = true;
                CompositionTarget.Rendering += OnScrollFrame;
            }
        });
    }

    void OnScrollFrame(object? sender, EventArgs e)
    {
        const double durMs = 220;
        var p = Math.Clamp((Environment.TickCount64 - _scrollStartTick) / durMs, 0, 1);
        var q = 1 - p;
        var eased = 1 - q * q * q;
        LyricsScroll.ScrollToVerticalOffset(_scrollStart + (_scrollTarget - _scrollStart) * eased);
        if (p >= 1) StopSmoothScroll();
    }

    void StopSmoothScroll()
    {
        if (!_scrolling) return;
        _scrolling = false;
        CompositionTarget.Rendering -= OnScrollFrame;
    }
}
