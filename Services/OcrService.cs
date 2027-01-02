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
    private sealed class RawWord
    {
        public string Text { get; init; } = "";
        public Rect Rect { get; init; }
    }

    private sealed class RawLine
    {
        public List<RawWord> Words { get; init; } = new();
        public Rect Box { get; set; }
    }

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
        var words = BuildWords(result, scale);
        Diag.Log($"ocr done rawLines={result.Lines.Count} segs={words.Count} lines={words.Select(w => w.LineIndex).DefaultIfEmpty(-1).Max() + 1}");
        return words;
    }

    private static List<OcrWordInfo> BuildWords(OcrResult result, double scale)
    {
        var raw = new List<RawLine>();
        foreach (var line in result.Lines)
        {
            var ws = new List<RawWord>();
            foreach (var word in line.Words)
            {
                string t = (word.Text ?? "").Trim();
                if (t.Length == 0) continue;
                var r = word.BoundingRect;
                ws.Add(new RawWord
                {
                    Text = t,
                    Rect = new Rect(r.X / scale, r.Y / scale, r.Width / scale, r.Height / scale)
                });
            }
            if (ws.Count == 0) continue;
            ws.Sort((a, b) => a.Rect.X.CompareTo(b.Rect.X));
            Rect box = ws[0].Rect;
            for (int i = 1; i < ws.Count; i++) box.Union(ws[i].Rect);
            raw.Add(new RawLine { Words = ws, Box = box });
        }

        var rows = new List<List<RawLine>>();
        foreach (var line in raw.OrderBy(l => l.Box.Top).ThenBy(l => l.Box.Left))
        {
            List<RawLine>? target = null;
            double best = 0;
            double lineCy = line.Box.Top + line.Box.Height / 2;
            foreach (var row in rows)
            {
                Rect rb = UnionBox(row);
                double minH = Math.Min(line.Box.Height, rb.Height);
                double maxH = Math.Max(1.0, Math.Max(line.Box.Height, rb.Height));
                double ov = Math.Min(line.Box.Bottom, rb.Bottom) - Math.Max(line.Box.Top, rb.Top);
                double cy = rb.Top + rb.Height / 2;
                double centerDiff = Math.Abs(lineCy - cy);
                double score = 0;
                if (minH > 0)
                {
                    double ovRatio = ov / minH;
                    if (ovRatio >= 0.5) score = 1 + ovRatio;
                    else if (centerDiff <= maxH * 0.55) score = 0.5 + (0.55 - centerDiff / maxH);
                }
                if (score > best)
                {
                    best = score;
                    target = row;
                }
            }
            if (target != null) target.Add(line);
            else rows.Add(new List<RawLine> { line });
        }

        var orderedRows = rows
            .Select(row => new { Lines = row.OrderBy(l => l.Box.Left).ToList(), Box = UnionBox(row) })
            .OrderBy(r => r.Box.Top)
            .ThenBy(r => r.Box.Left)
            .ToList();

        var output = new List<OcrWordInfo>();
        int lineIndex = 0;
        foreach (var row in orderedRows)
        {
            double rowH = Math.Max(1.0, row.Box.Height);
            double gapTol = rowH * 1.25;
            var logical = new List<List<RawWord>>();
            double prevRight = double.NegativeInfinity;
            foreach (var ln in row.Lines)
            {
                if (logical.Count == 0 || ln.Box.Left - prevRight > gapTol)
                {
                    logical.Add(new List<RawWord>(ln.Words));
                    prevRight = ln.Box.Right;
                }
                else
                {
                    logical[^1].AddRange(ln.Words);
                    prevRight = Math.Max(prevRight, ln.Box.Right);
                }
            }

            foreach (var lw in logical)
            {
                var segs = MergeSegments(lw);
                int wordIndex = 0;
                foreach (var seg in segs)
                {
                    output.Add(new OcrWordInfo
                    {
                        LineIndex = lineIndex,
                        WordIndex = wordIndex++,
                        Text = seg.Text,
                        Rect = seg.Rect
                    });
                }
                lineIndex++;
            }
        }

        return output;
    }

    private static List<(string Text, Rect Rect)> MergeSegments(List<RawWord> words)
    {
        var result = new List<(string Text, Rect Rect)>();
        var sb = new System.Text.StringBuilder();
        Rect rect = Rect.Empty;
        RawWord? prev = null;

        void Flush()
        {
            if (prev == null) return;
            result.Add((sb.ToString(), rect));
            sb.Clear();
            rect = Rect.Empty;
            prev = null;
        }

        foreach (var w in words.OrderBy(x => x.Rect.X))
        {
            if (prev == null)
            {
                sb.Append(w.Text);
                rect = w.Rect;
                prev = w;
                continue;
            }

            double gap = w.Rect.Left - prev.Rect.Right;
            double h = Math.Max(1.0, Math.Max(prev.Rect.Height, w.Rect.Height));
            bool sentenceEnd = EndsSentence(prev.Text);
            bool cjkJoin = IsCjkChar(LastChar(prev.Text)) || IsCjkChar(FirstChar(w.Text));
            double joinTol = cjkJoin ? 1.25 : 0.95;
            bool merge = !sentenceEnd && gap <= h * joinTol;
            if (!merge)
            {
                Flush();
                sb.Append(w.Text);
                rect = w.Rect;
                prev = w;
                continue;
            }

            if (gap > h * 0.28) sb.Append(' ');
            sb.Append(w.Text);
            rect.Union(w.Rect);
            prev = w;
        }

        Flush();
        return result;
    }

    private static Rect UnionBox(List<RawLine> lines)
    {
        Rect box = lines[0].Box;
        for (int i = 1; i < lines.Count; i++) box.Union(lines[i].Box);
        return box;
    }

    private static char FirstChar(string t) => t.Length > 0 ? t[0] : '\0';

    private static char LastChar(string t) => t.Length > 0 ? t[^1] : '\0';

    private static bool IsCjkChar(char c)
    {
        return c >= 0x2E80 && c <= 0xFFEF;
    }

    private static bool EndsSentence(string t)
    {
        if (t.Length == 0) return false;
        char c = t[^1];
        return c is '。' or '！' or '？' or '；' or '!' or '?' or ';' or '…' or '‼' or '⁇' or '⁈' or '⁉';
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
