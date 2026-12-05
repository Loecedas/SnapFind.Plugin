using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 表格结构模型（SLANet_plus）的 Fluent 风格下载进度与结果弹窗，
/// 替代系统右下角通知与原生 MessageBox。
/// </summary>
internal sealed class ModelDownloadWindow : Window
{
    private readonly string _pluginDataDir;
    private CancellationTokenSource? _cts;
    private bool _isDownloading;

    private readonly TextBlock _titleText;
    private readonly TextBlock _srcText;
    private readonly Border _progTrack;
    private readonly Border _progBar;
    private readonly TextBlock _subText;
    private readonly TextBlock _tipText;
    private readonly Button _secButton;
    private readonly Button _actButton;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public ModelDownloadWindow(string pluginDataDir)
    {
        _pluginDataDir = pluginDataDir;

        Title = TableOcrPlugin.L("下载 SLANet_plus 模型", "Download SLANet_plus Model");
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.SingleBorderWindow;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Topmost = true;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "ThemeWindowBg");

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 44,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
            CornerRadius = new CornerRadius(8, 8, 0, 0)
        });

        SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                int corner = 2;
                _ = DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
            }
            catch { }
        };

        var root = new StackPanel();

        // 1. 标题栏
        var titleBar = CreateTitleBar();
        root.Children.Add(titleBar);

        var bodyWrap = new Border { Padding = new Thickness(16, 14, 16, 6) };
        var bodyCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14)
        };
        bodyCard.SetResourceReference(Border.BackgroundProperty, "CardBg");
        bodyCard.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var body = new StackPanel();

        var headGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _titleText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");

        _srcText = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        _srcText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        Grid.SetColumn(_srcText, 1);

        headGrid.Children.Add(_titleText);
        headGrid.Children.Add(_srcText);
        body.Children.Add(headGrid);

        _progTrack = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 12)
        };
        _progTrack.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");

        _progBar = new Border
        {
            Height = 6,
            Width = 0,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _progBar.SetResourceReference(Border.BackgroundProperty, "BrandBlue");
        _progTrack.Child = _progBar;
        _progTrack.SizeChanged += (_, _) => UpdateProgressRatio(_lastRatio);
        body.Children.Add(_progTrack);

        _subText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18
        };
        _subText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        body.Children.Add(_subText);

        bodyCard.Child = body;
        bodyWrap.Child = bodyCard;
        root.Children.Add(bodyWrap);

        var footBorder = new Border
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(16, 8, 16, 14)
        };

        var footGrid = new Grid();
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _tipText = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tipText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(btnPanel, 1);

        _secButton = new Button
        {
            Content = TableOcrPlugin.L("关闭", "Close"),
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand
        };
        WindowChromeHelper.ApplyActionStyle(_secButton, primary: false);
        _secButton.Click += (_, _) => _secAction?.Invoke();

        _actButton = new Button
        {
            Content = TableOcrPlugin.L("取消", "Cancel"),
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Cursor = Cursors.Hand
        };
        WindowChromeHelper.ApplyActionStyle(_actButton, primary: false);
        _actButton.Click += OnActionClick;

        btnPanel.Children.Add(_secButton);
        btnPanel.Children.Add(_actButton);

        footGrid.Children.Add(_tipText);
        footGrid.Children.Add(btnPanel);
        footBorder.Child = footGrid;
        root.Children.Add(footBorder);

        Content = root;

        Closed += (_, _) => _cts?.Cancel();
        Loaded += (_, _) =>
        {
            if (TableModelManager.IsModelReady(_pluginDataDir))
                SetAlreadyReadyState(TableModelManager.GetModelPath(_pluginDataDir));
            else
                _ = StartDownloadAsync();
        };
    }

    private double _lastRatio;
    private Action? _currentAction;
    private Action? _secAction;

    private Border CreateTitleBar()
    {
        var bar = new Border
        {
            Height = 44,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 0, 0, 0)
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
            Data = Geometry.Parse("M21 15 L21 19 A2 2 0 0 1 19 21 L5 21 A2 2 0 0 1 3 19 L3 15 M7 10 L12 15 L17 10 M12 15 L12 3"),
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

        Button closeBtn;
        if (TryFindResource("CloseButtonStyle") is Style closeStyle)
        {
            closeBtn = new Button
            {
                Style = closeStyle,
                Width = 44,
                Height = 44,
                Focusable = false,
                Padding = new Thickness(0),
                ToolTip = TableOcrPlugin.L("关闭", "Close")
            };
        }
        else
        {
            closeBtn = WindowChromeHelper.CreateCaptionButton(
                "GeoClose",
                "M18 6 L6 18 M6 6 L18 18",
                TableOcrPlugin.L("关闭", "Close"),
                isClose: true);
            closeBtn.Margin = new Thickness(0, 0, 8, 0);
        }
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => Close();
        Grid.SetColumn(closeBtn, 1);

        grid.Children.Add(left);
        grid.Children.Add(closeBtn);
        bar.Child = grid;
        return bar;
    }

    private void OnActionClick(object sender, RoutedEventArgs e) => _currentAction?.Invoke();

    private void UpdateProgressRatio(double ratio)
    {
        _lastRatio = Math.Clamp(ratio, 0, 1);
        double trackW = _progTrack.ActualWidth;
        if (trackW > 0)
            _progBar.Width = Math.Max(0, trackW * _lastRatio);
    }

    private async Task StartDownloadAsync()
    {
        if (_isDownloading) return;
        _isDownloading = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        SetDownloadingState();

        string modelPath = TableModelManager.GetModelPath(_pluginDataDir);
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            if (p.TotalBytes is > 0)
            {
                double ratio = (double)p.BytesRead / p.TotalBytes.Value;
                int pct = Math.Clamp((int)(ratio * 100), 0, 100);
                UpdateProgressRatio(ratio);
                _srcText.Text = TableOcrPlugin.L($"来源：{p.SourceName} · {pct}%", $"Source: {p.SourceName} · {pct}%");
            }
            else if (p.BytesRead > 0)
            {
                double mb = p.BytesRead / (1024.0 * 1024.0);
                _srcText.Text = TableOcrPlugin.L($"来源：{p.SourceName} · {mb:F1} MB", $"Source: {p.SourceName} · {mb:F1} MB");
            }
            else
            {
                _srcText.Text = TableOcrPlugin.L($"正在连接 {p.SourceName}…", $"Connecting {p.SourceName}...");
            }
        });

        try
        {
            var (ok, source, err) = await TableModelManager.DownloadModelAsync(
                _pluginDataDir,
                progress: null,
                cancellationToken: _cts.Token,
                detailedProgress: progress);

            if (ok)
            {
                double mb = 7.4;
                try { mb = new FileInfo(modelPath).Length / (1024.0 * 1024.0); } catch { }
                SetDoneState(source, mb, modelPath);
            }
            else
            {
                SetFailState(err ?? TableOcrPlugin.L("所有镜像源均无法访问。", "All download sources failed."));
            }
        }
        catch (OperationCanceledException)
        {
            // 用户主动取消或关闭窗口
        }
        finally
        {
            _isDownloading = false;
        }
    }

    private void SetDownloadingState()
    {
        _titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        _titleText.Text = TableOcrPlugin.L("正在下载 slanet-plus.onnx…", "Downloading slanet-plus.onnx...");
        _srcText.Text = TableOcrPlugin.L("来源：魔搭社区 · 0%", "Source: ModelScope · 0%");
        _progBar.SetResourceReference(Border.BackgroundProperty, "BrandBlue");
        UpdateProgressRatio(0.03);
        _subText.Text = TableOcrPlugin.L(
            $"存放路径：{TableModelManager.GetModelPath(_pluginDataDir)}",
            $"Path: {TableModelManager.GetModelPath(_pluginDataDir)}");
        _tipText.Text = TableOcrPlugin.L("正在从国内节点高速获取", "Fetching from fastest mirror");

        _secButton.Visibility = Visibility.Collapsed;
        _actButton.Content = TableOcrPlugin.L("取消", "Cancel");
        WindowChromeHelper.ApplyActionStyle(_actButton, primary: false);
        _currentAction = () =>
        {
            _cts?.Cancel();
            Close();
        };
    }

    private void SetDoneState(string source, double sizeMb, string path)
    {
        _titleText.Foreground = WindowChromeHelper.SuccessBrush;
        _titleText.Text = TableOcrPlugin.L("✓ 模型下载完成，已启用 SLANet_plus", "✓ Model Ready · SLANet_plus Enabled");
        _srcText.Text = TableOcrPlugin.L($"来源：{source} · {sizeMb:F1} MB", $"Source: {source} · {sizeMb:F1} MB");
        _progBar.Background = WindowChromeHelper.SuccessBrush;
        UpdateProgressRatio(1.0);
        _subText.Text = TableOcrPlugin.L($"存放路径：{path}", $"Saved to: {path}");
        _tipText.Text = TableOcrPlugin.L("下次表格识别将自动生效", "Active on next table capture");

        _secButton.Visibility = Visibility.Collapsed;
        _actButton.Content = TableOcrPlugin.L("完成", "Done");
        WindowChromeHelper.ApplyActionStyle(_actButton, primary: true);
        _currentAction = Close;
    }

    private void SetAlreadyReadyState(string path)
    {
        double sizeMb = 0;
        try { sizeMb = new FileInfo(path).Length / (1024.0 * 1024.0); } catch { }

        _titleText.Foreground = WindowChromeHelper.SuccessBrush;
        _titleText.Text = TableOcrPlugin.L("✓ 模型已就绪，已启用 SLANet_plus", "✓ Model Ready · SLANet_plus Enabled");
        _srcText.Text = TableOcrPlugin.L($"本地模型 · {sizeMb:F1} MB", $"Local · {sizeMb:F1} MB");
        _progBar.Background = WindowChromeHelper.SuccessBrush;
        UpdateProgressRatio(1.0);
        _subText.Text = TableOcrPlugin.L($"存放路径：{path}", $"Path: {path}");
        _tipText.Text = TableOcrPlugin.L("无需重复下载；如需更新可点左侧按钮", "Already ready; click Re-download only if needed");

        _secButton.Content = TableOcrPlugin.L("重新下载", "Re-download");
        _secButton.Visibility = Visibility.Visible;
        _secAction = () => _ = StartDownloadAsync();

        _actButton.Content = TableOcrPlugin.L("完成", "Done");
        WindowChromeHelper.ApplyActionStyle(_actButton, primary: true);
        _currentAction = Close;
    }

    private void SetFailState(string reason)
    {
        _titleText.Foreground = WindowChromeHelper.DangerBrush;
        _titleText.Text = TableOcrPlugin.L("模型下载未成功", "Model Download Failed");
        _srcText.Text = TableOcrPlugin.L("已尝试 3 个镜像源", "Tried 3 mirrors");
        _progBar.Background = WindowChromeHelper.DangerBrush;
        UpdateProgressRatio(1.0);
        _subText.Text = TableOcrPlugin.L(
            $"原因：{reason}。请检查网络或代理设置后重试。",
            $"Reason: {reason}. Check network or proxy settings and retry.");
        _tipText.Text = TableOcrPlugin.L("未下载前仍可使用本地坐标聚类识别", "Local clustering remains available");

        _secButton.Content = TableOcrPlugin.L("关闭", "Close");
        _secButton.Visibility = Visibility.Visible;
        _secAction = Close;
        _actButton.Content = TableOcrPlugin.L("重试下载", "Retry");
        WindowChromeHelper.ApplyActionStyle(_actButton, primary: true);
        _currentAction = () => _ = StartDownloadAsync();
    }
}
