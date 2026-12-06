using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapFind.Plugin.SnapStudio;

internal sealed record CollageSlot(double X, double Y, double Width, double Height);

internal sealed record CollageSlotTransform(double OffsetX = 0.0, double OffsetY = 0.0, double Zoom = 1.0);

internal sealed record CollageTemplate(
    string Id,
    string Category,
    string NameZh,
    string NameEn,
    IReadOnlyList<CollageSlot> Slots)
{
    public string DisplayName => SnapStudioPlugin.L(NameZh, NameEn);
}

internal static class CollageTemplateCatalog
{
    public static IReadOnlyList<CollageTemplate> All { get; } = new[]
    {
        // 2 图
        new CollageTemplate(
            "split-2-equal", "2", "左右均分", "2 Columns",
            new[]
            {
                new CollageSlot(0.0, 0.0, 0.5, 1.0),
                new CollageSlot(0.5, 0.0, 0.5, 1.0)
            }),

        new CollageTemplate(
            "top-bottom-equal", "2", "上下均分", "2 Rows",
            new[]
            {
                new CollageSlot(0.0, 0.0, 1.0, 0.5),
                new CollageSlot(0.0, 0.5, 1.0, 0.5)
            }),

        new CollageTemplate(
            "left-wide-right-narrow", "2", "左宽右窄", "Wide + Narrow",
            new[]
            {
                new CollageSlot(0.0, 0.0, 0.6667, 1.0),
                new CollageSlot(0.6667, 0.0, 0.3333, 1.0)
            }),

        // 3 图
        new CollageTemplate(
            "left-1-right-2", "3", "左1右2", "1 Left + 2 Right",
            new[]
            {
                new CollageSlot(0.0, 0.0, 0.5, 1.0),
                new CollageSlot(0.5, 0.0, 0.5, 0.5),
                new CollageSlot(0.5, 0.5, 0.5, 0.5)
            }),

        // 4 图
        new CollageTemplate(
            "grid-2x2", "4", "四宫格", "2x2 Grid",
            new[]
            {
                new CollageSlot(0.0, 0.0, 0.5, 0.5),
                new CollageSlot(0.5, 0.0, 0.5, 0.5),
                new CollageSlot(0.0, 0.5, 0.5, 0.5),
                new CollageSlot(0.5, 0.5, 0.5, 0.5)
            }),

        // 6 ~ 9 图
        new CollageTemplate(
            "grid-3x2", "6+", "六宫格", "3x2 Grid",
            new[]
            {
                new CollageSlot(0.0, 0.0, 1.0 / 3.0, 0.5),
                new CollageSlot(1.0 / 3.0, 0.0, 1.0 / 3.0, 0.5),
                new CollageSlot(2.0 / 3.0, 0.0, 1.0 / 3.0, 0.5),
                new CollageSlot(0.0, 0.5, 1.0 / 3.0, 0.5),
                new CollageSlot(1.0 / 3.0, 0.5, 1.0 / 3.0, 0.5),
                new CollageSlot(2.0 / 3.0, 0.5, 1.0 / 3.0, 0.5)
            }),

        new CollageTemplate(
            "grid-3x3", "6+", "九宫格", "3x3 Grid",
            new[]
            {
                new CollageSlot(0.0, 0.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(1.0 / 3.0, 0.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(2.0 / 3.0, 0.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(0.0, 1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(2.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(0.0, 2.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(1.0 / 3.0, 2.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0),
                new CollageSlot(2.0 / 3.0, 2.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0)
            }),

        // 长图拼接
        new CollageTemplate(
            "long-vertical-4", "long", "纵向长图", "Vertical Strip",
            new[]
            {
                new CollageSlot(0.0, 0.0, 1.0, 0.25),
                new CollageSlot(0.0, 0.25, 1.0, 0.25),
                new CollageSlot(0.0, 0.5, 1.0, 0.25),
                new CollageSlot(0.0, 0.75, 1.0, 0.25)
            })
    };

    public static Rect ComputeSlotPixelRect(
        CollageSlot slot,
        int canvasWidth,
        int canvasHeight,
        double padding,
        double gap)
    {
        double innerW = Math.Max(1, canvasWidth - padding * 2);
        double innerH = Math.Max(1, canvasHeight - padding * 2);

        double left = padding + slot.X * innerW;
        double top = padding + slot.Y * innerH;
        double right = padding + (slot.X + slot.Width) * innerW;
        double bottom = padding + (slot.Y + slot.Height) * innerH;

        double halfGap = gap * 0.5;
        if (slot.X > 0.001) left += halfGap;
        if (slot.X + slot.Width < 0.999) right -= halfGap;
        if (slot.Y > 0.001) top += halfGap;
        if (slot.Y + slot.Height < 0.999) bottom -= halfGap;

        return new Rect(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    public static BitmapSource RenderCollage(
        CollageTemplate template,
        IReadOnlyList<BitmapSource?> slotImages,
        int canvasWidth,
        int canvasHeight,
        double padding,
        double gap,
        double cornerRadius,
        Color backgroundColor,
        bool cropToFill,
        IReadOnlyList<CollageSlotTransform>? slotTransforms = null)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (backgroundColor.A > 0)
            {
                dc.DrawRectangle(new SolidColorBrush(backgroundColor), null, new Rect(0, 0, canvasWidth, canvasHeight));
            }

            for (int i = 0; i < template.Slots.Count; i++)
            {
                var rect = ComputeSlotPixelRect(template.Slots[i], canvasWidth, canvasHeight, padding, gap);
                BitmapSource? img = i < slotImages.Count ? slotImages[i] : null;
                CollageSlotTransform? tf = (slotTransforms != null && i < slotTransforms.Count) ? slotTransforms[i] : null;

                var clip = new RectangleGeometry(rect, cornerRadius, cornerRadius);
                dc.PushClip(clip);

                if (img != null)
                {
                    DrawImageInRect(dc, img, rect, cropToFill, tf);
                }
                else if (backgroundColor.A > 0)
                {
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(226, 232, 240)), null, rect);
                }

                dc.Pop();
            }
        }

        var rtb = new RenderTargetBitmap(canvasWidth, canvasHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    public static Rect ComputeImageDrawRect(
        double imgW,
        double imgH,
        Rect rect,
        bool cropToFill,
        CollageSlotTransform? transform)
    {
        if (imgW <= 0 || imgH <= 0) return rect;

        double scaleX = rect.Width / imgW;
        double scaleY = rect.Height / imgH;
        double baseScale = cropToFill ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);
        double zoom = Math.Clamp(transform?.Zoom ?? 1.0, 1.0, 3.0);
        double scale = baseScale * zoom;

        double drawW = imgW * scale;
        double drawH = imgH * scale;
        double ox = Math.Clamp(transform?.OffsetX ?? 0.0, -1.0, 1.0);
        double oy = Math.Clamp(transform?.OffsetY ?? 0.0, -1.0, 1.0);

        double maxPanX = Math.Max(0, (drawW - rect.Width) * 0.5);
        double maxPanY = Math.Max(0, (drawH - rect.Height) * 0.5);
        double drawX = rect.X + (rect.Width - drawW) * 0.5 + ox * maxPanX;
        double drawY = rect.Y + (rect.Height - drawH) * 0.5 + oy * maxPanY;

        return new Rect(drawX, drawY, drawW, drawH);
    }

    private static void DrawImageInRect(DrawingContext dc, BitmapSource img, Rect rect, bool cropToFill, CollageSlotTransform? transform)
    {
        double imgW = img.PixelWidth;
        double imgH = img.PixelHeight;
        if (imgW <= 0 || imgH <= 0) return;

        if (!cropToFill)
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(241, 245, 249)), null, rect);

        Rect drawRect = ComputeImageDrawRect(imgW, imgH, rect, cropToFill, transform);
        dc.DrawImage(img, drawRect);
    }

    public static void CompactOverflowSlots<T>(
        IList<T?> images,
        IList<CollageSlotTransform> transforms,
        int visibleCount) where T : class
    {
        if (visibleCount <= 0) return;

        for (int src = visibleCount; src < images.Count; src++)
        {
            if (images[src] == null) continue;

            int emptyTarget = -1;
            for (int dst = 0; dst < visibleCount && dst < images.Count; dst++)
            {
                if (images[dst] == null)
                {
                    emptyTarget = dst;
                    break;
                }
            }

            if (emptyTarget < 0) break;

            images[emptyTarget] = images[src];
            images[src] = null;
            if (src < transforms.Count && emptyTarget < transforms.Count)
            {
                (transforms[emptyTarget], transforms[src]) = (transforms[src], transforms[emptyTarget]);
            }
        }
    }
}
