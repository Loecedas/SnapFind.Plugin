using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Clipboard = System.Windows.Clipboard;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SnapFind.Plugin.CodeScanner;

/// <summary>
/// 纯 C# 构建的二维码悬浮钉屏窗口，外观对齐宿主 FluentDialogWindow（WindowChrome + DWM 圆角）。
/// </summary>
public sealed class QrPinWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private readonly string _content;
    private readonly string _ecLevel;
    private readonly bool _isEnglish;
    private readonly DispatcherTimer _copyFeedbackTimer;
    private readonly Image _qrImage;
    private readonly Button _copyButton;
    private double _qrDisplaySize = 200;
    private BitmapSource _currentBitmap = null!;

    public QrPinWindow(string content, string initialEc = "M", bool isEnglish = false)
    {
        _content = content;
        _ecLevel = string.IsNullOrWhiteSpace(initialEc) ? "M" : initialEc.ToUpperInvariant();
        _isEnglish = isEnglish;

        Title = L("二维码钉屏", "Pinned QR");
        Width = 276;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.SingleBorderWindow;
        Topmost = true;
        ShowInTaskbar = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(BackgroundProperty, "ThemeWindowBg");
        SetResourceReference(ForegroundProperty, "TextMain");

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 40,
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
                int corner = 2;
                _ = DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
            }
            catch { }
        };

        MouseWheel += OnMouseWheelZoom;
        KeyDown += OnWindowKeyDown;

        var root = new StackPanel();
        root.Children.Add(CreateTitleBar());

        var bodyWrap = new Border
        {
            Padding = new Thickness(16, 14, 16, 12),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _qrImage = new Image
        {
            Width = _qrDisplaySize,
            Height = _qrDisplaySize,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(_qrImage, BitmapScalingMode.NearestNeighbor);
        bodyWrap.Child = _qrImage;
        root.Children.Add(bodyWrap);

        var footGrid = new Grid { Margin = new Thickness(16, 2, 16, 14) };
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Button saveBtn = CreateButton(L("保存 PNG", "Save PNG"), primary: false, (_, _) => SaveQrImage());
        Grid.SetColumn(saveBtn, 0);

        _copyButton = CreateButton(L("复制图片", "Copy"), primary: true, (_, _) => CopyQrImage());
        Grid.SetColumn(_copyButton, 2);

        footGrid.Children.Add(saveBtn);
        footGrid.Children.Add(_copyButton);
        root.Children.Add(footGrid);

        Content = root;

        _copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer.Stop();
            _copyButton.Content = L("复制图片", "Copy");
        };

        Closed += (_, _) =>
        {
            _copyFeedbackTimer.Stop();
            _qrImage.Source = null;
            _currentBitmap = null;
            Content = null;
        };

        _currentBitmap = BarcodeEncodeEngine.GenerateQrCodeBitmap(_content, 360, _ecLevel);
        _qrImage.Source = _currentBitmap;
    }

    private string L(string zh, string en) => _isEnglish ? en : zh;

    private Border CreateTitleBar()
    {
        var bar = new Border
        {
            Height = 40,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 0, 0, 0)
        };
        bar.SetResourceReference(Border.BackgroundProperty, "TitlebarBg");
        bar.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var grid = new Grid();
        WindowChrome.SetIsHitTestVisibleInChrome(grid, true);
        grid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M3 3 H10 V10 H3 Z M14 3 H21 V10 H14 Z M3 14 H10 V21 H3 Z M14 14 H17 V17 H14 Z M20 14 H21 M14 20 H15 M18 18 H21"),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 8, 0)
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "BrandBlue");

        var title = new TextBlock
        {
            Text = Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");

        left.Children.Add(icon);
        left.Children.Add(title);

        var closeBtn = new Button
        {
            Content = "✕",
            Width = 40,
            Height = 40,
            Focusable = false,
            FocusVisualStyle = null,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = L("关闭", "Close")
        };
        if (TryFindResource("CloseButtonStyle") is Style closeStyle)
            closeBtn.Style = closeStyle;
        else
            closeBtn.SetResourceReference(Control.ForegroundProperty, "TextMuted");

        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => Close();
        Grid.SetColumn(closeBtn, 1);

        grid.Children.Add(left);
        grid.Children.Add(closeBtn);
        bar.Child = grid;
        return bar;
    }

    private Button CreateButton(string text, bool primary, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = text,
            Height = 32,
            FontSize = 12,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null
        };

        string styleKey = primary ? "PrimaryButton" : "ModernButton";
        if (TryFindResource(styleKey) is Style hostStyle)
        {
            btn.Style = hostStyle;
        }
        else if (primary)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "BrandBlue");
            btn.Foreground = Brushes.White;
            btn.BorderThickness = new Thickness(0);
        }
        else
        {
            btn.SetResourceReference(Control.BackgroundProperty, "CardBg");
            btn.SetResourceReference(Control.ForegroundProperty, "TextMain");
            btn.SetResourceReference(Control.BorderBrushProperty, "BorderLight");
        }

        btn.Click += onClick;
        return btn;
    }

    private void OnMouseWheelZoom(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 24 : -24;
        _qrDisplaySize = Math.Clamp(_qrDisplaySize + delta, 144, 420);
        _qrImage.Width = _qrDisplaySize;
        _qrImage.Height = _qrDisplaySize;
        Width = _qrDisplaySize + 76;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) CopyQrImage();
        else if (e.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SaveQrImage();
    }

    private void CopyQrImage()
    {
        try
        {
            Clipboard.SetImage(_currentBitmap);
            _copyButton.Content = L("✓ 已复制", "✓ Copied");
            _copyFeedbackTimer.Stop();
            _copyFeedbackTimer.Start();
        }
        catch { }
    }

    private void SaveQrImage()
    {
        var dlg = new SaveFileDialog
        {
            Title = L("保存二维码", "Save QR Code"),
            Filter = "PNG (*.png)|*.png",
            FileName = $"SnapFind_QR_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dlg.ShowDialog(this) != true) return;

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(_currentBitmap));
        using var fs = File.Create(dlg.FileName);
        encoder.Save(fs);
    }
}
