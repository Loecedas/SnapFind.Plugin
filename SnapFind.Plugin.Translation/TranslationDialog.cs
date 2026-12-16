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
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 独立翻译窗口（v1.3.0）：
/// 完整保留原版 v1.2.1 骨架（标题行 + 字数胶囊 → 上方语言切换行 → 干净输入区 → 底栏状态/重新翻译/复制并关闭），
/// 并将结果区升级为多引擎并发卡片（「自动」并发展开、「点开再译」单行按需展开，正文 12px 贴齐无冗余留白）。
/// </summary>
public sealed class TranslationDialog : Window
{
    private readonly IHostServices _host;
    private readonly PluginConfig _config;
    private readonly Func<TranslationRequest>? _requestFactory;

    private readonly TextBox _input = new();
    private readonly TextBlock _placeholder;
    private readonly ComboBox _sourceCombo = new();
    private readonly ComboBox _targetCombo = new();
    private readonly TextBlock _countText;
    private readonly StackPanel _cardsHost = new();
    private readonly ScrollViewer _cardsScroll;
    private readonly TextBlock _status;
    private readonly Button _retranslateBtn;
    private readonly Button _copyCloseBtn;
    private Button? _pinBtn;

    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(650) };

    private CancellationTokenSource? _cts;
    private int _seq;
    private string _lastTranslated = "";
    private bool _loaded;
    private bool _syncingCombos;

    private readonly Dictionary<string, CardSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _orderedIds = new();

    private const string GeoChevronUp = "M18 15 L12 9 L6 15";
    private const string GeoChevronDown = "M6 9 L12 15 L18 9";
    private const string GeoRetry = "M3 12 A9 9 0 1 0 12 3 A9.75 9.75 0 0 0 5.26 5.74 L3 8 M3 3 V8 H8";

    private sealed class CardSlot
    {
        public string EngineId = "";
        public TranslationProviderKind Kind;
        public string ProviderPresetId = "";
        public string DisplayName = "";
        public string ModelName = "";
        public string AccentHex = "#0067C0";
        public bool IsPrimary;
        public bool IsOnDemand;
        public bool Triggered;
        public bool Collapsed;
        public bool Success;
        public string TranslationText = "";
        public string ErrorText = "";
        public long ElapsedMs;

        public Border Card = null!;
        public Border HeaderBorder = null!;
        public TextBlock MetaText = null!;
        public Border BodyWrap = null!;
        public TextBox BodyText = null!;
        public TextBlock StateText = null!;
        public Button CopyBtn = null!;
        public Button RetryBtn = null!;
        public Button CollapseBtn = null!;
        public Path CollapseGlyph = null!;
    }

    public TranslationDialog(IHostServices host, PluginConfig config, Func<TranslationRequest>? requestFactory = null)
    {
        _host = host;
        _config = config;
        _requestFactory = requestFactory;
        _config.EnsureNormalized(_host);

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
        Width = 560;
        MinWidth = 460;
        MaxHeight = Math.Max(420, workHeight * 0.88);

        _countText = PluginUi.Text("0 字", 11, "TextSecondary", wrap: false);
        _status = PluginUi.Text("", 11.5, "TextMuted", wrap: false);
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.VerticalAlignment = VerticalAlignment.Center;

        _placeholder = PluginUi.Text(
            Loc.L(host, "输入或粘贴文字，Enter 翻译 · Shift+Enter 换行", "Type or paste text — Enter to translate, Shift+Enter for new line"),
            12.5, "TextMuted", wrap: false);
        _placeholder.IsHitTestVisible = false;
        _placeholder.Margin = new Thickness(12, 9, 12, 0);
        _placeholder.VerticalAlignment = VerticalAlignment.Top;

        _cardsScroll = new ScrollViewer
        {
            Content = _cardsHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            FocusVisualStyle = null,
            Margin = new Thickness(16, 8, 16, 0),
            MaxHeight = Math.Max(220, Math.Min(460, workHeight * 0.48))
        };

        _retranslateBtn = PluginUi.TextButton(Loc.L(host, "重新翻译", "Translate again"), false, () => _ = TranslateAllAsync(force: true));
        _copyCloseBtn = PluginUi.TextButton(Loc.L(host, "复制并关闭", "Copy & close"), true, CopyPrimaryAndClose);

        Content = BuildRoot();
        PopulateLanguages();
        UpdatePlaceholder();
        UpdateCounters();

        PreviewKeyDown += OnPreviewKeyDown;
        _debounce.Tick += OnDebounceTick;
        Loaded += OnLoaded;
        Closed += OnClosed;

        _ = TranslationService.WarmupAsync();
    }

    public TranslationDialog(IHostServices host, TranslationRequest seed)
        : this(host, new PluginConfig(), null)
    {
        if (!string.IsNullOrEmpty(seed.Text))
        {
            Prefill(seed.Text);
        }
    }

    public void Prefill(string text)
    {
        _input.Text = text ?? string.Empty;
        _input.CaretIndex = _input.Text.Length;
        UpdatePlaceholder();
        UpdateCounters();
        PopulateLanguages();
        if (_loaded && !string.IsNullOrWhiteSpace(_input.Text))
        {
            _ = TranslateAllAsync(force: true);
        }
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
        stack.Children.Add(_cardsScroll);
        stack.Children.Add(BuildFooter());

        root.Child = stack;
        return root;
    }

    private FrameworkElement BuildHeader()
    {
        var grid = new Grid
        {
            Margin = new Thickness(16, 10, 10, 6),
            Height = 36,
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = PluginUi.Glyph("GeoLanguages", 14, "BrandBlue");
        icon.Margin = new Thickness(0, 0, 7, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        TextBlock title = PluginUi.Text(Loc.L(_host, "翻译", "Translate"), 13, "TextMain", FontWeights.SemiBold, wrap: false);
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        Border countPill = PluginUi.Pill();
        countPill.Margin = new Thickness(8, 0, 0, 0);
        countPill.VerticalAlignment = VerticalAlignment.Center;
        countPill.Child = _countText;
        Grid.SetColumn(countPill, 2);
        grid.Children.Add(countPill);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _pinBtn = PluginUi.IconButton("GeoPin", Loc.L(_host, "置顶", "Always on top"), TogglePin);
        UpdatePinVisual();
        actions.Children.Add(_pinBtn);
        actions.Children.Add(PluginUi.IconButton("GeoClose", Loc.L(_host, "关闭（Esc）", "Close (Esc)"), Close, danger: true));
        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);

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
        _input.FontSize = 13.5;
        _input.Padding = new Thickness(11, 9, 11, 9);
        _input.MinHeight = 86;
        _input.MaxHeight = 152;
        _input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _input.VerticalContentAlignment = VerticalAlignment.Top;
        _input.BorderThickness = new Thickness(1);
        _input.SetResourceReference(Control.BackgroundProperty, "ThemeInputBg");
        _input.SetResourceReference(Control.ForegroundProperty, "ThemeInputFg");
        _input.SetResourceReference(Control.BorderBrushProperty, "ThemeInputBorder");
        _input.SetResourceReference(TextBox.CaretBrushProperty, "ThemeInputFg");
        _input.Template = ParseTextBoxTemplate();
        _input.TextChanged += OnInputChanged;
        _input.GotKeyboardFocus += (_, _) => UpdatePlaceholder();
        _input.LostKeyboardFocus += (_, _) => UpdatePlaceholder();

        grid.Children.Add(_input);
        grid.Children.Add(_placeholder);
        return grid;
    }

    private FrameworkElement BuildFooter()
    {
        var grid = new Grid { Margin = new Thickness(16, 10, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_status, 0);
        grid.Children.Add(_status);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _retranslateBtn.Margin = new Thickness(10, 0, 0, 0);
        right.Children.Add(_retranslateBtn);
        _copyCloseBtn.Margin = new Thickness(6, 0, 0, 0);
        right.Children.Add(_copyCloseBtn);

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    // ───────────────────────────── 语言逻辑 ─────────────────────────────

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
                _sourceCombo.Items.Add(new ComboBoxItem { Tag = option.Code, Content = SourceLabel(option) });
                _targetCombo.Items.Add(new ComboBoxItem { Tag = option.Code, Content = TargetLabel(option) });
            }

            _sourceCombo.SelectedIndex = IndexOf(_sourceCombo, source ?? Languages.AutoCode);
            _targetCombo.SelectedIndex = IndexOf(_targetCombo, target ?? Languages.AutoCode);
        }
        finally
        {
            _syncingCombos = false;
        }
    }

    private string SourceLabel(LanguageOption option)
    {
        if (!string.Equals(option.Code, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
            return Loc.L(_host, option.ZhName, option.EnName);

        string text = _input.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return Loc.L(_host, "自动检测", "Auto-detect");
        string detected = Loc.L(_host, Languages.DetectNameZh(text), Languages.DetectNameEn(text));
        return Loc.L(_host, "自动检测 · ", "Auto · ") + detected;
    }

    private string TargetLabel(LanguageOption option)
    {
        if (!string.Equals(option.Code, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
            return Loc.L(_host, option.ZhName, option.EnName);

        string text = _input.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return Loc.L(_host, "自动（中英互译）", "Auto (ZH ⇄ EN)");
        string targetCode = Languages.ResolveTargetCode(Languages.AutoCode, text);
        LanguageOption resolved = Languages.Find(targetCode);
        return Loc.L(_host, resolved.ZhName, resolved.EnName);
    }

    private static string? SelectedCode(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    private static int IndexOf(ComboBox combo, string code)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, code, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return 0;
    }

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || !_loaded) return;
        if (!string.IsNullOrWhiteSpace(_input.Text)) _ = TranslateAllAsync(force: true);
    }

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || !_loaded) return;
        if (!string.IsNullOrWhiteSpace(_input.Text)) _ = TranslateAllAsync(force: true);
    }

    private void SwapLanguages()
    {
        string src = SelectedCode(_sourceCombo) ?? Languages.AutoCode;
        string tgt = SelectedCode(_targetCombo) ?? Languages.AutoCode;
        if (string.Equals(src, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
            src = Languages.OriginCodeFor(_input.Text ?? "");
        if (string.Equals(tgt, Languages.AutoCode, StringComparison.OrdinalIgnoreCase))
            tgt = Languages.ResolveTargetCode(Languages.AutoCode, _input.Text ?? "");

        _syncingCombos = true;
        try
        {
            _sourceCombo.SelectedIndex = IndexOf(_sourceCombo, tgt);
            _targetCombo.SelectedIndex = IndexOf(_targetCombo, src);
        }
        finally
        {
            _syncingCombos = false;
        }
        if (!string.IsNullOrWhiteSpace(_input.Text)) _ = TranslateAllAsync(force: true);
    }

    // ───────────────────────────── 翻译管线与多引擎卡片 ─────────────────────────────

    private async Task TranslateAllAsync(bool force = false)
    {
        string text = (_input.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            ClearCards();
            _status.Text = "";
            return;
        }
        if (!force && string.Equals(text, _lastTranslated, StringComparison.Ordinal)) return;

        _lastTranslated = text;
        _debounce.Stop();
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        int mySeq = ++_seq;

        _config.EnsureNormalized(_host);
        IReadOnlyList<TranslationEngineItem> engines = _config.GetWindowEngines();
        if (engines.Count == 0)
        {
            ClearCards();
            _status.Text = Loc.L(_host, "尚未启用任何独立窗口翻译引擎，请前往插件设置开启", "No window engines enabled in settings");
            return;
        }

        string srcLang = SelectedCode(_sourceCombo) ?? Languages.AutoCode;
        string tgtLang = SelectedCode(_targetCombo) ?? Languages.AutoCode;
        RebuildCards(engines);

        TranslationRequest req = _config.BuildWindowRequest(_host, text, srcLang, tgtLang, autoOnly: true);
        if (req.Targets.Count == 0)
        {
            // 如果全部是「点开再译」，仍自动翻译排第一的主引擎
            req = _config.BuildSingleEngineRequest(_host, engines[0].Id, text, srcLang, tgtLang);
            if (_slots.TryGetValue(engines[0].Id, out CardSlot? firstSlot))
            {
                firstSlot.IsOnDemand = false;
                firstSlot.Triggered = true;
                firstSlot.Collapsed = false;
                ApplySlotVisual(firstSlot);
            }
        }

        UpdateFooterStatus();

        try
        {
            var progress = new Progress<ProviderTranslation>(item =>
            {
                if (mySeq != _seq || ct.IsCancellationRequested) return;
                ApplyResultToSlot(item);
                UpdateFooterStatus();
            });
            await TranslationService.RunAsync(req, ct, item => ((IProgress<ProviderTranslation>)progress).Report(item));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (mySeq == _seq) _status.Text = ex.Message;
        }
    }

    private async Task TriggerSingleEngineAsync(CardSlot slot)
    {
        string text = (_input.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;

        int mySeq = _seq;
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        string srcLang = SelectedCode(_sourceCombo) ?? Languages.AutoCode;
        string tgtLang = SelectedCode(_targetCombo) ?? Languages.AutoCode;

        slot.Triggered = true;
        slot.Collapsed = false;
        slot.Success = false;
        slot.ErrorText = "";
        slot.TranslationText = "";
        ApplySlotVisual(slot, loading: true);
        UpdateFooterStatus();

        try
        {
            TranslationRequest req = _config.BuildSingleEngineRequest(_host, slot.EngineId, text, srcLang, tgtLang);
            var progress = new Progress<ProviderTranslation>(item =>
            {
                if (mySeq != _seq || ct.IsCancellationRequested) return;
                ApplyResultToSlot(item);
                UpdateFooterStatus();
            });
            await TranslationService.RunAsync(req, ct, item => ((IProgress<ProviderTranslation>)progress).Report(item));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (mySeq == _seq)
            {
                slot.Success = false;
                slot.ErrorText = ex.Message;
                ApplySlotVisual(slot);
                UpdateFooterStatus();
            }
        }
    }

    private void ClearCards()
    {
        _slots.Clear();
        _orderedIds.Clear();
        _cardsHost.Children.Clear();
    }

    private void RebuildCards(IReadOnlyList<TranslationEngineItem> engines)
    {
        ClearCards();
        for (int i = 0; i < engines.Count; i++)
        {
            TranslationEngineItem eng = engines[i];
            bool isPrimary = i == 0;
            bool isOnDemand = string.Equals(eng.Trigger, "ondemand", StringComparison.OrdinalIgnoreCase);

            var (dispName, modelLbl, accentHex) = _config.ResolveEngineDisplay(eng, _host);
            var slot = new CardSlot
            {
                EngineId = eng.Id,
                Kind = eng.Kind,
                ProviderPresetId = _config.ResolveEnginePresetId(eng),
                DisplayName = dispName,
                ModelName = modelLbl,
                AccentHex = accentHex,
                IsPrimary = isPrimary,
                IsOnDemand = isOnDemand,
                Triggered = !isOnDemand,
                Collapsed = isOnDemand
            };

            BuildCardElement(slot);
            _slots[eng.Id] = slot;
            _orderedIds.Add(eng.Id);
            _cardsHost.Children.Add(slot.Card);
            ApplySlotVisual(slot, loading: !isOnDemand);
        }
    }

    private void BuildCardElement(CardSlot slot)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 7)
        };
        if (slot.IsPrimary)
        {
            card.SetResourceReference(Border.BorderBrushProperty, "BrandBlue");
            card.SetResourceReference(Border.BackgroundProperty, "CardBg");
        }
        else
        {
            card.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
            card.SetResourceReference(Border.BackgroundProperty, "CardBg");
        }

        var root = new StackPanel();

        // 标题行：12px 左右内边距，提供商 + 模型 + 耗时 + 主译文 严格垂直居中对齐
        var headerBorder = new Border
        {
            Padding = new Thickness(12, 8, 10, 8),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = BrandIcons.Create(slot.Kind, slot.ProviderPresetId, 14);
        icon.Margin = new Thickness(0, 0, 7, 0);
        leftPanel.Children.Add(icon);

        var nameText = new TextBlock
        {
            Text = slot.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        leftPanel.Children.Add(nameText);

        var metaText = new TextBlock
        {
            Text = slot.ModelName,
            FontSize = 11.5,
            FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 7, 0)
        };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        slot.MetaText = metaText;
        leftPanel.Children.Add(metaText);

        if (slot.IsPrimary)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(Border.BackgroundProperty, "BrandBlueSoft");
            var badgeTxt = new TextBlock
            {
                Text = Loc.L(_host, "主译文", "Primary"),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            badgeTxt.SetResourceReference(TextBlock.ForegroundProperty, "BrandBlue");
            badge.Child = badgeTxt;
            leftPanel.Children.Add(badge);
        }

        Grid.SetColumn(leftPanel, 0);
        headerGrid.Children.Add(leftPanel);

        var rightPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        slot.RetryBtn = CreateMiniIconButton(GeoRetry, Loc.L(_host, "重试", "Retry"), () => _ = TriggerSingleEngineAsync(slot));
        slot.RetryBtn.Visibility = Visibility.Collapsed;
        rightPanel.Children.Add(slot.RetryBtn);

        slot.CopyBtn = PluginUi.IconButton("GeoCopy", Loc.L(_host, "复制译文", "Copy"), () =>
        {
            if (!string.IsNullOrEmpty(slot.TranslationText))
            {
                try { Clipboard.SetText(slot.TranslationText); } catch { }
                _status.Text = Loc.L(_host, $"已复制 {slot.DisplayName} 译文", $"Copied {slot.DisplayName}");
            }
        });
        slot.CopyBtn.Width = 24;
        slot.CopyBtn.Height = 24;
        rightPanel.Children.Add(slot.CopyBtn);

        slot.CollapseGlyph = CreateMiniPath(slot.Collapsed ? GeoChevronDown : GeoChevronUp);
        slot.CollapseBtn = new Button
        {
            Width = 24,
            Height = 24,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = Loc.L(_host, "展开 / 折叠", "Expand / Collapse"),
            Content = slot.CollapseGlyph,
            Template = ParseMiniIconTemplate()
        };
        slot.CollapseBtn.Click += (_, _) => OnCardHeaderClicked(slot);
        rightPanel.Children.Add(slot.CollapseBtn);

        Grid.SetColumn(rightPanel, 1);
        headerGrid.Children.Add(rightPanel);

        headerBorder.Child = headerGrid;
        headerBorder.MouseLeftButtonUp += (_, e) =>
        {
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) != null) return;
            OnCardHeaderClicked(slot);
        };
        slot.HeaderBorder = headerBorder;
        root.Children.Add(headerBorder);

        // 正文区：12px 贴齐左边缘（去掉多余 26px 空白）
        var bodyStack = new StackPanel();
        slot.StateText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        slot.StateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        bodyStack.Children.Add(slot.StateText);

        slot.BodyText = new TextBox
        {
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
            Padding = new Thickness(0),
            Visibility = Visibility.Collapsed
        };
        slot.BodyText.SetResourceReference(Control.ForegroundProperty, "TextMain");
        bodyStack.Children.Add(slot.BodyText);

        slot.BodyWrap = new Border
        {
            Padding = new Thickness(12, 2, 12, 11),
            Child = bodyStack
        };
        root.Children.Add(slot.BodyWrap);

        card.Child = root;
        slot.Card = card;
    }

    private void OnCardHeaderClicked(CardSlot slot)
    {
        if (slot.IsOnDemand && !slot.Triggered)
        {
            _ = TriggerSingleEngineAsync(slot);
            return;
        }
        slot.Collapsed = !slot.Collapsed;
        ApplySlotVisual(slot);
    }

    private void ApplyResultToSlot(ProviderTranslation item)
    {
        string id = item.EngineId ?? "";
        if (!_slots.TryGetValue(id, out CardSlot? slot))
        {
            slot = _slots.Values.FirstOrDefault(s => string.Equals(s.DisplayName, item.DisplayName, StringComparison.OrdinalIgnoreCase));
        }
        if (slot == null) return;

        slot.Triggered = true;
        slot.Success = item.Success;
        slot.ElapsedMs = item.ElapsedMs;
        slot.TranslationText = item.Text ?? "";
        slot.ErrorText = item.Error ?? "";
        ApplySlotVisual(slot);
    }

    private void ApplySlotVisual(CardSlot slot, bool loading = false)
    {
        // 更新元数据（模型名 · 耗时）
        string modelPart = string.IsNullOrWhiteSpace(slot.ModelName) ? "" : slot.ModelName;
        if (slot.Success && slot.ElapsedMs > 0)
        {
            slot.MetaText.Text = string.IsNullOrEmpty(modelPart) ? $"{slot.ElapsedMs}ms" : $"{modelPart} · {slot.ElapsedMs}ms";
        }
        else
        {
            slot.MetaText.Text = modelPart;
        }

        // 未触发的「点开再译」卡片：仅显示右侧折叠箭头，不显示「点击翻译 →」文案
        if (slot.IsOnDemand && !slot.Triggered)
        {
            slot.CopyBtn.Visibility = Visibility.Collapsed;
            slot.RetryBtn.Visibility = Visibility.Collapsed;
            slot.BodyWrap.Visibility = Visibility.Collapsed;
            slot.CollapseGlyph.Data = Geometry.Parse(GeoChevronDown);
            slot.Card.Opacity = 0.85;
            return;
        }

        slot.Card.Opacity = 1.0;
        slot.CollapseGlyph.Data = Geometry.Parse(slot.Collapsed ? GeoChevronDown : GeoChevronUp);
        slot.CopyBtn.Visibility = slot.Success ? Visibility.Visible : Visibility.Collapsed;
        slot.RetryBtn.Visibility = (!loading && !slot.Success && !string.IsNullOrEmpty(slot.ErrorText)) ? Visibility.Visible : Visibility.Collapsed;

        if (slot.Collapsed)
        {
            slot.BodyWrap.Visibility = Visibility.Collapsed;
            return;
        }

        slot.BodyWrap.Visibility = Visibility.Visible;
        if (loading)
        {
            slot.StateText.Text = Loc.L(_host, "正在翻译...", "Translating...");
            slot.StateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            slot.StateText.Visibility = Visibility.Visible;
            slot.BodyText.Visibility = Visibility.Collapsed;
        }
        else if (slot.Success)
        {
            slot.StateText.Visibility = Visibility.Collapsed;
            slot.BodyText.Text = slot.TranslationText;
            slot.BodyText.Visibility = Visibility.Visible;
        }
        else
        {
            slot.StateText.Text = string.IsNullOrWhiteSpace(slot.ErrorText) ? Loc.L(_host, "翻译失败", "Failed") : slot.ErrorText;
            slot.StateText.Foreground = new SolidColorBrush(Color.FromRgb(196, 43, 28));
            slot.StateText.Visibility = Visibility.Visible;
            slot.BodyText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateFooterStatus()
    {
        int total = _orderedIds.Count;
        int done = _slots.Values.Count(s => s.Success);
        _status.Text = Loc.L(_host, $"{done}/{total} 已译 · Ctrl+Enter 复制主译文", $"{done}/{total} translated · Ctrl+Enter copies primary");
    }

    // ───────────────────────────── 事件与快捷键 ─────────────────────────────

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        _input.Focus();
        if (!string.IsNullOrWhiteSpace(_input.Text))
        {
            _ = TranslateAllAsync(force: true);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _debounce.Stop();
        _cts?.Cancel();
        _cts?.Dispose();
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        UpdateCounters();
        if (!_loaded) return;
        PopulateLanguages();
        _debounce.Stop();
        _debounce.Start();
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounce.Stop();
        _ = TranslateAllAsync(force: false);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                CopyPrimaryAndClose();
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.None && _input.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                _ = TranslateAllAsync(force: true);
            }
        }
    }

    private void CopyPrimaryAndClose()
    {
        string? primaryText = _orderedIds
            .Select(id => _slots.TryGetValue(id, out CardSlot? s) ? s : null)
            .Where(s => s != null && s.Success && !string.IsNullOrWhiteSpace(s.TranslationText))
            .Select(s => s!.TranslationText)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(primaryText))
        {
            try { Clipboard.SetText(primaryText); } catch { }
        }
        Close();
    }

    private void TogglePin()
    {
        Topmost = !Topmost;
        UpdatePinVisual();
    }

    private void UpdatePinVisual()
    {
        if (_pinBtn == null) return;
        if (Topmost)
        {
            _pinBtn.SetResourceReference(Control.BackgroundProperty, "BrandBlueSoft");
            _pinBtn.SetResourceReference(Control.ForegroundProperty, "BrandBlue");
        }
        else
        {
            _pinBtn.Background = Brushes.Transparent;
            _pinBtn.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        }
    }

    private void UpdatePlaceholder()
    {
        _placeholder.Visibility = string.IsNullOrEmpty(_input.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCounters()
    {
        int len = (_input.Text ?? "").Length;
        _countText.Text = Loc.L(_host, $"{len} 字", $"{len} chars");
    }

    // ───────────────────────────── 工具方法 ─────────────────────────────

    private static Button CreateMiniIconButton(string geom, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Width = 24,
            Height = 24,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip,
            Content = CreateMiniPath(geom),
            Template = ParseMiniIconTemplate()
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Path CreateMiniPath(string geom)
    {
        var p = new Path
        {
            Data = Geometry.Parse(geom),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        p.SetResourceReference(Shape.StrokeProperty, "TextSecondary");
        return p;
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            return new SolidColorBrush(c);
        }
        catch
        {
            return new SolidColorBrush(Color.FromRgb(0, 103, 192));
        }
    }

    private static ControlTemplate ParseTextBoxTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""TextBox"">
  <Border x:Name=""frame"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""6"">
    <ScrollViewer x:Name=""PART_ContentHost"" VerticalScrollBarVisibility=""Auto"" HorizontalScrollBarVisibility=""Disabled""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsKeyboardFocusWithin"" Value=""True"">
      <Setter TargetName=""frame"" Property=""BorderBrush"" Value=""{DynamicResource BrandBlue}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseMiniIconTemplate()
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
}