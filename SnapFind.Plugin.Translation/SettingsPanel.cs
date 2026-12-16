using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 智能翻译 · 设置面板（v1.3.0）：
/// 纯单列 3 页 Fluent 钻取式架构（首页 → 统一「翻译引擎与服务」→ 服务商详情）：
/// 1) 首页一屏收纳，去重合并入口，无多余括号与胶囊徽章；
/// 2) 「翻译引擎与服务」按「独立翻译窗 / 划词气泡」分场景管理，已启用支持原生拖拽排序、全场景扁平「自动/点开再译」切换、固定列宽齿轮与开关；
/// 3) 服务商详情仅展示用户已添加模型（横向流式标签带 × 移除），支持填完地址与 Key 自动拉取 /models，并提供带搜索框的远程模型拾取列表。
/// </summary>
public sealed partial class SettingsPanel : UserControl
{
    private readonly IHostServices _host;
    private readonly TranslationPlugin _plugin;
    private readonly PluginConfig _config;
    private readonly Action _save;

    private enum PageKind { Main, Engines, ProviderDetail }
    private PageKind _page = PageKind.Main;
    private bool _sceneIsWindow = true;
    private string _selectedProviderUid = "";
    private readonly Dictionary<string, bool> _showKeyMap = new(StringComparer.OrdinalIgnoreCase);

    // 页面切换过渡状态
    private double _pendingPageSlideX;

    // 远程模型拾取器状态
    private bool _pickerOpen;
    private bool _pickerLoading;
    private string _pickerSearch = "";
    private string _detailStatusText = "";
    private bool _detailStatusIsError;

    // 拖拽排序状态（基于 MouseCapture 的指针实时拖拽）
    private bool _isDraggingRow;
    private double _dragStartY;
    private int _dragOrigIdx = -1;
    private int _dragTargetIdx = -1;
    private Border? _draggedRow;

    private readonly Grid _rootGrid = new();
    private readonly Border _breadcrumbBar = new();
    private readonly StackPanel _breadcrumbRow = new();
    private readonly StackPanel _bodyStack = new();

    private CancellationTokenSource? _fetchCts;
    private CancellationTokenSource? _testCts;
    private readonly DispatcherTimer _autoFetchDebounce = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private Action? _pendingAutoFetch;

    // 纯矢量图标路径
    private const string GeoBack = "M15 18 L9 12 L15 6";
    private const string GeoChevronRight = "M9 18 L15 12 L9 6";
    private const string GeoGrip = "M9 5 A1.3 1.3 0 1 1 8.99 5 M15 5 A1.3 1.3 0 1 1 14.99 5 M9 12 A1.3 1.3 0 1 1 8.99 12 M15 12 A1.3 1.3 0 1 1 14.99 12 M9 19 A1.3 1.3 0 1 1 8.99 19 M15 19 A1.3 1.3 0 1 1 14.99 19";
    private const string GeoGear = "M12 15 A3 3 0 1 0 12 9 A3 3 0 0 0 12 15 Z M19.4 15 A1.65 1.65 0 0 0 19.73 16.82 L19.79 16.88 A2 2 0 1 1 16.96 19.71 L16.9 19.65 A1.65 1.65 0 0 0 15.08 19.32 A1.65 1.65 0 0 0 14.08 20.83 V21 A2 2 0 1 1 10.08 21 V20.91 A1.65 1.65 0 0 0 9.08 19.4 A1.65 1.65 0 0 0 7.26 19.73 L7.2 19.79 A2 2 0 1 1 4.37 16.96 L4.43 16.9 A1.65 1.65 0 0 0 4.76 15.08 A1.65 1.65 0 0 0 3.25 14.08 H3 A2 2 0 1 1 3 10.08 H3.09 A1.65 1.65 0 0 0 4.6 9.08 A1.65 1.65 0 0 0 4.27 7.26 L4.21 7.2 A2 2 0 1 1 7.04 4.37 L7.1 4.43 A1.65 1.65 0 0 0 8.92 4.76 H9 A1.65 1.65 0 0 0 10 3.25 V3 A2 2 0 1 1 14 3 V3.09 A1.65 1.65 0 0 0 15 4.6 A1.65 1.65 0 0 0 16.82 4.27 L16.88 4.21 A2 2 0 1 1 19.71 7.04 L19.65 7.1 A1.65 1.65 0 0 0 19.32 8.92 V9 A1.65 1.65 0 0 0 20.83 10 H21 A2 2 0 1 1 21 14 H20.91 A1.65 1.65 0 0 0 19.4 15 Z";
    private const string GeoBolt = "M13 2 L3 14 H12 L11 22 L21 10 H12 L13 2 Z";
    private const string GeoClick = "M9 11 L12 14 L22 4 M21 12 V19 A2 2 0 0 1 19 21 H5 A2 2 0 0 1 3 19 V5 A2 2 0 0 1 5 3 H16";
    private const string GeoEyeOn = "M2 12 C4.5 7.5 8 5.5 12 5.5 C16 5.5 19.5 7.5 22 12 C19.5 16.5 16 18.5 12 18.5 C8 18.5 4.5 16.5 2 12 Z M12 15 A3 3 0 1 0 12 9 A3 3 0 0 0 12 15 Z";
    private const string GeoEyeOff = "M9.88 9.88 A3 3 0 1 0 14.12 14.12 M10.73 5.08 A10.43 10.43 0 0 1 12 5 C19 5 22 12 22 12 A13.16 13.16 0 0 1 20.33 14.68 M6.61 6.61 A13.53 13.53 0 0 0 2 12 C2 12 5 19 12 19 A9.74 9.74 0 0 0 17.39 17.39 M2 2 L22 22";

    public SettingsPanel(IHostServices host, TranslationPlugin plugin, PluginConfig config, Action save)
    {
        _host = host;
        _plugin = plugin;
        _config = config;
        _save = save;
        _config.EnsureNormalized(_host);

        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, sans-serif");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _autoFetchDebounce.Tick += (_, _) =>
        {
            _autoFetchDebounce.Stop();
            _pendingAutoFetch?.Invoke();
        };

        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _breadcrumbRow.Orientation = Orientation.Horizontal;
        _breadcrumbRow.VerticalAlignment = VerticalAlignment.Center;
        _breadcrumbBar.Padding = new Thickness(0, 0, 0, 10);
        _breadcrumbBar.Margin = new Thickness(0, 0, 0, 6);
        _breadcrumbBar.BorderThickness = new Thickness(0, 0, 0, 1);
        _breadcrumbBar.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        _breadcrumbBar.Child = _breadcrumbRow;
        Grid.SetRow(_breadcrumbBar, 0);
        _rootGrid.Children.Add(_breadcrumbBar);

        Grid.SetRow(_bodyStack, 1);
        _rootGrid.Children.Add(_bodyStack);

        Content = _rootGrid;
        Unloaded += (_, _) =>
        {
            _autoFetchDebounce.Stop();
            _fetchCts?.Cancel();
            _testCts?.Cancel();
        };

        RenderCurrentPage();
    }

    private void SaveAndSync()
    {
        _config.SyncLegacyFlags();
        _save();
    }

    private void Navigate(PageKind target)
    {
        _autoFetchDebounce.Stop();
        if (target != _page)
        {
            _pendingPageSlideX = target > _page ? 14 : -14;
        }
        _page = target;
        RenderCurrentPage();
    }

    private void RenderCurrentPage()
    {
        _config.EnsureNormalized(_host);
        bool wasBreadcrumbCollapsed = _breadcrumbBar.Visibility != Visibility.Visible;
        _breadcrumbRow.Children.Clear();
        _bodyStack.Children.Clear();

        if (_page == PageKind.Main)
        {
            _breadcrumbBar.Visibility = Visibility.Collapsed;
            BuildMainPage();
        }
        else if (_page == PageKind.Engines)
        {
            _breadcrumbBar.Visibility = Visibility.Visible;
            BuildBreadcrumb(
                (Loc.L(_host, "设置", "Settings"), () => Navigate(PageKind.Main)),
                (Loc.L(_host, "翻译引擎与服务", "Engines & Services"), null));
            BuildEnginesPage();
        }
        else
        {
            _breadcrumbBar.Visibility = Visibility.Visible;
            AiProviderAccount? acc = _config.AiProvidersList.FirstOrDefault(p => string.Equals(p.Uid, _selectedProviderUid, StringComparison.OrdinalIgnoreCase));
            string name = acc == null ? Loc.L(_host, "服务商配置", "Provider") : (string.IsNullOrWhiteSpace(acc.DisplayName) ? Loc.L(_host, "自定义服务", "Custom") : acc.DisplayName);
            BuildBreadcrumb(
                (Loc.L(_host, "翻译引擎与服务", "Engines & Services"), () => { _pickerOpen = false; Navigate(PageKind.Engines); }),
                (name, null));
            BuildProviderDetailPage(acc);
        }

        if (_pendingPageSlideX != 0)
        {
            double offsetX = _pendingPageSlideX;
            _pendingPageSlideX = 0;
            PlaySlideFade(_bodyStack, offsetX, 0, 140);
            if (wasBreadcrumbCollapsed && _breadcrumbBar.Visibility == Visibility.Visible)
                PlaySlideFade(_breadcrumbBar, 0, 0, 140);
        }
    }

    private static void PlaySlideFade(UIElement element, double fromX, double fromY, int durationMs)
    {
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(durationMs);

        // 从 0.88 起步而非 0，避免首帧白屏闪烁，保持顺滑推进感
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 0.88;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0.88, 1, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease });

        if (fromX != 0 || fromY != 0)
        {
            var tt = element.RenderTransform as TranslateTransform;
            if (tt == null || tt.IsFrozen)
            {
                tt = new TranslateTransform();
                element.RenderTransform = tt;
            }
            if (fromX != 0)
            {
                double clampedX = Math.Clamp(fromX, -10, 10);
                tt.BeginAnimation(TranslateTransform.XProperty, null);
                tt.X = clampedX;
                tt.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(clampedX, 0, dur) { EasingFunction = ease });
            }
            if (fromY != 0)
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = fromY;
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
            }
        }
    }

    private void BuildBreadcrumb((string label, Action? onClick) parent, (string label, Action? onClick) current)
    {
        var backBtn = CreateIconButton(GeoBack, Loc.L(_host, "返回", "Back"), () => parent.onClick?.Invoke());
        backBtn.Margin = new Thickness(0, 0, 4, 0);
        _breadcrumbRow.Children.Add(backBtn);

        var parentBtn = new Button
        {
            Content = parent.label,
            FontSize = 13.5,
            FontWeight = FontWeights.Medium,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 2, 4, 2),
            Cursor = Cursors.Hand,
            Focusable = false,
            Template = ParseGhostButtonTemplate()
        };
        parentBtn.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        parentBtn.Click += (_, _) => parent.onClick?.Invoke();
        _breadcrumbRow.Children.Add(parentBtn);

        var sep = new TextBlock { Text = "/", FontSize = 13, Margin = new Thickness(4, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        sep.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        _breadcrumbRow.Children.Add(sep);

        var curTxt = new TextBlock { Text = current.label, FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        curTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        _breadcrumbRow.Children.Add(curTxt);
    }

    // ───────────────────────────── PAGE 1: 设置首页（精简去重） ─────────────────────────────

    private void BuildMainPage()
    {
        IReadOnlyList<TranslationEngineItem> winEngines = _config.GetWindowEngines();
        IReadOnlyList<TranslationEngineItem> bubbleEngines = _config.GetBubbleEngines();
        TranslationEngineItem? primary = winEngines.FirstOrDefault() ?? bubbleEngines.FirstOrDefault();
        string primaryName = primary == null
            ? Loc.L(_host, "未启用", "None")
            : _config.ResolveEngineDisplay(primary, _host).DisplayName;

        _bodyStack.Children.Add(SectionHeader(Loc.L(_host, "翻译引擎", "Translation Engines"), topMargin: 0));

        var engineCard = CreateCardGroup();
        var engineRows = new StackPanel();

        // 1) 唯一统一入口：翻译引擎与服务（无多余胶囊徽章）
        string summaryDesc = Loc.L(_host,
            $"主译文：{primaryName} · 独立窗口 {winEngines.Count} 个 · 划词气泡 {bubbleEngines.Count} 个",
            $"Primary: {primaryName} · Window {winEngines.Count} · Bubble {bubbleEngines.Count}");
        engineRows.Children.Add(CreateNavRow(
            Loc.L(_host, "翻译引擎与服务", "Engines & Services"),
            summaryDesc,
            Loc.L(_host, "管理", "Manage"),
            () => Navigate(PageKind.Engines),
            hasBottomBorder: true));

        // 2) 启用自定义 AI 翻译总开关
        var aiToggle = CreateFluentSwitch(_config.UseCustomAi, isChecked =>
        {
            _config.UseCustomAi = isChecked;
            SaveAndSync();
            RenderCurrentPage();
        });
        engineRows.Children.Add(CreateSettingRow(
            Loc.L(_host, "启用自定义 AI 翻译", "Enable Custom AI Translation"),
            Loc.L(_host, "关闭后保留所有服务商配置与 Key，仅使用内置引擎", "Keeps all provider configs & keys when disabled"),
            aiToggle,
            hasBottomBorder: false));

        engineCard.Child = engineRows;
        _bodyStack.Children.Add(engineCard);

        // 划词设置
        _bodyStack.Children.Add(SectionHeader(Loc.L(_host, "划词", "Selection"), topMargin: 16));
        var selCard = CreateCardGroup();
        var selRows = new StackPanel();
        selRows.Children.Add(CreateSettingRow(
            Loc.L(_host, "气泡显示原文", "Show source in bubble"),
            Loc.L(_host, "默认收起，点「显示原文」展开对照", "Collapsed by default; click to expand"),
            CreateFluentSwitch(_config.BubbleShowSource, v => { _config.BubbleShowSource = v; SaveAndSync(); }),
            hasBottomBorder: true));
        selRows.Children.Add(CreateSettingRow(
            Loc.L(_host, "读不到选区时使用剪贴板兼容模式", "Clipboard fallback when selection fails"),
            Loc.L(_host, "会短暂读写一次系统剪贴板（Win+V 历史里会留痕）", "Briefly uses system clipboard"),
            CreateFluentSwitch(_config.ClipboardFallback, v => { _config.ClipboardFallback = v; SaveAndSync(); }),
            hasBottomBorder: false));
        selCard.Child = selRows;
        _bodyStack.Children.Add(selCard);

        // 快捷键设置
        _bodyStack.Children.Add(SectionHeader(Loc.L(_host, "快捷键", "Hotkeys"), topMargin: 16));
        var hkCard = CreateCardGroup();
        var hkRows = new StackPanel();
        hkRows.Children.Add(CreateSettingRow(
            Loc.L(_host, "打开翻译窗口", "Open translator window"),
            Loc.L(_host, "点击输入框直接按组合键 · Backspace 清除", "Click and press shortcut · Backspace to clear"),
            CreateHotkeyBox("open-translator"),
            hasBottomBorder: true));
        hkRows.Children.Add(CreateSettingRow(
            Loc.L(_host, "划词翻译（默认未绑定）", "Translate selection"),
            Loc.L(_host, "点击输入框直接按组合键 · Backspace 清除", "Click and press shortcut · Backspace to clear"),
            CreateHotkeyBox("translate-selection"),
            hasBottomBorder: false));
        hkCard.Child = hkRows;
        _bodyStack.Children.Add(hkCard);
    }

    // ───────────────────────────── PAGE 2: 统一「翻译引擎与服务」 ─────────────────────────────

}
