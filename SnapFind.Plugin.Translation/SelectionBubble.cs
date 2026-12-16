using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 划词翻译气泡（v1.3.0）：
/// 完整保留原版 v1.2.1 紧凑单译文正文 + 底部单行标签秒切结构，避免纵向堆叠撑高遮挡正文；
/// 底部标签栏支持「自动并发引擎」秒切与「+ 模型」按需请求（加载后带 × 可移除），
/// 并在超出单行宽度时自动显现左右整项翻页箭头（不超出一行不显示箭头，且绝不半截截断标签）。
/// </summary>
public sealed class SelectionBubble : Window
{
    private const double AnchorGap = 8;
    private const double BubbleWidth = 460;
    private const double BubbleMinWidth = 380;
    private const int DeactivateGraceMs = 300;

    private readonly IHostServices _host;
    private readonly PluginConfig _config;
    private readonly TranslationRequest _request;
    private readonly string _sourceText;
    private readonly Rect? _selectionBounds;
    private readonly Action<string>? _openInWindow;

    private readonly Border _frame;
    private readonly TextBlock _dirText;
    private readonly StackPanel _loading;
    private readonly ScrollViewer _bodyScroll;
    private readonly TextBlock _bodyText;
    private readonly Border _sourcePanel;
    private readonly TextBlock _sourceBlock;
    private readonly TextBlock _sourceToggle;
    private readonly Grid _tabsBar;
    private readonly Button _leftArrow;
    private readonly Button _rightArrow;
    private readonly StackPanel _tabsPanel;
    private readonly TextBlock _statusText;
    private ToggleButton? _pinButton;

    private readonly Dictionary<string, BubbleTabState> _tabStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _tabOrder = new();
    private string _activeId = "";
    private int _pageStart;

    private CancellationTokenSource? _cts;
    private bool _sourceVisible;
    private bool _pinned;
    private bool _placed;
    private bool _closed;
    private bool _closing;
    private bool _wasForeground;
    private DateTime _shownAt = DateTime.MaxValue;
    private IntPtr _ownHwnd = IntPtr.Zero;
    private DispatcherTimer? _focusWatch;

    private const string GeoOpenWindow = "M18 13 V19 A2 2 0 0 1 16 21 H5 A2 2 0 0 1 3 19 V8 A2 2 0 0 1 5 6 H11 M15 3 H21 V9 M10 14 L21 3";
    private const string GeoChevronLeft = "M15 18 L9 12 L15 6";
    private const string GeoChevronRight = "M9 18 L15 12 L9 6";

    private sealed class BubbleTabState
    {
        public string EngineId = "";
        public TranslationProviderKind Kind;
        public string ProviderPresetId = "";
        public string ShortName = "";
        public string AccentHex = "#0067C0";
        public bool IsAutoInBubble;
        public bool Loaded;
        public bool Loading;
        public bool Success;
        public string Translation = "";
        public string Error = "";
    }

    public SelectionBubble(
        IHostServices host,
        PluginConfig config,
        TranslationRequest request,
        string sourceText,
        Rect? selectionBounds = null,
        Action<string>? openInWindow = null)
    {
        _host = host;
        _config = config;
        _request = request;
        _sourceText = sourceText ?? "";
        _selectionBounds = selectionBounds;
        _openInWindow = openInWindow;
        _config.EnsureNormalized(_host);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        Width = BubbleWidth;
        MinWidth = BubbleMinWidth;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, sans-serif");
        FontSize = 12.5;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _dirText = PluginUi.Text(BuildDirectionLabel(), 12, "TextSecondary", FontWeights.Medium, wrap: false);
        _dirText.TextTrimming = TextTrimming.CharacterEllipsis;
        _dirText.VerticalAlignment = VerticalAlignment.Center;
        _dirText.Margin = new Thickness(6, 0, 6, 0);

        _loading = BuildSkeleton();

        _bodyText = PluginUi.Text("", 14, "TextMain");
        _bodyText.LineHeight = 22;

        _sourceBlock = PluginUi.Text(_sourceText, 12, "TextMuted");
        _sourceBlock.LineHeight = 18;

        _sourcePanel = new Border
        {
            Visibility = _config.BubbleShowSource ? Visibility.Visible : Visibility.Collapsed,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 8, 0, 0),
            Margin = new Thickness(0, 8, 0, 0),
            Child = _sourceBlock
        };
        _sourcePanel.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        _sourceVisible = _config.BubbleShowSource;

        var bodyHost = new StackPanel();
        bodyHost.Children.Add(_bodyText);
        bodyHost.Children.Add(_sourcePanel);

        _bodyScroll = new ScrollViewer
        {
            Content = bodyHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(0, 9, 0, 0),
            MaxHeight = Math.Max(140, SystemParameters.WorkArea.Height * 0.42),
            Visibility = Visibility.Collapsed
        };

        _sourceToggle = PluginUi.Text(SourceToggleLabel(), 11.5, "TextMuted", wrap: false);
        _sourceToggle.Cursor = Cursors.Hand;
        _sourceToggle.Margin = new Thickness(0, 8, 0, 0);
        _sourceToggle.Visibility = Visibility.Collapsed;
        _sourceToggle.MouseLeftButtonDown += (_, e) =>
        {
            _sourceVisible = !_sourceVisible;
            _sourcePanel.Visibility = _sourceVisible ? Visibility.Visible : Visibility.Collapsed;
            _sourceToggle.Text = SourceToggleLabel();
            e.Handled = true;
        };

        // 底部单行标签栏：仅当超出一行时才显示左右整项翻页箭头
        _leftArrow = CreateArrowButton(GeoChevronLeft, Loc.L(_host, "上一项", "Previous"), () =>
        {
            if (_pageStart > 0) { _pageStart--; LayoutWholeTabs(); }
        });
        _rightArrow = CreateArrowButton(GeoChevronRight, Loc.L(_host, "下一项", "Next"), () =>
        {
            if (_pageStart < _tabOrder.Count - 1) { _pageStart++; LayoutWholeTabs(); }
        });
        _tabsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _tabsBar = new Grid
        {
            Margin = new Thickness(0, 9, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _tabsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _tabsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _tabsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_leftArrow, 0);
        Grid.SetColumn(_tabsPanel, 1);
        Grid.SetColumn(_rightArrow, 2);
        _tabsBar.Children.Add(_leftArrow);
        _tabsBar.Children.Add(_tabsPanel);
        _tabsBar.Children.Add(_rightArrow);

        var tabsSepWrap = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 8, 0, 0),
            Child = _tabsBar
        };
        tabsSepWrap.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        _statusText = PluginUi.Text("", 11, "TextMuted", wrap: false);
        _statusText.Margin = new Thickness(0, 6, 0, 0);
        _statusText.Visibility = Visibility.Collapsed;

        _frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 10, 13, 11)
        };
        _frame.SetResourceReference(Border.BackgroundProperty, "CardBg");
        _frame.SetResourceReference(Border.BorderBrushProperty, "DialogBorder");

        var root = new StackPanel();
        root.Children.Add(BuildHeader());
        root.Children.Add(_loading);
        root.Children.Add(_bodyScroll);
        root.Children.Add(_sourceToggle);
        root.Children.Add(tabsSepWrap);
        root.Children.Add(_statusText);
        _frame.Child = root;
        Content = _frame;

        InitTabStates();

        Closed += OnClosed;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) CloseSafely(); };
        Deactivated += (_, _) =>
        {
            if (_pinned) return;
            if ((DateTime.UtcNow - _shownAt).TotalMilliseconds < DeactivateGraceMs) return;
            CloseSafely();
        };
        Loaded += (_, _) =>
        {
            Activate();
            _ownHwnd = new WindowInteropHelper(this).Handle;
            if (_ownHwnd != IntPtr.Zero && SelectionGrab.GetForegroundWindow() == _ownHwnd)
                _wasForeground = true;

            _focusWatch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(140) };
            _focusWatch.Tick += (_, _) =>
            {
                if (_pinned || _closed || _closing) return;
                if ((DateTime.UtcNow - _shownAt).TotalMilliseconds < DeactivateGraceMs) return;

                IntPtr fg = SelectionGrab.GetForegroundWindow();
                if (_ownHwnd != IntPtr.Zero && fg == _ownHwnd)
                {
                    _wasForeground = true;
                    return;
                }

                // 仅当气泡曾成功获得前台焦点后再失去焦点时自动关闭；
                // 若因 Windows 前台锁未能自动激活，则仅在用户点击气泡外部时关闭，避免 300ms 秒退。
                if (_wasForeground)
                {
                    CloseSafely();
                    return;
                }

                if (IsMouseClickedOutside()) CloseSafely();
            };
            _focusWatch.Start();
        };
    }

    // ───────────────────────────── 构建与初始化 ─────────────────────────────

    private FrameworkElement BuildHeader()
    {
        var header = new Grid { Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = PluginUi.Glyph("GeoLanguages", 14, "BrandBlue");
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        header.Children.Add(icon);

        Grid.SetColumn(_dirText, 1);
        header.Children.Add(_dirText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

        if (_openInWindow != null)
        {
            var openBtn = CreateSmallVectorButton(GeoOpenWindow, Loc.L(_host, "在独立窗口打开对比", "Open in translator window"), () =>
            {
                _openInWindow.Invoke(_sourceText);
                CloseSafely();
            });
            actions.Children.Add(openBtn);
        }

        _pinButton = new ToggleButton
        {
            Width = 26,
            Height = 26,
            Margin = new Thickness(2, 0, 0, 0),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = Loc.L(_host, "固定气泡", "Pin bubble"),
            Content = PluginUi.Glyph("GeoPin", 13.5, "TextSecondary", 1.8, followForeground: true),
            Template = ParsePinTemplate()
        };
        _pinButton.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        _pinButton.Click += (_, _) => { _pinned = _pinButton.IsChecked == true; };
        actions.Children.Add(_pinButton);

        actions.Children.Add(PluginUi.IconButton("GeoCopy", Loc.L(_host, "复制译文", "Copy translation"), CopyActiveBody));
        actions.Children.Add(PluginUi.IconButton("GeoClose", Loc.L(_host, "关闭（Esc）", "Close (Esc)"), CloseSafely, danger: true));

        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);

        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) != null) return;
            try { DragMove(); } catch (InvalidOperationException) { }
        };

        return header;
    }

    private StackPanel BuildSkeleton()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 2) };
        for (int i = 0; i < 2; i++)
        {
            var line = new Border
            {
                Height = 9,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, i == 0 ? 0 : 8, i == 0 ? 32 : 90, 0)
            };
            line.SetResourceReference(Border.BackgroundProperty, "BorderLight");
            panel.Children.Add(line);
        }
        return panel;
    }

    private void InitTabStates()
    {
        _tabStates.Clear();
        _tabOrder.Clear();

        var autoBubbleIds = new HashSet<string>(_request.Targets.Select(t => t.EngineId), StringComparer.OrdinalIgnoreCase);

        // 1) 自动在气泡并发运行的引擎排最前
        foreach (TranslationTargetSpec t in _request.Targets)
        {
            var st = new BubbleTabState
            {
                EngineId = t.EngineId,
                Kind = t.Kind,
                ProviderPresetId = t.ProviderPresetId,
                ShortName = ShortLabel(t.EngineId, t.DisplayName),
                AccentHex = t.AccentHex,
                IsAutoInBubble = true,
                Loading = true
            };
            _tabStates[t.EngineId] = st;
            _tabOrder.Add(t.EngineId);
        }

        // 2) 其余已配置但未自动运行的引擎作为按需「+ 标签」排在后面
        foreach (TranslationEngineItem eng in _config.Engines)
        {
            if (!_config.IsEngineUsable(eng) || autoBubbleIds.Contains(eng.Id)) continue;
            var (dispName, _, accentHex) = _config.ResolveEngineDisplay(eng, _host);
            var st = new BubbleTabState
            {
                EngineId = eng.Id,
                Kind = eng.Kind,
                ProviderPresetId = _config.ResolveEnginePresetId(eng),
                ShortName = ShortLabel(eng.Id, dispName),
                AccentHex = accentHex,
                IsAutoInBubble = false,
                Loaded = false
            };
            _tabStates[eng.Id] = st;
            _tabOrder.Add(eng.Id);
        }

        if (_tabOrder.Count > 0) _activeId = _tabOrder[0];
    }

    private string ShortLabel(string engineId, string displayName)
    {
        if (string.Equals(engineId, "builtin:bilibili", StringComparison.OrdinalIgnoreCase))
            return Loc.L(_host, "哔哩哔哩", "Bilibili");
        if (string.Equals(engineId, "builtin:edge", StringComparison.OrdinalIgnoreCase))
            return "Edge";
        return displayName;
    }

    private string BuildDirectionLabel()
    {
        string detected = Loc.L(_host, Languages.DetectNameZh(_sourceText), Languages.DetectNameEn(_sourceText));
        string tgtCode = Languages.ResolveTargetCode(Languages.AutoCode, _sourceText);
        LanguageOption tgt = Languages.Find(tgtCode);
        return $"{detected} → {Loc.L(_host, tgt.ZhName, tgt.EnName)}";
    }

    private string SourceToggleLabel() =>
        _sourceVisible ? Loc.L(_host, "隐藏原文", "Hide source") : Loc.L(_host, "显示原文", "Show source");

    // ───────────────────────────── 呈现与翻译 ─────────────────────────────

    public void Present()
    {
        if (_placed) return;
        _placed = true;
        try
        {
            Opacity = 0;
            Left = -32000;
            Top = -32000;
            Show();
            UpdateLayout();
            PlaceNearSelection();
            Opacity = 1;
            _shownAt = DateTime.UtcNow;
        }
        catch (InvalidOperationException)
        {
            _closed = true;
            return;
        }
        _ = RunInitialTranslationAsync();
    }

    private void PlaceNearSelection()
    {
        Rect wa = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : BubbleWidth;
        double h = ActualHeight > 0 ? ActualHeight : 160;

        PresentationSource? src = PresentationSource.FromVisual(this);
        double scaleX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        double left, top;
        if (_selectionBounds.HasValue && _selectionBounds.Value.Width > 0)
        {
            Rect raw = _selectionBounds.Value;
            Rect b = new Rect(raw.Left / scaleX, raw.Top / scaleY, raw.Width / scaleX, raw.Height / scaleY);
            left = Math.Max(wa.Left + 8, Math.Min(b.Left, wa.Right - w - 8));
            top = b.Bottom + AnchorGap;
            if (top + h > wa.Bottom - 8)
            {
                top = Math.Max(wa.Top + 8, b.Top - h - AnchorGap);
            }
        }
        else
        {
            Point cursor = GetCursorPos(out WinPoint pt)
                ? new Point(pt.X, pt.Y)
                : new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            double cx = cursor.X / scaleX;
            double cy = cursor.Y / scaleY;

            left = Math.Max(wa.Left + 8, Math.Min(cx - w / 3, wa.Right - w - 8));
            top = cy + 18;
            if (top + h > wa.Bottom - 8) top = Math.Max(wa.Top + 8, cy - h - 18);
        }

        Left = left;
        Top = top;
    }

    private async Task RunInitialTranslationAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        if (_request.Targets.Count == 0)
        {
            _loading.Visibility = Visibility.Collapsed;
            _bodyScroll.Visibility = Visibility.Visible;
            _bodyText.Text = Loc.L(_host, "尚未启用划词翻译引擎，请前往插件设置开启", "No selection bubble engines enabled");
            return;
        }

        bool firstArrived = false;
        try
        {
            var progress = new Progress<ProviderTranslation>(item =>
            {
                if (_closed || ct.IsCancellationRequested) return;
                if (!_tabStates.TryGetValue(item.EngineId ?? "", out BubbleTabState? st))
                    st = _tabStates.Values.FirstOrDefault(s => s.IsAutoInBubble && s.Loading);
                if (st == null) return;

                st.Loading = false;
                st.Loaded = true;
                st.Success = item.Success;
                st.Translation = item.Text ?? "";
                st.Error = item.Error ?? "";

                if (!firstArrived && st.Success)
                {
                    firstArrived = true;
                    // 若主译文尚未返回，先切到当前已成功的；若主译文返回则优先展示主译文
                    if (!_tabStates.TryGetValue(_activeId, out BubbleTabState? cur) || !cur.Success)
                        _activeId = st.EngineId;
                }
                RefreshBodyAndTabs();
            });

            await TranslationService.RunAsync(_request, ct, item => ((IProgress<ProviderTranslation>)progress).Report(item));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _loading.Visibility = Visibility.Collapsed;
                _bodyScroll.Visibility = Visibility.Visible;
                _bodyText.Text = ex.Message;
            }
        }

        if (!_closed) RefreshBodyAndTabs();
    }

    private async Task LoadOnDemandTabAsync(BubbleTabState st)
    {
        if (st.Loading) return;
        st.Loading = true;
        st.Loaded = true;
        _activeId = st.EngineId;
        RefreshBodyAndTabs();

        try
        {
            TranslationRequest req = _config.BuildSingleEngineRequest(_host, st.EngineId, _sourceText, Languages.AutoCode, Languages.AutoCode);
            var progress = new Progress<ProviderTranslation>(item =>
            {
                if (_closed) return;
                st.Loading = false;
                st.Success = item.Success;
                st.Translation = item.Text ?? "";
                st.Error = item.Error ?? "";
                RefreshBodyAndTabs();
            });
            await TranslationService.RunAsync(req, _cts?.Token ?? CancellationToken.None, item => ((IProgress<ProviderTranslation>)progress).Report(item));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed)
            {
                st.Loading = false;
                st.Success = false;
                st.Error = ex.Message;
                RefreshBodyAndTabs();
            }
        }
    }

    // ───────────────────────────── 渲染正文与底部整项翻页标签 ─────────────────────────────

    private void RefreshBodyAndTabs()
    {
        if (_tabStates.TryGetValue(_activeId, out BubbleTabState? active))
        {
            if (active.Loading)
            {
                _loading.Visibility = Visibility.Visible;
                _bodyScroll.Visibility = Visibility.Collapsed;
            }
            else
            {
                _loading.Visibility = Visibility.Collapsed;
                _bodyScroll.Visibility = Visibility.Visible;
                _sourceToggle.Visibility = Visibility.Visible;
                _bodyText.Text = active.Success
                    ? active.Translation
                    : (string.IsNullOrWhiteSpace(active.Error) ? Loc.L(_host, "翻译失败", "Translation failed") : active.Error);
            }
        }

        RebuildTabsUI();
    }

    private void RebuildTabsUI()
    {
        _tabsPanel.Children.Clear();
        if (_tabOrder.Count <= 1)
        {
            _tabsBar.Visibility = Visibility.Collapsed;
            return;
        }
        _tabsBar.Visibility = Visibility.Visible;

        foreach (string id in _tabOrder)
        {
            if (!_tabStates.TryGetValue(id, out BubbleTabState? st)) continue;
            bool isOnDemandIdle = !st.IsAutoInBubble && !st.Loaded;
            bool isActive = string.Equals(id, _activeId, StringComparison.OrdinalIgnoreCase);

            var contentStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (isOnDemandIdle)
            {
                var plusTxt = new TextBlock
                {
                    Text = "+ " + st.ShortName,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                plusTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
                contentStack.Children.Add(plusTxt);
            }
            else
            {
                var icon = BrandIcons.Create(st.Kind, st.ProviderPresetId, 12);
                icon.Margin = new Thickness(0, 0, 5, 0);
                contentStack.Children.Add(icon);

                var label = new TextBlock
                {
                    Text = st.ShortName,
                    FontSize = 11.5,
                    FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "BrandBlue" : "TextSecondary");
                contentStack.Children.Add(label);

                // 按需加载进来的项右侧附带 × 移除按钮
                if (!st.IsAutoInBubble && st.Loaded)
                {
                    var rmBtn = new Button
                    {
                        Content = "×",
                        Width = 15,
                        Height = 15,
                        Margin = new Thickness(4, 0, 0, 0),
                        Padding = new Thickness(0),
                        FontSize = 11,
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Cursor = Cursors.Hand,
                        Focusable = false,
                        ToolTip = Loc.L(_host, "从当前气泡移除", "Remove from bubble"),
                        Template = ParseMiniBtnTemplate()
                    };
                    rmBtn.SetResourceReference(Control.ForegroundProperty, "TextMuted");
                    rmBtn.Click += (_, e) =>
                    {
                        e.Handled = true;
                        st.Loaded = false;
                        st.Loading = false;
                        st.Success = false;
                        st.Translation = "";
                        if (string.Equals(_activeId, st.EngineId, StringComparison.OrdinalIgnoreCase))
                        {
                            _activeId = _tabOrder.FirstOrDefault(x => _tabStates[x].IsAutoInBubble) ?? _tabOrder[0];
                        }
                        RefreshBodyAndTabs();
                    };
                    contentStack.Children.Add(rmBtn);
                }
            }

            var tabBtn = new Button
            {
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                Focusable = false,
                BorderThickness = new Thickness(1),
                Content = contentStack,
                Template = ParseTabButtonTemplate(isOnDemandIdle)
            };
            if (isActive)
            {
                tabBtn.SetResourceReference(Control.BackgroundProperty, "BrandBlueSoft");
                tabBtn.SetResourceReference(Control.BorderBrushProperty, "BrandBlue");
            }
            else if (isOnDemandIdle)
            {
                tabBtn.Background = Brushes.Transparent;
                tabBtn.SetResourceReference(Control.BorderBrushProperty, "BorderLight");
            }
            else
            {
                tabBtn.SetResourceReference(Control.BackgroundProperty, "ThemeHoverBg");
                tabBtn.BorderBrush = Brushes.Transparent;
            }

            tabBtn.Click += (_, _) =>
            {
                if (isOnDemandIdle) _ = LoadOnDemandTabAsync(st);
                else
                {
                    _activeId = st.EngineId;
                    RefreshBodyAndTabs();
                }
            };
            _tabsPanel.Children.Add(tabBtn);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(LayoutWholeTabs));
    }

    /// <summary>
    /// 整项翻页排版：
    /// 1) 所有标签总宽度 ≤ 可用宽度时，隐藏左右箭头；
    /// 2) 超出一行时显示 ‹ / › 箭头，并按完整标签项步进显示，绝不将任一标签截断一半。
    /// </summary>
    private void LayoutWholeTabs()
    {
        if (_tabsPanel.Children.Count == 0) return;

        double totalBarWidth = _tabsBar.ActualWidth > 40 ? _tabsBar.ActualWidth : (BubbleWidth - 28);
        var items = _tabsPanel.Children.OfType<FrameworkElement>().ToList();
        var widths = new double[items.Count];
        double totalNeed = 0;

        for (int i = 0; i < items.Count; i++)
        {
            items[i].Visibility = Visibility.Visible;
            items[i].Measure(new Size(double.PositiveInfinity, 24));
            widths[i] = items[i].DesiredSize.Width;
            totalNeed += widths[i];
        }

        if (totalNeed <= totalBarWidth + 1)
        {
            _leftArrow.Visibility = Visibility.Collapsed;
            _rightArrow.Visibility = Visibility.Collapsed;
            _pageStart = 0;
            return;
        }

        _leftArrow.Visibility = Visibility.Visible;
        _rightArrow.Visibility = Visibility.Visible;
        double availWithArrows = Math.Max(80, totalBarWidth - 22 - 22 - 8);

        _pageStart = Math.Clamp(_pageStart, 0, Math.Max(0, items.Count - 1));
        double used = 0;
        int endIdx = _pageStart;

        for (int i = 0; i < items.Count; i++) items[i].Visibility = Visibility.Collapsed;
        for (int i = _pageStart; i < items.Count; i++)
        {
            if (i > _pageStart && used + widths[i] > availWithArrows) break;
            items[i].Visibility = Visibility.Visible;
            used += widths[i];
            endIdx = i;
        }

        // 若已到末尾且左侧仍有空间，自动向左回补完整标签
        while (_pageStart > 0 && endIdx == items.Count - 1)
        {
            if (used + widths[_pageStart - 1] <= availWithArrows)
            {
                _pageStart--;
                items[_pageStart].Visibility = Visibility.Visible;
                used += widths[_pageStart];
            }
            else break;
        }

        _leftArrow.IsEnabled = _pageStart > 0;
        _rightArrow.IsEnabled = endIdx < items.Count - 1;
    }

    private void CopyActiveBody()
    {
        if (_tabStates.TryGetValue(_activeId, out BubbleTabState? st) && st.Success && !string.IsNullOrWhiteSpace(st.Translation))
        {
            try { Clipboard.SetText(st.Translation); } catch { }
            _statusText.Text = Loc.L(_host, "已复制译文", "Copied");
            _statusText.Visibility = Visibility.Visible;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _closing = true;
        _focusWatch?.Stop();
        _focusWatch = null;
        _cts?.Cancel();
        _cts?.Dispose();
    }

    private void CloseSafely()
    {
        if (_closing || _closed) return;
        _closing = true;
        try { Close(); } catch (InvalidOperationException) { }
    }

    // ───────────────────────────── 控件模板辅助 ─────────────────────────────

    private static Button CreateArrowButton(string geom, string tooltip, Action onClick)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geom),
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        path.SetResourceReference(Shape.StrokeProperty, "TextSecondary");

        var btn = new Button
        {
            Width = 22,
            Height = 24,
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip,
            BorderThickness = new Thickness(1),
            Content = path,
            Template = ParseArrowTemplate()
        };
        btn.SetResourceReference(Control.BackgroundProperty, "ThemeHoverBg");
        btn.SetResourceReference(Control.BorderBrushProperty, "BorderLight");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateSmallVectorButton(string geom, string tooltip, Action onClick)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geom),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        path.SetResourceReference(Shape.StrokeProperty, "TextSecondary");

        var btn = new Button
        {
            Width = 26,
            Height = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip,
            Content = path,
            Template = ParseMiniBtnTemplate()
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return new SolidColorBrush(Color.FromRgb(0, 103, 192)); }
    }

    private static ControlTemplate ParsePinTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""ToggleButton"">
  <Border x:Name=""bg"" Background=""{TemplateBinding Background}"" CornerRadius=""5"">
    <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""bg"" Property=""Background"" Value=""{DynamicResource ThemeHoverBg}""/>
    </Trigger>
    <Trigger Property=""IsChecked"" Value=""True"">
      <Setter Property=""Foreground"" Value=""{DynamicResource BrandBlue}""/>
      <Setter TargetName=""bg"" Property=""Background"" Value=""{DynamicResource BrandBlueSoft}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseArrowTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Button"">
  <Border x:Name=""bd"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""4"">
    <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource BrandBlue}""/>
    </Trigger>
    <Trigger Property=""IsEnabled"" Value=""False"">
      <Setter TargetName=""bd"" Property=""Opacity"" Value=""0.32""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseTabButtonTemplate(bool dashed)
    {
        string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Button"">
  <Border x:Name=""bd"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""5"" Padding=""{TemplateBinding Padding}"">
    <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource BrandBlue}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        _ = dashed;
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseMiniBtnTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Button"">
  <Border x:Name=""bd"" Background=""{TemplateBinding Background}"" CornerRadius=""4"">
    <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ThemeHoverBg}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private bool IsMouseClickedOutside()
    {
        bool pressed = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
        if (!pressed || !GetCursorPos(out WinPoint pt)) return false;

        PresentationSource? src = PresentationSource.FromVisual(this);
        double scaleX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        double cx = pt.X / scaleX;
        double cy = pt.Y / scaleY;
        return cx < Left || cx > Left + ActualWidth || cy < Top || cy > Top + ActualHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WinPoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
