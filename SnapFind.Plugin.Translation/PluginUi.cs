using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 三个界面共用的零件工厂：图标、按钮、文字、卡片。
///
/// 两条硬约束：
/// 1. **不出现任何 XAML / BAML**。宿主的 <c>PluginLoadContext</c> 用 <c>LoadFromStream</c> 把插件装进
///    可回收的 ALC，而 WPF 的 <c>Application.LoadComponent</c> 走的是默认 ALC 的
///    <c>Assembly.Load(全名)</c>——插件程序集不在默认上下文里，必然抛
///    <c>FileNotFoundException</c>。v1.6.4 的「按了热键没反应」就是这么来的：
///    热键其实触发了，<c>TranslationDialog.InitializeComponent()</c> 当场炸掉。
///    所以界面一律用代码搭，和本插件另外三个界面保持一致。
/// 2. 颜色全部走宿主的 DynamicResource 令牌，深色主题自动跟随。
/// </summary>
internal static class PluginUi
{
    public static object? Res(object key) => Application.Current?.TryFindResource(key);

    /// <summary>
    /// 插件自己的一套图标（统一 Lucide 写法、统一 24 单位光学大小）。
    ///
    /// 为什么不用宿主的 Geo*：每个宿主图形在自己的 24×24 里占的比例不同
    /// （GeoClose 只占中间 12 单位、GeoPin 几乎占满），同样给 15px 的框，
    /// 视觉上就是“大小不一样”。插件内部统一用自己这套，尺寸才真的一致。
    /// </summary>
    private static readonly Dictionary<string, Geometry> LocalGeometries = new(StringComparer.Ordinal)
    {
        ["GeoLanguages"] = Geometry.Parse(
            "m5 8 6 6 M4 14l6-6 2-3 M2 5h12 M7 2h1 m15 20-5-10-5 10 M14 18h6"),
        ["GeoPin"] = Geometry.Parse(
            "M12 17v5 M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z"),
        ["GeoSpeaker"] = Geometry.Parse(
            "M11 4.7a.7.7 0 0 0-1.2-.5L6.4 7.6a1.4 1.4 0 0 1-1 .4H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.4a1.4 1.4 0 0 1 1 .4l3.4 3.4a.7.7 0 0 0 1.2-.5z " +
            "M16 9a5 5 0 0 1 0 6 M19.4 18.4a9 9 0 0 0 0-12.8"),
        ["GeoCopy"] = Geometry.Parse(
            "M9 9h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H9a2 2 0 0 1-2-2V11a2 2 0 0 1 2-2z " +
            "M5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1"),
        ["GeoClose"] = Geometry.Parse("M18 6 6 18 M6 6l12 12"),
        ["GeoChevronDown"] = Geometry.Parse("m6 9 6 6 6-6"),
        ["GeoArrowRight"] = Geometry.Parse("M5 12h14 m-6-6 6 6-6 6"),
        ["GeoSwap"] = Geometry.Parse("M8 3 4 7l4 4 M4 7h16 m-4 13 4-4-4-4 M20 17H4"),
        ["GeoExternal"] = Geometry.Parse(
            "M15 3h6v6 M10 14 21 3 M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6"),
        ["GeoWarning"] = Geometry.Parse(
            "m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3 M12 9v4 M12 17h.01"),
        ["GeoInfo"] = Geometry.Parse("M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18z M12 16v-4 M12 8h.01"),
        ["GeoMinus"] = Geometry.Parse("M5 12h14"),
        ["GeoFile"] = Geometry.Parse("M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7z M14 2v5h6"),
        ["GeoSettings"] = Geometry.Parse(
            "M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.6 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.6h.09A1.65 1.65 0 0 0 10 3.09V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9v.09a1.65 1.65 0 0 0 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z")
    };

    /// <summary>优先用插件自带图标（保证各界面光学尺寸一致），没有再回退宿主。</summary>
    public static Geometry? Geo(string key)
    {
        if (LocalGeometries.TryGetValue(key, out Geometry? local)) return local;
        return Res(key) as Geometry;
    }

    public static Brush Brush(string key) => Res(key) as Brush ?? Brushes.Transparent;

    public static Brush Brush(string key, Color fallback) =>
        Res(key) as Brush ?? new SolidColorBrush(fallback);

    /// <summary>
    /// 引擎品牌图标（LobeHub icons 官方矢量，颜色固定不随主题变）：
    /// 哔哩哔哩小电视 #FB7299；微软四色方块 #F25022 / #7FBA00 / #00A4EF / #FFB900。
    /// 行头用它代替以前的圆点。
    /// </summary>
    public static FrameworkElement BrandIcon(TranslationProviderKind kind, double size = 0)
    {
        // 草图里哔哩哔哩 15 / 微软 14；行头比草图紧凑，各减 1px 才和草图的比例一致
        if (size <= 0) size = kind == TranslationProviderKind.Bilibili ? 14 : 13;

        var canvas = new Canvas { Width = 24, Height = 24 };

        if (kind == TranslationProviderKind.Bilibili)
        {
            canvas.Children.Add(new Path
            {
                Data = Geometry.Parse(
                    "M4.977 3.561a1.31 1.31 0 111.818-1.884l2.828 2.728c.08.078.149.163.205.254h4.277a1.32 1.32 0 01.205-.254l2.828-2.728a1.31 1.31 0 011.818 1.884L17.82 4.66h.848A5.333 5.333 0 0124 9.992v7.34a5.333 5.333 0 01-5.333 5.334H5.333A5.333 5.333 0 010 17.333V9.992a5.333 5.333 0 015.333-5.333h.781L4.977 3.56zm.356 3.67a2.667 2.667 0 00-2.666 2.667v7.529a2.667 2.667 0 002.666 2.666h13.334a2.667 2.667 0 002.666-2.666v-7.53a2.667 2.667 0 00-2.666-2.666H5.333zm1.334 5.192a1.333 1.333 0 112.666 0v1.192a1.333 1.333 0 11-2.666 0v-1.192zM16 11.09c-.736 0-1.333.597-1.333 1.333v1.192a1.333 1.333 0 102.666 0v-1.192c0-.736-.597-1.333-1.333-1.333z"),
                // brand-color: 哔哩哔哩品牌粉（LobeHub bilibili-color），品牌色不随主题变
                Fill = new SolidColorBrush(Color.FromRgb(0xFB, 0x72, 0x99)),
                Stretch = Stretch.Uniform,
                Width = 24,
                Height = 24
            });
        }
        else if (kind == TranslationProviderKind.MicrosoftEdge)
        {
            // brand-color: 微软四色方块（LobeHub microsoft-color）
            AddSquare(canvas, 2.0, 2.0, 0xF2, 0x50, 0x22);       // brand-color 红
            AddSquare(canvas, 12.508, 2.0, 0x7F, 0xBA, 0x00);    // brand-color 绿
            AddSquare(canvas, 2.0, 12.508, 0x00, 0xA4, 0xEF);    // brand-color 蓝
            AddSquare(canvas, 12.508, 12.508, 0xFF, 0xB9, 0x00); // brand-color 黄
        }
        else if (kind == TranslationProviderKind.CustomAi)
        {
            // 纯矢量四芒星 AI 图标（Lucide Sparkles 风格）
            canvas.Children.Add(new Path
            {
                Data = Geometry.Parse(
                    "M12 2 L14.6 9.4 L22 12 L14.6 14.6 L12 22 L9.4 14.6 L2 12 L9.4 9.4 Z"),
                Fill = new SolidColorBrush(Color.FromRgb(0x00, 0x67, 0xC0)),
                Stretch = Stretch.Uniform,
                Width = 22,
                Height = 22
            });
        }
        else
        {
            // 本地繁简：没有品牌，用一个中性图形，避免空白
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = Brush("TextMuted", Color.FromRgb(0x76, 0x76, 0x76))
            };
            Canvas.SetLeft(dot, 8);
            Canvas.SetTop(dot, 8);
            canvas.Children.Add(dot);
        }

        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas
        };
    }

    private static void AddSquare(Canvas canvas, double left, double top, byte r, byte g, byte b)
    {
        var square = new System.Windows.Shapes.Rectangle
        {
            Width = 9.492,
            Height = 9.492,
            // brand-color: 调用方传入微软品牌色（红绿蓝黄）
            Fill = new SolidColorBrush(Color.FromRgb(r, g, b))
        };
        Canvas.SetLeft(square, left);
        Canvas.SetTop(square, top);
        canvas.Children.Add(square);
    }

    /// <summary>24 单位几何图形 → 指定尺寸的矢量图标（Uniform 缩放，天然居中）。</summary>
    public static Path Glyph(string geometryKey, double size, string brushKey,
        double thickness = 1.8, bool followForeground = false)
    {
        var path = new Path
        {
            Data = Geo(geometryKey),
            Width = size,
            Height = size,            Stretch = Stretch.Uniform,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            SnapsToDevicePixels = true,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        if (followForeground)
        {
            path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1)
            });
        }
        else
        {
            path.SetResourceReference(Shape.StrokeProperty, brushKey);
        }

        return path;
    }

    /// <summary>24×24 命中区的图标按钮；悬停浅底，内置 ToolTip 与无障碍名。</summary>
    public static Button IconButton(string geometryKey, string tooltip, Action onClick, bool danger = false)
    {
        var button = new Button
        {
            Width = 26,
            Height = 26,
            Margin = new Thickness(2, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = true,
            // 不继承宿主/主题的默认 Button 样式：内嵌在 OCR 结果窗口里时，
            // 宿主的默认按钮外观会把图标包成带描边的方块。
            OverridesDefaultStyle = true,
            FocusVisualStyle = Res("FocusRing") as Style,
            Content = Glyph(geometryKey, 15, "TextSecondary", danger ? 2.0 : 1.8, followForeground: true)
        };
        // 静止色放 Style 而不是 SetResourceReference：后者是本地值，会压住模板里的
        // IsMouseOver 触发器，导致危险按钮悬停时“底色变红、图标还是灰的”。
        var restStyle = new Style(typeof(Button));
        restStyle.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("TextSecondary")));
        button.Style = restStyle;
        button.Template = GlyphButtonTemplate(danger);
        if (!string.IsNullOrEmpty(tooltip))
        {
            button.ToolTip = tooltip;
            System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        }
        button.Click += (_, _) => onClick();
        return button;
    }

    private static ControlTemplate GlyphButtonTemplate(bool danger)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "bg";
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };

        // 悬停色明写死：以前用 DynamicResource(ThemeDanger)，一旦那个 key 取不到，
        // 悬停就变成“什么都没发生”——关闭按钮悬停不变色就是这么来的。
        // 悬停 / 按下用两级浅红：底色变了但 X 始终可见（深红底 + 白 X 太抢，像“危险按钮被点亮”）。
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        if (danger)
        {
            hover.Setters.Add(new Setter(Border.BackgroundProperty, DangerHoverBg) { TargetName = "bg" });
            hover.Setters.Add(new Setter(Control.ForegroundProperty, DangerHoverInk));
        }
        else
        {
            hover.Setters.Add(new Setter(Border.BackgroundProperty, NeutralHoverBg) { TargetName = "bg" });
        }
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, danger ? DangerPressedBg : NeutralPressedBg) { TargetName = "bg" });
        if (danger) pressed.Setters.Add(new Setter(Control.ForegroundProperty, DangerHoverInk));
        template.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.35));
        template.Triggers.Add(disabled);

        return template;
    }

    private static Brush DangerHoverBg => Brush("DangerBg");
    private static Brush DangerPressedBg => Brush("DangerBg");
    private static Brush DangerHoverInk => Brush("ThemeDanger");
    private static Brush NeutralHoverBg => Brush("ThemeHoverBg");
    private static Brush NeutralPressedBg => Brush("BorderLight");

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = Res("ThemeHoverBg") as Brush ?? Brushes.Transparent;
        brush.Freeze();
        return brush;
    }

    /// <summary>标准文字按钮（28/30 高），主按钮走宿主 PrimaryButton 模板。</summary>
    public static Button TextButton(string text, bool primary, Action onClick, double height = 30, double minWidth = 0)
    {
        var button = new Button
        {
            Content = text,
            Height = height,
            MinWidth = minWidth,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12.5,
            Cursor = System.Windows.Input.Cursors.Hand,
            FocusVisualStyle = Res("FocusRing") as Style
        };
        if (Res(primary ? "PrimaryButton" : "ModernButton") is Style style) button.Style = style;
        button.Click += (_, _) => onClick();
        return button;
    }

    public static TextBlock Text(string text, double size, string brushKey,
        FontWeight? weight = null, bool wrap = true)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (weight is { } w) block.FontWeight = w;
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return block;
    }

    /// <summary>
    /// 多行译文收紧：去掉空段落、统一换行符。
    /// OCR 文本常带空行（或 \r\r\n），直接显示会变成“每行之间空一大截”。
    /// </summary>
    public static string Tighten(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string normalized = text!.Replace("\r\n", "\n").Replace('\r', '\n');
        var kept = new List<string>();
        foreach (string line in normalized.Split('\n'))
        {
            if (line.Trim().Length == 0) continue;
            kept.Add(line.TrimEnd());
        }
        return string.Join("\n", kept);
    }

    public static Border Card(double radius = 8)    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = new Thickness(11, 9, 11, 9)   // 与草图 .engine-card { padding: 9px 11px } 一致
        };
        card.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        card.SetResourceReference(Border.BackgroundProperty, "CardBg");
        return card;
    }

    public static Border Pill(string brushKey = "ThemeHoverBg")    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 1, 7, 1),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, brushKey);
        pill.SetResourceReference(Border.BorderBrushProperty, "DialogBorder");
        return pill;
    }

    /// <summary>引擎圆点：成功品牌蓝、待定灰、失败琥珀。</summary>
    public static System.Windows.Shapes.Ellipse Dot(string state)
    {
        var dot = new System.Windows.Shapes.Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        dot.SetResourceReference(Shape.FillProperty,
            state == "ok" ? "BrandBlue" : state == "fail" ? "WarningInk" : "BorderMedium");
        return dot;
    }

    public static void Enable(this UIElement element, bool on)
    {
        if (element is Control control) control.IsEnabled = on;
        else if (element is UIElement ui) ui.IsHitTestVisible = on;
    }
}
