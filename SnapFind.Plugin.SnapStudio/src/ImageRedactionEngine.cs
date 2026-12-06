using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapFind.Plugin.SnapStudio;

public enum AnnotationTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Highlighter,
    Text,
    StepNumber,
    Mosaic,
    GaussianBlur,
    SolidBlock
}

public enum RedactionKind
{
    Mosaic,
    GaussianBlur,
    SolidBlock
}

public class AnnotationItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public AnnotationTool Tool { get; set; }
    public Color StrokeColor { get; set; } = Color.FromRgb(0xFF, 0x3B, 0x30);
    public double StrokeThickness { get; set; } = 3.0;
    public bool IsFilled { get; set; }
    public bool DrawLightBorder { get; set; } = true;

    public Point StartPoint { get; set; }

    public Point EndPoint { get; set; }

    public List<Point> Points { get; set; } = new();

    public string Text { get; set; } = string.Empty;

    public double FontSize { get; set; } = 18.0;

    public double TextBoxWidth { get; set; }

    public bool TextHasBackground { get; set; }

    public int StepIndex { get; set; } = 1;

    public int RedactionStrength { get; set; } = 12;

    public bool IsRegionRedaction { get; set; }

    public string? DetectedLabel { get; set; }

    public Rect GetNormalizedRect()
    {
        double x = Math.Min(StartPoint.X, EndPoint.X);
        double y = Math.Min(StartPoint.Y, EndPoint.Y);
        double w = Math.Abs(EndPoint.X - StartPoint.X);
        double h = Math.Abs(EndPoint.Y - StartPoint.Y);
        return new Rect(x, y, w, h);
    }
}

public static class ImageRedactionEngine
{
    public static BitmapSource RenderFinalImage(
        BitmapSource fullScreenBitmap,
        Rect cropRectPixels,
        IReadOnlyList<AnnotationItem> annotations)
    {
        int x = Math.Clamp((int)Math.Floor(cropRectPixels.X), 0, fullScreenBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Floor(cropRectPixels.Y), 0, fullScreenBitmap.PixelHeight - 1);
        int w = Math.Clamp((int)Math.Ceiling(cropRectPixels.Width), 1, fullScreenBitmap.PixelWidth - x);
        int h = Math.Clamp((int)Math.Ceiling(cropRectPixels.Height), 1, fullScreenBitmap.PixelHeight - y);

        var cropped = new CroppedBitmap(fullScreenBitmap, new Int32Rect(x, y, w, h));
        int stride = w * 4;
        byte[] buffer = new byte[stride * h];
        cropped.CopyPixels(buffer, stride, 0);

        foreach (var item in annotations)
        {
            if (item.Tool == AnnotationTool.Mosaic)
            {
                ApplyRedactionItem(buffer, w, h, x, y, item, RedactionKind.Mosaic);
            }
            else if (item.Tool == AnnotationTool.GaussianBlur)
            {
                ApplyRedactionItem(buffer, w, h, x, y, item, RedactionKind.GaussianBlur);
            }
            else if (item.Tool == AnnotationTool.SolidBlock)
            {
                ApplyRedactionItem(buffer, w, h, x, y, item, RedactionKind.SolidBlock);
            }
        }

        var redactedBase = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buffer, stride);
        redactedBase.Freeze();

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(redactedBase, new Rect(0, 0, w, h));

            foreach (var item in annotations)
            {
                if (item.Tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur or AnnotationTool.SolidBlock or AnnotationTool.None)
                    continue;

                DrawVectorAnnotation(dc, item, x, y);
            }
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    public static BitmapSource BuildRedactedOverlayBitmap(
        BitmapSource fullScreenBitmap,
        Rect selectionRect,
        IReadOnlyList<AnnotationItem> annotations)
    {
        int x = Math.Clamp((int)Math.Floor(selectionRect.X), 0, fullScreenBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Floor(selectionRect.Y), 0, fullScreenBitmap.PixelHeight - 1);
        int w = Math.Clamp((int)Math.Ceiling(selectionRect.Width), 1, fullScreenBitmap.PixelWidth - x);
        int h = Math.Clamp((int)Math.Ceiling(selectionRect.Height), 1, fullScreenBitmap.PixelHeight - y);

        var cropped = new CroppedBitmap(fullScreenBitmap, new Int32Rect(x, y, w, h));
        int stride = w * 4;
        byte[] buffer = new byte[stride * h];
        cropped.CopyPixels(buffer, stride, 0);

        foreach (var item in annotations)
        {
            if (item.Tool == AnnotationTool.Mosaic)
                ApplyRedactionItem(buffer, w, h, x, y, item, RedactionKind.Mosaic);
            else if (item.Tool == AnnotationTool.GaussianBlur)
                ApplyRedactionItem(buffer, w, h, x, y, item, RedactionKind.GaussianBlur);
            else if (item.Tool == AnnotationTool.SolidBlock)
                ApplyRedactionItem(buffer, w, h, x, y, item, RedactionKind.SolidBlock);
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buffer, stride);
        bmp.Freeze();
        return bmp;
    }

    private static void ApplyRedactionItem(
        byte[] buffer,
        int width,
        int height,
        int offsetX,
        int offsetY,
        AnnotationItem item,
        RedactionKind kind)
    {
        var rect = item.GetNormalizedRect();
        int rx = (int)Math.Floor(rect.X) - offsetX;
        int ry = (int)Math.Floor(rect.Y) - offsetY;
        int rw = (int)Math.Ceiling(rect.Width);
        int rh = (int)Math.Ceiling(rect.Height);

        if (rw <= 0 || rh <= 0) return;

        if (kind == RedactionKind.Mosaic)
            ApplyMosaicRect(buffer, width, height, rx, ry, rw, rh, Math.Clamp(item.RedactionStrength, 4, 48));
        else if (kind == RedactionKind.GaussianBlur)
            ApplyGaussianBlurRect(buffer, width, height, rx, ry, rw, rh, Math.Clamp(item.RedactionStrength, 2, 30));
        else
            ApplySolidBlockRect(buffer, width, height, rx, ry, rw, rh, item.StrokeColor, item.DrawLightBorder);
    }

    public static void ApplySolidBlockRect(
        byte[] bgra,
        int imgW,
        int imgH,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        Color fillColor,
        bool drawLightBorder = true)
    {
        int x0 = Math.Clamp(rectX, 0, imgW);
        int y0 = Math.Clamp(rectY, 0, imgH);
        int x1 = Math.Clamp(rectX + rectW, 0, imgW);
        int y1 = Math.Clamp(rectY + rectH, 0, imgH);
        if (x1 <= x0 || y1 <= y0) return;

        double lum = (0.299 * fillColor.R + 0.587 * fillColor.G + 0.114 * fillColor.B) / 255.0;
        bool needBorder = drawLightBorder && lum > 0.72 && (x1 - x0) >= 6 && (y1 - y0) >= 6;
        byte brR = (byte)Math.Max(0, fillColor.R - 48);
        byte brG = (byte)Math.Max(0, fillColor.G - 48);
        byte brB = (byte)Math.Max(0, fillColor.B - 48);

        int stride = imgW * 4;
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            bool isEdgeY = needBorder && (y == y0 || y == y1 - 1);
            for (int x = x0; x < x1; x++)
            {
                int idx = row + x * 4;
                if (isEdgeY || (needBorder && (x == x0 || x == x1 - 1)))
                {
                    bgra[idx] = brB;
                    bgra[idx + 1] = brG;
                    bgra[idx + 2] = brR;
                }
                else
                {
                    bgra[idx] = fillColor.B;
                    bgra[idx + 1] = fillColor.G;
                    bgra[idx + 2] = fillColor.R;
                }
                bgra[idx + 3] = 255;
            }
        }
    }

    public static void ApplyMosaicRect(
        byte[] bgra,
        int imgW,
        int imgH,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        int blockSize)
    {
        int x0 = Math.Clamp(rectX, 0, imgW);
        int y0 = Math.Clamp(rectY, 0, imgH);
        int x1 = Math.Clamp(rectX + rectW, 0, imgW);
        int y1 = Math.Clamp(rectY + rectH, 0, imgH);

        if (x1 <= x0 || y1 <= y0) return;

        int stride = imgW * 4;

        for (int by = y0; by < y1; by += blockSize)
        {
            int byEnd = Math.Min(by + blockSize, y1);
            for (int bx = x0; bx < x1; bx += blockSize)
            {
                int bxEnd = Math.Min(bx + blockSize, x1);
                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;

                for (int y = by; y < byEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < bxEnd; x++)
                    {
                        int idx = row + x * 4;
                        sumB += bgra[idx];
                        sumG += bgra[idx + 1];
                        sumR += bgra[idx + 2];
                        count++;
                    }
                }

                if (count == 0) continue;

                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);

                for (int y = by; y < byEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < bxEnd; x++)
                    {
                        int idx = row + x * 4;
                        bgra[idx] = avgB;
                        bgra[idx + 1] = avgG;
                        bgra[idx + 2] = avgR;
                        bgra[idx + 3] = 255;
                    }
                }
            }
        }
    }

    public static void ApplyGaussianBlurRect(
        byte[] bgra,
        int imgW,
        int imgH,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        int radius)
    {
        int x0 = Math.Clamp(rectX, 0, imgW);
        int y0 = Math.Clamp(rectY, 0, imgH);
        int x1 = Math.Clamp(rectX + rectW, 0, imgW);
        int y1 = Math.Clamp(rectY + rectH, 0, imgH);

        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        double sigma = Math.Max(1.0, radius * 0.65);
        int kRadius = Math.Clamp((int)Math.Ceiling(sigma * 2.5), 2, 36);
        double[] kernel = BuildGaussianKernel1D(kRadius, sigma);

        int stride = imgW * 4;
        byte[] temp = new byte[rw * rh * 4];
        byte[] dst = new byte[rw * rh * 4];

        for (int ly = 0; ly < rh; ly++)
        {
            int sy = y0 + ly;
            int srcRow = sy * stride;
            int tmpRow = ly * rw * 4;

            for (int lx = 0; lx < rw; lx++)
            {
                int sx = x0 + lx;
                double b = 0, g = 0, r = 0;

                for (int k = -kRadius; k <= kRadius; k++)
                {
                    int sampleX = Math.Clamp(sx + k, 0, imgW - 1);
                    double w = kernel[k + kRadius];
                    int idx = srcRow + sampleX * 4;
                    b += bgra[idx] * w;
                    g += bgra[idx + 1] * w;
                    r += bgra[idx + 2] * w;
                }

                int outIdx = tmpRow + lx * 4;
                temp[outIdx] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
                temp[outIdx + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                temp[outIdx + 2] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
                temp[outIdx + 3] = 255;
            }
        }

        for (int ly = 0; ly < rh; ly++)
        {
            int dstRow = ly * rw * 4;
            for (int lx = 0; lx < rw; lx++)
            {
                double b = 0, g = 0, r = 0;

                for (int k = -kRadius; k <= kRadius; k++)
                {
                    int sampleY = Math.Clamp(ly + k, 0, rh - 1);
                    double w = kernel[k + kRadius];
                    int idx = (sampleY * rw + lx) * 4;
                    b += temp[idx] * w;
                    g += temp[idx + 1] * w;
                    r += temp[idx + 2] * w;
                }

                int outIdx = dstRow + lx * 4;
                dst[outIdx] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
                dst[outIdx + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                dst[outIdx + 2] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
                dst[outIdx + 3] = 255;
            }
        }

        for (int ly = 0; ly < rh; ly++)
        {
            Buffer.BlockCopy(dst, ly * rw * 4, bgra, (y0 + ly) * stride + x0 * 4, rw * 4);
        }
    }

    private static double[] BuildGaussianKernel1D(int radius, double sigma)
    {
        int size = radius * 2 + 1;
        double[] kernel = new double[size];
        double twoSigmaSq = 2.0 * sigma * sigma;
        double sum = 0;

        for (int i = -radius; i <= radius; i++)
        {
            double val = Math.Exp(-(i * i) / twoSigmaSq);
            kernel[i + radius] = val;
            sum += val;
        }

        for (int i = 0; i < size; i++)
        {
            kernel[i] /= sum;
        }

        return kernel;
    }


    private static readonly Typeface AnnotationTextTypeface = new(
        new FontFamily("Microsoft YaHei UI, Segoe UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly Typeface StepNumberTypeface = new(
        new FontFamily("Segoe UI"),
        FontStyles.Normal,
        FontWeights.Bold,
        FontStretches.Normal);

    private static FormattedText CreateTextFormattedText(AnnotationItem item, Brush brush)
    {
        var ft = new FormattedText(
            item.Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            AnnotationTextTypeface,
            item.FontSize,
            brush,
            1.0);
        if (item.TextBoxWidth > 0)
        {
            ft.MaxTextWidth = item.TextBoxWidth;
        }
        return ft;
    }

    public static Rect MeasureTextAnnotationBounds(AnnotationItem item)
    {
        if (item.Tool != AnnotationTool.Text || string.IsNullOrWhiteSpace(item.Text))
            return Rect.Empty;

        var ft = CreateTextFormattedText(item, Brushes.Black);
        double contentW = item.TextBoxWidth > 0 ? Math.Max(item.TextBoxWidth, ft.Width) : ft.Width;
        double padX = item.TextHasBackground ? 10.0 : 0.0;
        double padY = item.TextHasBackground ? 5.0 : 0.0;
        return new Rect(
            item.StartPoint.X,
            item.StartPoint.Y,
            Math.Max(20, contentW + padX * 2),
            Math.Max(20, ft.Height + padY * 2));
    }

    public static void DrawVectorAnnotation(DrawingContext dc, AnnotationItem item, double offsetX, double offsetY)
    {
        var strokeBrush = new SolidColorBrush(item.StrokeColor);
        strokeBrush.Freeze();
        var pen = new Pen(strokeBrush, item.StrokeThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        switch (item.Tool)
        {
            case AnnotationTool.Rectangle:
            {
                var r = item.GetNormalizedRect();
                r.Offset(-offsetX, -offsetY);
                Brush? fill = item.IsFilled ? strokeBrush : null;
                dc.DrawRoundedRectangle(fill, pen, r, 2, 2);
                break;
            }
            case AnnotationTool.Ellipse:
            {
                var r = item.GetNormalizedRect();
                r.Offset(-offsetX, -offsetY);
                Brush? fill = item.IsFilled ? strokeBrush : null;
                dc.DrawEllipse(fill, pen, new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
                break;
            }
            case AnnotationTool.Arrow:
            {
                var p1 = new Point(item.StartPoint.X - offsetX, item.StartPoint.Y - offsetY);
                var p2 = new Point(item.EndPoint.X - offsetX, item.EndPoint.Y - offsetY);
                DrawArrow(dc, p1, p2, strokeBrush, item.StrokeThickness);
                break;
            }
            case AnnotationTool.Pen:
            case AnnotationTool.Highlighter:
            {
                if (item.Points.Count < 2) break;
                Pen drawPen = pen;
                if (item.Tool == AnnotationTool.Highlighter)
                {
                    var hlColor = Color.FromArgb(110, item.StrokeColor.R, item.StrokeColor.G, item.StrokeColor.B);
                    var hlBrush = new SolidColorBrush(hlColor);
                    hlBrush.Freeze();
                    drawPen = new Pen(hlBrush, Math.Max(14, item.StrokeThickness * 4))
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    drawPen.Freeze();
                }

                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(item.Points[0].X - offsetX, item.Points[0].Y - offsetY), false, false);
                    for (int i = 1; i < item.Points.Count; i++)
                    {
                        ctx.LineTo(new Point(item.Points[i].X - offsetX, item.Points[i].Y - offsetY), true, true);
                    }
                }
                geo.Freeze();
                dc.DrawGeometry(null, drawPen, geo);
                break;
            }
            case AnnotationTool.Text:
            {
                if (string.IsNullOrWhiteSpace(item.Text)) break;
                var ft = CreateTextFormattedText(item, strokeBrush);
                double padX = item.TextHasBackground ? 10.0 : 0.0;
                double padY = item.TextHasBackground ? 5.0 : 0.0;
                if (item.TextHasBackground)
                {
                    double contentW = item.TextBoxWidth > 0 ? Math.Max(item.TextBoxWidth, ft.Width) : ft.Width;
                    var bgRect = new Rect(
                        item.StartPoint.X - offsetX,
                        item.StartPoint.Y - offsetY,
                        Math.Max(20, contentW + padX * 2),
                        Math.Max(20, ft.Height + padY * 2));
                    var bgBrush = new SolidColorBrush(Color.FromArgb(196, 15, 23, 42));
                    bgBrush.Freeze();
                    dc.DrawRoundedRectangle(bgBrush, null, bgRect, 6, 6);
                }
                dc.DrawText(ft, new Point(item.StartPoint.X - offsetX + padX, item.StartPoint.Y - offsetY + padY));
                break;
            }
            case AnnotationTool.StepNumber:
            {
                var center = new Point(item.StartPoint.X - offsetX, item.StartPoint.Y - offsetY);
                double radius = Math.Max(13, item.FontSize * 0.72);
                dc.DrawEllipse(strokeBrush, new Pen(Brushes.White, 2), center, radius, radius);

                var ft = new FormattedText(
                    item.StepIndex.ToString(CultureInfo.InvariantCulture),
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    StepNumberTypeface,
                    radius * 1.1,
                    Brushes.White,
                    1.0);
                dc.DrawText(ft, new Point(center.X - ft.Width / 2, center.Y - ft.Height / 2));
                break;
            }
        }
    }

    private static void DrawArrow(DrawingContext dc, Point start, Point end, Brush brush, double thickness)
    {
        Vector dir = end - start;
        double length = dir.Length;
        if (length < 4) return;

        dir.Normalize();
        Vector perp = new Vector(-dir.Y, dir.X);

        double headLength = Math.Clamp(thickness * 4.8, 12, 28);
        double headWidth = Math.Clamp(thickness * 3.0, 8, 18);
        double shaftHalfW = Math.Max(1.2, thickness * 0.45);

        Point baseCenter = end - dir * headLength;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start + perp * (shaftHalfW * 0.4), true, true);
            ctx.LineTo(baseCenter + perp * shaftHalfW, true, true);
            ctx.LineTo(baseCenter + perp * (headWidth * 0.5), true, true);
            ctx.LineTo(end, true, true);
            ctx.LineTo(baseCenter - perp * (headWidth * 0.5), true, true);
            ctx.LineTo(baseCenter - perp * shaftHalfW, true, true);
            ctx.LineTo(start - perp * (shaftHalfW * 0.4), true, true);
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }
}
