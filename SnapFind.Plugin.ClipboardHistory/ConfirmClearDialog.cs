using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace SnapFind.Plugin.ClipboardHistory;

/// <summary>
/// Fluent 风格的二次确认弹窗（替代系统原生 MessageBox，Win11 原生圆角 / Win10 原生直角）。
/// </summary>
internal sealed class ConfirmClearDialog : Window
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public bool Confirmed { get; private set; }

    public ConfirmClearDialog(
        string title,
        string leadText,
        string subText,
        string cancelText,
        string confirmText)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.SingleBorderWindow;
        AllowsTransparency = false;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(BackgroundProperty, "ThemeWindowBg");
        SetResourceReference(ForegroundProperty, "TextMain");

        Window? owner = GetActiveWindow();
        if (owner != null && !ReferenceEquals(owner, this))
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 44,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
            CornerRadius = new CornerRadius(0)
        });

        SourceInitialized += (_, _) =>
        {
            var v = Environment.OSVersion.Version;
            if (v.Major < 10 || (v.Major == 10 && v.Build < 22000)) return;
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                int corner = DWMWCP_ROUND;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            }
            catch { }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Confirmed = false;
                Close();
                e.Handled = true;
            }
        };

        var root = new StackPanel();

        // 1. 标题栏 (44px)
        var header = new Border
        {
            Height = 44,
            Padding = new Thickness(16, 0, 10, 0),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.SetResourceReference(Border.BackgroundProperty, "CardBg");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(BuildWarnGlyph(15, Color.FromRgb(0xD9, 0x77, 0x06)));
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        titleStack.Children.Add(titleBlock);
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        var closeBtn = BuildCloseButton();
        closeBtn.Click += (_, _) => { Confirmed = false; Close(); };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        Grid.SetColumn(closeBtn, 1);
        headerGrid.Children.Add(closeBtn);

        header.Child = headerGrid;
        root.Children.Add(header);

        // 2. 正文
        var body = new Grid { Margin = new Thickness(20, 18, 20, 18) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBox = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = FreezeBrush(Color.FromArgb(0x22, 0xF5, 0x9E, 0x0B)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x66, 0xF5, 0x9E, 0x0B)),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 14, 0),
            Child = BuildTrashGlyph(18, Color.FromRgb(0xD9, 0x77, 0x06))
        };
        Grid.SetColumn(iconBox, 0);
        body.Children.Add(iconBox);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var leadBlock = new TextBlock
        {
            Text = leadText,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        };
        leadBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        textStack.Children.Add(leadBlock);

        var subBlock = new TextBlock
        {
            Text = subText,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Margin = new Thickness(0, 6, 0, 0)
        };
        subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        textStack.Children.Add(subBlock);

        Grid.SetColumn(textStack, 1);
        body.Children.Add(textStack);
        root.Children.Add(body);

        // 3. 底部按钮区（等宽右对齐）
        var footer = new Border
        {
            Padding = new Thickness(16, 10, 16, 10),
            BorderThickness = new Thickness(0, 1, 0, 0)
        };
        footer.SetResourceReference(Border.BackgroundProperty, "SubtleNoteBg");
        footer.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = BuildFooterButton(cancelText, isDanger: false);
        cancelBtn.Margin = new Thickness(0, 0, 8, 0);
        cancelBtn.Click += (_, _) => { Confirmed = false; Close(); };

        var confirmBtn = BuildFooterButton(confirmText, isDanger: true);
        confirmBtn.Click += (_, _) => { Confirmed = true; Close(); };

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(confirmBtn);
        footer.Child = btnRow;
        root.Children.Add(footer);

        var outerFrame = new Border
        {
            BorderThickness = new Thickness(1),
            Child = root
        };
        outerFrame.SetResourceReference(Border.BackgroundProperty, "ThemeWindowBg");
        outerFrame.SetResourceReference(Border.BorderBrushProperty, "DialogBorder");
        Content = outerFrame;
    }

    private static Button BuildFooterButton(string text, bool isDanger)
    {
        var btn = new Button
        {
            Content = text,
            MinWidth = 88,
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };

        Brush normalBg = isDanger
            ? FreezeBrush(Color.FromRgb(0xDC, 0x26, 0x26))
            : TryBrush("CardBg", Colors.White);
        Brush hoverBg = isDanger
            ? FreezeBrush(Color.FromRgb(0xB9, 0x1C, 0x1C))
            : TryBrush("SubtleNoteBg", Color.FromRgb(0xF1, 0xF5, 0xF9));
        Brush borderBrush = isDanger
            ? FreezeBrush(Color.FromRgb(0xDC, 0x26, 0x26))
            : TryBrush("BorderLight", Color.FromRgb(0xCB, 0xD5, 0xE1));

        btn.Background = normalBg;
        btn.BorderBrush = borderBrush;
        btn.BorderThickness = new Thickness(1);
        if (isDanger)
            btn.Foreground = Brushes.White;
        else
            btn.SetResourceReference(Control.ForegroundProperty, "TextMain");

        // 双层 Border 避免圆角拐角透底发虚
        var tpl = new ControlTemplate(typeof(Button));
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetValue(FrameworkElement.UseLayoutRoundingProperty, true);
        grid.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

        var bgBd = new FrameworkElementFactory(typeof(Border), "bgBd");
        bgBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        bgBd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);

        grid.AppendChild(bgBd);
        grid.AppendChild(bd);
        tpl.VisualTree = grid;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bgBd"));
        tpl.Triggers.Add(hover);

        btn.Template = tpl;
        return btn;
    }

    private static Button BuildCloseButton()
    {
        var icon = new Path
        {
            Data = Geometry.Parse("M18 6 L6 18 M6 6 L18 18"),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform
        };
        icon.SetBinding(Path.StrokeProperty, new System.Windows.Data.Binding(Control.ForegroundProperty.Name)
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.ForegroundProperty, TryBrush("TextMuted", Color.FromRgb(0x64, 0x74, 0x8B))));
        var hoverFg = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverFg.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        style.Triggers.Add(hoverFg);

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var hoverBg = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverBg.Setters.Add(new Setter(Border.BackgroundProperty, FreezeBrush(Color.FromRgb(0xE8, 0x11, 0x23)), "bd"));
        tpl.Triggers.Add(hoverBg);
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));

        return new Button
        {
            Width = 28,
            Height = 28,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Content = icon,
            Style = style,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
    }

    private static UIElement BuildWarnGlyph(double size, Color color)
    {
        var path = new Path
        {
            Data = Geometry.Parse("M10.29 3.86 L1.82 18 A2 2 0 0 0 3.53 21 H20.47 A2 2 0 0 0 22.18 18 L13.71 3.86 A2 2 0 0 0 10.29 3.86 Z M12 9 V13 M12 17 H12.01"),
            Stroke = FreezeBrush(color),
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Stretch = Stretch.Uniform, Child = canvas };
    }

    private static UIElement BuildTrashGlyph(double size, Color color)
    {
        var path = new Path
        {
            Data = Geometry.Parse("M3 6 H21 M19 6 V20 A2 2 0 0 1 17 22 H7 A2 2 0 0 1 5 20 V6 M8 6 V4 A2 2 0 0 1 10 2 H14 A2 2 0 0 1 16 4 V6 M10 11 V17 M14 11 V17"),
            Stroke = FreezeBrush(color),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Stretch = Stretch.Uniform, Child = canvas, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }

    private static Window? GetActiveWindow()
    {
        var app = Application.Current;
        if (app == null) return null;
        foreach (Window w in app.Windows)
        {
            if (w.IsActive) return w;
        }
        return app.MainWindow;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Brush TryBrush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush b) return b;
        return FreezeBrush(fallback);
    }
}
