using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Button = System.Windows.Controls.Button;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;

namespace SnapFind.Plugin.SnapStudio;

public sealed class CaptureHistoryWindow : Window
{
    private readonly Action<CaptureHistoryEntry> _onRestoreEntry;
    private readonly Action<CaptureHistoryEntry> _onPinEntry;
    private readonly Action _onStartNewCapture;
    private readonly StackPanel _listPanel;
    private readonly FluentPalette _palette;

    public CaptureHistoryWindow(
        Action<CaptureHistoryEntry> onRestoreEntry,
        Action<CaptureHistoryEntry> onPinEntry,
        Action onStartNewCapture,
        Window? owner = null)
    {
        _onRestoreEntry = onRestoreEntry ?? throw new ArgumentNullException(nameof(onRestoreEntry));
        _onPinEntry = onPinEntry ?? throw new ArgumentNullException(nameof(onPinEntry));
        _onStartNewCapture = onStartNewCapture ?? throw new ArgumentNullException(nameof(onStartNewCapture));

        ThemeHelper.ApplyPaletteResources(this);
        _palette = ThemeHelper.GetCurrentPalette();

        Title = SnapStudioPlugin.L("最近截图 · SnapStudio", "Recent Captures · SnapStudio");
        Width = 460;
        Height = 480;
        MinWidth = 380;
        MinHeight = 320;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        Background = _palette.WindowBg;
        Foreground = _palette.TextMain;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        if (owner != null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 36,
            CornerRadius = new CornerRadius(8),
            GlassFrameThickness = new Thickness(1),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false
        });

        SourceInitialized += (_, _) => ThemeHelper.ApplyDwmWindowChrome(this);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleBar = BuildTitleBar();
        Grid.SetRow(titleBar, 0);
        root.Children.Add(titleBar);

        _listPanel = new StackPanel
        {
            Margin = new Thickness(14, 10, 14, 14)
        };

        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _listPanel
        };
        Grid.SetRow(scrollViewer, 1);
        root.Children.Add(scrollViewer);

        Content = root;
        RefreshList();
    }

    public void RefreshList()
    {
        _listPanel.Children.Clear();
        IReadOnlyList<CaptureHistoryEntry> entries = CaptureHistoryStore.GetEntries();
        if (entries.Count == 0)
        {
            _listPanel.Children.Add(BuildEmptyState());
            return;
        }

        foreach (var entry in entries)
        {
            _listPanel.Children.Add(BuildEntryCard(entry));
        }
    }

    private UIElement BuildTitleBar()
    {
        var bar = new Border
        {
            Background = _palette.TitlebarBg,
            BorderBrush = _palette.BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = SnapStudioPlugin.L("最近截图", "Recent Captures"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMain,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 8, 0)
        };
        Grid.SetColumn(title, 0);
        grid.Children.Add(title);

        var closeBtn = new Button
        {
            Content = "✕",
            Width = 38,
            Height = 36,
            FontSize = 12,
            Background = Brushes.Transparent,
            Foreground = _palette.TextSub,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = SnapStudioPlugin.L("关闭 (Esc)", "Close (Esc)")
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.MouseEnter += (_, _) =>
        {
            closeBtn.Background = _palette.CloseHoverBg;
            closeBtn.Foreground = _palette.TextMain;
        };
        closeBtn.MouseLeave += (_, _) =>
        {
            closeBtn.Background = Brushes.Transparent;
            closeBtn.Foreground = _palette.TextSub;
        };
        closeBtn.Click += (_, _) => Close();
        Grid.SetColumn(closeBtn, 1);
        grid.Children.Add(closeBtn);

        bar.Child = grid;
        return bar;
    }

    private UIElement BuildEmptyState()
    {
        var box = new Border
        {
            Background = _palette.CardBg,
            BorderBrush = _palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(20, 28, 20, 28),
            Margin = new Thickness(0, 24, 0, 0)
        };

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = SnapStudioPlugin.L("暂无历史截图记录", "No recent captures yet"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMain,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        stack.Children.Add(new TextBlock
        {
            Text = SnapStudioPlugin.L(
                "完成或取消选区后会自动缓存最近 8 次截图，方便随时恢复编辑或钉屏。",
                "Up to 8 recent captures are cached automatically for quick editing or pinning."),
            FontSize = 12,
            Foreground = _palette.TextSub,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 8, 0, 16)
        });

        var startBtn = CreateActionButton(
            SnapStudioPlugin.L("立即截图", "New Capture"),
            isPrimary: true);
        startBtn.HorizontalAlignment = HorizontalAlignment.Center;
        startBtn.Click += (_, _) =>
        {
            Close();
            _onStartNewCapture();
        };
        stack.Children.Add(startBtn);

        box.Child = stack;
        return box;
    }

    private UIElement BuildEntryCard(CaptureHistoryEntry entry)
    {
        var card = new Border
        {
            Background = _palette.CardBg,
            BorderBrush = _palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbBorder = new Border
        {
            Width = 72,
            Height = 48,
            CornerRadius = new CornerRadius(4),
            Background = _palette.SurfaceBg,
            BorderBrush = _palette.BorderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        var thumbSource = TryRenderThumbnail(entry);
        if (thumbSource != null)
        {
            thumbBorder.Child = new Image
            {
                Source = thumbSource,
                Stretch = Stretch.Uniform
            };
        }
        Grid.SetColumn(thumbBorder, 0);
        grid.Children.Add(thumbBorder);

        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0)
        };
        infoStack.Children.Add(new TextBlock
        {
            Text = entry.DisplayTitle,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMain,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = entry.DisplaySubtitle,
            FontSize = 11,
            Foreground = _palette.TextSub,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        var btnStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var editBtn = CreateActionButton(SnapStudioPlugin.L("编辑", "Edit"), isPrimary: true);
        editBtn.Margin = new Thickness(0, 0, 6, 0);
        editBtn.Click += (_, _) =>
        {
            Close();
            _onRestoreEntry(entry);
        };
        btnStack.Children.Add(editBtn);

        var pinBtn = CreateActionButton(SnapStudioPlugin.L("钉屏", "Pin"), isPrimary: false);
        pinBtn.Click += (_, _) =>
        {
            Close();
            _onPinEntry(entry);
        };
        btnStack.Children.Add(pinBtn);

        Grid.SetColumn(btnStack, 2);
        grid.Children.Add(btnStack);

        card.Child = grid;
        return card;
    }

    private Button CreateActionButton(string text, bool isPrimary)
    {
        var normalBg = isPrimary ? _palette.Accent : _palette.SurfaceBg;
        var hoverBg = isPrimary ? FreezeColor(0x10, 0x6E, 0xBE) : _palette.HoverBg;
        var normalFg = isPrimary ? Brushes.White : _palette.TextMain;

        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "Bd";
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hoverTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "Bd"));
        template.Triggers.Add(hoverTrigger);

        return new Button
        {
            Content = text,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            Background = normalBg,
            Foreground = normalFg,
            BorderBrush = isPrimary ? _palette.Accent : _palette.BorderBrush,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Template = template
        };
    }

    private static SolidColorBrush FreezeColor(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal static BitmapSource? TryRenderThumbnail(CaptureHistoryEntry entry)
    {
        try
        {
            var source = entry.CompositedBitmap ?? entry.Snapshot.Bitmap;
            return ImageRedactionEngine.RenderFinalImage(source, entry.SelectionPixelRect, entry.Annotations);
        }
        catch
        {
            return entry.CompositedBitmap;
        }
    }
}
