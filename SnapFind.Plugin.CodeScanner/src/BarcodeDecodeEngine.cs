using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.Multi;

namespace SnapFind.Plugin.CodeScanner;

public static class BarcodeDecodeEngine
{
    private static readonly IList<BarcodeFormat> SupportedFormats = new List<BarcodeFormat>
    {
        BarcodeFormat.QR_CODE,
        BarcodeFormat.DATA_MATRIX,
        BarcodeFormat.AZTEC,
        BarcodeFormat.PDF_417,
        BarcodeFormat.EAN_13,
        BarcodeFormat.EAN_8,
        BarcodeFormat.UPC_A,
        BarcodeFormat.UPC_E,
        BarcodeFormat.CODE_128,
        BarcodeFormat.CODE_39,
        BarcodeFormat.CODE_93,
        BarcodeFormat.ITF,
        BarcodeFormat.CODABAR
    };

    public static IReadOnlyList<DecodedBarcode> DecodePng(byte[] pngBytes, bool enableEnhancement, CancellationToken ct)
    {
        if (pngBytes == null || pngBytes.Length == 0 || ct.IsCancellationRequested)
            return Array.Empty<DecodedBarcode>();

        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return Array.Empty<DecodedBarcode>();
            return DecodeBitmapSource(decoder.Frames[0], enableEnhancement, ct);
        }
        catch
        {
            return Array.Empty<DecodedBarcode>();
        }
    }

    private const int FastDownscaleMaxSide = 1600;

    public static IReadOnlyList<DecodedBarcode> DecodeBitmapSource(BitmapSource source, bool enableEnhancement, CancellationToken ct)
    {
        if (source == null || source.PixelWidth <= 0 || source.PixelHeight <= 0 || ct.IsCancellationRequested)
            return Array.Empty<DecodedBarcode>();

        // 大图优先降采样快速解码（大幅减少 ZXing 内部 BitMatrix 内存分配与耗时）；
        // 若未命中则无缝回退到原图完整解码，保证极小二维码召回率不打折扣。
        int maxSide = Math.Max(source.PixelWidth, source.PixelHeight);
        if (maxSide > FastDownscaleMaxSide)
        {
            double scale = (double)FastDownscaleMaxSide / maxSide;
            var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            scaled.Freeze();
            var fastHits = DecodeBitmapSourceCore(scaled, enableEnhancement, ct);
            if (fastHits.Count > 0 || ct.IsCancellationRequested)
                return fastHits;
        }

        return DecodeBitmapSourceCore(source, enableEnhancement, ct);
    }

    private static IReadOnlyList<DecodedBarcode> DecodeBitmapSourceCore(BitmapSource source, bool enableEnhancement, CancellationToken ct)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        int totalBytes = stride * h;
        int lumTotal = w * h;
        byte[] pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
        byte[] lum = System.Buffers.ArrayPool<byte>.Shared.Rent(lumTotal);
        try
        {
            try
            {
                bgra.CopyPixels(pixels, stride, 0);
                ExtractLuminance(pixels, lum, lumTotal);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
            }

            // Stage 1: Standard luminance decode
            var hits = DecodeLuminance(lum, w, h);
            if (hits.Count > 0 || !enableEnhancement || ct.IsCancellationRequested)
                return hits;

            // Stage 2: Inverted luminance (dark mode white-on-black QR/barcodes)
            byte[] inverted = System.Buffers.ArrayPool<byte>.Shared.Rent(lumTotal);
            try
            {
                InvertLuminance(lum, inverted, lumTotal);
                hits = DecodeLuminance(inverted, w, h);
                if (hits.Count > 0 || ct.IsCancellationRequested)
                    return hits;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(inverted);
            }

            // Stage 3: 2x nearest-neighbor upscale with contrast stretch for tiny codes
            if (w <= 480 || h <= 480)
            {
                int upW = w * 2;
                int upH = h * 2;
                int upTotal = upW * upH;
                byte[] upscaled = System.Buffers.ArrayPool<byte>.Shared.Rent(upTotal);
                byte[] upscaledInv = System.Buffers.ArrayPool<byte>.Shared.Rent(upTotal);
                try
                {
                    Upscale2xWithContrast(lum, w, h, upscaled);
                    hits = DecodeLuminance(upscaled, upW, upH);
                    if (hits.Count > 0 || ct.IsCancellationRequested)
                        return hits;

                    InvertLuminance(upscaled, upscaledInv, upTotal);
                    hits = DecodeLuminance(upscaledInv, upW, upH);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(upscaled);
                    System.Buffers.ArrayPool<byte>.Shared.Return(upscaledInv);
                }
            }

            return hits;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(lum);
        }
    }

    private static List<DecodedBarcode> DecodeLuminance(byte[] lum, int width, int height)
    {
        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.CHARACTER_SET] = "UTF-8",
            [DecodeHintType.POSSIBLE_FORMATS] = SupportedFormats
        };

        var source = new GrayLuminanceSource(lum, width, height);
        var binary = new BinaryBitmap(new HybridBinarizer(source));
        var baseReader = new MultiFormatReader();
        var multiReader = new GenericMultipleBarcodeReader(baseReader);

        Result[]? results = null;
        try
        {
            results = multiReader.decodeMultiple(binary, hints);
        }
        catch { }

        if (results == null || results.Length == 0)
        {
            try
            {
                var single = baseReader.decode(binary, hints);
                if (single != null) results = new[] { single };
            }
            catch { }
        }

        if (results == null || results.Length == 0)
        {
            try
            {
                var globalBinary = new BinaryBitmap(new GlobalHistogramBinarizer(source));
                var single = baseReader.decode(globalBinary, hints);
                if (single != null) results = new[] { single };
            }
            catch { }
        }

        if (results == null || results.Length == 0)
            return new List<DecodedBarcode>();

        return results
            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Text))
            .Select(r =>
            {
                double x = 0, y = 0;
                if (r.ResultPoints != null && r.ResultPoints.Length > 0)
                {
                    x = r.ResultPoints.Where(p => p != null).DefaultIfEmpty().Average(p => p?.X ?? 0);
                    y = r.ResultPoints.Where(p => p != null).DefaultIfEmpty().Average(p => p?.Y ?? 0);
                }
                return new DecodedBarcode(r.BarcodeFormat.ToString(), r.Text.Trim(), y, x);
            })
            .OrderBy(b => (int)(b.SortY / 24.0))
            .ThenBy(b => b.SortX)
            .GroupBy(b => b.RawText, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }

    private static void ExtractLuminance(byte[] bgra, byte[] lum, int total)
    {
        for (int i = 0, p = 0; i < total; i++, p += 4)
        {
            int b = bgra[p];
            int g = bgra[p + 1];
            int r = bgra[p + 2];
            lum[i] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
        }
    }

    private static void InvertLuminance(byte[] lum, byte[] inv, int total)
    {
        for (int i = 0; i < total; i++)
            inv[i] = (byte)(255 - lum[i]);
    }

    private static void Upscale2xWithContrast(byte[] lum, int w, int h, byte[] dst)
    {
        int total = w * h;
        byte min = 255, max = 0;
        for (int i = 0; i < total; i++)
        {
            byte v = lum[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
        int range = Math.Max(1, max - min);

        int upW = w * 2;

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * w;
            int dstRow0 = (y * 2) * upW;
            int dstRow1 = dstRow0 + upW;
            for (int x = 0; x < w; x++)
            {
                byte stretched = range < 220
                    ? (byte)Math.Clamp((lum[srcRow + x] - min) * 255 / range, 0, 255)
                    : lum[srcRow + x];
                int dx = x * 2;
                dst[dstRow0 + dx] = stretched;
                dst[dstRow0 + dx + 1] = stretched;
                dst[dstRow1 + dx] = stretched;
                dst[dstRow1 + dx + 1] = stretched;
            }
        }
    }

    private sealed class GrayLuminanceSource : LuminanceSource
    {
        private readonly byte[] _luminances;

        public GrayLuminanceSource(byte[] luminances, int width, int height)
            : base(width, height)
        {
            _luminances = luminances;
        }

        public override byte[] Matrix => _luminances;

        public override byte[] getRow(int y, byte[] row)
        {
            if (y < 0 || y >= Height)
                throw new ArgumentOutOfRangeException(nameof(y));

            int width = Width;
            if (row == null || row.Length < width)
                row = new byte[width];

            Buffer.BlockCopy(_luminances, y * width, row, 0, width);
            return row;
        }
    }
}
