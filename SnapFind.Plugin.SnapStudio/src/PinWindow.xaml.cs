using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Clipboard = System.Windows.Clipboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;

namespace SnapFind.Plugin.SnapStudio;

public partial class PinWindow : Window
{
    private const double BorderSize = 2.0; // 1px left + 1px right
    private readonly BitmapSource _sourceImage;
    private readonly string _defaultSaveDir;
    private readonly Func<BitmapSource, Task<bool>>? _onOcrRequested;
    private readonly double _baseWidth;
    private readonly double _baseHeight;
    private readonly double _fitZoom;
    private double _zoom = 1.0;
    private bool _isFlipped;
    private readonly DispatcherTimer _hudHideTimer;

    public PinWindow(
        BitmapSource image,
        double dpiScaleX,
        double dpiScaleY,
        double? initialLeft = null,
        double? initialTop = null,
        string? defaultSaveDir = null,
        Func<BitmapSource, Task<bool>>? onOcrRequested = null)
    {
        ThemeHelper.ApplyPaletteResources(this);
        InitializeComponent();

        _sourceImage = image;
        _defaultSaveDir = string.IsNullOrWhiteSpace(defaultSaveDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : defaultSaveDir;
        _onOcrRequested = onOcrRequested;

        if (_onOcrRequested == null)
        {
            RecognizeOcrMenuItem.Visibility = Visibility.Collapsed;
        }

        if (SnapStudioPlugin.IsEnglish)
        {
            CopyMenuItem.Header = "Copy Original (100%)";
            SaveMenuItem.Header = "Save Original...";
            RecognizeOcrMenuItem.Header = "Recognize Text (OCR)";
            ResetZoomMenuItem.Header = "Actual Size (100%)";
            FitScreenMenuItem.Header = "Fit to Screen";
            FlipHorizontalMenuItem.Header = "Flip Horizontal";
            ClickThroughMenuItem.Header = "Click-Through";
            CloseMenuItem.Header = "Close Pin";
        }

        PinnedImage.Source = image;

        double sx = dpiScaleX > 0.1 ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0.1 ? dpiScaleY : 1.0;
        _baseWidth = Math.Max(32, image.PixelWidth / sx);
        _baseHeight = Math.Max(32, image.PixelHeight / sy);

        double maxW = Math.Floor(SystemParameters.WorkArea.Width * 0.88);
        double maxH = Math.Floor(SystemParameters.WorkArea.Height * 0.86);
        _fitZoom = (_baseWidth > maxW || _baseHeight > maxH)
            ? Math.Clamp(Math.Min(maxW / _baseWidth, maxH / _baseHeight), 0.10, 1.0)
            : 1.0;

        _zoom = _fitZoom;
        UpdateBitmapScalingMode();

        double targetW = Math.Max(32, Math.Round(_baseWidth * _zoom));
        double targetH = Math.Max(32, Math.Round(_baseHeight * _zoom));
        PinnedImage.Width = targetW;
        PinnedImage.Height = targetH;
        Width = targetW + BorderSize;
        Height = targetH + BorderSize;

        if (initialLeft.HasValue && initialTop.HasValue && Math.Abs(_zoom - 1.0) < 0.001)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Round(initialLeft.Value - 1);
            Top = Math.Round(initialTop.Value - 1);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        _hudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _hudHideTimer.Tick += (_, _) =>
        {
            HudBadge.Visibility = Visibility.Collapsed;
            _hudHideTimer.Stop();
        };

        if (_zoom < 0.999)
        {
            Loaded += (_, _) => ShowHud(SnapStudioPlugin.L(
                $"全貌 {(int)Math.Round(_zoom * 100)}% · 滚轮以指针缩放 / 中键切 100%",
                $"Fit {(int)Math.Round(_zoom * 100)}% · Wheel to zoom / Middle click 100%"));
        }
    }

    private void UpdateBitmapScalingMode()
    {
        bool isOneToOne = Math.Abs(_zoom - 1.0) < 0.001;
        RenderOptions.SetBitmapScalingMode(
            PinnedImage,
            isOneToOne ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1)
        {
            try { DragMove(); } catch { /* ignore drag cancellation */ }
        }
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            Point cursorInImg = e.GetPosition(PinnedImage);
            if (Math.Abs(_zoom - 1.0) < 0.02 && _fitZoom < 0.99)
            {
                ApplyZoomCentered(_fitZoom);
                ShowHud($"全貌 {(int)Math.Round(_zoom * 100)}%");
            }
            else
            {
                ApplyZoomAtCursor(1.0, cursorInImg);
                ShowHud("原始尺寸 100%");
            }
            e.Handled = true;
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            Close();
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            double delta = e.Delta > 0 ? 0.08 : -0.08;
            Opacity = Math.Clamp(Opacity + delta, 0.2, 1.0);
            ShowHud(SnapStudioPlugin.L($"透明度 {(int)Math.Round(Opacity * 100)}%", $"Opacity {(int)Math.Round(Opacity * 100)}%"));
            e.Handled = true;
            return;
        }

        double minZoom = Math.Min(0.15, _fitZoom);
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        double newZoom = Math.Clamp(_zoom * factor, minZoom, 5.0);

        Point cursorInImg = e.GetPosition(PinnedImage);
        ApplyZoomAtCursor(newZoom, cursorInImg);
        ShowHud(SnapStudioPlugin.L($"缩放 {(int)Math.Round(_zoom * 100)}%", $"Zoom {(int)Math.Round(_zoom * 100)}%"));
        e.Handled = true;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
        else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            CopyImage();
        }
        else if (e.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SaveImage();
        }
        else if (e.Key == Key.D0 && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ApplyZoomCentered(1.0);
            ShowHud(SnapStudioPlugin.L("原始尺寸 100%", "Actual Size 100%"));
        }
    }

    /// <summary>
    /// 以鼠标指针当前所指像素为锚点缩放：放大缩小时指针下方内容保持在屏幕原位不漂移。
    /// </summary>
    private void ApplyZoomAtCursor(double targetZoom, Point cursorInImg)
    {
        double oldImgW = Math.Max(1.0, PinnedImage.Width);
        double oldImgH = Math.Max(1.0, PinnedImage.Height);
        double relX = Math.Clamp(cursorInImg.X / oldImgW, 0.0, 1.0);
        double relY = Math.Clamp(cursorInImg.Y / oldImgH, 0.0, 1.0);

        double anchorScreenX = Left + 1.0 + cursorInImg.X;
        double anchorScreenY = Top + 1.0 + cursorInImg.Y;

        _zoom = targetZoom;
        UpdateBitmapScalingMode();

        double newImgW = Math.Max(32, Math.Round(_baseWidth * _zoom));
        double newImgH = Math.Max(32, Math.Round(_baseHeight * _zoom));
        PinnedImage.Width = newImgW;
        PinnedImage.Height = newImgH;

        Width = newImgW + BorderSize;
        Height = newImgH + BorderSize;
        Left = Math.Round(anchorScreenX - (1.0 + relX * newImgW));
        Top = Math.Round(anchorScreenY - (1.0 + relY * newImgH));
    }

    private void ApplyZoomCentered(double targetZoom)
    {
        _zoom = targetZoom;
        UpdateBitmapScalingMode();

        double newImgW = Math.Max(32, Math.Round(_baseWidth * _zoom));
        double newImgH = Math.Max(32, Math.Round(_baseHeight * _zoom));
        PinnedImage.Width = newImgW;
        PinnedImage.Height = newImgH;

        Width = newImgW + BorderSize;
        Height = newImgH + BorderSize;
        Left = Math.Round(SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - Width) / 2.0);
        Top = Math.Round(SystemParameters.WorkArea.Top + Math.Max(0, (SystemParameters.WorkArea.Height - Height) / 2.0));
    }

    private void ShowHud(string text)
    {
        HudText.Text = text;
        HudBadge.Visibility = Visibility.Visible;
        _hudHideTimer.Stop();
        _hudHideTimer.Start();
    }

    private void CopyMenu_Click(object sender, RoutedEventArgs e) => CopyImage();
    private void SaveMenu_Click(object sender, RoutedEventArgs e) => SaveImage();
    private void CloseMenu_Click(object sender, RoutedEventArgs e) => Close();

    private async void RecognizeOcrMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_onOcrRequested == null) return;
        ShowHud(SnapStudioPlugin.L("正在识别文字...", "Recognizing text..."));
        try
        {
            bool hasText = await _onOcrRequested(_sourceImage);
            if (!hasText)
            {
                ShowHud(SnapStudioPlugin.L("未识别到文字", "No text recognized"));
            }
        }
        catch
        {
            ShowHud(SnapStudioPlugin.L("识别失败", "OCR failed"));
        }
    }

    private void ResetZoomMenu_Click(object sender, RoutedEventArgs e)
    {
        Opacity = 1.0;
        ApplyZoomCentered(1.0);
        ShowHud(SnapStudioPlugin.L("原始尺寸 100%", "Actual Size 100%"));
    }

    private void FitScreenMenu_Click(object sender, RoutedEventArgs e)
    {
        ApplyZoomCentered(_fitZoom);
        ShowHud(SnapStudioPlugin.L($"全貌 {(int)Math.Round(_zoom * 100)}%", $"Fit {(int)Math.Round(_zoom * 100)}%"));
    }

    private void FlipHorizontalMenu_Click(object sender, RoutedEventArgs e)
    {
        _isFlipped = !_isFlipped;
        FlipTransform.ScaleX = _isFlipped ? -1 : 1;
        ShowHud(_isFlipped
            ? SnapStudioPlugin.L("已水平翻转", "Flipped horizontally")
            : SnapStudioPlugin.L("已恢复方向", "Orientation restored"));
    }

    private void ClickThroughMenu_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        if (ClickThroughMenuItem.IsChecked)
        {
            Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle | Win32Native.WS_EX_TRANSPARENT);
            ShowHud(SnapStudioPlugin.L("已开启鼠标穿透", "Click-through enabled"));
        }
        else
        {
            Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle & ~Win32Native.WS_EX_TRANSPARENT);
            ShowHud(SnapStudioPlugin.L("已关闭鼠标穿透", "Click-through disabled"));
        }
    }

    private void CopyImage()
    {
        try
        {
            Clipboard.SetImage(_sourceImage);
            ShowHud(SnapStudioPlugin.L("已复制原图到剪贴板", "Image copied to clipboard"));
        }
        catch { /* ignore clipboard contention */ }
    }

    private void SaveImage()
    {
        var dlg = new SaveFileDialog
        {
            Title = SnapStudioPlugin.L("保存贴图原图", "Save Pinned Image"),
            Filter = SnapStudioPlugin.L(
                "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg|BMP 图片 (*.bmp)|*.bmp",
                "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg|BMP (*.bmp)|*.bmp"),
            FileName = $"SnapStudio_Pin_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };

        if (Directory.Exists(_defaultSaveDir))
            dlg.InitialDirectory = _defaultSaveDir;

        if (dlg.ShowDialog(this) != true) return;

        BitmapEncoder encoder = Path.GetExtension(dlg.FileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
            ".bmp" => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };

        encoder.Frames.Add(BitmapFrame.Create(_sourceImage));
        using var fs = File.Create(dlg.FileName);
        encoder.Save(fs);
        ShowHud(SnapStudioPlugin.L("已保存原图", "Image saved"));
    }

    protected override void OnClosed(EventArgs e)
    {
        _hudHideTimer.Stop();
        PinnedImage.Source = null;
        Content = null;
        base.OnClosed(e);
    }
}
