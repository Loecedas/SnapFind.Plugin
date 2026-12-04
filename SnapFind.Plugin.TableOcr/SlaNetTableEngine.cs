using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 基于 <c>slanet-plus.onnx</c> 的表格结构识别引擎：
/// 1. 复用宿主自带的 <c>onnxruntime.dll</c> 原生库；
/// 2. 模型输出 HTML 结构序列 + 单元格预测包围盒；
/// 3. 将宿主识别出的 <see cref="OcrTextBlock"/> 精确落入对应单元格（支持合并单元格展开）。
/// </summary>
internal sealed class SlaNetTableEngine : IDisposable
{
    private const int CanvasSize = 488;
    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };
    private static bool _resolverInstalled;

    private readonly object _lock = new();
    private InferenceSession? _session;
    private string? _loadedModelPath;
    private string[] _tokens = Array.Empty<string>();

    static SlaNetTableEngine()
    {
        EnsureNativeResolver();
    }

    private static void EnsureNativeResolver()
    {
        if (_resolverInstalled) return;
        _resolverInstalled = true;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (libraryName, assembly, searchPath) =>
            {
                if (libraryName.Equals("onnxruntime", StringComparison.OrdinalIgnoreCase))
                {
                    string hostRapid = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "libs", "rapid", "onnxruntime.dll");
                    if (File.Exists(hostRapid) && NativeLibrary.TryLoad(hostRapid, out IntPtr handle))
                    {
                        return handle;
                    }
                }
                return IntPtr.Zero;
            });
        }
        catch
        {
            // 若默认解析器已注册或宿主已预加载 onnxruntime，忽略即可
        }
    }

    public void WarmUp(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath)) return;
        _ = GetOrLoadSession(modelPath);
    }

    public List<List<string>>? TryReconstruct(
        string modelPath,
        byte[] pngImage,
        IReadOnlyList<OcrTextBlock> blocks)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath)) return null;
        if (pngImage == null || pngImage.Length == 0 || blocks == null || blocks.Count == 0) return null;

        InferenceSession session = GetOrLoadSession(modelPath);
        string inputName = session.InputMetadata.Keys.First();

        (DenseTensor<float> tensor, double scale, int origW, int origH) = PreprocessPng(pngImage);
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });

        Tensor<float>? locTensor = null;
        Tensor<float>? probTensor = null;
        foreach (DisposableNamedOnnxValue item in results)
        {
            var t = item.AsTensor<float>();
            if (t.Dimensions.Length == 3 && t.Dimensions[2] == 8) locTensor = t;
            else if (t.Dimensions.Length == 3 && t.Dimensions[2] > 8) probTensor = t;
        }

        if (locTensor == null || probTensor == null) return null;

        List<PredictedCell> cells = DecodeStructure(locTensor, probTensor, scale, origW, origH);
        if (cells.Count == 0) return null;

        return MapBlocksToMatrix(cells, blocks);
    }

    private InferenceSession GetOrLoadSession(string modelPath)
    {
        lock (_lock)
        {
            if (_session != null && string.Equals(_loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
            {
                return _session;
            }

            _session?.Dispose();
            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                InterOpNumThreads = 1
            };
            var session = new InferenceSession(modelPath, opts);
            _tokens = BuildTokenTable(session);
            _session = session;
            _loadedModelPath = modelPath;
            return session;
        }
    }

    private static string[] BuildTokenTable(InferenceSession session)
    {
        var list = new List<string> { "sos" };
        if (session.ModelMetadata.CustomMetadataMap.TryGetValue("character", out string? raw) && !string.IsNullOrEmpty(raw))
        {
            string[] lines = raw.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            list.AddRange(lines);
        }
        list.Add("eos");
        return list.ToArray();
    }

    private static (DenseTensor<float> Tensor, double Scale, int OrigW, int OrigH) PreprocessPng(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes);
        var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource src = decoder.Frames[0];
        int origW = src.PixelWidth;
        int origH = src.PixelHeight;

        double scale = (double)CanvasSize / Math.Max(1, Math.Max(origW, origH));
        int newW = Math.Clamp((int)Math.Round(origW * scale), 1, CanvasSize);
        int newH = Math.Clamp((int)Math.Round(origH * scale), 1, CanvasSize);

        BitmapSource resized = Math.Abs(scale - 1.0) > 1e-3
            ? new TransformedBitmap(src, new ScaleTransform((double)newW / origW, (double)newH / origH))
            : src;

        if (resized.Format != PixelFormats.Bgra32)
        {
            resized = new FormatConvertedBitmap(resized, PixelFormats.Bgra32, null, 0);
        }

        int stride = newW * 4;
        byte[] pixels = new byte[stride * newH];
        resized.CopyPixels(pixels, stride, 0);

        var tensor = new DenseTensor<float>(new[] { 1, 3, CanvasSize, CanvasSize });
        int plane = CanvasSize * CanvasSize;
        Span<float> dst = tensor.Buffer.Span;

        for (int y = 0; y < newH; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * CanvasSize;
            for (int x = 0; x < newW; x++)
            {
                int si = srcRow + x * 4;
                // Bgra32 -> RGB + ImageNet 归一化
                float r = pixels[si + 2] / 255f;
                float g = pixels[si + 1] / 255f;
                float b = pixels[si] / 255f;

                int idx = dstRow + x;
                dst[idx] = (r - Mean[0]) / Std[0];
                dst[plane + idx] = (g - Mean[1]) / Std[1];
                dst[2 * plane + idx] = (b - Mean[2]) / Std[2];
            }
        }

        return (tensor, scale, origW, origH);
    }

    private List<PredictedCell> DecodeStructure(
        Tensor<float> locTensor,
        Tensor<float> probTensor,
        double scale,
        int origW,
        int origH)
    {
        int steps = probTensor.Dimensions[1];
        int vocab = probTensor.Dimensions[2];
        var cells = new List<PredictedCell>();

        var occupied = new HashSet<(int R, int C)>();
        int curRow = -1;
        int curCol = 0;
        int pendingRowSpan = 1;
        int pendingColSpan = 1;
        bool inTdOpen = false;

        for (int t = 0; t < steps; t++)
        {
            int bestIdx = 0;
            float bestVal = float.NegativeInfinity;
            for (int k = 0; k < vocab; k++)
            {
                float v = probTensor[0, t, k];
                if (v > bestVal)
                {
                    bestVal = v;
                    bestIdx = k;
                }
            }

            string token = bestIdx < _tokens.Length ? _tokens[bestIdx] : "";
            if (token == "eos") break;
            if (token == "sos") continue;

            if (token == "<tr>")
            {
                curRow++;
                curCol = 0;
                inTdOpen = false;
                continue;
            }

            if (token == "<td></td>")
            {
                if (curRow < 0) curRow = 0;
                while (occupied.Contains((curRow, curCol))) curCol++;
                Rect box = ExtractBox(locTensor, t, scale, origW, origH);
                cells.Add(new PredictedCell(curRow, curCol, 1, 1, box));
                occupied.Add((curRow, curCol));
                curCol++;
                inTdOpen = false;
            }
            else if (token == "<td")
            {
                if (curRow < 0) curRow = 0;
                pendingRowSpan = 1;
                pendingColSpan = 1;
                inTdOpen = true;
            }
            else if (inTdOpen && token.Contains("rowspan="))
            {
                pendingRowSpan = ParseSpan(token, 1);
            }
            else if (inTdOpen && token.Contains("colspan="))
            {
                pendingColSpan = ParseSpan(token, 1);
            }
            else if (inTdOpen && token == ">")
            {
                while (occupied.Contains((curRow, curCol))) curCol++;
                Rect box = ExtractBox(locTensor, t, scale, origW, origH);
                cells.Add(new PredictedCell(curRow, curCol, pendingRowSpan, pendingColSpan, box));
                for (int dr = 0; dr < pendingRowSpan; dr++)
                {
                    for (int dc = 0; dc < pendingColSpan; dc++)
                    {
                        occupied.Add((curRow + dr, curCol + dc));
                    }
                }
                curCol += pendingColSpan;
                inTdOpen = false;
            }
        }

        return cells;
    }

    private static Rect ExtractBox(Tensor<float> loc, int t, double scale, int origW, int origH)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        double inv = CanvasSize / Math.Max(1e-6, scale);

        for (int p = 0; p < 4; p++)
        {
            double x = Math.Clamp(loc[0, t, p * 2] * inv, 0, origW);
            double y = Math.Clamp(loc[0, t, p * 2 + 1] * inv, 0, origH);
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        return new Rect(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));
    }

    private static int ParseSpan(string token, int fallback)
    {
        Match m = Regex.Match(token, @"\d+");
        return m.Success && int.TryParse(m.Value, out int v) && v > 0 ? v : fallback;
    }

    private static List<List<string>> MapBlocksToMatrix(List<PredictedCell> cells, IReadOnlyList<OcrTextBlock> blocks)
    {
        int rowCount = cells.Max(c => c.Row + c.RowSpan);
        int colCount = cells.Max(c => c.Col + c.ColSpan);

        var cellBuckets = new List<OcrTextBlock>[cells.Count];
        for (int i = 0; i < cells.Count; i++) cellBuckets[i] = new List<OcrTextBlock>();

        foreach (OcrTextBlock b in blocks)
        {
            if (string.IsNullOrWhiteSpace(b.Text)) continue;
            var bRect = new Rect(b.X, b.Y, Math.Max(1.0, b.Width), Math.Max(1.0, b.Height));
            var bCenter = new Point(b.X + b.Width / 2.0, b.Y + b.Height / 2.0);

            int bestCell = -1;
            double bestScore = -1;

            for (int i = 0; i < cells.Count; i++)
            {
                Rect cRect = cells[i].Box;
                Rect inter = Rect.Intersect(bRect, cRect);
                double interArea = inter.IsEmpty ? 0 : inter.Width * inter.Height;
                if (interArea > bestScore)
                {
                    bestScore = interArea;
                    bestCell = i;
                }
            }

            if (bestCell < 0 || bestScore <= 0)
            {
                double minDist = double.MaxValue;
                for (int i = 0; i < cells.Count; i++)
                {
                    Rect c = cells[i].Box;
                    double cx = c.X + c.Width / 2.0;
                    double cy = c.Y + c.Height / 2.0;
                    double d = Math.Pow(bCenter.X - cx, 2) + Math.Pow(bCenter.Y - cy, 2);
                    if (d < minDist)
                    {
                        minDist = d;
                        bestCell = i;
                    }
                }
            }

            if (bestCell >= 0) cellBuckets[bestCell].Add(b);
        }

        var matrix = new List<List<string>>(rowCount);
        for (int r = 0; r < rowCount; r++)
        {
            var row = new List<string>(colCount);
            for (int c = 0; c < colCount; c++) row.Add("");
            matrix.Add(row);
        }

        for (int i = 0; i < cells.Count; i++)
        {
            List<OcrTextBlock> items = cellBuckets[i];
            if (items.Count == 0) continue;

            // 单元格内部按从上到下、从左到右拼接（支持单格内多行自动拼合）
            string text = string.Join(" ", items
                .OrderBy(x => Math.Round(x.Y / 8.0))
                .ThenBy(x => x.X)
                .Select(x => x.Text.Trim()));
            matrix[cells[i].Row][cells[i].Col] = text;
        }

        return matrix;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _session?.Dispose();
            _session = null;
            _loadedModelPath = null;
        }
    }

    private sealed record PredictedCell(int Row, int Col, int RowSpan, int ColSpan, Rect Box);
}
