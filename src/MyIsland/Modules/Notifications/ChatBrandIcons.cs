using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using MyIsland.Theme;
using Path = System.Windows.Shapes.Path;

namespace MyIsland.Modules.Notifications;

/// <summary>
/// Crisp DPI-independent WPF vector logos for chat apps and an Avatar + Badge renderer
/// (circular clipped sender avatar with 14x14 brand badge, or direct rounded brand logo).
/// </summary>
public static class ChatBrandIcons
{
    static readonly Brush MessengerBg = CreateMessengerBrush();
    static readonly Brush ZaloBg = FrozenColor(0x00, 0x68, 0xFF);
    static readonly Brush DiscordBg = FrozenColor(0x58, 0x65, 0xF2);
    static readonly Brush TelegramBg = FrozenColor(0x26, 0xA5, 0xE4);
    static readonly Brush WhatsAppBg = FrozenColor(0x25, 0xD3, 0x66);
    static readonly Brush ChromeBg = FrozenColor(0x3B, 0x82, 0xF6);

    static readonly Geometry MessengerBubbleAndBolt = ParseFrozen(
        "F0 M 12,2.5 C 6.48,2.5 2,6.53 2,11.5 C 2,14.34 3.46,16.87 5.75,18.52 L 5.4,21.6 L 8.38,19.95 C 9.51,20.31 10.73,20.5 12,20.5 C 17.52,20.5 22,16.47 22,11.5 C 22,6.53 17.52,2.5 12,2.5 Z " +
        "M 6.4,14.3 L 10.6,8.2 L 13.3,11.0 L 17.6,8.2 L 13.4,14.3 L 10.7,11.5 Z");

    static readonly Geometry ZaloBubble = ParseFrozen(
        "M 12,2.8 C 6.55,2.8 2.2,6.55 2.2,11.3 C 2.2,14.1 3.75,16.6 6.2,18.2 L 5.5,21.2 L 8.75,19.55 C 9.78,19.85 10.88,20.0 12,20.0 C 17.45,20.0 21.8,16.15 21.8,11.3 C 21.8,6.55 17.45,2.8 12,2.8 Z");

    static readonly Geometry ZaloZMark = ParseFrozen("M 8.2,8.0 H 15.8 L 8.2,14.8 H 15.8");

    static readonly Geometry DiscordClyde = CreateDiscordGeometry();

    static readonly Geometry TelegramPlane = ParseFrozen(
        "M 19.6,5.4 L 4.3,11.3 C 3.6,11.6 3.6,12.5 4.3,12.8 L 8.2,14.1 L 16.7,8.7 L 10.2,14.8 L 10.0,18.5 C 10.4,18.5 10.6,18.3 10.9,18.0 L 13.1,15.9 L 17.0,18.8 C 17.7,19.2 18.2,19.0 18.4,18.1 L 20.6,6.5 C 20.8,5.6 20.3,5.1 19.6,5.4 Z");

    static readonly Geometry WhatsAppMark = ParseFrozen(
        "F0 M 12,3.2 C 7.1,3.2 3.2,7.1 3.2,12 C 3.2,13.7 3.7,15.3 4.5,16.7 L 3.3,20.8 L 7.5,19.7 C 8.8,20.4 10.4,20.8 12,20.8 C 16.9,20.8 20.8,16.9 20.8,12 C 20.8,7.1 16.9,3.2 12,3.2 Z " +
        "M 15.8,14.7 C 15.6,15.2 14.8,15.6 14.3,15.7 C 13.8,15.8 13.2,15.8 11.4,15.1 C 9.3,14.2 8.0,12.0 7.9,11.9 C 7.8,11.7 7.1,10.8 7.1,9.8 C 7.1,8.8 7.6,8.3 7.8,8.1 C 8.0,7.9 8.2,7.8 8.4,7.8 L 8.8,7.8 C 9.0,7.8 9.2,7.8 9.4,8.2 C 9.6,8.7 10.1,9.7 10.1,9.8 C 10.2,10.0 10.2,10.1 10.1,10.3 C 10.0,10.4 9.9,10.6 9.8,10.7 C 9.6,10.9 9.5,11.0 9.4,11.1 C 9.2,11.3 9.1,11.4 9.3,11.7 C 9.5,12.0 10.0,12.8 10.8,13.5 C 11.8,14.4 12.6,14.6 12.9,14.8 C 13.2,14.9 13.4,14.9 13.6,14.7 C 13.8,14.5 14.3,13.9 14.5,13.6 C 14.7,13.3 14.9,13.4 15.2,13.5 C 15.5,13.6 16.4,14.1 16.6,14.2 C 16.8,14.3 16.9,14.4 16.9,14.5 C 16.9,14.6 16.0,14.6 15.8,14.7 Z");

    static readonly Geometry ChromeMark = ParseFrozen(
        "F0 M 12,3.5 A 8.5,8.5 0 1 1 11.99,3.5 Z M 12,8.4 A 3.6,3.6 0 1 0 12.01,8.4 Z");

    public static bool HasVectorLogo(NotificationBrand brand) => brand != NotificationBrand.System;

    public static FrameworkElement CreateBrandLogo(NotificationBrand brand, double size, double cornerRadius = 10, bool isBadge = false)
    {
        var bg = brand switch
        {
            NotificationBrand.Messenger => MessengerBg,
            NotificationBrand.Zalo => ZaloBg,
            NotificationBrand.Discord => DiscordBg,
            NotificationBrand.Telegram => TelegramBg,
            NotificationBrand.WhatsApp => WhatsAppBg,
            NotificationBrand.Chrome => ChromeBg,
            _ => MessengerBg,
        };

        var radius = isBadge ? size / 2.0 : cornerRadius;
        var container = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(radius),
            Background = bg,
            SnapsToDevicePixels = true,
        };

        var pad = isBadge ? Math.Max(1.8, size * 0.14) : Math.Max(2.0, size * 0.16);
        var boxSize = Math.Max(4, size - pad * 2);

        if (brand == NotificationBrand.Zalo)
        {
            var grid = new Grid { Width = boxSize, Height = boxSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = new Canvas
                {
                    Width = 24,
                    Height = 24,
                    Children =
                    {
                        new Path { Data = ZaloBubble, Fill = Brushes.White },
                    },
                },
            });

            if (isBadge || size < 24)
            {
                grid.Children.Add(new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    Child = new Canvas
                    {
                        Width = 24,
                        Height = 24,
                        Children =
                        {
                            new Path
                            {
                                Data = ZaloZMark,
                                Stroke = ZaloBg,
                                StrokeThickness = 2.4,
                                StrokeStartLineCap = PenLineCap.Round,
                                StrokeEndLineCap = PenLineCap.Round,
                                StrokeLineJoin = PenLineJoin.Round,
                            },
                        },
                    },
                });
            }
            else
            {
                grid.Children.Add(new TextBlock
                {
                    Text = "Zalo",
                    FontFamily = new FontFamily("Segoe UI"),
                    FontWeight = FontWeights.Bold,
                    FontSize = Math.Round(size * 0.255, 1),
                    Foreground = ZaloBg,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, Math.Round(size * 0.04, 1)),
                });
            }

            container.Child = grid;
            return container;
        }

        var geom = brand switch
        {
            NotificationBrand.Messenger => MessengerBubbleAndBolt,
            NotificationBrand.Discord => DiscordClyde,
            NotificationBrand.Telegram => TelegramPlane,
            NotificationBrand.WhatsApp => WhatsAppMark,
            NotificationBrand.Chrome => ChromeMark,
            _ => MessengerBubbleAndBolt,
        };

        container.Child = new Viewbox
        {
            Width = boxSize,
            Height = boxSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Canvas
            {
                Width = 24,
                Height = 24,
                Children = { new Path { Data = geom, Fill = Brushes.White } },
            },
        };
        return container;
    }

    static Brush CreateMessengerBrush()
    {
        var b = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x00, 0x84, 0xFF), 0.0),
                new GradientStop(Color.FromRgb(0x00, 0x6A, 0xFF), 1.0),
            },
        };
        b.Freeze();
        return b;
    }

    static Brush FrozenColor(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    static Geometry ParseFrozen(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    static Geometry CreateDiscordGeometry()
    {
        var outer = Geometry.Parse(
            "M 19.27,5.33 C 17.94,4.71 16.50,4.26 15.00,4.00 C 14.82,4.33 14.60,4.77 14.46,5.12 C 12.87,4.88 11.29,4.88 9.73,5.12 C 9.58,4.77 9.36,4.33 9.17,4.00 C 7.67,4.26 6.23,4.71 4.90,5.33 " +
            "C 2.20,9.38 1.47,13.33 1.83,17.23 C 3.61,18.55 5.34,19.35 7.04,19.87 C 7.46,19.30 7.83,18.69 8.15,18.05 C 7.54,17.82 6.95,17.53 6.40,17.20 C 6.55,17.09 6.69,16.98 6.83,16.86 " +
            "C 10.20,18.42 13.86,18.42 17.19,16.86 C 17.33,16.98 17.47,17.09 17.62,17.20 C 17.07,17.53 16.48,17.82 15.87,18.05 C 16.19,18.69 16.56,19.30 16.98,19.87 " +
            "C 18.68,19.35 20.41,18.55 22.19,17.23 C 22.62,12.71 21.45,8.79 19.27,5.33 Z");
        var leftEye = new EllipseGeometry(new Point(8.6, 12.6), 1.65, 1.85);
        var rightEye = new EllipseGeometry(new Point(15.4, 12.6), 1.65, 1.85);
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(outer);
        group.Children.Add(leftEye);
        group.Children.Add(rightEye);
        group.Freeze();
        return group;
    }
}

/// <summary>
/// Renders either a circular sender avatar with a 14x14 brand badge (1.5px ring) at bottom-right,
/// a crisp rounded vector brand logo (CornerRadius="10"), a system/file app icon, or a slim system glyph tile.
/// </summary>
public sealed class NotificationAvatarView : Grid
{
    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(
        nameof(Note), typeof(Note), typeof(NotificationAvatarView),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty AvatarSizeProperty = DependencyProperty.Register(
        nameof(AvatarSize), typeof(double), typeof(NotificationAvatarView),
        new PropertyMetadata(36.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty TileCornerRadiusProperty = DependencyProperty.Register(
        nameof(TileCornerRadius), typeof(double), typeof(NotificationAvatarView),
        new PropertyMetadata(10.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty BadgeSizeProperty = DependencyProperty.Register(
        nameof(BadgeSize), typeof(double), typeof(NotificationAvatarView),
        new PropertyMetadata(14.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty BadgeBorderBrushKeyProperty = DependencyProperty.Register(
        nameof(BadgeBorderBrushKey), typeof(string), typeof(NotificationAvatarView),
        new PropertyMetadata("CardBrush", OnVisualPropertyChanged));

    Note? _wiredNote;

    public NotificationAvatarView()
    {
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Unwire();
    }

    public Note? Note
    {
        get => (Note?)GetValue(NoteProperty);
        set => SetValue(NoteProperty, value);
    }

    public double AvatarSize
    {
        get => (double)GetValue(AvatarSizeProperty);
        set => SetValue(AvatarSizeProperty, value);
    }

    public double TileCornerRadius
    {
        get => (double)GetValue(TileCornerRadiusProperty);
        set => SetValue(TileCornerRadiusProperty, value);
    }

    public double BadgeSize
    {
        get => (double)GetValue(BadgeSizeProperty);
        set => SetValue(BadgeSizeProperty, value);
    }

    public string BadgeBorderBrushKey
    {
        get => (string)GetValue(BadgeBorderBrushKeyProperty);
        set => SetValue(BadgeBorderBrushKeyProperty, value);
    }

    static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NotificationAvatarView view) view.Rebuild();
    }

    void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (Note is null) Rebuild();
    }

    void Unwire()
    {
        if (_wiredNote is not null)
        {
            _wiredNote.PropertyChanged -= OnNoteChanged;
            _wiredNote = null;
        }
    }

    void OnNoteChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(global::MyIsland.Modules.Notifications.Note.Icon)
            or nameof(global::MyIsland.Modules.Notifications.Note.HasIcon)
            or nameof(global::MyIsland.Modules.Notifications.Note.HasSenderAvatar)
            or nameof(global::MyIsland.Modules.Notifications.Note.Level))
        {
            Rebuild();
        }
    }

    internal void Rebuild()
    {
        var note = Note ?? DataContext as Note;
        if (!ReferenceEquals(_wiredNote, note))
        {
            Unwire();
            _wiredNote = note;
            if (_wiredNote is not null)
                _wiredNote.PropertyChanged += OnNoteChanged;
        }

        Children.Clear();
        var size = Math.Max(16, AvatarSize);
        Width = size;
        Height = size;

        if (note is null) return;

        // 1. Sender avatar present -> circular clipped image + 14x14 brand badge with 1.5px ring.
        if (note.HasSenderAvatar && note.Icon is { } avatar)
        {
            var r = size / 2.0;
            var circleClip = new EllipseGeometry(new Point(r, r), r, r);
            circleClip.Freeze();

            var img = new Image
            {
                Source = avatar,
                Width = size,
                Height = size,
                Stretch = Stretch.UniformToFill,
                Clip = circleClip,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            Children.Add(img);

            var ring = new Ellipse
            {
                Width = size,
                Height = size,
                StrokeThickness = 1,
                IsHitTestVisible = false,
            };
            ring.SetResourceReference(Shape.StrokeProperty, "StrokeBrush");
            Children.Add(ring);

            if (ChatBrandIcons.HasVectorLogo(note.Brand))
            {
                var bSize = Math.Max(10, BadgeSize);
                var badgeFrame = new Border
                {
                    Width = bSize + 3,
                    Height = bSize + 3,
                    CornerRadius = new CornerRadius((bSize + 3) / 2.0),
                    Padding = new Thickness(1.5),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, -1, -1),
                    Child = ChatBrandIcons.CreateBrandLogo(note.Brand, bSize, isBadge: true),
                };
                badgeFrame.SetResourceReference(Border.BackgroundProperty, string.IsNullOrWhiteSpace(BadgeBorderBrushKey) ? "CardBrush" : BadgeBorderBrushKey);
                Children.Add(badgeFrame);
            }
            return;
        }

        // 2. Chat app without sender avatar -> direct crisp vector brand logo in rounded frame.
        if (NotificationFormatter.IsChatBrand(note.Brand))
        {
            Children.Add(ChatBrandIcons.CreateBrandLogo(note.Brand, size, TileCornerRadius, isBadge: false));
            return;
        }

        // 3. Other app with real file/shell icon -> rounded clip image.
        if (note.Icon is { } appIcon)
        {
            var clip = new RectangleGeometry(new Rect(0, 0, size, size), TileCornerRadius, TileCornerRadius);
            clip.Freeze();
            var img = new Image
            {
                Source = appIcon,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                Clip = clip,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            Children.Add(img);
            return;
        }

        // 4. Chrome without shell icon -> vector Chrome tile.
        if (note.Brand == NotificationBrand.Chrome)
        {
            Children.Add(ChatBrandIcons.CreateBrandLogo(NotificationBrand.Chrome, size, TileCornerRadius, isBadge: false));
            return;
        }

        // 5. System notification final fallback -> clean rounded tile + Segoe Fluent glyph.
        var glyph = UiKit.Glyph(note.Glyph, Math.Round(size * 0.44, 1), NotificationSegments.LevelBrush(note.Level));
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var tile = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(TileCornerRadius),
            BorderThickness = new Thickness(1),
            Child = glyph,
        };
        tile.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        tile.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        Children.Add(tile);
    }
}
