using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextBox = System.Windows.Controls.TextBox;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 表格识别结果编辑窗口：对齐合并版原型（可编辑网格 / Markdown / 纯文本三视图，
/// 支持右键增删行列、Ctrl+Z 撤销、导出 CSV、复制 Markdown、粘贴为纯数据 TSV 与粘贴为带格式 HTML 表格）。
/// 全部颜色与按钮样式复用宿主资源键，自动适配浅色/深色主题。
/// </summary>
internal sealed class TableResultWindow : Window
{
    private enum ViewMode { Table, Markdown, PlainText }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private readonly List<List<string>> _rows;
    private readonly Stack<List<List<string>>> _undoStack = new();
    private readonly Func<string, string?, Task<bool>> _copyToClipboard;

    private readonly TextBlock _dimBadge;
    private readonly Border _autoBadge;
    private readonly TextBlock _autoBadgeText;
    private readonly Button _pinBtn;
    private readonly Button _tabTableBtn;
    private readonly Button _tabMdBtn;
    private readonly Button _tabTextBtn;
    private readonly ScrollViewer _gridScroll;
    private readonly Grid _tableGrid;
    private readonly TextBox _previewBox;
    private readonly ScrollBar _extHScroll;
    private readonly TextBlock _hintText;
    private readonly DispatcherTimer _toastTimer;

    private ViewMode _mode = ViewMode.Table;
    private bool _isPinned;
    private bool _suppressCellSync;
    private bool _syncingScroll;

    public TableResultWindow(
        List<List<string>> initialRows,
        long elapsedMs,
        string? autoCopiedMode,
        string engineTag,
        Func<string, string?, Task<bool>> copyToClipboard)
    {
        _rows = CloneMatrix(initialRows);
        _copyToClipboard = copyToClipboard ?? throw new ArgumentNullException(nameof(copyToClipboard));

        Title = TableOcrPlugin.L("表格识别结果", "Table OCR Result");
        Width = 740;
        MinWidth = 600;
        MinHeight = 180;
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height * 0.82);
        SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        SetResourceReference(BackgroundProperty, "ThemeWindowBg");

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 44,
            ResizeBorderThickness = new Thickness(0),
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

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            if (_hintText != null)
            {
                _hintText.Text = TableOcrPlugin.L(
                    "双击改字 · 右键增删行列 · Ctrl+Z 撤销",
                    "Click to edit · Right-click rows/cols · Ctrl+Z undo");
            }
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        // ─── 1. 标题栏 ───
        var titleBar = new Grid { Background = Brushes.Transparent };
        WindowChrome.SetIsHitTestVisibleInChrome(titleBar, true);
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };

        var titleLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0)
        };
        titleLeft.Children.Add(BuildTableIcon());

        var titleLbl = new TextBlock
        {
            Text = TableOcrPlugin.L("表格识别结果", "Table OCR Result"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };
        titleLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        titleLeft.Children.Add(titleLbl);

        _dimBadge = new TextBlock { FontSize = 11 };
        _dimBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        var dimBorder = CreateBadgeBorder(_dimBadge);
        dimBorder.Margin = new Thickness(0, 0, 6, 0);
        titleLeft.Children.Add(dimBorder);

        _autoBadgeText = new TextBlock { FontSize = 11 };
        _autoBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "BrandBlue");
        _autoBadge = CreateBadgeBorder(_autoBadgeText);
        _autoBadge.Visibility = string.IsNullOrEmpty(autoCopiedMode) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.IsNullOrEmpty(autoCopiedMode))
        {
            _autoBadgeText.Text = TableOcrPlugin.L($"已自动复制 · {autoCopiedMode}", $"Auto-copied · {autoCopiedMode}");
        }
        titleLeft.Children.Add(_autoBadge);

        var titleRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };

        _pinBtn = WindowChromeHelper.CreateCaptionButton("GeoPin", "M12 17 L12 22 M9 10.76 A2 2 0 0 1 7.9 12.55 L6.7 13.75 A2 2 0 0 0 6.1 15.17 L6.1 17 L17.9 17 L17.9 15.17 A2 2 0 0 0 17.3 13.75 L16.1 12.55 A2 2 0 0 1 15 10.76 L15 5 A2 2 0 0 0 17 3 L7 3 A2 2 0 0 0 9 5 Z",
            TableOcrPlugin.L("置顶", "Pin on top"));
        _pinBtn.Click += (_, _) =>
        {
            _isPinned = !_isPinned;
            Topmost = _isPinned;
            WindowChromeHelper.SetPinnedState(_pinBtn, _isPinned);
        };

        Button minBtn = WindowChromeHelper.CreateCaptionButton("GeoMinus", "M5 12 L19 12", TableOcrPlugin.L("最小化", "Minimize"));
        minBtn.Margin = new Thickness(4, 0, 0, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;

        Button closeBtn = WindowChromeHelper.CreateCaptionButton("GeoClose", "M18 6 L6 18 M6 6 L18 18", TableOcrPlugin.L("关闭", "Close"), isClose: true);
        closeBtn.Margin = new Thickness(4, 0, 0, 0);
        closeBtn.Click += (_, _) => Close();

        WindowChrome.SetIsHitTestVisibleInChrome(_pinBtn, true);
        WindowChrome.SetIsHitTestVisibleInChrome(minBtn, true);
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);

        titleRight.Children.Add(_pinBtn);
        titleRight.Children.Add(minBtn);
        titleRight.Children.Add(closeBtn);

        titleBar.Children.Add(titleLeft);
        titleBar.Children.Add(titleRight);

        var titleWrap = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = titleBar };
        titleWrap.SetResourceReference(Border.BackgroundProperty, "TitlebarBg");
        titleWrap.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        Grid.SetRow(titleWrap, 0);
        root.Children.Add(titleWrap);

        // ─── 2. 视图切换工具栏 ───
        var subBar = new Grid { Margin = new Thickness(14, 10, 14, 8) };
        var seg = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        _tabTableBtn = CreateTabButton(TableOcrPlugin.L("表格（可编辑）", "Table (Editable)"), ViewMode.Table);
        _tabMdBtn = CreateTabButton("Markdown", ViewMode.Markdown);
        _tabTextBtn = CreateTabButton(TableOcrPlugin.L("纯文本", "Plain Text"), ViewMode.PlainText);
        seg.Children.Add(_tabTableBtn);
        seg.Children.Add(_tabMdBtn);
        seg.Children.Add(_tabTextBtn);

        var elapsedLbl = new TextBlock
        {
            Text = $"{engineTag} · {elapsedMs} ms",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        elapsedLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        subBar.Children.Add(seg);
        subBar.Children.Add(elapsedLbl);
        Grid.SetRow(subBar, 1);
        root.Children.Add(subBar);

        // ─── 3. 编辑/预览正文区 ───
        var bodyWrap = new Border
        {
            Margin = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1)
        };
        bodyWrap.SetResourceReference(Border.BorderBrushProperty, "BorderMedium");
        bodyWrap.SetResourceReference(Border.BackgroundProperty, "InputBg");

        _tableGrid = new Grid();
        _gridScroll = new ScrollViewer
        {
            MaxHeight = 360,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _tableGrid
        };

        _previewBox = new TextBox
        {
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12),
            MinHeight = 48,
            MaxHeight = 360,
            FontSize = 12.5,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            FontFamily = new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI"),
            Visibility = Visibility.Collapsed
        };
        _previewBox.SetResourceReference(BackgroundProperty, "InputBg");
        _previewBox.SetResourceReference(ForegroundProperty, "TextMain");

        _extHScroll = new ScrollBar
        {
            Orientation = Orientation.Horizontal,
            Height = 8,
            Margin = new Thickness(14, 6, 14, 0),
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand,
            Template = CreateMinimalHScrollBarTemplate()
        };
        _gridScroll.ScrollChanged += (_, _) => SyncExternalHScroll();
        _previewBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => SyncExternalHScroll()));
        _extHScroll.Scroll += (_, e) => ApplyExternalHScroll(e.NewValue);
        _extHScroll.ValueChanged += (_, e) =>
        {
            if (!_syncingScroll) ApplyExternalHScroll(e.NewValue);
        };

        var contentHost = new Grid();
        contentHost.SizeChanged += (_, _) =>
        {
            if (contentHost.ActualWidth > 0 && contentHost.ActualHeight > 0)
            {
                contentHost.Clip = new RectangleGeometry(
                    new Rect(0, 0, contentHost.ActualWidth, contentHost.ActualHeight),
                    6, 6);
            }
        };
        contentHost.Children.Add(_gridScroll);
        contentHost.Children.Add(_previewBox);
        bodyWrap.Child = contentHost;

        Grid.SetRow(bodyWrap, 2);
        root.Children.Add(bodyWrap);

        Grid.SetRow(_extHScroll, 3);
        root.Children.Add(_extHScroll);

        // ─── 4. 底栏 ───
        var footGrid = new Grid { Margin = new Thickness(14, 10, 14, 12) };
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _hintText = new TextBlock
        {
            Text = TableOcrPlugin.L(
                "双击改字 · 右键增删行列 · Ctrl+Z 撤销",
                "Click to edit · Right-click rows/cols · Ctrl+Z undo"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 10, 0)
        };
        _hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        Grid.SetColumn(_hintText, 0);
        footGrid.Children.Add(_hintText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button csvBtn = CreateFooterButton(TableOcrPlugin.L("导出 CSV", "Export CSV"), primary: false);
        csvBtn.Click += (_, _) => ExportCsv();

        Button mdBtn = CreateFooterButton(TableOcrPlugin.L("复制 Markdown", "Copy Markdown"), primary: false);
        mdBtn.Click += async (_, _) => await CopyPlainAsync(TableFormatter.ToMarkdown(_rows), "Markdown");

        Button tsvBtn = CreateFooterButton(TableOcrPlugin.L("粘贴为纯数据", "Paste Data (TSV)"), primary: false);
        tsvBtn.ToolTip = TableOcrPlugin.L("仅写 TSV 纯文本，粘到 Excel/WPS 只填数据不改样式", "Copy TSV plain text for Excel/WPS");
        tsvBtn.Click += async (_, _) => await CopyTableAsync(asHtml: false);

        Button htmlBtn = CreateFooterButton(TableOcrPlugin.L("粘贴为表格", "Paste Table"), primary: true);
        htmlBtn.Margin = new Thickness(0);
        htmlBtn.ToolTip = TableOcrPlugin.L("写 CF_HTML 表格，粘到 Word/飞书/Notion 直接成表", "Copy formatted HTML table");
        htmlBtn.Click += async (_, _) => await CopyTableAsync(asHtml: true);

        actions.Children.Add(csvBtn);
        actions.Children.Add(mdBtn);
        actions.Children.Add(tsvBtn);
        actions.Children.Add(htmlBtn);
        Grid.SetColumn(actions, 1);
        footGrid.Children.Add(actions);

        var footWrap = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 10, 0, 0), Child = footGrid };
        footWrap.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        Grid.SetRow(footWrap, 4);
        root.Children.Add(footWrap);

        PreviewKeyDown += OnWindowPreviewKeyDown;
        RebuildGrid();
        int colCount = _rows.Count > 0 ? _rows[0].Count : 0;
        if (colCount <= 1)
        {
            SwitchView(ViewMode.PlainText);
            _autoBadgeText.Text = TableOcrPlugin.L("未检测到多列表格 · 已按行整理", "No multi-column table · Plain text");
            _autoBadge.Visibility = Visibility.Visible;
        }
        else
        {
            SwitchView(ViewMode.Table);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && _undoStack.Count > 0)
        {
            // 若焦点正在文本框编辑且未失去焦点，先允许表格结构撤销
            List<List<string>> prev = _undoStack.Pop();
            _rows.Clear();
            _rows.AddRange(prev);
            RebuildGrid();
            ShowToast(TableOcrPlugin.L("已撤销上一步表格修改", "Undid last table edit"));
            e.Handled = true;
        }
    }

    private void SwitchView(ViewMode mode)
    {
        _mode = mode;
        _gridScroll.Visibility = mode == ViewMode.Table ? Visibility.Visible : Visibility.Collapsed;
        _previewBox.Visibility = mode == ViewMode.Table ? Visibility.Collapsed : Visibility.Visible;

        if (mode == ViewMode.Markdown)
        {
            _previewBox.TextWrapping = TextWrapping.NoWrap;
            _previewBox.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            _previewBox.Text = TableFormatter.ToMarkdown(_rows);
        }
        else if (mode == ViewMode.PlainText)
        {
            _previewBox.TextWrapping = TextWrapping.Wrap;
            _previewBox.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _previewBox.Text = TableFormatter.ToPlainText(_rows);
        }

        UpdateTabVisual(_tabTableBtn, mode == ViewMode.Table);
        UpdateTabVisual(_tabMdBtn, mode == ViewMode.Markdown);
        UpdateTabVisual(_tabTextBtn, mode == ViewMode.PlainText);
        Dispatcher.BeginInvoke(SyncExternalHScroll, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static void UpdateTabVisual(Button btn, bool active)
    {
        btn.ClearValue(BackgroundProperty);
        btn.ClearValue(ForegroundProperty);
        btn.Style = Application.Current?.TryFindResource(active ? "PrimaryButton" : "ModernButton") as Style;
    }

    private void RebuildGrid()
    {
        _suppressCellSync = true;
        try
        {
            _tableGrid.Children.Clear();
            _tableGrid.RowDefinitions.Clear();
            _tableGrid.ColumnDefinitions.Clear();

            int rowCount = Math.Max(1, _rows.Count);
            int colCount = Math.Max(1, _rows.Max(r => r.Count));
            foreach (var r in _rows) while (r.Count < colCount) r.Add("");

            // 单列表格自动换行免横向滚动；多列表格隐藏内置横条，由外置独立细滚动条控制
            _gridScroll.HorizontalScrollBarVisibility = colCount <= 1
                ? ScrollBarVisibility.Disabled
                : ScrollBarVisibility.Hidden;

            _dimBadge.Text = TableOcrPlugin.L($"{rowCount} 行 × {colCount} 列", $"{rowCount} × {colCount}");

            // 列定义：第 0 列为行号，其余列等分并保留最小宽度
            _tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            for (int c = 0; c < colCount; c++)
            {
                _tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 96 });
            }

            for (int r = 0; r < rowCount; r++)
            {
                _tableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                // 行号格
                var numLbl = new TextBlock
                {
                    Text = r == 0 ? "#" : r.ToString(),
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                numLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
                var numBorder = new Border
                {
                    BorderThickness = new Thickness(0, 0, 1, r < rowCount - 1 ? 1 : 0),
                    Padding = new Thickness(4, 6, 4, 6),
                    Child = numLbl
                };
                numBorder.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
                numBorder.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");
                Grid.SetRow(numBorder, r);
                Grid.SetColumn(numBorder, 0);
                _tableGrid.Children.Add(numBorder);

                for (int c = 0; c < colCount; c++)
                {
                    int rowIndex = r;
                    int colIndex = c;
                    string text = _rows[rowIndex][colIndex];

                    var cellBox = new TextBox
                    {
                        Text = text,
                        BorderThickness = new Thickness(0),
                        Background = Brushes.Transparent,
                        FontSize = 12.5,
                        FontWeight = rowIndex == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                        Padding = new Thickness(8, 6, 8, 6),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        AcceptsReturn = false
                    };
                    cellBox.SetResourceReference(ForegroundProperty, "TextMain");
                    cellBox.GotFocus += (_, _) => PushUndoSnapshot();
                    cellBox.TextChanged += (_, _) =>
                    {
                        if (_suppressCellSync) return;
                        _rows[rowIndex][colIndex] = cellBox.Text;
                    };
                    cellBox.PreviewKeyDown += (_, e) => HandleCellNavigation(rowIndex, colIndex, rowCount, colCount, e);
                    cellBox.ContextMenu = BuildCellContextMenu(rowIndex, colIndex);

                    var cellBorder = new Border
                    {
                        BorderThickness = new Thickness(0, 0, colIndex < colCount - 1 ? 1 : 0, rowIndex < rowCount - 1 ? 1 : 0),
                        Child = cellBox
                    };
                    cellBorder.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
                    if (rowIndex == 0 || string.IsNullOrEmpty(text))
                    {
                        cellBorder.SetResourceReference(Border.BackgroundProperty, rowIndex == 0 ? "ThemeHoverBg" : "CardBg");
                    }

                    Grid.SetRow(cellBorder, r);
                    Grid.SetColumn(cellBorder, c + 1);
                    _tableGrid.Children.Add(cellBorder);
                }
            }
        }
        finally
        {
            _suppressCellSync = false;
        }
    }

    private void HandleCellNavigation(int r, int c, int rowCount, int colCount, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        int nextR = (r + 1 < rowCount) ? r + 1 : r;
        FocusCell(nextR, c);
        e.Handled = true;
    }

    private void FocusCell(int targetR, int targetC)
    {
        foreach (UIElement el in _tableGrid.Children)
        {
            if (Grid.GetRow(el) == targetR && Grid.GetColumn(el) == targetC + 1 &&
                el is Border border && border.Child is TextBox tb)
            {
                tb.Focus();
                tb.SelectAll();
                break;
            }
        }
    }

    private ContextMenu BuildCellContextMenu(int r, int c) =>
        TableContextMenuHelper.BuildCellContextMenu(r, c, InsertRow, InsertCol, DeleteRow, DeleteCol);

    private void InsertRow(int index)
    {
        PushUndoSnapshot();
        int cols = Math.Max(1, _rows[0].Count);
        var newRow = new List<string>(cols);
        for (int i = 0; i < cols; i++) newRow.Add("");
        _rows.Insert(Math.Clamp(index, 0, _rows.Count), newRow);
        RebuildGrid();
    }

    private void InsertCol(int index)
    {
        PushUndoSnapshot();
        int colIdx = Math.Clamp(index, 0, _rows[0].Count);
        foreach (var row in _rows) row.Insert(colIdx, "");
        RebuildGrid();
    }

    private void DeleteRow(int index)
    {
        if (_rows.Count <= 1) return;
        PushUndoSnapshot();
        _rows.RemoveAt(Math.Clamp(index, 0, _rows.Count - 1));
        RebuildGrid();
    }

    private void DeleteCol(int index)
    {
        if (_rows[0].Count <= 1) return;
        PushUndoSnapshot();
        int colIdx = Math.Clamp(index, 0, _rows[0].Count - 1);
        foreach (var row in _rows)
        {
            if (colIdx < row.Count) row.RemoveAt(colIdx);
        }
        RebuildGrid();
    }

    private void PushUndoSnapshot()
    {
        var snap = CloneMatrix(_rows);
        if (_undoStack.Count > 0 && MatrixEquals(_undoStack.Peek(), snap)) return;
        _undoStack.Push(snap);
    }

    private async Task CopyTableAsync(bool asHtml)
    {
        string tsv = TableFormatter.ToTsv(_rows);
        string? html = asHtml ? TableFormatter.ToHtmlFragment(_rows) : null;
        bool ok = await _copyToClipboard(tsv, html);
        if (!ok)
        {
            try { Clipboard.SetText(tsv); ok = true; } catch { }
        }
        ShowToast(ok
            ? (asHtml
                ? TableOcrPlugin.L("已复制带格式表格（CF_HTML）", "Copied formatted table (HTML)")
                : TableOcrPlugin.L("已复制纯数据（TSV）", "Copied plain data (TSV)"))
            : TableOcrPlugin.L("剪贴板写入失败，请重试", "Clipboard write failed, please retry"));
    }

    private async Task CopyPlainAsync(string text, string label)
    {
        bool ok = await _copyToClipboard(text, null);
        if (!ok)
        {
            try { Clipboard.SetText(text); ok = true; } catch { }
        }
        ShowToast(ok
            ? TableOcrPlugin.L($"已复制 {label}", $"Copied {label}")
            : TableOcrPlugin.L("剪贴板写入失败，请重试", "Clipboard write failed, please retry"));
    }

    private ScrollViewer? GetActiveHorizontalScrollViewer()
    {
        if (_mode == ViewMode.Table) return _gridScroll;
        return FindVisualChild<ScrollViewer>(_previewBox);
    }

    private void SyncExternalHScroll()
    {
        var sv = GetActiveHorizontalScrollViewer();
        if (sv == null || sv.ScrollableWidth <= 1.0)
        {
            _extHScroll.Visibility = Visibility.Collapsed;
            return;
        }
        _syncingScroll = true;
        try
        {
            _extHScroll.Minimum = 0;
            _extHScroll.Maximum = sv.ScrollableWidth;
            _extHScroll.ViewportSize = sv.ViewportWidth;
            _extHScroll.Value = sv.HorizontalOffset;
            _extHScroll.Visibility = Visibility.Visible;
        }
        finally
        {
            _syncingScroll = false;
        }
    }

    private void ApplyExternalHScroll(double offset)
    {
        var sv = GetActiveHorizontalScrollViewer();
        if (sv == null) return;
        _syncingScroll = true;
        try { sv.ScrollToHorizontalOffset(offset); }
        finally { _syncingScroll = false; }
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T matched) return matched;
            var nested = FindVisualChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private static ControlTemplate CreateMinimalHScrollBarTemplate()
    {
        const string xaml = """
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="ScrollBar">
                <Border Background="#FFF1F5F9" CornerRadius="4">
                    <Track x:Name="PART_Track" IsDirectionReversed="False">
                        <Track.DecreaseRepeatButton>
                            <RepeatButton Command="ScrollBar.PageLeftCommand" Opacity="0" Focusable="False" />
                        </Track.DecreaseRepeatButton>
                        <Track.Thumb>
                            <Thumb>
                                <Thumb.Template>
                                    <ControlTemplate TargetType="Thumb">
                                        <Border x:Name="ThumbBd" Background="#FF94A3B8" CornerRadius="4" Margin="0,1" />
                                        <ControlTemplate.Triggers>
                                            <Trigger Property="IsMouseOver" Value="True">
                                                <Setter TargetName="ThumbBd" Property="Background" Value="#FF64748B" />
                                            </Trigger>
                                            <Trigger Property="IsDragging" Value="True">
                                                <Setter TargetName="ThumbBd" Property="Background" Value="#FF475569" />
                                            </Trigger>
                                        </ControlTemplate.Triggers>
                                    </ControlTemplate>
                                </Thumb.Template>
                            </Thumb>
                        </Track.Thumb>
                        <Track.IncreaseRepeatButton>
                            <RepeatButton Command="ScrollBar.PageRightCommand" Opacity="0" Focusable="False" />
                        </Track.IncreaseRepeatButton>
                    </Track>
                </Border>
            </ControlTemplate>
            """;
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    private void ExportCsv()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"table_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog(this) != true) return;

        string csv = TableFormatter.ToCsv(_rows);
        File.WriteAllText(dlg.FileName, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        ShowToast(TableOcrPlugin.L($"已导出：{System.IO.Path.GetFileName(dlg.FileName)}", $"Exported: {System.IO.Path.GetFileName(dlg.FileName)}"));
    }

    private void ShowToast(string message)
    {
        _hintText.Text = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private Button CreateTabButton(string label, ViewMode mode)
    {
        var btn = new Button
        {
            Content = label,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 12,
            Style = Application.Current?.TryFindResource("ModernButton") as Style
        };
        btn.Click += (_, _) => SwitchView(mode);
        return btn;
    }

    private Button CreateFooterButton(string label, bool primary)
    {
        var btn = new Button
        {
            Content = label,
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 12,
            Style = Application.Current?.TryFindResource(primary ? "PrimaryButton" : "ModernButton") as Style
        };
        return btn;
    }

    private static UIElement BuildTableIcon()
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M3 5 A2 2 0 0 1 5 3 L19 3 A2 2 0 0 1 21 5 L21 19 A2 2 0 0 1 19 21 L5 21 A2 2 0 0 1 3 19 Z M3 9 L21 9 M3 15 L21 15 M9 3 L9 21"),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "BrandBlue");
        return icon;
    }

    private static Border CreateBadgeBorder(UIElement child)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 2, 7, 2),
            Child = child
        };
        b.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");
        b.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        return b;
    }

    private static List<List<string>> CloneMatrix(List<List<string>> src)
    {
        var copy = new List<List<string>>(src.Count);
        foreach (var row in src) copy.Add(new List<string>(row));
        return copy;
    }

    private static bool MatrixEquals(List<List<string>> a, List<List<string>> b)
    {
        if (a.Count != b.Count) return false;
        for (int r = 0; r < a.Count; r++)
        {
            if (a[r].Count != b[r].Count) return false;
            for (int c = 0; c < a[r].Count; c++)
            {
                if (!string.Equals(a[r][c], b[r][c], StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }

    protected override void OnClosed(EventArgs e)
    {
        Content = null;
        base.OnClosed(e);
    }
}
