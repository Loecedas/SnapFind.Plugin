using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SnapFind.Plugin.Abstractions;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Cursors = System.Windows.Input.Cursors;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace SnapFind.Plugin.SnapStudio;

public partial class CaptureOverlayWindow : Window
{
    private enum OverlayStage
    {
        Selecting,
        Editing
    }

    private readonly SnapStudioConfig _config;
    private readonly IHostServices? _host;
    private readonly Action<BitmapSource, double, double, double?, double?> _onPinRequested;
    private readonly Action<SnapStudioConfig> _onConfigChanged;
    private ScreenSnapshot _snapshot;
    private readonly AnnotationRenderLayer _annotationLayer;
    private readonly byte[] _hoverPixelBuf = new byte[4];
    private readonly byte[] _magSrcBuf = new byte[21 * 15 * 4];

    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    private OverlayStage _stage = OverlayStage.Selecting;
    private enum ResizeHandle
    {
        None,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }

    private bool _isDraggingSelection;
    private bool _isMovingSelection;
    private bool _isResizingSelection;
    private ResizeHandle _activeResizeHandle = ResizeHandle.None;
    private Rect _resizeAnchorRect;
    private Point _resizeStartPixel;
    private bool _isDraggingToolbar;
    private Point? _toolbarManualPosition;
    private Point _toolbarDragStartMouse;
    private Point _toolbarDragStartPos;
    private Point _dragStartPixel;
    private Point _moveOffsetPixel;
    private Rect _selectionPixelRect = Rect.Empty;
    private Rect _hoveredWindowPixelRect = Rect.Empty;
    private WindowCandidate? _hoveredWindowCandidate;
    private BitmapSource? _compositedScreenBitmap;
    private List<WindowCandidate> _windowCandidates = new();
    private bool _windowListOpen;

    private bool _magnifierHexMode = true;
    private Color _lastPickedColor = Colors.Black;
    private readonly WriteableBitmap _magnifierBmp = new(21, 15, 96, 96, PixelFormats.Bgra32, null);
    private readonly byte[] _magnifierBuf = new byte[21 * 15 * 4];
    private readonly SolidColorBrush _magnifierSwatchBrush = new(Colors.Black);
    private int _lastMagPx = -1;
    private int _lastMagPy = -1;
    private Point _lastHoverDip;
    private Point _lastHoverPx;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(1400) };
    private readonly DispatcherTimer _crosshairTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };

    private AnnotationTool _activeTool = AnnotationTool.None;
    private Color _currentColor = Color.FromRgb(0xFF, 0x3B, 0x30);
    private double _currentStrokeThickness = 3.0;
    private int _mosaicBlockSize = 12;
    private int _gaussianRadius = 10;
    private Color _solidBlockColor = Color.FromRgb(0x0F, 0x17, 0x2A);
    private bool _colorPickerForSolid;
    private bool _isDraggingSv;
    private bool _updatingColorPickerUi;
    private double _pickerHue = 206;
    private double _pickerSat = 0.85;
    private double _pickerVal = 0.83;
    private int _stepCounter = 1;

    private sealed record UndoEntry(Action UndoAction, Action RedoAction);
    private readonly List<AnnotationItem> _annotations = new();
    private readonly Stack<UndoEntry> _undoStack = new();
    private readonly Stack<UndoEntry> _redoStack = new();
    private AnnotationItem? _inProgressAnnotation;
    private bool _isDrawingAnnotation;
    private Point _annotationMouseDownPixel;
    private bool _pendingSmartClickCandidate;
    private Point _pendingTextPixel;
    private bool _altMagnifierHeld;
    private bool _altReadyForPeek;
    private AnnotationItem? _selectedTextItem;
    private AnnotationItem? _editingTextItem;
    private bool _isDraggingTextItem;
    private Point _textDragOffsetPixel;
    private Point _textDragOriginalStart;
    private Point _textDragOriginalEnd;
    private Point _textDragStartMousePixel;
    private bool _isResizingAnnotation;
    private ResizeHandle _activeAnnResizeHandle = ResizeHandle.None;
    private Rect _annResizeOriginalBounds;
    private Point _annResizeOriginalStart;
    private Point _annResizeOriginalEnd;
    private double _annResizeOriginalFontSize;
    private double _annResizeOriginalTextBoxWidth;
    private Point _annResizeStartMousePixel;

    private CancellationTokenSource? _detectCts;
    private List<DetectedRegion> _detectedRegions = new();
    private List<DetectedRegion> _currentHoverCandidates = new();
    private int _hoverCandidateIndex;
    private DetectedRegion? _activeHoverRegion;
    private bool _isDetectingRegions;
    private CancellationTokenSource? _uiaScanCts;
    private List<UiElementCandidate> _uiElements = new();
    private UiElementCandidate? _hoveredUiElement;
    private bool _uiElementDetectActive = true;
    private bool _historySavedOnExit;
    private CaptureHistoryEntry? _pendingRestoreHistory;
    private readonly Action<BitmapSource?>? _onCapturedCallback;
    private bool _callbackInvoked;

    private bool _isInlineRecording;
    private bool _isInlineRecordPaused;
    private bool _isInlineExporting;
    private ScreenRecorderSession? _recSession;
    private DispatcherTimer? _recUiTimer;

    private bool _isInitialized;

    public CaptureOverlayWindow(
        SnapStudioConfig config,
        IHostServices? host,
        Action<BitmapSource, double, double, double?, double?> onPinRequested,
        Action<SnapStudioConfig> onConfigChanged,
        CaptureHistoryEntry? initialHistory = null,
        Action<BitmapSource?>? onCapturedCallback = null,
        string? captureBannerText = null)
    {
        _config = config ?? new SnapStudioConfig();
        _host = host;
        _onPinRequested = onPinRequested;
        _onConfigChanged = onConfigChanged;
        _pendingRestoreHistory = initialHistory;
        _onCapturedCallback = onCapturedCallback;

        _mosaicBlockSize = Math.Clamp(_config.DefaultMosaicBlockSize, 4, 48);
        _gaussianRadius = Math.Clamp(_config.DefaultGaussianRadius, 2, 30);
        _currentStrokeThickness = Math.Clamp(_config.DefaultStrokeThickness, 1, 14);
        if (TryParseColor(_config.DefaultStrokeColor, out var parsedColor))
            _currentColor = parsedColor;
        if (TryParseColor(_config.DefaultSolidBlockColor, out var parsedSolidColor))
            _solidBlockColor = parsedSolidColor;

        _snapshot = initialHistory?.LoadFullSnapshot() ?? ScreenCaptureService.CaptureVirtualScreen();

        ThemeHelper.ApplyPaletteResources(this);
        InitializeComponent();
        SolidLightBorderCheck.IsChecked = _config.SolidBlockLightBorder;
        RefreshSwatchSelection(VectorPropsPanel, _config.DefaultStrokeColor, BtnCustomVectorColor, _currentColor);
        RefreshSwatchSelection(SolidColorGroup, _config.DefaultSolidBlockColor, BtnCustomSolidColor, _solidBlockColor);

        MagnifierImage.Source = _magnifierBmp;
        MagnifierColorPreview.Background = _magnifierSwatchBrush;
        if (!string.IsNullOrWhiteSpace(captureBannerText))
        {
            Loaded += (_, _) => ShowColorToast(captureBannerText);
        }
        if (_onCapturedCallback != null)
        {
            Closed += (_, _) =>
            {
                if (!_callbackInvoked)
                {
                    _callbackInvoked = true;
                    _onCapturedCallback(null);
                }
            };
        }
        Closed += (_, _) =>
        {
            _recUiTimer?.Stop();
            _recSession?.Dispose();
            _recSession = null;
            ScreenBackgroundImage.Source = null;
            RedactedSelectionImage.Source = null;
            MagnifierImage.Source = null;
            AnnotationLayerHost.Content = null;
            _compositedScreenBitmap = null;
            _snapshot = null!;
            _windowCandidates.Clear();
            _annotations.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            Content = null;
        };
        _toastTimer.Tick += (_, _) =>
        {
            ColorCopyToast.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };

        if (Application.Current?.MainWindow != null)
        {
            var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow);
            if (dpi.DpiScaleX > 0.1) _dpiScaleX = dpi.DpiScaleX;
            if (dpi.DpiScaleY > 0.1) _dpiScaleY = dpi.DpiScaleY;
        }

        var initialBmp = BuildDpiBitmap(_dpiScaleX, _dpiScaleY);
        _compositedScreenBitmap = initialBmp;
        ScreenBackgroundImage.Source = initialBmp;

        Left = _snapshot.VirtualLeft / _dpiScaleX;
        Top = _snapshot.VirtualTop / _dpiScaleY;
        Width = _snapshot.PixelWidth / _dpiScaleX;
        Height = _snapshot.PixelHeight / _dpiScaleY;

        RootCanvas.Width = Width;
        RootCanvas.Height = Height;
        ScreenBackgroundImage.Width = Width;
        ScreenBackgroundImage.Height = Height;

        _annotationLayer = new AnnotationRenderLayer(() => _annotations, () => _inProgressAnnotation, () => _editingTextItem, () => (_dpiScaleX, _dpiScaleY));
        _annotationLayer.Width = Width;
        _annotationLayer.Height = Height;
        AnnotationLayerHost.Content = _annotationLayer;

        UpdateMaskGeometry(Rect.Empty);

        SmartHoverCheck.IsChecked = _config.SmartHoverDetectionEnabled;
        StrokeSlider.Value = _currentStrokeThickness;
        _uiElementDetectActive = _config.EnableUiElementDetection;
        _altReadyForPeek = !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        ApplyPixelAlignedChrome();

        // 元素变为可见时才实例化模板子树，届时再对齐一次，让按钮、提示条、子栏的圆角也吃上像素对齐
        foreach (var chromeHost in new FrameworkElement[] { ToolbarContainer, PropertySubBar, SelectingHintPill, MagnifierPanel, WindowListPanel })
        {
            chromeHost.IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is true) Dispatcher.BeginInvoke(new Action(ApplyPixelAlignedChrome), System.Windows.Threading.DispatcherPriority.Loaded);
            };
        }

        // ToolTip 是独立的弹出视觉树，遍历不到；用运行时模板给它同样的圆角与内边距
        ApplyToolTipStyle();

        _isInitialized = true;
    }

    private BitmapSource BuildDpiBitmap(double sx, double sy)
    {
        var snap = _snapshot;
        if (snap.Bitmap != null &&
            Math.Abs(sx - 1.0) < 0.001 &&
            Math.Abs(sy - 1.0) < 0.001 &&
            Math.Abs(snap.Bitmap.DpiX - 96.0) < 0.1 &&
            Math.Abs(snap.Bitmap.DpiY - 96.0) < 0.1)
        {
            return snap.Bitmap;
        }
        int totalBytes = snap.Stride * snap.PixelHeight;
        byte[] tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            snap.Bitmap!.CopyPixels(tmp, snap.Stride, 0);
            var bmp = BitmapSource.Create(
                snap.PixelWidth,
                snap.PixelHeight,
                96.0 * sx,
                96.0 * sy,
                PixelFormats.Bgra32,
                null,
                tmp,
                snap.Stride);
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            double actualX = source.CompositionTarget.TransformToDevice.M11;
            double actualY = source.CompositionTarget.TransformToDevice.M22;
            if (Math.Abs(actualX - _dpiScaleX) > 0.001 || Math.Abs(actualY - _dpiScaleY) > 0.001)
            {
                _dpiScaleX = actualX;
                _dpiScaleY = actualY;

                Left = _snapshot.VirtualLeft / _dpiScaleX;
                Top = _snapshot.VirtualTop / _dpiScaleY;
                Width = _snapshot.PixelWidth / _dpiScaleX;
                Height = _snapshot.PixelHeight / _dpiScaleY;

                RootCanvas.Width = Width;
                RootCanvas.Height = Height;
                ScreenBackgroundImage.Width = Width;
                ScreenBackgroundImage.Height = Height;
                _annotationLayer.Width = Width;
                _annotationLayer.Height = Height;

                var sharpBmp = BuildDpiBitmap(_dpiScaleX, _dpiScaleY);
                _compositedScreenBitmap = sharpBmp;
                ScreenBackgroundImage.Source = sharpBmp;
                UpdateMaskGeometry(Rect.Empty);
            }

            ApplyPixelAlignedChrome();
        }

        if (_config.EnableTabWindowPicker)
        {
            // Phase 1 & Phase 2 均放到后台线程，避免首次按快捷键时在 UI 线程同步枚举窗口造成卡顿
            _ = Task.Run(() => WindowService.EnumerateTopLevelWindows(loadIcons: false)).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_windowCandidates.Count == 0) _windowCandidates = t.Result;
                    StartUiElementPreScan();
                }));
            }, TaskScheduler.Default);

            _ = Task.Run(() => WindowService.EnumerateTopLevelWindows(loadIcons: true)).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _windowCandidates = t.Result;
                    if (_windowListOpen) RebuildWindowListItems();
                }));
            }, TaskScheduler.Default);

            SelectingHintPill.Visibility = Visibility.Visible;
            SelectingHintPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(SelectingHintPill, SnapX(Math.Max(12, (Width - SelectingHintPill.DesiredSize.Width) / 2.0)));
            Canvas.SetTop(SelectingHintPill, SnapY(Math.Max(12, Height - SelectingHintPill.DesiredSize.Height - 54)));
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.ForceForegroundWindow(hwnd);
        Activate();
        Focus();
        Keyboard.Focus(this);

        // 窗口首次弹出时立即按当前鼠标位置绘制十字标线，并启动 60Hz 光标跟随定时器，
        // 避免无边框 Topmost 窗口刚通过热键弹出时因焦点切换导致 WPF MouseMove 未触发而十字标线不动。
        if (_pendingRestoreHistory != null)
        {
            var entry = _pendingRestoreHistory;
            _pendingRestoreHistory = null;
            RestoreFromHistory(entry);
            return;
        }

        SyncSelectingHoverFromCursor(force: true);
        _crosshairTimer.Tick += (_, _) => SyncSelectingHoverFromCursor(force: false);
        _crosshairTimer.Start();
    }

    private void SyncSelectingHoverFromCursor(bool force)
    {
        if (_stage != OverlayStage.Selecting || _isDraggingSelection || _windowListOpen) return;
        if (!Win32Native.TryGetCursorPos(out int cx, out int cy)) return;

        var pxPos = new Point(cx - _snapshot.VirtualLeft, cy - _snapshot.VirtualTop);
        if (!force && Math.Abs(pxPos.X - _lastHoverPx.X) < 0.5 && Math.Abs(pxPos.Y - _lastHoverPx.Y) < 0.5) return;

        var dipPos = new Point(pxPos.X / _dpiScaleX, pxPos.Y / _dpiScaleY);
        UpdateSelectingHoverAt(dipPos, pxPos);
    }

    private void UpdateSelectingHoverAt(Point dipPos, Point pxPos)
    {
        UpdateCrosshairLines(dipPos);
        UpdateWindowHoverHighlight(pxPos);
        SampleHoverPixel(dipPos, pxPos);
        if (_config.AlwaysShowMagnifier || _altMagnifierHeld)
        {
            UpdateMagnifier(dipPos, pxPos);
        }
        else
        {
            MagnifierPanel.Visibility = Visibility.Collapsed;
        }
    }

    #region Coordinate Helpers

    private Point DipToPixel(Point dip) => new(dip.X * _dpiScaleX, dip.Y * _dpiScaleY);
    private Rect PixelToDip(Rect px) => new(px.X / _dpiScaleX, px.Y / _dpiScaleY, px.Width / _dpiScaleX, px.Height / _dpiScaleY);

    // 把 DIP 吸附到物理像素边界：非 100% 缩放下 Math.Round(DIP) 会落到半像素，导致圆角与 1px 边框发虚
    private double SnapX(double dip) => _dpiScaleX > 0.1 ? Math.Round(dip * _dpiScaleX) / _dpiScaleX : dip;
    private double SnapY(double dip) => _dpiScaleY > 0.1 ? Math.Round(dip * _dpiScaleY) / _dpiScaleY : dip;

    private Rect SnapRect(Rect dip)
    {
        double left = SnapX(dip.X);
        double top = SnapY(dip.Y);
        return new Rect(left, top, SnapX(dip.X + dip.Width) - left, SnapY(dip.Y + dip.Height) - top);
    }

    private void ApplyPixelAlignedChrome()
    {
        double sx = _dpiScaleX > 0.1 ? _dpiScaleX : 1.0;
        double sy = _dpiScaleY > 0.1 ? _dpiScaleY : 1.0;
        var cardCorner = new CornerRadius(4 / sx);
        var cardBorder = new Thickness(1 / sx);
        var cardBorderBrush = new SolidColorBrush(Color.FromRgb(0xD0, 0xD7, 0xDE));

        var osVer = Environment.OSVersion.Version;
        bool isWin11 = osVer.Major > 10 || (osVer.Major == 10 && osVer.Build >= 22000);
        if (!isWin11) cardCorner = new CornerRadius(0);

        AlignChromeTree(this);

        // Win11 使用 4 物理像素圆角，Win10 遵循系统直角，配合 1 物理像素描边避免四角发虚
        foreach (var card in new[] { MainToolbarBorder, PropertySubBar, HistoryPopup, SelectingHintPill })
        {
            card.CornerRadius = cardCorner;
            card.BorderThickness = cardBorder;
            card.BorderBrush = cardBorderBrush;
        }
        MainToolbarBg.CornerRadius = cardCorner;
        PropertySubBarBg.CornerRadius = cardCorner;
        SnapPadding(MainToolbarBorder, 6, 4);
        SnapPadding(PropertySubBar, 8, 5);
        SnapPadding(SelectingHintPill, 12, 6);

        SnapPadding(HoverElementBadge, 8, 4);
        SnapPadding(SmartHoverBadge, 8, 4);
        SnapPadding(SizeBadge, 8, 4);
        SnapPadding(ColorCopyToast, 14, 8);
        SnapPadding(RecTimerBadge, 8, 4);

        double selDip = Math.Max(1, Math.Round(1.5 * sx)) / sx;
        if (!_isInlineRecording)
        {
            SelectionBorder.BorderThickness = new Thickness(selDip);
        }
    }

    // 递归把所有 Border 的圆角与描边换算成整数物理像素；0 值保持 0，不改变无边框元素
    private void AlignChromeTree(DependencyObject root)
    {
        double sx = _dpiScaleX > 0.1 ? _dpiScaleX : 1.0;
        double sy = _dpiScaleY > 0.1 ? _dpiScaleY : 1.0;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Border border)
            {
                var radius = border.CornerRadius;
                var snapped = new CornerRadius(
                    SnapDim(radius.TopLeft, sx), SnapDim(radius.TopRight, sx),
                    SnapDim(radius.BottomRight, sx), SnapDim(radius.BottomLeft, sx));
                if (!snapped.Equals(radius)) border.CornerRadius = snapped;

                var thickness = border.BorderThickness;
                var snappedThickness = new Thickness(
                    SnapDim(thickness.Left, sy), SnapDim(thickness.Top, sy),
                    SnapDim(thickness.Right, sy), SnapDim(thickness.Bottom, sy));
                if (!snappedThickness.Equals(thickness)) border.BorderThickness = snappedThickness;
            }
            AlignChromeTree(child);
        }
    }

    // 把水平/垂直内边距换算成整数物理像素
    private void SnapPadding(Border element, double horizontal, double vertical)
    {
        double sx = _dpiScaleX > 0.1 ? _dpiScaleX : 1.0;
        double sy = _dpiScaleY > 0.1 ? _dpiScaleY : 1.0;
        element.Padding = new Thickness(
            Math.Max(1, Math.Round(horizontal * sx)) / sx,
            Math.Max(1, Math.Round(vertical * sy)) / sy,
            Math.Max(1, Math.Round(horizontal * sx)) / sx,
            Math.Max(1, Math.Round(vertical * sy)) / sy);
    }

    // ToolTip 不在窗口可视树内，只能用资源给它的模板提供圆角与内边距；失败不影响截图主流程
    // 按物理像素取整的内边距（当前窗口 DPI）
    private Thickness Pad(double horizontal, double vertical)
    {
        double sx = _dpiScaleX > 0.1 ? _dpiScaleX : 1.0;
        double sy = _dpiScaleY > 0.1 ? _dpiScaleY : 1.0;
        double x = Math.Max(1, Math.Round(horizontal * sx)) / sx;
        double y = vertical <= 0 ? 0 : Math.Max(1, Math.Round(vertical * sy)) / sy;
        return new Thickness(x, y, x, y);
    }

    private void ApplyToolTipStyle()
    {
        try
        {
            double sx = _dpiScaleX > 0.1 ? _dpiScaleX : 1.0;
            double sy = _dpiScaleY > 0.1 ? _dpiScaleY : 1.0;
            double padX = Math.Max(1, Math.Round(9 * sx)) / sx;
            double padY = Math.Max(1, Math.Round(5 * sy)) / sy;
            Resources["ChromeTipRadius"] = new CornerRadius(4 / sx);
            Resources["ChromeTipPadding"] = new Thickness(padX, padY, padX, padY);
            double tipBorder = Math.Max(1, Math.Round(sx)) / sx;   // 1 物理像素
            Resources["ChromeTipBorder"] = new Thickness(tipBorder);

            // 按钮高度已固定 28 DIP 并垂直居中，水平留白按物理像素取整
            Resources["ChromeToolPad"] = Pad(8, 0);
            Resources["ChromeActionPad"] = Pad(10, 0);
            Resources["ChromeOutlinePad"] = Pad(10, 0);
            Resources["ChromeKeycapPad"] = new Thickness(
                Math.Max(1, Math.Round(6 * sx)) / sx, 0,
                Math.Max(1, Math.Round(6 * sx)) / sx, Math.Max(1, Math.Round(1 * sy)) / sy);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ToolTip 样式应用失败: " + ex.Message);
        }
    }

    // 0 保持 0；非 0 则取整到最近的整数物理像素（至少 1px）
    private static double SnapDim(double dip, double scale)
    {
        if (dip <= 0) return 0;
        return Math.Max(1, Math.Round(dip * scale)) / scale;
    }

    #endregion

    #region Mouse Interaction

    private void RootCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOf(e.OriginalSource as DependencyObject, ToolbarContainer) ||
            IsDescendantOf(e.OriginalSource as DependencyObject, InlineTextBox))
        {
            return;
        }

        Point dipPos = e.GetPosition(RootCanvas);
        Point pxPos = DipToPixel(dipPos);

        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            var hitAfterCommit = HitTestTextAnnotation(pxPos);
            if (hitAfterCommit != null)
            {
                SelectTextAnnotation(hitAfterCommit);
                _isDraggingTextItem = true;
                _textDragOriginalStart = hitAfterCommit.StartPoint;
                _textDragOffsetPixel = new Point(pxPos.X - hitAfterCommit.StartPoint.X, pxPos.Y - hitAfterCommit.StartPoint.Y);
                RootCanvas.CaptureMouse();
            }
            return;
        }

        if (_stage == OverlayStage.Selecting)
        {
            _isDraggingSelection = true;
            _dragStartPixel = pxPos;
            RootCanvas.CaptureMouse();
            MagnifierPanel.Visibility = Visibility.Collapsed;
            WindowHoverBorder.Visibility = Visibility.Collapsed;
            HideCrosshairLines();
            return;
        }

        if (_activeTool is AnnotationTool.Text or AnnotationTool.None or AnnotationTool.Rectangle or AnnotationTool.Ellipse && _selectionPixelRect.Contains(pxPos))
        {
            var annHandle = HitTestAnnotationResizeHandle(pxPos);
            if (annHandle != ResizeHandle.None && _selectedTextItem != null)
            {
                _isResizingAnnotation = true;
                _activeAnnResizeHandle = annHandle;
                _annResizeStartMousePixel = pxPos;
                _annResizeOriginalStart = _selectedTextItem.StartPoint;
                _annResizeOriginalEnd = _selectedTextItem.EndPoint;
                _annResizeOriginalFontSize = _selectedTextItem.FontSize;
                _annResizeOriginalTextBoxWidth = _selectedTextItem.TextBoxWidth;
                _annResizeOriginalBounds = GetAnnotationBounds(_selectedTextItem);
                RootCanvas.CaptureMouse();
                return;
            }

            var hitItem = _activeTool switch
            {
                AnnotationTool.Text => HitTestTextAnnotation(pxPos),
                AnnotationTool.Rectangle or AnnotationTool.Ellipse => HitTestSelectableShape(pxPos, _activeTool),
                _ => HitTestSelectableAnnotation(pxPos)
            };
            if (hitItem != null)
            {
                if (e.ClickCount == 2 && hitItem.Tool == AnnotationTool.Text)
                {
                    BeginEditExistingText(hitItem);
                    return;
                }
                SelectTextAnnotation(hitItem);
                _isDraggingTextItem = true;
                _textDragOriginalStart = hitItem.StartPoint;
                _textDragOriginalEnd = hitItem.EndPoint;
                _textDragStartMousePixel = pxPos;
                _textDragOffsetPixel = new Point(pxPos.X - hitItem.StartPoint.X, pxPos.Y - hitItem.StartPoint.Y);
                RootCanvas.CaptureMouse();
                return;
            }
            SelectTextAnnotation(null);
        }

        if (e.ClickCount == 2 && _activeTool == AnnotationTool.None && _selectionPixelRect.Contains(pxPos))
        {
            if (_config.AutoCopyOnDoubleClick)
            {
                CompleteAndCopy();
            }
            return;
        }

        if (_activeTool == AnnotationTool.None)
        {
            var hitHandle = HitTestResizeHandle(pxPos);
            if (hitHandle != ResizeHandle.None)
            {
                _isResizingSelection = true;
                _activeResizeHandle = hitHandle;
                _resizeAnchorRect = _selectionPixelRect;
                _resizeStartPixel = pxPos;
                RootCanvas.CaptureMouse();
                return;
            }
            if (_selectionPixelRect.Contains(pxPos))
            {
                _isMovingSelection = true;
                _moveOffsetPixel = new Point(pxPos.X - _selectionPixelRect.X, pxPos.Y - _selectionPixelRect.Y);
                RootCanvas.CaptureMouse();
            }
            return;
        }

        if (!_selectionPixelRect.Contains(pxPos))
            return;

        if (_activeTool == AnnotationTool.Text)
        {
            BeginInlineText(pxPos);
            return;
        }

        if (_activeTool == AnnotationTool.StepNumber)
        {
            var stepItem = new AnnotationItem
            {
                Tool = AnnotationTool.StepNumber,
                StrokeColor = _activeTool == AnnotationTool.SolidBlock ? _solidBlockColor : _currentColor,
                StartPoint = pxPos,
                EndPoint = pxPos,
                FontSize = 16 + _currentStrokeThickness,
                StepIndex = _stepCounter++
            };
            CommitAddAnnotation(stepItem);
            return;
        }

        _annotationMouseDownPixel = pxPos;
        _isDrawingAnnotation = true;
        _pendingSmartClickCandidate = IsRedactionTool(_activeTool) &&
                                      SmartHoverCheck.IsChecked == true &&
                                      _activeHoverRegion != null;

        _inProgressAnnotation = new AnnotationItem
        {
            Tool = _activeTool,
            StrokeColor = _activeTool == AnnotationTool.SolidBlock ? _solidBlockColor : _currentColor,
            DrawLightBorder = _config.SolidBlockLightBorder,
            StrokeThickness = _currentStrokeThickness,
            IsFilled = FillShapeCheck.IsChecked == true,
            StartPoint = pxPos,
            EndPoint = pxPos,
            RedactionStrength = _activeTool == AnnotationTool.Mosaic ? _mosaicBlockSize : _gaussianRadius,
            IsRegionRedaction = IsRedactionTool(_activeTool)
        };

        if (_activeTool is AnnotationTool.Pen or AnnotationTool.Highlighter)
        {
            _inProgressAnnotation.Points.Add(pxPos);
        }

        RootCanvas.CaptureMouse();
    }

    private void RootCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        Point dipPos = e.GetPosition(RootCanvas);
        Point pxPos = DipToPixel(dipPos);

        if (_stage == OverlayStage.Selecting)
        {
            if (_isDraggingSelection)
            {
                var r = MakeRect(_dragStartPixel, pxPos);
                _selectionPixelRect = ClampToScreen(r);
                UpdateSelectionVisuals();
            }
            else
            {
                if (_windowListOpen)
                {
                    MagnifierPanel.Visibility = Visibility.Collapsed;
                    HideCrosshairLines();
                }
                else
                {
                    UpdateSelectingHoverAt(dipPos, pxPos);
                }
            }
            return;
        }

        if (_isResizingAnnotation && _selectedTextItem != null)
        {
            ApplyAnnotationResize(pxPos, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            UpdateTextSelectionBox(_selectedTextItem);
            if (IsRedactionTool(_selectedTextItem.Tool))
                RefreshRedactedSelectionPreview();
            _annotationLayer.InvalidateVisual();
            return;
        }

        if (_isDraggingTextItem && _selectedTextItem != null)
        {
            if (_selectedTextItem.Tool is AnnotationTool.Text or AnnotationTool.StepNumber)
            {
                Point newPt = ClampToRect(
                    new Point(pxPos.X - _textDragOffsetPixel.X, pxPos.Y - _textDragOffsetPixel.Y),
                    _selectionPixelRect);
                _selectedTextItem.StartPoint = newPt;
                _selectedTextItem.EndPoint = newPt;
            }
            else
            {
                double dx = pxPos.X - _textDragStartMousePixel.X;
                double dy = pxPos.Y - _textDragStartMousePixel.Y;
                _selectedTextItem.StartPoint = ClampToRect(new Point(_textDragOriginalStart.X + dx, _textDragOriginalStart.Y + dy), _selectionPixelRect);
                _selectedTextItem.EndPoint = ClampToRect(new Point(_textDragOriginalEnd.X + dx, _textDragOriginalEnd.Y + dy), _selectionPixelRect);
            }
            UpdateTextSelectionBox(_selectedTextItem);
            if (IsRedactionTool(_selectedTextItem.Tool))
                RefreshRedactedSelectionPreview();
            _annotationLayer.InvalidateVisual();
            return;
        }

        if (_isDraggingToolbar)
        {
            ToolbarContainer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size tbSize = ToolbarContainer.DesiredSize;
            double dx = dipPos.X - _toolbarDragStartMouse.X;
            double dy = dipPos.Y - _toolbarDragStartMouse.Y;
            double nx = Math.Clamp(_toolbarDragStartPos.X + dx, 8, Math.Max(8, Width - tbSize.Width - 8));
            double ny = Math.Clamp(_toolbarDragStartPos.Y + dy, 8, Math.Max(8, Height - tbSize.Height - 8));
            _toolbarManualPosition = new Point(nx, ny);
            Canvas.SetLeft(ToolbarContainer, SnapX(nx));
            Canvas.SetTop(ToolbarContainer, SnapY(ny));
            if (_isInlineRecording) ApplyRecordingWindowRegion();
            return;
        }

        if (_isResizingSelection)
        {
            _selectionPixelRect = ComputeResizedRect(_resizeAnchorRect, _activeResizeHandle, pxPos - _resizeStartPixel);
            UpdateSelectionVisuals();
            PositionToolbar();
            RefreshRedactedSelectionPreview();
            return;
        }

        if (_isMovingSelection)
        {
            double nx = Math.Clamp(pxPos.X - _moveOffsetPixel.X, 0, _snapshot.PixelWidth - _selectionPixelRect.Width);
            double ny = Math.Clamp(pxPos.Y - _moveOffsetPixel.Y, 0, _snapshot.PixelHeight - _selectionPixelRect.Height);
            _selectionPixelRect = new Rect(nx, ny, _selectionPixelRect.Width, _selectionPixelRect.Height);
            UpdateSelectionVisuals();
            PositionToolbar();
            RefreshRedactedSelectionPreview();
            return;
        }

        if (_isDrawingAnnotation && _inProgressAnnotation != null)
        {
            Point clamped = ClampToRect(pxPos, _selectionPixelRect);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                Point st = _inProgressAnnotation.StartPoint;
                double dx = clamped.X - st.X;
                double dy = clamped.Y - st.Y;
                if (_inProgressAnnotation.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse)
                {
                    double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    clamped = ClampToRect(new Point(st.X + (dx >= 0 ? side : -side), st.Y + (dy >= 0 ? side : -side)), _selectionPixelRect);
                }
                else if (_inProgressAnnotation.Tool == AnnotationTool.Arrow)
                {
                    double angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4.0)) * (Math.PI / 4.0);
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    clamped = ClampToRect(new Point(st.X + Math.Cos(angle) * len, st.Y + Math.Sin(angle) * len), _selectionPixelRect);
                }
            }
            _inProgressAnnotation.EndPoint = clamped;

            double dragDist = Math.Sqrt(Math.Pow(clamped.X - _annotationMouseDownPixel.X, 2) + Math.Pow(clamped.Y - _annotationMouseDownPixel.Y, 2));
            if (dragDist >= 5.0)
            {
                _pendingSmartClickCandidate = false;
                HideSmartHoverVisual();
            }

            if (_inProgressAnnotation.Tool is AnnotationTool.Pen or AnnotationTool.Highlighter)
            {
                _inProgressAnnotation.Points.Add(clamped);
            }

            _annotationLayer.InvalidateVisual();
            return;
        }

        if (IsRedactionTool(_activeTool) && SmartHoverCheck.IsChecked == true && _selectionPixelRect.Contains(pxPos))
        {
            UpdateSmartHoverDetection(pxPos);
        }
        else
        {
            HideSmartHoverVisual();
        }

        if (_activeTool is AnnotationTool.Text or AnnotationTool.None or AnnotationTool.Rectangle or AnnotationTool.Ellipse && InlineTextBox.Visibility != Visibility.Visible)
        {
            var hoverAnnHandle = _selectionPixelRect.Contains(pxPos) ? HitTestAnnotationResizeHandle(pxPos) : ResizeHandle.None;
            if (hoverAnnHandle != ResizeHandle.None)
            {
                Cursor = GetResizeCursor(hoverAnnHandle);
                return;
            }

            var hoverText = _selectionPixelRect.Contains(pxPos)
                ? (_activeTool switch
                {
                    AnnotationTool.Text => HitTestTextAnnotation(pxPos),
                    AnnotationTool.Rectangle or AnnotationTool.Ellipse => HitTestSelectableShape(pxPos, _activeTool),
                    _ => HitTestSelectableAnnotation(pxPos)
                })
                : null;
            if (hoverText != null)
            {
                Cursor = Cursors.SizeAll;
                UpdateTextSelectionBox(hoverText);
            }
            else
            {
                if (_activeTool == AnnotationTool.None)
                {
                    var hoverHandle = HitTestResizeHandle(pxPos);
                    Cursor = hoverHandle != ResizeHandle.None
                        ? GetResizeCursor(hoverHandle)
                        : (_selectionPixelRect.Contains(pxPos) ? Cursors.SizeAll : Cursors.Arrow);
                }
                else
                {
                    Cursor = _activeTool == AnnotationTool.Text ? Cursors.IBeam : Cursors.Cross;
                }
                UpdateTextSelectionBox(_selectedTextItem);
            }
        }
    }

    private void RootCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (RootCanvas.IsMouseCaptured)
            RootCanvas.ReleaseMouseCapture();

        Point pxPos = DipToPixel(e.GetPosition(RootCanvas));

        if (_stage == OverlayStage.Selecting && _isDraggingSelection)
        {
            _isDraggingSelection = false;

            if (_selectionPixelRect.IsEmpty || _selectionPixelRect.Width < 6 || _selectionPixelRect.Height < 6)
            {
                if (_hoveredUiElement != null && !_hoveredUiElement.BoundsPixels.IsEmpty)
                {
                    _selectionPixelRect = _hoveredUiElement.BoundsPixels;
                    EnterEditingStage();
                    return;
                }
                if (_hoveredWindowCandidate != null && TrySelectWindowCandidate(_hoveredWindowCandidate))
                {
                    return;
                }
                if (!_hoveredWindowPixelRect.IsEmpty)
                {
                    _selectionPixelRect = _hoveredWindowPixelRect;
                }
                else
                {
                    _selectionPixelRect = new Rect(0, 0, _snapshot.PixelWidth, _snapshot.PixelHeight);
                }
            }

            EnterEditingStage();
            return;
        }

        if (_isResizingAnnotation)
        {
            _isResizingAnnotation = false;
            _activeAnnResizeHandle = ResizeHandle.None;
            if (_selectedTextItem != null)
            {
                var item = _selectedTextItem;
                var oldS = _annResizeOriginalStart;
                var oldE = _annResizeOriginalEnd;
                var oldF = _annResizeOriginalFontSize;
                var oldW = _annResizeOriginalTextBoxWidth;
                var newS = item.StartPoint;
                var newE = item.EndPoint;
                var newF = item.FontSize;
                var newW = item.TextBoxWidth;
                if (oldS != newS || oldE != newE || Math.Abs(oldF - newF) > 0.1 || Math.Abs(oldW - newW) > 0.1)
                {
                    PushUndo(
                        () => { item.StartPoint = oldS; item.EndPoint = oldE; item.FontSize = oldF; item.TextBoxWidth = oldW; SelectTextAnnotation(item); if (IsRedactionTool(item.Tool)) RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); },
                        () => { item.StartPoint = newS; item.EndPoint = newE; item.FontSize = newF; item.TextBoxWidth = newW; SelectTextAnnotation(item); if (IsRedactionTool(item.Tool)) RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); });
                }
            }
            UpdateTextSelectionBox(_selectedTextItem);
            return;
        }

        if (_isDraggingTextItem)
        {
            _isDraggingTextItem = false;
            if (_selectedTextItem != null)
            {
                var movedItem = _selectedTextItem;
                var oldStart = _textDragOriginalStart;
                var oldEnd = _textDragOriginalEnd;
                var newStart = movedItem.StartPoint;
                var newEnd = movedItem.EndPoint;
                if (Math.Abs(newStart.X - oldStart.X) >= 1.0 || Math.Abs(newStart.Y - oldStart.Y) >= 1.0)
                {
                    PushUndo(
                        () => { movedItem.StartPoint = oldStart; movedItem.EndPoint = oldEnd; SelectTextAnnotation(movedItem); if (IsRedactionTool(movedItem.Tool)) RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); },
                        () => { movedItem.StartPoint = newStart; movedItem.EndPoint = newEnd; SelectTextAnnotation(movedItem); if (IsRedactionTool(movedItem.Tool)) RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); });
                }
            }
            UpdateTextSelectionBox(_selectedTextItem);
            return;
        }

        if (_isDraggingToolbar)
        {
            _isDraggingToolbar = false;
            return;
        }

        if (_isResizingSelection)
        {
            _isResizingSelection = false;
            _activeResizeHandle = ResizeHandle.None;
            TriggerSmartRegionDetection();
            return;
        }

        if (_isMovingSelection)
        {
            _isMovingSelection = false;
            TriggerSmartRegionDetection();
            return;
        }

        if (_isDrawingAnnotation && _inProgressAnnotation != null)
        {
            _isDrawingAnnotation = false;

            double clickDist = Math.Sqrt(Math.Pow(pxPos.X - _annotationMouseDownPixel.X, 2) + Math.Pow(pxPos.Y - _annotationMouseDownPixel.Y, 2));
            if (IsRedactionTool(_activeTool) && clickDist < 5.0 && TryToggleExistingRedactionAt(pxPos))
            {
                _inProgressAnnotation = null;
                _pendingSmartClickCandidate = false;
                return;
            }

            if (_pendingSmartClickCandidate && _activeHoverRegion != null)
            {
                var region = _activeHoverRegion;
                var smartItem = new AnnotationItem
                {
                    Tool = _activeTool,
                    StrokeColor = _solidBlockColor,
                    DrawLightBorder = _config.SolidBlockLightBorder,
                    StartPoint = region.Bounds.TopLeft,
                    EndPoint = region.Bounds.BottomRight,
                    RedactionStrength = _activeTool == AnnotationTool.Mosaic ? _mosaicBlockSize : _gaussianRadius,
                    IsRegionRedaction = true,
                    DetectedLabel = region.Label
                };

                _inProgressAnnotation = null;
                _pendingSmartClickCandidate = false;
                CommitAddAnnotation(smartItem);
                return;
            }

            var finished = _inProgressAnnotation;
            _inProgressAnnotation = null;

            bool valid = finished.Tool switch
            {
                AnnotationTool.Pen or AnnotationTool.Highlighter => finished.Points.Count >= 2,
                AnnotationTool.Mosaic or AnnotationTool.GaussianBlur =>
                    finished.GetNormalizedRect().Width >= 4 && finished.GetNormalizedRect().Height >= 4,
                _ => Math.Sqrt(Math.Pow(finished.EndPoint.X - finished.StartPoint.X, 2) + Math.Pow(finished.EndPoint.Y - finished.StartPoint.Y, 2)) >= 4
            };

            if (valid)
            {
                CommitAddAnnotation(finished);
                if (finished.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse)
                {
                    SelectTextAnnotation(finished);
                }
            }
            else
            {
                _annotationLayer.InvalidateVisual();
            }
        }
    }

    private void RootCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            InlineTextBox.Visibility = Visibility.Collapsed;
            return;
        }

        if (_stage == OverlayStage.Editing && _activeTool != AnnotationTool.None)
        {
            SetActiveTool(AnnotationTool.None);
            return;
        }

        if (_stage == OverlayStage.Editing)
        {
            ResetToSelectingStage();
            return;
        }

        Close();
    }

    private void ResetToSelectingStage()
    {
        if (!_selectionPixelRect.IsEmpty && _selectionPixelRect.Width >= 8 && _selectionPixelRect.Height >= 8)
        {
            SaveCurrentToHistory("右键回退前缓存");
        }

        _detectCts?.Cancel();
        _stage = OverlayStage.Selecting;
        _selectionPixelRect = Rect.Empty;
        _annotations.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        _toolbarManualPosition = null;
        SelectTextAnnotation(null);
        SetActiveTool(AnnotationTool.None);
        HideSmartHoverVisual();

        HistoryPopup.Visibility = Visibility.Collapsed;
        HoverElementBadge.Visibility = Visibility.Collapsed;
        ToolbarContainer.Visibility = Visibility.Collapsed;
        RedactedSelectionImage.Visibility = Visibility.Collapsed;
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        ResizeHandlesLayer.Visibility = Visibility.Collapsed;
        UpdateMaskGeometry(Rect.Empty);
        SelectingHintPill.Visibility = Visibility.Visible;
        Cursor = Cursors.Cross;
        _annotationLayer.InvalidateVisual();
    }

    #endregion

    #region Stage Transitions & Smart Detection

    private void EnterEditingStage()
    {
        _stage = OverlayStage.Editing;
        SelectingHintPill.Visibility = Visibility.Collapsed;
        MagnifierPanel.Visibility = Visibility.Collapsed;
        HideCrosshairLines();
        WindowHoverBorder.Visibility = Visibility.Collapsed;
        HoverElementBadge.Visibility = Visibility.Collapsed;
        HistoryPopup.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Arrow;

        UpdateSelectionVisuals();
        RefreshRedactedSelectionPreview();

        ToolbarContainer.Visibility = Visibility.Visible;
        PositionToolbar();

        TriggerSmartRegionDetection();
    }

    private void TriggerSmartRegionDetection()
    {
        if (_selectionPixelRect.IsEmpty || _selectionPixelRect.Width < 16 || _selectionPixelRect.Height < 16)
            return;

        _detectCts?.Cancel();
        _detectCts = new CancellationTokenSource();
        var ct = _detectCts.Token;

        _isDetectingRegions = true;
        SmartDetectStatusText.Text = "正在离线分析文字与视觉区块...";

        var rectCopy = _selectionPixelRect;
        var detectTask = SmartRegionDetector.DetectRegionsAsync(_compositedScreenBitmap ?? _snapshot.Bitmap, rectCopy, ct);
        _ = detectTask.ContinueWith(t =>
        {
            if (ct.IsCancellationRequested || t.IsFaulted || t.IsCanceled) return;
            var detected = t.Result;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _detectedRegions = detected;
                _isDetectingRegions = false;
                int sensitiveCount = detected.Count(r => r.IsSensitive);
                SmartDetectStatusText.Text = sensitiveCount > 0
                    ? $"已识别 {detected.Count} 个区域（含 {sensitiveCount} 处敏感信息）· 单击打码 · Tab切换粒度"
                    : $"已识别 {detected.Count} 个区域 · 悬停高亮 · 单击打码 · Tab切换粒度";
            }));
        }, TaskScheduler.Default);
    }

    private void UpdateSmartHoverDetection(Point pxPos)
    {
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var existing = _annotations[i];
            if (!IsRedactionTool(existing.Tool)) continue;
            var er = existing.GetNormalizedRect();
            er.Inflate(2, 2);
            if (er.Contains(pxPos))
            {
                _activeHoverRegion = null;
                _currentHoverCandidates.Clear();
                ShowExistingRedactionHoverHint(er, pxPos);
                return;
            }
        }

        if (_isDetectingRegions || _detectedRegions.Count == 0)
        {
            HideSmartHoverVisual();
            return;
        }

        var hits = SmartRegionDetector.HitTestCandidates(_detectedRegions, pxPos);
        if (hits.Count == 0)
        {
            _currentHoverCandidates.Clear();
            _activeHoverRegion = null;
            HideSmartHoverVisual();
            return;
        }

        if (_currentHoverCandidates.Count != hits.Count || _currentHoverCandidates[0] != hits[0])
        {
            _currentHoverCandidates = hits;
            _hoverCandidateIndex = 0;
        }
        else
        {
            _hoverCandidateIndex %= hits.Count;
        }

        ShowSmartHoverRegion(_currentHoverCandidates[_hoverCandidateIndex], _currentHoverCandidates.Count);
    }

    private void ShowSmartHoverRegion(DetectedRegion region, int overlapCount)
    {
        _activeHoverRegion = region;
        Rect dipRect = PixelToDip(region.Bounds);

        Color accent = region.IsSensitive
            ? Color.FromRgb(0xF5, 0x9E, 0x0B) // Amber for sensitive info
            : (_activeTool == AnnotationTool.GaussianBlur
                ? Color.FromRgb(0xA8, 0x55, 0xF7) // Purple for Gaussian blur
                : Color.FromRgb(0x38, 0xBD, 0xF8)); // Cyan for Mosaic

        var strokeBrush = CreateFrozenBrush(accent);
        var fillBrush = CreateFrozenBrush(Color.FromArgb(42, accent.R, accent.G, accent.B));

        SmartHoverRect.Stroke = strokeBrush;
        SmartHoverRect.Fill = fillBrush;
        SmartHoverRect.Width = Math.Max(4, dipRect.Width);
        SmartHoverRect.Height = Math.Max(4, dipRect.Height);
        Canvas.SetLeft(SmartHoverRect, dipRect.X);
        Canvas.SetTop(SmartHoverRect, dipRect.Y);
        SmartHoverRect.Visibility = Visibility.Visible;

        string modeName = _activeTool switch
        {
            AnnotationTool.GaussianBlur => "高斯模糊",
            AnnotationTool.SolidBlock => "纯色块",
            _ => "马赛克"
        };
        string tabHint = overlapCount > 1 ? $" · Tab切换({(_hoverCandidateIndex + 1)}/{overlapCount})" : "";
        SmartHoverBadgeText.Text = $"{region.Label} → 单击{modeName}{tabHint}";
        SmartHoverBadge.BorderBrush = strokeBrush;
        SmartHoverBadge.Visibility = Visibility.Visible;

        SmartHoverBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double badgeY = Math.Max(4, dipRect.Top - SmartHoverBadge.DesiredSize.Height - 4);
        double badgeX = Math.Clamp(dipRect.Left, 4, Math.Max(4, Width - SmartHoverBadge.DesiredSize.Width - 4));
        Canvas.SetLeft(SmartHoverBadge, SnapX(badgeX));
        Canvas.SetTop(SmartHoverBadge, SnapY(badgeY));
    }

    private void ShowExistingRedactionHoverHint(Rect pxRect, Point pxPos)
    {
        Rect dipRect = PixelToDip(pxRect);
        var redBrush = CreateFrozenBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        SmartHoverRect.Stroke = redBrush;
        SmartHoverRect.Fill = CreateFrozenBrush(Color.FromArgb(20, 0xEF, 0x44, 0x44));
        SmartHoverRect.Width = Math.Max(4, dipRect.Width);
        SmartHoverRect.Height = Math.Max(4, dipRect.Height);
        Canvas.SetLeft(SmartHoverRect, dipRect.X);
        Canvas.SetTop(SmartHoverRect, dipRect.Y);
        SmartHoverRect.Visibility = Visibility.Visible;

        SmartHoverBadgeText.Text = "单击取消打码";
        SmartHoverBadge.BorderBrush = CreateFrozenBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        SmartHoverBadge.Visibility = Visibility.Visible;
        SmartHoverBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        double tipW = SmartHoverBadge.DesiredSize.Width;
        double tipH = SmartHoverBadge.DesiredSize.Height;
        double badgeX = dipRect.Right + 8;
        double badgeY = dipRect.Top + (dipRect.Height - tipH) / 2.0;

        if (badgeX + tipW > Width - 8)
        {
            Point dipCursor = new(pxPos.X / _dpiScaleX, pxPos.Y / _dpiScaleY);
            badgeX = Math.Clamp(dipCursor.X + 12, 4, Math.Max(4, Width - tipW - 4));
            badgeY = Math.Clamp(dipCursor.Y + 16, 4, Math.Max(4, Height - tipH - 4));
        }
        else
        {
            badgeY = Math.Clamp(badgeY, 4, Math.Max(4, Height - tipH - 4));
        }

        Canvas.SetLeft(SmartHoverBadge, SnapX(badgeX));
        Canvas.SetTop(SmartHoverBadge, SnapY(badgeY));
    }

    private void HideSmartHoverVisual()
    {
        SmartHoverRect.Visibility = Visibility.Collapsed;
        SmartHoverBadge.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Visuals, Magnifier & Toolbar Positioning

    private void UpdateCrosshairLines(Point dipPos)
    {
        CrosshairLineV.X1 = dipPos.X;
        CrosshairLineV.X2 = dipPos.X;
        CrosshairLineV.Y1 = 0;
        CrosshairLineV.Y2 = Height;
        CrosshairLineV.Visibility = Visibility.Visible;

        CrosshairLineH.X1 = 0;
        CrosshairLineH.X2 = Width;
        CrosshairLineH.Y1 = dipPos.Y;
        CrosshairLineH.Y2 = dipPos.Y;
        CrosshairLineH.Visibility = Visibility.Visible;
    }

    private void HideCrosshairLines()
    {
        CrosshairLineV.Visibility = Visibility.Collapsed;
        CrosshairLineH.Visibility = Visibility.Collapsed;
    }

    private void StartUiElementPreScan()
    {
        if (!_uiElementDetectActive || _windowCandidates.Count == 0) return;
        _uiaScanCts?.Cancel();
        _uiaScanCts?.Dispose();
        _uiaScanCts = new CancellationTokenSource();
        var ct = _uiaScanCts.Token;
        var ownHwnd = new WindowInteropHelper(this).Handle;
        var snapshotWins = _windowCandidates.ToList();

        _ = UiElementDetector.PreScanVisibleElementsAsync(
                snapshotWins,
                _snapshot.VirtualLeft,
                _snapshot.VirtualTop,
                _snapshot.PixelWidth,
                _snapshot.PixelHeight,
                ownHwnd,
                ct)
            .ContinueWith(t =>
            {
                if (ct.IsCancellationRequested || t.IsFaulted || t.IsCanceled) return;
                var found = t.Result;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _uiElements = found;
                }));
            }, TaskScheduler.Default);
    }

    private void UpdateWindowHoverHighlight(Point pxPos)
    {
        _hoveredWindowCandidate = null;
        _hoveredUiElement = null;
        HoverElementBadge.Visibility = Visibility.Collapsed;

        if (_windowCandidates.Count > 0)
        {
            var ownHwnd = new WindowInteropHelper(this).Handle;
            int sx = (int)Math.Round(_snapshot.VirtualLeft + pxPos.X);
            int sy = (int)Math.Round(_snapshot.VirtualTop + pxPos.Y);
            var hit = WindowService.FindWindowAt(_windowCandidates, sx, sy, ownHwnd);
            if (hit != null)
            {
                _hoveredWindowCandidate = hit;
                var rel = new Rect(
                    hit.Bounds.X - _snapshot.VirtualLeft,
                    hit.Bounds.Y - _snapshot.VirtualTop,
                    hit.Bounds.Width,
                    hit.Bounds.Height);
                rel.Intersect(new Rect(0, 0, _snapshot.PixelWidth, _snapshot.PixelHeight));
                if (!rel.IsEmpty && rel.Width >= 24 && rel.Height >= 24)
                {
                    Rect targetRect = rel;
                    bool holdCtrlForWholeWindow = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
                    if (_uiElementDetectActive && !holdCtrlForWholeWindow && _uiElements.Count > 0)
                    {
                        var el = UiElementDetector.FindBestElementAt(_uiElements, pxPos, hit.Handle, rel);
                        if (el != null)
                        {
                            _hoveredUiElement = el;
                            targetRect = el.BoundsPixels;
                        }
                    }

                    _hoveredWindowPixelRect = targetRect;
                    Rect dipHit = PixelToDip(targetRect);
                    Canvas.SetLeft(WindowHoverBorder, Math.Round(dipHit.X));
                    Canvas.SetTop(WindowHoverBorder, Math.Round(dipHit.Y));
                    WindowHoverBorder.Width = Math.Round(dipHit.Width);
                    WindowHoverBorder.Height = Math.Round(dipHit.Height);
                    WindowHoverBorder.Visibility = Visibility.Visible;

                    if (_hoveredUiElement != null)
                    {
                        HoverElementBadgeText.Text = _hoveredUiElement.FormatBadge();
                        HoverElementBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        double bw = HoverElementBadge.DesiredSize.Width;
                        double bh = HoverElementBadge.DesiredSize.Height;
                        double bx = Math.Clamp(Math.Round(dipHit.X), 6, Math.Max(6, Width - bw - 6));
                        double by = dipHit.Y >= bh + 8 ? Math.Round(dipHit.Y - bh - 4) : Math.Round(dipHit.Bottom + 4);
                        Canvas.SetLeft(HoverElementBadge, SnapX(bx));
                        Canvas.SetTop(HoverElementBadge, SnapY(by));
                        HoverElementBadge.Visibility = Visibility.Visible;
                    }
                    return;
                }
            }
        }

        Rect best = Rect.Empty;
        double minArea = double.MaxValue;

        foreach (var wr in _snapshot.WindowRects)
        {
            if (wr.Contains(pxPos))
            {
                double area = wr.Width * wr.Height;
                if (area < minArea)
                {
                    minArea = area;
                    best = wr;
                }
            }
        }

        _hoveredWindowPixelRect = best;
        if (best.IsEmpty)
        {
            WindowHoverBorder.Visibility = Visibility.Collapsed;
            return;
        }

        Rect dip = PixelToDip(best);
        Canvas.SetLeft(WindowHoverBorder, dip.X);
        Canvas.SetTop(WindowHoverBorder, dip.Y);
        WindowHoverBorder.Width = dip.Width;
        WindowHoverBorder.Height = dip.Height;
        WindowHoverBorder.Visibility = Visibility.Visible;
    }

    private void SampleHoverPixel(Point dipPos, Point pxPos)
    {
        _lastHoverDip = dipPos;
        _lastHoverPx = pxPos;
        int px = Math.Clamp((int)Math.Floor(pxPos.X), 0, _snapshot.PixelWidth - 1);
        int py = Math.Clamp((int)Math.Floor(pxPos.Y), 0, _snapshot.PixelHeight - 1);
        _snapshot.Bitmap.CopyPixels(new Int32Rect(px, py, 1, 1), _hoverPixelBuf, 4, 0);
        _lastPickedColor = Color.FromRgb(_hoverPixelBuf[2], _hoverPixelBuf[1], _hoverPixelBuf[0]);
    }

    private void UpdateMagnifier(Point dipPos, Point pxPos)
    {
        _lastHoverDip = dipPos;
        _lastHoverPx = pxPos;

        int px = Math.Clamp((int)Math.Floor(pxPos.X), 0, _snapshot.PixelWidth - 1);
        int py = Math.Clamp((int)Math.Floor(pxPos.Y), 0, _snapshot.PixelHeight - 1);

        if (px != _lastMagPx || py != _lastMagPy)
        {
            _lastMagPx = px;
            _lastMagPy = py;

            const int magW = 21;
            const int magH = 15;
            const int halfW = 10;
            const int halfH = 7;

            int maxX = _snapshot.PixelWidth - 1;
            int maxY = _snapshot.PixelHeight - 1;
            int minX = Math.Clamp(px - halfW, 0, maxX);
            int maxX2 = Math.Clamp(px + halfW, 0, maxX);
            int minY = Math.Clamp(py - halfH, 0, maxY);
            int maxY2 = Math.Clamp(py + halfH, 0, maxY);
            int rw = maxX2 - minX + 1;
            int rh = maxY2 - minY + 1;
            int srcStride = rw * 4;
            _snapshot.Bitmap.CopyPixels(new Int32Rect(minX, minY, rw, rh), _magSrcBuf, srcStride, 0);

            for (int row = 0; row < magH; row++)
            {
                int sy = Math.Clamp(py - halfH + row, 0, maxY) - minY;
                int srcRow = sy * srcStride;
                int dstRow = row * magW * 4;
                for (int col = 0; col < magW; col++)
                {
                    int sx = Math.Clamp(px - halfW + col, 0, maxX) - minX;
                    int sIdx = srcRow + sx * 4;
                    int dIdx = dstRow + col * 4;
                    _magnifierBuf[dIdx] = _magSrcBuf[sIdx];
                    _magnifierBuf[dIdx + 1] = _magSrcBuf[sIdx + 1];
                    _magnifierBuf[dIdx + 2] = _magSrcBuf[sIdx + 2];
                    _magnifierBuf[dIdx + 3] = 255;
                }
            }

            _magnifierBmp.WritePixels(new Int32Rect(0, 0, magW, magH), _magnifierBuf, magW * 4, 0);

            int centerIdx = (py - minY) * srcStride + (px - minX) * 4;
            _lastPickedColor = Color.FromRgb(_magSrcBuf[centerIdx + 2], _magSrcBuf[centerIdx + 1], _magSrcBuf[centerIdx]);
            _magnifierSwatchBrush.Color = _lastPickedColor;

            MagnifierCoordText.Text = $"X:{px} Y:{py}";
            UpdateMagnifierColorLabel();
        }

        double left = dipPos.X + 18;
        double top = dipPos.Y + 18;
        if (left + 124 > Width) left = dipPos.X - 130;
        if (top + 120 > Height) top = dipPos.Y - 126;

        Canvas.SetLeft(MagnifierPanel, SnapX(Math.Max(4, left)));
        Canvas.SetTop(MagnifierPanel, SnapY(Math.Max(4, top)));
        MagnifierPanel.Visibility = Visibility.Visible;
    }

    private void UpdateMagnifierColorLabel()
    {
        MagnifierColorText.Text = _magnifierHexMode
            ? $"#{_lastPickedColor.R:X2}{_lastPickedColor.G:X2}{_lastPickedColor.B:X2}"
            : $"RGB({_lastPickedColor.R},{_lastPickedColor.G},{_lastPickedColor.B})";
        MagnifierCopyHintText.Text = _magnifierHexMode
            ? SnapStudioPlugin.L("C 复制", "C Copy")
            : "C";
    }

    private void ShowColorToast(string text)
    {
        ColorCopyToastText.Text = text;
        ColorCopyToast.Visibility = Visibility.Visible;
        ColorCopyToast.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(ColorCopyToast, SnapX(Math.Max(12, (Width - ColorCopyToast.DesiredSize.Width) / 2.0)));
        Canvas.SetTop(ColorCopyToast, SnapY(24));
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void UpdateSelectionVisuals()
    {
        if (_selectionPixelRect.IsEmpty)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            UpdateMaskGeometry(Rect.Empty);
            return;
        }

        Rect dip = SnapRect(PixelToDip(_selectionPixelRect));
        UpdateMaskGeometry(dip);

        Canvas.SetLeft(SelectionBorder, dip.X);
        Canvas.SetTop(SelectionBorder, dip.Y);
        SelectionBorder.Width = dip.Width;
        SelectionBorder.Height = dip.Height;
        SelectionBorder.Visibility = Visibility.Visible;

        SizeBadgeText.Text = $"{(int)Math.Round(_selectionPixelRect.Width)} × {(int)Math.Round(_selectionPixelRect.Height)}";
        SizeBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(SizeBadge, SnapX(dip.X));
        Canvas.SetTop(SizeBadge, SnapY(Math.Max(4, dip.Y - 26)));

        if (_stage == OverlayStage.Editing)
        {
            ResizeHandlesLayer.Visibility = Visibility.Visible;
            PositionHandle(HandleTL, dip.Left, dip.Top);
            PositionHandle(HandleT,  dip.Left + dip.Width / 2.0, dip.Top);
            PositionHandle(HandleTR, dip.Right, dip.Top);
            PositionHandle(HandleR,  dip.Right, dip.Top + dip.Height / 2.0);
            PositionHandle(HandleBR, dip.Right, dip.Bottom);
            PositionHandle(HandleB,  dip.Left + dip.Width / 2.0, dip.Bottom);
            PositionHandle(HandleBL, dip.Left, dip.Bottom);
            PositionHandle(HandleL,  dip.Left, dip.Top + dip.Height / 2.0);
        }
        else
        {
            ResizeHandlesLayer.Visibility = Visibility.Collapsed;
        }
    }

    private static void PositionHandle(FrameworkElement handle, double cx, double cy)
    {
        Canvas.SetLeft(handle, cx - handle.Width / 2.0);
        Canvas.SetTop(handle, cy - handle.Height / 2.0);
    }

    private void UpdateMaskGeometry(Rect selectionDip)
    {
        var full = new RectangleGeometry(new Rect(0, 0, Width, Height));
        if (selectionDip.IsEmpty || selectionDip.Width <= 0 || selectionDip.Height <= 0)
        {
            MaskPath.Data = full;
            return;
        }

        var hole = new RectangleGeometry(selectionDip);
        MaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
    }

    private void RefreshRedactedSelectionPreview()
    {
        if (_selectionPixelRect.IsEmpty || _selectionPixelRect.Width < 1 || _selectionPixelRect.Height < 1)
        {
            RedactedSelectionImage.Visibility = Visibility.Collapsed;
            return;
        }

        bool hasRedaction = _annotations.Any(a => IsRedactionTool(a.Tool));
        if (!hasRedaction)
        {
            RedactedSelectionImage.Visibility = Visibility.Collapsed;
            return;
        }

        var redactedBmp = ImageRedactionEngine.BuildRedactedOverlayBitmap(_compositedScreenBitmap ?? _snapshot.Bitmap, _selectionPixelRect, _annotations);
        RedactedSelectionImage.Source = redactedBmp;

        Rect dip = PixelToDip(_selectionPixelRect);
        Canvas.SetLeft(RedactedSelectionImage, dip.X);
        Canvas.SetTop(RedactedSelectionImage, dip.Y);
        RedactedSelectionImage.Width = dip.Width;
        RedactedSelectionImage.Height = dip.Height;
        RedactedSelectionImage.Visibility = Visibility.Visible;
    }

    private void PositionToolbar()
    {
        if (_selectionPixelRect.IsEmpty) return;

        Rect dip = PixelToDip(_selectionPixelRect);
        ToolbarContainer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Size tbSize = ToolbarContainer.DesiredSize;

        double left, top;
        if (_toolbarManualPosition.HasValue)
        {
            left = Math.Clamp(_toolbarManualPosition.Value.X, 8, Math.Max(8, Width - tbSize.Width - 8));
            top = Math.Clamp(_toolbarManualPosition.Value.Y, 8, Math.Max(8, Height - tbSize.Height - 8));
        }
        else
        {
            left = Math.Clamp(dip.Right - tbSize.Width, 8, Math.Max(8, Width - tbSize.Width - 8));
            top = dip.Bottom + 8;

            if (top + tbSize.Height > Height - 8)
            {
                top = dip.Top - tbSize.Height - 8;
            }
            if (top < 8)
            {
                top = Math.Max(8, dip.Bottom - tbSize.Height - 8);
            }
        }

        Canvas.SetLeft(ToolbarContainer, SnapX(left));
        Canvas.SetTop(ToolbarContainer, SnapY(top));
    }

    #endregion

    #region Toolbar & Keyboard Events

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        AnnotationTool target = btn.Name switch
        {
            nameof(BtnRect) => AnnotationTool.Rectangle,
            nameof(BtnEllipse) => AnnotationTool.Ellipse,
            nameof(BtnArrow) => AnnotationTool.Arrow,
            nameof(BtnPen) => AnnotationTool.Pen,
            nameof(BtnHighlighter) => AnnotationTool.Highlighter,
            nameof(BtnText) => AnnotationTool.Text,
            nameof(BtnStep) => AnnotationTool.StepNumber,
            nameof(BtnMosaic) => AnnotationTool.Mosaic,
            nameof(BtnGaussian) => AnnotationTool.GaussianBlur,
            nameof(BtnSolid) => AnnotationTool.SolidBlock,
            _ => AnnotationTool.None
        };

        SetActiveTool(_activeTool == target ? AnnotationTool.None : target);
    }

    private void SetActiveTool(AnnotationTool tool)
    {
        _activeTool = tool;
        if (tool != AnnotationTool.None && _selectedTextItem != null && _selectedTextItem.Tool != tool)
            SelectTextAnnotation(null);

        foreach (var b in new[] { BtnRect, BtnEllipse, BtnArrow, BtnPen, BtnHighlighter, BtnText, BtnStep, BtnMosaic, BtnGaussian, BtnSolid })
        {
            b.Tag = null;
        }

        Button? activeBtn = tool switch
        {
            AnnotationTool.Rectangle => BtnRect,
            AnnotationTool.Ellipse => BtnEllipse,
            AnnotationTool.Arrow => BtnArrow,
            AnnotationTool.Pen => BtnPen,
            AnnotationTool.Highlighter => BtnHighlighter,
            AnnotationTool.Text => BtnText,
            AnnotationTool.StepNumber => BtnStep,
            AnnotationTool.Mosaic => BtnMosaic,
            AnnotationTool.GaussianBlur => BtnGaussian,
            AnnotationTool.SolidBlock => BtnSolid,
            _ => null
        };

        if (activeBtn != null)
            activeBtn.Tag = "Active";

        Cursor = tool == AnnotationTool.None ? Cursors.Arrow : Cursors.Cross;

        if (tool == AnnotationTool.None)
        {
            PropertySubBar.Visibility = Visibility.Collapsed;
            HideSmartHoverVisual();
        }
        else if (IsRedactionTool(tool))
        {
            PropertySubBar.Visibility = Visibility.Visible;
            VectorPropsPanel.Visibility = Visibility.Collapsed;
            RedactionPropsPanel.Visibility = Visibility.Visible;

            if (tool == AnnotationTool.SolidBlock)
            {
                RedactionStrengthGroup.Visibility = Visibility.Collapsed;
                SolidColorGroup.Visibility = Visibility.Visible;
            }
            else if (tool == AnnotationTool.Mosaic)
            {
                SolidColorGroup.Visibility = Visibility.Collapsed;
                RedactionStrengthGroup.Visibility = Visibility.Visible;
                RedactionStrengthSlider.Minimum = 4;
                RedactionStrengthSlider.Maximum = 48;
                RedactionStrengthSlider.Value = _mosaicBlockSize;
                RedactionStrengthLabel.Text = $"马赛克块: {_mosaicBlockSize}px";
            }
            else
            {
                SolidColorGroup.Visibility = Visibility.Collapsed;
                RedactionStrengthGroup.Visibility = Visibility.Visible;
                RedactionStrengthSlider.Minimum = 2;
                RedactionStrengthSlider.Maximum = 30;
                RedactionStrengthSlider.Value = _gaussianRadius;
                RedactionStrengthLabel.Text = $"模糊半径: {_gaussianRadius}px";
            }
        }
        else
        {
            PropertySubBar.Visibility = Visibility.Visible;
            RedactionPropsPanel.Visibility = Visibility.Collapsed;
            VectorPropsPanel.Visibility = Visibility.Visible;
            StrokeSliderLabel.Text = tool is AnnotationTool.Text or AnnotationTool.StepNumber ? "大小" : "粗细";
            FillShapeCheck.Visibility = tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse
                ? Visibility.Visible
                : Visibility.Collapsed;
            TextBgCheck.Visibility = tool == AnnotationTool.Text
                ? Visibility.Visible
                : Visibility.Collapsed;
            HideSmartHoverVisual();
        }

        PositionToolbar();
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && (btn.CommandParameter ?? btn.Tag) is string hex && TryParseColor(hex, out var c))
        {
            ApplyVectorColor(c, hex);
        }
    }

    private void ApplyVectorColor(Color c, string hex)
    {
        _currentColor = c;
        _config.DefaultStrokeColor = hex;
        InlineTextBox.Foreground = CreateFrozenBrush(c);
        if (_selectedTextItem != null)
        {
            _selectedTextItem.StrokeColor = c;
            _annotationLayer.InvalidateVisual();
        }
        RefreshSwatchSelection(VectorPropsPanel, hex, BtnCustomVectorColor, c);
        _onConfigChanged(_config);
    }

    private void StrokeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitialized) return;
        _currentStrokeThickness = e.NewValue;
        _config.DefaultStrokeThickness = _currentStrokeThickness;

        double dipFontSize = 14 + _currentStrokeThickness * 1.6;
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            InlineTextBox.FontSize = dipFontSize;
        }
        if (_selectedTextItem != null)
        {
            if (_selectedTextItem.Tool == AnnotationTool.Text)
            {
                _selectedTextItem.FontSize = dipFontSize * _dpiScaleX;
            }
            else if (_selectedTextItem.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse or AnnotationTool.Arrow or AnnotationTool.Pen or AnnotationTool.Highlighter)
            {
                _selectedTextItem.StrokeThickness = _currentStrokeThickness;
            }
            UpdateTextSelectionBox(_selectedTextItem);
            _annotationLayer.InvalidateVisual();
        }
    }

    private void FillShapeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _selectedTextItem == null) return;
        if (_selectedTextItem.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse)
        {
            _selectedTextItem.IsFilled = FillShapeCheck.IsChecked == true;
            _annotationLayer.InvalidateVisual();
        }
    }

    private void TextBgCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        bool hasBg = TextBgCheck.IsChecked == true;
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            InlineTextBox.Background = hasBg
                ? CreateFrozenBrush(Color.FromArgb(196, 15, 23, 42))
                : Brushes.Transparent;
        }
        if (_selectedTextItem != null && _selectedTextItem.Tool == AnnotationTool.Text)
        {
            _selectedTextItem.TextHasBackground = hasBg;
            UpdateTextSelectionBox(_selectedTextItem);
            _annotationLayer.InvalidateVisual();
        }
    }

    private void RedactionStrengthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitialized || RedactionStrengthLabel == null) return;
        int val = (int)Math.Round(e.NewValue);
        if (_activeTool == AnnotationTool.Mosaic)
        {
            _mosaicBlockSize = val;
            _config.DefaultMosaicBlockSize = val;
            RedactionStrengthLabel.Text = $"马赛克块: {val}px";
        }
        else if (_activeTool == AnnotationTool.GaussianBlur)
        {
            _gaussianRadius = val;
            _config.DefaultGaussianRadius = val;
            RedactionStrengthLabel.Text = $"模糊半径: {val}px";
        }
    }

    private void SmartHoverCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        bool enabled = SmartHoverCheck.IsChecked == true;
        _config.SmartHoverDetectionEnabled = enabled;
        _onConfigChanged(_config);
        if (!enabled) HideSmartHoverVisual();
    }

    private void SolidColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && (btn.CommandParameter ?? btn.Tag) is string hex && TryParseColor(hex, out var c))
        {
            ApplySolidBlockColor(c, hex);
        }
    }

    private void ApplySolidBlockColor(Color c, string hex)
    {
        _solidBlockColor = c;
        _config.DefaultSolidBlockColor = hex;
        RefreshSwatchSelection(SolidColorGroup, hex, BtnCustomSolidColor, c);
        _onConfigChanged(_config);
        ShowColorToast($"已切换遮盖色：{hex}");
    }

    private void SolidLightBorderCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _config.SolidBlockLightBorder = SolidLightBorderCheck.IsChecked == true;
        _onConfigChanged(_config);
    }

    private static string NormalizeRgbHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "";
        string h = hex.Trim().TrimStart('#').ToUpperInvariant();
        if (h.Length == 8) h = h.Substring(2);
        return "#" + h;
    }

    private static void RefreshSwatchSelection(System.Windows.Controls.Panel panel, string activeHex, Button customBtn, Color activeColor)
    {
        string targetNorm = NormalizeRgbHex(activeHex);
        bool matchedPreset = false;
        foreach (var child in panel.Children)
        {
            if (child is not Button b || ReferenceEquals(b, customBtn)) continue;
            if (b.CommandParameter is string pHex && string.Equals(NormalizeRgbHex(pHex), targetNorm, StringComparison.OrdinalIgnoreCase))
            {
                b.Tag = "Selected";
                matchedPreset = true;
            }
            else
            {
                b.Tag = null;
            }
        }
        customBtn.Tag = matchedPreset ? null : "Selected";
        customBtn.Background = matchedPreset
            ? CreateFrozenBrush(Color.FromRgb(0xF1, 0xF5, 0xF9))
            : CreateFrozenBrush(activeColor);
    }

    private void CustomVectorColor_Click(object sender, RoutedEventArgs e)
    {
        OpenColorPicker(forSolid: false, BtnCustomVectorColor, _currentColor);
    }

    private void CustomSolidColor_Click(object sender, RoutedEventArgs e)
    {
        OpenColorPicker(forSolid: true, BtnCustomSolidColor, _solidBlockColor);
    }

    private void OpenColorPicker(bool forSolid, Button anchor, Color initialColor)
    {
        _colorPickerForSolid = forSolid;
        ColorPickerTitleText.Text = forSolid ? "自定义遮盖色" : "自定义标注色";
        RgbToHsv(initialColor, out _pickerHue, out _pickerSat, out _pickerVal);
        _updatingColorPickerUi = true;
        ColorHueSlider.Value = _pickerHue;
        _updatingColorPickerUi = false;
        UpdateColorPickerVisuals();
        ColorPickerPopup.PlacementTarget = anchor;
        ColorPickerPopup.IsOpen = true;
    }

    private void CloseColorPicker_Click(object sender, RoutedEventArgs e)
    {
        ColorPickerPopup.IsOpen = false;
    }

    private void ConfirmColorPicker_Click(object sender, RoutedEventArgs e)
    {
        string raw = ColorPickerHexBox.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (TryParseColor(raw, out var c))
        {
            string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (_colorPickerForSolid)
                ApplySolidBlockColor(c, hex);
            else
                ApplyVectorColor(c, hex);
        }
        ColorPickerPopup.IsOpen = false;
    }

    private void ColorHueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitialized || _updatingColorPickerUi) return;
        _pickerHue = e.NewValue;
        UpdateColorPickerVisuals();
    }

    private void ColorPickerHexBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_isInitialized || _updatingColorPickerUi) return;
        string raw = ColorPickerHexBox.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (raw.Length == 7 && TryParseColor(raw, out var c))
        {
            RgbToHsv(c, out _pickerHue, out _pickerSat, out _pickerVal);
            _updatingColorPickerUi = true;
            ColorHueSlider.Value = _pickerHue;
            UpdateColorPickerVisuals(skipHexBox: true);
            _updatingColorPickerUi = false;
        }
    }

    private void ColorSvCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSv = true;
        ColorSvCanvas.CaptureMouse();
        UpdateSvFromPoint(e.GetPosition(ColorSvCanvas));
    }

    private void ColorSvCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingSv)
            UpdateSvFromPoint(e.GetPosition(ColorSvCanvas));
    }

    private void ColorSvCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingSv)
        {
            _isDraggingSv = false;
            ColorSvCanvas.ReleaseMouseCapture();
        }
    }

    private void UpdateSvFromPoint(Point p)
    {
        double w = Math.Max(1, ColorSvCanvas.ActualWidth > 0 ? ColorSvCanvas.ActualWidth : 204);
        double h = Math.Max(1, ColorSvCanvas.ActualHeight > 0 ? ColorSvCanvas.ActualHeight : 110);
        _pickerSat = Math.Clamp(p.X / w, 0, 1);
        _pickerVal = Math.Clamp(1.0 - p.Y / h, 0, 1);
        UpdateColorPickerVisuals();
    }

    private void UpdateColorPickerVisuals(bool skipHexBox = false)
    {
        Color pureHue = HsvToRgb(_pickerHue, 1.0, 1.0);
        ColorSvCanvas.Background = CreateFrozenBrush(pureHue);

        double w = ColorSvCanvas.ActualWidth > 0 ? ColorSvCanvas.ActualWidth : 204;
        double h = ColorSvCanvas.ActualHeight > 0 ? ColorSvCanvas.ActualHeight : 110;
        Canvas.SetLeft(ColorSvThumb, _pickerSat * w - 6);
        Canvas.SetTop(ColorSvThumb, (1.0 - _pickerVal) * h - 6);

        Color chosen = HsvToRgb(_pickerHue, _pickerSat, _pickerVal);
        ColorPickerPreviewDot.Fill = CreateFrozenBrush(chosen);
        if (!skipHexBox)
        {
            _updatingColorPickerUi = true;
            ColorPickerHexBox.Text = $"#{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}";
            _updatingColorPickerUi = false;
        }
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255), 0, 255));
    }

    private static void RgbToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        v = max;
        s = max <= 0.0001 ? 0 : d / max;
        if (d <= 0.0001) { h = 0; return; }
        if (Math.Abs(max - r) < 0.0001) h = 60.0 * (((g - b) / d) % 6);
        else if (Math.Abs(max - g) < 0.0001) h = 60.0 * ((b - r) / d + 2);
        else h = 60.0 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }

    private void ToolbarDragGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingToolbar = true;
        _toolbarDragStartMouse = e.GetPosition(RootCanvas);
        double curLeft = Canvas.GetLeft(ToolbarContainer);
        double curTop = Canvas.GetTop(ToolbarContainer);
        _toolbarDragStartPos = new Point(double.IsNaN(curLeft) ? 8 : curLeft, double.IsNaN(curTop) ? 8 : curTop);
        RootCanvas.CaptureMouse();
        e.Handled = true;
    }



    private bool TryToggleExistingRedactionAt(Point pxPos)
    {
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var item = _annotations[i];
            if (!IsRedactionTool(item.Tool)) continue;
            var r = item.GetNormalizedRect();
            r.Inflate(2, 2);
            if (r.Contains(pxPos))
            {
                int idx = i;
                _annotations.RemoveAt(idx);
                PushUndo(
                    () =>
                    {
                        _annotations.Insert(Math.Clamp(idx, 0, _annotations.Count), item);
                        RefreshRedactedSelectionPreview();
                        _annotationLayer.InvalidateVisual();
                    },
                    () =>
                    {
                        _annotations.Remove(item);
                        RefreshRedactedSelectionPreview();
                        _annotationLayer.InvalidateVisual();
                    });
                RefreshRedactedSelectionPreview();
                _annotationLayer.InvalidateVisual();
                return true;
            }
        }
        return false;
    }

    private void RedactAllSensitive_Click(object sender, RoutedEventArgs e)
    {
        var sensitiveRegions = _detectedRegions
            .Where(r => r.IsSensitive && r.Kind == DetectedRegionKind.SensitiveText)
            .Where(r => !_annotations.Any(a => IsRedactionTool(a.Tool) && ComputeIoU(a.GetNormalizedRect(), r.Bounds) > 0.65))
            .ToList();

        if (sensitiveRegions.Count == 0)
        {
            ShowColorToast("当前选区无新增敏感信息需要打码");
            return;
        }

        var tool = _activeTool is AnnotationTool.GaussianBlur or AnnotationTool.SolidBlock
            ? _activeTool
            : AnnotationTool.Mosaic;
        int strength = tool == AnnotationTool.Mosaic ? _mosaicBlockSize : _gaussianRadius;

        var batch = sensitiveRegions.Select(r => new AnnotationItem
        {
            Tool = tool,
            StrokeColor = _solidBlockColor,
            DrawLightBorder = _config.SolidBlockLightBorder,
            StartPoint = r.Bounds.TopLeft,
            EndPoint = r.Bounds.BottomRight,
            RedactionStrength = strength,
            IsRegionRedaction = true,
            DetectedLabel = r.Label
        }).ToList();

        _annotations.AddRange(batch);
        PushUndo(
            () => { foreach (var b in batch) _annotations.Remove(b); RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); },
            () => { _annotations.AddRange(batch); RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); });
        RefreshRedactedSelectionPreview();
        _annotationLayer.InvalidateVisual();
        ShowColorToast($"已自动打码 {sensitiveRegions.Count} 处敏感信息");
    }

    private ResizeHandle HitTestResizeHandle(Point pxPos)
    {
        if (_selectionPixelRect.IsEmpty) return ResizeHandle.None;
        double tol = 8.0 * _dpiScaleX;
        double left = _selectionPixelRect.Left;
        double right = _selectionPixelRect.Right;
        double top = _selectionPixelRect.Top;
        double bottom = _selectionPixelRect.Bottom;

        bool nearLeft = Math.Abs(pxPos.X - left) <= tol && pxPos.Y >= top - tol && pxPos.Y <= bottom + tol;
        bool nearRight = Math.Abs(pxPos.X - right) <= tol && pxPos.Y >= top - tol && pxPos.Y <= bottom + tol;
        bool nearTop = Math.Abs(pxPos.Y - top) <= tol && pxPos.X >= left - tol && pxPos.X <= right + tol;
        bool nearBottom = Math.Abs(pxPos.Y - bottom) <= tol && pxPos.X >= left - tol && pxPos.X <= right + tol;

        if (nearTop && nearLeft) return ResizeHandle.TopLeft;
        if (nearTop && nearRight) return ResizeHandle.TopRight;
        if (nearBottom && nearRight) return ResizeHandle.BottomRight;
        if (nearBottom && nearLeft) return ResizeHandle.BottomLeft;
        if (nearTop) return ResizeHandle.Top;
        if (nearBottom) return ResizeHandle.Bottom;
        if (nearLeft) return ResizeHandle.Left;
        if (nearRight) return ResizeHandle.Right;
        return ResizeHandle.None;
    }

    private static System.Windows.Input.Cursor GetResizeCursor(ResizeHandle handle) => handle switch
    {
        ResizeHandle.TopLeft or ResizeHandle.BottomRight => Cursors.SizeNWSE,
        ResizeHandle.TopRight or ResizeHandle.BottomLeft => Cursors.SizeNESW,
        ResizeHandle.Top or ResizeHandle.Bottom => Cursors.SizeNS,
        ResizeHandle.Left or ResizeHandle.Right => Cursors.SizeWE,
        _ => Cursors.Arrow
    };

    private Rect ComputeResizedRect(Rect anchor, ResizeHandle handle, Vector delta)
    {
        const double minSize = 24.0;
        double left = anchor.Left;
        double top = anchor.Top;
        double right = anchor.Right;
        double bottom = anchor.Bottom;

        if (handle is ResizeHandle.Left or ResizeHandle.TopLeft or ResizeHandle.BottomLeft)
            left = Math.Clamp(anchor.Left + delta.X, 0, right - minSize);
        if (handle is ResizeHandle.Right or ResizeHandle.TopRight or ResizeHandle.BottomRight)
            right = Math.Clamp(anchor.Right + delta.X, left + minSize, _snapshot.PixelWidth);
        if (handle is ResizeHandle.Top or ResizeHandle.TopLeft or ResizeHandle.TopRight)
            top = Math.Clamp(anchor.Top + delta.Y, 0, bottom - minSize);
        if (handle is ResizeHandle.Bottom or ResizeHandle.BottomLeft or ResizeHandle.BottomRight)
            bottom = Math.Clamp(anchor.Bottom + delta.Y, top + minSize, _snapshot.PixelHeight);

        return new Rect(left, top, right - left, bottom - top);
    }

    private static double ComputeIoU(Rect a, Rect b)
    {
        var inter = Rect.Intersect(a, b);
        if (inter.IsEmpty) return 0;
        double interArea = inter.Width * inter.Height;
        double unionArea = a.Width * a.Height + b.Width * b.Height - interArea;
        return unionArea <= 0 ? 0 : interArea / unionArea;
    }

    private AnnotationItem? HitTestTextAnnotation(Point pxPos)
    {
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var item = _annotations[i];
            if (item.Tool != AnnotationTool.Text || string.IsNullOrWhiteSpace(item.Text))
                continue;
            var bounds = ImageRedactionEngine.MeasureTextAnnotationBounds(item);
            bounds.Inflate(6 * _dpiScaleX, 4 * _dpiScaleY);
            if (bounds.Contains(pxPos))
                return item;
        }
        return null;
    }

    private void SelectTextAnnotation(AnnotationItem? item)
    {
        _selectedTextItem = item;
        if (item != null)
        {
            if (item.Tool == AnnotationTool.Text)
            {
                TextBgCheck.Visibility = Visibility.Visible;
                TextBgCheck.IsChecked = item.TextHasBackground;
            }
            else if (item.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse)
            {
                FillShapeCheck.Visibility = Visibility.Visible;
                FillShapeCheck.IsChecked = item.IsFilled;
            }
        }
        else if (_activeTool == AnnotationTool.None)
        {
            TextBgCheck.Visibility = Visibility.Collapsed;
            FillShapeCheck.Visibility = Visibility.Collapsed;
        }
        UpdateTextSelectionBox(item);
    }

    private AnnotationItem? HitTestSelectableShape(Point pxPos, AnnotationTool tool)
    {
        double padX = 8 * _dpiScaleX;
        double padY = 8 * _dpiScaleY;
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var item = _annotations[i];
            if (item.Tool != tool) continue;
            var r = item.GetNormalizedRect();
            r.Inflate(padX, padY);
            if (r.Contains(pxPos)) return item;
        }
        return null;
    }

    private Rect GetAnnotationBounds(AnnotationItem item)
    {
        if (item.Tool == AnnotationTool.Text)
        {
            return string.IsNullOrWhiteSpace(item.Text)
                ? Rect.Empty
                : ImageRedactionEngine.MeasureTextAnnotationBounds(item);
        }
        if (item.Tool == AnnotationTool.StepNumber)
        {
            double r = 16 * _dpiScaleX;
            return new Rect(item.StartPoint.X - r, item.StartPoint.Y - r, r * 2, r * 2);
        }
        if (item.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse or AnnotationTool.Arrow or AnnotationTool.SolidBlock)
        {
            return item.GetNormalizedRect();
        }
        return Rect.Empty;
    }

    private ResizeHandle HitTestAnnotationResizeHandle(Point pxPos)
    {
        if (_selectedTextItem == null || AnnotationHandlesLayer.Visibility != Visibility.Visible)
            return ResizeHandle.None;

        var bounds = GetAnnotationBounds(_selectedTextItem);
        if (bounds.IsEmpty) return ResizeHandle.None;

        Rect dip = PixelToDip(bounds);
        dip.Inflate(4, 3);
        Point dipPos = new Point(pxPos.X / _dpiScaleX, pxPos.Y / _dpiScaleY);
        const double hitR = 9.0;

        bool isText = _selectedTextItem.Tool == AnnotationTool.Text;
        (ResizeHandle handle, Point pt)[] pts = isText
            ? new[]
            {
                (ResizeHandle.TopLeft, dip.TopLeft),
                (ResizeHandle.TopRight, dip.TopRight),
                (ResizeHandle.Right, new Point(dip.Right, dip.Top + dip.Height / 2)),
                (ResizeHandle.BottomRight, dip.BottomRight),
                (ResizeHandle.BottomLeft, dip.BottomLeft),
                (ResizeHandle.Left, new Point(dip.Left, dip.Top + dip.Height / 2))
            }
            : new[]
            {
                (ResizeHandle.TopLeft, dip.TopLeft),
                (ResizeHandle.Top, new Point(dip.Left + dip.Width / 2, dip.Top)),
                (ResizeHandle.TopRight, dip.TopRight),
                (ResizeHandle.Right, new Point(dip.Right, dip.Top + dip.Height / 2)),
                (ResizeHandle.BottomRight, dip.BottomRight),
                (ResizeHandle.Bottom, new Point(dip.Left + dip.Width / 2, dip.Bottom)),
                (ResizeHandle.BottomLeft, dip.BottomLeft),
                (ResizeHandle.Left, new Point(dip.Left, dip.Top + dip.Height / 2))
            };

        foreach (var (handle, pt) in pts)
        {
            if (Math.Abs(dipPos.X - pt.X) <= hitR && Math.Abs(dipPos.Y - pt.Y) <= hitR)
                return handle;
        }
        return ResizeHandle.None;
    }

    private void ApplyAnnotationResize(Point pxPos, bool keepAspect)
    {
        if (_selectedTextItem == null) return;
        double dx = pxPos.X - _annResizeStartMousePixel.X;
        double dy = pxPos.Y - _annResizeStartMousePixel.Y;

        if (_selectedTextItem.Tool == AnnotationTool.Text)
        {
            double padX = _selectedTextItem.TextHasBackground ? 10.0 : 0.0;
            double minContentW = 36.0 * _dpiScaleX;
            if (_activeAnnResizeHandle == ResizeHandle.Right)
            {
                double baseContentW = Math.Max(minContentW, _annResizeOriginalBounds.Width - padX * 2);
                double maxAllowedW = Math.Max(minContentW, _selectionPixelRect.Right - _annResizeOriginalStart.X - padX * 2);
                _selectedTextItem.TextBoxWidth = Math.Clamp(baseContentW + dx, minContentW, maxAllowedW);
            }
            else if (_activeAnnResizeHandle == ResizeHandle.Left)
            {
                double origRight = _annResizeOriginalBounds.Right;
                double baseContentW = Math.Max(minContentW, _annResizeOriginalBounds.Width - padX * 2);
                double newContentW = Math.Clamp(baseContentW - dx, minContentW, Math.Max(minContentW, origRight - _selectionPixelRect.Left - padX * 2));
                _selectedTextItem.TextBoxWidth = newContentW;
                double newX = Math.Clamp(origRight - newContentW - padX * 2, _selectionPixelRect.Left, origRight - minContentW - padX * 2);
                _selectedTextItem.StartPoint = new Point(newX, _annResizeOriginalStart.Y);
                _selectedTextItem.EndPoint = _selectedTextItem.StartPoint;
            }
            else
            {
                double dirX = _activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.BottomLeft ? -dx : dx;
                double dirY = _activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.TopRight ? -dy : dy;
                double delta = (dirX + dirY) * 0.5;
                double baseDiag = Math.Max(40.0, (_annResizeOriginalBounds.Width + _annResizeOriginalBounds.Height) * 0.5);
                double scale = Math.Clamp((baseDiag + delta) / baseDiag, 0.4, 3.5);
                _selectedTextItem.FontSize = Math.Clamp(_annResizeOriginalFontSize * scale, 12.0 * _dpiScaleX, 96.0 * _dpiScaleX);
                if (_annResizeOriginalTextBoxWidth > 0)
                {
                    _selectedTextItem.TextBoxWidth = Math.Max(minContentW, _annResizeOriginalTextBoxWidth * scale);
                }
            }
            return;
        }

        double left = _annResizeOriginalBounds.Left;
        double top = _annResizeOriginalBounds.Top;
        double right = _annResizeOriginalBounds.Right;
        double bottom = _annResizeOriginalBounds.Bottom;
        double minSize = 12.0 * _dpiScaleX;

        if (_activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.Left or ResizeHandle.BottomLeft)
            left = Math.Clamp(left + dx, _selectionPixelRect.Left, right - minSize);
        if (_activeAnnResizeHandle is ResizeHandle.TopRight or ResizeHandle.Right or ResizeHandle.BottomRight)
            right = Math.Clamp(right + dx, left + minSize, _selectionPixelRect.Right);
        if (_activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight)
            top = Math.Clamp(top + dy, _selectionPixelRect.Top, bottom - minSize);
        if (_activeAnnResizeHandle is ResizeHandle.BottomLeft or ResizeHandle.Bottom or ResizeHandle.BottomRight)
            bottom = Math.Clamp(bottom + dy, top + minSize, _selectionPixelRect.Bottom);

        if (keepAspect && _activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.TopRight or ResizeHandle.BottomLeft or ResizeHandle.BottomRight)
        {
            double side = Math.Max(right - left, bottom - top);
            if (_activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.BottomLeft)
                left = Math.Max(_selectionPixelRect.Left, right - side);
            else
                right = Math.Min(_selectionPixelRect.Right, left + side);
            if (_activeAnnResizeHandle is ResizeHandle.TopLeft or ResizeHandle.TopRight)
                top = Math.Max(_selectionPixelRect.Top, bottom - side);
            else
                bottom = Math.Min(_selectionPixelRect.Bottom, top + side);
        }

        _selectedTextItem.StartPoint = new Point(left, top);
        _selectedTextItem.EndPoint = new Point(right, bottom);
    }

    private AnnotationItem? HitTestSelectableAnnotation(Point pxPos)
    {
        double padX = 8 * _dpiScaleX;
        double padY = 8 * _dpiScaleY;
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var item = _annotations[i];
            if (item.Tool == AnnotationTool.Text)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                var b = ImageRedactionEngine.MeasureTextAnnotationBounds(item);
                b.Inflate(6 * _dpiScaleX, 4 * _dpiScaleY);
                if (b.Contains(pxPos)) return item;
            }
            else if (item.Tool == AnnotationTool.StepNumber)
            {
                double dist = Math.Sqrt(Math.Pow(pxPos.X - item.StartPoint.X, 2) + Math.Pow(pxPos.Y - item.StartPoint.Y, 2));
                if (dist <= 20 * _dpiScaleX) return item;
            }
            else if (item.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse or AnnotationTool.Arrow or AnnotationTool.SolidBlock)
            {
                var r = item.GetNormalizedRect();
                r.Inflate(padX, padY);
                if (r.Contains(pxPos)) return item;
            }
        }
        return null;
    }

    private void UpdateTextSelectionBox(AnnotationItem? item)
    {
        if (item == null)
        {
            TextSelectionBox.Visibility = Visibility.Collapsed;
        AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
            AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
            return;
        }

        Rect bounds = GetAnnotationBounds(item);
        if (bounds.IsEmpty)
        {
            TextSelectionBox.Visibility = Visibility.Collapsed;
        AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
            AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
            return;
        }

        Rect dip = PixelToDip(bounds);
        dip.Inflate(4, 3);
        double bx = Math.Round(dip.X);
        double by = Math.Round(dip.Y);
        double bw = Math.Max(8, Math.Round(dip.Width));
        double bh = Math.Max(8, Math.Round(dip.Height));
        Canvas.SetLeft(TextSelectionBox, bx);
        Canvas.SetTop(TextSelectionBox, by);
        TextSelectionBox.Width = bw;
        TextSelectionBox.Height = bh;
        TextSelectionBox.Visibility = Visibility.Visible;

        bool showHandles = item.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse or AnnotationTool.SolidBlock or AnnotationTool.Text;
        if (!showHandles)
        {
            AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
            return;
        }

        AnnotationHandlesLayer.Visibility = Visibility.Visible;
        bool isText = item.Tool == AnnotationTool.Text;
        PlaceHandle(AnnHandleTL, bx, by);
        PlaceHandle(AnnHandleTR, bx + bw, by);
        PlaceHandle(AnnHandleR, bx + bw, by + bh / 2);
        PlaceHandle(AnnHandleBR, bx + bw, by + bh);
        PlaceHandle(AnnHandleBL, bx, by + bh);
        PlaceHandle(AnnHandleL, bx, by + bh / 2);
        AnnHandleT.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        AnnHandleB.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        if (!isText)
        {
            PlaceHandle(AnnHandleT, bx + bw / 2, by);
            PlaceHandle(AnnHandleB, bx + bw / 2, by + bh);
        }
    }

    private static void PlaceHandle(FrameworkElement handle, double centerX, double centerY)
    {
        Canvas.SetLeft(handle, Math.Round(centerX - handle.Width / 2));
        Canvas.SetTop(handle, Math.Round(centerY - handle.Height / 2));
    }

    private void BeginInlineText(Point pxPos)
    {
        _editingTextItem = null;
        SelectTextAnnotation(null);
        _pendingTextPixel = pxPos;
        InlineTextBox.Text = string.Empty;
        InlineTextBox.FontSize = 14 + _currentStrokeThickness * 1.6;
        InlineTextBox.Foreground = CreateFrozenBrush(_currentColor);
        InlineTextBox.Background = TextBgCheck.IsChecked == true
            ? CreateFrozenBrush(Color.FromArgb(196, 15, 23, 42))
            : Brushes.Transparent;
        InlineTextBox.ClearValue(WidthProperty);
        InlineTextBox.MaxWidth = Math.Max(120, (_selectionPixelRect.Right - pxPos.X) / _dpiScaleX - 6);

        Canvas.SetLeft(InlineTextBox, pxPos.X / _dpiScaleX);
        Canvas.SetTop(InlineTextBox, pxPos.Y / _dpiScaleY);
        InlineTextBox.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void BeginEditExistingText(AnnotationItem item)
    {
        _editingTextItem = item;
        _selectedTextItem = item;
        TextSelectionBox.Visibility = Visibility.Collapsed;
        AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
        AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
        _pendingTextPixel = item.StartPoint;
        InlineTextBox.Text = item.Text ?? string.Empty;
        InlineTextBox.FontSize = Math.Max(10, item.FontSize / _dpiScaleX);
        InlineTextBox.Foreground = CreateFrozenBrush(item.StrokeColor);
        TextBgCheck.IsChecked = item.TextHasBackground;
        InlineTextBox.Background = item.TextHasBackground
            ? CreateFrozenBrush(Color.FromArgb(196, 15, 23, 42))
            : Brushes.Transparent;
        if (item.TextBoxWidth > 0)
        {
            InlineTextBox.Width = Math.Max(36, item.TextBoxWidth / _dpiScaleX + 14);
        }
        else
        {
            InlineTextBox.ClearValue(WidthProperty);
        }
        InlineTextBox.MaxWidth = Math.Max(120, (_selectionPixelRect.Right - item.StartPoint.X) / _dpiScaleX - 6);

        Canvas.SetLeft(InlineTextBox, item.StartPoint.X / _dpiScaleX);
        Canvas.SetTop(InlineTextBox, item.StartPoint.Y / _dpiScaleY);
        InlineTextBox.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
        InlineTextBox.CaretIndex = InlineTextBox.Text.Length;
        _annotationLayer.InvalidateVisual();
    }

    private void CommitInlineText()
    {
        if (InlineTextBox.Visibility != Visibility.Visible) return;
        string text = InlineTextBox.Text.TrimEnd('\r', '\n');
        bool hasBg = TextBgCheck.IsChecked == true;
        InlineTextBox.Visibility = Visibility.Collapsed;

        if (_editingTextItem != null)
        {
            var edited = _editingTextItem;
            _editingTextItem = null;
            string? oldText = edited.Text;
            double oldSize = edited.FontSize;
            bool oldBg = edited.TextHasBackground;
            if (string.IsNullOrWhiteSpace(text))
            {
                int idx = _annotations.IndexOf(edited);
                if (idx >= 0)
                {
                    _annotations.RemoveAt(idx);
                    PushUndo(
                        () => { _annotations.Insert(Math.Min(idx, _annotations.Count), edited); SelectTextAnnotation(edited); _annotationLayer.InvalidateVisual(); },
                        () => { _annotations.Remove(edited); SelectTextAnnotation(null); _annotationLayer.InvalidateVisual(); });
                }
                SelectTextAnnotation(null);
            }
            else
            {
                double newSize = InlineTextBox.FontSize * _dpiScaleX;
                edited.Text = text;
                edited.FontSize = newSize;
                edited.TextHasBackground = hasBg;
                if (oldText != text || Math.Abs(oldSize - newSize) > 0.1 || oldBg != hasBg)
                {
                    PushUndo(
                        () => { edited.Text = oldText ?? string.Empty; edited.FontSize = oldSize; edited.TextHasBackground = oldBg; SelectTextAnnotation(edited); _annotationLayer.InvalidateVisual(); },
                        () => { edited.Text = text; edited.FontSize = newSize; edited.TextHasBackground = hasBg; SelectTextAnnotation(edited); _annotationLayer.InvalidateVisual(); });
                }
                SelectTextAnnotation(edited);
            }
            _annotationLayer.InvalidateVisual();
            return;
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var created = new AnnotationItem
            {
                Tool = AnnotationTool.Text,
                StrokeColor = _currentColor,
                StartPoint = _pendingTextPixel,
                EndPoint = _pendingTextPixel,
                FontSize = InlineTextBox.FontSize * _dpiScaleX,
                TextHasBackground = hasBg,
                Text = text
            };
            CommitAddAnnotation(created);
            SelectTextAnnotation(created);
        }
    }

    private void InlineTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            CommitInlineText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _editingTextItem = null;
            InlineTextBox.Visibility = Visibility.Collapsed;
            _annotationLayer.InvalidateVisual();
            e.Handled = true;
        }
    }

    private void InlineTextBox_LostFocus(object sender, RoutedEventArgs e) => CommitInlineText();

    private void UndoButton_Click(object sender, RoutedEventArgs e) => Undo();
    private void RedoButton_Click(object sender, RoutedEventArgs e) => Redo();
    private void PinButton_Click(object sender, RoutedEventArgs e) => PinSelection();
    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveSelection();
    private void CompleteButton_Click(object sender, RoutedEventArgs e) => CompleteAndCopy();
    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void CollageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionPixelRect.IsEmpty) return;
        var finalBmp = BuildResultBitmap();
        SaveCurrentToHistory("拼图");
        _historySavedOnExit = true;
        Close();

        var win = new CollageWindow(_config, _onConfigChanged, _onPinRequested, finalBmp, _host);
        win.Show();
        win.Activate();
    }

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInlineRecording)
        {
            ToggleInlineRecordPause();
            return;
        }

        if (_selectionPixelRect.IsEmpty || _selectionPixelRect.Width < 32 || _selectionPixelRect.Height < 32) return;

        int physX = _snapshot.VirtualLeft + (int)Math.Round(_selectionPixelRect.X);
        int physY = _snapshot.VirtualTop + (int)Math.Round(_selectionPixelRect.Y);
        int physW = Math.Max(32, ((int)Math.Round(_selectionPixelRect.Width)) & ~1);
        int physH = Math.Max(32, ((int)Math.Round(_selectionPixelRect.Height)) & ~1);

        _isInlineRecording = true;
        _isInlineRecordPaused = false;
        _isInlineExporting = false;
        Cursor = Cursors.Arrow;

        // 隐藏截图遮罩与非录屏工具组，原工具条原地变形为录屏条
        ScreenBackgroundImage.Visibility = Visibility.Collapsed;
        MaskPath.Visibility = Visibility.Collapsed;
        RedactedSelectionImage.Visibility = Visibility.Collapsed;
        AnnotationLayerHost.Visibility = Visibility.Collapsed;
        ResizeHandlesLayer.Visibility = Visibility.Collapsed;
        SmartHoverRect.Visibility = Visibility.Collapsed;
        TextSelectionBox.Visibility = Visibility.Collapsed;
        AnnotationHandlesLayer.Visibility = Visibility.Collapsed;
        HoverElementBadge.Visibility = Visibility.Collapsed;
        WindowHoverBorder.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        SmartHoverBadge.Visibility = Visibility.Collapsed;
        MagnifierPanel.Visibility = Visibility.Collapsed;
        PropertySubBar.Visibility = Visibility.Collapsed;

        NormalToolsLeftPanel.Visibility = Visibility.Collapsed;
        NormalToolsRightPanel.Visibility = Visibility.Collapsed;

        RecTimerBadge.Visibility = Visibility.Visible;
        RecTimerText.Text = "00:00";
        RecIconIdle.Visibility = Visibility.Collapsed;
        RecIconActive.Visibility = Visibility.Visible;
        RecBtnText.Text = SnapStudioPlugin.L("录制中", "Recording");
        BtnRecord.ToolTip = SnapStudioPlugin.L("点击暂停 / 继续录制 (Space)", "Click to pause / resume (Space)");
        RecActionsPanel.Visibility = Visibility.Visible;
        RecPauseText.Text = SnapStudioPlugin.L("停止录制", "Pause");

        RecFormatCombo.SelectedIndex = SnapStudioConfig.NormalizeVideoFormat(_config.VideoFormat) switch
        {
            "mp3" => 1,
            "gif" => 2,
            _ => 0
        };
        RecQualityCombo.SelectedIndex = SnapStudioConfig.NormalizeVideoQuality(_config.VideoQualityPreset) switch
        {
            "medium" => 1,
            "low" => 2,
            _ => 0
        };

        // 选区边框改为醒目的亮蓝色录制框，并向外扩到物理像素边界避免遮挡录制像素
        double ringPx = Math.Max(1, Math.Round(3 * _dpiScaleX));
        Rect selDip = SnapRect(PixelToDip(_selectionPixelRect));
        double ringDipX = ringPx / _dpiScaleX;
        double ringDipY = ringPx / _dpiScaleY;
        Canvas.SetLeft(SelectionBorder, selDip.X - ringDipX);
        Canvas.SetTop(SelectionBorder, selDip.Y - ringDipY);
        SelectionBorder.Width = selDip.Width + ringDipX * 2;
        SelectionBorder.Height = selDip.Height + ringDipY * 2;
        SelectionBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0, 120, 212));
        SelectionBorder.BorderThickness = new Thickness(Math.Max(1, Math.Round(3 * _dpiScaleX)) / _dpiScaleX);
        SelectionBorder.IsHitTestVisible = false;

        // 先强制重新布局，确保获取到折叠常规按钮后的真实录屏条宽度
        ToolbarContainer.InvalidateMeasure();
        ToolbarContainer.UpdateLayout();
        double tbW = MainToolbarBorder.ActualWidth > 10 ? MainToolbarBorder.ActualWidth : ToolbarContainer.DesiredSize.Width;
        double tbH = MainToolbarBorder.ActualHeight > 10 ? MainToolbarBorder.ActualHeight : ToolbarContainer.DesiredSize.Height;

        // 水平居中对齐所框选区域（不超出屏幕边界），垂直显示在框选区域正下方
        double targetLeft = Math.Clamp(selDip.X + (selDip.Width - tbW) * 0.5, 8, Math.Max(8, Width - tbW - 8));
        double belowTop = selDip.Y + selDip.Height + 8;
        double aboveTop = selDip.Y - tbH - 8;
        double targetTop = (belowTop + tbH <= Height - 8)
            ? belowTop
            : (aboveTop >= 8 ? aboveTop : Math.Max(8, Height - tbH - 8));

        Canvas.SetLeft(ToolbarContainer, SnapX(targetLeft));
        Canvas.SetTop(ToolbarContainer, SnapY(targetTop));

        ToolbarContainer.UpdateLayout();
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Win32Native.SetWindowDisplayAffinity(hwnd, Win32Native.WDA_EXCLUDEFROMCAPTURE);
        ApplyRecordingWindowRegion();

        // 始终以 30FPS + 系统声音采集，导出时再按用户所选的 MP4/MP3/GIF 与画质动态编码
        var captureProfile = RecordingProfile.Create("mp4", "high");
        _recSession = new ScreenRecorderSession(physX, physY, physW, physH, captureProfile, _config.RecordSystemAudio);
        _recSession.Start();

        _recUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _recUiTimer.Tick += (_, _) =>
        {
            if (_recSession != null && _isInlineRecording && !_isInlineRecordPaused)
            {
                RecTimerText.Text = $"{_recSession.Elapsed:mm\\:ss}";
            }
        };
        _recUiTimer.Start();
    }

    private void ApplyRecordingWindowRegion()
    {
        if (!_isInlineRecording) return;
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int sx = (int)Math.Round(_selectionPixelRect.X);
        int sy = (int)Math.Round(_selectionPixelRect.Y);
        int sw = (int)Math.Round(_selectionPixelRect.Width);
        int sh = (int)Math.Round(_selectionPixelRect.Height);
        int ringPx = Math.Max(1, (int)Math.Round(3 * _dpiScaleX));

        IntPtr outerBorderRgn = Win32Native.CreateRectRgn(sx - ringPx, sy - ringPx, sx + sw + ringPx, sy + sh + ringPx);
        IntPtr innerHoleRgn = Win32Native.CreateRectRgn(sx, sy, sx + sw, sy + sh);
        IntPtr borderRingRgn = Win32Native.CreateRectRgn(0, 0, 0, 0);
        Win32Native.CombineRgn(borderRingRgn, outerBorderRgn, innerHoleRgn, Win32Native.RGN_DIFF);
        Win32Native.DeleteObject(outerBorderRgn);
        Win32Native.DeleteObject(innerHoleRgn);

        Point tbOrigin = MainToolbarBorder.TranslatePoint(new Point(0, 0), RootCanvas);
        int tbX = (int)Math.Floor(tbOrigin.X * _dpiScaleX);
        int tbY = (int)Math.Floor(tbOrigin.Y * _dpiScaleY);
        int tbW = (int)Math.Ceiling(MainToolbarBorder.ActualWidth * _dpiScaleX);
        int tbH = (int)Math.Ceiling(MainToolbarBorder.ActualHeight * _dpiScaleY);
        int rx = 8;
        int ry = 8;

        // 区域边界与工具栏实际像素边界对齐（4 物理像素圆角对应椭圆直径 8）
        IntPtr toolbarRgn = Win32Native.CreateRoundRectRgn(tbX, tbY, tbX + tbW + 1, tbY + tbH + 1, rx, ry);
        IntPtr combinedRgn = Win32Native.CreateRectRgn(0, 0, 0, 0);
        Win32Native.CombineRgn(combinedRgn, borderRingRgn, toolbarRgn, Win32Native.RGN_OR);
        Win32Native.DeleteObject(borderRingRgn);
        Win32Native.DeleteObject(toolbarRgn);

        // SetWindowRgn 接管 combinedRgn 所有权，无需手动 DeleteObject(combinedRgn)
        Win32Native.SetWindowRgn(hwnd, combinedRgn, true);
    }

    private string GetSelectedRecFormat() => RecFormatCombo.SelectedIndex switch
    {
        1 => "mp3",
        2 => "gif",
        _ => "mp4"
    };

    private string GetSelectedRecQuality() => RecQualityCombo.SelectedIndex switch
    {
        1 => "medium",
        2 => "low",
        _ => "high"
    };

    private void RecPauseButton_Click(object sender, RoutedEventArgs e) => ToggleInlineRecordPause();

    private void ToggleInlineRecordPause()
    {
        if (!_isInlineRecording || _recSession == null || _isInlineExporting) return;
        _isInlineRecordPaused = !_isInlineRecordPaused;
        _recSession.TogglePause(_isInlineRecordPaused);

        if (_isInlineRecordPaused)
        {
            _recUiTimer?.Stop();
            RecTimerText.Text = $"{_recSession.Elapsed:mm\\:ss}";
            RecBtnText.Text = SnapStudioPlugin.L("已暂停", "Paused");
            RecPauseText.Text = SnapStudioPlugin.L("继续录制", "Resume");
            SelectionBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        }
        else
        {
            _recUiTimer?.Start();
            RecBtnText.Text = SnapStudioPlugin.L("录制中", "Recording");
            RecPauseText.Text = SnapStudioPlugin.L("停止录制", "Pause");
            SelectionBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0, 120, 212));
        }
    }

    private async void RecStopSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInlineRecording || _recSession == null || _isInlineExporting) return;
        _isInlineExporting = true;
        _recUiTimer?.Stop();
        // 先彻底停止画面与音频采集，再隐藏窗口并弹出保存对话框，确保文件资源管理器不会被录进视频
        _recSession.StopCapture();

        string fmt = GetSelectedRecFormat();
        string q = GetSelectedRecQuality();
        _config.VideoFormat = fmt;
        _config.VideoQualityPreset = q;
        _onConfigChanged(_config);

        string filter = fmt switch
        {
            "mp3" => "MP3 Audio (*.mp3)|*.mp3",
            "gif" => "Animated GIF (*.gif)|*.gif",
            _ => "MP4 Video (*.mp4)|*.mp4"
        };

        var dlg = new SaveFileDialog
        {
            Title = SnapStudioPlugin.L("保存录屏", "Save Recording"),
            Filter = filter,
            FileName = $"SnapStudio_Rec_{DateTime.Now:yyyyMMdd_HHmmss}.{fmt}"
        };
        string initDir = !string.IsNullOrWhiteSpace(_config.DefaultSaveDirectory) && Directory.Exists(_config.DefaultSaveDirectory)
            ? _config.DefaultSaveDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (Directory.Exists(initDir)) dlg.InitialDirectory = initDir;

        Hide();
        Topmost = false;
        bool? ok = dlg.ShowDialog();

        if (ok != true)
        {
            _recSession.Dispose();
            _recSession = null;
            Close();
            return;
        }

        try
        {
            var exportProfile = RecordingProfile.Create(fmt, q);
            await _recSession.ExportAsync(dlg.FileName, exportProfile);
            _config.DefaultSaveDirectory = Path.GetDirectoryName(dlg.FileName) ?? _config.DefaultSaveDirectory;
            _onConfigChanged(_config);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                SnapStudioPlugin.L($"录屏导出失败：{ex.Message}", $"Export failed: {ex.Message}"),
                SnapStudioPlugin.L("截图工坊", "SnapStudio"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _recSession?.Dispose();
            _recSession = null;
            Close();
        }
    }

    private void RecCancelButton_Click(object sender, RoutedEventArgs e)
    {
        _recUiTimer?.Stop();
        _recSession?.Dispose();
        _recSession = null;
        Close();
    }

    private void RevertButton_Click(object sender, RoutedEventArgs e)
    {
        if (_annotations.Count == 0) return;
        var backup = new List<AnnotationItem>(_annotations);
        int oldStep = _stepCounter;
        _annotations.Clear();
        SelectTextAnnotation(null);
        _stepCounter = 1;
        PushUndo(
            () => { _annotations.Clear(); _annotations.AddRange(backup); _stepCounter = oldStep; RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); },
            () => { _annotations.Clear(); SelectTextAnnotation(null); _stepCounter = 1; RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); });
        RefreshRedactedSelectionPreview();
        _annotationLayer.InvalidateVisual();
    }

    private async void OcrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionPixelRect.IsEmpty) return;
        try
        {
            var finalBmp = BuildResultBitmap();
            Rect screenDipRect = new(
                Left + _selectionPixelRect.X / _dpiScaleX,
                Top + _selectionPixelRect.Y / _dpiScaleY,
                _selectionPixelRect.Width / _dpiScaleX,
                _selectionPixelRect.Height / _dpiScaleY);

            Close();

            if (_host?.Commands != null)
            {
                try
                {
                    byte[] pngBytes = BitmapSourceToPngBytes(finalBmp);
                    string hostText = await _host.Commands.RecognizeAsync(pngBytes);
                    await _host.Commands.ShowResultAsync(hostText);
                    return;
                }
                catch (Exception hostEx)
                {
                    System.Diagnostics.Debug.WriteLine($"[SnapStudio] Host Commands OCR fallback: {hostEx.Message}");
                }
            }

            string localText = await LocalOcrFallback.RecognizeAsync(finalBmp);
            LocalOcrFallback.ShowResultWindow(localText, screenDipRect);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SnapStudio] OCR error: {ex.Message}");
        }
    }

    private static byte[] BitmapSourceToPngBytes(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }


    private void ToggleWindowListPanel(bool forceClose = false)
    {
        if (forceClose || _windowListOpen)
        {
            _windowListOpen = false;
            WindowListPanel.Visibility = Visibility.Collapsed;
            if (_stage == OverlayStage.Selecting && _config.EnableTabWindowPicker)
                SelectingHintPill.Visibility = Visibility.Visible;
            return;
        }

        SelectingHintPill.Visibility = Visibility.Collapsed;
        MagnifierPanel.Visibility = Visibility.Collapsed;
        _windowListOpen = true;
        RebuildWindowListItems();
        WindowListPanel.Visibility = Visibility.Visible;
        WindowListPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(WindowListPanel, SnapX(24));
        Canvas.SetTop(WindowListPanel, SnapY(Math.Max(24, (Height - WindowListPanel.DesiredSize.Height) / 2.0)));

        _ = Task.Run(() => WindowService.EnumerateTopLevelWindows(loadIcons: true)).ContinueWith(t =>
        {
            if (t.IsFaulted || t.IsCanceled) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _windowCandidates = t.Result;
                if (_windowListOpen) RebuildWindowListItems();
            }));
        }, TaskScheduler.Default);
    }

    private void RebuildWindowListItems()
    {
        var palette = ThemeHelper.GetCurrentPalette();
        WindowListItemsPanel.Children.Clear();

        int ordinal = 1;
        foreach (var win in _windowCandidates.Take(15))
        {
            string title = string.IsNullOrWhiteSpace(win.Title) ? win.ProcessName : win.Title;

            var rowGrid = new Grid { Margin = new Thickness(2, 1, 2, 1) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var numText = new TextBlock
            {
                Text = ordinal.ToString(),
                FontSize = 11,
                FontFamily = new FontFamily("Consolas, Segoe UI"),
                Foreground = palette.TextSub,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(numText, 0);
            rowGrid.Children.Add(numText);

            UIElement iconEl;
            if (win.AppIcon != null)
            {
                var img = new Image
                {
                    Source = win.AppIcon,
                    Width = 16,
                    Height = 16,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconEl = img;
            }
            else
            {
                iconEl = new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(3),
                    Background = palette.SurfaceBg,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            Grid.SetColumn(iconEl, 1);
            rowGrid.Children.Add(iconEl);

            var titleText = new TextBlock
            {
                Text = title,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = palette.TextMain,
                HorizontalAlignment = HorizontalAlignment.Left,
                TextAlignment = TextAlignment.Left,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 10, 0)
            };
            Grid.SetColumn(titleText, 2);
            rowGrid.Children.Add(titleText);

            var sizeText = new TextBlock
            {
                Text = $"{win.Bounds.Width}×{win.Bounds.Height}",
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas, Segoe UI"),
                Foreground = palette.TextSub,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(sizeText, 3);
            rowGrid.Children.Add(sizeText);

            var btn = new Button
            {
                Style = (Style)FindResource("ToolBtnStyle"),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 1, 0, 1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = rowGrid,
                Tag = win
            };

            btn.MouseEnter += (s, _) =>
            {
                if (s is Button b && b.Tag is WindowCandidate candidate)
                    HighlightCandidateBounds(candidate);
            };
            btn.Click += (s, _) =>
            {
                if (s is Button b && b.Tag is WindowCandidate target)
                    TrySelectWindowCandidate(target);
            };

            WindowListItemsPanel.Children.Add(btn);
            ordinal++;
        }
    }

    private void HighlightCandidateBounds(WindowCandidate candidate)
    {
        var rel = new Rect(
            candidate.Bounds.X - _snapshot.VirtualLeft,
            candidate.Bounds.Y - _snapshot.VirtualTop,
            candidate.Bounds.Width,
            candidate.Bounds.Height);
        rel.Intersect(new Rect(0, 0, _snapshot.PixelWidth, _snapshot.PixelHeight));
        if (rel.IsEmpty || rel.Width < 16 || rel.Height < 16) return;

        _hoveredWindowCandidate = candidate;
        _hoveredWindowPixelRect = rel;
        Rect dip = PixelToDip(rel);
        Canvas.SetLeft(WindowHoverBorder, dip.X);
        Canvas.SetTop(WindowHoverBorder, dip.Y);
        WindowHoverBorder.Width = dip.Width;
        WindowHoverBorder.Height = dip.Height;
        WindowHoverBorder.Visibility = Visibility.Visible;
    }

    private bool TrySelectWindowCandidate(WindowCandidate target)
    {
        var rel = new Rect(
            target.Bounds.X - _snapshot.VirtualLeft,
            target.Bounds.Y - _snapshot.VirtualTop,
            target.Bounds.Width,
            target.Bounds.Height);
        rel.Intersect(new Rect(0, 0, _snapshot.PixelWidth, _snapshot.PixelHeight));
        if (rel.IsEmpty || rel.Width < 16 || rel.Height < 16)
            return false;

        _windowListOpen = false;
        WindowListPanel.Visibility = Visibility.Collapsed;
        _selectionPixelRect = rel;

        if (_config.PreferPrintWindowCapture &&
            WindowService.TryCaptureWindow(target.Handle, out var winPixels, out int pw, out int ph) &&
            winPixels != null && pw > 0 && ph > 0)
        {
            int totalBytes = _snapshot.Stride * _snapshot.PixelHeight;
            byte[] merged = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                _snapshot.Bitmap.CopyPixels(merged, _snapshot.Stride, 0);

                int dstX = (int)Math.Round(rel.X);
                int dstY = (int)Math.Round(rel.Y);
                int copyW = Math.Min(pw, _snapshot.PixelWidth - dstX);
                int copyH = Math.Min(ph, _snapshot.PixelHeight - dstY);

                if (copyW > 0 && copyH > 0)
                {
                    int srcStride = pw * 4;
                    for (int row = 0; row < copyH; row++)
                    {
                        int srcRow = row * srcStride;
                        int dstRow = (dstY + row) * _snapshot.Stride + dstX * 4;
                        for (int col = 0; col < copyW; col++)
                        {
                            int si = srcRow + col * 4;
                            int di = dstRow + col * 4;
                            byte sa = winPixels[si + 3];
                            if (sa == 0) continue;
                            if (sa == 255)
                            {
                                merged[di] = winPixels[si];
                                merged[di + 1] = winPixels[si + 1];
                                merged[di + 2] = winPixels[si + 2];
                                merged[di + 3] = 255;
                            }
                            else
                            {
                                int inv = 255 - sa;
                                merged[di] = (byte)((winPixels[si] * sa + merged[di] * inv) / 255);
                                merged[di + 1] = (byte)((winPixels[si + 1] * sa + merged[di + 1] * inv) / 255);
                                merged[di + 2] = (byte)((winPixels[si + 2] * sa + merged[di + 2] * inv) / 255);
                                merged[di + 3] = 255;
                            }
                        }
                    }

                    var sharpMerged = BitmapSource.Create(
                        _snapshot.PixelWidth,
                        _snapshot.PixelHeight,
                        96.0 * _dpiScaleX,
                        96.0 * _dpiScaleY,
                        PixelFormats.Bgra32,
                        null,
                        merged,
                        _snapshot.Stride);
                    sharpMerged.Freeze();
                    _compositedScreenBitmap = sharpMerged;
                    ScreenBackgroundImage.Source = sharpMerged;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(merged);
            }
        }

        EnterEditingStage();
        return true;
    }


    private void PushUndo(Action undoAction, Action redoAction)
    {
        _undoStack.Push(new UndoEntry(undoAction, redoAction));
        _redoStack.Clear();
    }

    private void CommitAddAnnotation(AnnotationItem item)
    {
        _annotations.Add(item);
        PushUndo(
            () =>
            {
                _annotations.Remove(item);
                if (ReferenceEquals(item, _selectedTextItem)) SelectTextAnnotation(null);
                if (item.Tool == AnnotationTool.StepNumber) _stepCounter = Math.Max(1, _stepCounter - 1);
                if (IsRedactionTool(item.Tool)) RefreshRedactedSelectionPreview();
                _annotationLayer.InvalidateVisual();
            },
            () =>
            {
                _annotations.Add(item);
                if (item.Tool == AnnotationTool.StepNumber) _stepCounter = Math.Max(_stepCounter, item.StepIndex + 1);
                if (IsRedactionTool(item.Tool)) RefreshRedactedSelectionPreview();
                _annotationLayer.InvalidateVisual();
            });
        if (IsRedactionTool(item.Tool)) RefreshRedactedSelectionPreview();
        _annotationLayer.InvalidateVisual();
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        var entry = _undoStack.Pop();
        entry.UndoAction();
        _redoStack.Push(entry);
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        var entry = _redoStack.Pop();
        entry.RedoAction();
        _undoStack.Push(entry);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_isInlineRecording)
        {
            if (e.Key == Key.Escape)
            {
                RecCancelButton_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (e.Key == Key.Space)
            {
                ToggleInlineRecordPause();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                RecStopSaveButton_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }

        if (InlineTextBox.Visibility == Visibility.Visible) return;

        bool ctrlKey = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shiftKey = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (e.Key == Key.Z && ctrlKey && shiftKey)
        {
            RestoreLatestHistory();
            e.Handled = true;
            return;
        }

        if (_stage == OverlayStage.Selecting)
        {
            if (e.Key == Key.U && !ctrlKey && !shiftKey)
            {
                _uiElementDetectActive = !_uiElementDetectActive;
                if (_uiElementDetectActive && _uiElements.Count == 0) StartUiElementPreScan();
                ShowColorToast(_uiElementDetectActive ? "UI 元素级探测：已开启" : "UI 元素级探测：仅顶层窗口");
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Tab && _config.EnableTabWindowPicker)
            {
                ToggleWindowListPanel();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                if (_windowListOpen)
                {
                    ToggleWindowListPanel(forceClose: true);
                    e.Handled = true;
                    return;
                }
                Close();
            }
            else if (e.Key == Key.C)
            {
                var dipNow = Mouse.GetPosition(RootCanvas);
                SampleHoverPixel(dipNow, DipToPixel(dipNow));
                string val = _magnifierHexMode
                    ? $"#{_lastPickedColor.R:X2}{_lastPickedColor.G:X2}{_lastPickedColor.B:X2}"
                    : $"rgb({_lastPickedColor.R}, {_lastPickedColor.G}, {_lastPickedColor.B})";
                try { Clipboard.SetText(val); } catch { }
                ShowColorToast(SnapStudioPlugin.L($"已复制色值：{val}", $"Copied color: {val}"));
                e.Handled = true;
            }
            else if (e.Key is Key.LeftShift or Key.RightShift)
            {
                _magnifierHexMode = !_magnifierHexMode;
                UpdateMagnifierColorLabel();
                e.Handled = true;
            }
            else if ((e.Key is Key.LeftAlt or Key.RightAlt) || (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt))
            {
                if (_altReadyForPeek && !e.IsRepeat && !_altMagnifierHeld && !_windowListOpen && !_isDraggingSelection)
                {
                    _altMagnifierHeld = true;
                    var dipNow = Mouse.GetPosition(RootCanvas);
                    UpdateMagnifier(dipNow, DipToPixel(dipNow));
                }
                e.Handled = true;
            }
            return;
        }

        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (e.Key == Key.Escape)
        {
            Close();
        }
        else if (e.Key == Key.Tab && IsRedactionTool(_activeTool) && _currentHoverCandidates.Count > 1)
        {
            _hoverCandidateIndex = (_hoverCandidateIndex + 1) % _currentHoverCandidates.Count;
            ShowSmartHoverRegion(_currentHoverCandidates[_hoverCandidateIndex], _currentHoverCandidates.Count);
            e.Handled = true;
        }
        else if (e.Key == Key.Z && ctrl)
        {
            Undo();
        }
        else if (e.Key == Key.Y && ctrl)
        {
            Redo();
        }
        else if ((e.Key == Key.C && ctrl) || e.Key == Key.Enter)
        {
            CompleteAndCopy();
        }
        else if (e.Key == Key.S && ctrl)
        {
            SaveSelection();
        }
        else if (e.Key == Key.T && ctrl)
        {
            PinSelection();
        }
        else if (!ctrl && !shift && e.Key == Key.R) SetActiveTool(AnnotationTool.Rectangle);
        else if (!ctrl && !shift && e.Key == Key.O) SetActiveTool(AnnotationTool.Ellipse);
        else if (!ctrl && !shift && e.Key == Key.A) SetActiveTool(AnnotationTool.Arrow);
        else if (!ctrl && !shift && e.Key == Key.P) SetActiveTool(AnnotationTool.Pen);
        else if (!ctrl && !shift && e.Key == Key.H) SetActiveTool(AnnotationTool.Highlighter);
        else if (!ctrl && !shift && e.Key == Key.T) SetActiveTool(AnnotationTool.Text);
        else if (!ctrl && !shift && e.Key == Key.N) SetActiveTool(AnnotationTool.StepNumber);
        else if (!ctrl && !shift && e.Key == Key.M) SetActiveTool(AnnotationTool.Mosaic);
        else if (!ctrl && !shift && e.Key == Key.B) SetActiveTool(AnnotationTool.GaussianBlur);
        else if (!ctrl && !shift && e.Key == Key.K) SetActiveTool(AnnotationTool.SolidBlock);
        else if (e.Key is Key.Delete or Key.Back && _selectedTextItem != null)
        {
            var removed = _selectedTextItem;
            int idx = _annotations.IndexOf(removed);
            if (idx >= 0)
            {
                _annotations.RemoveAt(idx);
                if (IsRedactionTool(removed.Tool)) RefreshRedactedSelectionPreview();
                PushUndo(
                    () => { _annotations.Insert(Math.Min(idx, _annotations.Count), removed); SelectTextAnnotation(removed); if (IsRedactionTool(removed.Tool)) RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); },
                    () => { _annotations.Remove(removed); if (ReferenceEquals(_selectedTextItem, removed)) SelectTextAnnotation(null); if (IsRedactionTool(removed.Tool)) RefreshRedactedSelectionPreview(); _annotationLayer.InvalidateVisual(); });
            }
            SelectTextAnnotation(null);
            _annotationLayer.InvalidateVisual();
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down && _activeTool == AnnotationTool.None)
        {
            NudgeSelection(e.Key, resize: ctrl, step: shift ? 10 : 1);
            e.Handled = true;
        }
    }

    private void Window_KeyUp(object sender, KeyEventArgs e)
    {
        if ((e.Key is Key.LeftAlt or Key.RightAlt) || (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt))
        {
            _altReadyForPeek = true;
            _altMagnifierHeld = false;
            if (!_config.AlwaysShowMagnifier)
                MagnifierPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void NudgeSelection(Key key, bool resize, int step = 1)
    {
        var r = _selectionPixelRect;
        double dx = (key == Key.Left ? -1 : key == Key.Right ? 1 : 0) * step;
        double dy = (key == Key.Up ? -1 : key == Key.Down ? 1 : 0) * step;

        if (resize)
        {
            r.Width = Math.Max(8, r.Width + dx);
            r.Height = Math.Max(8, r.Height + dy);
        }
        else
        {
            r.X = Math.Clamp(r.X + dx, 0, _snapshot.PixelWidth - r.Width);
            r.Y = Math.Clamp(r.Y + dy, 0, _snapshot.PixelHeight - r.Height);
        }

        _selectionPixelRect = r;
        UpdateSelectionVisuals();
        PositionToolbar();
        RefreshRedactedSelectionPreview();
    }

    #endregion

    #region Output Actions (Copy, Save, Pin)

    private BitmapSource BuildResultBitmap()
    {
        CommitInlineText();
        return ImageRedactionEngine.RenderFinalImage(_compositedScreenBitmap ?? _snapshot.Bitmap, _selectionPixelRect, _annotations);
    }

    private void CompleteAndCopy()
    {
        if (_selectionPixelRect.IsEmpty) return;
        try
        {
            var finalBmp = BuildResultBitmap();
            if (_onCapturedCallback != null)
            {
                _callbackInvoked = true;
                Close();
                _onCapturedCallback(finalBmp);
                return;
            }
            SaveCurrentToHistory("复制完成");
            _historySavedOnExit = true;
            Clipboard.SetImage(finalBmp);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SnapStudio] Clipboard copy error: {ex.Message}");
        }
        Close();
    }

    private void PinSelection()
    {
        if (_selectionPixelRect.IsEmpty) return;
        var finalBmp = BuildResultBitmap();
        SaveCurrentToHistory("钉住贴图");
        _historySavedOnExit = true;
        double pinLeft = Left + _selectionPixelRect.X / _dpiScaleX;
        double pinTop = Top + _selectionPixelRect.Y / _dpiScaleY;
        Close();
        _onPinRequested(finalBmp, _dpiScaleX, _dpiScaleY, pinLeft, pinTop);
    }

    private void SaveSelection()
    {
        if (_selectionPixelRect.IsEmpty) return;
        var finalBmp = BuildResultBitmap();

        if (!ImageExportHelper.SaveWithDialog(finalBmp, this, _config, _onConfigChanged, "SnapStudio"))
            return;

        SaveCurrentToHistory("保存图片");
        _historySavedOnExit = true;
        Close();
    }

    private void SaveCurrentToHistory(string actionLabel)
    {
        if (_selectionPixelRect.IsEmpty || _selectionPixelRect.Width < 8 || _selectionPixelRect.Height < 8)
            return;
        CommitInlineText();
        CaptureHistoryStore.Push(
            actionLabel,
            _snapshot,
            _compositedScreenBitmap,
            _selectionPixelRect,
            _annotations,
            _stepCounter);
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryPopup.Visibility == Visibility.Visible)
        {
            HistoryPopup.Visibility = Visibility.Collapsed;
            return;
        }
        PopulateHistoryPopup();
        HistoryPopup.Measure(new Size(312, 340));
        double popW = HistoryPopup.DesiredSize.Width > 0 ? HistoryPopup.DesiredSize.Width : 312;
        double popH = HistoryPopup.DesiredSize.Height > 0 ? HistoryPopup.DesiredSize.Height : 200;
        double tbLeft = Canvas.GetLeft(ToolbarContainer);
        double tbTop = Canvas.GetTop(ToolbarContainer);
        if (double.IsNaN(tbLeft)) tbLeft = 12;
        if (double.IsNaN(tbTop)) tbTop = 12;

        double left = Math.Clamp(Math.Round(tbLeft), 8, Math.Max(8, Width - popW - 8));
        double top = tbTop + ToolbarContainer.ActualHeight + 6 + popH <= Height - 8
            ? Math.Round(tbTop + ToolbarContainer.ActualHeight + 6)
            : Math.Max(8, Math.Round(tbTop - popH - 6));
        Canvas.SetLeft(HistoryPopup, SnapX(left));
        Canvas.SetTop(HistoryPopup, SnapY(top));
        HistoryPopup.Visibility = Visibility.Visible;
    }

    private void PopulateHistoryPopup()
    {
        HistoryPopupTitleText.Text = SnapStudioPlugin.L("最近截图（最多 8 条）", "Recent Captures (max 8)");
        HistoryListPanel.Children.Clear();
        var entries = CaptureHistoryStore.GetEntries();
        if (entries.Count == 0)
        {
            HistoryListPanel.Children.Add(new TextBlock
            {
                Text = SnapStudioPlugin.L(
                    "暂无历史截屏快照（完成或退出截屏后自动缓存）",
                    "No recent captures yet (cached automatically after capturing)"),
                FontSize = 11.5,
                Foreground = (Brush)FindResource("ThemeTextSub"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 6, 4, 6)
            });
            return;
        }

        var borderBrush = (Brush)FindResource("ThemeBorderBrush");
        var surfaceBg = (Brush)FindResource("ThemeSurfaceBg");
        var textMain = (Brush)FindResource("ThemeTextMain");
        var textSub = (Brush)FindResource("ThemeTextSub");
        var accent = (Brush)FindResource("ThemeAccent");

        for (int i = 0; i < entries.Count; i++)
        {
            var captured = entries[i];
            bool isFirst = i == 0;

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var thumb = new Border
            {
                Width = 44,
                Height = 30,
                CornerRadius = new CornerRadius(4),
                Background = surfaceBg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            var thumbBmp = CaptureHistoryWindow.TryRenderThumbnail(captured);
            if (thumbBmp != null)
            {
                thumb.Child = new Image { Source = thumbBmp, Stretch = Stretch.Uniform };
            }
            Grid.SetColumn(thumb, 0);
            row.Children.Add(thumb);

            var info = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 8, 0)
            };
            info.Children.Add(new TextBlock
            {
                Text = captured.DisplayTitle,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = textMain,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(new TextBlock
            {
                Text = captured.DisplaySubtitle,
                FontSize = 10.5,
                Foreground = textSub,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(info, 1);
            row.Children.Add(info);

            var openBtn = new Button
            {
                Content = SnapStudioPlugin.L("打开", "Open"),
                Style = (Style)FindResource(isFirst ? "PrimaryActionBtnStyle" : "OutlineActionBtnStyle"),
                Padding = new Thickness(10, 4, 10, 4),
                MinHeight = 24,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            openBtn.Click += (_, _) =>
            {
                HistoryPopup.Visibility = Visibility.Collapsed;
                RestoreFromHistory(captured);
            };
            Grid.SetColumn(openBtn, 2);
            row.Children.Add(openBtn);

            var card = new Border
            {
                Padding = new Thickness(6, 6, 6, 6),
                Margin = new Thickness(0, 0, 0, i < entries.Count - 1 ? 6 : 0),
                CornerRadius = new CornerRadius(6),
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                Background = Brushes.Transparent,
                Child = row
            };
            HistoryListPanel.Children.Add(card);
        }
    }

    private void RestoreLatestHistory()
    {
        var latest = CaptureHistoryStore.GetLatest();
        if (latest == null)
        {
            ShowColorToast("暂无可恢复的历史截屏");
            return;
        }
        RestoreFromHistory(latest);
    }

    private void RestoreFromHistory(CaptureHistoryEntry entry)
    {
        _detectCts?.Cancel();
        var loadedSnap = entry.LoadFullSnapshot();
        if (loadedSnap == null)
        {
            ShowColorToast("历史快照原图已被清理，无法恢复");
            return;
        }
        _snapshot = loadedSnap;
        var baseBmp = entry.LoadFullCompositedBitmap() ?? BuildDpiBitmap(_dpiScaleX, _dpiScaleY);
        _compositedScreenBitmap = baseBmp;
        ScreenBackgroundImage.Source = baseBmp;

        _selectionPixelRect = ClampToScreen(entry.SelectionPixelRect);
        _annotations.Clear();
        foreach (var item in entry.Annotations)
        {
            _annotations.Add(CaptureHistoryStore.CloneAnnotation(item));
        }
        _stepCounter = Math.Max(1, entry.StepCounter);
        _undoStack.Clear();
        _redoStack.Clear();
        _toolbarManualPosition = null;
        SelectTextAnnotation(null);
        SetActiveTool(AnnotationTool.None);

        EnterEditingStage();
        _annotationLayer.InvalidateVisual();
        ShowColorToast($"已无损恢复 {entry.CapturedAt:HH:mm:ss} 选区（含 {_annotations.Count} 处标注）");
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_stage == OverlayStage.Editing && !_historySavedOnExit && !_selectionPixelRect.IsEmpty)
        {
            SaveCurrentToHistory("取消前缓存");
        }
        _crosshairTimer.Stop();
        _toastTimer.Stop();
        _detectCts?.Cancel();
        _detectCts?.Dispose();
        _uiaScanCts?.Cancel();
        _uiaScanCts?.Dispose();
        base.OnClosed(e);
    }

    #endregion

    #region Static Helpers & Vector Render Layer

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static bool IsRedactionTool(AnnotationTool tool) =>
        tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur or AnnotationTool.SolidBlock;

    private static Rect MakeRect(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));

    private Rect ClampToScreen(Rect r)
    {
        r.Intersect(new Rect(0, 0, _snapshot.PixelWidth, _snapshot.PixelHeight));
        return r;
    }

    private static Point ClampToRect(Point p, Rect r) =>
        new(Math.Clamp(p.X, r.Left, r.Right), Math.Clamp(p.Y, r.Top, r.Bottom));

    private static bool TryParseColor(string hex, out Color color)
    {
        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex);
            return true;
        }
        catch
        {
            color = Colors.Red;
            return false;
        }
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private sealed class AnnotationRenderLayer : FrameworkElement
    {
        private readonly Func<IReadOnlyList<AnnotationItem>> _getCommitted;
        private readonly Func<AnnotationItem?> _getInProgress;
        private readonly Func<AnnotationItem?> _getHiddenItem;
        private readonly Func<(double ScaleX, double ScaleY)> _getDpi;

        public AnnotationRenderLayer(
            Func<IReadOnlyList<AnnotationItem>> getCommitted,
            Func<AnnotationItem?> getInProgress,
            Func<AnnotationItem?> getHiddenItem,
            Func<(double ScaleX, double ScaleY)> getDpi)
        {
            _getCommitted = getCommitted;
            _getInProgress = getInProgress;
            _getHiddenItem = getHiddenItem;
            _getDpi = getDpi;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var (sx, sy) = _getDpi();
            dc.PushTransform(new ScaleTransform(1.0 / sx, 1.0 / sy));

            foreach (var item in _getCommitted())
            {
                if (item.Tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur or AnnotationTool.SolidBlock)
                    continue;
                if (ReferenceEquals(item, _getHiddenItem()))
                    continue;
                ImageRedactionEngine.DrawVectorAnnotation(dc, item, 0, 0);
            }

            var live = _getInProgress();
            if (live != null)
            {
                if (live.Tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur or AnnotationTool.SolidBlock)
                {
                    DrawRedactionDragPreview(dc, live);
                }
                else
                {
                    ImageRedactionEngine.DrawVectorAnnotation(dc, live, 0, 0);
                }
            }

            dc.Pop();
        }

        private static void DrawRedactionDragPreview(DrawingContext dc, AnnotationItem item)
        {
            Color accent = item.Tool switch
            {
                AnnotationTool.GaussianBlur => Color.FromRgb(0xA8, 0x55, 0xF7),
                AnnotationTool.SolidBlock => item.StrokeColor,
                _ => Color.FromRgb(0x38, 0xBD, 0xF8)
            };

            var rect = item.GetNormalizedRect();
            var strokeBrush = CreateFrozenBrush(accent);
            var fillBrush = CreateFrozenBrush(Color.FromArgb(45, accent.R, accent.G, accent.B));
            var pen = new Pen(strokeBrush, 2) { DashStyle = DashStyles.Dash };
            pen.Freeze();
            dc.DrawRectangle(fillBrush, pen, rect);
        }
    }

    #endregion
}
