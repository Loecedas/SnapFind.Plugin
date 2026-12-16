using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.ClipboardHistory;

/// <summary>
/// 单栏（392px）自适应高度剪贴板历史浮窗（2.0）：
/// - 五角星收藏图标 + 底部元数据行 150ms CubicEase 滑入/淡出悬停过渡
/// - 智能卡片：色值色块、HTTP 链接、代码块、截图/图片文件缩略图（带分辨率角标）
/// - 默认按需点击「OCR 识字」，绝不后台偷跑唤醒 SnapFind OCR 引擎
/// - 支持回车/双击极速写回、卡片一键忽略来源应用、齿轮隐藏浮窗直达宿主完整设置
/// </summary>
public sealed class ClipboardHistoryWindow : Window
{
    private readonly IHostServices _host;
    private readonly ClipboardStore _store;
    private readonly ClipboardMonitor _monitor;
    private readonly BackgroundOcrQueue _ocrQueue;
    private readonly Func<ClipboardConfig> _getConfig;

    private readonly TextBox _searchBox;
    private readonly TextBlock _searchPlaceholder;
    private readonly Button _clearSearchBtn;
    private readonly Button _filterBtn;
    private readonly Ellipse _filterActiveDot;
    private readonly Ellipse _recordDot;
    private readonly Button _recordBtn;
    private readonly Button _pinWindowBtn;
    private bool _isWindowPinned;
    private readonly StackPanel _tabsPanel;
    private readonly StackPanel _listPanel;
    private readonly ScrollViewer _listScroll;
    private readonly TextBlock _footerStatusText;
    private readonly Grid _footerNormalGrid;
    private readonly Grid _footerBatchGrid;
    private readonly TextBlock _batchCountText;

    private readonly Border _shellBorder;
    private readonly TranslateTransform _shellTranslate;
    private bool _isClosingAnim;

    private readonly Border _activeFilterStrip;
    private readonly StackPanel _activeFilterChipsPanel;
    private readonly Border _filterBackdrop;
    private readonly Border _filterFlyout;
    private readonly TranslateTransform _filterFlyoutTranslate;
    private bool _isFilterOpen;
    private bool _isFilterClosingAnim;
    private readonly Button _filterAppSelectBtn;
    private readonly TextBlock _filterAppSelectText;
    private readonly Border _filterAppMenuBorder;
    private readonly TranslateTransform _filterAppMenuTranslate;
    private readonly StackPanel _filterAppMenuList;
    private bool _isFilterAppMenuOpen;
    private readonly UniformGrid _filterDateGrid;
    private readonly TextBlock _filterMatchText;
    private readonly Button _filterResetBtn;

    private readonly Popup _bubblePopup;
    private readonly StackPanel _bubbleRoot;
    private readonly Border _bubbleCardBorder;
    private readonly TranslateTransform _bubbleCardTranslate;
    private readonly FrameworkElement _bubbleArrowTop;
    private readonly FrameworkElement _bubbleArrowBottom;
    private readonly TextBlock _bubbleHeaderText;
    private readonly Button _bubbleStarBtn;
    private readonly ContentControl _bubbleBodyHost;
    private readonly StackPanel _bubbleFooterPanel;

    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _outsideClickTimer;
    private readonly DispatcherTimer _copyFlashTimer;
    private string _lastFooterStats = "";

    private const int PageBatchSize = 50;
    private List<ClipboardEntry> _visibleItems = new();
    private int _renderedCount;
    private Button? _loadMoreBtn;
    private IntPtr _previousForegroundHwnd = IntPtr.Zero;
    private IntPtr _previousFocusHwnd = IntPtr.Zero;
    private bool _isDragging;
    private readonly Dictionary<string, Border> _cardMap = new();
    private readonly Dictionary<string, CardOcrRefs> _cardOcrRefs = new();

    private sealed class CardOcrRefs
    {
        public TextBlock? CaptionText;
        public TextBlock? FormatBadgeText;
        public Button? OcrActionBtn;
    }
    private readonly HashSet<string> _selectedIds = new(StringComparer.OrdinalIgnoreCase);
    private string? _selectedId;
    private string? _selectionAnchorId;
    private string? _bubbleEntryId;
    private string? _pendingHoverId;
    private bool _bubblePlainMode;
    private bool _bubbleImageOcrMode;

    private string _activeTab = "all"; // all | text | image | link | color | starred
    private string? _filterApp;
    private DateRangeFilter _filterDate = DateRangeFilter.All;

    public ClipboardHistoryWindow(
        IHostServices host,
        ClipboardStore store,
        ClipboardMonitor monitor,
        BackgroundOcrQueue ocrQueue,
        Func<ClipboardConfig> getConfig)
    {
        _host = host;
        _store = store;
        _monitor = monitor;
        _ocrQueue = ocrQueue;
        _getConfig = getConfig;

        Title = ClipboardHistoryPlugin.L("剪贴板历史", "Clipboard History");
        Width = 392; // 与宿主 ResultWindow 一致：原生 DWM 边框与硬件阴影，不再额外留白
        MinHeight = 180;
        MaxHeight = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.SingleBorderWindow;
        AllowsTransparency = false;
        ShowInTaskbar = false;
        Topmost = true;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // 对齐宿主 ResultWindow：先应用主题，再用 CaptionHeight=0 的 WindowChrome 保留原生边框与点击响应
        PluginTheme.ApplyWindowChrome(this);
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
            CornerRadius = new CornerRadius(0)
        });
        Background = GetBrush("ThemeWindowBg", "#FFFFFF");
        SourceInitialized += (_, _) => ApplyNativeDwmFrame();

        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            if (!string.IsNullOrEmpty(_pendingHoverId) && _getConfig().HoverPreview)
            {
                OpenBubbleFor(_pendingHoverId);
            }
        };

        _outsideClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _copyFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        _copyFlashTimer.Tick += (_, _) =>
        {
            _copyFlashTimer.Stop();
            _footerStatusText.Text = _lastFooterStats;
            _footerStatusText.Foreground = GetBrush("TextMuted", "#64748B");
        };

        _outsideClickTimer.Tick += (_, _) =>
        {
            if (!IsVisible || _isDragging) return;
            IntPtr selfHwnd = new WindowInteropHelper(this).Handle;
            IntPtr fg = GetForegroundWindow();
            if (selfHwnd == IntPtr.Zero || fg == IntPtr.Zero || fg == selfHwnd) return;

            if (_isWindowPinned)
            {
                // 固定模式：点外部软件输入框时不关闭面板，同时实时记住你刚点过的目标窗口与输入控件，方便连续粘贴
                if (!IsOwnProcessWindow(fg))
                {
                    _previousForegroundHwnd = fg;
                    _previousFocusHwnd = CaptureFocusedChildHwnd(fg);
                }
                return;
            }

            if (_bubblePopup?.IsOpen == true) return;
            HideWithAnimation();
        };

        _shellTranslate = new TranslateTransform(0, 0);
        _shellBorder = new Border
        {
            CornerRadius = new CornerRadius(0),
            BorderThickness = new Thickness(1),
            Background = GetBrush("ThemeWindowBg", "#FFFFFF"),
            BorderBrush = GetBrush("DialogBorder", "#CBD5E1"),
            SnapsToDevicePixels = true,
            RenderTransform = _shellTranslate
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 0: 顶部拖拽抓手
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 1: 搜索与控制
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 2: 类型标签栏
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 3: 极简已选筛选胶囊条（未筛选 0px）
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Row 4: 卡片列表
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 5: 底部状态栏 / 批量栏

        // ===== Row 0: Windows 11 风格顶部拖拽抓手条 =====
        var dragHandle = new Border
        {
            Height = 14,
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll,
            ToolTip = ClipboardHistoryPlugin.L("按住拖动面板位置", "Drag to move window"),
            Child = new Border
            {
                Width = 36,
                Height = 3.5,
                CornerRadius = new CornerRadius(2),
                Background = GetBrush("BorderLight", "#CBD5E1"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            }
        };
        dragHandle.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed) SafeDragMove();
        };
        Grid.SetRow(dragHandle, 0);
        rootGrid.Children.Add(dragHandle);

        // ===== Row 1: 搜索栏 + 筛选 / 监听状态 / 设置 =====
        var topBar = new Grid { Margin = new Thickness(10, 4, 10, 6), Background = Brushes.Transparent };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == topBar && e.LeftButton == MouseButtonState.Pressed) SafeDragMove();
        };

        var searchWrap = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = GetBrush("ThemeInputBg", "#F1F5F9"),
            BorderBrush = GetBrush("ThemeInputBorder", "#E2E8F0"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 0, 4, 0),
            Height = 32
        };
        var searchInner = new Grid();
        searchInner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchInner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchInner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchIcon = ClipboardSvgIcons.Create(ClipboardSvgIcons.Search, 13, GetBrush("TextMuted", "#64748B"));
        searchIcon.VerticalAlignment = VerticalAlignment.Center;
        searchIcon.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(searchIcon, 0);
        searchInner.Children.Add(searchIcon);

        _searchPlaceholder = new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("搜索剪贴板、色值、链接或 OCR...", "Search text, colors, links, or OCR..."),
            FontSize = 12.5,
            Foreground = GetBrush("TextMuted", "#94A3B8"),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 0, 0, 0)
        };
        Grid.SetColumn(_searchPlaceholder, 1);
        searchInner.Children.Add(_searchPlaceholder);

        _searchBox = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = GetBrush("TextMain", "#0F172A"),
            CaretBrush = GetBrush("ThemeAccent", "#0067C0"),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_searchBox, 1);
        searchInner.Children.Add(_searchBox);

        _clearSearchBtn = CreateIconButton(ClipboardSvgIcons.Close, 11, 24, ClipboardHistoryPlugin.L("清空搜索", "Clear search"), () =>
        {
            _searchBox.Clear();
            _searchBox.Focus();
        });
        _clearSearchBtn.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_clearSearchBtn, 2);
        searchInner.Children.Add(_clearSearchBtn);

        _searchBox.TextChanged += (_, _) =>
        {
            bool empty = string.IsNullOrEmpty(_searchBox.Text);
            _searchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (_clearSearchBtn != null) _clearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            CloseBubble();
            RefreshList();
        };

        searchWrap.Child = searchInner;
        Grid.SetColumn(searchWrap, 0);
        topBar.Children.Add(searchWrap);

        // 筛选按钮
        var filterHost = new Grid { Margin = new Thickness(5, 0, 0, 0) };
        _filterBtn = CreateIconButton(ClipboardSvgIcons.Filter, 14, 28, ClipboardHistoryPlugin.L("按来源应用与日期筛选", "Filter by app & date"), () =>
        {
            CloseBubble();
            if (_isFilterOpen) CloseFilterFlyout();
            else OpenFilterFlyout();
        });
        _filterActiveDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = GetBrush("ThemeAccent", "#0067C0"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 3, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        filterHost.Children.Add(_filterBtn);
        filterHost.Children.Add(_filterActiveDot);
        Grid.SetColumn(filterHost, 1);
        topBar.Children.Add(filterHost);

        // 固定窗口（图钉）按钮：开启后点外部输入框不关闭面板，支持连续粘贴
        _pinWindowBtn = CreateIconButton(ClipboardSvgIcons.Pin, 13, 28, ClipboardHistoryPlugin.L("固定窗口（点外部不关闭，方便连续粘贴）", "Pin window (keep open when clicking outside)"), () =>
        {
            _isWindowPinned = !_isWindowPinned;
            UpdatePinWindowVisual();
        });
        _pinWindowBtn.Margin = new Thickness(2, 0, 0, 0);
        Grid.SetColumn(_pinWindowBtn, 2);
        topBar.Children.Add(_pinWindowBtn);

        // 监听状态绿点
        _recordDot = new Ellipse { Width = 8, Height = 8, Fill = HexBrush("#10B981") };
        _recordBtn = new Button
        {
            Width = 28,
            Height = 28,
            Margin = new Thickness(2, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = _recordDot,
            Template = BuildFlatButtonTemplate(6, GetHoverBrush()),
            ToolTip = ClipboardHistoryPlugin.L("监听中（点击暂停）", "Recording (click to pause)")
        };
        _recordBtn.Click += (_, _) =>
        {
            _monitor.IsPaused = !_monitor.IsPaused;
            UpdateRecordDot();
        };
        Grid.SetColumn(_recordBtn, 3);
        topBar.Children.Add(_recordBtn);

        // 右上角齿轮：先安全隐藏置顶浮窗，再直达 SnapFind 插件完整设置页
        var settingsBtn = CreateIconButton(ClipboardSvgIcons.Settings, 14, 28, ClipboardHistoryPlugin.L("打开 SnapFind 插件设置", "Open plugin settings"), OpenHostSettings);
        settingsBtn.Margin = new Thickness(2, 0, 0, 0);
        Grid.SetColumn(settingsBtn, 4);
        topBar.Children.Add(settingsBtn);

        Grid.SetRow(topBar, 1);
        rootGrid.Children.Add(topBar);

        // ===== Row 1: 极简下划线类型标签 =====
        var tabsBorder = new Border
        {
            BorderBrush = GetBrush("BorderLight", "#E2E8F0"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
            Padding = new Thickness(10, 0, 10, 0)
        };
        tabsBorder.MouseLeftButtonDown += (_, e) =>
        {
            if ((e.OriginalSource == tabsBorder || e.OriginalSource == _tabsPanel) && e.LeftButton == MouseButtonState.Pressed)
                SafeDragMove();
        };
        _tabsPanel = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
        tabsBorder.Child = _tabsPanel;
        Grid.SetRow(tabsBorder, 2);
        rootGrid.Children.Add(tabsBorder);

        // ===== Row 3: 收起且已筛选时的极简胶囊条（仅 28px；未筛选或浮层展开时 Collapsed 占 0px） =====
        var stripGrid = new Grid();
        stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _activeFilterChipsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_activeFilterChipsPanel, 0);
        stripGrid.Children.Add(_activeFilterChipsPanel);

        var stripClearBtn = new Button
        {
            Content = ClipboardHistoryPlugin.L("清空", "Clear"),
            FontSize = 11,
            Foreground = GetBrush("TextSecondary", "#64748B"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 2, 5, 2),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Template = BuildFlatButtonTemplate(4, GetHoverBrush())
        };
        stripClearBtn.Click += (_, _) =>
        {
            _filterApp = null;
            _filterDate = DateRangeFilter.All;
            RefreshList();
        };
        Grid.SetColumn(stripClearBtn, 1);
        stripGrid.Children.Add(stripClearBtn);

        _activeFilterStrip = new Border
        {
            Background = GetSelectedCardBrush(),
            BorderBrush = GetBrush("BorderLight", "#E2E8F0"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 4, 10, 4),
            Visibility = Visibility.Collapsed,
            Child = stripGrid
        };
        Grid.SetRow(_activeFilterStrip, 3);
        rootGrid.Children.Add(_activeFilterStrip);

        // ===== Row 4: 紧凑单栏卡片列表 =====
        _listPanel = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
        _listScroll = new ScrollViewer
        {
            Content = _listPanel,
            MaxHeight = 468,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = true,
            FocusVisualStyle = null
        };
        _listScroll.ScrollChanged += (_, _) =>
        {
            if (_bubblePopup?.IsOpen == true) CloseBubble();
            if (_renderedCount < _visibleItems.Count &&
                _listScroll.ScrollableHeight > 0 &&
                _listScroll.VerticalOffset >= _listScroll.ScrollableHeight - 60)
            {
                AppendNextBatch();
            }
        };
        Grid.SetRow(_listScroll, 4);
        rootGrid.Children.Add(_listScroll);

        // ===== Row 4: 底部快捷键提示 / 多选批量操作栏 =====
        var footerBorder = new Border
        {
            BorderBrush = GetBrush("BorderLight", "#E2E8F0"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = Brushes.Transparent,
            Padding = new Thickness(10, 7, 10, 7)
        };
        footerBorder.MouseLeftButtonDown += (_, e) =>
        {
            if ((e.OriginalSource == footerBorder || e.OriginalSource == _footerNormalGrid) && e.LeftButton == MouseButtonState.Pressed)
                SafeDragMove();
        };

        var footerHost = new Grid();

        _footerNormalGrid = new Grid { Background = Brushes.Transparent };
        _footerNormalGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _footerNormalGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hintsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        hintsPanel.Children.Add(CreateKeyHint("↵", ClipboardHistoryPlugin.L("粘贴", "Paste")));
        hintsPanel.Children.Add(CreateKeyHint("Space", ClipboardHistoryPlugin.L("预览", "Preview")));
        hintsPanel.Children.Add(CreateKeyHint("Ctrl/Shift", ClipboardHistoryPlugin.L("多选", "Multi")));
        Grid.SetColumn(hintsPanel, 0);
        _footerNormalGrid.Children.Add(hintsPanel);

        var statusRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var shieldIcon = ClipboardSvgIcons.Create(ClipboardSvgIcons.Shield, 12, GetBrush("ThemeAccent", "#0067C0"), 1.9);
        shieldIcon.Margin = new Thickness(0, 0, 4, 0);
        statusRight.Children.Add(shieldIcon);

        _footerStatusText = new TextBlock
        {
            FontSize = 11,
            Foreground = GetBrush("TextMuted", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center
        };
        statusRight.Children.Add(_footerStatusText);
        Grid.SetColumn(statusRight, 1);
        _footerNormalGrid.Children.Add(statusRight);

        // 多选批量操作栏
        _footerBatchGrid = new Grid { Visibility = Visibility.Collapsed };
        _footerBatchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _footerBatchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _batchCountText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("ThemeAccent", "#0067C0"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_batchCountText, 0);
        _footerBatchGrid.Children.Add(_batchCountText);

        var batchBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        batchBtns.Children.Add(CreateChipButton(ClipboardHistoryPlugin.L("合并粘贴", "Merge Paste"), true, BatchMergePasteSelected));
        batchBtns.Children.Add(CreateChipButton(ClipboardHistoryPlugin.L("收藏", "Star"), false, BatchStarSelected));
        var batchDelBtn = CreateChipButton(ClipboardHistoryPlugin.L("删除", "Delete"), false, BatchDeleteSelected);
        batchDelBtn.Foreground = HexBrush("#DC2626");
        batchBtns.Children.Add(batchDelBtn);
        batchBtns.Children.Add(CreateChipButton(ClipboardHistoryPlugin.L("取消", "Cancel"), false, ClearMultiSelection));
        Grid.SetColumn(batchBtns, 1);
        _footerBatchGrid.Children.Add(batchBtns);

        footerHost.Children.Add(_footerNormalGrid);
        footerHost.Children.Add(_footerBatchGrid);
        footerBorder.Child = footerHost;
        Grid.SetRow(footerBorder, 5);
        rootGrid.Children.Add(footerBorder);

        // ===== 面板内右对齐轻量筛选浮层（268px，0 溢出，0 挤压列表，带自然过渡动效） =====
        _filterBackdrop = new Border
        {
            Background = Brushes.Transparent,
            Visibility = Visibility.Collapsed
        };
        _filterBackdrop.MouseLeftButtonDown += (_, e) =>
        {
            CloseFilterFlyout();
            e.Handled = true;
        };
        Grid.SetRow(_filterBackdrop, 2);
        Grid.SetRowSpan(_filterBackdrop, 4);
        Panel.SetZIndex(_filterBackdrop, 18);
        rootGrid.Children.Add(_filterBackdrop);

        (_filterFlyout, _filterFlyoutTranslate, _filterAppSelectBtn, _filterAppSelectText,
            _filterAppMenuBorder, _filterAppMenuTranslate, _filterAppMenuList,
            _filterDateGrid, _filterMatchText, _filterResetBtn) = BuildFilterFlyout();
        Grid.SetRow(_filterFlyout, 2);
        Grid.SetRowSpan(_filterFlyout, 4);
        Panel.SetZIndex(_filterFlyout, 20);
        rootGrid.Children.Add(_filterFlyout);

        _shellBorder.Child = rootGrid;
        Content = _shellBorder;

        (_bubblePopup, _bubbleRoot, _bubbleCardBorder, _bubbleCardTranslate, _bubbleArrowTop, _bubbleArrowBottom, _bubbleHeaderText, _bubbleStarBtn, _bubbleBodyHost, _bubbleFooterPanel) = BuildBubblePopup();

        CommandManager.AddPreviewExecutedHandler(_searchBox, (_, ce) =>
        {
            if (ce.Command == ApplicationCommands.Copy && _searchBox.SelectionLength == 0 && _visibleItems.Count > 0)
            {
                CopySelectedToClipboard(plainOnly: (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
                ce.Handled = true;
            }
        });
        PreviewKeyDown += OnWindowKeyDown;
        _bubblePopup.Closed += (_, _) => CheckOutsideCloseAfterPopup();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _outsideClickTimer.Start();
            else _outsideClickTimer.Stop();
        };

        Deactivated += (_, _) =>
        {
            if (_isDragging || _isWindowPinned) return;
            if (!_bubblePopup.IsOpen)
            {
                HideWithAnimation();
            }
        };

        _store.Changed += OnStoreChanged;
        _store.OcrUpdated += OnEntryOcrUpdated;
        Closed += (_, _) =>
        {
            _store.Changed -= OnStoreChanged;
            _store.OcrUpdated -= OnEntryOcrUpdated;
            _hoverTimer.Stop();
            _bubblePopup.IsOpen = false;
            CloseFilterFlyout(immediate: true);
        };

        RebuildTabs();
        UpdateRecordDot();
        RefreshList();
    }

    public void RefreshAndShow()
    {
        IntPtr fg = GetForegroundWindow();
        IntPtr selfHwnd = new WindowInteropHelper(this).Handle;
        if (fg != IntPtr.Zero && fg != selfHwnd && !IsOwnProcessWindow(fg))
        {
            _previousForegroundHwnd = fg;
            _previousFocusHwnd = CaptureFocusedChildHwnd(fg);
        }

        _selectedIds.Clear();
        UpdateRecordDot();
        RefreshList();
        _listScroll.ScrollToTop();
        CloseFilterFlyout(immediate: true);

        _isClosingAnim = false;
        _shellBorder.BeginAnimation(OpacityProperty, null);
        _shellTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        _shellBorder.Opacity = 0;
        _shellTranslate.Y = -8;

        Show();
        ForceForegroundSelf();
        Activate();
        _searchBox.Focus();
        _outsideClickTimer.Start();

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        _shellBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = easeOut });
        _shellTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = easeOut });
    }

    public void HideWithAnimation(bool immediate = false)
    {
        CloseBubble();
        CloseFilterFlyout(immediate: true);
        _outsideClickTimer.Stop();

        if (!IsVisible)
        {
            _isClosingAnim = false;
            return;
        }

        if (immediate)
        {
            _isClosingAnim = false;
            _shellBorder.BeginAnimation(OpacityProperty, null);
            _shellTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            _shellBorder.Opacity = 1;
            _shellTranslate.Y = 0;
            Hide();
            return;
        }

        if (_isClosingAnim) return;
        _isClosingAnim = true;

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(115)) { EasingFunction = easeIn };
        var slideOut = new DoubleAnimation(-6, TimeSpan.FromMilliseconds(115)) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isClosingAnim) return;
            _isClosingAnim = false;
            _shellBorder.BeginAnimation(OpacityProperty, null);
            _shellTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            _shellBorder.Opacity = 1;
            _shellTranslate.Y = 0;
            Hide();
        };
        _shellBorder.BeginAnimation(OpacityProperty, fadeOut);
        _shellTranslate.BeginAnimation(TranslateTransform.YProperty, slideOut);
    }

    private void SafeDragMove()
    {
        try
        {
            CloseBubble();
            CloseFilterFlyout(immediate: true);
            _isDragging = true;
            DragMove();
        }
        catch { }
        finally
        {
            _isDragging = false;
        }
    }

    private void CheckOutsideCloseAfterPopup()
    {
        if (!IsVisible || _isDragging) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!IsVisible || _isDragging || _isWindowPinned || _bubblePopup.IsOpen) return;
            IntPtr selfHwnd = new WindowInteropHelper(this).Handle;
            IntPtr fg = GetForegroundWindow();
            if (selfHwnd != IntPtr.Zero && fg != IntPtr.Zero && fg != selfHwnd)
            {
                HideWithAnimation();
            }
        }));
    }

    private void ForceForegroundSelf()
    {
        IntPtr selfHwnd = new WindowInteropHelper(this).Handle;
        if (selfHwnd == IntPtr.Zero) return;
        IntPtr fg = GetForegroundWindow();
        if (fg == selfHwnd) return;

        uint ourThread = GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        bool attached = false;
        try
        {
            if (fgThread != 0 && fgThread != ourThread)
            {
                attached = AttachThreadInput(fgThread, ourThread, true);
            }
            _ = SetForegroundWindow(selfHwnd);
        }
        catch { }
        finally
        {
            if (attached) _ = AttachThreadInput(fgThread, ourThread, false);
        }
    }

    private static IntPtr CaptureFocusedChildHwnd(IntPtr topHwnd)
    {
        try
        {
            uint threadId = GetWindowThreadProcessId(topHwnd, out _);
            if (threadId == 0) return IntPtr.Zero;
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (GetGUIThreadInfo(threadId, ref info))
            {
                return info.hwndFocus;
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    private void OpenHostSettings()
    {
        HideWithAnimation(immediate: true);

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                if (_host.Commands != null)
                {
                    await _host.Commands.OpenSettingsAsync("plugins");
                }
            }
            catch (Exception ex)
            {
                _host.Log($"[ClipboardHistory] 打开插件设置失败: {ex.Message}", LogLevel.Warn);
                _host.ShowNotification(
                    ClipboardHistoryPlugin.L("剪贴板历史", "Clipboard History"),
                    ClipboardHistoryPlugin.L("请在 SnapFind 主窗口设置 -> 扩展插件中打开设置。", "Please open plugin settings from SnapFind Settings -> Plugins."));
            }
        }));
    }

    private void OnStoreChanged()
    {
        Dispatcher.BeginInvoke(RefreshList);
    }

    private void OnEntryOcrUpdated(string entryId)
    {
        if (Dispatcher.CheckAccess())
        {
            RefreshSingleCardOcrState(entryId);
        }
        else
        {
            Dispatcher.BeginInvoke(() => RefreshSingleCardOcrState(entryId));
        }
    }

    private void RefreshSingleCardOcrState(string entryId)
    {
        ClipboardEntry? entry = _store.GetById(entryId);
        if (entry == null) return;

        if (_cardOcrRefs.TryGetValue(entryId, out CardOcrRefs? refs))
        {
            if (refs.CaptionText != null && entry.Type == ClipboardItemType.Image)
            {
                refs.CaptionText.Text = FormatImageCardCaption(entry);
            }
            if (refs.FormatBadgeText != null)
            {
                refs.FormatBadgeText.Text = GetFormatBadge(entry);
            }
            if (refs.OcrActionBtn != null)
            {
                if (entry.OcrStatus == ClipboardOcrStatus.Done)
                {
                    refs.OcrActionBtn.Visibility = Visibility.Collapsed;
                }
                else
                {
                    refs.OcrActionBtn.Visibility = Visibility.Visible;
                    refs.OcrActionBtn.Content = entry.OcrStatus == ClipboardOcrStatus.Pending
                        ? ClipboardHistoryPlugin.L("识别中…", "OCR…")
                        : ClipboardHistoryPlugin.L("OCR 识字", "OCR");
                }
            }
        }

        if (_bubblePopup.IsOpen && _bubbleEntryId == entryId)
        {
            RenderBubbleContent(entryId, animateOcrBody: true);
        }
    }

    private void UpdateRecordDot()
    {
        bool paused = _monitor.IsPaused;
        _recordDot.Fill = paused ? HexBrush("#F59E0B") : HexBrush("#10B981");
        _recordBtn.ToolTip = paused
            ? ClipboardHistoryPlugin.L("已暂停监听（点击恢复）", "Paused (click to resume)")
            : ClipboardHistoryPlugin.L("监听中（点击暂停）", "Recording (click to pause)");
    }

    private void UpdatePinWindowVisual()
    {
        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush muted = GetBrush("TextSecondary", "#475569");
        _pinWindowBtn.Content = ClipboardSvgIcons.Create(ClipboardSvgIcons.Pin, 13, _isWindowPinned ? accent : muted, 1.9, filled: _isWindowPinned);
        _pinWindowBtn.Background = _isWindowPinned ? GetSelectedCardBrush() : Brushes.Transparent;
        _pinWindowBtn.ToolTip = _isWindowPinned
            ? ClipboardHistoryPlugin.L("已固定窗口（点击取消固定）", "Window pinned (click to unpin)")
            : ClipboardHistoryPlugin.L("固定窗口（点外部不关闭，方便连续粘贴）", "Pin window (keep open when clicking outside)");
    }

    private void RebuildTabs()
    {
        _tabsPanel.Children.Clear();
        (string Key, string Label)[] tabs =
        {
            ("all", ClipboardHistoryPlugin.L("全部", "All")),
            ("text", ClipboardHistoryPlugin.L("文本", "Text")),
            ("image", ClipboardHistoryPlugin.L("图片", "Image")),
            ("link", ClipboardHistoryPlugin.L("链接", "Links")),
            ("color", ClipboardHistoryPlugin.L("色值", "Colors")),
            ("starred", ClipboardHistoryPlugin.L("收藏", "Starred"))
        };

        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush muted = GetBrush("TextSecondary", "#64748B");

        foreach ((string key, string label) in tabs)
        {
            bool active = _activeTab == key;
            var btn = new Button
            {
                Content = label,
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? accent : muted,
                Background = Brushes.Transparent,
                BorderBrush = active ? accent : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, 2),
                Padding = new Thickness(8, 5, 8, 6),
                Margin = new Thickness(0, 0, 3, -1),
                Cursor = Cursors.Hand,
                Template = BuildTabButtonTemplate(active ? accent : Brushes.Transparent)
            };
            btn.Click += (_, _) =>
            {
                _activeTab = key;
                CloseBubble();
                RebuildTabs();
                RefreshList();
            };
            _tabsPanel.Children.Add(btn);
        }
    }

    private void RefreshList()
    {
        bool starredOnly = _activeTab == "starred";
        string? semanticTab = _activeTab is "text" or "image" or "link" or "color" ? _activeTab : null;

        _visibleItems = _store.Search(
            _searchBox.Text,
            null,
            starredOnly,
            _filterApp,
            _filterDate,
            semanticTab: semanticTab).ToList();

        UpdateFilterVisuals();

        _listPanel.Children.Clear();
        _cardMap.Clear();
        _cardOcrRefs.Clear();

        if (_visibleItems.Count == 0)
        {
            _selectedId = null;
            _listPanel.Children.Add(new TextBlock
            {
                Text = ClipboardHistoryPlugin.L("暂无匹配的剪贴板记录", "No matching clipboard entries"),
                FontSize = 12.5,
                Foreground = GetBrush("TextMuted", "#64748B"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 22, 0, 22)
            });
        }
        else
        {
            _selectedIds.IntersectWith(_visibleItems.Select(i => i.Id));
            if (_selectedId == null || _visibleItems.All(i => i.Id != _selectedId))
            {
                _selectedId = _visibleItems[0].Id;
            }
            if (_selectedIds.Count == 0 && _selectedId != null)
            {
                _selectedIds.Add(_selectedId);
                _selectionAnchorId = _selectedId;
            }

            _renderedCount = 0;
            _loadMoreBtn = null;
            AppendNextBatch();
        }

        ClipboardConfig cfg = _getConfig();
        string retentionLabel = cfg.RetentionDays <= 0
            ? ClipboardHistoryPlugin.L("永久", "Forever")
            : ClipboardHistoryPlugin.L($"{cfg.RetentionDays}天", $"{cfg.RetentionDays}d");
        UpdateBatchFooterVisibility();
        _footerStatusText.Text = ClipboardHistoryPlugin.L(
            $"{_visibleItems.Count} 条 · {retentionLabel}",
            $"{_visibleItems.Count} items · {retentionLabel}");
        _lastFooterStats = _footerStatusText.Text;

        if (!string.IsNullOrEmpty(_bubbleEntryId) && _bubblePopup.IsOpen)
        {
            while (!_cardMap.ContainsKey(_bubbleEntryId) && _renderedCount < _visibleItems.Count)
            {
                AppendNextBatch();
            }

            if (_cardMap.ContainsKey(_bubbleEntryId))
            {
                RenderBubbleContent(_bubbleEntryId);
                RepositionBubbleAfterListRefresh(_bubbleEntryId);
            }
            else
            {
                CloseBubble();
            }
        }
    }

    private void AppendNextBatch()
    {
        if (_renderedCount >= _visibleItems.Count) return;

        if (_loadMoreBtn != null)
        {
            _listPanel.Children.Remove(_loadMoreBtn);
            _loadMoreBtn = null;
        }

        int target = Math.Min(_visibleItems.Count, _renderedCount + PageBatchSize);
        for (int i = _renderedCount; i < target; i++)
        {
            ClipboardEntry entry = _visibleItems[i];
            Border card = BuildEntryCard(entry, i);
            _cardMap[entry.Id] = card;
            _listPanel.Children.Add(card);
        }
        _renderedCount = target;

        int remaining = _visibleItems.Count - _renderedCount;
        if (remaining > 0)
        {
            _loadMoreBtn = new Button
            {
                Content = ClipboardHistoryPlugin.L($"加载更多（剩余 {remaining} 条）", $"Load more ({remaining} remaining)"),
                FontSize = 11.5,
                Foreground = GetBrush("ThemeAccent", "#0067C0"),
                Background = GetBrush("ThemeInputBg", "#F1F5F9"),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 2, 0, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Cursor = Cursors.Hand,
                Template = BuildFlatButtonTemplate(6, GetHoverBrush())
            };
            _loadMoreBtn.Click += (_, _) => AppendNextBatch();
            _listPanel.Children.Add(_loadMoreBtn);
        }
    }

    private Border BuildEntryCard(ClipboardEntry entry, int index)
    {
        bool isSelected = _selectedIds.Contains(entry.Id) || entry.Id == _selectedId;
        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush starColor = HexBrush("#F59E0B");
        Brush cardBg = GetBrush("CardBg", "#FFFFFF");
        Brush borderNormal = GetBrush("BorderLight", "#E2E8F0");

        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            BorderBrush = isSelected ? accent : borderNormal,
            Background = isSelected ? GetSelectedCardBrush() : cardBg,
            Padding = new Thickness(10, 8, 10, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: 智能卡片内容
        UIElement contentBody = BuildCardContent(entry, out TextBlock? imageCaptionBlock);
        Grid.SetRow(contentBody, 0);
        grid.Children.Add(contentBody);

        // Row 1: 底部元数据行（右侧使用 Transform + Opacity 实现 150ms CubicEase 滑入淡出过渡）
        var metaGrid = new Grid { Margin = new Thickness(0, 5, 0, 0), Height = 22 };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (entry.IsPinned)
        {
            var starBadge = ClipboardSvgIcons.Create(ClipboardSvgIcons.Star, 11, starColor, 1.8, filled: true);
            starBadge.Margin = new Thickness(0, 0, 4, 0);
            leftMeta.Children.Add(starBadge);
        }

        leftMeta.Children.Add(new TextBlock
        {
            Text = $"{entry.SourceApp} · {FormatRelativeTime(entry.CreatedUtc)}",
            FontSize = 11,
            Foreground = GetBrush("TextMuted", "#64748B"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(leftMeta, 0);
        metaGrid.Children.Add(leftMeta);

        // 右侧动画槽位
        var badgeTransform = new TranslateTransform(0, 0);
        var rightMeta = new TextBlock
        {
            Text = GetFormatBadge(entry),
            FontSize = 10.5,
            Foreground = GetBrush("TextMuted", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            RenderTransform = badgeTransform,
            IsHitTestVisible = false
        };

        var actionsTransform = new TranslateTransform(8, 0);
        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = actionsTransform
        };

        bool ocrOff = string.Equals(_getConfig().OcrMode, "off", StringComparison.OrdinalIgnoreCase);
        Button? ocrBtn = null;
        if (!ocrOff && entry.Type == ClipboardItemType.Image && entry.OcrStatus != ClipboardOcrStatus.Done)
        {
            ocrBtn = new Button
            {
                Content = entry.OcrStatus == ClipboardOcrStatus.Pending
                    ? ClipboardHistoryPlugin.L("识别中…", "OCR…")
                    : ClipboardHistoryPlugin.L("OCR 识字", "OCR"),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Height = 20,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(0, 0, 3, 0),
                Foreground = accent,
                Background = GetSelectedCardBrush(),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Template = BuildFlatButtonTemplate(4, GetHoverBrush())
            };
            ocrBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _store.UpdateOcrResult(entry.Id, "", ClipboardOcrStatus.Pending);
                _ocrQueue.Enqueue(entry.Id, force: true);
            };
            actionsRow.Children.Add(ocrBtn);
        }

        if (entry.Type == ClipboardItemType.Image)
        {
            _cardOcrRefs[entry.Id] = new CardOcrRefs
            {
                CaptionText = imageCaptionBlock,
                FormatBadgeText = rightMeta,
                OcrActionBtn = ocrBtn
            };
        }

        if (entry.IsHttpUrl(out _))
        {
            actionsRow.Children.Add(CreateMiniActionBtn(
                ClipboardSvgIcons.ExternalLink,
                ClipboardHistoryPlugin.L("在浏览器打开", "Open in browser"),
                accent,
                () =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(entry.PlainText.Trim()) { UseShellExecute = true });
                    }
                    catch { }
                    if (!_isWindowPinned) HideWithAnimation();
                }));
        }

        if (entry.NeedsDetailPreview())
        {
            actionsRow.Children.Add(CreateMiniActionBtn(
                ClipboardSvgIcons.Eye,
                ClipboardHistoryPlugin.L("查看详情气泡 (Space)", "Toggle preview bubble (Space)"),
                GetBrush("TextSecondary", "#475569"),
                () => ToggleBubbleFor(entry.Id)));
        }

        actionsRow.Children.Add(CreateMiniActionBtn(
            ClipboardSvgIcons.Star,
            entry.IsPinned ? ClipboardHistoryPlugin.L("取消收藏 (P)", "Unstar (P)") : ClipboardHistoryPlugin.L("收藏防清理 (P)", "Star (P)"),
            entry.IsPinned ? starColor : GetBrush("TextSecondary", "#475569"),
            () => _store.TogglePin(entry.Id),
            filled: entry.IsPinned));

        if (!string.IsNullOrWhiteSpace(entry.SourceProcess) || !string.IsNullOrWhiteSpace(entry.SourceApp))
        {
            actionsRow.Children.Add(CreateMiniActionBtn(
                ClipboardSvgIcons.Ban,
                ClipboardHistoryPlugin.L($"忽略来自 {entry.SourceApp} 的复制", $"Ignore copies from {entry.SourceApp}"),
                GetBrush("TextSecondary", "#475569"),
                () => IgnoreEntrySource(entry)));
        }

        actionsRow.Children.Add(CreateMiniActionBtn(
            ClipboardSvgIcons.Trash,
            ClipboardHistoryPlugin.L("删除 (Del)", "Delete (Del)"),
            HexBrush("#DC2626"),
            () => _store.Delete(entry.Id)));

        var rightSlot = new Grid { Margin = new Thickness(6, 0, 0, 0) };
        rightSlot.Children.Add(rightMeta);
        rightSlot.Children.Add(actionsRow);
        Grid.SetColumn(rightSlot, 1);
        metaGrid.Children.Add(rightSlot);

        Grid.SetRow(metaGrid, 1);
        grid.Children.Add(metaGrid);

        card.Child = grid;

        card.MouseEnter += (_, _) =>
        {
            AnimateHoverActions(rightMeta, badgeTransform, actionsRow, actionsTransform, showActions: true);
            if (_getConfig().HoverPreview && entry.NeedsDetailPreview())
            {
                _pendingHoverId = entry.Id;
                _hoverTimer.Stop();
                _hoverTimer.Start();
            }
        };
        card.MouseLeave += (_, _) =>
        {
            AnimateHoverActions(rightMeta, badgeTransform, actionsRow, actionsTransform, showActions: false);
            _hoverTimer.Stop();
            _pendingHoverId = null;
        };
        card.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            ModifierKeys mods = Keyboard.Modifiers;
            if (e.ClickCount == 2 && mods == ModifierKeys.None)
            {
                _selectedId = entry.Id;
                _selectedIds.Clear();
                _selectedIds.Add(entry.Id);
                WriteBackAndHide(entry, plainTextOnly: false);
                return;
            }

            if ((mods & ModifierKeys.Shift) == ModifierKeys.Shift && !string.IsNullOrEmpty(_selectionAnchorId))
            {
                int anchorIdx = _visibleItems.FindIndex(i => i.Id == _selectionAnchorId);
                int targetIdx = _visibleItems.FindIndex(i => i.Id == entry.Id);
                if (anchorIdx >= 0 && targetIdx >= 0)
                {
                    if ((mods & ModifierKeys.Control) != ModifierKeys.Control) _selectedIds.Clear();
                    int from = Math.Min(anchorIdx, targetIdx);
                    int to = Math.Max(anchorIdx, targetIdx);
                    for (int k = from; k <= to; k++) _selectedIds.Add(_visibleItems[k].Id);
                    _selectedId = entry.Id;
                }
            }
            else if ((mods & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (_selectedIds.Contains(entry.Id))
                {
                    if (_selectedIds.Count > 1) _selectedIds.Remove(entry.Id);
                }
                else
                {
                    _selectedIds.Add(entry.Id);
                }
                _selectedId = entry.Id;
                _selectionAnchorId = entry.Id;
            }
            else
            {
                _selectedIds.Clear();
                _selectedIds.Add(entry.Id);
                _selectedId = entry.Id;
                _selectionAnchorId = entry.Id;
            }

            RefreshSelectionVisuals();
            Keyboard.Focus(_listScroll);
        };

        return card;
    }

    private static void AnimateHoverActions(
        UIElement badge,
        TranslateTransform badgeTx,
        UIElement actions,
        TranslateTransform actionsTx,
        bool showActions)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(showActions ? 150 : 120);

        actions.IsHitTestVisible = showActions;

        badge.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(showActions ? 0 : 1, duration) { EasingFunction = ease });
        badgeTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(showActions ? -6 : 0, duration) { EasingFunction = ease });

        actions.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(showActions ? 1 : 0, duration) { EasingFunction = ease });
        actionsTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(showActions ? 0 : 8, duration) { EasingFunction = ease });
    }

    private void IgnoreEntrySource(ClipboardEntry entry)
    {
        string rule = !string.IsNullOrWhiteSpace(entry.SourceProcess) ? entry.SourceProcess : entry.SourceApp;
        if (string.IsNullOrWhiteSpace(rule)) return;

        ClipboardConfig cfg = _getConfig();
        List<string> rules = cfg.GetIgnoredTokens();
        if (!rules.Contains(rule, StringComparer.OrdinalIgnoreCase))
        {
            rules.Add(rule);
            ClipboardConfig.SaveIgnoredTokens(_host, rules);
        }

        _host.ShowNotification(
            ClipboardHistoryPlugin.L("剪贴板历史", "Clipboard History"),
            ClipboardHistoryPlugin.L($"已屏蔽来自「{entry.SourceApp}」的复制内容。", $"Ignored future copies from {entry.SourceApp}."));
    }

    private string FormatImageCardCaption(ClipboardEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.OcrText))
        {
            return $"OCR: {SingleLine(entry.OcrText, 72)}";
        }
        bool ocrOff = string.Equals(_getConfig().OcrMode, "off", StringComparison.OrdinalIgnoreCase);
        return ocrOff
            ? ClipboardHistoryPlugin.L(
                $"截图 {entry.ImageWidth}×{entry.ImageHeight}",
                $"Image {entry.ImageWidth}×{entry.ImageHeight}")
            : ClipboardHistoryPlugin.L(
                $"截图 {entry.ImageWidth}×{entry.ImageHeight}（按需识字）",
                $"Image {entry.ImageWidth}×{entry.ImageHeight} (On-demand OCR)");
    }

    private UIElement BuildCardContent(ClipboardEntry entry, out TextBlock? imageCaptionBlock)
    {
        imageCaptionBlock = null;
        Brush textMain = GetBrush("TextMain", "#0F172A");
        Brush textSub = GetBrush("TextSecondary", "#475569");

        // 1. 剪贴板位图图片
        if (entry.Type == ClipboardItemType.Image)
        {
            string? fullPath = !string.IsNullOrEmpty(entry.ImageFileName) ? _store.GetImagePath(entry.ImageFileName) : null;
            string caption = FormatImageCardCaption(entry);
            string pill = $"{entry.ImageWidth}×{entry.ImageHeight}";
            return BuildImagePreviewContent(fullPath, caption, pill, textMain, out imageCaptionBlock);
        }

        // 2. 单个本地图片文件（优先读原图，原文件已移除时自动回退显示插件缓存缩略图）
        string? localImgPath = entry.GetSingleImageFilePath();
        if (localImgPath != null)
        {
            string fileName = System.IO.Path.GetFileName(localImgPath);
            string ext = System.IO.Path.GetExtension(localImgPath).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) ext = "IMG";
            bool originalExists = File.Exists(localImgPath);
            string? cachedPath = !string.IsNullOrEmpty(entry.ImageFileName) ? _store.GetImagePath(entry.ImageFileName) : null;
            bool hasCache = cachedPath != null && File.Exists(cachedPath);
            string? previewPath = originalExists ? localImgPath : (hasCache ? cachedPath : null);
            string? warnBadge = !originalExists && hasCache
                ? ClipboardHistoryPlugin.L("原文件已移除 · 显示缓存图", "Original moved · Cached")
                : null;
            string? fallbackMsg = !originalExists && !hasCache
                ? ClipboardHistoryPlugin.L("原图片文件已移动或删除", "Original image file moved or deleted")
                : ClipboardHistoryPlugin.L($"暂无法解码预览 ({ext})", $"Preview unavailable ({ext})");
            return BuildImagePreviewContent(previewPath, fileName, $"{ext} 文件", textMain, warnBadge, fallbackMsg);
        }

        // 3. 文件列表
        if (entry.Type == ClipboardItemType.Files)
        {
            var stack = new StackPanel();
            int showCount = Math.Min(2, entry.FilePaths.Count);
            for (int i = 0; i < showCount; i++)
            {
                string fileName = System.IO.Path.GetFileName(entry.FilePaths[i]);
                stack.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(fileName) ? entry.FilePaths[i] : fileName,
                    FontSize = 12.5,
                    Foreground = textMain,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            if (entry.FilePaths.Count > 2)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = ClipboardHistoryPlugin.L($"以及另外 {entry.FilePaths.Count - 2} 个项目...", $"and {entry.FilePaths.Count - 2} more..."),
                    FontSize = 11.5,
                    Foreground = textSub
                });
            }
            return stack;
        }

        // 4. HEX 色值智能卡片
        if (entry.IsColorHex(out string hex, out string rgbSummary))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                Background = HexBrush(hex),
                BorderBrush = GetBrush("BorderLight", "#CBD5E1"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 9, 0)
            });
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = hex,
                FontFamily = new FontFamily("Cascadia Code, Consolas"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = textMain
            });
            info.Children.Add(new TextBlock
            {
                Text = rgbSummary,
                FontSize = 11,
                Foreground = GetBrush("TextMuted", "#64748B")
            });
            row.Children.Add(info);
            return row;
        }

        // 5. HTTP(S) 链接卡片（纯净蓝色链接，最多 2 行，无冗余左图标与重复标题）
        if (entry.IsHttpUrl(out _))
        {
            return new TextBlock
            {
                Text = entry.PlainText.Trim(),
                FontSize = 12.5,
                LineHeight = 18,
                Foreground = GetBrush("ThemeAccent", "#0067C0"),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 36,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
        }

        // 6. 代码片段底纹卡片
        if (entry.LooksLikeCode())
        {
            return new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = GetBrush("ThemeInputBg", "#F1F5F9"),
                Padding = new Thickness(7, 5, 7, 5),
                Child = new TextBlock
                {
                    Text = SingleLine(entry.PlainText, 140),
                    FontFamily = new FontFamily("Cascadia Code, Consolas"),
                    FontSize = 11.5,
                    LineHeight = 17,
                    Foreground = textMain,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 34,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
        }

        // 7. 普通文本 / 富文本
        return new TextBlock
        {
            Text = SingleLine(entry.PlainText, 160),
            FontSize = 12.5,
            LineHeight = 18.5,
            Foreground = textMain,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 37,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    private UIElement BuildImagePreviewContent(string? imagePath, string caption, string dimensionPill, Brush textMain, string? warnBadge = null, string? fallbackMsg = null)
        => BuildImagePreviewContent(imagePath, caption, dimensionPill, textMain, out _, warnBadge, fallbackMsg);

    private UIElement BuildImagePreviewContent(string? imagePath, string caption, string dimensionPill, Brush textMain, out TextBlock captionBlock, string? warnBadge = null, string? fallbackMsg = null)
    {
        var stack = new StackPanel();
        BitmapImage? thumb = LoadBitmapFromPath(imagePath, 360);
        if (thumb != null)
        {
            var imgContainer = new Grid();
            imgContainer.Children.Add(new Image
            {
                Source = thumb,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (!string.IsNullOrEmpty(warnBadge))
            {
                imgContainer.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Background = HexBrush("#E0B45309"),
                    Padding = new Thickness(5, 1, 5, 1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(5, 0, 0, 5),
                    Child = new TextBlock
                    {
                        Text = warnBadge,
                        FontSize = 10,
                        Foreground = Brushes.White
                    }
                });
            }
            imgContainer.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = HexBrush("#B80F172A"),
                Padding = new Thickness(5, 1, 5, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 5, 5),
                Child = new TextBlock
                {
                    Text = dimensionPill,
                    FontSize = 10,
                    Foreground = Brushes.White
                }
            });

            stack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = GetBrush("ThemeInputBg", "#F1F5F9"),
                BorderBrush = GetBrush("BorderLight", "#E2E8F0"),
                BorderThickness = new Thickness(1),
                Height = 88,
                ClipToBounds = true,
                Margin = new Thickness(0, 0, 0, 5),
                Child = imgContainer
            });
        }
        else if (!string.IsNullOrEmpty(fallbackMsg))
        {
            stack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = GetBrush("ThemeInputBg", "#F8FAFC"),
                BorderBrush = GetBrush("BorderLight", "#E2E8F0"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 5),
                Child = new TextBlock
                {
                    Text = fallbackMsg,
                    FontSize = 11,
                    Foreground = GetBrush("TextMuted", "#64748B"),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            });
        }

        captionBlock = new TextBlock
        {
            Text = caption,
            FontSize = 12,
            Foreground = textMain,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        stack.Children.Add(captionBlock);
        return stack;
    }

    private void RefreshSelectionVisuals()
    {
        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush cardBg = GetBrush("CardBg", "#FFFFFF");
        Brush borderNormal = GetBrush("BorderLight", "#E2E8F0");
        Brush selectedBg = GetSelectedCardBrush();

        foreach ((string id, Border card) in _cardMap)
        {
            bool selected = _selectedIds.Contains(id) || ( _selectedIds.Count == 0 && id == _selectedId );
            card.BorderThickness = new Thickness(selected ? 1.5 : 1);
            card.BorderBrush = selected ? accent : borderNormal;
            card.Background = selected ? selectedBg : cardBg;
        }
        UpdateBatchFooterVisibility();
    }

    private void UpdateBatchFooterVisibility()
    {
        bool multi = _selectedIds.Count > 1;
        _footerNormalGrid.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
        _footerBatchGrid.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        if (multi)
        {
            _batchCountText.Text = ClipboardHistoryPlugin.L($"已选 {_selectedIds.Count} 项", $"{_selectedIds.Count} selected");
        }
    }

    private void ClearMultiSelection()
    {
        _selectedIds.Clear();
        if (!string.IsNullOrEmpty(_selectedId)) _selectedIds.Add(_selectedId);
        RefreshSelectionVisuals();
    }

    private void BatchMergePasteSelected()
    {
        List<ClipboardEntry> selected = _visibleItems.Where(i => _selectedIds.Contains(i.Id)).ToList();
        if (selected.Count == 0) return;
        if (selected.Count == 1)
        {
            WriteBackAndHide(selected[0], plainTextOnly: false);
            return;
        }

        List<string> parts = new();
        foreach (ClipboardEntry item in selected)
        {
            string text = !string.IsNullOrWhiteSpace(item.PlainText)
                ? item.PlainText
                : BackgroundOcrQueue.NormalizeOcrText(item.OcrText);
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
        }

        if (parts.Count == 0)
        {
            WriteBackAndHide(selected[0], plainTextOnly: false);
            return;
        }

        string merged = string.Join(Environment.NewLine, parts);
        CloseBubble();
        CloseFilterFlyout(immediate: true);
        _monitor.WritePlainText(merged);
        HideAndAutoPasteIfEnabled();
    }

    private void BatchStarSelected()
    {
        List<string> ids = _visibleItems.Where(i => _selectedIds.Contains(i.Id)).Select(i => i.Id).ToList();
        foreach (string id in ids)
        {
            ClipboardEntry? item = _store.GetById(id);
            if (item != null && !item.IsPinned) _store.TogglePin(id);
        }
        ClearMultiSelection();
    }

    private void BatchDeleteSelected()
    {
        List<string> ids = _visibleItems.Where(i => _selectedIds.Contains(i.Id)).Select(i => i.Id).ToList();
        if (ids.Count == 0) return;
        CloseBubble();
        foreach (string id in ids) _store.Delete(id);
        _selectedIds.Clear();
        RefreshList();
    }

    // ===== 气泡详情浮层 =====

    private (Popup, StackPanel, Border, TranslateTransform, FrameworkElement, FrameworkElement, TextBlock, Button, ContentControl, StackPanel) BuildBubblePopup()
    {
        Brush bg = GetBrush("ThemeWindowBg", "#FFFFFF");
        Brush border = GetBrush("ThemeWindowBorder", "#CBD5E1");

        FrameworkElement arrowTop = BuildBubbleArrow(isTop: true, bg, border);
        arrowTop.Margin = new Thickness(24, 0, 0, -1);
        arrowTop.Visibility = Visibility.Visible;

        FrameworkElement arrowBottom = BuildBubbleArrow(isTop: false, bg, border);
        arrowBottom.Margin = new Thickness(24, -1, 0, 0);
        arrowBottom.Visibility = Visibility.Collapsed;

        var headerText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextMain", "#0F172A"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var starBtn = CreateIconButton(ClipboardSvgIcons.Star, 13, 26, ClipboardHistoryPlugin.L("收藏 / 取消收藏", "Star / Unstar"), () =>
        {
            if (!string.IsNullOrEmpty(_bubbleEntryId)) _store.TogglePin(_bubbleEntryId);
        });
        var closeBtn = CreateIconButton(ClipboardSvgIcons.Close, 13, 26, ClipboardHistoryPlugin.L("关闭气泡 (Esc)", "Close (Esc)"), CloseBubble);

        var headerGrid = new Grid { Margin = new Thickness(12, 8, 8, 7) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(headerText, 0);
        Grid.SetColumn(starBtn, 1);
        Grid.SetColumn(closeBtn, 2);
        headerGrid.Children.Add(headerText);
        headerGrid.Children.Add(starBtn);
        headerGrid.Children.Add(closeBtn);

        var bodyHost = new ContentControl { Margin = new Thickness(12, 6, 12, 8) };
        var footerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(12, 6, 12, 9)
        };

        var innerStack = new StackPanel();
        innerStack.Children.Add(headerGrid);
        innerStack.Children.Add(new Border { Height = 1, Background = GetBrush("BorderLight", "#E2E8F0") });
        innerStack.Children.Add(bodyHost);
        innerStack.Children.Add(new Border { Height = 1, Background = GetBrush("BorderLight", "#E2E8F0") });
        innerStack.Children.Add(footerPanel);

        // 阴影放在独立的无文本背景层，避免 DropShadowEffect 光栅化导致卡片内文字发虚
        var shadowLayer = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = bg,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.16
            }
        };

        var cardBorder = new Border
        {
            Width = 368,
            CornerRadius = new CornerRadius(8),
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Child = innerStack
        };

        var cardHost = new Grid { Width = 368 };
        cardHost.Children.Add(shadowLayer);
        cardHost.Children.Add(cardBorder);

        var bubbleTranslate = new TranslateTransform(0, 0);
        var outerStack = new StackPanel
        {
            Margin = new Thickness(10),
            RenderTransform = bubbleTranslate,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        TextOptions.SetTextFormattingMode(outerStack, TextFormattingMode.Display);

        // 箭头 ZIndex 高于卡片，使无底边描边的填充三角形能无缝盖住卡片边框的衔接缺口
        Panel.SetZIndex(arrowTop, 1);
        Panel.SetZIndex(cardHost, 0);
        Panel.SetZIndex(arrowBottom, 1);
        outerStack.Children.Add(arrowTop);
        outerStack.Children.Add(cardHost);
        outerStack.Children.Add(arrowBottom);

        var popup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = PlacementMode.Bottom,
            PopupAnimation = PopupAnimation.None,
            Child = outerStack
        };

        return (popup, outerStack, cardBorder, bubbleTranslate, arrowTop, arrowBottom, headerText, starBtn, bodyHost, footerPanel);
    }

    private static FrameworkElement BuildBubbleArrow(bool isTop, Brush fill, Brush stroke)
    {
        var grid = new Grid
        {
            Width = 14,
            Height = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };

        // 填充层向卡片方向多延伸 1px，彻底消除与卡片边框衔接处的细微白边/断层
        var fillPoly = new Polygon
        {
            Points = isTop
                ? new PointCollection { new Point(0, 8), new Point(7, 0.5), new Point(14, 8) }
                : new PointCollection { new Point(0, 0), new Point(7, 7.5), new Point(14, 0) },
            Fill = fill,
            StrokeThickness = 0
        };

        // 描边层仅绘制两条斜边（不绘制底边），避免箭头底部出现多余横线
        var borderPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(isTop ? "M 0,7.5 L 7,0.5 L 14,7.5" : "M 0,0.5 L 7,7.5 L 14,0.5"),
            Stroke = stroke,
            StrokeThickness = 1,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };

        grid.Children.Add(fillPoly);
        grid.Children.Add(borderPath);
        return grid;
    }

    private void ToggleBubbleFor(string entryId)
    {
        if (_bubblePopup.IsOpen && _bubbleEntryId == entryId)
        {
            CloseBubble();
            return;
        }
        OpenBubbleFor(entryId);
    }

    private void OpenBubbleFor(string entryId)
    {
        if (!_cardMap.TryGetValue(entryId, out Border? targetCard)) return;

        _bubbleEntryId = entryId;
        _bubblePlainMode = false;
        _bubbleImageOcrMode = false;
        RenderBubbleContent(entryId);

        if (!targetCard.IsLoaded || targetCard.ActualHeight <= 0)
        {
            targetCard.UpdateLayout();
        }
        if (!targetCard.IsVisible) return;

        bool placeAbove = UpdateBubblePlacement(targetCard);

        _bubbleRoot.BeginAnimation(OpacityProperty, null);
        _bubbleCardTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        _bubbleRoot.Opacity = 0;
        double startY = placeAbove ? 5 : -5;
        _bubbleCardTranslate.Y = startY;
        _bubblePopup.IsOpen = true;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        _bubbleRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)) { EasingFunction = easeOut });
        _bubbleCardTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = easeOut });
    }

    private bool UpdateBubblePlacement(Border targetCard)
    {
        Point cardScreenPos = targetCard.PointToScreen(new Point(0, targetCard.ActualHeight));
        double screenBottom = SystemParameters.WorkArea.Bottom;
        bool placeAbove = (screenBottom - cardScreenPos.Y) < 280;

        _bubblePopup.PlacementTarget = targetCard;
        _bubblePopup.Placement = placeAbove ? PlacementMode.Top : PlacementMode.Bottom;
        _bubblePopup.VerticalOffset = placeAbove ? -2 : 2;
        _bubbleArrowTop.Visibility = placeAbove ? Visibility.Collapsed : Visibility.Visible;
        _bubbleArrowBottom.Visibility = placeAbove ? Visibility.Visible : Visibility.Collapsed;
        return placeAbove;
    }

    private void RepositionBubbleAfterListRefresh(string entryId)
    {
        // RefreshList 会清空并重建 _cardMap；必须在布局完成后将 PlacementTarget 重绑到新卡片并强制刷新位置，
        // 否则 Popup 会因锚定到已脱离视觉树的旧卡片而退化到屏幕左上角 (0, 0)。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_bubblePopup.IsOpen || _bubbleEntryId != entryId) return;
            if (!_cardMap.TryGetValue(entryId, out Border? latestCard)) return;
            if (!latestCard.IsLoaded || !latestCard.IsVisible) return;

            UpdateBubblePlacement(latestCard);
            double ho = _bubblePopup.HorizontalOffset;
            _bubblePopup.HorizontalOffset = ho + 0.1;
            _bubblePopup.HorizontalOffset = ho;
        }));
    }

    private void RenderBubbleContent(string entryId, bool animateOcrBody = false)
    {
        ClipboardEntry? entry = _store.GetById(entryId);
        if (entry == null)
        {
            CloseBubble();
            return;
        }

        string? singleImageFile = entry.GetSingleImageFilePath();
        string typeLabel = entry.Type switch
        {
            ClipboardItemType.RichText => ClipboardHistoryPlugin.L("富文本 (RTF/HTML)", "Rich Text (RTF/HTML)"),
            ClipboardItemType.Image => ClipboardHistoryPlugin.L($"图片 ({entry.ImageWidth}×{entry.ImageHeight})", $"Image ({entry.ImageWidth}×{entry.ImageHeight})"),
            ClipboardItemType.Files when singleImageFile != null => ClipboardHistoryPlugin.L("图片文件", "Image File"),
            ClipboardItemType.Files => ClipboardHistoryPlugin.L($"文件列表 ({entry.FilePaths.Count})", $"Files ({entry.FilePaths.Count})"),
            _ => entry.IsHttpUrl(out _) ? ClipboardHistoryPlugin.L("网页链接", "Web Link") : ClipboardHistoryPlugin.L("纯文本", "Plain Text")
        };
        _bubbleHeaderText.Text = $"{entry.SourceApp} · {typeLabel}";

        Brush starColor = HexBrush("#F59E0B");
        _bubbleStarBtn.Content = ClipboardSvgIcons.Create(
            ClipboardSvgIcons.Star,
            13,
            entry.IsPinned ? starColor : GetBrush("TextSecondary", "#64748B"),
            1.9,
            filled: entry.IsPinned);

        if (entry.Type == ClipboardItemType.RichText)
        {
            var stack = new StackPanel();
            var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            modeRow.Children.Add(CreateChipButton(ClipboardHistoryPlugin.L("原样排版", "Formatted"), !_bubblePlainMode, () =>
            {
                _bubblePlainMode = false;
                RenderBubbleContent(entryId);
            }));
            modeRow.Children.Add(CreateChipButton(ClipboardHistoryPlugin.L("纯文本", "Plain Text"), _bubblePlainMode, () =>
            {
                _bubblePlainMode = true;
                RenderBubbleContent(entryId);
            }));
            stack.Children.Add(modeRow);

            if (!_bubblePlainMode && !string.IsNullOrEmpty(entry.RtfContent))
            {
                var rtb = new RichTextBox
                {
                    IsReadOnly = true,
                    MaxHeight = 200,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    Foreground = GetBrush("TextMain", "#0F172A")
                };
                try
                {
                    var range = new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd);
                    using var ms = new MemoryStream(Encoding.UTF8.GetBytes(entry.RtfContent));
                    range.Load(ms, DataFormats.Rtf);
                }
                catch
                {
                    rtb.Document = new FlowDocument(new Paragraph(new Run(entry.PlainText)));
                }
                stack.Children.Add(rtb);
            }
            else
            {
                stack.Children.Add(CreateReadOnlyTextArea(entry.PlainText));
            }
            _bubbleBodyHost.Content = stack;
        }
        else if (entry.Type == ClipboardItemType.Image)
        {
            var stack = new StackPanel();
            string normalizedOcr = BackgroundOcrQueue.NormalizeOcrText(entry.OcrText);
            bool hasOcr = !string.IsNullOrWhiteSpace(normalizedOcr);
            bool ocrOff = string.Equals(_getConfig().OcrMode, "off", StringComparison.OrdinalIgnoreCase);
            bool showOcrTab = !ocrOff || hasOcr;
            if (!showOcrTab) _bubbleImageOcrMode = false;

            if (showOcrTab)
            {
                string ocrTabLabel = hasOcr
                    ? ClipboardHistoryPlugin.L($"OCR 文字 ({normalizedOcr.Length} 字)", $"OCR Text ({normalizedOcr.Length})")
                    : ClipboardHistoryPlugin.L("OCR 文字", "OCR Text");

                var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
                modeRow.Children.Add(CreateChipButton(ClipboardHistoryPlugin.L("原图", "Image"), !_bubbleImageOcrMode, () =>
                {
                    _bubbleImageOcrMode = false;
                    RenderBubbleContent(entryId);
                }));
                modeRow.Children.Add(CreateChipButton(ocrTabLabel, _bubbleImageOcrMode, () =>
                {
                    _bubbleImageOcrMode = true;
                    RenderBubbleContent(entryId);
                }));
                stack.Children.Add(modeRow);
            }

            UIElement? ocrBody = null;
            if (!_bubbleImageOcrMode)
            {
                string? fullPath = !string.IsNullOrEmpty(entry.ImageFileName) ? _store.GetImagePath(entry.ImageFileName) : null;
                BitmapImage? preview = LoadBitmapFromPath(fullPath, 720);
                if (preview != null)
                {
                    stack.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Background = GetBrush("ThemeInputBg", "#F1F5F9"),
                        MaxHeight = 260,
                        ClipToBounds = true,
                        Child = new Image { Source = preview, Stretch = Stretch.Uniform }
                    });
                }
            }
            else if (hasOcr)
            {
                ocrBody = CreateReadOnlyTextArea(normalizedOcr, 240);
                stack.Children.Add(ocrBody);
            }
            else
            {
                string statusText = entry.OcrStatus switch
                {
                    ClipboardOcrStatus.Pending => ClipboardHistoryPlugin.L("正在识别文字…", "Recognizing text…"),
                    ClipboardOcrStatus.Skipped => ClipboardHistoryPlugin.L("图片超过 2MB，已跳过自动识别", "Image > 2MB; auto-OCR skipped"),
                    ClipboardOcrStatus.Failed => ClipboardHistoryPlugin.L("OCR 识别未完成，可点击下方按钮重试", "OCR failed; click below to retry"),
                    _ => ClipboardHistoryPlugin.L("尚未识别图片中的文字（按需触发，不占常驻内存）", "No OCR text yet (on-demand to keep memory low)")
                };
                var emptyBox = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 24) };
                if (entry.OcrStatus == ClipboardOcrStatus.Pending)
                {
                    emptyBox.Children.Add(CreateOcrSpinner());
                }
                emptyBox.Children.Add(new TextBlock
                {
                    Text = statusText,
                    FontSize = 12,
                    Foreground = GetBrush("TextMuted", "#64748B"),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, entry.OcrStatus == ClipboardOcrStatus.Pending ? 0 : 10)
                });
                if (entry.OcrStatus != ClipboardOcrStatus.Pending)
                {
                    var runBtn = CreateChipButton(ClipboardHistoryPlugin.L("立即调用 OCR 识字", "Run SnapFind OCR"), true, () =>
                    {
                        _store.UpdateOcrResult(entry.Id, "", ClipboardOcrStatus.Pending);
                        _ocrQueue.Enqueue(entry.Id, force: true);
                    });
                    runBtn.HorizontalAlignment = HorizontalAlignment.Center;
                    emptyBox.Children.Add(runBtn);
                }
                ocrBody = emptyBox;
                stack.Children.Add(emptyBox);
            }

            if (animateOcrBody && ocrBody != null)
            {
                ocrBody.Opacity = 0.2;
                ocrBody.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0.2, 1.0, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
            }

            _bubbleBodyHost.Content = stack;
        }
        else if (singleImageFile != null)
        {
            var stack = new StackPanel();
            string? cachedPath = !string.IsNullOrEmpty(entry.ImageFileName) ? _store.GetImagePath(entry.ImageFileName) : null;
            string? previewPath = File.Exists(singleImageFile) ? singleImageFile : (cachedPath != null && File.Exists(cachedPath) ? cachedPath : null);
            BitmapImage? preview = LoadBitmapFromPath(previewPath, 640);
            if (preview != null)
            {
                stack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = GetBrush("ThemeInputBg", "#F1F5F9"),
                    MaxHeight = 190,
                    ClipToBounds = true,
                    Margin = new Thickness(0, 0, 0, 6),
                    Child = new Image { Source = preview, Stretch = Stretch.Uniform }
                });
            }
            stack.Children.Add(CreateReadOnlyTextArea(singleImageFile, 54));
            _bubbleBodyHost.Content = stack;
        }
        else if (entry.Type == ClipboardItemType.Files)
        {
            _bubbleBodyHost.Content = CreateReadOnlyTextArea(string.Join(Environment.NewLine, entry.FilePaths), 180);
        }
        else
        {
            _bubbleBodyHost.Content = CreateReadOnlyTextArea(entry.PlainText, 200);
        }

        _bubbleFooterPanel.Children.Clear();
        var primaryBtn = new Button
        {
            Content = ClipboardHistoryPlugin.L("写回剪贴板", "Copy to Clipboard"),
            FontSize = 12,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand
        };
        PluginTheme.ApplyPrimaryButton(primaryBtn);
        primaryBtn.Click += (_, _) => WriteBackAndHide(entry, plainTextOnly: false);
        _bubbleFooterPanel.Children.Add(primaryBtn);

        if (entry.IsHttpUrl(out _))
        {
            var openBtn = new Button
            {
                Content = ClipboardHistoryPlugin.L("浏览器打开", "Open Link"),
                FontSize = 12,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand
            };
            PluginTheme.ApplySecondaryButton(openBtn);
            openBtn.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(entry.PlainText.Trim()) { UseShellExecute = true });
                }
                catch { }
                CloseBubble();
                Hide();
            };
            _bubbleFooterPanel.Children.Add(openBtn);
        }
        else if (entry.Type == ClipboardItemType.RichText ||
                 entry.Type == ClipboardItemType.Files ||
                 (entry.Type == ClipboardItemType.Image && !string.IsNullOrWhiteSpace(entry.OcrText)))
        {
            string plainLabel = entry.Type == ClipboardItemType.Image
                ? ClipboardHistoryPlugin.L("复制 OCR 文本", "Copy OCR Text")
                : entry.Type == ClipboardItemType.Files
                    ? ClipboardHistoryPlugin.L("复制路径", "Copy Path")
                    : ClipboardHistoryPlugin.L("纯文本写回", "Plain Text");
            var secondaryBtn = new Button
            {
                Content = plainLabel,
                FontSize = 12,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand
            };
            PluginTheme.ApplySecondaryButton(secondaryBtn);
            secondaryBtn.Click += (_, _) => WriteBackAndHide(entry, plainTextOnly: true);
            _bubbleFooterPanel.Children.Add(secondaryBtn);
        }

        var delBtn = new Button
        {
            Content = ClipboardHistoryPlugin.L("删除", "Delete"),
            FontSize = 12,
            Foreground = HexBrush("#DC2626"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5),
            Cursor = Cursors.Hand,
            Template = BuildFlatButtonTemplate(5, HexBrush("#FEE2E2"))
        };
        delBtn.Click += (_, _) =>
        {
            CloseBubble();
            _store.Delete(entry.Id);
        };
        _bubbleFooterPanel.Children.Add(delBtn);
    }

    private void CloseBubble()
    {
        _hoverTimer.Stop();
        if (_bubblePopup != null) _bubblePopup.IsOpen = false;
        _bubbleEntryId = null;
    }

    // ===== 面板内右对齐轻量筛选浮层（268px，0 挤压，带自然过渡动效） =====

    private bool HasActiveFilter => !string.IsNullOrEmpty(_filterApp) || _filterDate != DateRangeFilter.All;

    private (Border Flyout, TranslateTransform FlyoutTranslate, Button AppSelectBtn, TextBlock AppSelectText,
        Border AppMenuBorder, TranslateTransform AppMenuTranslate, StackPanel AppMenuList,
        UniformGrid DateGrid, TextBlock MatchText, Button ResetBtn) BuildFilterFlyout()
    {
        var stack = new StackPanel();

        // Row 1: 来源应用（单行 Fluent 下拉选择器）
        stack.Children.Add(new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("来源应用", "Source App"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextSecondary", "#475569"),
            Margin = new Thickness(0, 0, 0, 5)
        });

        var selectInner = new Grid();
        selectInner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectInner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var appSelectText = new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("全部应用", "All apps"),
            FontSize = 12,
            Foreground = GetBrush("TextMain", "#0F172A"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(appSelectText, 0);
        selectInner.Children.Add(appSelectText);

        var chevron = ClipboardSvgIcons.Create(ClipboardSvgIcons.ChevronDown, 12, GetBrush("TextMuted", "#64748B"), 2.1);
        chevron.VerticalAlignment = VerticalAlignment.Center;
        chevron.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(chevron, 1);
        selectInner.Children.Add(chevron);

        var appSelectBtn = new Button
        {
            Height = 30,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(9, 0, 8, 0),
            Background = GetBrush("ThemeWindowBg", "#FFFFFF"),
            BorderBrush = GetBrush("BorderLight", "#CBD5E1"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Content = selectInner,
            Template = BuildBorderedButtonTemplate(6, GetHoverBrush())
        };
        appSelectBtn.Click += (_, _) => SetFilterAppMenuOpen(!_isFilterAppMenuOpen);
        stack.Children.Add(appSelectBtn);

        var appMenuList = new StackPanel { Margin = new Thickness(0, 0, 2, 0) };
        var appMenuScroll = new ScrollViewer
        {
            Content = appMenuList,
            MaxHeight = 164,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var appMenuTranslate = new TranslateTransform(0, 0);
        var appMenuBorder = new Border
        {
            Margin = new Thickness(0, 4, 0, 0),
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(6),
            Background = GetBrush("ThemeWindowBg", "#FFFFFF"),
            BorderBrush = GetBrush("ThemeWindowBorder", "#CBD5E1"),
            BorderThickness = new Thickness(1),
            RenderTransform = appMenuTranslate,
            Visibility = Visibility.Collapsed,
            Child = appMenuScroll,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 10,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.08
            }
        };
        stack.Children.Add(appMenuBorder);

        // Row 2: 时间范围（5 列紧凑等宽分段）
        stack.Children.Add(new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("时间范围", "Date Range"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextSecondary", "#475569"),
            Margin = new Thickness(0, 9, 0, 5)
        });

        var dateGrid = new UniformGrid { Columns = 5, Rows = 1 };
        var dateTrack = new Border
        {
            Background = GetBrush("ThemeInputBg", "#F1F5F9"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            Child = dateGrid
        };
        stack.Children.Add(dateTrack);

        // Row 3: 底部微行（命中条数 + 重置筛选）
        var footGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var matchText = new TextBlock
        {
            FontSize = 11,
            Foreground = GetBrush("TextMuted", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(matchText, 0);
        footGrid.Children.Add(matchText);

        var resetBtn = new Button
        {
            Content = ClipboardHistoryPlugin.L("重置筛选", "Reset"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("ThemeAccent", "#0067C0"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 2, 5, 2),
            Cursor = Cursors.Hand,
            Template = BuildFlatButtonTemplate(4, GetHoverBrush())
        };
        resetBtn.Click += (_, _) =>
        {
            _filterApp = null;
            _filterDate = DateRangeFilter.All;
            SetFilterAppMenuOpen(false, immediate: true);
            RefreshList();
            RebuildFilterFlyoutContent();
        };
        Grid.SetColumn(resetBtn, 1);
        footGrid.Children.Add(resetBtn);

        var footBorder = new Border
        {
            BorderBrush = GetBrush("BorderLight", "#F1F5F9"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 9, 0, 0),
            Child = footGrid
        };
        stack.Children.Add(footBorder);

        var flyoutTranslate = new TranslateTransform(0, 0);
        var flyout = new Border
        {
            Width = 268,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 10, 0),
            Padding = new Thickness(12, 10, 12, 9),
            CornerRadius = new CornerRadius(8),
            Background = GetBrush("ThemeWindowBg", "#FFFFFF"),
            BorderBrush = GetBrush("ThemeWindowBorder", "#CBD5E1"),
            BorderThickness = new Thickness(1),
            RenderTransform = flyoutTranslate,
            Visibility = Visibility.Collapsed,
            Child = stack,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 5,
                Direction = 270,
                Opacity = 0.14
            }
        };

        return (flyout, flyoutTranslate, appSelectBtn, appSelectText, appMenuBorder, appMenuTranslate, appMenuList, dateGrid, matchText, resetBtn);
    }

    private void OpenFilterFlyout()
    {
        _isFilterClosingAnim = false;
        _isFilterOpen = true;
        SetFilterAppMenuOpen(false, immediate: true);
        RebuildFilterFlyoutContent();
        UpdateFilterVisuals();

        _filterBackdrop.Visibility = Visibility.Visible;
        _filterFlyout.BeginAnimation(OpacityProperty, null);
        _filterFlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        _filterFlyout.Opacity = 0;
        _filterFlyoutTranslate.Y = -6;
        _filterFlyout.Visibility = Visibility.Visible;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        _filterFlyout.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = easeOut });
        _filterFlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = easeOut });
    }

    private void CloseFilterFlyout(bool immediate = false)
    {
        SetFilterAppMenuOpen(false, immediate: true);
        _filterBackdrop.Visibility = Visibility.Collapsed;

        bool wasOpen = _isFilterOpen || _filterFlyout.Visibility == Visibility.Visible;
        _isFilterOpen = false;
        UpdateFilterVisuals();

        if (!wasOpen)
        {
            _isFilterClosingAnim = false;
            return;
        }

        if (immediate)
        {
            _isFilterClosingAnim = false;
            _filterFlyout.BeginAnimation(OpacityProperty, null);
            _filterFlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            _filterFlyout.Opacity = 1;
            _filterFlyoutTranslate.Y = 0;
            _filterFlyout.Visibility = Visibility.Collapsed;
            return;
        }

        if (_isFilterClosingAnim) return;
        _isFilterClosingAnim = true;

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110)) { EasingFunction = easeIn };
        var slideOut = new DoubleAnimation(-5, TimeSpan.FromMilliseconds(110)) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isFilterClosingAnim) return;
            _isFilterClosingAnim = false;
            _filterFlyout.BeginAnimation(OpacityProperty, null);
            _filterFlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            _filterFlyout.Opacity = 1;
            _filterFlyoutTranslate.Y = 0;
            _filterFlyout.Visibility = Visibility.Collapsed;
        };
        _filterFlyout.BeginAnimation(OpacityProperty, fadeOut);
        _filterFlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, slideOut);
    }

    private void SetFilterAppMenuOpen(bool open, bool immediate = false)
    {
        if (open == _isFilterAppMenuOpen && !immediate) return;
        _isFilterAppMenuOpen = open;

        _filterAppMenuBorder.BeginAnimation(OpacityProperty, null);
        _filterAppMenuTranslate.BeginAnimation(TranslateTransform.YProperty, null);

        if (open)
        {
            _filterAppMenuBorder.Opacity = 0;
            _filterAppMenuTranslate.Y = -4;
            _filterAppMenuBorder.Visibility = Visibility.Visible;
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            _filterAppMenuBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)) { EasingFunction = easeOut });
            _filterAppMenuTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = easeOut });
        }
        else if (immediate || _filterAppMenuBorder.Visibility != Visibility.Visible)
        {
            _filterAppMenuBorder.Opacity = 1;
            _filterAppMenuTranslate.Y = 0;
            _filterAppMenuBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(95)) { EasingFunction = easeIn };
            fadeOut.Completed += (_, _) =>
            {
                if (_isFilterAppMenuOpen) return;
                _filterAppMenuBorder.BeginAnimation(OpacityProperty, null);
                _filterAppMenuTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                _filterAppMenuBorder.Opacity = 1;
                _filterAppMenuTranslate.Y = 0;
                _filterAppMenuBorder.Visibility = Visibility.Collapsed;
            };
            _filterAppMenuBorder.BeginAnimation(OpacityProperty, fadeOut);
            _filterAppMenuTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-3, TimeSpan.FromMilliseconds(95)) { EasingFunction = easeIn });
        }
    }

    private void RebuildFilterFlyoutContent()
    {
        IReadOnlyList<(string App, int Count)> appCounts = _store.GetAppCounts();
        int totalCount = _store.TotalCount;

        _filterAppSelectText.Text = string.IsNullOrEmpty(_filterApp)
            ? ClipboardHistoryPlugin.L($"全部应用 ({totalCount})", $"All apps ({totalCount})")
            : _filterApp;

        _filterAppMenuList.Children.Clear();
        _filterAppMenuList.Children.Add(CreateAppDropdownOption(
            ClipboardHistoryPlugin.L("全部应用", "All apps"),
            totalCount,
            string.IsNullOrEmpty(_filterApp),
            () =>
            {
                _filterApp = null;
                SetFilterAppMenuOpen(false);
                RefreshList();
                RebuildFilterFlyoutContent();
            }));

        foreach ((string app, int count) in appCounts)
        {
            string captured = app;
            bool selected = string.Equals(_filterApp, captured, StringComparison.OrdinalIgnoreCase);
            _filterAppMenuList.Children.Add(CreateAppDropdownOption(captured, count, selected, () =>
            {
                _filterApp = captured;
                SetFilterAppMenuOpen(false);
                RefreshList();
                RebuildFilterFlyoutContent();
            }));
        }

        _filterDateGrid.Children.Clear();
        (DateRangeFilter Range, string Label)[] ranges =
        {
            (DateRangeFilter.All, ClipboardHistoryPlugin.L("全部", "All")),
            (DateRangeFilter.Today, ClipboardHistoryPlugin.L("今天", "Today")),
            (DateRangeFilter.Yesterday, ClipboardHistoryPlugin.L("昨天", "Yest.")),
            (DateRangeFilter.Last3Days, ClipboardHistoryPlugin.L("近3天", "3d")),
            (DateRangeFilter.Last7Days, ClipboardHistoryPlugin.L("近7天", "7d"))
        };

        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush muted = GetBrush("TextSecondary", "#475569");
        Brush activeBg = GetBrush("ThemeWindowBg", "#FFFFFF");

        foreach ((DateRangeFilter range, string label) in ranges)
        {
            DateRangeFilter captured = range;
            bool active = _filterDate == captured;
            var btn = new Button
            {
                Content = label,
                Height = 25,
                FontSize = 11,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? accent : muted,
                Background = active ? activeBg : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Margin = new Thickness(1, 0, 1, 0),
                Template = BuildFlatButtonTemplate(4, active ? activeBg : GetHoverBrush())
            };
            if (active)
            {
                btn.Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 4,
                    ShadowDepth = 1,
                    Direction = 270,
                    Opacity = 0.08
                };
            }
            btn.Click += (_, _) =>
            {
                _filterDate = captured;
                RefreshList();
                RebuildFilterFlyoutContent();
            };
            _filterDateGrid.Children.Add(btn);
        }

        _filterMatchText.Text = ClipboardHistoryPlugin.L($"命中 {_visibleItems.Count} 条", $"{_visibleItems.Count} matched");
        _filterResetBtn.IsEnabled = HasActiveFilter;
        _filterResetBtn.Opacity = HasActiveFilter ? 1.0 : 0.4;
    }

    private Button CreateAppDropdownOption(string label, int count, bool selected, Action onClick)
    {
        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = selected ? accent : GetBrush("TextMain", "#0F172A"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(nameText, 0);
        grid.Children.Add(nameText);

        var countText = new TextBlock
        {
            Text = count.ToString(),
            FontSize = 11,
            Foreground = selected ? accent : GetBrush("TextMuted", "#94A3B8"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(countText, 1);
        grid.Children.Add(countText);

        grid.HorizontalAlignment = HorizontalAlignment.Stretch;
        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 5, 8, 5),
            Background = selected ? GetSelectedCardBrush() : Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = grid,
            Template = BuildStretchButtonTemplate(4, selected ? GetSelectedCardBrush() : GetHoverBrush())
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void UpdateFilterVisuals()
    {
        bool active = HasActiveFilter;
        _filterActiveDot.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _filterBtn.Background = (_isFilterOpen || active) ? GetSelectedCardBrush() : Brushes.Transparent;

        if (_isFilterOpen)
        {
            _filterMatchText.Text = ClipboardHistoryPlugin.L($"命中 {_visibleItems.Count} 条", $"{_visibleItems.Count} matched");
            _filterResetBtn.IsEnabled = active;
            _filterResetBtn.Opacity = active ? 1.0 : 0.4;
        }

        // 收起态且有筛选时展示极简 28px 胶囊条，否则完全隐藏（0px 占高）
        bool showStrip = !_isFilterOpen && active;
        if (showStrip)
        {
            _activeFilterChipsPanel.Children.Clear();
            if (!string.IsNullOrEmpty(_filterApp))
            {
                _activeFilterChipsPanel.Children.Add(CreateActiveFilterPill(_filterApp, () =>
                {
                    _filterApp = null;
                    RefreshList();
                }));
            }
            if (_filterDate != DateRangeFilter.All)
            {
                string dateLabel = _filterDate switch
                {
                    DateRangeFilter.Today => ClipboardHistoryPlugin.L("今天", "Today"),
                    DateRangeFilter.Yesterday => ClipboardHistoryPlugin.L("昨天", "Yesterday"),
                    DateRangeFilter.Last3Days => ClipboardHistoryPlugin.L("近3天", "Last 3d"),
                    DateRangeFilter.Last7Days => ClipboardHistoryPlugin.L("近7天", "Last 7d"),
                    _ => string.Empty
                };
                if (!string.IsNullOrEmpty(dateLabel))
                {
                    _activeFilterChipsPanel.Children.Add(CreateActiveFilterPill(dateLabel, () =>
                    {
                        _filterDate = DateRangeFilter.All;
                        RefreshList();
                    }));
                }
            }

            if (_activeFilterStrip.Visibility != Visibility.Visible)
            {
                _activeFilterStrip.Opacity = 0;
                _activeFilterStrip.Visibility = Visibility.Visible;
                _activeFilterStrip.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
        }
        else
        {
            _activeFilterStrip.BeginAnimation(OpacityProperty, null);
            _activeFilterStrip.Opacity = 1;
            _activeFilterStrip.Visibility = Visibility.Collapsed;
        }
    }

    private Border CreateActiveFilterPill(string text, Action onRemove)
    {
        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 140,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var closeBtn = new Button
        {
            Width = 14,
            Height = 14,
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = ClipboardSvgIcons.Create(ClipboardSvgIcons.Close, 8, accent, 2.2),
            Template = BuildFlatButtonTemplate(7, GetHoverBrush())
        };
        closeBtn.Click += (_, _) => onRemove();
        row.Children.Add(closeBtn);

        return new Border
        {
            Background = GetBrush("ThemeWindowBg", "#FFFFFF"),
            BorderBrush = GetBrush("ThemeAccent", "#0067C0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 2, 5, 2),
            Margin = new Thickness(0, 0, 6, 0),
            Child = row
        };
    }

    private static ControlTemplate BuildBorderedButtonTemplate(double radius, Brush hoverBg)
    {
        var template = new ControlTemplate(typeof(Button));
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetValue(FrameworkElement.UseLayoutRoundingProperty, true);
        grid.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

        // 底层只画实心背景，上层只画描边，避免单 Border 在圆角拐角处出现内外接缝发虚
        var bgBd = new FrameworkElementFactory(typeof(Border), "bgBd");
        bgBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bgBd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetBinding(ContentPresenter.HorizontalAlignmentProperty, new System.Windows.Data.Binding("HorizontalContentAlignment") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        cp.SetBinding(ContentPresenter.VerticalAlignmentProperty, new System.Windows.Data.Binding("VerticalContentAlignment") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.AppendChild(cp);

        grid.AppendChild(bgBd);
        grid.AppendChild(bd);
        template.VisualTree = grid;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bgBd"));
        template.Triggers.Add(hover);
        return template;
    }

    private static ControlTemplate BuildStretchButtonTemplate(double radius, Brush hoverBg)
    {
        var template = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "PART_Bg");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);

        template.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "PART_Bg"));
        template.Triggers.Add(hover);
        return template;
    }

    // ===== 键盘交互 =====

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        // 解包中文输入法（IME）拦截的按键，避免中文状态下 Ctrl+C / Ctrl+V / Enter / 方向键失效
        Key key = e.Key == Key.ImeProcessed
            ? e.ImeProcessedKey
            : (e.Key == Key.System ? e.SystemKey : e.Key);

        if (key == Key.Escape)
        {
            if (_bubblePopup.IsOpen) { CloseBubble(); e.Handled = true; return; }
            if (_isFilterOpen) { CloseFilterFlyout(); e.Handled = true; return; }
            if (_selectedIds.Count > 1) { ClearMultiSelection(); e.Handled = true; return; }
            HideWithAnimation();
            e.Handled = true;
            return;
        }

        if (_visibleItems.Count == 0) return;

        bool ctrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        // Ctrl + C 复制当前选中条目到系统剪贴板（搜索框有选中文字时不拦截，方便复制搜索词）
        if (key == Key.C && ctrlHeld)
        {
            if (!_searchBox.IsKeyboardFocused || _searchBox.SelectionLength == 0)
            {
                CopySelectedToClipboard(plainOnly: shiftHeld);
                e.Handled = true;
                return;
            }
        }

        // Ctrl + V 在列表聚焦状态下直接写回并粘贴当前选中条目到原窗口（搜索框聚焦时保留正常粘贴搜索词）
        if (key == Key.V && ctrlHeld && !_searchBox.IsKeyboardFocused)
        {
            if (_selectedIds.Count > 1)
            {
                BatchMergePasteSelected();
            }
            else
            {
                int vIdx = _visibleItems.FindIndex(i => i.Id == _selectedId);
                if (vIdx < 0) vIdx = 0;
                WriteBackAndHide(_visibleItems[vIdx], shiftHeld);
            }
            e.Handled = true;
            return;
        }

        // Ctrl + A 全选当前列表（当搜索框无文字或未聚焦时生效，不干扰搜索框内文字全选）
        if (key == Key.A && ctrlHeld)
        {
            if (!_searchBox.IsKeyboardFocused || string.IsNullOrEmpty(_searchBox.Text))
            {
                _selectedIds.Clear();
                foreach (ClipboardEntry item in _visibleItems) _selectedIds.Add(item.Id);
                _selectedId = _visibleItems[0].Id;
                _selectionAnchorId = _selectedId;
                RefreshSelectionVisuals();
                e.Handled = true;
                return;
            }
        }

        int idx = _visibleItems.FindIndex(i => i.Id == _selectedId);
        if (idx < 0) idx = 0;

        if (key == Key.Down || key == Key.Up)
        {
            int nextIdx = key == Key.Down
                ? Math.Min(_visibleItems.Count - 1, idx + 1)
                : Math.Max(0, idx - 1);
            if (nextIdx >= _renderedCount) AppendNextBatch();

            string nextId = _visibleItems[nextIdx].Id;
            if (shiftHeld)
            {
                _selectionAnchorId ??= _selectedId ?? nextId;
                int anchorIdx = _visibleItems.FindIndex(i => i.Id == _selectionAnchorId);
                if (anchorIdx < 0) anchorIdx = idx;
                _selectedIds.Clear();
                int from = Math.Min(anchorIdx, nextIdx);
                int to = Math.Max(anchorIdx, nextIdx);
                for (int k = from; k <= to; k++) _selectedIds.Add(_visibleItems[k].Id);
            }
            else
            {
                _selectedIds.Clear();
                _selectedIds.Add(nextId);
                _selectionAnchorId = nextId;
            }

            _selectedId = nextId;
            RefreshSelectionVisuals();
            if (_cardMap.TryGetValue(_selectedId, out Border? selCard)) selCard.BringIntoView();
            if (_bubblePopup.IsOpen) OpenBubbleFor(_selectedId);
            e.Handled = true;
        }
        else if (key == Key.Enter)
        {
            if (_selectedIds.Count > 1)
            {
                BatchMergePasteSelected();
            }
            else
            {
                WriteBackAndHide(_visibleItems[idx], shiftHeld);
            }
            e.Handled = true;
        }
        else if (key == Key.Delete && (!_searchBox.IsKeyboardFocused || string.IsNullOrEmpty(_searchBox.Text)))
        {
            if (_selectedIds.Count > 1)
            {
                BatchDeleteSelected();
            }
            else
            {
                string targetId = _visibleItems[idx].Id;
                if (_bubbleEntryId == targetId) CloseBubble();
                _store.Delete(targetId);
            }
            e.Handled = true;
        }
        else if (key == Key.Space && !_searchBox.IsKeyboardFocused)
        {
            ClipboardEntry current = _visibleItems[idx];
            if (current.NeedsDetailPreview())
            {
                ToggleBubbleFor(current.Id);
            }
            e.Handled = true;
        }
        else if (key == Key.P && (!_searchBox.IsKeyboardFocused || ctrlHeld))
        {
            _store.TogglePin(_visibleItems[idx].Id);
            e.Handled = true;
        }
    }

    private void CopySelectedToClipboard(bool plainOnly)
    {
        if (_visibleItems.Count == 0) return;
        bool ok;
        string feedback;
        if (_selectedIds.Count > 1)
        {
            List<ClipboardEntry> selected = _visibleItems.Where(i => _selectedIds.Contains(i.Id)).ToList();
            List<string> parts = new();
            foreach (ClipboardEntry item in selected)
            {
                string text = item.Type == ClipboardItemType.Image
                    ? item.OcrText
                    : item.Type == ClipboardItemType.Files
                        ? string.Join(Environment.NewLine, item.FilePaths)
                        : item.PlainText;
                if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
            }
            if (parts.Count > 0)
            {
                ok = _monitor.WritePlainText(string.Join(Environment.NewLine, parts));
                feedback = ClipboardHistoryPlugin.L($"已复制 {parts.Count} 条", $"Copied {parts.Count}");
            }
            else if (selected.Count > 0)
            {
                ok = _monitor.WriteBack(selected[0], _store, plainTextOnly: false);
                feedback = ClipboardHistoryPlugin.L("已复制", "Copied");
            }
            else
            {
                ok = false;
                feedback = "";
            }
        }
        else
        {
            int cIdx = _visibleItems.FindIndex(i => i.Id == _selectedId);
            if (cIdx < 0) cIdx = 0;
            ClipboardEntry entry = _visibleItems[cIdx];
            ok = _monitor.WriteBack(entry, _store, plainOnly);
            feedback = entry.Type == ClipboardItemType.Image && !plainOnly
                ? ClipboardHistoryPlugin.L("已复制图片", "Image copied")
                : entry.Type == ClipboardItemType.Files && !plainOnly
                    ? ClipboardHistoryPlugin.L("已复制文件", "File copied")
                    : ClipboardHistoryPlugin.L("已复制", "Copied");
        }

        if (ok)
        {
            FlashFooterStatus(feedback);
        }
    }

    private void FlashFooterStatus(string message)
    {
        if (string.IsNullOrEmpty(_lastFooterStats))
            _lastFooterStats = _footerStatusText.Text ?? "";
        _copyFlashTimer.Stop();
        _footerStatusText.Text = message;
        _footerStatusText.Foreground = HexBrush("#16A34A");
        _copyFlashTimer.Start();
    }

    private static bool IsOwnProcessWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    private void WriteBackAndHide(ClipboardEntry entry, bool plainTextOnly)
    {
        CloseBubble();
        CloseFilterFlyout(immediate: true);
        bool ok = _monitor.WriteBack(entry, _store, plainTextOnly);
        if (ok)
        {
            HideAndAutoPasteIfEnabled();
        }
        else if (!_isWindowPinned)
        {
            Hide();
        }
    }

    private void HideAndAutoPasteIfEnabled()
    {
        bool shouldAutoPaste = _getConfig().AutoPaste;
        IntPtr targetHwnd = _previousForegroundHwnd;
        IntPtr targetFocus = _previousFocusHwnd;

        // 关键：在 Hide() 之前（当前进程仍拥有前台权限锁时）把焦点精准交还给原窗口及原输入控件，
        // 避免隐藏浮窗后系统把焦点弹给宿主隐藏窗口，彻底解决 Chrome/IDE/微信输入框失焦无法粘贴问题。
        if (shouldAutoPaste && targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
        {
            RestorePreviousWindowFocus(targetHwnd, targetFocus);
        }

        if (!_isWindowPinned)
        {
            Hide();
        }

        if (shouldAutoPaste)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(110).ConfigureAwait(false);
                    if (targetHwnd != IntPtr.Zero && IsWindow(targetHwnd) && GetForegroundWindow() != targetHwnd)
                    {
                        RestorePreviousWindowFocus(targetHwnd, targetFocus);
                        await Task.Delay(60).ConfigureAwait(false);
                    }
                    await SendCtrlVAsync().ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    private static void RestorePreviousWindowFocus(IntPtr targetHwnd, IntPtr targetFocusHwnd)
    {
        uint ourThread = GetCurrentThreadId();
        uint targetThread = GetWindowThreadProcessId(targetHwnd, out _);
        bool attached = false;
        try
        {
            if (targetThread != 0 && targetThread != ourThread)
            {
                attached = AttachThreadInput(ourThread, targetThread, true);
            }
            _ = BringWindowToTop(targetHwnd);
            _ = SetForegroundWindow(targetHwnd);
            if (targetFocusHwnd != IntPtr.Zero && IsWindow(targetFocusHwnd))
            {
                _ = SetFocus(targetFocusHwnd);
            }
        }
        catch { }
        finally
        {
            if (attached) _ = AttachThreadInput(ourThread, targetThread, false);
        }
    }

    private static async Task SendCtrlVAsync()
    {
        int size = Marshal.SizeOf<INPUT>();
        // 先释放可能尚未抬起的 Ctrl / Alt / Shift，避免物理按键与合成 Ctrl+V 冲突
        var release = new INPUT[]
        {
            CreateKeyInput(VkControl, keyUp: true),
            CreateKeyInput(VkMenu, keyUp: true),
            CreateKeyInput(VkShift, keyUp: true)
        };
        _ = SendInput((uint)release.Length, release, size);
        await Task.Delay(25).ConfigureAwait(false);

        var pressCtrl = new INPUT[] { CreateKeyInput(VkControl, keyUp: false) };
        _ = SendInput(1, pressCtrl, size);
        await Task.Delay(20).ConfigureAwait(false);

        var tapV = new INPUT[]
        {
            CreateKeyInput(VkV, keyUp: false),
            CreateKeyInput(VkV, keyUp: true),
            CreateKeyInput(VkControl, keyUp: true)
        };
        _ = SendInput((uint)tapV.Length, tapV, size);
    }

    private static INPUT CreateKeyInput(ushort vk, bool keyUp)
    {
        return new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = keyUp ? KeyEventFKeyUp : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    // ===== UI 辅助与扁平模板 =====

    private Button CreateIconButton(string svgPath, double iconSize, double buttonSize, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Width = buttonSize,
            Height = buttonSize,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Template = BuildFlatButtonTemplate(6, GetHoverBrush()),
            Content = ClipboardSvgIcons.Create(svgPath, iconSize, GetBrush("TextSecondary", "#475569"))
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Button CreateMiniActionBtn(string svgPath, string tooltip, Brush stroke, Action onClick, bool filled = false)
    {
        var btn = new Button
        {
            Width = 22,
            Height = 22,
            Margin = new Thickness(2, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Template = BuildFlatButtonTemplate(4, GetHoverBrush()),
            Content = ClipboardSvgIcons.Create(svgPath, 12, stroke, 1.9, filled)
        };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return btn;
    }

    private Button CreateChipButton(string text, bool active, Action onClick)
    {
        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush bg = active ? accent : GetBrush("ThemeInputBg", "#F1F5F9");
        var btn = new Button
        {
            Content = text,
            FontSize = 11.5,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 5, 0),
            Cursor = Cursors.Hand,
            Foreground = active ? Brushes.White : GetBrush("TextSecondary", "#475569"),
            Background = bg,
            BorderThickness = new Thickness(0),
            Template = BuildFlatButtonTemplate(5, active ? HexBrush("#005FB8") : GetHoverBrush())
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static ControlTemplate BuildFlatButtonTemplate(double radius, Brush hoverBrush)
    {
        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border), "PART_Bg");
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(FrameworkElement.HorizontalAlignmentProperty, new System.Windows.Data.Binding("HorizontalContentAlignment")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        presenter.SetBinding(FrameworkElement.VerticalAlignmentProperty, new System.Windows.Data.Binding("VerticalContentAlignment")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.AppendChild(presenter);

        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBrush, "PART_Bg"));
        template.Triggers.Add(hoverTrigger);

        return template;
    }

    private static ControlTemplate BuildTabButtonTemplate(Brush underlineBrush)
    {
        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        borderFactory.SetValue(Border.BorderBrushProperty, underlineBrush);
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 2));
        borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(FrameworkElement.HorizontalAlignmentProperty, new System.Windows.Data.Binding("HorizontalContentAlignment")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        presenter.SetBinding(FrameworkElement.VerticalAlignmentProperty, new System.Windows.Data.Binding("VerticalContentAlignment")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.AppendChild(presenter);

        template.VisualTree = borderFactory;
        return template;
    }

    private FrameworkElement CreateKeyHint(string keyText, string label)
    {
        var wrap = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 9, 0) };
        wrap.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = GetBrush("BorderLight", "#CBD5E1"),
            Background = GetBrush("ThemeInputBg", "#F8FAFC"),
            Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(0, 0, 3, 0),
            Child = new TextBlock
            {
                Text = keyText,
                FontSize = 10,
                Foreground = GetBrush("TextSecondary", "#475569")
            }
        });
        wrap.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = GetBrush("TextMuted", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center
        });
        return wrap;
    }

    private TextBox CreateReadOnlyTextArea(string text, double maxHeight = 180)
    {
        var tb = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = maxHeight,
            Padding = new Thickness(0, 2, 6, 10),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = GetBrush("TextMain", "#0F172A"),
            FontSize = 12.5
        };
        ScrollViewer.SetCanContentScroll(tb, false);
        tb.PreviewMouseWheel += (_, e) =>
        {
            var sv = FindVisualChild<ScrollViewer>(tb);
            if (sv != null && sv.ScrollableHeight > 0)
            {
                sv.ScrollToVerticalOffset(Math.Clamp(sv.VerticalOffset - e.Delta * 0.45, 0, sv.ScrollableHeight));
                e.Handled = true;
            }
        };
        return tb;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T target) return target;
            T? nested = FindVisualChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private UIElement CreateOcrSpinner()
    {
        var container = new Grid
        {
            Width = 26,
            Height = 26,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10)
        };
        container.Children.Add(new Ellipse
        {
            Width = 24,
            Height = 24,
            Stroke = GetBrush("BorderLight", "#E2E8F0"),
            StrokeThickness = 2.5
        });

        var arcRotate = new RotateTransform(0);
        var arc = new System.Windows.Shapes.Path
        {
            Width = 24,
            Height = 24,
            Stroke = GetBrush("ThemeAccent", "#0067C0"),
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M 12,1.25 A 10.75,10.75 0 0 1 22.75,12"),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = arcRotate
        };
        arcRotate.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = RepeatBehavior.Forever });
        container.Children.Add(arc);
        return container;
    }

    private static BitmapImage? LoadBitmapFromPath(string? path, int decodeWidth)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string SingleLine(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string compact = string.Join(" ", text.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= maxLen ? compact : compact[..maxLen] + "…";
    }

    private string GetFormatBadge(ClipboardEntry entry)
    {
        if (entry.IsSingleImageFile())
        {
            string ext = System.IO.Path.GetExtension(entry.FilePaths[0]).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) ext = ClipboardHistoryPlugin.L("图片", "IMG");
            if (!File.Exists(entry.FilePaths[0]))
            {
                bool hasCache = !string.IsNullOrEmpty(entry.ImageFileName) && File.Exists(_store.GetImagePath(entry.ImageFileName));
                return hasCache
                    ? ClipboardHistoryPlugin.L($"{ext} · 已缓存", $"{ext} · Cached")
                    : ClipboardHistoryPlugin.L($"{ext} · 已失效", $"{ext} · Missing");
            }
            return ext;
        }
        if (entry.IsColorHex(out _, out _)) return ClipboardHistoryPlugin.L("色值", "Color");
        if (entry.IsHttpUrl(out _)) return ClipboardHistoryPlugin.L("链接", "Link");

        return entry.Type switch
        {
            ClipboardItemType.RichText => ClipboardHistoryPlugin.L($"{entry.PlainText.Length} 字", $"{entry.PlainText.Length} chars"),
            ClipboardItemType.Image => entry.OcrStatus == ClipboardOcrStatus.Done
                ? ClipboardHistoryPlugin.L("已识字", "OCR")
                : "PNG",
            ClipboardItemType.Files => ClipboardHistoryPlugin.L($"{entry.FilePaths.Count} 文件", $"{entry.FilePaths.Count} files"),
            _ => ClipboardHistoryPlugin.L($"{entry.PlainText.Length} 字", $"{entry.PlainText.Length} chars")
        };
    }

    private static string FormatRelativeTime(DateTime utcTime)
    {
        TimeSpan diff = DateTime.UtcNow - utcTime;
        if (diff.TotalMinutes < 1) return ClipboardHistoryPlugin.L("刚刚", "Just now");
        if (diff.TotalHours < 1) return ClipboardHistoryPlugin.L($"{(int)diff.TotalMinutes} 分钟前", $"{(int)diff.TotalMinutes}m ago");
        if (diff.TotalDays < 1) return ClipboardHistoryPlugin.L($"{(int)diff.TotalHours} 小时前", $"{(int)diff.TotalHours}h ago");
        return ClipboardHistoryPlugin.L($"{(int)diff.TotalDays} 天前", $"{(int)diff.TotalDays}d ago");
    }

    private static Brush GetHoverBrush()
    {
        if (PluginTheme.TryResource("ThemeWindowBg") is SolidColorBrush bg && bg.Color.R < 60)
        {
            return HexBrush("#2A2A30");
        }
        return HexBrush("#E2E8F0");
    }

    private static Brush GetSelectedCardBrush()
    {
        if (PluginTheme.TryResource("ThemeWindowBg") is SolidColorBrush bg && bg.Color.R < 60)
        {
            return HexBrush("#1C2A3A");
        }
        return HexBrush("#EFF6FF");
    }

    private static Brush GetBrush(string resourceKey, string fallbackHex)
    {
        if (PluginTheme.TryResource(resourceKey) is Brush b) return b;
        return HexBrush(fallbackHex);
    }

    private static SolidColorBrush HexBrush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;
    private const ushort VkV = 0x56;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    private void ApplyNativeDwmFrame()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2（与宿主 ResultWindow 完全一致）
            int preference = 2;
            _ = DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
