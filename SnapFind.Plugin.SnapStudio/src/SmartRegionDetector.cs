using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace SnapFind.Plugin.SnapStudio;

public enum DetectedRegionKind
{
    SensitiveText = 0,
    OcrWord = 1,
    OcrLine = 2,
    VisualBlock = 3
}

public class DetectedRegion
{
    public Rect Bounds { get; set; }

    public DetectedRegionKind Kind { get; set; }

    public string Label { get; set; } = string.Empty;

    public string? Text { get; set; }

    public bool IsSensitive { get; set; }

    public double Area => Bounds.Width * Bounds.Height;

    public int Priority => Kind switch
    {
        DetectedRegionKind.SensitiveText => 0,
        DetectedRegionKind.OcrWord => 1,
        DetectedRegionKind.OcrLine => 2,
        DetectedRegionKind.VisualBlock => 3,
        _ => 10
    };
}

public static partial class SmartRegionDetector
{
    private static readonly object EngineLock = new();
    private static OcrEngine? _cachedOcrEngine;
    private static bool _ocrEngineResolved;

    public static void WarmUp()
    {
        try { _ = GetOrCreateOcrEngine(); } catch { }
    }

    private static OcrEngine? GetOrCreateOcrEngine()
    {
        if (_ocrEngineResolved) return _cachedOcrEngine;
        lock (EngineLock)
        {
            if (_ocrEngineResolved) return _cachedOcrEngine;
            try
            {
                _cachedOcrEngine = OcrEngine.TryCreateFromUserProfileLanguages()
                                   ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("zh-Hans-CN"))
                                   ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
            }
            catch { _cachedOcrEngine = null; }
            _ocrEngineResolved = true;
            return _cachedOcrEngine;
        }
    }

    private static readonly (string Label, Regex Pattern)[] SensitivePatterns =
    {
        ("手机号", PhoneRegex()),
        ("邮箱", EmailRegex()),
        ("身份证", IdCardRegex()),
        ("IP地址", IpRegex()),
        ("银行卡/长数字", BankCardRegex()),
        ("密钥/Token", TokenRegex())
    };

    public static Task<List<DetectedRegion>> DetectRegionsAsync(
        BitmapSource fullScreenBitmap,
        Rect selectionRect,
        CancellationToken ct = default)
    {
        int x = Math.Clamp((int)Math.Floor(selectionRect.X), 0, fullScreenBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Floor(selectionRect.Y), 0, fullScreenBitmap.PixelHeight - 1);
        int w = Math.Clamp((int)Math.Ceiling(selectionRect.Width), 1, fullScreenBitmap.PixelWidth - x);
        int h = Math.Clamp((int)Math.Ceiling(selectionRect.Height), 1, fullScreenBitmap.PixelHeight - y);

        if (w < 16 || h < 16)
            return Task.FromResult(new List<DetectedRegion>());

        var cropped = new CroppedBitmap(fullScreenBitmap, new Int32Rect(x, y, w, h));
        int stride = w * 4;
        byte[] bgra = new byte[stride * h];
        cropped.CopyPixels(bgra, stride, 0);

        return DetectFromBgraAsync(bgra, w, h, x, y, ct);
    }

    private static async Task<List<DetectedRegion>> DetectFromBgraAsync(
        byte[] bgra, int w, int h, int x, int y, CancellationToken ct)
    {
        var ocrTask = DetectOcrRegionsAsync(bgra, w, h, x, y, ct);
        var visualTask = Task.Run(() => DetectVisualBlocks(bgra, w, h, x, y, ct), ct);

        await Task.WhenAll(ocrTask, visualTask).ConfigureAwait(false);

        var combined = new List<DetectedRegion>(ocrTask.Result.Count + visualTask.Result.Count);
        combined.AddRange(ocrTask.Result);

        foreach (var vb in visualTask.Result)
        {
            if (ct.IsCancellationRequested) break;
            bool duplicate = combined.Any(existing => ComputeIoU(existing.Bounds, vb.Bounds) > 0.72);
            if (!duplicate)
            {
                combined.Add(vb);
            }
        }

        return combined;
    }

    public static List<DetectedRegion> HitTestCandidates(
        IReadOnlyList<DetectedRegion> regions,
        Point cursorPixelPoint)
    {
        var hits = new List<DetectedRegion>();
        foreach (var r in regions)
        {
            var inflated = r.Bounds;
            inflated.Inflate(2, 2);
            if (inflated.Contains(cursorPixelPoint))
            {
                hits.Add(r);
            }
        }

        hits.Sort((a, b) =>
        {
            int p = a.Priority.CompareTo(b.Priority);
            return p != 0 ? p : a.Area.CompareTo(b.Area);
        });

        return hits;
    }

    private static async Task<List<DetectedRegion>> DetectOcrRegionsAsync(
        byte[] bgra,
        int width,
        int height,
        int offsetX,
        int offsetY,
        CancellationToken ct)
    {
        var results = new List<DetectedRegion>();

        try
        {
            var engine = GetOrCreateOcrEngine();

            if (engine == null)
                return results;

            if (width > OcrEngine.MaxImageDimension || height > OcrEngine.MaxImageDimension)
                return results;

            using var softwareBitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
            softwareBitmap.CopyFromBuffer(bgra.AsBuffer());

            if (ct.IsCancellationRequested)
                return results;

            var ocrResult = await engine.RecognizeAsync(softwareBitmap);
            if (ocrResult == null || ct.IsCancellationRequested)
                return results;

            foreach (var line in ocrResult.Lines)
            {
                if (line.Words.Count == 0) continue;

                double lineMinX = double.MaxValue, lineMinY = double.MaxValue;
                double lineMaxX = double.MinValue, lineMaxY = double.MinValue;

                foreach (var word in line.Words)
                {
                    var wr = word.BoundingRect;
                    if (wr.Width < 4 || wr.Height < 4) continue;

                    double wx = offsetX + wr.X;
                    double wy = offsetY + wr.Y;
                    var wordBounds = new Rect(wx, wy, wr.Width, wr.Height);
                    wordBounds.Inflate(2, 2);

                    lineMinX = Math.Min(lineMinX, wordBounds.Left);
                    lineMinY = Math.Min(lineMinY, wordBounds.Top);
                    lineMaxX = Math.Max(lineMaxX, wordBounds.Right);
                    lineMaxY = Math.Max(lineMaxY, wordBounds.Bottom);

                    var sensitiveTag = ClassifySensitiveText(word.Text);
                    results.Add(new DetectedRegion
                    {
                        Bounds = wordBounds,
                        Kind = sensitiveTag != null ? DetectedRegionKind.SensitiveText : DetectedRegionKind.OcrWord,
                        Label = sensitiveTag != null ? $"敏感信息 · {sensitiveTag}" : "文本词",
                        Text = word.Text,
                        IsSensitive = sensitiveTag != null
                    });
                }

                if (lineMaxX > lineMinX && lineMaxY > lineMinY)
                {
                    var lineBounds = new Rect(lineMinX, lineMinY, lineMaxX - lineMinX, lineMaxY - lineMinY);
                    if (line.Words.Count > 1)
                    {
                        results.Add(new DetectedRegion
                        {
                            Bounds = lineBounds,
                            Kind = DetectedRegionKind.OcrLine,
                            Label = "整行文本",
                            Text = line.Text,
                            IsSensitive = false
                        });
                    }

                    // 整行去空格拼接后做跨词正则匹配，并精确映射回命中的单词坐标框（避免遮挡前缀标签如“手机号：”）
                    AddCrossWordSensitiveRegions(line.Words, offsetX, offsetY, results);
                }
            }
        }
        catch
        {
        }

        return results;
    }

    private static List<DetectedRegion> DetectVisualBlocks(
        byte[] bgra,
        int width,
        int height,
        int offsetX,
        int offsetY,
        CancellationToken ct)
    {
        var regions = new List<DetectedRegion>();

        int scale = Math.Max(1, Math.Max(width, height) / 480);
        int sw = width / scale;
        int sh = height / scale;
        if (sw < 12 || sh < 12) return regions;

        byte[] gray = new byte[sw * sh];
        int stride = width * 4;

        for (int y = 0; y < sh; y++)
        {
            int srcRow = (y * scale) * stride;
            int dstRow = y * sw;
            for (int x = 0; x < sw; x++)
            {
                int idx = srcRow + (x * scale) * 4;
                gray[dstRow + x] = (byte)((bgra[idx] * 29 + bgra[idx + 1] * 150 + bgra[idx + 2] * 77) >> 8);
            }
        }

        if (ct.IsCancellationRequested) return regions;

        bool[] edge = new bool[sw * sh];
        const int edgeThreshold = 68;

        for (int y = 1; y < sh - 1; y++)
        {
            int row = y * sw;
            for (int x = 1; x < sw - 1; x++)
            {
                int gx = -gray[(y - 1) * sw + (x - 1)] + gray[(y - 1) * sw + (x + 1)]
                         - 2 * gray[row + (x - 1)] + 2 * gray[row + (x + 1)]
                         - gray[(y + 1) * sw + (x - 1)] + gray[(y + 1) * sw + (x + 1)];

                int gy = -gray[(y - 1) * sw + (x - 1)] - 2 * gray[(y - 1) * sw + x] - gray[(y - 1) * sw + (x + 1)]
                         + gray[(y + 1) * sw + (x - 1)] + 2 * gray[(y + 1) * sw + x] + gray[(y + 1) * sw + (x + 1)];

                if (Math.Abs(gx) + Math.Abs(gy) >= edgeThreshold)
                {
                    edge[row + x] = true;
                }
            }
        }

        bool[] dilated = new bool[sw * sh];
        for (int y = 1; y < sh - 1; y++)
        {
            for (int x = 2; x < sw - 2; x++)
            {
                if (!edge[y * sw + x]) continue;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int r = (y + dy) * sw;
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        dilated[r + x + dx] = true;
                    }
                }
            }
        }

        bool[] visited = new bool[sw * sh];
        var queue = new Queue<int>(256);
        double maxArea = (double)width * height * 0.55;

        for (int y = 0; y < sh; y++)
        {
            if (ct.IsCancellationRequested) break;
            for (int x = 0; x < sw; x++)
            {
                int startIdx = y * sw + x;
                if (!dilated[startIdx] || visited[startIdx]) continue;

                visited[startIdx] = true;
                queue.Enqueue(startIdx);

                int minX = x, maxX = x, minY = y, maxY = y;
                int pixelCount = 0;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int cx = cur % sw;
                    int cy = cur / sw;
                    pixelCount++;

                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    TryEnqueue(cx - 1, cy);
                    TryEnqueue(cx + 1, cy);
                    TryEnqueue(cx, cy - 1);
                    TryEnqueue(cx, cy + 1);
                }

                void TryEnqueue(int nx, int ny)
                {
                    if (nx < 0 || nx >= sw || ny < 0 || ny >= sh) return;
                    int nIdx = ny * sw + nx;
                    if (dilated[nIdx] && !visited[nIdx])
                    {
                        visited[nIdx] = true;
                        queue.Enqueue(nIdx);
                    }
                }

                int rw = (maxX - minX + 1) * scale;
                int rh = (maxY - minY + 1) * scale;
                double area = (double)rw * rh;

                if (rw < 18 || rh < 14 || area > maxArea || pixelCount < 14)
                    continue;

                double aspect = (double)rw / rh;
                string label = aspect is >= 0.75 and <= 1.35 && rw <= 160
                    ? "头像/图标块"
                    : "视觉内容块";

                regions.Add(new DetectedRegion
                {
                    Bounds = new Rect(offsetX + minX * scale, offsetY + minY * scale, rw, rh),
                    Kind = DetectedRegionKind.VisualBlock,
                    Label = label,
                    IsSensitive = false
                });
            }
        }

        return regions;
    }

    private static void AddCrossWordSensitiveRegions(
        IReadOnlyList<OcrWord> words,
        int offsetX,
        int offsetY,
        List<DetectedRegion> results)
    {
        if (words.Count == 0) return;

        var sb = new System.Text.StringBuilder();
        var spans = new List<(int Start, int End, Rect Bounds, string Text)>(words.Count);
        foreach (var w in words)
        {
            var wr = w.BoundingRect;
            if (wr.Width < 4 || wr.Height < 4 || string.IsNullOrWhiteSpace(w.Text))
                continue;
            string token = w.Text.Trim();
            int start = sb.Length;
            sb.Append(token);
            int end = sb.Length;
            var b = new Rect(offsetX + wr.X, offsetY + wr.Y, wr.Width, wr.Height);
            b.Inflate(2, 2);
            spans.Add((start, end, b, token));
        }

        if (spans.Count == 0) return;
        string compact = sb.ToString();

        foreach (var (label, regex) in SensitivePatterns)
        {
            foreach (Match m in regex.Matches(compact))
            {
                if (!m.Success || m.Length == 0) continue;
                int mStart = m.Index;
                int mEnd = m.Index + m.Length;

                Rect union = Rect.Empty;
                foreach (var sp in spans)
                {
                    if (sp.End > mStart && sp.Start < mEnd)
                    {
                        var partBounds = sp.Bounds;
                        int len = Math.Max(1, sp.End - sp.Start);
                        int localStart = Math.Max(0, mStart - sp.Start);
                        int localEnd = Math.Min(len, mEnd - sp.Start);
                        if (localStart > 0 || localEnd < len)
                        {
                            double xLeft = partBounds.Left + partBounds.Width * ((double)localStart / len);
                            double xRight = partBounds.Left + partBounds.Width * ((double)localEnd / len);
                            if (xRight - xLeft >= 6)
                                partBounds = new Rect(xLeft, partBounds.Top, xRight - xLeft, partBounds.Height);
                        }
                        union = union.IsEmpty ? partBounds : Rect.Union(union, partBounds);
                    }
                }

                if (union.IsEmpty) continue;

                bool dup = results.Any(r => r.IsSensitive && ComputeIoU(r.Bounds, union) > 0.78);
                if (!dup)
                {
                    results.Add(new DetectedRegion
                    {
                        Bounds = union,
                        Kind = DetectedRegionKind.SensitiveText,
                        Label = $"敏感信息 · {label}",
                        Text = m.Value,
                        IsSensitive = true
                    });
                }
            }
        }
    }

    private static string? ClassifySensitiveText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var (label, regex) in SensitivePatterns)
        {
            if (regex.IsMatch(text))
                return label;
        }
        return null;
    }

    private static double ComputeIoU(Rect a, Rect b)
    {
        var inter = Rect.Intersect(a, b);
        if (inter.IsEmpty) return 0;
        double interArea = inter.Width * inter.Height;
        double unionArea = a.Width * a.Height + b.Width * b.Height - interArea;
        return unionArea <= 0 ? 0 : interArea / unionArea;
    }

    [GeneratedRegex(@"(?<!\d)1[3-9]\d(?:[-\s]?\d{4}){2}(?!\d)")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<!\d)\d{17}[\dXx](?!\d)")]
    private static partial Regex IdCardRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex IpRegex();

    [GeneratedRegex(@"(?<!\d)\d{16,19}(?!\d)")]
    private static partial Regex BankCardRegex();

    [GeneratedRegex(@"\b(?:sk-(?:proj-)?[A-Za-z0-9_-]{16,}|gh[po]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[A-Za-z0-9-]{16,}|AKIA[0-9A-Z]{16})\b")]
    private static partial Regex TokenRegex();
}
