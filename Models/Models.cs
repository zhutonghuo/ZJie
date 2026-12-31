using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZJie.Models;

public enum ToolKind
{
    Select,
    Rect,
    Ellipse,
    Arrow,
    Pen,
    Marker,
    Text
}

public sealed class Annotation
{
    public ToolKind Kind { get; set; }
    public Color Color { get; set; }
    public double Thickness { get; set; }
    public Point Start { get; set; }
    public Point End { get; set; }
    public Rect Rect { get; set; }
    public List<Point> Points { get; set; } = new();
    public string Text { get; set; } = "";
    public double FontSize { get; set; }
}

public sealed class OcrWordInfo
{
    public int LineIndex { get; set; }
    public int WordIndex { get; set; }
    public string Text { get; set; } = "";
    public Rect Rect { get; set; }
}

public sealed class MemoryShot
{
    public Guid Id { get; } = Guid.NewGuid();
    public BitmapSource Image { get; init; } = null!;
    public DateTime Time { get; init; }
    public int PixelWidth => Image.PixelWidth;
    public int PixelHeight => Image.PixelHeight;
}
