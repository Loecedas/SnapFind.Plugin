using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Clipboard = System.Windows.Clipboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SnapFind.Plugin.SnapStudio;

public partial class PinWindow : Window
{
    private readonly BitmapSource _sourceImage;
    private readonly string _defaultSaveDir;
    private readonly double _baseWidth;
    private readonly double _baseHeight;
    private double _zoom = 1.0;
    private bool _isFlipped;
    private readonly DispatcherTimer _hudHideTimer;

    public PinWindow(
        BitmapSource image,
        double dpiScaleX,
        double dpiScaleY,
        double? initialLeft = null,
        double? initialTop = null,
        string? defaultSaveDir = null)
    {
        ThemeHelper.ApplyPaletteResources(this);
        InitializeComponent();

        _sourceImage = image;
        _defaultSaveDir = string.IsNullOrWhiteSpace(defaultSaveDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : defaultSaveDir;

        PinnedImage.Source = image;

        double sx = dpiScaleX > 0.1 ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0.1 ? dpiScaleY : 1.0;
        _baseWidth = Math.Max(32, image.PixelWidth / sx);
        _baseHeight = Math.Max(32, image.PixelHeight / sy);

        Width = _baseWidth + 16;
        Height = _baseHeight + 16;

        if (initialLeft.HasValue && initialTop.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = initialLeft.Value - 8;
            Top = initialTop.Value - 8;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        _hudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
        _hudHideTimer.Tick += (_, _) =>
        {
            HudBadge.Visibility = Visibility.Collapsed;
            _hudHideTimer.Stop();
        };
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1)
        {
            try { DragMove(); } catch { /* ignore drag cancellation */ }
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Close();

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            double delta = e.Delta > 0 ? 0.08 : -0.08;
            Opacity = Math.Clamp(Opacity + delta, 0.2, 1.0);
            ShowHud($"透明度 {(int)Math.Round(Opacity * 100)}%");
            return;
        }

        double factor = e.Delta > 0 ? 1.1 : 0.9;
        double newZoom = Math.Clamp(_zoom * factor, 0.15, 5.0);
        ApplyZoom(newZoom);
        ShowHud($"缩放 {(int)Math.Round(_zoom * 100)}%");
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
            ApplyZoom(1.0);
            ShowHud("缩放 100%");
        }
    }

    private void ApplyZoom(double targetZoom)
    {
        double centerX = Left + Width / 2.0;
        double centerY = Top + Height / 2.0;

        _zoom = targetZoom;
        Width = Math.Max(48, _baseWidth * _zoom + 16);
        Height = Math.Max(48, _baseHeight * _zoom + 16);

        Left = centerX - Width / 2.0;
        Top = centerY - Height / 2.0;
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

    private void ResetZoomMenu_Click(object sender, RoutedEventArgs e)
    {
        ApplyZoom(1.0);
        Opacity = 1.0;
        ShowHud("已重置 (100%)");
    }

    private void FlipHorizontalMenu_Click(object sender, RoutedEventArgs e)
    {
        _isFlipped = !_isFlipped;
        FlipTransform.ScaleX = _isFlipped ? -1 : 1;
        ShowHud(_isFlipped ? "已水平翻转" : "已恢复方向");
    }

    private void ClickThroughMenu_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        if (ClickThroughMenuItem.IsChecked)
        {
            Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle | Win32Native.WS_EX_TRANSPARENT);
            ShowHud("已开启鼠标穿透");
        }
        else
        {
            Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle & ~Win32Native.WS_EX_TRANSPARENT);
            ShowHud("已关闭鼠标穿透");
        }
    }

    private void CopyImage()
    {
        try
        {
            Clipboard.SetImage(_sourceImage);
            ShowHud("已复制到剪贴板");
        }
        catch { /* ignore clipboard contention */ }
    }

    private void SaveImage()
    {
        var dlg = new SaveFileDialog
        {
            Title = "保存贴图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg|BMP 图片 (*.bmp)|*.bmp",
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
        ShowHud("已保存");
    }

    protected override void OnClosed(EventArgs e)
    {
        _hudHideTimer.Stop();
        base.OnClosed(e);
    }
}
