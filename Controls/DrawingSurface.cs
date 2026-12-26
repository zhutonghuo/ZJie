using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZJie.Models;
using ZJie.Rendering;

namespace ZJie.Controls;

public sealed class DrawingSurface : FrameworkElement
{
    public BitmapSource? Snapshot { get; set; }
    public bool HasSelection { get; set; }
    public Rect Selection { get; set; }
    public bool ShowHandles { get; set; }
    public bool OcrMode { get; set; }
    public bool Preview { get; set; }
    public IReadOnlyList<Annotation> Annotations { get; set; } = Array.Empty<Annotation>();
    public Annotation? Draft { get; set; }
    public IReadOnlyList<OcrWordInfo>? OcrWords { get; set; }
    public IReadOnlySet<int>? OcrSelected { get; set; }
    public int OcrHover { get; set; } = -1;
    public Rect? OcrMarquee { get; set; }
    public double PxPerDip { get; set; } = 1.0;

    public DrawingSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var image = Snapshot;
        if (image == null || ActualWidth <= 0 || ActualHeight <= 0) return;
        double width = image.PixelWidth;
        double height = image.PixelHeight;
        dc.PushTransform(new ScaleTransform(ActualWidth / width, ActualHeight / height));
        dc.DrawImage(image, new Rect(0, 0, width, height));
        var dim = new SolidColorBrush(Color.FromArgb(128, 6, 9, 15));
        dim.Freeze();

        if (HasSelection && Selection.Width >= 1 && Selection.Height >= 1)
        {
            var s = Selection;
            dc.DrawRectangle(dim, null, new Rect(0, 0, width, Math.Max(0, s.Top)));
            dc.DrawRectangle(dim, null, new Rect(0, s.Bottom, width, Math.Max(0, height - s.Bottom)));
            dc.DrawRectangle(dim, null, new Rect(0, s.Top, Math.Max(0, s.Left), Math.Max(0, s.Height)));
            dc.DrawRectangle(dim, null, new Rect(s.Right, s.Top, Math.Max(0, width - s.Right), Math.Max(0, s.Height)));

            dc.PushClip(new RectangleGeometry(s));
            AnnotationRenderer.Draw(dc, Annotations);
            if (Draft != null) AnnotationRenderer.DrawOne(dc, Draft);
            DrawOcr(dc, s);
            dc.Pop();
            DrawSelectionFrame(dc, s);
        }
        else
        {
            dc.DrawRectangle(dim, null, new Rect(0, 0, width, height));
        }
        dc.Pop();
    }

    private void DrawSelectionFrame(DrawingContext dc, Rect s)
    {
        double u = PxPerDip;
        var outlineBrush = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
        outlineBrush.Freeze();
        var outlinePen = new Pen(outlineBrush, 5.0 * u) { LineJoin = PenLineJoin.Round };
        outlinePen.Freeze();
        dc.DrawRectangle(null, outlinePen, s);
        if (Preview)
        {
            var previewFill = new SolidColorBrush(Color.FromArgb(24, 70, 140, 255));
            previewFill.Freeze();
            dc.DrawRectangle(previewFill, null, s);
            var dashBrush = new SolidColorBrush(Color.FromRgb(122, 182, 255));
            dashBrush.Freeze();
            var dashPen = new Pen(dashBrush, 2.0 * u) { DashStyle = new DashStyle(new double[] { 5.0, 3.0 }, 0) };
            dashPen.Freeze();
            dc.DrawRectangle(null, dashPen, s);
            return;
        }
        var borderBrush = new SolidColorBrush(Color.FromRgb(59, 140, 255));
        borderBrush.Freeze();
        var borderPen = new Pen(borderBrush, 2.0 * u);
        borderPen.Freeze();
        dc.DrawRectangle(null, borderPen, s);
        if (!ShowHandles) return;

        double half = 4.2 * u;
        double width = s.Width;
        double height = s.Height;
        var centers = new[]
        {
            new Point(s.Left, s.Top), new Point(s.Left + width / 2, s.Top), new Point(s.Right, s.Top),
            new Point(s.Right, s.Top + height / 2), new Point(s.Right, s.Bottom), new Point(s.Left + width / 2, s.Bottom),
            new Point(s.Left, s.Bottom), new Point(s.Left, s.Top + height / 2)
        };
        bool tiny = width < 9 * half || height < 9 * half;
        var fill = new SolidColorBrush(Color.FromRgb(248, 251, 255));
        fill.Freeze();
        var handlePen = new Pen(borderBrush, 1.7 * u);
        handlePen.Freeze();
        for (int i = 0; i < centers.Length; i++)
        {
            if (tiny && i is 1 or 3 or 5 or 7) continue;
            var c = centers[i];
            dc.DrawRoundedRectangle(fill, handlePen, new Rect(c.X - half, c.Y - half, half * 2, half * 2), 1.3 * u, 1.3 * u);
        }
    }

    private void DrawOcr(DrawingContext dc, Rect sel)
    {
        double u = PxPerDip;
        var words = OcrWords;
        if (OcrMode && words != null && words.Count > 0)
        {
            var faintFill = new SolidColorBrush(Color.FromArgb(18, 91, 162, 255));
            faintFill.Freeze();
            var faintPenBrush = new SolidColorBrush(Color.FromArgb(78, 118, 178, 255));
            faintPenBrush.Freeze();
            var faintPen = new Pen(faintPenBrush, 0.85 * u);
            faintPen.Freeze();

            var hoverFill = new SolidColorBrush(Color.FromArgb(54, 76, 154, 255));
            hoverFill.Freeze();
            var hoverPen = new Pen(new SolidColorBrush(Color.FromArgb(210, 168, 211, 255)), 1.25 * u);
            hoverPen.Freeze();

            var selectedFill = new SolidColorBrush(Color.FromArgb(74, 47, 123, 255));
            selectedFill.Freeze();
            var selectedPenBrush = new SolidColorBrush(Color.FromRgb(158, 207, 255));
            selectedPenBrush.Freeze();
            var selectedPen = new Pen(selectedPenBrush, 1.55 * u);
            selectedPen.Freeze();

            for (int i = 0; i < words.Count; i++)
            {
                if (OcrSelected != null && OcrSelected.Contains(i)) continue;
                var r = Inflate(words[i].Rect, 1.6 * u);
                if (i == OcrHover && OcrSelected != null)
                {
                    dc.DrawRoundedRectangle(hoverFill, hoverPen, r, 2.2 * u, 2.2 * u);
                }
                else
                {
                    dc.DrawRoundedRectangle(faintFill, faintPen, r, 2.2 * u, 2.2 * u);
                }
            }

            for (int i = 0; i < words.Count; i++)
            {
                if (OcrSelected == null || !OcrSelected.Contains(i)) continue;
                var r = Inflate(words[i].Rect, 1.6 * u);
                dc.DrawRoundedRectangle(selectedFill, selectedPen, r, 2.2 * u, 2.2 * u);
            }
        }

        if (OcrMode && OcrMarquee is { } marquee && marquee.Width > 0 && marquee.Height > 0)
        {
            var fill = new SolidColorBrush(Color.FromArgb(34, 47, 123, 255));
            fill.Freeze();
            var penBrush = new SolidColorBrush(Color.FromArgb(220, 158, 207, 255));
            penBrush.Freeze();
            var pen = new Pen(penBrush, 1.2 * u) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
            pen.Freeze();
            dc.DrawRoundedRectangle(fill, pen, marquee, 2 * u, 2 * u);
        }
    }

    private static Rect Inflate(Rect r, double amount)
    {
        return new Rect(r.X - amount, r.Y - amount, r.Width + amount * 2, r.Height + amount * 2);
    }
}
