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
    private readonly ScreenSnapshot _snapshot;
    private readonly AnnotationRenderLayer _annotationLayer;

    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    private OverlayStage _stage = OverlayStage.Selecting;
    private bool _isDraggingSelection;
    private bool _isMovingSelection;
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

    private CancellationTokenSource? _detectCts;
    private List<DetectedRegion> _detectedRegions = new();
    private List<DetectedRegion> _currentHoverCandidates = new();
    private int _hoverCandidateIndex;
    private DetectedRegion? _activeHoverRegion;
    private bool _isDetectingRegions;

    private bool _isInitialized;

    public CaptureOverlayWindow(
        SnapStudioConfig config,
        IHostServices? host,
        Action<BitmapSource, double, double, double?, double?> onPinRequested,
        Action<SnapStudioConfig> onConfigChanged)
    {
        _config = config ?? new SnapStudioConfig();
        _host = host;
        _onPinRequested = onPinRequested;
        _onConfigChanged = onConfigChanged;

        _mosaicBlockSize = Math.Clamp(_config.DefaultMosaicBlockSize, 4, 48);
        _gaussianRadius = Math.Clamp(_config.DefaultGaussianRadius, 2, 30);
        _currentStrokeThickness = Math.Clamp(_config.DefaultStrokeThickness, 1, 14);
        if (TryParseColor(_config.DefaultStrokeColor, out var parsedColor))
            _currentColor = parsedColor;

        _snapshot = ScreenCaptureService.CaptureVirtualScreen();

        ThemeHelper.ApplyPaletteResources(this);
        InitializeComponent();

        MagnifierImage.Source = _magnifierBmp;
        MagnifierColorPreview.Background = _magnifierSwatchBrush;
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

        var initialBmp = BuildDpiBitmap(_snapshot.Pixels, _dpiScaleX, _dpiScaleY);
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
        _altReadyForPeek = !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        _isInitialized = true;
    }

    private BitmapSource BuildDpiBitmap(byte[] pixels, double sx, double sy)
    {
        var bmp = BitmapSource.Create(
            _snapshot.PixelWidth,
            _snapshot.PixelHeight,
            96.0 * sx,
            96.0 * sy,
            PixelFormats.Bgra32,
            null,
            pixels,
            _snapshot.Stride);
        bmp.Freeze();
        return bmp;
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

                var sharpBmp = BuildDpiBitmap(_snapshot.Pixels, _dpiScaleX, _dpiScaleY);
                _compositedScreenBitmap = sharpBmp;
                ScreenBackgroundImage.Source = sharpBmp;
                UpdateMaskGeometry(Rect.Empty);
            }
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
            Canvas.SetLeft(SelectingHintPill, Math.Max(12, (Width - SelectingHintPill.DesiredSize.Width) / 2.0));
            Canvas.SetTop(SelectingHintPill, Math.Max(12, Height - SelectingHintPill.DesiredSize.Height - 54));
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.ForceForegroundWindow(hwnd);
        Activate();
        Focus();
        Keyboard.Focus(this);

        // 窗口首次弹出时立即按当前鼠标位置绘制十字标线，并启动 60Hz 光标跟随定时器，
        // 避免无边框 Topmost 窗口刚通过热键弹出时因焦点切换导致 WPF MouseMove 未触发而十字标线不动。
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

        if (_activeTool is AnnotationTool.Text or AnnotationTool.None && _selectionPixelRect.Contains(pxPos))
        {
            var hitText = HitTestTextAnnotation(pxPos);
            if (hitText != null)
            {
                if (e.ClickCount == 2)
                {
                    BeginEditExistingText(hitText);
                    return;
                }
                SelectTextAnnotation(hitText);
                _isDraggingTextItem = true;
                _textDragOriginalStart = hitText.StartPoint;
                _textDragOffsetPixel = new Point(pxPos.X - hitText.StartPoint.X, pxPos.Y - hitText.StartPoint.Y);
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
                StrokeColor = _currentColor,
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
            StrokeColor = _currentColor,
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

        if (_isDraggingTextItem && _selectedTextItem != null)
        {
            Point newPt = ClampToRect(
                new Point(pxPos.X - _textDragOffsetPixel.X, pxPos.Y - _textDragOffsetPixel.Y),
                _selectionPixelRect);
            _selectedTextItem.StartPoint = newPt;
            _selectedTextItem.EndPoint = newPt;
            UpdateTextSelectionBox(_selectedTextItem);
            _annotationLayer.InvalidateVisual();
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

        if (_activeTool is AnnotationTool.Text or AnnotationTool.None && InlineTextBox.Visibility != Visibility.Visible)
        {
            var hoverText = _selectionPixelRect.Contains(pxPos) ? HitTestTextAnnotation(pxPos) : null;
            if (hoverText != null)
            {
                Cursor = Cursors.SizeAll;
                UpdateTextSelectionBox(hoverText);
            }
            else
            {
                Cursor = _activeTool == AnnotationTool.None ? Cursors.Arrow : Cursors.Cross;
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

        if (_isDraggingTextItem)
        {
            _isDraggingTextItem = false;
            if (_selectedTextItem != null)
            {
                var movedItem = _selectedTextItem;
                var oldPt = _textDragOriginalStart;
                var newPt = movedItem.StartPoint;
                if (Math.Abs(newPt.X - oldPt.X) >= 1.0 || Math.Abs(newPt.Y - oldPt.Y) >= 1.0)
                {
                    PushUndo(
                        () => { movedItem.StartPoint = oldPt; movedItem.EndPoint = oldPt; SelectTextAnnotation(movedItem); _annotationLayer.InvalidateVisual(); },
                        () => { movedItem.StartPoint = newPt; movedItem.EndPoint = newPt; SelectTextAnnotation(movedItem); _annotationLayer.InvalidateVisual(); });
                }
            }
            UpdateTextSelectionBox(_selectedTextItem);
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

            if (_pendingSmartClickCandidate && _activeHoverRegion != null)
            {
                var region = _activeHoverRegion;
                var smartItem = new AnnotationItem
                {
                    Tool = _activeTool,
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

        Close();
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
        HideCrosshairLines();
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

        string modeName = _activeTool == AnnotationTool.GaussianBlur ? "高斯模糊" : "马赛克";
        string tabHint = overlapCount > 1 ? $" · Tab切换({(_hoverCandidateIndex + 1)}/{overlapCount})" : "";
        SmartHoverBadgeText.Text = $"{region.Label} → 单击{modeName}{tabHint}";
        SmartHoverBadge.BorderBrush = strokeBrush;
        SmartHoverBadge.Visibility = Visibility.Visible;

        SmartHoverBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double badgeY = Math.Max(4, dipRect.Top - SmartHoverBadge.DesiredSize.Height - 4);
        double badgeX = Math.Clamp(dipRect.Left, 4, Math.Max(4, Width - SmartHoverBadge.DesiredSize.Width - 4));
        Canvas.SetLeft(SmartHoverBadge, badgeX);
        Canvas.SetTop(SmartHoverBadge, badgeY);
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

    private void UpdateWindowHoverHighlight(Point pxPos)
    {
        _hoveredWindowCandidate = null;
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
                    _hoveredWindowPixelRect = rel;
                    Rect dipHit = PixelToDip(rel);
                    Canvas.SetLeft(WindowHoverBorder, dipHit.X);
                    Canvas.SetTop(WindowHoverBorder, dipHit.Y);
                    WindowHoverBorder.Width = dipHit.Width;
                    WindowHoverBorder.Height = dipHit.Height;
                    WindowHoverBorder.Visibility = Visibility.Visible;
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
        int centerIdx = py * _snapshot.Stride + px * 4;
        _lastPickedColor = Color.FromRgb(_snapshot.Pixels[centerIdx + 2], _snapshot.Pixels[centerIdx + 1], _snapshot.Pixels[centerIdx]);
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

            byte[] src = _snapshot.Pixels;
            int srcStride = _snapshot.Stride;
            int maxX = _snapshot.PixelWidth - 1;
            int maxY = _snapshot.PixelHeight - 1;

            for (int row = 0; row < magH; row++)
            {
                int sy = Math.Clamp(py - halfH + row, 0, maxY);
                int srcRow = sy * srcStride;
                int dstRow = row * magW * 4;
                for (int col = 0; col < magW; col++)
                {
                    int sx = Math.Clamp(px - halfW + col, 0, maxX);
                    int sIdx = srcRow + sx * 4;
                    int dIdx = dstRow + col * 4;
                    _magnifierBuf[dIdx] = src[sIdx];
                    _magnifierBuf[dIdx + 1] = src[sIdx + 1];
                    _magnifierBuf[dIdx + 2] = src[sIdx + 2];
                    _magnifierBuf[dIdx + 3] = 255;
                }
            }

            _magnifierBmp.WritePixels(new Int32Rect(0, 0, magW, magH), _magnifierBuf, magW * 4, 0);

            int centerIdx = py * srcStride + px * 4;
            _lastPickedColor = Color.FromRgb(src[centerIdx + 2], src[centerIdx + 1], src[centerIdx]);
            _magnifierSwatchBrush.Color = _lastPickedColor;

            MagnifierCoordText.Text = $"X:{px} Y:{py}";
            UpdateMagnifierColorLabel();
        }

        double left = dipPos.X + 18;
        double top = dipPos.Y + 18;
        if (left + 124 > Width) left = dipPos.X - 130;
        if (top + 120 > Height) top = dipPos.Y - 126;

        Canvas.SetLeft(MagnifierPanel, Math.Max(4, left));
        Canvas.SetTop(MagnifierPanel, Math.Max(4, top));
        MagnifierPanel.Visibility = Visibility.Visible;
    }

    private void UpdateMagnifierColorLabel()
    {
        MagnifierColorText.Text = _magnifierHexMode
            ? $"#{_lastPickedColor.R:X2}{_lastPickedColor.G:X2}{_lastPickedColor.B:X2}"
            : $"RGB({_lastPickedColor.R},{_lastPickedColor.G},{_lastPickedColor.B})";
    }

    private void ShowColorToast(string text)
    {
        ColorCopyToastText.Text = text;
        ColorCopyToast.Visibility = Visibility.Visible;
        ColorCopyToast.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(ColorCopyToast, Math.Max(12, (Width - ColorCopyToast.DesiredSize.Width) / 2.0));
        Canvas.SetTop(ColorCopyToast, 24);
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

        Rect dip = PixelToDip(_selectionPixelRect);
        UpdateMaskGeometry(dip);

        Canvas.SetLeft(SelectionBorder, dip.X);
        Canvas.SetTop(SelectionBorder, dip.Y);
        SelectionBorder.Width = dip.Width;
        SelectionBorder.Height = dip.Height;
        SelectionBorder.Visibility = Visibility.Visible;

        SizeBadgeText.Text = $"{(int)Math.Round(_selectionPixelRect.Width)} × {(int)Math.Round(_selectionPixelRect.Height)}";
        SizeBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(SizeBadge, dip.X);
        Canvas.SetTop(SizeBadge, Math.Max(4, dip.Y - 26));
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

        bool hasRedaction = _annotations.Any(a => a.Tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur);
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

        double left = Math.Clamp(dip.Right - tbSize.Width, 8, Math.Max(8, Width - tbSize.Width - 8));
        double top = dip.Bottom + 8;

        if (top + tbSize.Height > Height - 8)
        {
            top = dip.Top - tbSize.Height - 8;
        }
        if (top < 8)
        {
            top = Math.Max(8, dip.Bottom - tbSize.Height - 8);
        }

        Canvas.SetLeft(ToolbarContainer, left);
        Canvas.SetTop(ToolbarContainer, top);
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
            _ => AnnotationTool.None
        };

        SetActiveTool(_activeTool == target ? AnnotationTool.None : target);
    }

    private void SetActiveTool(AnnotationTool tool)
    {
        _activeTool = tool;
        if (tool is not (AnnotationTool.Text or AnnotationTool.None))
            SelectTextAnnotation(null);

        foreach (var b in new[] { BtnRect, BtnEllipse, BtnArrow, BtnPen, BtnHighlighter, BtnText, BtnStep, BtnMosaic, BtnGaussian })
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

            if (tool == AnnotationTool.Mosaic)
            {
                RedactionStrengthSlider.Minimum = 4;
                RedactionStrengthSlider.Maximum = 48;
                RedactionStrengthSlider.Value = _mosaicBlockSize;
                RedactionStrengthLabel.Text = $"马赛克块: {_mosaicBlockSize}px";
            }
            else
            {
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
            HideSmartHoverVisual();
        }

        PositionToolbar();
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex && TryParseColor(hex, out var c))
        {
            _currentColor = c;
            _config.DefaultStrokeColor = hex;
            InlineTextBox.Foreground = CreateFrozenBrush(c);
            if (_selectedTextItem != null)
            {
                _selectedTextItem.StrokeColor = c;
                _annotationLayer.InvalidateVisual();
            }
            _onConfigChanged(_config);
        }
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
            _selectedTextItem.FontSize = dipFontSize * _dpiScaleX;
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

    private void RedactAllSensitive_Click(object sender, RoutedEventArgs e)
    {
        var sensitiveRegions = _detectedRegions.Where(r => r.IsSensitive && r.Kind == DetectedRegionKind.SensitiveText).ToList();
        if (sensitiveRegions.Count == 0)
        {
            SmartDetectStatusText.Text = "未在当前选区检测到敏感信息（手机号/邮箱/身份证/IP/Token）";
            return;
        }

        var tool = _activeTool == AnnotationTool.GaussianBlur ? AnnotationTool.GaussianBlur : AnnotationTool.Mosaic;
        int strength = tool == AnnotationTool.Mosaic ? _mosaicBlockSize : _gaussianRadius;

        var batch = sensitiveRegions.Select(r => new AnnotationItem
        {
            Tool = tool,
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
        SmartDetectStatusText.Text = $"已一键打码 {sensitiveRegions.Count} 处敏感信息";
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
        UpdateTextSelectionBox(item);
    }

    private void UpdateTextSelectionBox(AnnotationItem? item)
    {
        if (item == null || item.Tool != AnnotationTool.Text || string.IsNullOrWhiteSpace(item.Text))
        {
            TextSelectionBox.Visibility = Visibility.Collapsed;
            return;
        }

        var bounds = ImageRedactionEngine.MeasureTextAnnotationBounds(item);
        if (bounds.IsEmpty)
        {
            TextSelectionBox.Visibility = Visibility.Collapsed;
            return;
        }

        Rect dip = PixelToDip(bounds);
        dip.Inflate(4, 2);
        Canvas.SetLeft(TextSelectionBox, dip.X);
        Canvas.SetTop(TextSelectionBox, dip.Y);
        TextSelectionBox.Width = Math.Max(8, dip.Width);
        TextSelectionBox.Height = Math.Max(8, dip.Height);
        TextSelectionBox.Visibility = Visibility.Visible;
    }

    private void BeginInlineText(Point pxPos)
    {
        _editingTextItem = null;
        SelectTextAnnotation(null);
        _pendingTextPixel = pxPos;
        InlineTextBox.Text = string.Empty;
        InlineTextBox.FontSize = 14 + _currentStrokeThickness * 1.6;
        InlineTextBox.Foreground = CreateFrozenBrush(_currentColor);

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
        _pendingTextPixel = item.StartPoint;
        InlineTextBox.Text = item.Text ?? string.Empty;
        InlineTextBox.FontSize = Math.Max(10, item.FontSize / _dpiScaleX);
        InlineTextBox.Foreground = CreateFrozenBrush(item.StrokeColor);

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
        string text = InlineTextBox.Text;
        InlineTextBox.Visibility = Visibility.Collapsed;

        if (_editingTextItem != null)
        {
            var edited = _editingTextItem;
            _editingTextItem = null;
            string? oldText = edited.Text;
            double oldSize = edited.FontSize;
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
                if (oldText != text || Math.Abs(oldSize - newSize) > 0.1)
                {
                    PushUndo(
                        () => { edited.Text = oldText; edited.FontSize = oldSize; SelectTextAnnotation(edited); _annotationLayer.InvalidateVisual(); },
                        () => { edited.Text = text; edited.FontSize = newSize; SelectTextAnnotation(edited); _annotationLayer.InvalidateVisual(); });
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
                Text = text
            };
            CommitAddAnnotation(created);
            SelectTextAnnotation(created);
        }
    }

    private void InlineTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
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
        Canvas.SetLeft(WindowListPanel, 24);
        Canvas.SetTop(WindowListPanel, Math.Max(24, (Height - WindowListPanel.DesiredSize.Height) / 2.0));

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
            byte[] merged = new byte[_snapshot.Pixels.Length];
            Buffer.BlockCopy(_snapshot.Pixels, 0, merged, 0, merged.Length);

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
        if (InlineTextBox.Visibility == Visibility.Visible) return;

        if (_stage == OverlayStage.Selecting)
        {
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
                ShowColorToast($"已复制色值：{val}");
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
        else if (!ctrl && !shift && e.Key == Key.T) SetActiveTool(AnnotationTool.Text);
        else if (!ctrl && !shift && e.Key == Key.M) SetActiveTool(AnnotationTool.Mosaic);
        else if (!ctrl && !shift && e.Key == Key.B) SetActiveTool(AnnotationTool.GaussianBlur);
        else if (e.Key is Key.Delete or Key.Back && _selectedTextItem != null)
        {
            var removed = _selectedTextItem;
            int idx = _annotations.IndexOf(removed);
            if (idx >= 0)
            {
                _annotations.RemoveAt(idx);
                PushUndo(
                    () => { _annotations.Insert(Math.Min(idx, _annotations.Count), removed); SelectTextAnnotation(removed); _annotationLayer.InvalidateVisual(); },
                    () => { _annotations.Remove(removed); if (ReferenceEquals(_selectedTextItem, removed)) SelectTextAnnotation(null); _annotationLayer.InvalidateVisual(); });
            }
            SelectTextAnnotation(null);
            _annotationLayer.InvalidateVisual();
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down && _activeTool == AnnotationTool.None)
        {
            NudgeSelection(e.Key, shift);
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

    private void NudgeSelection(Key key, bool resize)
    {
        var r = _selectionPixelRect;
        double dx = key == Key.Left ? -1 : key == Key.Right ? 1 : 0;
        double dy = key == Key.Up ? -1 : key == Key.Down ? 1 : 0;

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
        double pinLeft = Left + _selectionPixelRect.X / _dpiScaleX;
        double pinTop = Top + _selectionPixelRect.Y / _dpiScaleY;
        Close();
        _onPinRequested(finalBmp, _dpiScaleX, _dpiScaleY, pinLeft, pinTop);
    }

    private void SaveSelection()
    {
        if (_selectionPixelRect.IsEmpty) return;
        var finalBmp = BuildResultBitmap();

        var dlg = new SaveFileDialog
        {
            Title = "保存截图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg|BMP 图片 (*.bmp)|*.bmp",
            FileName = $"SnapStudio_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };

        string initDir = !string.IsNullOrWhiteSpace(_config.DefaultSaveDirectory) && Directory.Exists(_config.DefaultSaveDirectory)
            ? _config.DefaultSaveDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (Directory.Exists(initDir))
        {
            dlg.InitialDirectory = initDir;
        }

        Topmost = false;
        bool? ok = dlg.ShowDialog(this);
        Topmost = true;

        if (ok != true) return;

        BitmapEncoder encoder = Path.GetExtension(dlg.FileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
            ".bmp" => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };

        encoder.Frames.Add(BitmapFrame.Create(finalBmp));
        using var fs = File.Create(dlg.FileName);
        encoder.Save(fs);

        _config.DefaultSaveDirectory = Path.GetDirectoryName(dlg.FileName) ?? _config.DefaultSaveDirectory;
        _onConfigChanged(_config);
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _crosshairTimer.Stop();
        _toastTimer.Stop();
        _detectCts?.Cancel();
        _detectCts?.Dispose();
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
        tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur;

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
                if (item.Tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur)
                    continue;
                if (ReferenceEquals(item, _getHiddenItem()))
                    continue;
                ImageRedactionEngine.DrawVectorAnnotation(dc, item, 0, 0);
            }

            var live = _getInProgress();
            if (live != null)
            {
                if (live.Tool is AnnotationTool.Mosaic or AnnotationTool.GaussianBlur)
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
            Color accent = item.Tool == AnnotationTool.GaussianBlur
                ? Color.FromRgb(0xA8, 0x55, 0xF7)
                : Color.FromRgb(0x38, 0xBD, 0xF8);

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
