using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using ZJie.Models;
using WinBitmapAlphaMode = Windows.Graphics.Imaging.BitmapAlphaMode;
using WinBitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;
using WinBitmapPixelFormat = Windows.Graphics.Imaging.BitmapPixelFormat;

namespace ZJie.Services;

public static class OcrService
{
    private static OcrEngine? CreateEngine()
    {
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine != null) return engine;
        }
        catch
        {
        }

        try
        {
            var languages = OcrEngine.AvailableRecognizerLanguages;
            var language = languages.FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) ?? languages.FirstOrDefault();
            if (language != null) return OcrEngine.TryCreateFromLanguage(language);
        }
        catch
        {
        }

        return null;
    }

    public static async Task<List<OcrWordInfo>> RecognizeAsync(BitmapSource source)
    {
        var engine = CreateEngine() ?? throw new InvalidOperationException("系统未安装可用的 OCR 语言包");
        BitmapSource prepared = source;
        if (prepared.Format != PixelFormats.Bgra32 && prepared.Format != PixelFormats.Pbgra32)
        {
            var converted = new FormatConvertedBitmap(prepared, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            prepared = converted;
        }

        int sw = prepared.PixelWidth;
        int sh = prepared.PixelHeight;
        double maxDim = OcrEngine.MaxImageDimension;
        double scale = 1.0;
        int minSide = Math.Min(sw, sh);
        int maxSide = Math.Max(sw, sh);
        if (minSide < 420) scale = 3.0;
        else if (minSide < 900) scale = 2.0;
        if (maxSide * scale > maxDim) scale = maxDim / maxSide;
        if (maxSide * scale > 4500) scale = 4500.0 / maxSide;

        BitmapSource working = prepared;
        if (Math.Abs(scale - 1.0) > 0.002)
        {
            int tw = Math.Max(1, (int)Math.Round(sw * scale));
            int th = Math.Max(1, (int)Math.Round(sh * scale));
            working = Resize(prepared, tw, th);
        }

        Diag.Log($"ocr start src={sw}x{sh} scale={scale:F3} work={working.PixelWidth}x{working.PixelHeight} lang={engine.RecognizerLanguage.LanguageTag}");
        var software = await ToSoftwareBitmapAsync(working);
        var result = await engine.RecognizeAsync(software);
        var orderedLines = result.Lines
            .Where(l => l.Words.Count > 0)
            .OrderBy(l => l.Words.Min(w => w.BoundingRect.Y))
            .ThenBy(l => l.Words.Min(w => w.BoundingRect.X))
            .ToList();

        var words = new List<OcrWordInfo>();
        int lineIndex = 0;
        foreach (var line in orderedLines)
        {
            int wordIndex = 0;
            foreach (var word in line.Words.OrderBy(w => w.BoundingRect.X))
            {
                if (string.IsNullOrWhiteSpace(word.Text)) continue;
                var r = word.BoundingRect;
                words.Add(new OcrWordInfo
                {
                    LineIndex = lineIndex,
                    WordIndex = wordIndex++,
                    Text = word.Text,
                    Rect = new Rect(r.X / scale, r.Y / scale, r.Width / scale, r.Height / scale)
                });
            }
            lineIndex++;
        }

        Diag.Log($"ocr done lines={lineIndex} words={words.Count}");
        return words;
    }

    private static BitmapSource Resize(BitmapSource source, int width, int height)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, width, height));
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static async Task<SoftwareBitmap> ToSoftwareBitmapAsync(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            encoder.Save(ms);
            bytes = ms.ToArray();
        }

        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await WinBitmapDecoder.CreateAsync(stream);
        return await decoder.GetSoftwareBitmapAsync(WinBitmapPixelFormat.Bgra8, WinBitmapAlphaMode.Premultiplied);
    }
}
