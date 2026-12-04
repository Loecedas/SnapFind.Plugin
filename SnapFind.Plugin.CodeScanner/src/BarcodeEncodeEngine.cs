using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace SnapFind.Plugin.CodeScanner;

public static class BarcodeEncodeEngine
{
    public static BitmapSource GenerateQrCodeBitmap(string content, int sizePx = 320, string ecLevelCode = "M")
    {
        if (string.IsNullOrWhiteSpace(content))
            content = " ";
        else if (content.Length > 1000)
            content = content[..1000];

        ErrorCorrectionLevel ecLevel = ecLevelCode.ToUpperInvariant() switch
        {
            "L" => ErrorCorrectionLevel.L,
            "Q" => ErrorCorrectionLevel.Q,
            "H" => ErrorCorrectionLevel.H,
            _ => ErrorCorrectionLevel.M
        };

        var writer = new QRCodeWriter();
        BitMatrix matrix;
        try
        {
            matrix = EncodeMatrix(writer, content, sizePx, ecLevel);
        }
        catch
        {
            // 溢出时降级 L 容错并截断重试
            string fallback = content.Length > 400 ? content[..400] : content;
            matrix = EncodeMatrix(writer, fallback, sizePx, ErrorCorrectionLevel.L);
        }

        int w = matrix.Width;
        int h = matrix.Height;
        int stride = w * 4;
        byte[] bgra = new byte[stride * h];

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                bool dark = matrix[x, y];
                byte val = dark ? (byte)0x00 : (byte)0xFF;
                int idx = row + x * 4;
                bgra[idx] = val;
                bgra[idx + 1] = val;
                bgra[idx + 2] = val;
                bgra[idx + 3] = 0xFF;
            }
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
        bmp.Freeze();
        return bmp;
    }

    private static BitMatrix EncodeMatrix(QRCodeWriter writer, string content, int sizePx, ErrorCorrectionLevel ecLevel)
    {
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.CHARACTER_SET] = "UTF-8",
            [EncodeHintType.ERROR_CORRECTION] = ecLevel,
            [EncodeHintType.MARGIN] = 4
        };
        return writer.encode(content, BarcodeFormat.QR_CODE, sizePx, sizePx, hints);
    }
}
