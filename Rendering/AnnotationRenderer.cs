using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ZJie.Models;

namespace ZJie.Rendering;

public static class AnnotationRenderer
{
    private static readonly Typeface TextTypeface = new(new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static void Draw(DrawingContext dc, IEnumerable<Annotation> annotations)
    {
        foreach (var annotation in annotations) DrawOne(dc, annotation);
    }

    public static void DrawOne(DrawingContext dc, Annotation a)
    {
        switch (a.Kind)
        {
            case ToolKind.Rect:
                DrawRect(dc, a);
                break;
            case ToolKind.Ellipse:
                DrawEllipse(dc, a);
                break;
            case ToolKind.Arrow:
                DrawArrow(dc, a);
                break;
            case ToolKind.Pen:
            case ToolKind.Marker:
                DrawStroke(dc, a);
                break;
            case ToolKind.Text:
                DrawText(dc, a);
                break;
        }
    }

    private static Pen MakePen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, Math.Max(0.5, thickness))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static void DrawRect(DrawingContext dc, Annotation a)
    {
        var r = a.Rect;
        if (r.Width <= 0 || r.Height <= 0) return;
        double radius = Math.Min(Math.Min(r.Width, r.Height) * 0.16, a.Thickness * 2.0 + 0.5);
        dc.DrawRoundedRectangle(null, MakePen(a.Color, a.Thickness), r, radius, radius);
    }

    private static void DrawEllipse(DrawingContext dc, Annotation a)
    {
        var r = a.Rect;
        if (r.Width <= 0 || r.Height <= 0) return;
        dc.DrawEllipse(null, MakePen(a.Color, a.Thickness), new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
    }

    private static void DrawArrow(DrawingContext dc, Annotation a)
    {
        double dx = a.End.X - a.Start.X;
        double dy = a.End.Y - a.Start.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1.0) return;
        double ux = dx / length;
        double uy = dy / length;
        double head = Math.Min(Math.Max(a.Thickness * 3.6, 12.0), length * 0.55);
        double halfWidth = head * 0.44;
        double baseX = a.End.X - ux * head * 0.86;
        double baseY = a.End.Y - uy * head * 0.86;
        var brush = new SolidColorBrush(a.Color);
        brush.Freeze();
        dc.DrawLine(MakePen(a.Color, a.Thickness), a.Start, new Point(baseX, baseY));
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(a.End, true, true);
            ctx.LineTo(new Point(baseX - uy * halfWidth, baseY + ux * halfWidth), true, false);
            ctx.LineTo(new Point(baseX + uy * halfWidth, baseY - ux * halfWidth), true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(brush, null, geometry);
    }

    private static void DrawStroke(DrawingContext dc, Annotation a)
    {
        if (a.Points.Count == 0) return;
        Color color = a.Color;
        if (a.Kind == ToolKind.Marker)
        {
            color = Color.FromArgb((byte)Math.Clamp(Math.Round(a.Color.A * 0.38), 28, 130), a.Color.R, a.Color.G, a.Color.B);
        }
        var pen = MakePen(color, a.Thickness);
        if (a.Points.Count == 1)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            double radius = Math.Max(0.5, a.Thickness / 2);
            dc.DrawEllipse(brush, null, a.Points[0], radius, radius);
            return;
        }
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(a.Points[0], false, false);
            ctx.PolyLineTo(a.Points.Skip(1).ToList(), true, true);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private static void DrawText(DrawingContext dc, Annotation a)
    {
        if (string.IsNullOrEmpty(a.Text) || a.FontSize <= 1) return;
        double shadowOffset = Math.Max(1.2, a.FontSize * 0.055);
        var shadowBrush = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0));
        shadowBrush.Freeze();
        var shadow = new FormattedText(a.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TextTypeface, a.FontSize, shadowBrush, 1.0);
        dc.DrawText(shadow, new Point(a.Start.X + shadowOffset, a.Start.Y + shadowOffset));
        var brush = new SolidColorBrush(a.Color);
        brush.Freeze();
        var main = new FormattedText(a.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TextTypeface, a.FontSize, brush, 1.0);
        dc.DrawText(main, a.Start);
    }
}
