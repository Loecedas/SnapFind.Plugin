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

    private IDisposable? _languageSubscription;
    private CancellationTokenSource? _cts;
    private string? _translatedText;
    private IReadOnlyList<ProviderTranslation> _results = Array.Empty<ProviderTranslation>();
    private string? _activeEngineId;

    public InlineTranslationPanel(IHostServices host, WpfTextBox source, Func<PluginConfig> config, Action<string> openInWindow)
    {        _host = host;
        _source = source;
        _config = config;
        _openInWindow = openInWindow;

        Padding = new Thickness(0);
        Background = Brushes.Transparent;

        // 根容器用 Grid（Auto / Auto / Auto），确保 DesiredSize.Height 始终反映真实自然高度，
        // 交由宿主 ResultWindow.GrowWindowForPanel() 准确测量并撑大窗口，避免底部被截断。
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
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
        _rows.VerticalAlignment = VerticalAlignment.Top;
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
            if (!IsVisible) return;
            string current = CurrentText().Trim();
            if (string.IsNullOrEmpty(current)) return;
            if (string.Equals(current, _translatedText, StringComparison.Ordinal) && HasAnySuccess()) return;
            _ = TranslateAsync();
        };

        _languageSubscription = _host.OnLanguageChanged(_ => RefreshTexts());
        Unloaded += (_, _) => Detach();
    }

    public void Detach()
    {
        _cts?.Cancel();        _cts = null;
        _languageSubscription?.Dispose();
        _languageSubscription = null;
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
        config.EnsureNormalized(_host);
        if (!config.HasAnyActiveEngine() && !scriptTarget)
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

        TranslationRequest request = config.BuildWindowRequest(_host, text, Languages.AutoCode, SelectedTargetCode(), autoOnly: true);

        try
        {
            IReadOnlyList<ProviderTranslation> results = await TranslationService.RunAsync(request, cts.Token);
            if (cts.IsCancellationRequested) return;

            _results = results;
            _activeEngineId = (results.FirstOrDefault(r => r.Success && r.Kind == TranslationProviderKind.CustomAi)
                              ?? results.FirstOrDefault(r => r.Success && r.Kind == TranslationProviderKind.Bilibili)
                              ?? results.FirstOrDefault(r => r.Success))?.EngineId;
            RenderRows();
            ReportStatus();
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
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        _rows.Height = double.NaN;
        // 卡片正文已经写了「翻译中…」，状态行不再重复同一句话；直接折叠避免占位留白。
        _status.Text = "";
        _status.Visibility = Visibility.Collapsed;

        var card = PluginUi.Card();
        card.VerticalAlignment = VerticalAlignment.Top;
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        FrameworkElement name = PluginUi.Text(Loc.L(_host, "翻译中…", "Translating…"), 12, "TextMuted", wrap: false);
        head.Children.Add(name);
        stack.Children.Add(head);
        card.Child = stack;
        _rows.Children.Add(card);
    }

    private void ShowMessage(string title, string message)
    {
        // 同样要清掉行定义，否则会在警告卡下面留一块空白（原因见 ShowLoading 里的注释）。
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        _rows.Height = double.NaN;
        _results = Array.Empty<ProviderTranslation>();
        _activeEngineId = null;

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
    }

    /// <summary>
    /// 结果区：按内容自然高度叠加；只有当前引擎的正文在超过 260px 时在自身滚动条里滚，
    /// 面板本身始终上报真实 DesiredSize，交由宿主 ResultWindow.GrowWindowForPanel() 撑开窗口。
    /// </summary>
    private void RenderRows()
    {
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();

        if (_results.Count == 0)
        {
            ShowMessage(Loc.L(_host, "没有返回结果", "No result"), "");
            return;
        }

        _rows.Height = double.NaN;

        for (int i = 0; i < _results.Count; i++)
        {
            ProviderTranslation result = _results[i];
            bool active = result.Success && string.Equals(result.EngineId, _activeEngineId, StringComparison.Ordinal);

            _rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            FrameworkElement card = ResultRow(result, active);
            card.Margin = new Thickness(0, 0, 0, 5);
            Grid.SetRow(card, i);
            _rows.Children.Add(card);
        }

        _copyButton.IsEnabled = HasAnySuccess();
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

        head.Children.Add(BrandIcons.Create(result.Kind, result.ProviderPresetId, 14));

        FrameworkElement name = PluginUi.Text(
            result.Kind == TranslationProviderKind.CustomAi && !string.IsNullOrWhiteSpace(result.DisplayName)
                ? result.DisplayName
                : ShortName(result.Kind),
            12, result.Success ? "TextMain" : "WarningInk", FontWeights.SemiBold, wrap: false);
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
            if (!result.Success || string.Equals(_activeEngineId, result.EngineId, StringComparison.Ordinal)) return;
            _activeEngineId = result.EngineId;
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
                MaxHeight = 260,
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(0, 0, 2, 0)
            };
            ScrollViewer.SetPanningMode(scroll, PanningMode.VerticalOnly);

            Grid.SetRow(scroll, 1);
            layout.Children.Add(scroll);
        }

        card.Child = layout;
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
        ProviderTranslation? current = _results.FirstOrDefault(r => r.Success && string.Equals(r.EngineId, _activeEngineId, StringComparison.Ordinal))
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
        TranslationProviderKind.CustomAi => _config().GetEffectiveAiShortName(_host),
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