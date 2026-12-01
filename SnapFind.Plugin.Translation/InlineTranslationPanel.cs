using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SnapFind.Plugin.Abstractions;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 结果窗口内嵌译文区（挂在宿主 OcrTransPanel 里，位于识别框正下方）。
///
/// 与 v1.6.x 的区别：
/// 1. **有复制**。旧版只能「在窗口中打开」再去窗口里复制，多开一个窗、多两次点击。
/// 2. **一条通道一行**，当前通道展开、另一条压成一行（点一下切换）。旧版两条通道各占一张卡，
///    在宿主 190px 的预算里必然滚动。
/// 3. **不再自己套 ScrollViewer**。宿主的 <c>OcrTransPanelScroll</c> 已经负责限高与滚动，
///    里面再套一层就是嵌套滚动（滚轮先滚内层再滚外层，典型「滚不动」）。
///
/// 线程：全部在 UI 线程，网络一律 await。
/// </summary>
public sealed class InlineTranslationPanel : Border
{
    private readonly IHostServices _host;
    private readonly Func<PluginConfig> _config;
    private readonly Action<string> _openInWindow;
    private readonly WpfTextBox _source;

    private readonly ComboBox _targetCombo;
    private readonly Button _windowButton;
    private readonly Button _copyButton;

    private readonly Grid _rows = new();
    private readonly TextBlock _status;
    private ScrollViewer? _hostScroll;
    private ScrollViewer? _activeBodyScroll;
    private Border? _activeCard;
    private Grid? _activeCardLayout;
    private bool _fillHost;      // true = 正在占满宿主给的高度
    private bool _fitScheduled;
    private bool _fitEvaluated;  // 本次内容只判定一次，避免和宿主互相触发
    private double _lastHostCap = double.NaN;
    private bool _isLoading;     // 加载中：不占满（否则卡片下面是空的）

    private IDisposable? _languageSubscription;
    private CancellationTokenSource? _cts;
    private string? _translatedText;
    private IReadOnlyList<ProviderTranslation> _results = Array.Empty<ProviderTranslation>();
    private TranslationProviderKind? _active;

    public InlineTranslationPanel(IHostServices host, WpfTextBox source, Func<PluginConfig> config, Action<string> openInWindow)
    {        _host = host;
        _source = source;
        _config = config;
        _openInWindow = openInWindow;

        Padding = new Thickness(0);
        Background = Brushes.Transparent;

        // 根容器用 Grid（Auto / * / Auto）：宿主给了固定高度时，中间的行区吃掉剩余空间，
        // 这样才能“面板占满宿主分给它的高度、空白全部变成正文的滚动区”。
        // 用 StackPanel 的话子元素只会拿到自然高度，富余空间就变成了底部那块空白。
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ── 工具行：目标语言 + 重新翻译 ……… 复制 / 在窗口中打开 ──
        var toolbar = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _targetCombo = new ComboBox
        {
            Height = 26,
            Width = 148,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        // 之前这里把 BorderThickness/Background 都去掉想做「无边框文字 + 箭头」，
        // 结果看起来就不像下拉框了（用户反馈“这里怎么不是下拉列表的样子”）。
        // 统一用 ApplyComboBox，和设置弹窗、独立翻译窗口里的下拉框保持同一套外观。
        PluginStyles.ApplyComboBox(_targetCombo);
        _targetCombo.Height = 26;
        _targetCombo.FontSize = 11.5;
        _targetCombo.Margin = new Thickness(0, 0, 6, 0);
        _targetCombo.SelectionChanged += (_, _) => _ = TranslateAsync();
        Grid.SetColumn(_targetCombo, 0);
        toolbar.Children.Add(_targetCombo);


        _copyButton = PluginUi.IconButton("GeoCopy", Loc.L(_host, "复制译文", "Copy translation"), CopyActive);
        _copyButton.Margin = new Thickness(0, 0, 2, 0);
        Grid.SetColumn(_copyButton, 3);
        toolbar.Children.Add(_copyButton);

        _windowButton = PluginUi.IconButton("GeoExternal", Loc.L(_host, "在窗口中打开", "Open in window"), OpenInWindow);
        Grid.SetColumn(_windowButton, 4);
        toolbar.Children.Add(_windowButton);

        Grid.SetRow(toolbar, 0);
        root.Children.Add(toolbar);

        // ── 引擎行 ──
        _rows.Margin = new Thickness(0, 1, 0, 0);
        // 行区吃掉中间那一格的剩余高度（宿主给多少就用多少），空白变成正文的滚动区。
        _rows.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetRow(_rows, 1);
        root.Children.Add(_rows);

        _status = PluginUi.Text("", 11, "TextMuted", wrap: false);
        _status.Margin = new Thickness(0, 6, 0, 0);
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.Visibility = Visibility.Collapsed;
        Grid.SetRow(_status, 2);
        root.Children.Add(_status);

        Child = root;

        BuildLanguages();
        RefreshTexts();

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { _hostScroll = null; return; }
            ScheduleFit();
            string current = CurrentText().Trim();
            if (string.IsNullOrEmpty(current)) return;
            if (string.Equals(current, _translatedText, StringComparison.Ordinal) && HasAnySuccess()) return;
            _ = TranslateAsync();
        };

        Loaded += (_, _) => { _hostScroll = null; ScheduleFit(); };
        SizeChanged += (_, _) => ScheduleFit();

        _languageSubscription = _host.OnLanguageChanged(_ => RefreshTexts());
        Unloaded += (_, _) => Detach();
    }

    /// <summary>
    /// 高度规则改成固定值，不再去读宿主的 MaxHeight 动态调整。
    ///
    /// 之前那套「读宿主当前份额，精确反推正文预算」的做法，在宿主窗口还在变化（刚开始翻译、
    /// 内容刚变化）时会和宿主的尺寸测量互相追逐：这边按上一帧的测量结果调整高度，宿主按这边
    /// 报的高度决定窗口大小，下一帧两边都变了，再measure 一轮——轻则双滚动条/遮挡，
    /// 重则两边反复触发 SizeChanged 相互重排，表现成卡死。
    ///
    /// 现在正文区域只有一个固定上限（见 ResultRow 的 MaxHeight=300）：内容短就只占内容的高度，
    /// 内容长才会在超过 300px 后自己出滚动条。这个值不随宿主变化，面板和宿主各自独立决定自己的
    /// 尺寸，不再有谁等谁、谁追谁的问题。
    /// </summary>
    public void Detach()
    {
        _hostScroll = null;
        _activeBodyScroll = null;
        _activeCard = null;
        _activeCardLayout = null;
        _cts?.Cancel();        _cts = null;
        _languageSubscription?.Dispose();
        _languageSubscription = null;
    }

    /// <summary>
    /// 宿主的 OcrTransPanelScroll 会给出一个 MaxHeight：
    ///   • 无限  → 窗口还能继续长，面板按内容自然高度（正文 300px 封顶，超出自己滚）；
    ///   • 有限  → 宿主已到窗口上限，把面板高度精确设为这个值，富余空间全部让给正文，
    ///             这样外层永不滚动（不会出现第二条滚动条），底部也不会留空白。
    /// </summary>
    private void FitToHostSpace()
    {
        ScrollViewer? host = _hostScroll ??= FindHostScroll();
        if (host == null) return;

        double cap = host.MaxHeight;
        bool capChanged = double.IsNaN(_lastHostCap)
            || (double.IsPositiveInfinity(cap) != double.IsPositiveInfinity(_lastHostCap))
            || (!double.IsPositiveInfinity(cap) && Math.Abs(cap - _lastHostCap) > 1.0);

        if (_fitEvaluated && !capChanged) return;
        _fitEvaluated = true;
        _lastHostCap = cap;

        bool hasResult = !_isLoading && _activeCard != null && _activeBodyScroll != null && HasAnySuccess();
        if (!hasResult || double.IsNaN(cap) || double.IsPositiveInfinity(cap) || cap <= 120)
        {
            // 加载中 / 失败 / 宿主未限高（窗口可继续长高）：保持自然高度，交由宿主按实测高度长高窗口
            if (_fillHost) { _fillHost = false; ApplyFillMode(false); }
            if (!double.IsNaN(Height)) Height = double.NaN;
            return;
        }

        double target = Math.Max(120, Math.Floor(cap - 1));

        // 已经在占满模式且宿主给定了有限上限：直接贴合目标高度，不再重置为 NaN 反覆测量（避免与宿主互相触发 SizeChanged 死循环）
        if (_fillHost)
        {
            ApplyFillMode(true);
            if (double.IsNaN(Height) || Math.Abs(Height - target) > 1.0)
            {
                Height = target;
            }
            return;
        }

        // 首次从自然高度评估：只测量一次自然高度，超过上限才切到占满模式
        if (!double.IsNaN(Height)) Height = double.NaN;
        UpdateLayout();
        double natural = ActualHeight;

        if (natural > target)
        {
            _fillHost = true;
            ApplyFillMode(true);
            Height = target;
        }
    }

    /// <summary>在“占满/自然”两种布局间切换：不重建卡片，只改行高和正文限高。</summary>
    private void ApplyFillMode(bool fill)
    {
        if (_activeCard != null)
        {
            _activeCard.VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Top;

            // 行区里当前那一行也要变成 Star，否则卡片只能拿到自然高度、撑不满。
            int rowIndex = Grid.GetRow(_activeCard);
            if (rowIndex >= 0 && rowIndex < _rows.RowDefinitions.Count)
            {
                _rows.RowDefinitions[rowIndex].Height = fill
                    ? new GridLength(1, GridUnitType.Star)
                    : GridLength.Auto;
            }
        }
        if (_activeCardLayout != null && _activeCardLayout.RowDefinitions.Count > 1)
        {
            _activeCardLayout.RowDefinitions[1].Height = fill
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;
        }
        if (_activeBodyScroll != null)
        {
            _activeBodyScroll.MaxHeight = fill ? double.PositiveInfinity : 300;
            _activeBodyScroll.VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        }
    }

    /// <summary>延后一拍再量：宿主测量时会临时把 MaxHeight 设成无限再设回来。</summary>
    private void ScheduleFit()
    {
        if (_fitScheduled) return;
        _fitScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _fitScheduled = false;
            FitToHostSpace();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>宿主那层 ScrollViewer（面板被它包着）；只走视觉树。</summary>
    private ScrollViewer? FindHostScroll()
    {
        DependencyObject? node = this;
        while (node != null)
        {
            node = VisualTreeHelper.GetParent(node);
            if (node is ScrollViewer viewer) return viewer;
        }
        return null;
    }

    private bool HasAnySuccess() => _results.Any(r => r.Success);

    private string CurrentText()
    {
        try
        {
            string selected = _source.SelectedText;
            if (!string.IsNullOrWhiteSpace(selected)) return selected;
            return _source.Text ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    // ───────────────────────────── 翻译 ─────────────────────────────

    private async Task TranslateAsync()
    {
        string text = CurrentText().Trim();
        PluginConfig config = _config();

        if (string.IsNullOrWhiteSpace(text))
        {
            ShowMessage(Loc.L(_host, "没有可翻译的文本", "Nothing to translate"),
                Loc.L(_host, "识别框里没有文字。", "The result box is empty."));
            return;
        }

        bool scriptTarget = IsScriptTarget();
        if (!config.UseBilibili && !config.UseMicrosoftEdge && !scriptTarget)
        {
            ShowMessage(Loc.L(_host, "两条通道都关闭了", "Both channels are off"),
                Loc.L(_host, "在「智能翻译」设置里打开一条在线通道。", "Enable one online channel in Smart Translate settings."));
            return;
        }

        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _translatedText = text;

        _copyButton.IsEnabled = false;
        ShowLoading();

        var request = new TranslationRequest
        {
            Text = text,
            SourceLanguage = Languages.AutoCode,
            TargetLanguage = SelectedTargetCode(),
            UseBilibili = config.UseBilibili,
            UseMicrosoftEdge = config.UseMicrosoftEdge,
            BilibiliModel = config.BilibiliModel
        };

        try
        {
            IReadOnlyList<ProviderTranslation> results = await TranslationService.RunAsync(request, cts.Token);
            if (cts.IsCancellationRequested) return;

            _results = results;
            _active = results.FirstOrDefault(r => r.Success && r.Kind == TranslationProviderKind.Bilibili)?.Kind
                      ?? results.FirstOrDefault(r => r.Success)?.Kind;
            RenderRows();
            ReportStatus();
            ScheduleFit();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowMessage(Loc.L(_host, "翻译失败", "Translation failed"), ex.Message);
            _host.Log("inline translate failed: " + ex.Message, LogLevel.Warn);
        }
        finally
        {
            if (_cts == cts) _cts = null;
            _copyButton.IsEnabled = HasAnySuccess();
            cts.Dispose();
        }
    }

    private void ShowLoading()
    {
        // 必须连 RowDefinitions 一起清：上一轮渲染可能留下一行 Star 高度（按当时译文撑出来的），
        // 只清 Children 不清行定义的话，新加的这一张「翻译中」卡会落进旧的行里，
        // 那一行原来的高度还占着，卡片下面就会多出一块空白——这正是用户看到的空框。
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        _rows.Height = double.NaN;
        // 卡片正文已经写了「翻译中…」，状态行不再重复同一句话；直接折叠避免占位留白。
        _status.Text = "";
        _status.Visibility = Visibility.Collapsed;
        _isLoading = true;
        _fitEvaluated = false;

        var card = PluginUi.Card();
        card.VerticalAlignment = VerticalAlignment.Top;
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        FrameworkElement name = PluginUi.Text(Loc.L(_host, "翻译中…", "Translating…"), 12, "TextMuted", wrap: false);
        head.Children.Add(name);
        stack.Children.Add(head);
        card.Child = stack;
        _rows.Children.Add(card);
        ScheduleFit();
    }

    private void ShowMessage(string title, string message)
    {
        // 同样要清掉行定义，否则会在警告卡下面留一块空白（原因见 ShowLoading 里的注释）。
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        _rows.Height = double.NaN;
        _results = Array.Empty<ProviderTranslation>();
        _active = null;

        var card = PluginUi.Card();
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        FrameworkElement icon = PluginUi.Glyph("GeoWarning", 13, "WarningInk");
        icon.Margin = new Thickness(0, 0, 6, 0);
        head.Children.Add(icon);
        head.Children.Add(PluginUi.Text(title, 12.5, "WarningInk", FontWeights.SemiBold, wrap: false));
        stack.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(message))
        {
            TextBlock body = PluginUi.Text(message, 12, "TextMuted");
            body.Margin = new Thickness(0, 5, 0, 0);
            stack.Children.Add(body);
        }

        card.Child = stack;
        _rows.Children.Add(card);
        _status.Text = "";
        _status.Visibility = Visibility.Collapsed;
        _isLoading = false;
        _fitEvaluated = false;
        ScheduleFit();
    }

    /// <summary>
    /// 结果区：固定高度 + 每个引擎一行；只有当前引擎的正文在自己的滚动条里滚，
    /// 面板本身不滚（宿主的 OcrTransPanelScroll 就不会被触发，也不会出现嵌套滚动）。
    /// </summary>
    private void RenderRows()
    {
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        _activeBodyScroll = null;
        _activeCard = null;
        _activeCardLayout = null;
        _isLoading = false;
        _fitEvaluated = false;

        if (_results.Count == 0)
        {
            ShowMessage(Loc.L(_host, "没有返回结果", "No result"), "");
            return;
        }

        // 高度随内容自动增长：内容短就只占内容的高度，内容长才会在 300px 处自己出滚动条
        // （见 ResultRow 里的 MaxHeight），这个上限固定不变，不随宿主尺寸调整。
        _rows.Height = double.NaN;

        // 行区高度是 NaN（自然高度，不受宿主/窗口限制），这种情况下 Star 行没有意义——
        // Grid 本身没有固定高度时，Star 行只会按内容去量，和 Auto 效果一样，还多一层
        // “什么时候该用 Star、什么时候该用 Auto”的心智负担。统一用 Auto，逐行按内容自然叠加。
        for (int i = 0; i < _results.Count; i++)
        {
            ProviderTranslation result = _results[i];
            bool active = result.Success && result.Kind == _active;

            _rows.RowDefinitions.Add(new RowDefinition
            {
                Height = (active && _fillHost) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
            });

            FrameworkElement card = ResultRow(result, active);
            card.Margin = new Thickness(0, 0, 0, 5);
            Grid.SetRow(card, i);
            _rows.Children.Add(card);
        }

        // 必须在 Grid.SetRow(card, i) 之后再应用填充模式，否则 Grid.GetRow(_activeCard) 永远返回 0，
        // 导致切换引擎时把第 0 行（折叠行）误设成 1* 并拉出大片空白。
        ApplyFillMode(_fillHost);

        _copyButton.IsEnabled = HasAnySuccess();
        ScheduleFit();
    }

    private FrameworkElement ResultRow(ProviderTranslation result, bool active)
    {
        var card = PluginUi.Card();
        card.VerticalAlignment = VerticalAlignment.Top;
        if (active && result.Success) card.SetResourceReference(Border.BorderBrushProperty, "BrandBlueBorder");

        // 这层 layout 同样没有固定高度，Star 行会被压成 0——正文行必须用 Auto，
        // 高度交给里面的 ScrollViewer.MaxHeight=300 去限，不靠 Star 撑。
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new Grid { Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand };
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

        string meta = result.Success ? $"{result.ElapsedMs} ms" : result.Error;
        FrameworkElement metaText = PluginUi.Text(meta, 11, result.Success ? "TextMuted" : "WarningInk", wrap: false);
        metaText.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(metaText, 2);
        head.Children.Add(metaText);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (!result.Success)
        {
            right.Children.Add(PluginUi.TextButton(Loc.L(_host, "重试", "Retry"), false,
                () => _ = TranslateAsync(), height: 22, minWidth: 48));
        }
        else if (!active)
        {
            right.Children.Add(PluginUi.Glyph("GeoArrowRight", 11, "TextMuted"));
        }
        Grid.SetColumn(right, 4);
        head.Children.Add(right);

        head.MouseLeftButtonUp += (_, _) =>
        {
            if (!result.Success || _active == result.Kind) return;
            _active = result.Kind;
            RenderRows();
        };

        Grid.SetRow(head, 0);
        layout.Children.Add(head);

        if (result.Success && active && !string.IsNullOrWhiteSpace(result.Text))
        {
            TextBlock body = PluginUi.Text(PluginUi.Tighten(result.Text), 13, "TextMain");
            body.LineHeight = 20;
            body.Margin = new Thickness(0);

            // 固定上限：内容不到 300px 时按内容自然高度显示（不会强行撑到 300px），
            // 超过才在这里面滚。把上边距设在 ScrollViewer 自身而不是 body 上，
            // 这样向下滚动时正文顶边不会紧贴到上方引擎标题行，上下留白对称。
            var scroll = new ScrollViewer
            {
                Content = body,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                MaxHeight = 300,
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(0, 0, 2, 0)
            };
            ScrollViewer.SetPanningMode(scroll, PanningMode.VerticalOnly);
            _activeBodyScroll = scroll;

            Grid.SetRow(scroll, 1);
            layout.Children.Add(scroll);
        }

        card.Child = layout;

        if (active)
        {
            _activeCard = card;
            _activeCardLayout = layout;
        }

        return card;
    }

    private void ReportStatus()
    {
        int ok = _results.Count(r => r.Success);
        int failed = _results.Count - ok;
        int ms = _results.Count == 0 ? 0 : _results.Max(r => r.ElapsedMs);

        _status.Visibility = Visibility.Visible;
        if (ok == 0)
        {
            ProviderTranslation? first = _results.FirstOrDefault();
            _status.Text = Loc.L(_host, "两家都没成功：", "Both channels failed: ") + (first?.Error ?? "");
            _status.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
            return;
        }

        _status.Text = failed == 0
            ? Loc.L(_host, $"{ok} 条成功 · {ms} ms", $"{ok} ok · {ms} ms")
            : Loc.L(_host, $"{ok} 条成功 · {failed} 条失败 · {ms} ms", $"{ok} ok · {failed} failed · {ms} ms");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");

        // 目标语言只在下拉框里表达一次（自动时写成「自动 · 简体中文」）。
        UpdateTargetLabel();
    }

    /// <summary>把“自动”那一项写成「自动 · 简体中文」——下拉框本身就是解析结果。不可超过 148px 宽。</summary>
    private void UpdateTargetLabel()
    {
        if (_targetCombo.Items.Count == 0) return;
        if (_targetCombo.Items[0] is not ComboBoxItem autoItem) return;

        string code = SelectedTargetCode();
        LanguageOption option = Languages.Find(Languages.ResolveTargetCode(code, CurrentText()));
        string name = Loc.L(_host, option.ZhName, option.EnName);
        autoItem.Content = string.Equals(code, Languages.AutoCode, StringComparison.OrdinalIgnoreCase)
            ? Loc.L(_host, $"自动 · {name}", $"Auto · {name}")
            : Loc.L(_host, "自动", "Auto");
    }

    // ───────────────────────────── 动作 / 文案 ─────────────────────────────

    private void CopyActive()
    {
        ProviderTranslation? current = _results.FirstOrDefault(r => r.Success && r.Kind == _active)
                                      ?? _results.FirstOrDefault(r => r.Success);
        if (current == null || string.IsNullOrWhiteSpace(current.Text)) return;

        try
        {
            bool copied = _host.SetClipboardText(current.Text!);
            _status.Text = copied ? Loc.L(_host, "已复制", "Copied") : Loc.L(_host, "复制失败", "Copy failed");
            _status.SetResourceReference(TextBlock.ForegroundProperty, copied ? "TextMuted" : "WarningInk");
        }
        catch (Exception ex)
        {
            _status.Text = Loc.L(_host, "复制失败", "Copy failed");
            _host.Log("inline copy failed: " + ex.Message, LogLevel.Warn);
        }
    }

    private void OpenInWindow()
    {
        string text = CurrentText();
        if (!string.IsNullOrWhiteSpace(text)) _openInWindow(text);
    }

    private bool IsScriptTarget()
    {
        string code = SelectedTargetCode();
        return code.Equals("s2t", StringComparison.OrdinalIgnoreCase) ||
               code.Equals("t2s", StringComparison.OrdinalIgnoreCase);
    }

    private string ShortName(TranslationProviderKind kind) => kind switch
    {
        TranslationProviderKind.Bilibili => Loc.L(_host, "哔哩哔哩", "Bilibili"),
        TranslationProviderKind.MicrosoftEdge => Loc.L(_host, "微软 Edge", "Edge"),
        _ => Loc.L(_host, "本地繁简", "Local")
    };

    private string SelectedTargetCode() =>
        _targetCombo.SelectedItem is ComboBoxItem { Tag: string code } ? code : Languages.AutoCode;

    private void BuildLanguages()
    {
        string? previous = SelectedTargetCode();
        _targetCombo.Items.Clear();

        foreach (LanguageOption option in Languages.All)
        {
            if (string.Equals(option.Code, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
            {
                _targetCombo.Items.Add(new ComboBoxItem
                {
                    Tag = Languages.AutoCode,
                    Content = Loc.L(_host, "自动", "Auto")
                });
                continue;
            }

            _targetCombo.Items.Add(new ComboBoxItem
            {
                Tag = option.Code,
                Content = Loc.L(_host, option.ZhName, option.EnName)
            });
        }

        int index = 0;
        for (int i = 0; i < _targetCombo.Items.Count; i++)
        {
            if (_targetCombo.Items[i] is ComboBoxItem { Tag: string code } && code == previous) { index = i; break; }
        }
        _targetCombo.SelectedIndex = index;
    }

    private void RefreshTexts()
    {
        BuildLanguages();
        if (_results.Count > 0) RenderRows();
    }
}