using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.ClipboardHistory;

/// <summary>
/// 单并发串行图片 OCR 队列：按需从磁盘读取 PNG 并调用 SnapFind 本体 RecognizeAsync，
/// 识别完毕立刻释放字节数组，避免常驻高内存占用。
/// </summary>
public sealed class BackgroundOcrQueue : IDisposable
{
    private const long AutoOcrMaxBytes = 2 * 1024 * 1024; // 自动 OCR 护栏：≤ 2MB

    private readonly IHostServices _host;
    private readonly ClipboardStore _store;
    private readonly Channel<(string EntryId, bool Force)> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    public BackgroundOcrQueue(IHostServices host, ClipboardStore store)
    {
        _host = host;
        _store = store;
        _channel = Channel.CreateUnbounded<(string, bool)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _workerTask = Task.Run(() => ProcessLoopAsync(_cts.Token));
    }

    public void Enqueue(string entryId, bool force = false)
    {
        _channel.Writer.TryWrite((entryId, force));
    }

    /// <summary>
    /// 清洗 OCR 识别文本：兼容 SnapFind v2.5.9 及更早版本中因前置图标偏移产生的行首空格，
    /// 逐行去除首尾空白并压缩连续多余空行，使预览与复制结果左对齐、整洁可读。
    /// </summary>
    public static string NormalizeOcrText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string unified = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = unified.Split('\n');
        var sb = new StringBuilder(unified.Length);
        bool prevBlank = true;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                if (!prevBlank)
                {
                    sb.AppendLine();
                    prevBlank = true;
                }
                continue;
            }

            if (sb.Length > 0)
            {
                sb.AppendLine();
            }
            sb.Append(trimmed);
            prevBlank = false;
        }

        return sb.ToString().Trim();
    }

    private async Task ProcessLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach ((string entryId, bool force) in _channel.Reader.ReadAllAsync(ct))
            {
                await RecognizeEntryAsync(entryId, force, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常卸载
        }
    }

    private async Task RecognizeEntryAsync(string entryId, bool force, CancellationToken ct)
    {
        ClipboardEntry? entry = _store.GetById(entryId);
        if (entry == null || entry.Type != ClipboardItemType.Image || string.IsNullOrEmpty(entry.ImageFileName))
        {
            return;
        }

        if (!force && entry.ImageSizeBytes > AutoOcrMaxBytes)
        {
            _store.UpdateOcrResult(entryId, "", ClipboardOcrStatus.Skipped);
            return;
        }

        if (_host.Commands == null)
        {
            _store.UpdateOcrResult(entryId, "", ClipboardOcrStatus.Failed);
            return;
        }

        string path = _store.GetImagePath(entry.ImageFileName);
        if (!File.Exists(path)) return;

        try
        {
            byte[] rawPng = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            byte[] ocrPng = PrepareOcrPngBytes(rawPng);
            string recognized = await _host.Commands.RecognizeAsync(ocrPng, ct).ConfigureAwait(false);
            _store.UpdateOcrResult(entryId, NormalizeOcrText(recognized), ClipboardOcrStatus.Done);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _host.Log($"[ClipboardHistory] OCR 失败 ({entryId}): {ex.Message}", LogLevel.Warn);
            _store.UpdateOcrResult(entryId, "", ClipboardOcrStatus.Failed);
        }
    }

    /// <summary>
    /// 预处理送往 OCR 引擎的 PNG：无论输入为何种像素格式（含 Bgr32、Bgra32、Pbgra32、索引色等），
    /// 统一在内存中转换为纯白底（#FFFFFF）的 24 位 RGB（PixelFormats.Bgr24）96 DPI PNG；
    /// 全零 Alpha 的虚假透明图保留原始 RGB 像素，不修改磁盘原图。
    /// </summary>
    public static byte[] PrepareOcrPngBytes(byte[] rawPng)
    {
        if (rawPng == null || rawPng.Length == 0) return Array.Empty<byte>();

        try
        {
            using var inMs = new MemoryStream(rawPng, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(inMs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return rawPng;

            BitmapFrame frame = decoder.Frames[0];
            int width = frame.PixelWidth;
            int height = frame.PixelHeight;
            if (width <= 0 || height <= 0) return rawPng;

            PixelFormat fmt = frame.Format;
            bool hasNoAlpha =
                frame.Palette == null &&
                (fmt == PixelFormats.Bgr32 ||
                 fmt == PixelFormats.Bgr24 ||
                 fmt == PixelFormats.Rgb24 ||
                 fmt == PixelFormats.Gray8 ||
                 fmt == PixelFormats.Gray16 ||
                 fmt == PixelFormats.Bgr555 ||
                 fmt == PixelFormats.Bgr565);

            if (hasNoAlpha)
            {
                BitmapSource bgr24 = fmt == PixelFormats.Bgr24
                    ? frame
                    : new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
                int bgrStride = width * 3;
                byte[] bgrPixels = new byte[bgrStride * height];
                bgr24.CopyPixels(bgrPixels, bgrStride, 0);
                return EncodeBgr24Png(width, height, bgrPixels, bgrStride);
            }

            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            bool skipComposite = false;

            if (fmt == PixelFormats.Bgra32 || fmt == PixelFormats.Pbgra32)
            {
                frame.CopyPixels(pixels, stride, 0);
                if (ClipboardMonitor.HasAllZeroAlpha(pixels))
                {
                    skipComposite = true;
                }
                else if (fmt == PixelFormats.Pbgra32)
                {
                    var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                    bgra.CopyPixels(pixels, stride, 0);
                }
            }
            else
            {
                var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                bgra.CopyPixels(pixels, stride, 0);
                if (ClipboardMonitor.HasAllZeroAlpha(pixels))
                {
                    skipComposite = true;
                }
            }

            int outStride = width * 3;
            byte[] outPixels = new byte[outStride * height];
            for (int s = 0, d = 0; s < pixels.Length; s += 4, d += 3)
            {
                if (skipComposite)
                {
                    outPixels[d] = pixels[s];
                    outPixels[d + 1] = pixels[s + 1];
                    outPixels[d + 2] = pixels[s + 2];
                    continue;
                }

                byte a = pixels[s + 3];
                if (a == 255)
                {
                    outPixels[d] = pixels[s];
                    outPixels[d + 1] = pixels[s + 1];
                    outPixels[d + 2] = pixels[s + 2];
                }
                else if (a == 0)
                {
                    outPixels[d] = 255;
                    outPixels[d + 1] = 255;
                    outPixels[d + 2] = 255;
                }
                else
                {
                    int invA = 255 - a;
                    outPixels[d] = (byte)((pixels[s] * a + 255 * invA) / 255);
                    outPixels[d + 1] = (byte)((pixels[s + 1] * a + 255 * invA) / 255);
                    outPixels[d + 2] = (byte)((pixels[s + 2] * a + 255 * invA) / 255);
                }
            }

            return EncodeBgr24Png(width, height, outPixels, outStride);
        }
        catch
        {
            return rawPng;
        }
    }

    private static byte[] EncodeBgr24Png(int width, int height, byte[] pixels, int stride)
    {
        BitmapSource opaque = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        opaque.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(opaque));
        using var outMs = new MemoryStream();
        encoder.Save(outMs);
        return outMs.ToArray();
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();
        try { _workerTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts.Dispose();
    }
}
