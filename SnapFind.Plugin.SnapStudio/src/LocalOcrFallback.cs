using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;

namespace SnapFind.Plugin.SnapStudio;

public static class LocalOcrFallback
{
    public static async Task<string> RecognizeAsync(BitmapSource source)
    {
        if (source == null) return string.Empty;

        var bgra32 = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int w = bgra32.PixelWidth;
        int h = bgra32.PixelHeight;
        int stride = w * 4;
        byte[] buffer = new byte[stride * h];
        bgra32.CopyPixels(buffer, stride, 0);

        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("zh-Hans-CN"))
                     ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));

        if (engine == null || w > OcrEngine.MaxImageDimension || h > OcrEngine.MaxImageDimension)
            return string.Empty;

        using var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        sb.CopyFromBuffer(buffer.AsBuffer());
        var res = await engine.RecognizeAsync(sb);
        if (res == null || res.Lines.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        foreach (var line in res.Lines)
        {
            if (builder.Length > 0) builder.AppendLine();
            builder.Append(line.Text);
        }
        return builder.ToString();
    }

    public static void ShowResultWindow(string text, Rect anchorDip)
    {
        var win = new Window
        {
            Title = "OCR 文字识别结果 (SnapStudio)",
            Width = 460,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Math.Max(20, anchorDip.Left),
            Top = Math.Max(20, anchorDip.Top + 20),
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Topmost = true
        };

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var box = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(text) ? "（未识别到清晰文字）" : text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10),
            FontSize = 13.5,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            BorderThickness = new Thickness(1)
        };
        Grid.SetRow(box, 0);
        root.Children.Add(box);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };

        var copyBtn = new Button
        {
            Content = "复制全部文字",
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0)
        };
        copyBtn.Click += (_, _) =>
        {
            try { Clipboard.SetText(box.Text); } catch { }
            copyBtn.Content = "已复制";
        };

        var closeBtn = new Button
        {
            Content = "关闭",
            Height = 30,
            Width = 72,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            BorderThickness = new Thickness(1)
        };
        closeBtn.Click += (_, _) => win.Close();

        actions.Children.Add(copyBtn);
        actions.Children.Add(closeBtn);
        Grid.SetRow(actions, 1);
        root.Children.Add(actions);

        win.Content = root;
        win.Show();
        win.Activate();
    }
}
