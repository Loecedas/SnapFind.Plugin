using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 划词翻译气泡。
///
/// 三条与 v1.6.x 不同的原则：
/// 1. **按下热键的同一帧就显形**。旧版等译文回来才 Show，实测要 1.1–1.5 秒，这段时间屏幕上什么都没有，
///    用户会以为热键没生效、再按一次，两个气泡互相关闭。现在先出骨架 + 方向 + 进度，译文到了原地替换。
/// 2. **不靠点正文复制**。旧版点一下正文就复制并 400ms 后关窗，误触即丢失。现在复制 / 置顶 / 关闭
///    是四个显式图标，复制之后气泡留着（设置里可改）。
/// 3. **失败要给出路**。旧版全失败只剩「翻译失败」四个字，复制按钮还是坏的。现在给
///    「重试 / 复制原文 / 在窗口中打开」三个出口。
/// </summary>
public sealed class SelectionBubble : Window
{
    private const double AnchorGap = 8;
    private const double MaxHeightRatio = 0.75;
    private const double ChromeReserve = 150.0;
    private const double MinBodyHeight = 80.0;
    private const double MinAnchorSpace = 220.0;
    private const double MinWindowHeight = 150.0;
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
    private readonly StackPanel _bodyHost;
    private readonly TextBlock _body;
    private readonly Border _sourcePanel;
    private readonly TextBlock _sourceBlock;
    private readonly TextBlock _sourceToggle;
    private readonly StackPanel _tabs;
    private readonly StackPanel _actions;
    private readonly TextBlock _status;

    private readonly List<ProviderTranslation> _successes = new();
    private readonly List<RadioButton> _tabButtons = new();

    private CancellationTokenSource? _cts;
    private IDisposable? _languageSubscription;
    private string _copiedText = "";
    private int _active;
    private bool _syncingTabs;
    private bool _sourceVisible;
    private bool _userMoved;
    private bool _pinned;
    private ToggleButton? _pinButton;
    private DateTime _requestStarted;
    private bool _placed;
    private bool _placeAbove;
    private bool _placeCentered;
    private double _anchorTop, _anchorBottom, _anchorLeft;
    private double _workLeft, _workTop, _workRight, _workBottom;
    private double _spaceBudget;
    private bool _closed;
    private bool _closing;
    private DispatcherTimer? _focusWatch;
    private IntPtr _ownHwnd = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private LowLevelMouseProc? _mouseHookProc;

    public SelectionBubble(IHostServices host, PluginConfig config, TranslationRequest request, string sourceText,
        Rect? selectionBounds = null, Action<string>? openInWindow = null)
    {
        _host = host;
        _config = config;
        _request = request;
        _sourceText = sourceText;
        _selectionBounds = selectionBounds;
        _openInWindow = openInWindow;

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

        _dirText = PluginUi.Text("", 11.5, "TextSecondary", wrap: false);
        _dirText.TextTrimming = TextTrimming.CharacterEllipsis;
        _dirText.Margin = new Thickness(6, 0, 6, 0);


        _loading = BuildSkeleton();

        _body = PluginUi.Text("", 14, "TextMain");
        _body.LineHeight = 20;

        _sourceBlock = PluginUi.Text(_sourceText, 12.5, "TextMuted");
        _sourceBlock.LineHeight = 19;
        _sourceBlock.Margin = new Thickness(0, 8, 0, 0);

        _sourcePanel = new Border { Visibility = Visibility.Collapsed, Child = _sourceBlock };
        _sourcePanel.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        _sourcePanel.BorderThickness = new Thickness(0, 1, 0, 0);
        _sourcePanel.Padding = new Thickness(0, 8, 0, 0);
        _sourcePanel.Margin = new Thickness(0, 8, 0, 0);

        _bodyHost = new StackPanel();
        _bodyHost.Children.Add(_body);
        _bodyHost.Children.Add(_sourcePanel);

        _bodyScroll = new ScrollViewer
        {
            Content = _bodyHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };

        _sourceToggle = PluginUi.Text("", 11.5, "TextMuted", wrap: false);
        _sourceToggle.Cursor = Cursors.Hand;
        _sourceToggle.Margin = new Thickness(0, 9, 0, 0);
        _sourceToggle.Visibility = Visibility.Collapsed;
        _sourceToggle.MouseLeftButtonDown += (_, e) =>
        {
            ToggleSource();
            e.Handled = true;
        };

        _tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };

        _actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
        _status = PluginUi.Text("", 11, "TextMuted", wrap: false);
        _status.Visibility = Visibility.Collapsed;

        _frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10)
        };
        _frame.SetResourceReference(Border.BackgroundProperty, "CardBg");
        _frame.SetResourceReference(Border.BorderBrushProperty, "DialogBorder");

        var root = new StackPanel();
        root.Children.Add(BuildHeader());
        root.Children.Add(_loading);
        root.Children.Add(_bodyScroll);
        root.Children.Add(_sourceToggle);
        root.Children.Add(_tabs);
        root.Children.Add(_actions);
        root.Children.Add(_status);
        _frame.Child = root;
        Content = _frame;

        UpdateStaticTexts();
        _languageSubscription = _host.OnLanguageChanged(_ => UpdateStaticTexts());
        Closed += OnClosed;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) CloseSafely();
        };
        Deactivated += (_, _) =>
        {
            if (_pinned) return;
            if ((DateTime.UtcNow - _shownAt).TotalMilliseconds < DeactivateGraceMs) return;
            CloseSafely();
        };

        // Deactivated 不够可靠：这个气泡和宿主的 OCR 窗口都是 Topmost，两个 Topmost 窗口之间
        // 切换激活时，Windows 不一定会给这边发 Deactivated（尤其气泡从没真正抢到过焦点的时候），
        // 实测表现就是“点别处、切到别的窗口，气泡一直不关”。改用轮询前台窗口句柄兜底，
        // 不依赖 WPF 的激活事件，谁是前台窗口由 Win32 直接查。
        Loaded += (_, _) =>
        {
            Activate();
            _ownHwnd = new WindowInteropHelper(this).Handle;
            InstallMouseHook();
            _focusWatch = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _focusWatch.Tick += (_, _) =>
            {
                if (_pinned || _closed || _closing) return;
                if ((DateTime.UtcNow - _shownAt).TotalMilliseconds < DeactivateGraceMs) return;
                if (_ownHwnd != IntPtr.Zero && SelectionGrab.GetForegroundWindow() != _ownHwnd) CloseSafely();
            };
            _focusWatch.Start();
        };
    }

    private DateTime _shownAt = DateTime.MaxValue;

    // ───────────────────────────── 构建 ─────────────────────────────

    private FrameworkElement BuildHeader()
    {
        var header = new Grid { Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = PluginUi.Glyph("GeoLanguages", 14, "BrandBlue");
        Grid.SetColumn(icon, 0);
        header.Children.Add(icon);

        Grid.SetColumn(_dirText, 1);
        header.Children.Add(_dirText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

        _pinButton = new ToggleButton
        {
            Width = 26,
            Height = 26,
            Margin = new Thickness(2, 0, 0, 0),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = PluginUi.Glyph("GeoPin", 14, "TextSecondary", 1.8, followForeground: true)
        };
        _pinButton.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        _pinButton.Template = ToggleTemplate();
        _pinButton.Click += (_, _) =>
        {
            _pinned = _pinButton.IsChecked == true;
            UpdateStaticTexts();
        };
        AutomationProperties.SetName(_pinButton, Loc.L(_host, "固定气泡", "Pin bubble"));
        _pinButton.ToolTip = Loc.L(_host, "固定：点到别处不关闭", "Pin: keep open when unfocused");
        actions.Children.Add(_pinButton);

        actions.Children.Add(PluginUi.IconButton("GeoCopy", Loc.L(_host, "复制译文", "Copy translation"), CopyBody));
        actions.Children.Add(PluginUi.IconButton("GeoClose", Loc.L(_host, "关闭（Esc）", "Close (Esc)"), CloseSafely, danger: true));

        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);

        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) != null) return;
            try
            {
                _userMoved = true;
                DragMove();
            }
            catch (InvalidOperationException) { }
        };

        header.Cursor = Cursors.SizeAll;
        return header;
    }

    private static ControlTemplate ToggleTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "bg";
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(ToggleButton)) { VisualTree = border };

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ThemeHoverBg")) { TargetName = "bg" });
        template.Triggers.Add(hover);

        var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        on.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("BrandBlue")));
        on.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("BrandBlueSoft")) { TargetName = "bg" });
        template.Triggers.Add(on);

        return template;
    }

    /// <summary>两条 3px 轨道：按「已用时 / 预期用时」推进，先回来的先落定。</summary>
    private StackPanel BuildSkeleton()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 2) };
        for (int i = 0; i < 2; i++)
        {
            var line = new Border
            {
                Height = 9,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, i == 0 ? 0 : 9, i == 0 ? 36 : 96, 0)
            };
            line.SetResourceReference(Border.BackgroundProperty, "BorderLight");
            panel.Children.Add(line);
        }

        TextBlock note = PluginUi.Text("", 11, "TextMuted", wrap: false);
        note.Margin = new Thickness(0, 10, 0, 0);
        note.Name = "SkeletonNote";
        panel.Children.Add(note);
        return panel;
    }

    // ───────────────────────────── 生命周期 ─────────────────────────────

    /// <summary>立刻显形（骨架），不等译文。</summary>
    public void Present()
    {
        if (_placed) return;

        try
        {
            Opacity = 0;
            Left = -32000;
            Top = -32000;
            Show();
            UpdateLayout();
            PlaceOnce();
            Opacity = 1;
            _shownAt = DateTime.UtcNow;
        }
        catch (InvalidOperationException)
        {
            _closed = true;
            return;
        }

        _requestStarted = DateTime.UtcNow;

        _ = TranslateAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _closing = true;
        UninstallMouseHook();
        _focusWatch?.Stop();
        _focusWatch = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _languageSubscription?.Dispose();
        _languageSubscription = null;
    }

    private void CloseSafely()
    {
        if (_closing || _closed) return;
        _closing = true;
        try { Close(); }
        catch (InvalidOperationException) { }
    }

    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmMouseWheel = 0x020A;
    private const int WmMouseHWheel = 0x020E;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private void InstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero) return;
        _mouseHookProc = MouseHookCallback;
        using var curProcess = System.Diagnostics.Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hMod = curModule != null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseHookProc, hMod, 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _mouseHookProc = null;
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_pinned && !_closed && !_closing)
        {
            int msg = wParam.ToInt32();
            bool isDismissAction = msg == WmMouseWheel || msg == WmMouseHWheel
                                || msg == WmLButtonDown || msg == WmRButtonDown || msg == WmMButtonDown;
            if (isDismissAction && (DateTime.UtcNow - _shownAt).TotalMilliseconds >= DeactivateGraceMs)
            {
                var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                if (_ownHwnd != IntPtr.Zero && GetWindowRect(_ownHwnd, out WinRect rect))
                {
                    bool inside = info.X >= rect.Left && info.X <= rect.Right
                               && info.Y >= rect.Top && info.Y <= rect.Bottom;
                    if (!inside)
                    {
                        Dispatcher.BeginInvoke(CloseSafely);
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    // ───────────────────────────── 翻译 ─────────────────────────────

    private async Task TranslateAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;

        _request.Text = _sourceText;
        _request.TargetLanguage = Languages.AutoCode;

        _requestStarted = DateTime.UtcNow;
        ShowLoading();

        IReadOnlyList<ProviderTranslation> results;
        try
        {
            results = await TranslationService.RunAsync(_request, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            ShowFailure(ex.Message);
            return;
        }

        if (cts.IsCancellationRequested || _closed) return;

        List<ProviderTranslation> successes = results.Where(r => r.Success && !string.IsNullOrWhiteSpace(r.Text)).ToList();

        // 气泡总是两条都收（底部标签切换）；主通道（哔哩哔哩）优先，失败时自动把另一家推到前面。
        List<ProviderTranslation> preferred = successes
            .Where(r => r.Kind == TranslationProviderKind.Bilibili)
            .Concat(successes.Where(r => r.Kind != TranslationProviderKind.Bilibili))
            .ToList();

        if (preferred.Count == 0)
        {
            ProviderTranslation? failed = results.FirstOrDefault(r => !r.Success);
            ShowFailure(failed?.Error is { Length: > 0 } error ? error : Loc.L(_host, "两家都没返回结果", "No result from any channel"));
            return;
        }

        _successes.Clear();
        _successes.AddRange(preferred);

        ShowResults(results);
    }

    private void ShowLoading()
    {
        _loading.Visibility = Visibility.Visible;
        _bodyScroll.Visibility = Visibility.Collapsed;
        _sourceToggle.Visibility = Visibility.Collapsed;
        _tabs.Children.Clear();
        _actions.Children.Clear();
        _actions.Visibility = Visibility.Collapsed;   // 空面板也占 9px 外边距，必须收起来
        SetStatus("");
        _dirText.Text = DirectionLabel();
        UpdateSkeletonNote();
    }

    private void UpdateSkeletonNote()
    {
        string bili = Loc.L(_host, "哔哩哔哩", "Bilibili");
        string edge = Loc.L(_host, "微软 Edge", "Edge");
        string note = _request.UseMicrosoftEdge
            ? Loc.L(_host, $"{bili} 翻译中 · {edge} 翻译中", $"{bili} translating · {edge} translating")
            : Loc.L(_host, $"{bili} 翻译中…", $"{bili} translating…");

        foreach (object child in _loading.Children)
        {
            if (child is TextBlock block && block.Name == "SkeletonNote") block.Text = note;
        }
    }

    private void ShowResults(IReadOnlyList<ProviderTranslation> results)
    {
        _loading.Visibility = Visibility.Collapsed;

        _dirText.Text = DirectionLabel();
        _bodyScroll.Visibility = Visibility.Visible;
        _bodyScroll.MaxHeight = Math.Max(MinBodyHeight, _bodyBudget);
        _sourceToggle.Visibility = Visibility.Visible;
        _sourceToggle.Text = Loc.L(_host, "▸ 原文", "▸ Source");

        BuildTabs();

        // 部分失败：在底部用一行小字说明，而不是把成功内容整块变红。
        List<ProviderTranslation> failed = results.Where(r => !r.Success).ToList();
        if (failed.Count > 0)
        {
            SetStatus(Loc.L(_host,
                $"{ProviderName(failed[0].Kind)} 未返回（{failed[0].Error}）",
                $"{ProviderName(failed[0].Kind)} failed ({failed[0].Error})"), "WarningInk");
        }
        else
        {
            SetStatus("");
        }

        SelectProvider(0);
        GrowToFit();
    }

    private void ShowFailure(string message)
    {
        _loading.Visibility = Visibility.Collapsed;
        _bodyScroll.Visibility = Visibility.Visible;
        _bodyScroll.MaxHeight = Math.Max(MinBodyHeight, _bodyBudget);
        _body.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        _body.Text = message;
        _dirText.Text = Loc.L(_host, "翻译失败", "Translation failed");
        // 失败时头部那几个图标改为作用于**原文**：复制原文 / 在窗口中打开，而不是点了没反应。
        _copiedText = _sourceText;
        _sourcePanel.Visibility = Visibility.Collapsed;
        _sourceToggle.Visibility = Visibility.Collapsed;
        _tabs.Children.Clear();

        _actions.Children.Clear();
        _actions.Children.Add(PluginUi.TextButton(Loc.L(_host, "重试", "Retry"), true, () => _ = TranslateAsync(), height: 28));
        Button copySource = PluginUi.TextButton(Loc.L(_host, "复制原文", "Copy source"), false,
            () => CopyText(_sourceText, Loc.L(_host, "已复制原文", "Source copied")), height: 28);
        copySource.Margin = new Thickness(6, 0, 0, 0);
        _actions.Children.Add(copySource);
        if (_openInWindow != null)
        {
            Button open = PluginUi.TextButton(Loc.L(_host, "在窗口中打开", "Open in window"), false,
                () => { CloseSafely(); _openInWindow(_sourceText); }, height: 28);
            open.Margin = new Thickness(6, 0, 0, 0);
            _actions.Children.Add(open);
        }

        SetStatus("");
        _actions.Visibility = Visibility.Visible;
        GrowToFit();
    }

    private void BuildTabs()
    {
        _tabs.Children.Clear();
        _tabButtons.Clear();

        if (_successes.Count <= 1)
        {
            if (_successes.Count == 1)
            {
                SetStatus($"{ProviderName(_successes[0].Kind)} · {_successes[0].ElapsedMs} ms");
            }
            return;
        }

        Style? tabStyle = PluginStyles.Style("BubbleProviderTab");
        for (int i = 0; i < _successes.Count; i++)
        {
            int index = i;
            var tab = new RadioButton
            {
                GroupName = "SelectionBubbleProvider",
                Style = tabStyle,
                Content = TabContent(_successes[index]),
                Margin = new Thickness(0, 0, index == _successes.Count - 1 ? 0 : 8, 0)
            };
            if (tabStyle == null)
            {
                tab.Height = 22;
                tab.Padding = new Thickness(7, 0, 7, 0);
                tab.Cursor = Cursors.Hand;
            }
            tab.Checked += (_, _) =>
            {
                if (!_syncingTabs) SelectProvider(index);
            };
            _tabButtons.Add(tab);
            _tabs.Children.Add(tab);
        }
    }

    private FrameworkElement TabContent(ProviderTranslation item)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement icon = PluginUi.BrandIcon(item.Kind, 13);
        icon.Margin = new Thickness(0, 0, 5, 0);
        panel.Children.Add(icon);
        panel.Children.Add(new TextBlock
        {
            Text = ShortName(item.Kind),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        Style? latencyStyle = PluginStyles.Style("BubbleProviderLatency");
        var latency = new TextBlock { Text = $"{item.ElapsedMs} ms", Style = latencyStyle, TextWrapping = TextWrapping.NoWrap };
        if (latencyStyle == null)
        {
            latency.FontSize = 11;
            latency.Margin = new Thickness(6, 0, 0, 0);
            latency.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        }
        panel.Children.Add(latency);
        return panel;
    }

    private void SelectProvider(int index)
    {
        if (index < 0 || index >= _successes.Count) return;

        _active = index;
        _syncingTabs = true;
        try
        {
            for (int i = 0; i < _tabButtons.Count; i++) _tabButtons[i].IsChecked = i == index;
        }
        finally
        {
            _syncingTabs = false;
        }

        ProviderTranslation current = _successes[index];
        _copiedText = current.Text ?? "";
        _body.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        _body.Text = PluginUi.Tighten(current.Text);
        GrowToFit();
    }

    private void ToggleSource()
    {
        _sourceVisible = !_sourceVisible;
        _sourcePanel.Visibility = _sourceVisible ? Visibility.Visible : Visibility.Collapsed;
        _sourceToggle.Text = _sourceVisible ? Loc.L(_host, "▾ 原文", "▾ Source") : Loc.L(_host, "▸ 原文", "▸ Source");
        GrowToFit();
    }

    // ───────────────────────────── 进度条 ─────────────────────────────


    private void CopyBody()
    {
        if (string.IsNullOrWhiteSpace(_copiedText)) return;
        CopyText(_copiedText, Loc.L(_host, "已复制译文", "Translation copied"));
    }

    private void CopyText(string text, string done)
    {
        try
        {
            if (!_host.SetClipboardText(text))
            {
                SetStatus(Loc.L(_host, "复制失败", "Copy failed"), "WarningInk");
                return;
            }

            SetStatus(done);

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_closed) SetStatus("");
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            _host.Log("bubble copy failed: " + ex.Message, LogLevel.Warn);
            SetStatus(Loc.L(_host, "复制失败", "Copy failed"), "WarningInk");
        }
    }

    /// <summary>底部状态行：没有字时直接 Collapsed，不占一行（否则气泡底部会多出 14dp）。</summary>
    private void SetStatus(string text, string brushKey = "TextMuted")
    {
        _status.Text = text;
        _status.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        _status.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ───────────────────────────── 文案 ─────────────────────────────

    private void UpdateStaticTexts()
    {
        if (_successes.Count > 0) _dirText.Text = DirectionLabel();
        if (_pinButton != null)
        {
            _pinButton.ToolTip = _pinned
                ? Loc.L(_host, "已固定：点到别处不关闭", "Pinned: stays open")
                : Loc.L(_host, "固定：点到别处不关闭", "Pin: keep open when unfocused");
        }
        if (_successes.Count > 0)
        {
            _sourceToggle.Text = _sourceVisible ? Loc.L(_host, "▾ 原文", "▾ Source") : Loc.L(_host, "▸ 原文", "▸ Source");
        }
    }

    private string DirectionLabel()
    {
        string origin = Loc.L(_host, Languages.DetectNameZh(_sourceText), Languages.DetectNameEn(_sourceText));
        LanguageOption target = Languages.Find(Languages.ResolveTargetCode(Languages.AutoCode, _sourceText));
        string targetName = Loc.L(_host, target.ZhName, target.EnName);
        return $"{origin} → {targetName}";
    }

    private string ProviderName(TranslationProviderKind kind) => kind switch
    {
        TranslationProviderKind.Bilibili => Loc.L(_host, "哔哩哔哩", "Bilibili"),
        TranslationProviderKind.MicrosoftEdge => Loc.L(_host, "微软 Edge", "Edge"),
        _ => Loc.L(_host, "本地繁简转换", "Local")
    };

    private string ShortName(TranslationProviderKind kind) => kind switch
    {
        TranslationProviderKind.Bilibili => Loc.L(_host, "哔哩哔哩", "Bilibili"),
        TranslationProviderKind.MicrosoftEdge => Loc.L(_host, "微软 Edge", "Edge"),
        _ => Loc.L(_host, "本地", "Local")
    };

    // ───────────────────────────── 定位 ─────────────────────────────

    private double _bodyBudget = MinBodyHeight;

    private void PlaceOnce()
    {
        ComputeWorkArea();

        double workHeight = _workBottom - _workTop;
        double maxHeight = Math.Max(MinWindowHeight, workHeight * MaxHeightRatio);
        MaxHeight = maxHeight;

        double spaceBelow = _workBottom - (_anchorBottom + AnchorGap);
        double spaceAbove = (_anchorTop - AnchorGap) - _workTop;

        _placeCentered = _selectionBounds is not { Width: > 0, Height: > 0 };
        if (_placeCentered)
        {
            _spaceBudget = maxHeight;
        }
        else
        {
            bool belowFitsCard = spaceBelow >= MinAnchorSpace;
            _placeAbove = !belowFitsCard && spaceAbove > spaceBelow;
            _spaceBudget = _placeAbove ? spaceAbove : spaceBelow;
        }

        double budget = Math.Max(MinWindowHeight, Math.Min(_spaceBudget, maxHeight));
        MaxHeight = budget;
        _bodyBudget = Math.Max(MinBodyHeight, budget - ChromeReserve);
        _bodyScroll.MaxHeight = _bodyBudget;

        UpdateLayout();
        _placed = true;
        PlaceWindow(ActualHeight);
    }

    private void GrowToFit()
    {
        if (!_placed || _closed) return;

        UpdateLayout();
        double height = Math.Min(ActualHeight, MaxHeight);

        if (!_userMoved)
        {
            if (_placeCentered)
            {
                Top = _workTop + Math.Max(0, ((_workBottom - _workTop) - height) / 2);
            }
            else
            {
                Top = _placeAbove ? _anchorTop - AnchorGap - height : _anchorBottom + AnchorGap;
                if (Top + height > _workBottom + 0.5) Top = Math.Max(_workTop, _workBottom - height);
                if (Top < _workTop - 0.5) Top = _workTop;
            }
        }
    }

    private void PlaceWindow(double height)
    {
        double width = Math.Max(MinWidth, Width);
        if (_placeCentered || _selectionBounds is not { Width: > 0, Height: > 0 })
        {
            Left = _workLeft + Math.Max(0, ((_workRight - _workLeft) - width) / 2);
            Top = _workTop + Math.Max(0, ((_workBottom - _workTop) - height) / 2);
            return;
        }

        double x = _anchorLeft;
        if (x + width > _workRight) x = _workRight - width;
        if (x < _workLeft) x = _workLeft;

        double y = _placeAbove ? _anchorTop - AnchorGap - height : _anchorBottom + AnchorGap;
        if (y + height > _workBottom + 0.5) y = Math.Max(_workTop, _workBottom - height);
        if (y < _workTop - 0.5) y = _workTop;

        Left = x;
        Top = y;
    }

    private void ComputeWorkArea()
    {
        double dpi = GetDpiScale();
        Rect work = SelectionGrab.GetWorkAreaAtAnchor(AnchorPoint());
        _workLeft = work.Left / dpi;
        _workTop = work.Top / dpi;
        _workRight = work.Right / dpi;
        _workBottom = work.Bottom / dpi;

        if (_selectionBounds is { Width: > 0, Height: > 0 } bounds)
        {
            _anchorLeft = bounds.Left / dpi;
            _anchorTop = bounds.Top / dpi;
            _anchorBottom = bounds.Bottom / dpi;
        }
        else
        {
            _anchorLeft = _workLeft;
            _anchorTop = _workTop;
            _anchorBottom = _workTop;
            _placeCentered = true;
        }
    }

    private Point AnchorPoint()
    {
        if (_selectionBounds is { Width: > 0, Height: > 0 } bounds)
        {
            return new Point(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height / 2));
        }
        return SelectionGrab.GetCursorPosition();
    }

    private double GetDpiScale()
    {
        try
        {
            if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            {
                double scale = target.TransformToDevice.M11;
                if (scale > 0) return scale;
            }
        }
        catch { }

        try
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            if (dpi.DpiScaleX > 0) return dpi.DpiScaleX;
        }
        catch { }

        return 1.0;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}

/// <summary>
/// 取选中文本用的 Win32 小助手：模拟 Ctrl+C、读光标位置与工作区。
/// 宿主没有暴露「读选中文本 / 光标坐标」接口，见 README 的扩展性缺口。
/// </summary>
internal static class SelectionGrab
{
    private const byte VkControl = 0x11;
    private const byte KeyC = 0x43;
    private const uint KeyEventKeyUp = 0x0002;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }

    private const uint MonitorDefaultToNearest = 0x00000002;

    /// <summary>热键里带 Ctrl/Alt/Shift 时，先等用户松手再模拟 Ctrl+C。</summary>
    public static async Task WaitForModifiersReleasedAsync(int timeoutMs = 400)
    {
        int waited = 0;
        while (waited < timeoutMs)
        {
            bool held = (GetAsyncKeyState(0x11) & 0x8000) != 0
                     || (GetAsyncKeyState(0x12) & 0x8000) != 0
                     || (GetAsyncKeyState(0x10) & 0x8000) != 0;
            if (!held) return;
            await Task.Delay(25);
            waited += 25;
        }
    }

    /// <summary>按下并松开 Ctrl+C：把当前程序里的选中文本送进剪贴板。</summary>
    public static void SimulateCopy()
    {
        keybd_event(VkControl, 0, 0, UIntPtr.Zero);
        keybd_event(KeyC, 0, 0, UIntPtr.Zero);
        keybd_event(KeyC, 0, KeyEventKeyUp, UIntPtr.Zero);
        keybd_event(VkControl, 0, KeyEventKeyUp, UIntPtr.Zero);
    }

    public static Point GetCursorPosition() =>
        GetCursorPos(out POINT point) ? new Point(point.X, point.Y) : new Point(0, 0);

    public static Rect GetWorkAreaAtAnchor(Point anchor)
    {
        var point = new POINT { X = (int)anchor.X, Y = (int)anchor.Y };
        IntPtr monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                return new Rect(info.Work.Left, info.Work.Top,
                    info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
            }
        }

        return SystemParameters.WorkArea;
    }

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    /// <summary>把 ToolTip 弹层也提到 topmost，否则会被 topmost 的气泡压住。</summary>
    public static void RaiseToTopmost(PresentationSource? source)
    {
        if (source is HwndSource { Handle: var handle } && handle != IntPtr.Zero)
        {
            SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
        }
    }
}