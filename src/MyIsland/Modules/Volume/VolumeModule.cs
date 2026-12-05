using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Volume;

internal sealed partial class VolumeState : ObservableObject
{
    /// <summary>False without a playback device (render "unavailable").</summary>
    [ObservableProperty] bool _isAvailable = true;
    /// <summary>0..100.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Text))] double _level;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Text))] bool _muted;
    [ObservableProperty] string _deviceName = "";

    public string Text => Muted ? Loc.T("volume.muted") : $"{Level:0}%";
    public void RefreshText() => OnPropertyChanged(nameof(Text));
}

/// <summary>
/// System volume card: slider, mute, quick presets, device name, mouse wheel. Event driven: the device reports changes made elsewhere, and the default device is
/// re-read each time the panel opens (it may have changed). No timer.
/// </summary>
public sealed class VolumeModule : INotchModule, ICadenceAware
{
    const string Speaker = "", SpeakerMuted = "";
    static readonly int[] QuickLevels = [25, 50, 100];

    readonly VolumeState _st = new();
    readonly VolumeCom _com = new();
    ModuleContext _ctx = null!;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        ctx.Cards.Register(new CardDescriptor("volume", "Volume", 25, Card));
        if (ctx.Settings.ReadOnly)
        {
            _st.Level = 62;
            _st.DeviceName = Loc.T("volume.demo_device");
            return; // snapshot run: demo level, never touch the audio device
        }
        _com.Changed += (level, muted) => ctx.Bus.Run(() => Apply(level, muted));
    }

    public void SetCadence(Cadence cadence)
    {
        if (cadence != Cadence.Fast || _ctx.Settings.ReadOnly) return;
        Task.Run(() =>
        {
            var v = _com.Open();
            _ctx.Bus.Run(() =>
            {
                _st.IsAvailable = v is not null;
                if (v is { } x)
                {
                    _st.DeviceName = x.DeviceName;
                    Apply(x.Level, x.Muted);
                }
            });
        });
    }

    void Apply(float level, bool muted)
    {
        _st.Level = Math.Round(level * 100);
        _st.Muted = muted;
    }

    void SetLevel(double level)
    {
        level = Math.Clamp(Math.Round(level), 0, 100);
        if (level == _st.Level) return;
        _st.Level = level;
        _com.SetLevel((float)(level / 100));
        if (_st.Muted && level > 0) SetMute(false);
    }

    void SetMute(bool mute)
    {
        _st.Muted = mute;
        _com.SetMute(mute);
    }

    FrameworkElement Card()
    {
        var mute = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = 30,
            Height = 30,
            ToolTip = Loc.T("volume.mute_tip"),
            Margin = new Thickness(-4, 0, 6, 0),
        };
        mute.Click += (_, _) => SetMute(!_st.Muted);

        var text = new TextBlock { FontSize = 24, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        UiKit.Bind(text, TextBlock.TextProperty, _st, nameof(VolumeState.Text));

        var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        top.Children.Add(mute);
        top.Children.Add(text);

        var device = new TextBlock
        {
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 2, 0, 0),
        };
        device.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var slider = new Slider { Minimum = 0, Maximum = 100, SmallChange = 2, LargeChange = 10, IsMoveToPointEnabled = true, Margin = new Thickness(0, 10, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(slider, Loc.T("volume.slider_name"));
        slider.ValueChanged += (_, e) => SetLevel(e.NewValue);

        var presets = new UniformGrid { Rows = 1, Columns = QuickLevels.Length, Margin = new Thickness(0, 10, 0, 0) };
        var presetButtons = new List<(int Level, Button Btn)>();
        foreach (var pct in QuickLevels)
        {
            var target = pct;
            var btn = new Button
            {
                Content = $"{target}%",
                FontSize = 11,
                Padding = new Thickness(6, 3, 6, 3),
                Margin = pct == QuickLevels[^1] ? new Thickness(0) : new Thickness(0, 0, 6, 0),
                ToolTip = $"{Loc.T("volume.slider_name")} {target}%",
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(btn, FontNumeralAlignment.Tabular);
            btn.Click += (_, _) => SetLevel(target);
            presets.Children.Add(btn);
            presetButtons.Add((target, btn));
        }

        var live = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        live.Children.Add(top);
        live.Children.Add(device);
        live.Children.Add(slider);
        live.Children.Add(presets);

        var none = Placeholder.Create(Speaker, "", Loc.T("volume.no_device"));

        // Transparent background so the wheel works anywhere on the card body.
        var root = new Grid { Background = System.Windows.Media.Brushes.Transparent };
        root.Children.Add(live);
        root.Children.Add(none);
        root.MouseWheel += (_, e) => { if (_st.IsAvailable) SetLevel(_st.Level + Math.Sign(e.Delta) * 2); e.Handled = true; };

        void Refresh()
        {
            live.Visibility = _st.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
            none.Visibility = _st.IsAvailable ? Visibility.Collapsed : Visibility.Visible;
            mute.Content = _st.Muted || _st.Level == 0 ? SpeakerMuted : Speaker;
            slider.Value = _st.Level;
            slider.Opacity = _st.Muted ? 0.4 : 1;
            var devText = _ctx.Settings.ReadOnly
                ? Loc.T("volume.demo_device")
                : string.IsNullOrWhiteSpace(_st.DeviceName) ? Loc.T("volume.default_device") : _st.DeviceName;
            device.Text = devText;
            device.ToolTip = devText;
            foreach (var (lvl, btn) in presetButtons)
            {
                var active = !_st.Muted && Math.Abs(_st.Level - lvl) < 1;
                btn.SetResourceReference(Control.ForegroundProperty, active ? "AccentBrush" : "TextSecondaryBrush");
            }
        }
        UiKit.Localize(root, () =>
        {
            _st.RefreshText();
            mute.ToolTip = Loc.T("volume.mute_tip");
            System.Windows.Automation.AutomationProperties.SetName(slider, Loc.T("volume.slider_name"));
            foreach (var (lvl, btn) in presetButtons) btn.ToolTip = $"{Loc.T("volume.slider_name")} {lvl}%";
            if (none is Panel p && p.Children.OfType<TextBlock>().LastOrDefault() is { } msg)
                msg.Text = Loc.T("volume.no_device");
            Refresh();
        });
        _st.PropertyChanged += (_, _) => Refresh();
        Refresh();
        return root;
    }
}
