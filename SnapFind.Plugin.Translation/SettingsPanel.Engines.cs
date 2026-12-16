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
    private void BuildEnginesPage()
    {
        IReadOnlyList<TranslationEngineItem> winList = _config.GetWindowEngines();
        IReadOnlyList<TranslationEngineItem> bubbleList = _config.GetBubbleEngines();

        // 顶部场景切换栏 + 右侧「+ 添加 AI 服务」
        var topBar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var segBorder = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        segBorder.SetResourceReference(Border.BackgroundProperty, "ThemeHoverBg");
        segBorder.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var segStack = new StackPanel { Orientation = Orientation.Horizontal };
        segStack.Children.Add(CreateSceneTabButton(Loc.L(_host, $"独立翻译窗  {winList.Count}", $"Window  {winList.Count}"), _sceneIsWindow, () =>
        {
            if (_sceneIsWindow) return;
            _sceneIsWindow = true;
            RenderCurrentPage();
        }));
        segStack.Children.Add(CreateSceneTabButton(Loc.L(_host, $"划词气泡  {bubbleList.Count}", $"Bubble  {bubbleList.Count}"), !_sceneIsWindow, () =>
        {
            if (!_sceneIsWindow) return;
            _sceneIsWindow = false;
            RenderCurrentPage();
        }));
        segBorder.Child = segStack;
        Grid.SetColumn(segBorder, 0);
        topBar.Children.Add(segBorder);

        var rightBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!_sceneIsWindow)
        {
            var syncBtn = CreateSmallGhostButton(Loc.L(_host, "同步窗口配置", "Sync from window"), () =>
            {
                foreach (TranslationEngineItem e in _config.Engines) e.InBubble = e.InWindow;
                SaveAndSync();
                RenderCurrentPage();
            });
            syncBtn.Margin = new Thickness(0, 0, 6, 0);
            rightBar.Children.Add(syncBtn);
        }

        var addBtn = CreatePrimarySmallButton(Loc.L(_host, "+ 添加 AI 服务", "+ Add AI Service"), OpenAddProviderMenu);
        rightBar.Children.Add(addBtn);
        Grid.SetColumn(rightBar, 1);
        topBar.Children.Add(rightBar);
        _bodyStack.Children.Add(topBar);

        var sceneDesc = new TextBlock
        {
            Text = _sceneIsWindow
                ? Loc.L(_host, "内置引擎与 AI 模型在同一列表管理；点 AI 右侧齿轮可修改 Key 或添加更多模型。", "Manage built-in engines and AI models in one list; click the gear icon to configure keys and models.")
                : Loc.L(_host, "划词气泡默认仅请求此处设为「自动」的引擎，其余模型将作为底部标签按需切换。", "Selection bubble auto-runs enabled Auto engines; others appear as on-demand tabs at the bottom."),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        sceneDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        _bodyStack.Children.Add(sceneDesc);

        bool IsActiveInScene(TranslationEngineItem e) => _config.IsEngineUsable(e) && (_sceneIsWindow ? e.InWindow : e.InBubble);
        List<TranslationEngineItem> activeEngines = _config.Engines.Where(IsActiveInScene).ToList();
        List<TranslationEngineItem> inactiveEngines = _config.Engines.Where(e => !IsActiveInScene(e)).ToList();
        List<AiProviderAccount> idleProviders = _config.AiProvidersList
            .Where(p => !_config.Engines.Any(e => string.Equals(e.ProviderUid, p.Uid, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // 已启用 · 按展示顺序
        _bodyStack.Children.Add(SectionHeader(
            Loc.L(_host, "已启用 · 按展示顺序", "Enabled · Display Order"),
            Loc.L(_host, "上下拖拽排序 · 首位即为主译文", "Drag to reorder · First is Primary"),
            topMargin: 0));

        var activeCard = CreateCardGroup();
        var activeStack = new StackPanel();
        var activeRows = new List<(Border Row, TranslationEngineItem Engine)>();
        if (activeEngines.Count == 0)
        {
            activeStack.Children.Add(EmptyHintText(Loc.L(_host, "当前场景尚未启用任何引擎，请从下方打开开关", "No active engines for this scene")));
        }
        else
        {
            for (int i = 0; i < activeEngines.Count; i++)
            {
                Border row = BuildActiveEngineRow(activeStack, activeRows, activeEngines, i, isPrimary: i == 0, hasBottomBorder: i < activeEngines.Count - 1);
                activeRows.Add((row, activeEngines[i]));
                activeStack.Children.Add(row);
            }
        }
        activeCard.Child = activeStack;
        _bodyStack.Children.Add(activeCard);

        // 未启用 / 已配置服务
        _bodyStack.Children.Add(SectionHeader(
            Loc.L(_host, "未启用 / 已配置服务", "Disabled / Configured Services"),
            Loc.L(_host, "打开开关加入队列，或点齿轮配置模型", "Toggle on to enable, or click gear to configure"),
            topMargin: 16));

        var inactiveCard = CreateCardGroup();
        var inactiveStack = new StackPanel();
        int totalInactive = inactiveEngines.Count + idleProviders.Count;
        if (totalInactive == 0)
        {
            inactiveStack.Children.Add(EmptyHintText(Loc.L(_host, "所有引擎均已在当前场景中启用", "All engines are enabled in this scene")));
        }
        else
        {
            int idx = 0;
            foreach (TranslationEngineItem eng in inactiveEngines)
            {
                inactiveStack.Children.Add(BuildInactiveEngineRow(eng, hasBottomBorder: ++idx < totalInactive));
            }
            foreach (AiProviderAccount p in idleProviders)
            {
                inactiveStack.Children.Add(BuildIdleProviderRow(p, hasBottomBorder: ++idx < totalInactive));
            }
        }
        inactiveCard.Child = inactiveStack;
        _bodyStack.Children.Add(inactiveCard);
    }

    private Border BuildActiveEngineRow(
        StackPanel activeStack,
        List<(Border Row, TranslationEngineItem Engine)> activeRows,
        List<TranslationEngineItem> activeEngines,
        int rowIndex,
        bool isPrimary,
        bool hasBottomBorder)
    {
        TranslationEngineItem eng = activeEngines[rowIndex];
        var rowTransform = new TranslateTransform();
        var row = new Border
        {
            Padding = new Thickness(10, 9, 10, 9),
            BorderThickness = new Thickness(0, 0, 0, hasBottomBorder ? 1 : 0),
            Background = Brushes.Transparent,
            RenderTransform = rowTransform,
            Tag = eng.Id
        };
        row.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var grid = new Grid { Background = Brushes.Transparent };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Grip
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Dot
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Name + Model
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Controls

        var grip = CreateVectorPath(GeoGrip, 13, "TextMuted");
        grip.HorizontalAlignment = HorizontalAlignment.Center;
        grip.VerticalAlignment = VerticalAlignment.Center;

        // 透明热区包裹抓手，确保点击 ⋮⋮ 任意点或间隙均可稳定命中
        var gripHit = new Border
        {
            Width = 22,
            Height = 28,
            Margin = new Thickness(-4, -2, 3, -2),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = Loc.L(_host, "按住上下拖拽调整顺序", "Drag to reorder"),
            Child = grip
        };
        Grid.SetColumn(gripHit, 0);
        grid.Children.Add(gripHit);

        // 基于 MouseCapture 的指针实时拖拽排序（不依赖 OLE DragDrop，兼容宿主弹窗并实时让位）
        void ResetDragVisuals()
        {
            _isDraggingRow = false;
            _dragOrigIdx = -1;
            _dragTargetIdx = -1;
            _draggedRow = null;
            Panel.SetZIndex(row, 0);
            row.Opacity = 1;
            row.Background = Brushes.Transparent;
            foreach (var item in activeRows)
            {
                if (item.Row.RenderTransform is TranslateTransform tt)
                {
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                    tt.Y = 0;
                }
            }
        }

        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (activeEngines.Count <= 1) return;
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) != null ||
                FindAncestor<ComboBox>(e.OriginalSource as DependencyObject) != null)
                return;

            _isDraggingRow = false;
            _dragOrigIdx = rowIndex;
            _dragTargetIdx = rowIndex;
            _draggedRow = row;
            _dragStartY = e.GetPosition(activeStack).Y;
            e.Handled = true;
            if (!row.CaptureMouse())
            {
                _draggedRow = null;
                _dragOrigIdx = -1;
                _dragTargetIdx = -1;
            }
        };

        row.PreviewMouseMove += (_, e) =>
        {
            if (!ReferenceEquals(_draggedRow, row) || e.LeftButton != MouseButtonState.Pressed) return;
            double currentY = e.GetPosition(activeStack).Y;
            double deltaY = currentY - _dragStartY;

            if (!_isDraggingRow)
            {
                if (Math.Abs(deltaY) <= SystemParameters.MinimumVerticalDragDistance) return;
                _isDraggingRow = true;
                if (!row.IsMouseCaptured) row.CaptureMouse();
                Panel.SetZIndex(row, 99);
                row.Opacity = 0.92;
                row.SetResourceReference(Border.BackgroundProperty, "BrandBlueSoft");
            }

            int count = activeRows.Count;
            double[] heights = new double[count];
            double[] tops = new double[count];
            double accY = 0;
            for (int k = 0; k < count; k++)
            {
                double h = activeRows[k].Row.ActualHeight > 0 ? activeRows[k].Row.ActualHeight : 44;
                heights[k] = h;
                tops[k] = accY;
                accY += h;
            }

            double origH = heights[_dragOrigIdx];
            double minOffset = -tops[_dragOrigIdx];
            double maxOffset = accY - (tops[_dragOrigIdx] + origH);
            rowTransform.Y = Math.Clamp(deltaY, minOffset, maxOffset);

            double dragCenter = tops[_dragOrigIdx] + origH / 2 + rowTransform.Y;
            int newTarget = count - 1;
            for (int k = 0; k < count; k++)
            {
                if (dragCenter < tops[k] + heights[k])
                {
                    newTarget = k;
                    break;
                }
            }
            newTarget = Math.Clamp(newTarget, 0, count - 1);

            if (newTarget != _dragTargetIdx)
            {
                _dragTargetIdx = newTarget;
                for (int k = 0; k < count; k++)
                {
                    if (k == _dragOrigIdx) continue;
                    double shift = 0;
                    if (_dragOrigIdx < _dragTargetIdx && k > _dragOrigIdx && k <= _dragTargetIdx)
                        shift = -origH;
                    else if (_dragOrigIdx > _dragTargetIdx && k >= _dragTargetIdx && k < _dragOrigIdx)
                        shift = origH;

                    if (activeRows[k].Row.RenderTransform is TranslateTransform otherTt)
                        otherTt.BeginAnimation(TranslateTransform.YProperty,
                            new DoubleAnimation(shift, TimeSpan.FromMilliseconds(90))
                            {
                                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
                            });
                }
            }
        };

        void FinishDrag(bool commit)
        {
            bool wasDragging = _isDraggingRow && ReferenceEquals(_draggedRow, row);
            int orig = _dragOrigIdx;
            int target = _dragTargetIdx;

            // 先清空拖拽状态再 ReleaseMouseCapture，防止 LostMouseCapture 重入二次提交
            _isDraggingRow = false;
            _dragOrigIdx = -1;
            _dragTargetIdx = -1;
            _draggedRow = null;

            if (row.IsMouseCaptured) row.ReleaseMouseCapture();
            if (!wasDragging) return;

            ResetDragVisuals();
            if (!commit || orig < 0 || target < 0 || orig == target) return;

            TranslationEngineItem sourceEng = activeEngines[orig];
            TranslationEngineItem targetEng = activeEngines[target];
            int fromIdx = _config.Engines.IndexOf(sourceEng);
            int toIdx = _config.Engines.IndexOf(targetEng);
            if (fromIdx < 0 || toIdx < 0 || fromIdx == toIdx) return;

            _config.Engines.RemoveAt(fromIdx);
            int insertIdx = _config.Engines.IndexOf(targetEng);
            if (insertIdx < 0) _config.Engines.Add(sourceEng);
            else _config.Engines.Insert(fromIdx < toIdx ? insertIdx + 1 : insertIdx, sourceEng);

            SaveAndSync();
            RenderCurrentPage();
        }

        row.PreviewMouseLeftButtonUp += (_, e) =>
        {
            bool commit = _isDraggingRow && ReferenceEquals(_draggedRow, row);
            FinishDrag(commit);
            if (commit) e.Handled = true;
        };
        row.LostMouseCapture += (_, _) =>
        {
            if (_isDraggingRow && ReferenceEquals(_draggedRow, row))
                FinishDrag(commit: true);
        };

        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = BrushFromHex(_config.ResolveEngineDisplay(eng, _host).AccentHex),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        Grid.SetColumn(dot, 1);
        grid.Children.Add(dot);

        var titleGrid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameTxt = new TextBlock
        {
            Text = _config.ResolveEngineDisplay(eng, _host).DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        Grid.SetColumn(nameTxt, 0);
        titleGrid.Children.Add(nameTxt);

        if (eng.Kind == TranslationProviderKind.Bilibili)
        {
            var combo = CreateBilibiliModelCombo();
            combo.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(combo, 1);
            titleGrid.Children.Add(combo);
        }
        else if (eng.Kind == TranslationProviderKind.CustomAi && !string.IsNullOrWhiteSpace(eng.Model))
        {
            var modelTxt = new TextBlock
            {
                Text = eng.Model,
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 130,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 6, 0)
            };
            modelTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            Grid.SetColumn(modelTxt, 1);
            titleGrid.Children.Add(modelTxt);
        }

        if (isPrimary)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(Border.BackgroundProperty, "BrandBlueSoft");
            var bt = new TextBlock { Text = Loc.L(_host, "主译文", "Primary"), FontSize = 10.5, FontWeight = FontWeights.SemiBold };
            bt.SetResourceReference(TextBlock.ForegroundProperty, "BrandBlue");
            badge.Child = bt;
            Grid.SetColumn(badge, 2);
            titleGrid.Children.Add(badge);
        }

        Grid.SetColumn(titleGrid, 2);
        grid.Children.Add(titleGrid);

        // 右侧严格纵列对齐：[扁平自动/点开再译按钮] + [固定宽齿轮槽] + [Fluent 开关]
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };

        bool isAuto = !string.Equals(eng.Trigger, "ondemand", StringComparison.OrdinalIgnoreCase);
        controls.Children.Add(CreateTriggerFlatButton(isAuto, () =>
        {
            eng.Trigger = isAuto ? "ondemand" : "auto";
            SaveAndSync();
            RenderCurrentPage();
        }));

        controls.Children.Add(CreateGearSlot(eng));

        controls.Children.Add(CreateFluentSwitch(true, isOn =>
        {
            if (_sceneIsWindow) eng.InWindow = isOn;
            else eng.InBubble = isOn;
            SaveAndSync();
            RenderCurrentPage();
        }));

        Grid.SetColumn(controls, 3);
        grid.Children.Add(controls);

        row.Child = grid;
        return row;
    }

    private Border BuildInactiveEngineRow(TranslationEngineItem eng, bool hasBottomBorder)
    {
        bool disabledByMaster = eng.Kind == TranslationProviderKind.CustomAi && !_config.UseCustomAi;
        var row = new Border
        {
            Padding = new Thickness(14, 9, 14, 9),
            BorderThickness = new Thickness(0, 0, 0, hasBottomBorder ? 1 : 0),
            Opacity = 0.65
        };
        row.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = BrushFromHex(_config.ResolveEngineDisplay(eng, _host).AccentHex),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var nameTxt = new TextBlock
        {
            Text = _config.ResolveEngineDisplay(eng, _host).DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        titleStack.Children.Add(nameTxt);

        if (eng.Kind == TranslationProviderKind.CustomAi && !string.IsNullOrWhiteSpace(eng.Model))
        {
            var m = new TextBlock
            {
                Text = eng.Model,
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 7, 0)
            };
            m.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            titleStack.Children.Add(m);
        }

        if (disabledByMaster)
        {
            var hint = new TextBlock { Text = Loc.L(_host, "AI 总开关已关闭", "AI master off"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            titleStack.Children.Add(hint);
        }

        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(CreateGearSlot(eng));
        var sw = CreateFluentSwitch(false, isOn =>
        {
            if (isOn && eng.Kind == TranslationProviderKind.CustomAi && !_config.UseCustomAi)
            {
                _config.UseCustomAi = true;
            }
            if (_sceneIsWindow) eng.InWindow = isOn;
            else eng.InBubble = isOn;
            SaveAndSync();
            RenderCurrentPage();
        });
        if (disabledByMaster)
        {
            sw.ToolTip = Loc.L(_host, "点击将同时开启「启用自定义 AI 翻译」总开关", "Clicking will also enable Custom AI Translation");
        }
        controls.Children.Add(sw);
        Grid.SetColumn(controls, 2);
        grid.Children.Add(controls);

        row.Child = grid;
        return row;
    }

    private Border BuildIdleProviderRow(AiProviderAccount acc, bool hasBottomBorder)
    {
        var row = new Border
        {
            Padding = new Thickness(14, 9, 14, 9),
            BorderThickness = new Thickness(0, 0, 0, hasBottomBorder ? 1 : 0),
            Opacity = 0.78
        };
        row.SetResourceReference(Border.BorderBrushProperty, "BorderLight");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse { Width = 8, Height = 8, Fill = BrushFromHex(acc.AccentHex), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock { Text = acc.DisplayName, FontSize = 13, FontWeight = FontWeights.Medium, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
        left.Children.Add(name);

        var sub = new TextBlock { Text = Loc.L(_host, "未添加模型", "No models added"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        left.Children.Add(sub);
        Grid.SetColumn(left, 1);
        grid.Children.Add(left);

        var btn = CreateSmallOutlineButton(Loc.L(_host, "添加模型", "Add models"), () =>
        {
            _selectedProviderUid = acc.Uid;
            _pickerOpen = false;
            _pickerSearch = "";
            _detailStatusText = "";
            Navigate(PageKind.ProviderDetail);
        });
        Grid.SetColumn(btn, 2);
        grid.Children.Add(btn);

        row.Child = grid;
        return row;
    }

    private void OpenAddProviderMenu(object? sender)
    {
        ControlTemplate itemTemplate = ParseMenuItemTemplate();
        var menu = new ContextMenu
        {
            HasDropShadow = false,
            Template = ParseContextMenuTemplate()
        };
        var configured = new HashSet<string>(_config.AiProvidersList.Select(p => p.PresetId), StringComparer.OrdinalIgnoreCase);
        bool isEn = Loc.IsEnglish(_host);

        foreach (AiProviderPreset preset in AiProviders.All)
        {
            if (string.Equals(preset.Id, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase)) continue;
            if (configured.Contains(preset.Id)) continue;

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = BrushFromHex(preset.AccentHex),
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            var txt = new TextBlock
            {
                Text = preset.DisplayName(isEn),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            txt.SetResourceReference(TextBlock.ForegroundProperty, "TextMain");
            row.Children.Add(txt);

            var mi = new MenuItem
            {
                Header = row,
                Cursor = Cursors.Hand,
                Template = itemTemplate
            };
            AiProviderPreset captured = preset;
            mi.Click += (_, _) =>
            {
                var acc = new AiProviderAccount
                {
                    Uid = captured.Id,
                    PresetId = captured.Id,
                    DisplayName = captured.DisplayName(isEn),
                    AccentHex = captured.AccentHex,
                    BaseUrl = captured.DefaultBaseUrl,
                    CachedModels = new List<string>()
                };
                _config.AiProvidersList.Add(acc);
                SaveAndSync();
                _selectedProviderUid = acc.Uid;
                _pickerOpen = false;
                _pickerSearch = "";
                _detailStatusText = "";
                Navigate(PageKind.ProviderDetail);
            };
            menu.Items.Add(mi);
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator { Template = ParseMenuSeparatorTemplate() });
        }

        var customTxt = new TextBlock
        {
            Text = Loc.L(_host, "+ 自定义 OpenAI 兼容", "+ Custom OpenAI-Compatible"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        customTxt.SetResourceReference(TextBlock.ForegroundProperty, "BrandBlue");

        var customMi = new MenuItem
        {
            Header = customTxt,
            Cursor = Cursors.Hand,
            Template = itemTemplate
        };
        customMi.Click += (_, _) =>
        {
            int seq = 1;
            while (_config.AiProvidersList.Any(p => string.Equals(p.Uid, $"custom-{seq}", StringComparison.OrdinalIgnoreCase))) seq++;
            var acc = new AiProviderAccount
            {
                Uid = $"custom-{seq}",
                PresetId = AiProviders.CustomId,
                DisplayName = Loc.L(_host, $"自定义服务 #{seq}", $"Custom #{seq}"),
                AccentHex = AiProviders.CustomPalette[(seq - 1) % AiProviders.CustomPalette.Length],
                BaseUrl = "",
                CachedModels = new List<string>()
            };
            _config.AiProvidersList.Add(acc);
            SaveAndSync();
            _selectedProviderUid = acc.Uid;
            _pickerOpen = false;
            _pickerSearch = "";
            _detailStatusText = "";
            Navigate(PageKind.ProviderDetail);
        };
        menu.Items.Add(customMi);

        if (sender is FrameworkElement target)
        {
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.Bottom;
        }
        menu.IsOpen = true;
    }

    // ───────────────────────────── PAGE 3: 服务商详情（横向已添加模型 + /models 拾取器） ─────────────────────────────

}
