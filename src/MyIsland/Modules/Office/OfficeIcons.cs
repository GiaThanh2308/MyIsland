using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace MyIsland.Modules.Office;

/// <summary>
/// Custom 36x36 DIP vector icons (CornerRadius 10) for all 14 offline Office tools.
/// Uses muted, contrast-safe category tones aligned with myisland-design (no harsh neon).
/// </summary>
public static class OfficeIcons
{
    static readonly Color PdfAccent = Color.FromRgb(0xE0, 0x5D, 0x5D);
    static readonly Color WordAccent = Color.FromRgb(0x4A, 0x8F, 0xE7);
    static readonly Color ExcelAccent = Color.FromRgb(0x36, 0xA8, 0x70);
    static readonly Color ImageAccent = Color.FromRgb(0x2E, 0xA8, 0x9E);
    static readonly Color WorkspaceAccent = Color.FromRgb(0x70, 0x84, 0xE8);
    static readonly Color WarmAmber = Color.FromRgb(0xD4, 0x8A, 0x3B);

    public static Border Create(OfficeToolId id, double size = 36)
    {
        var accent = AccentFor(id);
        var bg = Frozen(Color.FromArgb(0x26, accent.R, accent.G, accent.B));
        var stroke = Frozen(Color.FromArgb(0x48, accent.R, accent.G, accent.B));
        var fg = Frozen(accent);
        var white = Brushes.White;

        var canvas = new Canvas
        {
            Width = 36,
            Height = 36,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };

        DrawIcon(canvas, id, fg, white);

        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = canvas,
        };

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size >= 34 ? 10 : 8),
            Background = bg,
            BorderBrush = stroke,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = viewbox,
        };
    }

    static Color AccentFor(OfficeToolId id) => id switch
    {
        OfficeToolId.ToPdf or OfficeToolId.ImagesToPdf or OfficeToolId.PdfMerge or OfficeToolId.PdfSplit or OfficeToolId.PdfCompress => PdfAccent,
        OfficeToolId.PdfToImages or OfficeToolId.ImageConvert or OfficeToolId.ImageCompress => ImageAccent,
        OfficeToolId.PdfToWord or OfficeToolId.WordMerge => WordAccent,
        OfficeToolId.ExcelMerge => ExcelAccent,
        OfficeToolId.PdfAnnotate => WarmAmber,
        OfficeToolId.PdfViewer or OfficeToolId.PdfOrganize => WorkspaceAccent,
        _ => WorkspaceAccent,
    };

    static void DrawIcon(Canvas c, OfficeToolId id, Brush accent, Brush onBadge)
    {
        var docFill = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        var ink = Application.Current?.TryFindResource("TextPrimaryBrush") as Brush ?? Frozen(Color.FromRgb(0xEC, 0xEE, 0xF2));
        var subInk = Application.Current?.TryFindResource("TextSecondaryBrush") as Brush ?? Frozen(Color.FromRgb(0xA6, 0xAC, 0xBA));

        switch (id)
        {
            case OfficeToolId.ToPdf:
                // Document on left -> arrow -> muted red PDF badge
                AddDoc(c, 5, 8, 12, 16, docFill, subInk);
                AddLine(c, 8, 13, 14, 13, subInk, 1.3);
                AddLine(c, 8, 16.5, 13, 16.5, subInk, 1.3);
                AddArrowRight(c, 18.5, 16, 22.5, accent);
                AddBadge(c, 16, 20, 16, 9, PdfAccent, "PDF", 6.5, onBadge);
                AddDoc(c, 22, 8, 9, 10, Frozen(Color.FromArgb(0x28, PdfAccent.R, PdfAccent.G, PdfAccent.B)), Frozen(PdfAccent));
                break;

            case OfficeToolId.ImagesToPdf:
                // Photo with mountain/sun -> arrow -> PDF doc
                AddPhotoFrame(c, 4.5, 8.5, 13, 12, subInk, accent);
                AddArrowRight(c, 18.5, 15, 22, accent);
                AddDoc(c, 22.5, 7.5, 9.5, 12.5, Frozen(Color.FromArgb(0x28, PdfAccent.R, PdfAccent.G, PdfAccent.B)), Frozen(PdfAccent));
                AddBadge(c, 19.5, 21, 13, 8.5, PdfAccent, "PDF", 6.2, onBadge);
                break;

            case OfficeToolId.PdfToImages:
                // PDF doc -> arrow -> dual photo frames
                AddDoc(c, 4.5, 8, 10, 13, Frozen(Color.FromArgb(0x28, PdfAccent.R, PdfAccent.G, PdfAccent.B)), Frozen(PdfAccent));
                AddBadge(c, 3.5, 19.5, 12.5, 8.5, PdfAccent, "PDF", 6.0, onBadge);
                AddArrowRight(c, 16, 17, 19.5, accent);
                AddPhotoFrame(c, 21, 7.5, 10.5, 9.5, subInk, accent);
                AddPhotoFrame(c, 19, 16.5, 12, 10.5, ink, accent);
                break;

            case OfficeToolId.PdfToWord:
                // PDF badge -> arrow -> blue W page
                AddDoc(c, 4.5, 8, 10, 13, Frozen(Color.FromArgb(0x28, PdfAccent.R, PdfAccent.G, PdfAccent.B)), Frozen(PdfAccent));
                AddBadge(c, 3.5, 19.5, 12.5, 8.5, PdfAccent, "PDF", 6.0, onBadge);
                AddArrowRight(c, 16, 17, 19.5, accent);
                AddDoc(c, 21, 8, 11, 16, Frozen(Color.FromArgb(0x2C, WordAccent.R, WordAccent.G, WordAccent.B)), Frozen(WordAccent));
                AddBadge(c, 20, 19.5, 12, 9.5, WordAccent, "W", 7.2, onBadge);
                break;

            case OfficeToolId.PdfViewer:
                // Document + crisp magnifying glass
                AddDoc(c, 6.5, 6, 17, 22, docFill, subInk);
                AddLine(c, 10, 11.5, 19, 11.5, subInk, 1.4);
                AddLine(c, 10, 15.5, 16.5, 15.5, subInk, 1.4);
                AddLine(c, 10, 19.5, 14.5, 19.5, subInk, 1.4);
                AddCircle(c, 17, 16.5, 11, Frozen(Color.FromArgb(0x36, WorkspaceAccent.R, WorkspaceAccent.G, WorkspaceAccent.B)), accent, 1.8);
                AddLine(c, 26.2, 25.7, 30, 29.5, accent, 2.3);
                break;

            case OfficeToolId.PdfOrganize:
                // 2x2 page grid + swap arrows
                AddMiniPage(c, 6.5, 6.5, 9.5, 10, docFill, subInk);
                AddMiniPage(c, 20, 6.5, 9.5, 10, Frozen(Color.FromArgb(0x32, WorkspaceAccent.R, WorkspaceAccent.G, WorkspaceAccent.B)), accent);
                AddMiniPage(c, 6.5, 19.5, 9.5, 10, Frozen(Color.FromArgb(0x32, WorkspaceAccent.R, WorkspaceAccent.G, WorkspaceAccent.B)), accent);
                AddMiniPage(c, 20, 19.5, 9.5, 10, docFill, subInk);
                // Diagonal / swap indicator arrows in center
                AddPath(c, "M 14.5 14.5 L 21.5 21.5 M 18.5 21.5 L 21.5 21.5 L 21.5 18.5", accent, 1.6);
                AddPath(c, "M 21.5 14.5 L 14.5 21.5", subInk, 1.4);
                break;

            case OfficeToolId.PdfAnnotate:
                // Document + yellow highlight stroke + angled pen nib
                AddDoc(c, 6, 6.5, 17, 22, docFill, subInk);
                AddLine(c, 9.5, 12, 18.5, 12, subInk, 1.3);
                // Highlight band
                var hi = new Rectangle
                {
                    Width = 10, Height = 3.5, RadiusX = 1.5, RadiusY = 1.5,
                    Fill = Frozen(Color.FromArgb(0x88, WarmAmber.R, WarmAmber.G, WarmAmber.B)),
                };
                Canvas.SetLeft(hi, 9.0);
                Canvas.SetTop(hi, 15.2);
                c.Children.Add(hi);
                AddLine(c, 9.5, 22, 15.5, 22, subInk, 1.3);
                // Angled pen
                AddPath(c, "M 20.5 26 L 22 22 L 29 15 L 31.5 17.5 L 24.5 24.5 Z", accent, 1.6, fill: Frozen(Color.FromArgb(0x55, WarmAmber.R, WarmAmber.G, WarmAmber.B)));
                break;

            case OfficeToolId.PdfMerge:
                // Two small pages converging into one larger center doc
                AddMiniPage(c, 4.5, 9.5, 8.5, 11, docFill, subInk);
                AddMiniPage(c, 23, 9.5, 8.5, 11, docFill, subInk);
                AddDoc(c, 12.5, 12, 11, 16, Frozen(Color.FromArgb(0x30, PdfAccent.R, PdfAccent.G, PdfAccent.B)), accent);
                AddPath(c, "M 9.5 15 L 13 15 M 11.5 13.3 L 13.2 15 L 11.5 16.7", accent, 1.5);
                AddPath(c, "M 26.5 15 L 23 15 M 24.5 13.3 L 22.8 15 L 24.5 16.7", accent, 1.5);
                AddLine(c, 15, 19, 21, 19, accent, 1.3);
                AddLine(c, 15, 22, 19.5, 22, accent, 1.3);
                break;

            case OfficeToolId.PdfSplit:
                // Single doc split by dashed vertical line + outward arrows
                AddMiniPage(c, 5, 9.5, 10, 17, docFill, subInk);
                AddMiniPage(c, 21, 9.5, 10, 17, docFill, subInk);
                c.Children.Add(new Line
                {
                    X1 = 18, Y1 = 6, X2 = 18, Y2 = 30,
                    Stroke = accent, StrokeThickness = 1.6,
                    StrokeDashArray = new DoubleCollection([2.2, 2.2]),
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                });
                AddPath(c, "M 14.5 18 L 8.5 18 M 10.5 15.8 L 8.3 18 L 10.5 20.2", accent, 1.6);
                AddPath(c, "M 21.5 18 L 27.5 18 M 25.5 15.8 L 27.7 18 L 25.5 20.2", accent, 1.6);
                break;

            case OfficeToolId.PdfCompress:
                // Document in center + top & bottom inward compression arrows
                AddDoc(c, 10, 11, 16, 14, Frozen(Color.FromArgb(0x28, PdfAccent.R, PdfAccent.G, PdfAccent.B)), accent);
                AddLine(c, 13.5, 16.5, 22.5, 16.5, subInk, 1.3);
                AddLine(c, 13.5, 20, 20.5, 20, subInk, 1.3);
                AddPath(c, "M 18 4.5 L 18 10 M 15.5 7.8 L 18 10.2 L 20.5 7.8", accent, 1.7);
                AddPath(c, "M 18 31.5 L 18 26 M 15.5 28.2 L 18 25.8 L 20.5 28.2", accent, 1.7);
                break;

            case OfficeToolId.ImageConvert:
                // Photo frame + top/bottom format swap arcs
                AddPhotoFrame(c, 7.5, 9.5, 17, 14, subInk, accent);
                AddPath(c, "M 11 7 C 16 4.2 22 4.8 25.5 8 M 23 8.2 L 25.8 8.2 L 25.5 5.4", accent, 1.6);
                AddPath(c, "M 25 27.5 C 20 30.2 14 29.6 10.5 26.4 M 13 26.2 L 10.2 26.2 L 10.5 29", accent, 1.6);
                break;

            case OfficeToolId.ImageCompress:
                // Photo frame + 4 corner arrows pointing inward
                AddPhotoFrame(c, 10, 10, 16, 16, subInk, accent);
                AddPath(c, "M 5 5 L 9.5 9.5 M 6.5 9.5 L 9.5 9.5 L 9.5 6.5", accent, 1.5);
                AddPath(c, "M 31 5 L 26.5 9.5 M 29.5 9.5 L 26.5 9.5 L 26.5 6.5", accent, 1.5);
                AddPath(c, "M 5 31 L 9.5 26.5 M 6.5 26.5 L 9.5 26.5 L 9.5 29.5", accent, 1.5);
                AddPath(c, "M 31 31 L 26.5 26.5 M 29.5 26.5 L 26.5 26.5 L 26.5 29.5", accent, 1.5);
                break;

            case OfficeToolId.WordMerge:
                // Two blue W pages merging into one
                AddDoc(c, 5, 7, 11, 14, Frozen(Color.FromArgb(0x26, WordAccent.R, WordAccent.G, WordAccent.B)), subInk);
                AddDoc(c, 13.5, 10.5, 12.5, 16.5, Frozen(Color.FromArgb(0x36, WordAccent.R, WordAccent.G, WordAccent.B)), accent);
                AddBadge(c, 19, 19.5, 12.5, 10.5, WordAccent, "W", 7.5, onBadge);
                AddLine(c, 16.5, 15, 22.5, 15, accent, 1.3);
                AddLine(c, 16.5, 18, 20, 18, accent, 1.3);
                break;

            case OfficeToolId.ExcelMerge:
                // Two green X grid tables merging into one
                AddGridBox(c, 5, 7, 11, 12, Frozen(Color.FromArgb(0x26, ExcelAccent.R, ExcelAccent.G, ExcelAccent.B)), subInk);
                AddGridBox(c, 13.5, 11, 13, 15, Frozen(Color.FromArgb(0x36, ExcelAccent.R, ExcelAccent.G, ExcelAccent.B)), accent);
                AddBadge(c, 19.5, 19.5, 12, 10.5, ExcelAccent, "X", 7.5, onBadge);
                break;
        }
    }

    static void AddDoc(Canvas c, double x, double y, double w, double h, Brush fill, Brush stroke)
    {
        var r = new Rectangle { Width = w, Height = h, RadiusX = 2.2, RadiusY = 2.2, Fill = fill, Stroke = stroke, StrokeThickness = 1.4 };
        Canvas.SetLeft(r, x);
        Canvas.SetTop(r, y);
        c.Children.Add(r);
    }

    static void AddMiniPage(Canvas c, double x, double y, double w, double h, Brush fill, Brush stroke)
    {
        var r = new Rectangle { Width = w, Height = h, RadiusX = 1.8, RadiusY = 1.8, Fill = fill, Stroke = stroke, StrokeThickness = 1.3 };
        Canvas.SetLeft(r, x);
        Canvas.SetTop(r, y);
        c.Children.Add(r);
    }

    static void AddPhotoFrame(Canvas c, double x, double y, double w, double h, Brush stroke, Brush mountain)
    {
        var r = new Rectangle
        {
            Width = w, Height = h, RadiusX = 2.2, RadiusY = 2.2,
            Fill = Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            Stroke = stroke, StrokeThickness = 1.4,
        };
        Canvas.SetLeft(r, x);
        Canvas.SetTop(r, y);
        c.Children.Add(r);

        // Sun dot
        var sun = new Ellipse { Width = 2.6, Height = 2.6, Fill = mountain };
        Canvas.SetLeft(sun, x + w * 0.65);
        Canvas.SetTop(sun, y + h * 0.22);
        c.Children.Add(sun);

        // Mountain peak polyline
        var path = $"M {F(x + 1.8)} {F(y + h - 2)} L {F(x + w * 0.4)} {F(y + h * 0.45)} L {F(x + w * 0.65)} {F(y + h * 0.7)} L {F(x + w * 0.8)} {F(y + h * 0.56)} L {F(x + w - 1.8)} {F(y + h - 2)}";
        AddPath(c, path, mountain, 1.3);
    }

    static void AddGridBox(Canvas c, double x, double y, double w, double h, Brush fill, Brush stroke)
    {
        AddDoc(c, x, y, w, h, fill, stroke);
        AddLine(c, x, y + h * 0.45, x + w, y + h * 0.45, stroke, 1.1);
        AddLine(c, x + w * 0.5, y, x + w * 0.5, y + h, stroke, 1.1);
    }

    static void AddBadge(Canvas c, double x, double y, double w, double h, Color color, string text, double fontSize, Brush fg)
    {
        var bd = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(2.5),
            Background = Frozen(color),
            Child = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = FontWeights.Bold,
                Foreground = fg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                LineHeight = fontSize,
            },
        };
        Canvas.SetLeft(bd, x);
        Canvas.SetTop(bd, y);
        c.Children.Add(bd);
    }

    static void AddArrowRight(Canvas c, double x1, double y, double x2, Brush stroke)
    {
        AddPath(c, $"M {F(x1)} {F(y)} L {F(x2)} {F(y)} M {F(x2 - 2)} {F(y - 2)} L {F(x2)} {F(y)} L {F(x2 - 2)} {F(y + 2)}", stroke, 1.5);
    }

    static void AddLine(Canvas c, double x1, double y1, double x2, double y2, Brush stroke, double thickness)
    {
        c.Children.Add(new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = stroke, StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        });
    }

    static void AddCircle(Canvas c, double x, double y, double d, Brush fill, Brush stroke, double thickness)
    {
        var el = new Ellipse { Width = d, Height = d, Fill = fill, Stroke = stroke, StrokeThickness = thickness };
        Canvas.SetLeft(el, x);
        Canvas.SetTop(el, y);
        c.Children.Add(el);
    }

    static void AddPath(Canvas c, string data, Brush stroke, double thickness, Brush? fill = null)
    {
        c.Children.Add(new Path
        {
            Data = Geometry.Parse(data),
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = fill,
        });
    }

    static string F(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
