using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Shell;
using MyIsland.Theme;

namespace MyIsland.Modules.Media;

/// <summary>
/// Per-app volume chip + popup slider/mute/step controls for the currently active media app.
/// Supports direct mouse-wheel adjustment on the button and holds the panel open while the popup is shown.
/// </summary>
public partial class AppVolumeButton : UserControl
{
    public static readonly DependencyProperty ButtonHeightProperty = DependencyProperty.Register(nameof(ButtonHeight), typeof(double), typeof(AppVolumeButton), new PropertyMetadata(26.0));
    public static readonly DependencyProperty ButtonPaddingProperty = DependencyProperty.Register(nameof(ButtonPadding), typeof(Thickness), typeof(AppVolumeButton), new PropertyMetadata(new Thickness(9, 0, 9, 0)));
    public static readonly DependencyProperty ChipRadiusProperty = DependencyProperty.Register(nameof(ChipRadius), typeof(CornerRadius), typeof(AppVolumeButton), new PropertyMetadata(new CornerRadius(8)));
    public static readonly DependencyProperty GlyphSizeProperty = DependencyProperty.Register(nameof(GlyphSize), typeof(double), typeof(AppVolumeButton), new PropertyMetadata(12.0));
    public static readonly DependencyProperty LabelFontSizeProperty = DependencyProperty.Register(nameof(LabelFontSize), typeof(double), typeof(AppVolumeButton), new PropertyMetadata(11.5));

    public double ButtonHeight { get => (double)GetValue(ButtonHeightProperty); set => SetValue(ButtonHeightProperty, value); }
    public Thickness ButtonPadding { get => (Thickness)GetValue(ButtonPaddingProperty); set => SetValue(ButtonPaddingProperty, value); }
    public CornerRadius ChipRadius { get => (CornerRadius)GetValue(ChipRadiusProperty); set => SetValue(ChipRadiusProperty, value); }
    public double GlyphSize { get => (double)GetValue(GlyphSizeProperty); set => SetValue(GlyphSizeProperty, value); }
    public double LabelFontSize { get => (double)GetValue(LabelFontSizeProperty); set => SetValue(LabelFontSizeProperty, value); }

    public IShell? Shell { get; set; }

    MediaState? _m;
    IDisposable? _hold;
    bool _syncing;

    public AppVolumeButton()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) =>
        {
            if (VolPopup.IsOpen) VolPopup.IsOpen = false;
            _hold?.Dispose();
            _hold = null;
        };
        UiKit.Localize(this, () =>
        {
            _m?.RefreshAppVolumeText();
            ApplyText();
        });
    }

    void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_m is not null) _m.PropertyChanged -= OnMediaPropertyChanged;
        _m = e.NewValue as MediaState;
        if (_m is not null) _m.PropertyChanged += OnMediaPropertyChanged;
        SyncSlider();
        ApplyText();
    }

    void OnMediaPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaState.AppVolumeLevel) or nameof(MediaState.IsAppMuted) or nameof(MediaState.HasAppVolume))
            SyncSlider();
        if (e.PropertyName is nameof(MediaState.AppName) or nameof(MediaState.HasAppVolume) or nameof(MediaState.AppVolumeLevel) or nameof(MediaState.IsAppMuted))
            ApplyText();
    }

    void SyncSlider()
    {
        if (_m is null) return;
        _syncing = true;
        try
        {
            VolSlider.Value = _m.AppVolumeLevel;
            VolSlider.Opacity = _m.IsAppMuted ? 0.45 : 1;
        }
        finally { _syncing = false; }
    }

    void ApplyText()
    {
        var app = string.IsNullOrWhiteSpace(_m?.AppName) ? Loc.T("media.app_vol_title") : _m.AppName;
        var chipTip = _m is { HasAppVolume: true }
            ? $"{Loc.F("media.app_vol_tip", app)} · {_m.AppVolumeText}"
            : Loc.T("media.app_vol_unavailable");
        TriggerBtn.ToolTip = chipTip;
        AutomationProperties.SetName(TriggerBtn, Loc.T("media.app_vol_name"));
        MuteBtn.ToolTip = Loc.F("media.app_vol_mute_tip", app);
        DecBtn.ToolTip = Loc.F("media.app_vol_dec_tip", app);
        IncBtn.ToolTip = Loc.F("media.app_vol_inc_tip", app);
        AutomationProperties.SetName(VolSlider, Loc.F("media.app_vol_slider_name", app));
        UnavailableHint.Text = Loc.T("media.app_vol_unavailable");
    }

    void OnSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || _m is null || !_m.HasAppVolume) return;
        _m.SetAppVolume(e.NewValue);
    }

    void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_m is null || !_m.HasAppVolume) return;
        _m.StepAppVolume(Math.Sign(e.Delta) * 4);
        e.Handled = true;
    }

    void OnPopupOpened(object? sender, EventArgs e)
    {
        _hold ??= Shell?.HoldOpen();
        SyncSlider();
    }

    void OnPopupClosed(object? sender, EventArgs e)
    {
        _hold?.Dispose();
        _hold = null;
    }
}
