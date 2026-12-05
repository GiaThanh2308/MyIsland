using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Capture;

/// <summary>
/// Pill, Compact Dynamic Island, Glance toast, and Game Bar views for Capture:
/// - Existing Mic/Camera indicator
/// - Recording Live Activity (Compact + HoverExpanded) with priority override
/// - CaptureGlance 5-second completion card (supersedes Lyrics temporarily)
/// </summary>
internal static class CaptureSegments
{
    const string Mic = "", Cam = "";

    /// <summary>Existing Mic and Camera indicator in PillRight and GameBar.</summary>
    public static FrameworkElement MicCamSegment(CaptureState st)
    {
        var mic = UiKit.BindVisible(UiKit.Glyph(Mic, 12, "WarningBrush"), st, nameof(CaptureState.MicInUse));
        var cam = UiKit.BindVisible(UiKit.Glyph(Cam, 12, "SuccessBrush"), st, nameof(CaptureState.CameraInUse));
        mic.VerticalAlignment = cam.VerticalAlignment = VerticalAlignment.Center;
        cam.Margin = new Thickness(4, 0, 0, 0);
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(mic);
        p.Children.Add(cam);
        UiKit.Bind(p, AutomationProperties.NameProperty, st, nameof(CaptureState.Description));
        UiKit.Bind(p, FrameworkElement.ToolTipProperty, st, nameof(CaptureState.Description));
        return UiKit.BindVisible(p, st, nameof(CaptureState.AnyInUse));
    }

    /// <summary>Compact Dynamic Island left cluster: blinking red REC dot (or yellow when Paused) + elapsed mm:ss.</summary>
    public static FrameworkElement CompactRecordingLeft(CaptureState st)
    {
        var dot = CreateStatusDot(st, size: 8);
        dot.Margin = new Thickness(0, 0, 6, 0);

        var badge = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        UiKit.Bind(badge, TextBlock.TextProperty, st, nameof(CaptureState.LiveBadgeText));

        var time = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(time, TextBlock.TextProperty, st, nameof(CaptureState.LiveElapsedText));

        void SyncBadgeColors()
        {
            badge.SetResourceReference(TextBlock.ForegroundProperty, st.IsPaused || st.IsCountdown ? "WarningBrush" : "DangerBrush");
            time.Visibility = st.IsCountdown || st.IsFinalizing ? Visibility.Collapsed : Visibility.Visible;
        }
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CaptureState.Phase) or nameof(CaptureState.IsPaused) or nameof(CaptureState.IsCountdown) or nameof(CaptureState.IsFinalizing))
                SyncBadgeColors();
        };
        SyncBadgeColors();

        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(dot);
        p.Children.Add(badge);
        p.Children.Add(time);
        UiKit.Bind(p, PillSlot.PriorityProperty, st, nameof(CaptureState.PillPriority));
        return UiKit.BindVisible(p, st, nameof(CaptureState.IsLiveActivityVisible));
    }

    /// <summary>Compact Dynamic Island right cluster: instant Pause/Resume + Stop buttons.</summary>
    public static FrameworkElement CompactRecordingRight(CaptureState st, Action onPauseResume, Action onStop) =>
        CreateRecordingActions(st, onPauseResume, onStop, compact: true);

    /// <summary>HoverExpanded Pill left cluster: pulsing REC dot + badge + mm:ss + mode label.</summary>
    public static FrameworkElement ExpandedRecordingLeft(CaptureState st)
    {
        var dot = CreateStatusDot(st, size: 9);
        dot.Margin = new Thickness(0, 0, 7, 0);

        var badge = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        UiKit.Bind(badge, TextBlock.TextProperty, st, nameof(CaptureState.LiveBadgeText));

        var time = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(time, TextBlock.TextProperty, st, nameof(CaptureState.LiveElapsedText));

        var mode = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        mode.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Bind(mode, TextBlock.TextProperty, st, nameof(CaptureState.LiveModeText));

        void SyncColors()
        {
            badge.SetResourceReference(TextBlock.ForegroundProperty, st.IsPaused || st.IsCountdown ? "WarningBrush" : "DangerBrush");
            time.Visibility = st.IsCountdown || st.IsFinalizing ? Visibility.Collapsed : Visibility.Visible;
        }
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CaptureState.Phase) or nameof(CaptureState.IsPaused) or nameof(CaptureState.IsCountdown) or nameof(CaptureState.IsFinalizing))
                SyncColors();
        };
        SyncColors();

        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        p.Children.Add(dot);
        p.Children.Add(badge);
        p.Children.Add(time);
        p.Children.Add(mode);
        UiKit.Bind(p, PillSlot.PriorityProperty, st, nameof(CaptureState.PillPriority));
        return UiKit.BindVisible(p, st, nameof(CaptureState.IsLiveActivityVisible));
    }

    /// <summary>HoverExpanded Pill right cluster: Pause/Resume + Stop buttons.</summary>
    public static FrameworkElement ExpandedRecordingRight(CaptureState st, Action onPauseResume, Action onStop) =>
        CreateRecordingActions(st, onPauseResume, onStop, compact: false);

    static FrameworkElement CreateRecordingActions(CaptureState st, Action onPauseResume, Action onStop, bool compact)
    {
        double btnSize = compact ? 24 : 26;
        var pauseBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = btnSize,
            Height = btnSize,
            Margin = new Thickness(0, 0, 4, 0),
        };
        UiKit.Bind(pauseBtn, ContentControl.ContentProperty, st, nameof(CaptureState.PauseResumeGlyph));
        UiKit.Bind(pauseBtn, FrameworkElement.ToolTipProperty, st, nameof(CaptureState.PauseResumeToolTip));
        AutomationProperties.SetName(pauseBtn, Loc.T("glance.capture.pause_resume_acc"));
        pauseBtn.PreviewMouseLeftButtonDown += (_, e) => e.Handled = false;
        pauseBtn.Click += (_, e) => { e.Handled = true; onPauseResume(); };
        UiKit.BindVisible(pauseBtn, st, nameof(CaptureState.CanPauseResume));

        var stopIcon = new Border
        {
            Width = compact ? 9 : 10,
            Height = compact ? 9 : 10,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stopIcon.SetResourceReference(Border.BackgroundProperty, "DangerBrush");

        var stopBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = btnSize,
            Height = btnSize,
            Content = stopIcon,
            ToolTip = Loc.T("glance.capture.stop"),
        };
        AutomationProperties.SetName(stopBtn, Loc.T("glance.capture.stop_acc"));
        stopBtn.Template = BuildStopButtonTemplate();
        stopBtn.Click += (_, e) => { e.Handled = true; onStop(); };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(pauseBtn);
        row.Children.Add(stopBtn);
        UiKit.Localize(row, () =>
        {
            AutomationProperties.SetName(pauseBtn, Loc.T("glance.capture.pause_resume_acc"));
            stopBtn.ToolTip = Loc.T("glance.capture.stop");
            AutomationProperties.SetName(stopBtn, Loc.T("glance.capture.stop_acc"));
        });
        UiKit.Bind(row, PillSlot.PriorityProperty, st, nameof(CaptureState.PillPriority));
        return UiKit.BindVisible(row, st, nameof(CaptureState.IsLiveActivityVisible));
    }

    static ControlTemplate BuildStopButtonTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bd";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetResourceReference(Border.BackgroundProperty, "ControlBrush");

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);

        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = bd };
        var over = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ControlHoverBrush"), "Bd"));
        tpl.Triggers.Add(over);
        return tpl;
    }

    static Ellipse CreateStatusDot(CaptureState st, double size)
    {
        var dot = new Ellipse
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var animating = false;
        void SyncDot()
        {
            dot.SetResourceReference(Shape.FillProperty, st.IsPaused || st.IsCountdown ? "WarningBrush" : "DangerBrush");
            bool wantBlink = st.IsRecording && dot.IsVisible && Motion.Enabled;
            if (wantBlink == animating) return;
            animating = wantBlink;
            if (wantBlink)
            {
                var anim = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(550))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                };
                dot.BeginAnimation(UIElement.OpacityProperty, anim);
            }
            else
            {
                dot.BeginAnimation(UIElement.OpacityProperty, null);
                dot.Opacity = 1.0;
            }
        }

        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CaptureState.IsRecording) or nameof(CaptureState.IsPaused) or nameof(CaptureState.IsCountdown))
                SyncDot();
        };
        dot.IsVisibleChanged += (_, _) => SyncDot();
        Motion.Changed += SyncDot;
        SyncDot();
        return dot;
    }

    /// <summary>
    /// 5-second completion card under the Dynamic Island (GlancePriority.CaptureToast, temporarily supersedes Lyrics).
    /// Shows thumbnail, title/duration/size, and quick buttons: Open File, Open Folder, Copy Path.
    /// </summary>
    public static FrameworkElement Glance(
        CaptureState st,
        Action onOpenFile,
        Action onOpenFolder,
        Action onCopyPath,
        Action onSaveUnsaved,
        Action onDismiss)
    {
        var clip = new RectangleGeometry(new Rect(0, 0, 42, 28), 6, 6);
        clip.Freeze();

        var thumb = new Image
        {
            Width = 42,
            Height = 28,
            Stretch = Stretch.UniformToFill,
            Clip = clip,
        };
        RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.HighQuality);
        UiKit.Bind(thumb, Image.SourceProperty, st, nameof(CaptureState.GlanceThumbnail));

        var thumbFrame = new Border
        {
            Width = 42,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = thumb,
        };
        thumbFrame.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        thumbFrame.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");

        var title = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        UiKit.Bind(title, TextBlock.TextProperty, st, nameof(CaptureState.GlanceTitle));

        var meta = new TextBlock
        {
            FontSize = 11,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        UiKit.Bind(meta, TextBlock.TextProperty, st, nameof(CaptureState.GlanceMeta));

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4) };
        textCol.Children.Add(title);
        textCol.Children.Add(meta);

        var openFileBtn = MakeGlanceButton(Loc.T("glance.open_file"), Loc.T("glance.open_file_tip"), onOpenFile, accent: true);
        var openFolderBtn = MakeGlanceButton(Loc.T("glance.folder"), Loc.T("glance.open_folder_tip"), onOpenFolder);
        var copyPathBtn = MakeGlanceButton(Loc.T("glance.copy_path"), Loc.T("glance.copy_path_tip"), onCopyPath);
        var saveBtn = MakeGlanceButton(Loc.T("glance.save_png"), Loc.T("glance.save_png_tip"), onSaveUnsaved, accent: true);

        UiKit.BindVisible(openFileBtn, st, nameof(CaptureState.GlanceHasFile));
        UiKit.BindVisible(openFolderBtn, st, nameof(CaptureState.GlanceHasFile));
        UiKit.BindVisible(copyPathBtn, st, nameof(CaptureState.GlanceHasFile));

        void SyncSaveBtn() => saveBtn.Visibility = st.HasGlance && !st.GlanceHasFile ? Visibility.Visible : Visibility.Collapsed;
        st.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CaptureState.HasGlance) or nameof(CaptureState.GlanceHasFile))
                SyncSaveBtn();
        };
        SyncSaveBtn();

        var dismissBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = 24,
            Height = 24,
            Content = Glyphs.Close,
            ToolTip = Loc.T("glance.dismiss"),
            Margin = new Thickness(4, 0, 0, 0),
        };
        AutomationProperties.SetName(dismissBtn, Loc.T("glance.dismiss"));
        dismissBtn.Click += (_, e) => { e.Handled = true; onDismiss(); };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(openFileBtn);
        actions.Children.Add(openFolderBtn);
        actions.Children.Add(copyPathBtn);
        actions.Children.Add(saveBtn);
        actions.Children.Add(dismissBtn);

        var row = new Grid { Margin = new Thickness(0, 2, 0, 2), Background = Brushes.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(thumbFrame, 0);
        Grid.SetColumn(textCol, 1);
        Grid.SetColumn(actions, 2);
        row.Children.Add(thumbFrame);
        row.Children.Add(textCol);
        row.Children.Add(actions);

        row.MouseLeftButtonDown += (_, e) => e.Handled = true;
        row.MouseLeftButtonUp += (_, e) => e.Handled = true;

        UiKit.Localize(row, () =>
        {
            openFileBtn.Content = Loc.T("glance.open_file");
            openFileBtn.ToolTip = Loc.T("glance.open_file_tip");
            AutomationProperties.SetName(openFileBtn, Loc.T("glance.open_file_tip"));
            openFolderBtn.Content = Loc.T("glance.folder");
            openFolderBtn.ToolTip = Loc.T("glance.open_folder_tip");
            AutomationProperties.SetName(openFolderBtn, Loc.T("glance.open_folder_tip"));
            copyPathBtn.Content = Loc.T("glance.copy_path");
            copyPathBtn.ToolTip = Loc.T("glance.copy_path_tip");
            AutomationProperties.SetName(copyPathBtn, Loc.T("glance.copy_path_tip"));
            saveBtn.Content = Loc.T("glance.save_png");
            saveBtn.ToolTip = Loc.T("glance.save_png_tip");
            AutomationProperties.SetName(saveBtn, Loc.T("glance.save_png_tip"));
            dismissBtn.ToolTip = Loc.T("glance.dismiss");
            AutomationProperties.SetName(dismissBtn, Loc.T("glance.dismiss"));
        });

        GlanceSlot.SetSuppressHoverOpen(row, true);
        UiKit.Bind(row, GlanceSlot.PriorityProperty, st, nameof(CaptureState.GlancePriority));
        return UiKit.BindVisible(row, st, nameof(CaptureState.HasGlance));
    }

    static Button MakeGlanceButton(string label, string tip, Action onClick, bool accent = false)
    {
        var b = new Button
        {
            Content = label,
            ToolTip = tip,
            FontSize = 11,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (accent) b.Style = (Style)Application.Current.FindResource("AccentButton");
        AutomationProperties.SetName(b, tip);
        b.Click += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }
}
