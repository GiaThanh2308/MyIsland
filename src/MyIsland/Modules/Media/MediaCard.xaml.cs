using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

public partial class MediaCard : UserControl, ICardHeaderAction
{
    readonly MediaState _m;
    readonly IShell _shell;
    AppVolumeButton? _headerVolBtn;

    public MediaCard(MediaState m, IShell shell)
    {
        _m = m;
        _shell = shell;
        DataContext = m;
        InitializeComponent();
        MediaViews.WirePicker(Picker, m);
        MediaViews.WireStates(m, Live, Empty, () => MediaViews.Nothing(true), () => MediaViews.Unavailable(true));
        Seek.SeekRequested += f => m.Seek(f);
        UiKit.Localize(this, () =>
        {
            PrevBtn.ToolTip = Loc.T("media.prev");
            NextBtn.ToolTip = Loc.T("media.next");
            PlayBtn.ToolTip = Loc.T(m.IsPlaying ? "media.pause" : "media.play");
        });
        m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MediaState.IsPlaying))
                PlayBtn.ToolTip = Loc.T(m.IsPlaying ? "media.pause" : "media.play");
            else if (e.PropertyName == nameof(MediaState.HasSession) && _headerVolBtn is not null)
                _headerVolBtn.Visibility = m.HasSession ? Visibility.Visible : Visibility.Collapsed;
        };
        SizeChanged += (_, _) =>
        {
            var small = ActualWidth < 300;
            Art.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumn(Track, small ? 0 : 1);
            Grid.SetColumnSpan(Track, small ? 3 : 1);
            Track.Margin = small ? new Thickness(0) : new Thickness(12, 0, 12, 0);
            Grid.SetRow(Controls, small ? 1 : 0);
            Grid.SetColumn(Controls, small ? 0 : 2);
            Grid.SetColumnSpan(Controls, small ? 3 : 1);
            Controls.HorizontalAlignment = small ? HorizontalAlignment.Center : HorizontalAlignment.Right;
            if (small) Timeline.Visibility = Visibility.Collapsed;
            else Timeline.SetBinding(VisibilityProperty, new Binding(nameof(MediaState.HasTimeline)) { Converter = (IValueConverter)FindResource("BoolToVis") });
            // The full source picker and seek bar remain available in the Media tab.
            PickerHost.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
        };
    }

    public FrameworkElement? CreateHeaderAction()
    {
        if (_headerVolBtn is not null) return _headerVolBtn;
        _headerVolBtn = new AppVolumeButton
        {
            DataContext = _m,
            Shell = _shell,
            ButtonHeight = 22,
            ButtonPadding = new Thickness(7, 0, 7, 0),
            ChipRadius = new CornerRadius(7),
            GlyphSize = 11.5,
            LabelFontSize = 11,
            Visibility = _m.HasSession ? Visibility.Visible : Visibility.Collapsed,
        };
        return _headerVolBtn;
    }
}
