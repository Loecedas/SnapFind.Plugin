using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 独立翻译窗口（热键呼出）。
///
/// **纯代码构建，没有 XAML**。宿主的 <c>PluginLoadContext</c> 用 <c>LoadFromStream</c> 把插件装进
/// 可回收的 ALC，而 WPF 的 <c>Application.LoadComponent</c> 会走默认 ALC 的 <c>Assembly.Load(全名)</c>：
/// 插件程序集不在默认上下文里 → <c>FileNotFoundException</c> → 窗口打不开，看起来就是「热键没反应」。
/// v1.6.4 的 TranslationDialog.xaml 就是死在这里（宿主的 snapfind.log 里有完整堆栈）。
///
/// 交互（与草图 v2 一致）：
///   标题行  文A 图标 + 标题 + 字数 + 「英语 → 中文」+ 置顶 / 关闭
///   语言行  来源下拉（自动时直接写「自动检测 · 英语」）⇄ 目标下拉 + 解析结果小注 + 朗读原文
///   流向条  每个启用引擎一段 3px 轨道，按「已用时 / 预期用时」推进，先回来的先落定
///   输入区  最多 3 行，超出内部滚动；Enter 翻译、Shift+Enter 换行、Esc 关闭、Ctrl+Enter 复制并关
///   结果区  当前引擎展开（品牌浅蓝底 + 正文 + 朗读/复制），其余引擎压成一行，点一下切换
///   底栏    状态（几条成功 / 用时）+ 快捷键提示 + 重新翻译 / 复制并关闭
/// </summary>
public sealed class TranslationDialog : Window
{
    private readonly IHostServices _host;
    private readonly TranslationRequest _request;

    private readonly TextBox _input = new();
    private readonly TextBlock _placeholder;
    private readonly ComboBox _sourceCombo = new();
    private readonly ComboBox _targetCombo = new();
    private readonly TextBlock _countText;
    private readonly Grid _rows = new();
    private readonly TextBlock _status;
    private readonly Button _translateButton;
    private readonly Button _copyButton;


    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(700) };

    private IReadOnlyList<TranslationProviderKind> _planned = Array.Empty<TranslationProviderKind>();
    private IReadOnlyList<ProviderTranslation> _results = Array.Empty<ProviderTranslation>();
    private TranslationProviderKind? _active;
    private bool _userPickedActive;

    private readonly Dictionary<TranslationProviderKind, EngineCardParts> _cardParts = new();
    private readonly Dictionary<TranslationProviderKind, int> _rowIndexByKind = new();

    /// <summary>一张引擎卡里需要跟着 active 状态切换的零件（切换时不重建卡片）。</summary>
    private sealed class EngineCardParts
    {
        public Border Card = null!;
        public ScrollViewer? Body;
        public FrameworkElement? CopyAction;
        public FrameworkElement? ArrowAction;
        public bool Success;
    }
    private CancellationTokenSource? _cts;
    private int _seq;
    private string _lastTranslated = "";
    private bool _loaded;
    private bool _syncingCombos;

    public TranslationDialog(IHostServices host, TranslationRequest request)
    {
        _host = host;
        _request = request;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = false;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, sans-serif");
        FontSize = 12.5;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        double workHeight = SystemParameters.WorkArea.Height;
        MaxHeight = Math.Max(420, workHeight * 0.9);
        Width = 560;
        MinWidth = 460;

        _countText = PluginUi.Text("0 字", 11, "TextSecondary", wrap: false);
        _status = PluginUi.Text("", 11.5, "TextMuted", wrap: false);
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.Margin = new Thickness(0, 0, 10, 0);

        // 结果区：固定高度由 RenderRows() 按“有没有展开的正文”决定；
        // 它自己不滚（不嵌 ScrollViewer），滚动只发生在当前引擎的正文里。
        // 结果区：**高度随内容自动增长**，到上限才出现内部滚动（滚动条在引擎正文里）。
        // 上限给得宽一些，内容长时也能看到 8–10 行，而不是只露出一截。
        _rows.Margin = new Thickness(16, 8, 16, 0);
        _rows.MaxHeight = Math.Max(280, Math.Min(520, workHeight * 0.48));

        _placeholder = PluginUi.Text(Loc.L(host,
            "输入或粘贴文字，Enter 翻译 · Shift+Enter 换行",
            "Type or paste text — Enter to translate, Shift+Enter for a new line"),
            12.5, "TextMuted", wrap: false);
        _placeholder.IsHitTestVisible = false;
        _placeholder.Margin = new Thickness(13, 10, 13, 0);
        _placeholder.VerticalAlignment = VerticalAlignment.Top;
        _placeholder.Visibility = Visibility.Collapsed;

        _translateButton = PluginUi.TextButton(Loc.L(host, "重新翻译", "Translate again"), false, () => _ = TranslateAsync());
        _copyButton = PluginUi.TextButton(Loc.L(host, "复制并关闭", "Copy & close"), true, CopyAndClose);

        Content = BuildRoot();
        PopulateLanguages();

        _input.Text = _request.Text ?? string.Empty;
        UpdatePlaceholder();
        UpdateCounters();

        PreviewKeyDown += OnPreviewKeyDown;
        _debounce.Tick += OnDebounceTick;
        Loaded += OnLoaded;
        Closed += OnClosed;

        _ = TranslationService.WarmupAsync();
    }

    // ───────────────────────────── 布局 ─────────────────────────────

    private FrameworkElement BuildRoot()
    {
        var root = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1)
        };
        root.SetResourceReference(Border.BackgroundProperty, "CardBg");
        root.SetResourceReference(Border.BorderBrushProperty, "DialogBorder");

        var stack = new StackPanel();
        stack.Children.Add(BuildHeader());
        stack.Children.Add(BuildLanguageRow());
        stack.Children.Add(BuildInput());
        stack.Children.Add(_rows);
        stack.Children.Add(BuildFooter());

        // 流向条默认隐藏（本地繁简这类不联网的请求用不上）

        root.Child = stack;
        return root;
    }

    private FrameworkElement BuildHeader()
    {
        var grid = new Grid { Margin = new Thickness(16, 10, 10, 6), Height = 40, Background = Brushes.Transparent };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = PluginUi.Glyph("GeoLanguages", 14, "TextSecondary");
        icon.Margin = new Thickness(0, 0, 7, 0);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        TextBlock title = PluginUi.Text(Loc.L(_host, "翻译", "Translate"), 12.5, "TextMain", FontWeights.SemiBold, wrap: false);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var chips = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
        Border countPill = PluginUi.Pill();
        countPill.Child = _countText;
        chips.Children.Add(countPill);
        Grid.SetColumn(chips, 2);
        grid.Children.Add(chips);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var pin = PluginUi.IconButton("GeoPin", Loc.L(_host, "置顶（保持在其他窗口之上）", "Always on top"), TogglePin);
        _pinButton = pin;
        UpdatePinVisual();
        actions.Children.Add(pin);
        actions.Children.Add(PluginUi.IconButton("GeoClose", Loc.L(_host, "关闭（Esc）", "Close (Esc)"), Close, danger: true));
        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);

        grid.Cursor = Cursors.SizeAll;
        grid.MouseLeftButtonDown += (_, e) =>
        {
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) != null) return;
            try { DragMove(); } catch (InvalidOperationException) { }
        };

        return grid;
    }

    private FrameworkElement BuildLanguageRow()
    {
        var row = new Grid { Margin = new Thickness(16, 0, 16, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        PluginStyles.ApplyComboBox(_sourceCombo);
        PluginStyles.ApplyComboBox(_targetCombo);
        _sourceCombo.Height = 30;
        _targetCombo.Height = 30;
        _sourceCombo.SelectionChanged += OnSourceChanged;
        _targetCombo.SelectionChanged += OnTargetChanged;
        Grid.SetColumn(_sourceCombo, 0);
        row.Children.Add(_sourceCombo);

        var swap = PluginUi.IconButton("GeoSwap", Loc.L(_host, "互换语言", "Swap languages"), SwapLanguages);
        swap.Margin = new Thickness(6, 0, 6, 0);
        Grid.SetColumn(swap, 1);
        row.Children.Add(swap);

        Grid.SetColumn(_targetCombo, 2);
        row.Children.Add(_targetCombo);

        return row;
    }

    private FrameworkElement BuildInput()
    {
        var grid = new Grid { Margin = new Thickness(16, 0, 16, 0) };

        _input.AcceptsReturn = true;
        _input.TextWrapping = TextWrapping.Wrap;
        _input.FontSize = 14;
        _input.Padding = new Thickness(11, 9, 11, 9);
        _input.MinHeight = 96;
        _input.MaxHeight = 160;
        _input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _input.VerticalContentAlignment = VerticalAlignment.Top;
        _input.BorderThickness = new Thickness(1);
        _input.SetResourceReference(Control.BackgroundProperty, "ThemeInputBg");
        _input.SetResourceReference(Control.ForegroundProperty, "ThemeInputFg");
        _input.SetResourceReference(Control.BorderBrushProperty, "ThemeInputBorder");
        _input.SetResourceReference(TextBox.CaretBrushProperty, "ThemeInputFg");
        _input.Template = InputTemplate();
        _input.TextChanged += OnInputChanged;
        _input.GotKeyboardFocus += (_, _) => UpdatePlaceholder();
        _input.LostKeyboardFocus += (_, _) => UpdatePlaceholder();

        grid.Children.Add(_input);
        grid.Children.Add(_placeholder);
        return grid;
    }

    private static ControlTemplate InputTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "frame";
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        // 注意：**不要**再把 Padding 套在 Border 上——TextBox 内部（TextBoxView）已经
        // 按 Padding 缩进一遍，模板里再套一次就是双重内边距（文字离左边框 24px）。

        var host = new FrameworkElementFactory(typeof(ScrollViewer));
        host.Name = "PART_ContentHost";
        host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        host.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        border.AppendChild(host);

        var template = new ControlTemplate(typeof(TextBox)) { VisualTree = border };

        var focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("BrandBlue")) { TargetName = "frame" });
        template.Triggers.Add(focus);

        return template;
    }

    private FrameworkElement BuildFooter()
    {
        var grid = new Grid { Margin = new Thickness(16, 10, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_status, 0);
        grid.Children.Add(_status);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _translateButton.Margin = new Thickness(10, 0, 0, 0);
        right.Children.Add(_translateButton);
        _copyButton.Margin = new Thickness(6, 0, 0, 0);
        right.Children.Add(_copyButton);

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }


    // ───────────────────────────── 语言 ─────────────────────────────

    private void PopulateLanguages()
    {
        _syncingCombos = true;
        try
        {
            string? source = SelectedCode(_sourceCombo);
            string? target = SelectedCode(_targetCombo);

            _sourceCombo.Items.Clear();
            _targetCombo.Items.Clear();

            foreach (LanguageOption option in Languages.All)
            {
                _sourceCombo.Items.Add(new ComboBoxItem
                {
                    Tag = option.Code,
                    Content = SourceLabel(option)
                });

                _targetCombo.Items.Add(new ComboBoxItem
                {
                    Tag = option.Code,
                    Content = TargetLabel(option)
                });
            }

            _sourceCombo.SelectedIndex = IndexOf(_sourceCombo, source ?? Languages.AutoCode);
            _targetCombo.SelectedIndex = IndexOf(_targetCombo, target ?? Languages.AutoCode);
        }
        finally
        {
            _syncingCombos = false;
        }

        UpdateDirection();
    }

    private string SourceLabel(LanguageOption option)
    {
        if (!string.Equals(option.Code, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
        {
            return Loc.L(_host, option.ZhName, option.EnName);
        }

        string text = _input.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return Loc.L(_host, "自动检测", "Auto-detect");
        string detected = Loc.L(_host, Languages.DetectNameZh(text), Languages.DetectNameEn(text));
        return Loc.L(_host, "自动检测 · ", "Auto · ") + detected;
    }

    private string TargetLabel(LanguageOption option)
    {
        if (!string.Equals(option.Code, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
        {
            return Loc.L(_host, option.ZhName, option.EnName);
        }

        return Loc.L(_host, "自动（中→英 / 其他→中）", "Auto (zh→en / others→zh)");
    }

    private static int IndexOf(ComboBox combo, string code)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Tag as string == code) return i;
        }
        return 0;
    }

    private static string? SelectedCode(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem { Tag: string code } ? code : null;

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos) return;
        _request.SourceLanguage = SelectedCode(_sourceCombo) ?? Languages.AutoCode;
        UpdateDirection();
        ScheduleAutoTranslate();
    }

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos) return;
        _request.TargetLanguage = SelectedCode(_targetCombo) ?? Languages.AutoCode;
        UpdateDirection();
        if (_loaded && !string.IsNullOrWhiteSpace(_input.Text)) _ = TranslateAsync();
    }

    private void SwapLanguages()
    {
        string source = SelectedCode(_sourceCombo) ?? Languages.AutoCode;
        string target = SelectedCode(_targetCombo) ?? Languages.AutoCode;
        string text = _input.Text ?? string.Empty;

        string newSource;
        string newTarget;

        if (string.Equals(source, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
        {
            newSource = string.Equals(target, Languages.AutoCode, StringComparison.OrdinalIgnoreCase)
                ? Languages.OriginCodeFor(text)
                : target;
            newTarget = Languages.AutoCode;
        }
        else
        {
            newSource = string.Equals(target, Languages.AutoCode, StringComparison.OrdinalIgnoreCase)
                ? Languages.AutoCode
                : target;
            newTarget = source;
        }

        _syncingCombos = true;
        try
        {
            _sourceCombo.SelectedIndex = IndexOf(_sourceCombo, newSource);
            _targetCombo.SelectedIndex = IndexOf(_targetCombo, newTarget);
        }
        finally
        {
            _syncingCombos = false;
        }

        _request.SourceLanguage = newSource;
        _request.TargetLanguage = newTarget;
        UpdateDirection();
        if (_loaded && !string.IsNullOrWhiteSpace(text)) _ = TranslateAsync();
    }

    /// <summary>标题右侧的方向胶囊 + 目标下拉旁「实际会译成什么」的小注。</summary>
    /// <summary>
    /// 刷新语言行。两处约定：
    /// 1）来源下拉在自动档直接写「自动检测 · 英语」，不再让用户看到「自动检测 → 自动检测」；
    /// 2）**目标语言只在一处表达**——目标下拉自己写成「自动 → 简体中文」。
    /// </summary>
    private void UpdateDirection()
    {
        string text = _input.Text ?? "";
        string target = SelectedCode(_targetCombo) ?? Languages.AutoCode;
        string resolvedTarget = Languages.ResolveTargetCode(target, text);
        string targetName = LocalName(resolvedTarget);

        // 目标下拉里的「自动」项实时带上解析结果。
        if (_targetCombo.Items.Count > 0 && _targetCombo.Items[0] is ComboBoxItem autoItem)
        {
            autoItem.Content = string.Equals(target, Languages.AutoCode, StringComparison.OrdinalIgnoreCase)
                ? Loc.L(_host, $"自动 · {targetName}", $"Auto · {targetName}")
                : Loc.L(_host, "自动", "Auto");
        }
    }

    private string LocalName(string code)
    {
        LanguageOption option = Languages.Find(code);
        return Loc.L(_host, option.ZhName, option.EnName);
    }

    // ───────────────────────────── 输入事件 ─────────────────────────────

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        Activate();
        _input.Focus();
        Keyboard.Focus(_input);
        UpdatePlaceholder();
        if (!string.IsNullOrWhiteSpace(_input.Text)) _ = TranslateAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _debounce.Stop();
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    public void Prefill(string text)
    {
        _request.Text = text ?? string.Empty;
        _input.Text = _request.Text;
        if (_loaded && !string.IsNullOrWhiteSpace(_input.Text)) _ = TranslateAsync();
    }

    private void UpdatePlaceholder()
    {
        _placeholder.Visibility = string.IsNullOrEmpty(_input.Text) && !_input.IsKeyboardFocusWithin
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateCounters()
    {
        int length = (_input.Text ?? string.Empty).Trim().Length;
        _countText.Text = Loc.L(_host, $"{length} 字", $"{length} chars");
        UpdateDirection();
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        UpdateCounters();
        PopulateAutoLabel();
        ScheduleAutoTranslate();
    }

    /// <summary>「自动检测」那一项要跟着原文实时变成「自动检测 · 英语」。</summary>
    private void PopulateAutoLabel()
    {
        if (_sourceCombo.Items.Count == 0) return;
        if (_sourceCombo.Items[0] is ComboBoxItem first)
        {
            first.Content = SourceLabel(Languages.All[0]);
        }
    }

    private void ScheduleAutoTranslate()
    {
        _debounce.Stop();
        if (!_loaded) return;
        string text = (_input.Text ?? "").Trim();
        if (text.Length == 0) return;
        if (string.Equals(text, _lastTranslated, StringComparison.Ordinal)) return;
        _debounce.Start();
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounce.Stop();
        string text = (_input.Text ?? "").Trim();
        if (text.Length == 0 || string.Equals(text, _lastTranslated, StringComparison.Ordinal)) return;
        _ = TranslateAsync();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            CopyAndClose();
            return;
        }

        // Enter = 翻译；Shift+Enter 交给 TextBox 自己换行（绝不像旧版那样关窗）。
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _ = TranslateAsync();
        }
    }

    // ───────────────────────────── 翻译 ─────────────────────────────

    private async Task TranslateAsync()
    {
        string text = _input.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            _results = Array.Empty<ProviderTranslation>();
            RenderRows();
            SetStatus(Loc.L(_host, "输入为空", "Nothing to translate"));
            return;
        }

        _request.Text = text;
        _request.SourceLanguage = SelectedCode(_sourceCombo) ?? Languages.AutoCode;
        _request.TargetLanguage = SelectedCode(_targetCombo) ?? Languages.AutoCode;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        int seq = ++_seq;

        _lastTranslated = text.Trim();
        _results = Array.Empty<ProviderTranslation>();
        _active = null;
        _userPickedActive = false;   // 每次新翻译都回到「默认展开主通道」
        // 本次要跑哪些通道：用于行顺序与「翻译中…（1/2）」计数（原来写在已删的 StartFlow 里）
        _planned = TranslationService.PlannedProviders(_request);
        _translateButton.IsEnabled = false;
        SetStatus(Loc.L(_host, "翻译中…", "Translating…"));
        RenderRows();

        List<ProviderTranslation> partial = new();
        try
        {
            IReadOnlyList<ProviderTranslation> results = await TranslationService.RunAsync(_request, ct, result =>
            {
                if (seq != _seq) return;
                partial.Add(result);
                _results = partial.ToArray();
                RenderRows();
                SetStatus(Loc.L(_host,
                    $"翻译中…（{partial.Count}/{_planned.Count}）",
                    $"Translating… ({partial.Count}/{_planned.Count})"));
            });

            if (seq != _seq || ct.IsCancellationRequested) return;

            _results = results;
            RenderRows();
            ReportStatus();
        }
        catch (OperationCanceledException)
        {
            // 被新的请求取代，保持安静。
        }
        catch (Exception ex)
        {
            if (seq == _seq)
            {
                _results = Array.Empty<ProviderTranslation>();
                RenderRows();
                SetStatus(Loc.L(_host, "翻译失败：", "Failed: ") + ex.Message);
                _host.Log("translate failed: " + ex.Message, LogLevel.Warn);
            }
        }
        finally
        {
            if (seq == _seq)
            {
                _translateButton.IsEnabled = true;
            }
        }
    }

    private void ReportStatus()
    {
        int ok = _results.Count(r => r.Success);
        int failed = _results.Count - ok;
        int ms = _results.Count == 0 ? 0 : _results.Max(r => r.ElapsedMs);

        if (_results.Count == 0)
        {
            SetStatus(Loc.L(_host, "没有启用任何通道", "No channel enabled"));
            return;
        }

        SetStatus(failed == 0
            ? Loc.L(_host, $"{ok} 条成功 · {ms} ms", $"{ok} ok · {ms} ms")
            : Loc.L(_host, $"{ok} 条成功 · {failed} 条失败 · {ms} ms", $"{ok} ok · {failed} failed · {ms} ms"));
    }

    private void SetStatus(string text) => _status.Text = text;

    // ───────────────────────────── 流向条 ─────────────────────────────

    /// </summary>
    private void RenderRows()
    {
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        _cardParts.Clear();
        _rowIndexByKind.Clear();

        if (_planned.Count == 0 && _results.Count == 0)
        {
            _rows.Height = double.NaN;   // 空态：不占固定高度，窗口才能收起来
            _rows.Children.Add(EmptyState());
            return;
        }

        // 先定「当前展开哪一条」：只要用户没亲手点过，就始终让主通道（哔哩哔哩）占展开位，
        // 不能因为 Edge 先回来就把版面让给备通道。
        if (!_userPickedActive)
        {
            _active = _results.FirstOrDefault(r => r.Success && r.Kind == TranslationProviderKind.Bilibili)?.Kind
                      ?? _results.FirstOrDefault(r => r.Success)?.Kind;
        }

        IReadOnlyList<TranslationProviderKind> order = _planned.Count > 0
            ? _planned
            : _results.Select(r => r.Kind).ToArray();

        List<(TranslationProviderKind Kind, ProviderTranslation? Result)> items = new();
        foreach (TranslationProviderKind kind in order)
        {
            items.Add((kind, _results.FirstOrDefault(r => r.Kind == kind)));
        }

        // 本地繁简这类没有 planned 的通道也要显示
        foreach (ProviderTranslation extra in _results.Where(r => !order.Contains(r.Kind)))
        {
            items.Add((extra.Kind, extra));
        }

        // 高度由内容决定（MaxHeight 在构造时设好），不再区分长短：
        // 内容多高就长多高，到上限才在引擎正文里出现滚动条。
        _rows.Height = double.NaN;

        for (int i = 0; i < items.Count; i++)
        {
            TranslationProviderKind kind = items[i].Kind;
            _rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _rowIndexByKind[kind] = i;

            FrameworkElement card = items[i].Result == null
                ? PendingRow(kind)
                : EngineCard(items[i].Result!, _active == kind);

            card.Margin = new Thickness(0, 0, 0, 6);
            Grid.SetRow(card, i);
            _rows.Children.Add(card);
        }

        // 行高、底色、正文可见性统一由这里落定；切换时只动状态，不重建
        ApplyActiveVisuals(animate: false);
    }

    /// <summary>
    /// 切换展开的引擎：只改 active 状态、行高和可见性，**不清空重建**卡片。
    /// 正文 120ms 淡入 + 2px 归位；卡片底色 / 描边 160ms 过渡。
    /// </summary>
    private void SwitchActive(TranslationProviderKind kind)
    {
        if (_active == kind) return;
        _userPickedActive = true;
        _active = kind;
        ApplyActiveVisuals(animate: true);
    }

    private void ApplyActiveVisuals(bool animate)
    {
        foreach (KeyValuePair<TranslationProviderKind, EngineCardParts> pair in _cardParts)
        {
            TranslationProviderKind kind = pair.Key;
            EngineCardParts parts = pair.Value;
            bool active = _active == kind && parts.Success;

            if (_rowIndexByKind.TryGetValue(kind, out int row) && row < _rows.RowDefinitions.Count)
            {
                _rows.RowDefinitions[row].Height = active
                    ? new GridLength(1, GridUnitType.Star)
                    : GridLength.Auto;
            }

            if (parts.Body != null)
            {
                if (active)
                {
                    parts.Body.Visibility = Visibility.Visible;
                    if (animate) FadeIn(parts.Body);
                }
                else
                {
                    parts.Body.Visibility = Visibility.Collapsed;
                }
            }

            if (parts.CopyAction != null)
            {
                parts.CopyAction.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            }
            if (parts.ArrowAction != null)
            {
                parts.ArrowAction.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
            }

            if (animate)
            {
                AnimateBrush(parts.Card, Border.BackgroundProperty,
                    active ? PluginUi.Brush("BrandBlueSoft")
                           : PluginUi.Brush("CardBg"));
                AnimateBrush(parts.Card, Border.BorderBrushProperty,
                    active ? PluginUi.Brush("BrandBlueBorder")
                           : PluginUi.Brush("BorderLight"));
            }
        }
    }

    private static void FadeIn(UIElement element)
    {
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        element.BeginAnimation(OpacityProperty, fade);

        TranslateTransform offset = element.RenderTransform as TranslateTransform ?? new TranslateTransform();
        element.RenderTransform = offset;
        var slide = new DoubleAnimation(2, 0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        offset.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private static void AnimateBrush(Border card, DependencyProperty property, Brush target)
    {
        Color to = target is SolidColorBrush solid ? solid.Color : Colors.Transparent;
        Color from = card.GetValue(property) is SolidColorBrush current ? current.Color : to;
        var brush = new SolidColorBrush(from);
        card.SetValue(property, brush);
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(from, to, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }


    private bool IsActiveRow(TranslationProviderKind kind) => _active == kind;

    private FrameworkElement EmptyState()
    {
        TextBlock text = PluginUi.Text(
            Loc.L(_host, "输入文字后自动翻译，已启用的通道会各出一行",
                        "Type or paste text — each enabled channel gets its own row"),
            11.5, "TextMuted");
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.Margin = new Thickness(0, 6, 0, 4);
        text.TextAlignment = TextAlignment.Center;
        return text;
    }

    private FrameworkElement PendingRow(TranslationProviderKind kind)
    {
        var card = PluginUi.Card();

        var stack = new StackPanel();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        head.Children.Add(PluginUi.BrandIcon(kind));
        FrameworkElement name = PluginUi.Text(ProviderName(kind), 12, "TextMain", FontWeights.SemiBold, wrap: false);
        name.Margin = new Thickness(7, 0, 0, 0);
        Grid.SetColumn(name, 1);
        head.Children.Add(name);
        FrameworkElement state = PluginUi.Text(Loc.L(_host, "翻译中…", "Translating…"), 11, "TextMuted", wrap: false);
        state.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(state, 2);
        head.Children.Add(state);
        stack.Children.Add(head);

        var line = new Border
        {
            Height = 7,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 10, 96, 0)
        };
        line.SetResourceReference(Border.BackgroundProperty, "BorderLight");
        stack.Children.Add(line);

        card.Child = stack;
        return card;
    }

    /// <summary>一张引擎卡：行头固定 + （当前引擎才有的）正文滚动区。</summary>
    private FrameworkElement EngineCard(ProviderTranslation result, bool active)
    {
        var card = PluginUi.Card();
        if (active)
        {
            card.SetResourceReference(Border.BorderBrushProperty, "BrandBlueBorder");
            card.SetResourceReference(Border.BackgroundProperty, "BrandBlueSoft");
        }

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // 正文行始终 Star：卡片非展开时它的父行是 Auto，Star 退化成 Auto；
        // 展开时父行变 Star，这一行才会把剩余高度吃掉并让正文滚动。
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand, MinHeight = 24 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        head.Children.Add(PluginUi.BrandIcon(result.Kind));

        FrameworkElement name = PluginUi.Text(ShortName(result.Kind), 12,
            result.Success ? "TextMain" : "WarningInk", FontWeights.SemiBold, wrap: false);
        name.Margin = new Thickness(7, 0, 0, 0);
        Grid.SetColumn(name, 1);
        head.Children.Add(name);

        string metaText = result.Success
            ? $"{result.ElapsedMs} ms"
            : string.IsNullOrWhiteSpace(result.Error) ? Loc.L(_host, "失败", "failed") : result.Error!;
        FrameworkElement meta = PluginUi.Text(metaText, 11, result.Success ? "TextMuted" : "WarningInk", wrap: false);
        meta.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(meta, 2);
        head.Children.Add(meta);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        FrameworkElement? copyAction = null;
        FrameworkElement? arrowAction = null;

        if (!result.Success)
        {
            actions.Children.Add(PluginUi.TextButton(Loc.L(_host, "重试", "Retry"), false,
                () => _ = TranslateAsync(), height: 24, minWidth: 52));
        }
        else
        {
            string copyText = result.Text ?? "";
            copyAction = PluginUi.IconButton("GeoCopy",
                Loc.L(_host, "复制这条译文", "Copy this translation"), () => Copy(copyText));
            copyAction.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            actions.Children.Add(copyAction);

            arrowAction = PluginUi.Glyph("GeoArrowRight", 11, "TextMuted");
            arrowAction.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
            actions.Children.Add(arrowAction);
        }

        Grid.SetColumn(actions, 4);
        head.Children.Add(actions);

        // 行头固定：整行点击切换展开项（只改状态，不重建）
        head.MouseLeftButtonUp += (_, _) =>
        {
            if (!result.Success) return;
            SwitchActive(result.Kind);
        };

        Grid.SetRow(head, 0);
        layout.Children.Add(head);

        ScrollViewer? bodyScroll = null;
        if (!string.IsNullOrWhiteSpace(result.Text))
        {
            TextBlock body = PluginUi.Text(result.Text!, 13, "TextMain");
            body.LineHeight = 20;
            body.Margin = new Thickness(0, 5, 2, 0);

            bodyScroll = new ScrollViewer
            {
                Content = body,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Margin = new Thickness(0, 0, 0, 0),
                Padding = new Thickness(0, 0, 2, 0),
                Visibility = active ? Visibility.Visible : Visibility.Collapsed
            };
            ScrollViewer.SetPanningMode(bodyScroll, PanningMode.VerticalOnly);

            Grid.SetRow(bodyScroll, 1);
            layout.Children.Add(bodyScroll);
        }

        card.Child = layout;

        if (result.Success)
        {
            _cardParts[result.Kind] = new EngineCardParts
            {
                Card = card,
                Body = bodyScroll,
                CopyAction = copyAction,
                ArrowAction = arrowAction,
                Success = true
            };
        }

        return card;
    }

    private string ProviderName(TranslationProviderKind kind) => kind switch
    {
        TranslationProviderKind.Bilibili => Loc.L(_host, "哔哩哔哩 Index-Translate", "Bilibili Index-Translate"),
        TranslationProviderKind.MicrosoftEdge => Loc.L(_host, "微软 Edge 翻译", "Microsoft Edge"),
        _ => Loc.L(_host, "本地繁简转换", "Local conversion")
    };

    private string ShortName(TranslationProviderKind kind) => kind switch
    {
        TranslationProviderKind.Bilibili => Loc.L(_host, "哔哩哔哩", "Bilibili"),
        TranslationProviderKind.MicrosoftEdge => Loc.L(_host, "微软 Edge", "Edge"),
        _ => Loc.L(_host, "本地繁简", "Local")
    };

    // ───────────────────────────── 复制 / 置顶 ─────────────────────────────

    private void Copy(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            if (_host.SetClipboardText(text)) SetStatus(Loc.L(_host, "已复制", "Copied"));
            else SetStatus(Loc.L(_host, "复制失败", "Copy failed"));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.L(_host, "复制失败：", "Copy failed: ") + ex.Message);
        }
    }

    private void CopyAndClose()
    {
        string text = CurrentTranslation();
        if (string.IsNullOrWhiteSpace(text))
        {
            SetStatus(Loc.L(_host, "还没有译文可复制", "Nothing to copy yet"));
            return;
        }
        try
        {
            _host.SetClipboardText(text);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.L(_host, "复制失败：", "Copy failed: ") + ex.Message);
            return;
        }
        Close();
    }

    private string CurrentTranslation()
    {
        ProviderTranslation? active = _results.FirstOrDefault(r => r.Success && r.Kind == _active);
        if (active != null) return active.Text ?? "";

        ProviderTranslation? any = _results.FirstOrDefault(r => r.Success && !string.IsNullOrWhiteSpace(r.Text));
        if (any != null) return any.Text ?? "";

        return string.Join(Environment.NewLine,
            _results.Where(r => r.Success).Select(r => r.Text));
    }

    private bool _pinned = false;
    private Button? _pinButton;

    private void TogglePin()
    {
        _pinned = !_pinned;
        Topmost = _pinned;
        UpdatePinVisual();
    }

    /// <summary>置顶开关靠图标颜色表达（图标描边绑在 Foreground 上）。</summary>
    private void UpdatePinVisual()
    {
        _pinButton?.SetResourceReference(Control.ForegroundProperty, _pinned ? "BrandBlue" : "TextSecondary");
        if (_pinButton != null)
        {
            _pinButton.ToolTip = _pinned
                ? Loc.L(_host, "已置顶：点击取消", "On top: click to unpin")
                : Loc.L(_host, "置顶（保持在其他窗口之上）", "Always on top");
            System.Windows.Automation.AutomationProperties.SetName(_pinButton, _pinButton.ToolTip as string ?? "pin");
        }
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