using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 表格识别插件的窗口边框与标题栏控制辅助类（圆角裁切、阴影与统一风格标题栏按钮）。
/// </summary>
internal static class WindowChromeHelper
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>仅 Win11 (Build 22000+) 支持 DWM 原生圆角，Win10 保持系统直角。</summary>
    public static void ApplySystemCorner(Window window)
    {
        var v = Environment.OSVersion.Version;
        if (v.Major < 10 || (v.Major == 10 && v.Build < 22000)) return;

        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int corner = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch { }
    }
    public static readonly SolidColorBrush CloseHoverBrush = CreateFrozenBrush(0xE8, 0x11, 0x23);
    public static readonly SolidColorBrush HoverBgFallback = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    public static readonly SolidColorBrush PinnedBgFallback = CreateFrozenBrush(0xEE, 0xF6, 0xFF);
    public static readonly SolidColorBrush PinnedBorderBrush = CreateFrozenBrush(0xBF, 0xDB, 0xFE);
    public static readonly SolidColorBrush SuccessFallback = CreateFrozenBrush(0x10, 0x7C, 0x10);
    public static readonly SolidColorBrush DangerFallback = CreateFrozenBrush(0xDC, 0x26, 0x26);
    public static readonly SolidColorBrush DangerSoftFallback = CreateFrozenBrush(0xFE, 0xF2, 0xF2);

    public static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static Brush GetBrush(string key, string fallbackHex)
    {
        if (Application.Current?.TryFindResource(key) is Brush b)
            return b;
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(fallbackHex)!;
        brush.Freeze();
        return brush;
    }

    public static Brush HoverBrush => Application.Current?.TryFindResource("SubtleNoteBg") as Brush ?? HoverBgFallback;
    public static Brush PinnedBgBrush => Application.Current?.TryFindResource("BrandBlueSoft") as Brush ?? PinnedBgFallback;
    public static Brush SuccessBrush => Application.Current?.TryFindResource("ThemeSuccess") as Brush ?? SuccessFallback;
    public static Brush DangerBrush => Application.Current?.TryFindResource("ThemeDanger") as Brush ?? DangerFallback;
    public static Brush DangerSoftBrush => Application.Current?.TryFindResource("ThemeDangerSoft") as Brush ?? DangerSoftFallback;

    public static void AttachRoundedClip(Border card, double cornerRadius = 10)
    {
        card.SizeChanged += (_, _) =>
        {
            if (card.ActualWidth > 0 && card.ActualHeight > 0)
            {
                card.Clip = new RectangleGeometry(
                    new Rect(0, 0, card.ActualWidth, card.ActualHeight),
                    cornerRadius,
                    cornerRadius);
            }
        };
    }

    public static DropShadowEffect CreateWindowShadow() => new()
    {
        Color = Color.FromRgb(15, 23, 42),
        BlurRadius = 24,
        ShadowDepth = 6,
        Opacity = 0.14
    };

    public static Button CreateCaptionButton(
        string resourceKey,
        string fallbackPathData,
        string tooltip,
        bool isClose = false)
    {
        Geometry? geo = Application.Current?.TryFindResource(resourceKey) as Geometry;

        var icon = new Path
        {
            Data = geo ?? Geometry.Parse(fallbackPathData),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        icon.SetBinding(Path.StrokeProperty, new Binding(Control.ForegroundProperty.Name)
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });

        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(icon);

        var viewbox = new Viewbox
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas
        };

        var btnStyle = new Style(typeof(Button));
        btnStyle.Setters.Add(new Setter(Control.ForegroundProperty, GetBrush("TextMuted", "#667085")));
        btnStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        btnStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        btnStyle.Setters.Add(new Setter(Control.TemplateProperty, BuildCaptionButtonTemplate(isClose)));

        if (isClose)
        {
            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
            btnStyle.Triggers.Add(hoverTrigger);
        }
        else
        {
            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Control.ForegroundProperty, GetBrush("TextMain", "#1B1F26")));
            btnStyle.Triggers.Add(hoverTrigger);

            var pinnedTrigger = new Trigger { Property = FrameworkElement.TagProperty, Value = "pinned" };
            pinnedTrigger.Setters.Add(new Setter(Control.ForegroundProperty, GetBrush("BrandBlue", "#0078D4")));
            btnStyle.Triggers.Add(pinnedTrigger);
        }

        var btn = new Button
        {
            Width = 30,
            Height = 28,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            FocusVisualStyle = null,
            Content = viewbox,
            Style = btnStyle
        };
        return btn;
    }

    public static void SetPinnedState(Button pinButton, bool pinned)
    {
        pinButton.Tag = pinned ? "pinned" : null;
    }

    private static ControlTemplate BuildCaptionButtonTemplate(bool isClose)
    {
        var template = new ControlTemplate(typeof(Button));

        var gridFactory = new FrameworkElementFactory(typeof(Grid));
        gridFactory.SetValue(FrameworkElement.UseLayoutRoundingProperty, true);
        gridFactory.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

        // 底层只画背景，上层只画描边，避免单 Border 在圆角拐角处出现内外接缝发虚
        var bgFactory = new FrameworkElementFactory(typeof(Border), "Bg");
        bgFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bgFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var borderFactory = new FrameworkElementFactory(typeof(Border), "Bd");
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        borderFactory.SetValue(Border.BorderBrushProperty, Brushes.Transparent);

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        gridFactory.AppendChild(bgFactory);
        gridFactory.AppendChild(borderFactory);
        template.VisualTree = gridFactory;

        if (isClose)
        {
            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, CloseHoverBrush, "Bg"));
            template.Triggers.Add(hoverTrigger);
        }
        else
        {
            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, HoverBrush, "Bg"));
            template.Triggers.Add(hoverTrigger);

            var pinnedTrigger = new Trigger { Property = FrameworkElement.TagProperty, Value = "pinned" };
            pinnedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, PinnedBgBrush, "Bg"));
            pinnedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, PinnedBorderBrush, "Bd"));
            template.Triggers.Add(pinnedTrigger);
        }

        return template;
    }

    public static void ApplyActionStyle(Button btn, bool primary)
    {
        object? res = Application.Current?.TryFindResource(primary ? "PrimaryButton" : "ModernButton");
        if (res is Style style)
            btn.Style = style;
    }
}
