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

public sealed partial class SettingsPanel : UserControl
{
    private void BuildProviderDetailPage(AiProviderAccount? acc)
    {
        if (acc == null)
        {
            Navigate(PageKind.Engines);
            return;
        }

        var card = CreateCardGroup();
        var stack = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };

        // 1) 自定义显示名称
        if (acc.IsCustom)
        {
            stack.Children.Add(FieldLabel(Loc.L(_host, "显示名称", "Display Name")));
            var nameBox = CreateTextInput(acc.DisplayName, Loc.L(_host, "如：公司中转站", "e.g., Internal Gateway"), mono: false);
            nameBox.Margin = new Thickness(0, 4, 0, 12);
            nameBox.TextChanged += (_, _) =>
            {
                acc.DisplayName = nameBox.Text;
                SaveAndSync();
            };
            stack.Children.Add(nameBox);
        }

        // 2) API 地址
        stack.Children.Add(FieldLabel(Loc.L(_host, "API 地址", "API Base URL")));
        var urlBox = CreateTextInput(acc.BaseUrl, "https://api.example.com/v1", mono: true);
        urlBox.Margin = new Thickness(0, 4, 0, 12);
        urlBox.TextChanged += (_, _) =>
        {
            acc.BaseUrl = urlBox.Text.Trim();
            SaveAndSync();
            ScheduleAutoFetch(acc);
        };
        stack.Children.Add(urlBox);

        // 3) API Key + 状态 + 双态小眼睛
        var keyHead = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        keyHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(FieldLabel("API Key"), 0);
        keyHead.Children.Add(FieldLabel("API Key"));

        var statusTxt = new TextBlock
        {
            Text = _detailStatusText,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_detailStatusIsError) statusTxt.Foreground = new SolidColorBrush(Color.FromRgb(196, 43, 28));
        else statusTxt.Foreground = new SolidColorBrush(Color.FromRgb(15, 123, 15));
        Grid.SetColumn(statusTxt, 1);
        keyHead.Children.Add(statusTxt);
        stack.Children.Add(keyHead);

        bool showKey = _showKeyMap.TryGetValue(acc.Uid, out bool sk) && sk;
        string currentPlain = acc.GetDecryptedApiKey();

        var keyWrap = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        if (showKey)
        {
            var plainBox = CreateTextInput(currentPlain, Loc.L(_host, "sk-...（填完地址与 Key 后自动拉取模型）", "sk-... (auto-fetches /models)"), mono: true);
            plainBox.Padding = new Thickness(10, 0, 34, 0);
            plainBox.TextChanged += (_, _) =>
            {
                acc.SetApiKey(plainBox.Text.Trim());
                SaveAndSync();
                ScheduleAutoFetch(acc);
            };
            keyWrap.Children.Add(plainBox);
        }
        else
        {
            var pwdBox = new PasswordBox
            {
                Password = currentPlain,
                Height = 32,
                Padding = new Thickness(10, 0, 34, 0),
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center,
                BorderThickness = new Thickness(1),
                Template = ParsePasswordBoxTemplate()
            };
            pwdBox.SetResourceReference(Control.BackgroundProperty, "ThemeInputBg");
            pwdBox.SetResourceReference(Control.ForegroundProperty, "ThemeInputFg");
            pwdBox.SetResourceReference(Control.BorderBrushProperty, "ThemeInputBorder");
            pwdBox.PasswordChanged += (_, _) =>
            {
                acc.SetApiKey(pwdBox.Password.Trim());
                SaveAndSync();
                ScheduleAutoFetch(acc);
            };
            keyWrap.Children.Add(pwdBox);
        }

        var eyeBtn = CreateIconButton(showKey ? GeoEyeOn : GeoEyeOff, showKey ? Loc.L(_host, "隐藏密钥", "Hide key") : Loc.L(_host, "显示密钥", "Show key"), () =>
        {
            _showKeyMap[acc.Uid] = !showKey;
            RenderCurrentPage();
        });
        eyeBtn.HorizontalAlignment = HorizontalAlignment.Right;
        eyeBtn.Margin = new Thickness(0, 0, 3, 0);
        keyWrap.Children.Add(eyeBtn);
        stack.Children.Add(keyWrap);

        // 4) 已添加模型（仅显示用户主动添加的模型，横向 WrapPanel 流式标签 + × 移除） + 右上角「获取模型」
        var modelsHead = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        modelsHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelsHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mhLbl = FieldLabel(Loc.L(_host, "已添加模型", "Added Models"));
        mhLbl.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(mhLbl, 0);
        modelsHead.Children.Add(mhLbl);

        var fetchBtn = CreateSmallOutlineButton(
            _pickerLoading ? Loc.L(_host, "正在获取...", "Fetching...") : Loc.L(_host, "获取模型", "Fetch Models"),
            () => _ = FetchModelsAsync(acc, silent: false));
        fetchBtn.IsEnabled = !_pickerLoading;
        Grid.SetColumn(fetchBtn, 1);
        modelsHead.Children.Add(fetchBtn);
        stack.Children.Add(modelsHead);

        List<TranslationEngineItem> added = _config.Engines
            .Where(e => string.Equals(e.ProviderUid, acc.Uid, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var addedSet = new HashSet<string>(added.Select(e => e.Model), StringComparer.OrdinalIgnoreCase);

        if (added.Count == 0)
        {
            var emptyBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };
            emptyBorder.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
            var et = new TextBlock
            {
                Text = Loc.L(_host, "尚未添加模型，请点击右上角「获取模型」选择或下方手动输入", "No models added yet. Click Fetch Models or enter manually below."),
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            et.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            emptyBorder.Child = et;
            stack.Children.Add(emptyBorder);
        }
        else
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (TranslationEngineItem eng in added)
            {
                wrap.Children.Add(CreateAddedModelTag(eng.Model, () =>
                {
                    _config.Engines.RemoveAll(x => string.Equals(x.Id, eng.Id, StringComparison.OrdinalIgnoreCase));
                    SaveAndSync();
                    RenderCurrentPage();
                }));
            }
            stack.Children.Add(wrap);
        }

        // 5) 远程模型拾取器面板（点击「获取模型」或自动拉取成功后展开，带搜索框 + 滚动列表）
        if (_pickerOpen)
        {
            stack.Children.Add(BuildModelPickerPanel(acc, addedSet));
        }

        // 6) 手动输入模型 ID
        var manualRow = new Grid { Margin = new Thickness(0, 4, 0, 14) };
        manualRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        manualRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var manualInput = CreateTextInput("", Loc.L(_host, "手动输入模型 ID 回车添加", "Enter model ID and press Enter"), mono: true);
        manualInput.Height = 28;
        manualInput.Margin = new Thickness(0, 0, 6, 0);

        void AddManual()
        {
            string m = manualInput.Text.Trim();
            if (string.IsNullOrEmpty(m)) return;
            ToggleModelForProvider(acc, m, forceAdd: true);
        }

        manualInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; AddManual(); }
        };
        Grid.SetColumn(manualInput, 0);
        manualRow.Children.Add(manualInput);

        var addManualBtn = CreateSmallOutlineButton(Loc.L(_host, "添加", "Add"), AddManual);
        Grid.SetColumn(addManualBtn, 1);
        manualRow.Children.Add(addManualBtn);
        stack.Children.Add(manualRow);

        // 7) 底部操作行：移除此服务商 + 测试接口连通性
        var bottomSep = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 10, 0, 0)
        };
        bottomSep.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var footGrid = new Grid();
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var removeBtn = CreateSmallGhostButton(Loc.L(_host, "移除此服务商", "Remove Provider"), () =>
        {
            _config.AiProvidersList.RemoveAll(p => string.Equals(p.Uid, acc.Uid, StringComparison.OrdinalIgnoreCase));
            _config.Engines.RemoveAll(e => string.Equals(e.ProviderUid, acc.Uid, StringComparison.OrdinalIgnoreCase));
            SaveAndSync();
            _pickerOpen = false;
            Navigate(PageKind.Engines);
        });
        removeBtn.Foreground = new SolidColorBrush(Color.FromRgb(196, 43, 28));
        removeBtn.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(removeBtn, 0);
        footGrid.Children.Add(removeBtn);

        var testBtn = CreateSmallOutlineButton(Loc.L(_host, "测试接口连通性", "Test Connection"), () => _ = TestConnectionAsync(acc));
        Grid.SetColumn(testBtn, 1);
        footGrid.Children.Add(testBtn);

        bottomSep.Child = footGrid;
        stack.Children.Add(bottomSep);

        card.Child = stack;
        _bodyStack.Children.Add(card);
    }

    private Border BuildModelPickerPanel(AiProviderAccount acc, HashSet<string> addedSet)
    {
        var panel = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8)
        };
        panel.SetResourceReference(Border.BackgroundProperty, "CardBg");
        panel.SetResourceReference(Border.BorderBrushProperty, "ThemeInputBorder");

        var root = new StackPanel();
        // 按内框圆角裁切内容容器，防止顶部 head 背景直角溢出外层圆角边框
        root.SizeChanged += (_, _) =>
        {
            if (root.ActualWidth > 0 && root.ActualHeight > 0)
            {
                root.Clip = new RectangleGeometry(new Rect(0, 0, root.ActualWidth, root.ActualHeight), 6, 6);
            }
        };

        // 顶部搜索栏 + 收起
        var head = new Border
        {
            Padding = new Thickness(8, 7, 8, 7),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        head.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");
        head.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var headGrid = new Grid();
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchBox = CreateTextInput(_pickerSearch, Loc.L(_host, "搜索从 /models 获取的模型 ID...", "Filter fetched /models..."), mono: false);
        searchBox.Height = 26;
        searchBox.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(searchBox, 0);
        headGrid.Children.Add(searchBox);

        var closeBtn = CreateSmallGhostButton(Loc.L(_host, "收起", "Hide"), () =>
        {
            _pickerOpen = false;
            RenderCurrentPage();
        });
        Grid.SetColumn(closeBtn, 1);
        headGrid.Children.Add(closeBtn);
        head.Child = headGrid;
        root.Children.Add(head);

        var listHost = new StackPanel();
        var scroll = new ScrollViewer
        {
            MaxHeight = 176,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listHost
        };
        root.Children.Add(scroll);

        void PopulateList(string query)
        {
            listHost.Children.Clear();
            string q = (query ?? "").Trim();
            List<string> items = (acc.CachedModels ?? new List<string>())
                .Where(m => string.IsNullOrEmpty(q) || m.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (items.Count == 0)
            {
                listHost.Children.Add(EmptyHintText(Loc.L(_host, "没有匹配的模型", "No matching models")));
                return;
            }

            for (int i = 0; i < items.Count; i++)
            {
                string modelId = items[i];
                bool isAdded = addedSet.Contains(modelId);
                var row = new Border
                {
                    Padding = new Thickness(10, 6, 10, 6),
                    BorderThickness = new Thickness(0, 0, 0, i < items.Count - 1 ? 1 : 0)
                };
                row.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var txt = new TextBlock
                {
                    Text = modelId,
                    FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                txt.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
                Grid.SetColumn(txt, 0);
                g.Children.Add(txt);

                Button actBtn = isAdded
                    ? CreateSmallOutlineButton(Loc.L(_host, "已添加", "Added"), () => ToggleModelForProvider(acc, modelId, forceAdd: false))
                    : CreatePrimarySmallButton(Loc.L(_host, "添加", "Add"), _ => ToggleModelForProvider(acc, modelId, forceAdd: true));
                actBtn.Height = 23;
                Grid.SetColumn(actBtn, 1);
                g.Children.Add(actBtn);

                row.Child = g;
                listHost.Children.Add(row);
            }
        }

        searchBox.TextChanged += (_, _) =>
        {
            _pickerSearch = searchBox.Text;
            PopulateList(_pickerSearch);
        };
        PopulateList(_pickerSearch);

        panel.Child = root;
        return panel;
    }

    private void ToggleModelForProvider(AiProviderAccount acc, string modelId, bool forceAdd)
    {
        string engId = $"ai:{acc.Uid}:{modelId}";
        int existing = _config.Engines.FindIndex(e => string.Equals(e.Id, engId, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0 && !forceAdd)
        {
            _config.Engines.RemoveAt(existing);
        }
        else if (existing < 0)
        {
            _config.Engines.Add(new TranslationEngineItem
            {
                Id = engId,
                Kind = TranslationProviderKind.CustomAi,
                ProviderUid = acc.Uid,
                Model = modelId,
                Trigger = "auto",
                InWindow = true,
                InBubble = false
            });
        }
        SaveAndSync();
        RenderCurrentPage();
    }

    private void ScheduleAutoFetch(AiProviderAccount acc)
    {
        _autoFetchDebounce.Stop();
        string url = (acc.BaseUrl ?? "").Trim();
        string key = acc.GetDecryptedApiKey().Trim();
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || key.Length < 6) return;
        _pendingAutoFetch = () => _ = FetchModelsAsync(acc, silent: true);
        _autoFetchDebounce.Start();
    }

    private async Task FetchModelsAsync(AiProviderAccount acc, bool silent)
    {
        if (string.IsNullOrWhiteSpace(acc.BaseUrl))
        {
            if (!silent)
            {
                _detailStatusIsError = true;
                _detailStatusText = Loc.L(_host, "请先填写 API 地址", "Enter API Base URL first");
                RenderCurrentPage();
            }
            return;
        }

        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _fetchCts = new CancellationTokenSource();
        CancellationToken ct = _fetchCts.Token;

        _pickerLoading = true;
        _detailStatusIsError = false;
        _detailStatusText = Loc.L(_host, "正在拉取 /models...", "Fetching /models...");
        RenderCurrentPage();

        try
        {
            var result = await AiProviders.FetchModelsAsync(acc.BaseUrl, acc.GetDecryptedApiKey(), ct);
            if (ct.IsCancellationRequested) return;
            _pickerLoading = false;
            if (result.Success && result.Models.Count > 0)
            {
                acc.CachedModels = result.Models.ToList();
                _pickerOpen = true;
                _detailStatusIsError = false;
                _detailStatusText = Loc.L(_host, $"已获取 {result.Models.Count} 个模型", $"Fetched {result.Models.Count} models");
                SaveAndSync();
            }
            else
            {
                _detailStatusIsError = true;
                _detailStatusText = string.IsNullOrWhiteSpace(result.Error)
                    ? Loc.L(_host, "未拉取到模型，可手动输入模型 ID", "No models returned; enter manually")
                    : result.Error;
            }
            RenderCurrentPage();
        }
        catch (OperationCanceledException)
        {
            _pickerLoading = false;
        }
        catch (Exception ex)
        {
            _pickerLoading = false;
            _detailStatusIsError = true;
            _detailStatusText = ex.Message;
            RenderCurrentPage();
        }
    }

    private async Task TestConnectionAsync(AiProviderAccount acc)
    {
        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = new CancellationTokenSource();
        CancellationToken ct = _testCts.Token;

        string? testModel = _config.Engines
            .FirstOrDefault(e => string.Equals(e.ProviderUid, acc.Uid, StringComparison.OrdinalIgnoreCase))?.Model
            ?? acc.CachedModels.FirstOrDefault();

        _detailStatusIsError = false;
        _detailStatusText = Loc.L(_host, "正在测试连通性...", "Testing...");
        RenderCurrentPage();

        try
        {
            var res = await AiProviders.TestConnectionAsync(acc.BaseUrl, acc.GetDecryptedApiKey(), testModel ?? "", _config.AiSystemPrompt, ct);
            if (ct.IsCancellationRequested) return;
            _detailStatusIsError = !res.Success;
            _detailStatusText = res.Success
                ? Loc.L(_host, $"已连通 · {res.ElapsedMs}ms", $"Connected · {res.ElapsedMs}ms")
                : (string.IsNullOrWhiteSpace(res.Detail) ? Loc.L(_host, "连接失败", "Connection failed") : res.Detail);
            RenderCurrentPage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _detailStatusIsError = true;
            _detailStatusText = ex.Message;
            RenderCurrentPage();
        }
    }

    // ───────────────────────────── UI 控件构建器 ─────────────────────────────

    private FrameworkElement SectionHeader(string title, string? hint = null, double topMargin = 14)
    {
        var g = new Grid { Margin = new Thickness(0, topMargin, 0, 7) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var t = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Grid.SetColumn(t, 0);
        g.Children.Add(t);

        if (!string.IsNullOrEmpty(hint))
        {
            var h = new TextBlock { Text = hint, FontSize = 11.5 };
            h.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            Grid.SetColumn(h, 1);
            g.Children.Add(h);
        }
        return g;
    }

    private static Border CreateCardGroup()
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1)
        };
        b.SetResourceReference(Border.BackgroundProperty, "CardBg");
        b.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
        // 仅当子容器紧贴卡片内缘（无 Margin）时做圆角裁切，防止内部悬停行溢出，同时避免误切带 Margin 的表单角落控件
        b.SizeChanged += (_, _) =>
        {
            if (b.Child is FrameworkElement child && child.Margin == new Thickness(0) && child.ActualWidth > 0 && child.ActualHeight > 0)
            {
                child.Clip = new RectangleGeometry(new Rect(0, 0, child.ActualWidth, child.ActualHeight), 7, 7);
            }
        };
        return b;
    }

    private Border CreateNavRow(string title, string desc, string actionText, Action onClick, bool hasBottomBorder)
    {
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var lbl = new TextBlock { Text = actionText, FontSize = 12, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        right.Children.Add(lbl);
        right.Children.Add(CreateVectorPath(GeoChevronRight, 13, "TextMuted"));

        Border row = CreateSettingRow(title, desc, right, hasBottomBorder);
        row.Cursor = Cursors.Hand;
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, _) => onClick();
        return row;
    }

    private static Border CreateSettingRow(string title, string desc, FrameworkElement rightControl, bool hasBottomBorder)
    {
        var row = new Border
        {
            Padding = new Thickness(14, 11, 14, 11),
            BorderThickness = new Thickness(0, 0, 0, hasBottomBorder ? 1 : 0),
            Background = Brushes.Transparent
        };
        row.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var t = new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.Medium };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        left.Children.Add(t);

        if (!string.IsNullOrEmpty(desc))
        {
            var d = new TextBlock { Text = desc, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            d.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            left.Children.Add(d);
        }

        Grid.SetColumn(left, 0);
        g.Children.Add(left);

        rightControl.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rightControl, 1);
        g.Children.Add(rightControl);

        row.Child = g;
        return row;
    }

    private FrameworkElement CreateGearSlot(TranslationEngineItem eng)
    {
        var slot = new Grid { Width = 24, Height = 28, Margin = new Thickness(4, 0, 4, 0) };
        if (eng.Kind == TranslationProviderKind.CustomAi)
        {
            var gear = CreateIconButton(GeoGear, Loc.L(_host, "配置该服务商 Key 与模型", "Configure provider & models"), () =>
            {
                _selectedProviderUid = eng.ProviderUid;
                _pickerOpen = false;
                _pickerSearch = "";
                _detailStatusText = "";
                Navigate(PageKind.ProviderDetail);
            });
            slot.Children.Add(gear);
        }
        return slot;
    }

    private Button CreateTriggerFlatButton(bool isAuto, Action onToggle)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var icon = CreateVectorPath(isAuto ? GeoBolt : GeoClick, 11, isAuto ? "BrandBlue" : "TextSecondary");
        icon.Margin = new Thickness(0, 0, 4, 0);
        sp.Children.Add(icon);

        var txt = new TextBlock
        {
            Text = isAuto ? Loc.L(_host, "自动", "Auto") : Loc.L(_host, "点开再译", "On-click"),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        txt.SetResourceReference(TextBlock.ForegroundProperty, isAuto ? "BrandBlue" : "TextSecondary");
        sp.Children.Add(txt);

        var btn = new Button
        {
            Width = 72,
            Height = 24,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = Loc.L(_host, "点击切换：自动翻译 / 点开再译", "Click to toggle Auto / On-demand"),
            Content = sp,
            Template = ParseFlatRectButtonTemplate()
        };
        if (isAuto)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "BrandBlueSoft");
            btn.SetResourceReference(Control.BorderBrushProperty, "BrandBlue");
        }
        else
        {
            btn.SetResourceReference(Control.BackgroundProperty, "ThemeHoverBg");
            btn.SetResourceReference(Control.BorderBrushProperty, "ThemeInputBorder");
        }
        btn.Click += (_, _) => onToggle();
        return btn;
    }

    private ComboBox CreateBilibiliModelCombo()
    {
        var combo = new ComboBox
        {
            Height = 23,
            FontSize = 11,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        PluginStyles.ApplyComboBox(combo);
        combo.Items.Add(new ComboBoxItem { Tag = "Index-Translate-2B", Content = Loc.L(_host, "2B 轻量", "2B Fast") });
        combo.Items.Add(new ComboBoxItem { Tag = "Index-Translate-9B", Content = Loc.L(_host, "9B 均衡", "9B Balanced") });
        combo.Items.Add(new ComboBoxItem { Tag = "Index-Translate-35B-A3B", Content = Loc.L(_host, "35B-A3B 旗舰", "35B-A3B Pro") });

        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, _config.BilibiliModel, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                break;
            }
        }
        if (combo.SelectedIndex < 0) combo.SelectedIndex = 1;

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem ci && ci.Tag is string m)
            {
                _config.BilibiliModel = m;
                SaveAndSync();
            }
        };
        return combo;
    }

    private Border CreateAddedModelTag(string modelId, Action onRemove)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var txt = new TextBlock
        {
            Text = modelId,
            FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        txt.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        sp.Children.Add(txt);

        var rmBtn = new Button
        {
            Content = "×",
            Width = 17,
            Height = 17,
            Padding = new Thickness(0),
            FontSize = 11.5,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = Loc.L(_host, "移除该模型", "Remove model"),
            Template = ParseGhostButtonTemplate()
        };
        rmBtn.SetResourceReference(Control.ForegroundProperty, "TextMuted");
        rmBtn.Click += (_, _) => onRemove();
        sp.Children.Add(rmBtn);

        var tag = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 3, 5, 3),
            Margin = new Thickness(0, 0, 6, 6),
            Child = sp
        };
        tag.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");
        tag.SetResourceReference(Border.BorderBrushProperty, "ThemeInputBorder");
        return tag;
    }

    private TextBox CreateHotkeyBox(string hotkeyId)
    {
        string current = _plugin.GetHotkeys().FirstOrDefault(h => string.Equals(h.Id, hotkeyId, StringComparison.OrdinalIgnoreCase))?.Gesture ?? "";
        var box = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(current) ? Loc.L(_host, "未绑定", "Not set") : current.Replace(",", " + ").Replace("Control", "Ctrl"),
            IsReadOnly = true,
            Width = 156,
            Height = 30,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
            Template = ParseTextBoxTemplate()
        };
        box.SetResourceReference(Control.BackgroundProperty, "ThemeInputBg");
        box.SetResourceReference(Control.ForegroundProperty, "ThemeInputFg");
        box.SetResourceReference(Control.BorderBrushProperty, "ThemeInputBorder");

        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Back || key == Key.Delete)
            {
                _plugin.ClearHotkey(hotkeyId);
                box.Text = Loc.L(_host, "未绑定", "Not set");
                return;
            }
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
                return;

            var parts = new List<string>();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Control");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (parts.Count == 0) return;
            parts.Add(key.ToString());

            string binding = string.Join(",", parts);
            _plugin.TryRebindHotkey(hotkeyId, binding);
            box.Text = string.Join(" + ", parts.Select(p => p == "Control" ? "Ctrl" : p));
        };
        return box;
    }

    private static TextBlock FieldLabel(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.Medium };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    private static TextBlock EmptyHintText(string text)
    {
        var t = new TextBlock
        {
            Text = text,
            FontSize = 12,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(14, 16, 14, 16)
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        return t;
    }

    private static TextBox CreateTextInput(string value, string placeholder, bool mono)
    {
        var tb = new TextBox
        {
            Text = value ?? "",
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = mono ? 12 : 12.5,
            BorderThickness = new Thickness(1),
            Tag = placeholder ?? "",
            ToolTip = placeholder,
            Template = ParseTextBoxTemplate()
        };
        if (mono) tb.FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI");
        tb.SetResourceReference(Control.BackgroundProperty, "ThemeInputBg");
        tb.SetResourceReference(Control.ForegroundProperty, "ThemeInputFg");
        tb.SetResourceReference(Control.BorderBrushProperty, "ThemeInputBorder");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "ThemeInputFg");
        return tb;
    }

    private static Button CreateSceneTabButton(string label, bool active, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Height = 26,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12.5,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Template = ParseGhostButtonTemplate(enableHover: !active)
        };
        if (active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "CardBg");
            btn.SetResourceReference(Control.ForegroundProperty, "BrandBlue");
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreatePrimarySmallButton(string text, Action<object?> onClick)
    {
        var hostStyle = Application.Current?.TryFindResource("PrimaryButton") as Style;
        var btn = new Button
        {
            Content = text,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Cursor = Cursors.Hand,
            Focusable = false,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        if (hostStyle != null)
        {
            btn.Style = hostStyle;
        }
        else
        {
            btn.Foreground = Brushes.White;
            btn.BorderThickness = new Thickness(0);
            btn.Template = ParsePrimaryButtonTemplate();
            btn.SetResourceReference(Control.BackgroundProperty, "BrandBlue");
        }
        btn.Click += (s, _) => onClick(s);
        return btn;
    }

    private static Button CreateSmallOutlineButton(string text, Action onClick)
    {
        var hostStyle = Application.Current?.TryFindResource("ModernButton") as Style;
        var btn = new Button
        {
            Content = text,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Cursor = Cursors.Hand,
            Focusable = false,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        if (hostStyle != null)
        {
            btn.Style = hostStyle;
        }
        else
        {
            btn.BorderThickness = new Thickness(1);
            btn.Template = ParseFlatRectButtonTemplate();
            btn.SetResourceReference(Control.BackgroundProperty, "CardBg");
            btn.SetResourceReference(Control.ForegroundProperty, "TextMain");
            btn.SetResourceReference(Control.BorderBrushProperty, "BorderLight");
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateSmallGhostButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            Template = ParseGhostButtonTemplate()
        };
        btn.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateIconButton(string geom, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Width = 26,
            Height = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip,
            Content = CreateVectorPath(geom, 14, "TextSecondary"),
            Template = ParseGhostButtonTemplate()
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Path CreateVectorPath(string geom, double size, string strokeKey)
    {
        var p = new Path
        {
            Data = Geometry.Parse(geom),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        p.SetResourceReference(Shape.StrokeProperty, strokeKey);
        return p;
    }

    private static CheckBox CreateFluentSwitch(bool isChecked, Action<bool> onChanged)
    {
        var cb = new CheckBox
        {
            IsChecked = isChecked,
            Cursor = Cursors.Hand,
            Focusable = false,
            Template = ParseSwitchTemplate()
        };
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return new SolidColorBrush(Color.FromRgb(0, 103, 192)); }
    }

    // ───────────────────────────── XamlReader 控件模板 ─────────────────────────────

    private static ControlTemplate ParseTextBoxTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""TextBox"">
  <Border x:Name=""frame"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""6"">
    <Grid>
      <ScrollViewer x:Name=""PART_ContentHost"" VerticalAlignment=""{TemplateBinding VerticalContentAlignment}""/>
      <TextBlock x:Name=""placeholder"" Text=""{TemplateBinding Tag}"" Foreground=""{DynamicResource TextMuted}"" FontSize=""{TemplateBinding FontSize}"" FontFamily=""{TemplateBinding FontFamily}"" Padding=""{TemplateBinding Padding}"" Margin=""2,0,0,0"" VerticalAlignment=""{TemplateBinding VerticalContentAlignment}"" IsHitTestVisible=""False"" TextTrimming=""CharacterEllipsis"" Visibility=""Collapsed""/>
    </Grid>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""Text"" Value="""">
      <Setter TargetName=""placeholder"" Property=""Visibility"" Value=""Visible""/>
    </Trigger>
    <Trigger Property=""IsKeyboardFocusWithin"" Value=""True"">
      <Setter TargetName=""frame"" Property=""BorderBrush"" Value=""{DynamicResource BrandBlue}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParsePasswordBoxTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""PasswordBox"">
  <Border x:Name=""frame"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""6"">
    <ScrollViewer x:Name=""PART_ContentHost"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsKeyboardFocusWithin"" Value=""True"">
      <Setter TargetName=""frame"" Property=""BorderBrush"" Value=""{DynamicResource BrandBlue}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseSwitchTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""CheckBox"">
  <Grid UseLayoutRounding=""True"" SnapsToDevicePixels=""True"" Width=""44"" Height=""22"">
    <Border x:Name=""track"" Width=""44"" Height=""22"" CornerRadius=""11"" BorderThickness=""1"" Background=""{DynamicResource InputBg}"" BorderBrush=""{DynamicResource BorderMedium}""/>
    <Canvas Width=""44"" Height=""22"" IsHitTestVisible=""False"">
      <Ellipse x:Name=""thumb"" Width=""14"" Height=""14"" Fill=""#4A4A4A"" Canvas.Left=""4"" Canvas.Top=""4""/>
    </Canvas>
  </Grid>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsChecked"" Value=""True"">
      <Setter TargetName=""track"" Property=""Background"" Value=""{DynamicResource BrandBlue}""/>
      <Setter TargetName=""track"" Property=""BorderBrush"" Value=""Transparent""/>
      <Setter TargetName=""track"" Property=""BorderThickness"" Value=""0""/>
      <Setter TargetName=""thumb"" Property=""Fill"" Value=""#FFFFFF""/>
      <Setter TargetName=""thumb"" Property=""Canvas.Left"" Value=""26""/>
    </Trigger>
    <Trigger Property=""IsEnabled"" Value=""False"">
      <Setter TargetName=""track"" Property=""Opacity"" Value=""0.4""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseFlatRectButtonTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Button"">
  <Grid UseLayoutRounding=""True"" SnapsToDevicePixels=""True"">
    <Border x:Name=""bgBorder"" Background=""{TemplateBinding Background}"" CornerRadius=""4""/>
    <Border x:Name=""bd"" Background=""Transparent"" BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""4"" Padding=""{TemplateBinding Padding}"">
      <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
    </Border>
  </Grid>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""bgBorder"" Property=""Background"" Value=""{DynamicResource SubtleNoteBg}""/>
      <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""#94A3B8""/>
    </Trigger>
    <Trigger Property=""IsPressed"" Value=""True"">
      <Setter TargetName=""bgBorder"" Property=""Background"" Value=""{DynamicResource BorderSubLight}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParsePrimaryButtonTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Button"">
  <Border x:Name=""bd"" UseLayoutRounding=""True"" SnapsToDevicePixels=""True"" Background=""{TemplateBinding Background}"" CornerRadius=""4"" Padding=""{TemplateBinding Padding}"">
    <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""bd"" Property=""Opacity"" Value=""0.9""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseGhostButtonTemplate(bool enableHover = true)
    {
        string hoverAttr = enableHover ? "1" : "0";
        string xaml = $@"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Button"">
  <Grid UseLayoutRounding=""True"" SnapsToDevicePixels=""True"">
    <Border x:Name=""bd"" Background=""{{TemplateBinding Background}}"" CornerRadius=""5""/>
    <Border x:Name=""hoverLayer"" Background=""{{DynamicResource ThemeHoverBg}}"" CornerRadius=""5"" Opacity=""0"" IsHitTestVisible=""False""/>
    <ContentPresenter Margin=""{{TemplateBinding Padding}}"" HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
  </Grid>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsMouseOver"" Value=""True"">
      <Setter TargetName=""hoverLayer"" Property=""Opacity"" Value=""{hoverAttr}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseContextMenuTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""ContextMenu"">
  <Border Margin=""8"">
    <Border.Effect>
      <DropShadowEffect Color=""#0F172A"" BlurRadius=""18"" ShadowDepth=""4"" Opacity=""0.14""/>
    </Border.Effect>
    <Border CornerRadius=""9"" BorderThickness=""1"" Padding=""5"" MinWidth=""196"" Background=""{DynamicResource CardBg}"" BorderBrush=""{DynamicResource BorderLight}"">
      <ItemsPresenter/>
    </Border>
  </Border>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseMenuItemTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""MenuItem"">
  <Border x:Name=""bd"" Height=""32"" CornerRadius=""6"" Padding=""10,0,12,0"" Background=""Transparent"">
    <ContentPresenter ContentSource=""Header"" VerticalAlignment=""Center""/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property=""IsHighlighted"" Value=""True"">
      <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ThemeHoverBg}""/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static ControlTemplate ParseMenuSeparatorTemplate()
    {
        const string xaml = @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""Separator"">
  <Border Height=""1"" Margin=""6,4,6,4"" Background=""{DynamicResource BorderLight}""/>
</ControlTemplate>";
        return (ControlTemplate)XamlReader.Parse(xaml);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            if (current is not Visual && current is not System.Windows.Media.Media3D.Visual3D) return null;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
