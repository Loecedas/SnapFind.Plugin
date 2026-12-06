using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using SnapFind.Plugin.Abstractions;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using ComboBox = System.Windows.Controls.ComboBox;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Cursors = System.Windows.Input.Cursors;
using DataFormats = System.Windows.DataFormats;
using DragDrop = System.Windows.DragDrop;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace SnapFind.Plugin.SnapStudio;

internal sealed class CollageWindow : Window
{
    private readonly SnapStudioConfig _config;
    private readonly IHostServices? _host;
    private readonly Action<SnapStudioConfig> _onConfigChanged;
    private readonly Action<BitmapSource, double, double, double?, double?> _onPinRequested;

    private CollageTemplate _currentTemplate = CollageTemplateCatalog.All[0];
    private readonly List<BitmapSource?> _slotImages = new();
    private readonly List<CollageSlotTransform> _slotTransforms = new();
    private readonly List<Border> _templateButtons = new();

    private readonly Grid _previewHost;
    private readonly Canvas _slotCanvas;
    private readonly Canvas _dragOverlayCanvas;
    private readonly List<Rect> _slotDisplayRects = new();
    private readonly ComboBox _sizeCombo;
    private readonly Slider _gapSlider;
    private readonly Slider _radiusSlider;
    private readonly CheckBox _cropFillCheck;

    private readonly StackPanel _slotAdjustBar;
    private readonly TextBlock _slotAdjustLabel;
    private readonly Slider _panXSlider;
    private readonly Slider _panYSlider;
    private readonly Slider _zoomSlider;
    private bool _updatingAdjustSliders;

    private int _canvasWidth = 1600;
    private int _canvasHeight = 1200;
    private double _padding = 24;
    private double _gap = 14;
    private double _cornerRadius = 14;
    private Color _bgColor = Colors.White;
    private bool _cropToFill = true;

    private int _selectedSlot = -1;
    private int _dragSourceSlot = -1;
    private bool _isDraggingSlot;
    private Point _dragStartPoint;
    private Point _dragCellOffset;
    private Border? _dragGhostBorder;
    private Rectangle? _dragTargetHighlight;
    private int _dragHoverSlot = -1;

    public CollageWindow(
        SnapStudioConfig config,
        Action<SnapStudioConfig> onConfigChanged,
        Action<BitmapSource, double, double, double?, double?> onPinRequested,
        BitmapSource? initialImage = null,
        IHostServices? host = null)
    {
        _config = config;
        _host = host;
        _onConfigChanged = onConfigChanged;
        _onPinRequested = onPinRequested;

        for (int i = 0; i < 8; i++)
        {
            _slotImages.Add(null);
            _slotTransforms.Add(new CollageSlotTransform());
        }
        if (initialImage != null)
        {
            _slotImages[0] = initialImage;
            _selectedSlot = 0;
        }

        Title = SnapStudioPlugin.L("拼图工坊", "Collage Studio");
        Width = 1020;
        Height = 760;
        MinWidth = 820;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ThemeHelper.ApplyPaletteResources(this);
        var pal = ThemeHelper.GetCurrentPalette();
        Background = pal.WindowBg;
        Foreground = pal.TextMain;
        SourceInitialized += (_, _) => ThemeHelper.ApplyDwmWindowChrome(this);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部：还原截图样式的横向毛玻璃模板栏
        var templateStrip = BuildTemplateStrip();
        Grid.SetRow(templateStrip, 0);
        root.Children.Add(templateStrip);

        // 中部：交互式拼图画布预览区
        _previewHost = new Grid
        {
            Margin = new Thickness(24, 10, 24, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _slotCanvas = new Canvas { ClipToBounds = true };
        _dragOverlayCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = false };
        _previewHost.Children.Add(_slotCanvas);
        _previewHost.Children.Add(_dragOverlayCanvas);

        var previewFrame = new Border
        {
            Child = _previewHost,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        previewFrame.SizeChanged += (_, _) => RebuildPreviewSlots();
        Grid.SetRow(previewFrame, 1);
        root.Children.Add(previewFrame);

        // 第 2 行：单格图片内容位置微调条（长按拖动格子交换位置 · 滚轮/滑块调整内容位置）
        _slotAdjustBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 2, 16, 8)
        };
        _slotAdjustLabel = new TextBlock
        {
            Text = SnapStudioPlugin.L("提示：长按拖动图片可交换格子位置；选中或悬停图片滑动滚轮 / 拖动滑块可调整显示位置", "Tip: Drag slot to swap · Scroll or slide to pan/zoom image"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        _slotAdjustBar.Children.Add(_slotAdjustLabel);

        _slotAdjustBar.Children.Add(new TextBlock { Text = SnapStudioPlugin.L("左右", "X"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        _panXSlider = MakeRoundedSlider(-1.0, 1.0, 0, 86);
        _panXSlider.ValueChanged += (_, _) => ApplyAdjustSliders();
        _slotAdjustBar.Children.Add(_panXSlider);

        _slotAdjustBar.Children.Add(new TextBlock { Text = SnapStudioPlugin.L("上下", "Y"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        _panYSlider = MakeRoundedSlider(-1.0, 1.0, 0, 86);
        _panYSlider.ValueChanged += (_, _) => ApplyAdjustSliders();
        _slotAdjustBar.Children.Add(_panYSlider);

        _slotAdjustBar.Children.Add(new TextBlock { Text = SnapStudioPlugin.L("缩放", "Zoom"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        _zoomSlider = MakeRoundedSlider(1.0, 3.0, 1.0, 86);
        _zoomSlider.ValueChanged += (_, _) => ApplyAdjustSliders();
        _slotAdjustBar.Children.Add(_zoomSlider);

        var resetPosBtn = MakeActionBtn(SnapStudioPlugin.L("重置位置", "Reset"), false);
        resetPosBtn.Padding = new Thickness(8, 3, 8, 3);
        resetPosBtn.FontSize = 11.5;
        resetPosBtn.Click += (_, _) =>
        {
            if (_selectedSlot >= 0 && _selectedSlot < _slotTransforms.Count)
            {
                _slotTransforms[_selectedSlot] = new CollageSlotTransform();
                SyncAdjustSliders();
                RebuildPreviewSlots();
            }
        };
        _slotAdjustBar.Children.Add(resetPosBtn);
        Grid.SetRow(_slotAdjustBar, 2);
        root.Children.Add(_slotAdjustBar);

        // 底部：参数调节 + 导出操作栏
        var footer = new Border
        {
            Background = pal.CardBg,
            BorderBrush = pal.BorderBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 10)
        };

        var footerDock = new DockPanel();

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(controls, Dock.Left);

        _sizeCombo = new ComboBox { Width = 136, Height = 30, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        ApplyRoundedComboBoxStyle(_sizeCombo, pal);
        _sizeCombo.Items.Add("1600 × 1200 (4:3)");
        _sizeCombo.Items.Add("1920 × 1080 (16:9)");
        _sizeCombo.Items.Add("1400 × 1400 (1:1)");
        _sizeCombo.Items.Add("1200 × 1600 (3:4)");
        _sizeCombo.SelectedIndex = 0;
        _sizeCombo.SelectionChanged += (_, _) =>
        {
            (_canvasWidth, _canvasHeight) = _sizeCombo.SelectedIndex switch
            {
                1 => (1920, 1080),
                2 => (1400, 1400),
                3 => (1200, 1600),
                _ => (1600, 1200)
            };
            RebuildPreviewSlots();
        };
        controls.Children.Add(_sizeCombo);

        controls.Children.Add(new TextBlock
        {
            Text = SnapStudioPlugin.L("间距", "Gap"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            FontSize = 12,
            Foreground = pal.TextSub
        });
        _gapSlider = MakeRoundedSlider(0, 40, _gap, 72);
        _gapSlider.ValueChanged += (_, _) => { _gap = _gapSlider.Value; _padding = Math.Max(8, _gap * 1.4); RebuildPreviewSlots(); };
        controls.Children.Add(_gapSlider);

        controls.Children.Add(new TextBlock
        {
            Text = SnapStudioPlugin.L("圆角", "Radius"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            FontSize = 12,
            Foreground = pal.TextSub
        });
        _radiusSlider = MakeRoundedSlider(0, 36, _cornerRadius, 72);
        _radiusSlider.ValueChanged += (_, _) => { _cornerRadius = _radiusSlider.Value; RebuildPreviewSlots(); };
        controls.Children.Add(_radiusSlider);

        _cropFillCheck = new CheckBox
        {
            IsChecked = true,
            Content = SnapStudioPlugin.L("铺满裁剪", "Cover"),
            Foreground = pal.TextMain,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            FontSize = 12,
            FocusVisualStyle = null
        };
        _cropFillCheck.Checked += (_, _) => { _cropToFill = true; RebuildPreviewSlots(); };
        _cropFillCheck.Unchecked += (_, _) => { _cropToFill = false; RebuildPreviewSlots(); };
        controls.Children.Add(_cropFillCheck);

        controls.Children.Add(MakeBgSwatch(Colors.White));
        controls.Children.Add(MakeBgSwatch(Color.FromRgb(241, 245, 249)));
        controls.Children.Add(MakeBgSwatch(Color.FromRgb(24, 24, 27)));

        footerDock.Children.Add(controls);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var contBtn = MakeActionBtn(SnapStudioPlugin.L("连续截图填入", "Continuous Capture"), false);
        contBtn.Foreground = new SolidColorBrush(Color.FromRgb(0, 120, 212));
        contBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
        contBtn.Click += (_, _) => StartContinuousCapture();
        actions.Children.Add(contBtn);

        var pinBtn = MakeActionBtn(SnapStudioPlugin.L("钉住", "Pin"), false);
        pinBtn.Margin = new Thickness(8, 0, 0, 0);
        pinBtn.Click += (_, _) =>
        {
            var bmp = RenderCurrentCollage();
            var dpi = VisualTreeHelper.GetDpi(this);
            _onPinRequested(bmp, dpi.DpiScaleX, dpi.DpiScaleY, null, null);
        };
        actions.Children.Add(pinBtn);

        var saveBtn = MakeActionBtn(SnapStudioPlugin.L("保存图片", "Save"), false);
        saveBtn.Margin = new Thickness(8, 0, 0, 0);
        saveBtn.Click += (_, _) =>
        {
            var bmp = RenderCurrentCollage();
            ImageExportHelper.SaveWithDialog(bmp, this, _config, _onConfigChanged, "SnapStudio_Collage");
        };
        actions.Children.Add(saveBtn);

        var copyBtn = MakeActionBtn(SnapStudioPlugin.L("复制并关闭", "Copy & Close"), true);
        copyBtn.Margin = new Thickness(8, 0, 0, 0);
        copyBtn.Click += (_, _) =>
        {
            Clipboard.SetImage(RenderCurrentCollage());
            Close();
        };
        actions.Children.Add(copyBtn);

        footerDock.Children.Add(actions);
        footer.Child = footerDock;
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        SizeChanged += (_, _) => RebuildPreviewSlots();
        Loaded += (_, _) => { SyncAdjustSliders(); RebuildPreviewSlots(); };
        Closed += (_, _) =>
        {
            _slotImages.Clear();
            _slotCanvas.Children.Clear();
            _dragOverlayCanvas.Children.Clear();
        };
    }

    private Border BuildTemplateStrip()
    {
        var pal = ThemeHelper.GetCurrentPalette();
        var stripBorder = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16, 14, 16, 6),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(14),
            Background = pal.CardBg,
            BorderBrush = pal.DialogBorderBrush,
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.14, Color = Colors.Black }
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _templateButtons.Clear();

        foreach (var tpl in CollageTemplateCatalog.All)
        {
            var itemBorder = new Border
            {
                Width = 86,
                Height = 56,
                Margin = new Thickness(4, 0, 4, 0),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(8),
                Cursor = Cursors.Hand,
                ToolTip = tpl.DisplayName,
                Tag = tpl
            };

            const double thumbW = 72;
            const double thumbH = 42;
            var thumbCanvas = new Canvas { Width = thumbW, Height = thumbH };
            for (int i = 0; i < tpl.Slots.Count; i++)
            {
                var r = CollageTemplateCatalog.ComputeSlotPixelRect(tpl.Slots[i], (int)thumbW, (int)thumbH, 1, 3);
                var cell = new Rectangle
                {
                    Width = r.Width,
                    Height = r.Height,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = new SolidColorBrush(Color.FromRgb(215, 220, 228)),
                    Stroke = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    StrokeThickness = 1
                };
                Canvas.SetLeft(cell, r.X);
                Canvas.SetTop(cell, r.Y);
                thumbCanvas.Children.Add(cell);
            }

            itemBorder.Child = thumbCanvas;
            itemBorder.MouseLeftButtonUp += (_, _) =>
            {
                _currentTemplate = tpl;
                CollageTemplateCatalog.CompactOverflowSlots(_slotImages, _slotTransforms, tpl.Slots.Count);
                if (_selectedSlot >= tpl.Slots.Count)
                {
                    _selectedSlot = -1;
                    for (int idx = 0; idx < tpl.Slots.Count; idx++)
                    {
                        if (_slotImages[idx] != null) { _selectedSlot = idx; break; }
                    }
                }
                SyncAdjustSliders();
                UpdateTemplateHighlight();
                RebuildPreviewSlots();
            };

            _templateButtons.Add(itemBorder);
            panel.Children.Add(itemBorder);
        }

        UpdateTemplateHighlight();
        stripBorder.Child = panel;
        return stripBorder;
    }

    private void UpdateTemplateHighlight()
    {
        var pal = ThemeHelper.GetCurrentPalette();
        foreach (var btn in _templateButtons)
        {
            bool selected = ReferenceEquals(btn.Tag, _currentTemplate);
            btn.Background = selected ? pal.SurfaceBg : Brushes.Transparent;
            btn.BorderBrush = selected ? pal.Accent : Brushes.Transparent;
            btn.BorderThickness = new Thickness(selected ? 2 : 0);
        }
    }

    private void RebuildPreviewSlots()
    {
        if (!IsLoaded) return;

        double availW = Math.Max(320, ActualWidth - 80);
        double availH = Math.Max(220, ActualHeight - 210);
        double scale = Math.Min(availW / _canvasWidth, availH / _canvasHeight);
        double dispW = _canvasWidth * scale;
        double dispH = _canvasHeight * scale;

        _previewHost.Width = dispW;
        _previewHost.Height = dispH;
        _slotCanvas.Width = dispW;
        _slotCanvas.Height = dispH;
        _slotCanvas.Background = new SolidColorBrush(_bgColor);
        _slotCanvas.Children.Clear();
        _slotDisplayRects.Clear();

        for (int i = 0; i < _currentTemplate.Slots.Count; i++)
        {
            int slotIndex = i;
            var rect = CollageTemplateCatalog.ComputeSlotPixelRect(
                _currentTemplate.Slots[i], _canvasWidth, _canvasHeight, _padding, _gap);

            double x = rect.X * scale;
            double y = rect.Y * scale;
            double w = rect.Width * scale;
            double h = rect.Height * scale;
            double rad = _cornerRadius * scale;
            _slotDisplayRects.Add(new Rect(x, y, w, h));

            bool isSelected = slotIndex == _selectedSlot && _slotImages[slotIndex] != null;
            var cellBorder = new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(rad),
                Background = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderBrush = isSelected
                    ? new SolidColorBrush(Color.FromRgb(0, 120, 212))
                    : new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                ClipToBounds = true,
                AllowDrop = true,
                Cursor = _slotImages[slotIndex] != null ? Cursors.SizeAll : Cursors.Hand
            };

            BitmapSource? img = _slotImages[slotIndex];
            var cellGrid = new Grid
            {
                Clip = new RectangleGeometry(new Rect(0, 0, w, h), rad, rad)
            };

            if (img != null)
            {
                var imgCanvas = new Canvas { Width = w, Height = h, ClipToBounds = true };
                if (!_cropToFill)
                    imgCanvas.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));

                Rect drawRect = CollageTemplateCatalog.ComputeImageDrawRect(
                    img.PixelWidth,
                    img.PixelHeight,
                    new Rect(0, 0, w, h),
                    _cropToFill,
                    _slotTransforms[slotIndex]);

                var imgCtrl = new Image
                {
                    Source = img,
                    Width = drawRect.Width,
                    Height = drawRect.Height,
                    Stretch = Stretch.Fill
                };
                Canvas.SetLeft(imgCtrl, drawRect.X);
                Canvas.SetTop(imgCtrl, drawRect.Y);
                imgCanvas.Children.Add(imgCtrl);
                cellGrid.Children.Add(imgCanvas);

                var menuBtn = MakeCircleOverlayBtn("⋯", SnapStudioPlugin.L("更换或截图", "Replace or capture"));
                menuBtn.HorizontalAlignment = HorizontalAlignment.Left;
                menuBtn.VerticalAlignment = VerticalAlignment.Top;
                menuBtn.Margin = new Thickness(6, 6, 0, 0);
                menuBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    ShowSlotMenu(cellBorder, slotIndex);
                };
                cellGrid.Children.Add(menuBtn);

                var clearBtn = MakeCircleOverlayBtn("×", SnapStudioPlugin.L("清空此格", "Clear slot"));
                clearBtn.HorizontalAlignment = HorizontalAlignment.Right;
                clearBtn.VerticalAlignment = VerticalAlignment.Top;
                clearBtn.Margin = new Thickness(0, 6, 6, 0);
                clearBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _slotImages[slotIndex] = null;
                    _slotTransforms[slotIndex] = new CollageSlotTransform();
                    if (_selectedSlot == slotIndex) _selectedSlot = -1;
                    SyncAdjustSliders();
                    RebuildPreviewSlots();
                };
                cellGrid.Children.Add(clearBtn);
            }
            else
            {
                var emptyPanel = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8)
                };
                var captureNowBtn = MakeActionBtn(SnapStudioPlugin.L("现场截图", "Capture"), false);
                captureNowBtn.Padding = new Thickness(10, 4, 10, 4);
                captureNowBtn.FontSize = 12;
                captureNowBtn.HorizontalAlignment = HorizontalAlignment.Center;
                captureNowBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    CaptureSingleSlot(slotIndex);
                };
                emptyPanel.Children.Add(captureNowBtn);

                var hint = new TextBlock
                {
                    Text = SnapStudioPlugin.L("或点击此处导入 / 拖入图片", "or click to import / drop"),
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(0, 6, 0, 0)
                };
                emptyPanel.Children.Add(hint);
                cellGrid.Children.Add(emptyPanel);
            }

            cellBorder.Child = cellGrid;
            cellBorder.MouseLeftButtonDown += (_, ev) =>
            {
                _dragSourceSlot = slotIndex;
                _isDraggingSlot = false;
                _dragHoverSlot = -1;
                _dragStartPoint = ev.GetPosition(_slotCanvas);
                _dragCellOffset = ev.GetPosition(cellBorder);
                if (_slotImages[slotIndex] != null)
                    cellBorder.CaptureMouse();
            };
            cellBorder.MouseMove += (_, ev) =>
            {
                if (_dragSourceSlot != slotIndex || ev.LeftButton != MouseButtonState.Pressed || _slotImages[slotIndex] == null)
                    return;

                Point cur = ev.GetPosition(_slotCanvas);
                if (!_isDraggingSlot && (Math.Abs(cur.X - _dragStartPoint.X) > 6 || Math.Abs(cur.Y - _dragStartPoint.Y) > 6))
                {
                    _isDraggingSlot = true;
                    StartVisualSlotDrag(slotIndex, w, h, rad);
                }

                if (_isDraggingSlot)
                {
                    UpdateVisualSlotDrag(cur);
                }
            };
            cellBorder.MouseLeftButtonUp += (_, ev) =>
            {
                if (cellBorder.IsMouseCaptured)
                    cellBorder.ReleaseMouseCapture();

                if (_dragSourceSlot != slotIndex) return;

                bool wasDragging = _isDraggingSlot;
                int targetSlot = _dragHoverSlot;
                EndVisualSlotDrag();
                _dragSourceSlot = -1;

                if (wasDragging)
                {
                    if (targetSlot >= 0 && targetSlot != slotIndex && targetSlot < _currentTemplate.Slots.Count)
                    {
                        SwapSlots(slotIndex, targetSlot);
                    }
                    return;
                }

                if (_slotImages[slotIndex] != null)
                {
                    _selectedSlot = slotIndex;
                    SyncAdjustSliders();
                    RebuildPreviewSlots();
                }
                else
                {
                    ShowSlotMenu(cellBorder, slotIndex);
                }
            };
            cellBorder.MouseRightButtonUp += (_, ev) =>
            {
                ev.Handled = true;
                ShowSlotMenu(cellBorder, slotIndex);
            };
            cellBorder.MouseWheel += (_, ev) =>
            {
                if (_slotImages[slotIndex] == null) return;
                _selectedSlot = slotIndex;
                var cur = _slotTransforms[slotIndex];
                double step = ev.Delta > 0 ? -0.12 : 0.12;
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
                {
                    double zStep = ev.Delta > 0 ? 0.15 : -0.15;
                    _slotTransforms[slotIndex] = cur with { Zoom = Math.Clamp(cur.Zoom + zStep, 1.0, 3.0) };
                }
                else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    _slotTransforms[slotIndex] = cur with { OffsetX = Math.Clamp(cur.OffsetX + step, -1.0, 1.0) };
                }
                else
                {
                    _slotTransforms[slotIndex] = cur with { OffsetY = Math.Clamp(cur.OffsetY + step, -1.0, 1.0) };
                }
                SyncAdjustSliders();
                RebuildPreviewSlots();
                ev.Handled = true;
            };
            cellBorder.DragOver += (_, ev) =>
            {
                if (ev.Data.GetDataPresent("SnapStudioSlotIndex") || ev.Data.GetDataPresent(DataFormats.FileDrop))
                    ev.Effects = DragDropEffects.Copy;
                else
                    ev.Effects = DragDropEffects.None;
                ev.Handled = true;
            };
            cellBorder.Drop += (_, ev) => HandleSlotDrop(slotIndex, ev);

            Canvas.SetLeft(cellBorder, x);
            Canvas.SetTop(cellBorder, y);
            _slotCanvas.Children.Add(cellBorder);
        }
    }

    private void SwapSlots(int src, int dst)
    {
        (_slotImages[src], _slotImages[dst]) = (_slotImages[dst], _slotImages[src]);
        (_slotTransforms[src], _slotTransforms[dst]) = (_slotTransforms[dst], _slotTransforms[src]);
        _selectedSlot = dst;
        SyncAdjustSliders();
        RebuildPreviewSlots();
    }

    private void StartVisualSlotDrag(int slotIndex, double w, double h, double rad)
    {
        _dragOverlayCanvas.Children.Clear();
        var img = _slotImages[slotIndex];
        if (img == null) return;

        double gw = Math.Min(w, 220);
        double gh = gw * (h / Math.Max(1, w));
        if (gh > 180)
        {
            gh = 180;
            gw = gh * (w / Math.Max(1, h));
        }

        _dragGhostBorder = new Border
        {
            Width = gw,
            Height = gh,
            CornerRadius = new CornerRadius(Math.Min(rad, 12)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
            BorderThickness = new Thickness(2),
            Opacity = 0.85,
            ClipToBounds = true,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Opacity = 0.35, Color = Colors.Black },
            Child = new Image { Source = img, Stretch = Stretch.UniformToFill }
        };

        _dragTargetHighlight = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
            StrokeThickness = 3,
            StrokeDashArray = new DoubleCollection { 5, 3 },
            Fill = new SolidColorBrush(Color.FromArgb(40, 0, 120, 212)),
            Visibility = Visibility.Collapsed
        };

        _dragOverlayCanvas.Children.Add(_dragTargetHighlight);
        _dragOverlayCanvas.Children.Add(_dragGhostBorder);
    }

    private void UpdateVisualSlotDrag(Point cur)
    {
        if (_dragGhostBorder != null)
        {
            Canvas.SetLeft(_dragGhostBorder, cur.X - _dragGhostBorder.Width * 0.5);
            Canvas.SetTop(_dragGhostBorder, cur.Y - _dragGhostBorder.Height * 0.5);
        }

        _dragHoverSlot = -1;
        for (int i = 0; i < _slotDisplayRects.Count; i++)
        {
            if (_slotDisplayRects[i].Contains(cur))
            {
                _dragHoverSlot = i;
                break;
            }
        }

        if (_dragTargetHighlight != null)
        {
            if (_dragHoverSlot >= 0 && _dragHoverSlot != _dragSourceSlot)
            {
                var r = _slotDisplayRects[_dragHoverSlot];
                _dragTargetHighlight.Width = r.Width;
                _dragTargetHighlight.Height = r.Height;
                Canvas.SetLeft(_dragTargetHighlight, r.X);
                Canvas.SetTop(_dragTargetHighlight, r.Y);
                _dragTargetHighlight.Visibility = Visibility.Visible;
            }
            else
            {
                _dragTargetHighlight.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void EndVisualSlotDrag()
    {
        _isDraggingSlot = false;
        _dragHoverSlot = -1;
        _dragGhostBorder = null;
        _dragTargetHighlight = null;
        _dragOverlayCanvas.Children.Clear();
    }

    private void HandleSlotDrop(int targetSlot, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("SnapStudioSlotIndex"))
        {
            int src = (int)e.Data.GetData("SnapStudioSlotIndex");
            if (src != targetSlot && src >= 0 && src < _slotImages.Count)
            {
                (_slotImages[src], _slotImages[targetSlot]) = (_slotImages[targetSlot], _slotImages[src]);
                (_slotTransforms[src], _slotTransforms[targetSlot]) = (_slotTransforms[targetSlot], _slotTransforms[src]);
                _selectedSlot = targetSlot;
                SyncAdjustSliders();
                RebuildPreviewSlots();
            }
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            int idx = targetSlot;
            foreach (string file in files)
            {
                if (idx >= _currentTemplate.Slots.Count) break;
                var bmp = LoadBitmapFromFile(file);
                if (bmp != null)
                {
                    _slotImages[idx++] = bmp;
                }
            }
            RebuildPreviewSlots();
        }
    }

    private void ShowSlotMenu(FrameworkElement anchor, int slotIndex)
    {
        var menu = new ContextMenu();

        var liveCapture = new MenuItem { Header = SnapStudioPlugin.L("现场截图填入此格", "Capture screenshot for slot") };
        liveCapture.Click += (_, _) => CaptureSingleSlot(slotIndex);
        menu.Items.Add(liveCapture);

        var fromFile = new MenuItem { Header = SnapStudioPlugin.L("从本地图片选择...", "Choose image file...") };
        fromFile.Click += (_, _) => PickImageFileForSlot(slotIndex);
        menu.Items.Add(fromFile);

        var fromClipboard = new MenuItem { Header = SnapStudioPlugin.L("从剪贴板粘贴", "Paste from clipboard") };
        fromClipboard.IsEnabled = Clipboard.ContainsImage();
        fromClipboard.Click += (_, _) =>
        {
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img != null)
                {
                    if (!img.IsFrozen) img.Freeze();
                    _slotImages[slotIndex] = img;
                    RebuildPreviewSlots();
                }
            }
        };
        menu.Items.Add(fromClipboard);

        var recent = CaptureHistoryStore.GetEntries();
        if (recent.Count > 0)
        {
            var histMenu = new MenuItem { Header = SnapStudioPlugin.L("从最近截图导入", "Import from recent captures") };
            foreach (var entry in recent.Take(6))
            {
                var item = new MenuItem { Header = $"{entry.CapturedAt:HH:mm:ss} · {entry.ActionLabel} ({(int)Math.Round(entry.SelectionPixelRect.Width)}×{(int)Math.Round(entry.SelectionPixelRect.Height)})" };
                item.Click += (_, _) =>
                {
                    var src = entry.CompositedBitmap ?? entry.Snapshot.Bitmap;
                    _slotImages[slotIndex] = ImageRedactionEngine.RenderFinalImage(src, entry.SelectionPixelRect, entry.Annotations);
                    RebuildPreviewSlots();
                };
                histMenu.Items.Add(item);
            }
            menu.Items.Add(histMenu);
        }

        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }

    private async void CaptureSingleSlot(int slotIndex)
    {
        Hide();
        await System.Threading.Tasks.Task.Delay(180);

        string banner = SnapStudioPlugin.L(
            $"拼图第 {slotIndex + 1} 格：框选后双击或按 Enter 填入，Esc 取消",
            $"Collage slot {slotIndex + 1}: select and press Enter/double-click, Esc to cancel");

        var overlay = new CaptureOverlayWindow(
            _config,
            _host,
            _onPinRequested,
            _onConfigChanged,
            null,
            bmp =>
            {
                if (bmp != null)
                {
                    if (!bmp.IsFrozen) bmp.Freeze();
                    _slotImages[slotIndex] = bmp;
                }
                Show();
                Activate();
                RebuildPreviewSlots();
            },
            banner);
        overlay.Show();
        overlay.Activate();
    }

    private void StartContinuousCapture()
    {
        int total = _currentTemplate.Slots.Count;
        int firstEmpty = -1;
        for (int i = 0; i < total; i++)
        {
            if (_slotImages[i] == null) { firstEmpty = i; break; }
        }
        int startIndex = firstEmpty >= 0 ? firstEmpty : 0;
        CaptureNextContinuousSlot(startIndex, total);
    }

    private async void CaptureNextContinuousSlot(int slotIndex, int totalSlots)
    {
        if (slotIndex >= totalSlots)
        {
            Show();
            Activate();
            RebuildPreviewSlots();
            return;
        }

        if (IsVisible) Hide();
        await System.Threading.Tasks.Task.Delay(200);

        string banner = SnapStudioPlugin.L(
            $"连续截图 [{slotIndex + 1}/{totalSlots}]：框选后双击或按 Enter 填入，Esc 结束并返回拼图",
            $"Continuous [{slotIndex + 1}/{totalSlots}]: press Enter/double-click to add, Esc to finish");

        var overlay = new CaptureOverlayWindow(
            _config,
            _host,
            _onPinRequested,
            _onConfigChanged,
            null,
            bmp =>
            {
                if (bmp == null)
                {
                    Show();
                    Activate();
                    RebuildPreviewSlots();
                    return;
                }

                if (!bmp.IsFrozen) bmp.Freeze();
                _slotImages[slotIndex] = bmp;

                int nextSlot = -1;
                for (int i = slotIndex + 1; i < totalSlots; i++)
                {
                    if (_slotImages[i] == null || i > slotIndex) { nextSlot = i; break; }
                }

                if (nextSlot >= 0 && nextSlot < totalSlots)
                {
                    CaptureNextContinuousSlot(nextSlot, totalSlots);
                }
                else
                {
                    Show();
                    Activate();
                    RebuildPreviewSlots();
                }
            },
            banner);
        overlay.Show();
        overlay.Activate();
    }

    private void PickImageFileForSlot(int slotIndex)
    {
        var dlg = new OpenFileDialog
        {
            Title = SnapStudioPlugin.L("选择图片", "Select Image"),
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != true) return;

        int idx = slotIndex;
        foreach (string file in dlg.FileNames)
        {
            if (idx >= _currentTemplate.Slots.Count) break;
            var bmp = LoadBitmapFromFile(file);
            if (bmp != null) _slotImages[idx++] = bmp;
        }
        RebuildPreviewSlots();
    }

    private static BitmapSource? LoadBitmapFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            int origW = 0;
            using (var fs = File.OpenRead(path))
            {
                var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (dec.Frames.Count > 0) origW = dec.Frames[0].PixelWidth;
            }

            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            if (origW > 1920) bi.DecodePixelWidth = 1920;
            bi.UriSource = new Uri(path, UriKind.Absolute);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private BitmapSource RenderCurrentCollage() =>
        CollageTemplateCatalog.RenderCollage(
            _currentTemplate,
            _slotImages,
            _canvasWidth,
            _canvasHeight,
            _padding,
            _gap,
            _cornerRadius,
            _bgColor,
            _cropToFill,
            _slotTransforms);

    private void SyncAdjustSliders()
    {
        bool hasSlot = _selectedSlot >= 0 && _selectedSlot < _slotImages.Count && _slotImages[_selectedSlot] != null;
        _panXSlider.IsEnabled = hasSlot;
        _panYSlider.IsEnabled = hasSlot;
        _zoomSlider.IsEnabled = hasSlot;

        _updatingAdjustSliders = true;
        try
        {
            if (hasSlot)
            {
                var tf = _slotTransforms[_selectedSlot];
                _panXSlider.Value = tf.OffsetX;
                _panYSlider.Value = tf.OffsetY;
                _zoomSlider.Value = tf.Zoom;
            }
            else
            {
                _panXSlider.Value = 0;
                _panYSlider.Value = 0;
                _zoomSlider.Value = 1.0;
            }
        }
        finally
        {
            _updatingAdjustSliders = false;
        }
    }

    private void ApplyAdjustSliders()
    {
        if (_updatingAdjustSliders) return;
        if (_selectedSlot < 0 || _selectedSlot >= _slotImages.Count || _slotImages[_selectedSlot] == null) return;
        _slotTransforms[_selectedSlot] = new CollageSlotTransform(_panXSlider.Value, _panYSlider.Value, _zoomSlider.Value);
        RebuildPreviewSlots();
    }

    private Border MakeBgSwatch(Color c)
    {
        var swatch = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(c),
            BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = SnapStudioPlugin.L("切换拼图背景色", "Background color")
        };
        swatch.MouseLeftButtonUp += (_, _) =>
        {
            _bgColor = c;
            RebuildPreviewSlots();
        };
        return swatch;
    }

    private static Button MakeCircleOverlayBtn(string symbol, string tooltip)
    {
        var btn = new Button
        {
            Content = symbol,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(185, 15, 23, 42)),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            FocusVisualStyle = null
        };
        btn.Template = CreateRoundedButtonTemplate(12, Color.FromArgb(185, 15, 23, 42), Color.FromArgb(225, 30, 41, 59), Colors.Transparent);
        return btn;
    }

    private static Button MakeActionBtn(string text, bool primary)
    {
        var pal = ThemeHelper.GetCurrentPalette();
        Color normalBg = primary ? Color.FromRgb(0, 120, 212) : pal.SurfaceBg.Color;
        Color hoverBg = primary ? Color.FromRgb(16, 110, 190) : pal.HoverBg.Color;
        Color borderColor = primary ? Colors.Transparent : pal.DialogBorderBrush.Color;

        var btn = new Button
        {
            Content = text,
            Cursor = Cursors.Hand,
            Padding = new Thickness(14, 7, 14, 7),
            MinHeight = 30,
            FontSize = 12.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = primary ? Brushes.White : pal.TextMain,
            Background = new SolidColorBrush(normalBg),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(primary ? 0 : 1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null
        };
        btn.Template = CreateRoundedButtonTemplate(6, normalBg, hoverBg, borderColor);
        return btn;
    }

    private static ControlTemplate CreateRoundedButtonTemplate(double cornerRadius, Color normalBg, Color hoverBg, Color borderColor)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "Bd";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
        borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(normalBg));
        borderFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(borderColor));
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(borderColor == Colors.Transparent ? 0 : 1));
        borderFactory.SetValue(Border.PaddingProperty, new System.Windows.TemplateBindingExtension(Control.PaddingProperty));

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(cpFactory);
        tpl.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hoverBg), "Bd"));
        tpl.Triggers.Add(hoverTrigger);

        return tpl;
    }

    private static void ApplyRoundedComboBoxStyle(ComboBox combo, FluentPalette pal)
    {
        combo.HorizontalContentAlignment = HorizontalAlignment.Center;
        combo.VerticalContentAlignment = VerticalAlignment.Center;
        combo.Foreground = pal.TextMain;
        combo.Background = pal.SurfaceBg;
        combo.BorderBrush = pal.DialogBorderBrush;
        combo.BorderThickness = new Thickness(1);
        combo.FontSize = 12;
        combo.Cursor = Cursors.Hand;
        combo.FocusVisualStyle = null;

        // 下拉按钮模板
        var tbTpl = new ControlTemplate(typeof(System.Windows.Controls.Primitives.ToggleButton));
        var tbBd = new FrameworkElementFactory(typeof(Border));
        tbBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        tbBd.SetValue(Border.BackgroundProperty, pal.SurfaceBg);
        tbBd.SetValue(Border.BorderBrushProperty, pal.DialogBorderBrush);
        tbBd.SetValue(Border.BorderThicknessProperty, new Thickness(1));

        var arrowPath = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        arrowPath.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M0,0 L4,4 L8,0"));
        arrowPath.SetValue(Shape.StrokeProperty, pal.TextMain);
        arrowPath.SetValue(Shape.StrokeThicknessProperty, 1.5);
        arrowPath.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        arrowPath.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        arrowPath.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        arrowPath.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrowPath.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        tbBd.AppendChild(arrowPath);
        tbTpl.VisualTree = tbBd;

        var comboTpl = new ControlTemplate(typeof(ComboBox));
        var rootGrid = new FrameworkElementFactory(typeof(Grid));

        var toggle = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.ToggleButton));
        toggle.SetValue(UIElement.FocusableProperty, false);
        toggle.SetValue(System.Windows.Controls.Primitives.ButtonBase.ClickModeProperty, ClickMode.Press);
        toggle.SetValue(Control.TemplateProperty, tbTpl);
        toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("IsDropDownOpen")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent),
            Mode = System.Windows.Data.BindingMode.TwoWay
        });
        rootGrid.AppendChild(toggle);

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(UIElement.IsHitTestVisibleProperty, false);
        cp.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 22, 0));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetBinding(ContentPresenter.ContentProperty, new System.Windows.Data.Binding("SelectionBoxItem")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        cp.SetBinding(ContentPresenter.ContentTemplateProperty, new System.Windows.Data.Binding("SelectionBoxItemTemplate")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        rootGrid.AppendChild(cp);

        var popup = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.Popup));
        popup.SetValue(System.Windows.Controls.Primitives.Popup.PlacementProperty, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        popup.SetValue(System.Windows.Controls.Primitives.Popup.AllowsTransparencyProperty, true);
        popup.SetValue(UIElement.FocusableProperty, false);
        popup.SetBinding(System.Windows.Controls.Primitives.Popup.IsOpenProperty, new System.Windows.Data.Binding("IsDropDownOpen")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var dropBd = new FrameworkElementFactory(typeof(Border));
        dropBd.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 0));
        dropBd.SetValue(Border.PaddingProperty, new Thickness(4));
        dropBd.SetValue(Border.BackgroundProperty, pal.CardBg);
        dropBd.SetValue(Border.BorderBrushProperty, pal.DialogBorderBrush);
        dropBd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        dropBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        dropBd.SetBinding(FrameworkElement.MinWidthProperty, new System.Windows.Data.Binding("ActualWidth")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        var itemsHost = new FrameworkElementFactory(typeof(StackPanel));
        itemsHost.SetValue(Panel.IsItemsHostProperty, true);
        sv.AppendChild(itemsHost);
        dropBd.AppendChild(sv);
        popup.AppendChild(dropBd);
        rootGrid.AppendChild(popup);

        comboTpl.VisualTree = rootGrid;
        combo.Template = comboTpl;
    }

    private static Slider MakeRoundedSlider(double min, double max, double val, double width)
    {
        var pal = ThemeHelper.GetCurrentPalette();
        string trackBgHex = pal.BorderBrush.Color.ToString();
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = val,
            Width = width,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null
        };

        string xaml = $@"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                 TargetType='Slider'>
    <Grid VerticalAlignment='Center' Height='20'>
        <Border Height='4' CornerRadius='2' Background='{trackBgHex}' VerticalAlignment='Center' />
        <Track x:Name='PART_Track'>
            <Track.DecreaseRepeatButton>
                <RepeatButton Command='{{x:Static Slider.DecreaseLarge}}' Focusable='False'>
                    <RepeatButton.Template>
                        <ControlTemplate TargetType='RepeatButton'>
                            <Border Height='4' CornerRadius='2' Background='#FF0078D4' VerticalAlignment='Center' />
                        </ControlTemplate>
                    </RepeatButton.Template>
                </RepeatButton>
            </Track.DecreaseRepeatButton>
            <Track.IncreaseRepeatButton>
                <RepeatButton Command='{{x:Static Slider.IncreaseLarge}}' Focusable='False'>
                    <RepeatButton.Template>
                        <ControlTemplate TargetType='RepeatButton'>
                            <Border Background='Transparent' Height='16' />
                        </ControlTemplate>
                    </RepeatButton.Template>
                </RepeatButton>
            </Track.IncreaseRepeatButton>
            <Track.Thumb>
                <Thumb Focusable='False'>
                    <Thumb.Template>
                        <ControlTemplate TargetType='Thumb'>
                            <Ellipse Width='14' Height='14' Fill='#FF0078D4' Stroke='White' StrokeThickness='2' />
                        </ControlTemplate>
                    </Thumb.Template>
                </Thumb>
            </Track.Thumb>
        </Track>
    </Grid>
</ControlTemplate>";
        slider.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
        return slider;
    }
}
