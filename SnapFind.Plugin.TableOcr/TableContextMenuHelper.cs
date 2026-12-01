using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 构建表格结果窗口的 Fluent 风格单元格右键菜单。
/// </summary>
internal static class TableContextMenuHelper
{
    public static ContextMenu BuildCellContextMenu(
        int row,
        int col,
        Action<int> insertRow,
        Action<int> insertCol,
        Action<int> deleteRow,
        Action<int> deleteCol)
    {
        var menu = new ContextMenu
        {
            HasDropShadow = false,
            Template = BuildFluentContextMenuTemplate()
        };
        menu.Items.Add(CreateMenuItem(TableOcrPlugin.L("在上方插入行", "Insert Row Above"), "M12 19 L12 5 M5 12 L12 5 L19 12", false, () => insertRow(row)));
        menu.Items.Add(CreateMenuItem(TableOcrPlugin.L("在下方插入行", "Insert Row Below"), "M12 5 L12 19 M5 12 L12 19 L19 12", false, () => insertRow(row + 1)));
        menu.Items.Add(CreateMenuSeparator());
        menu.Items.Add(CreateMenuItem(TableOcrPlugin.L("在左侧插入列", "Insert Column Left"), "M19 12 L5 12 M12 5 L5 12 L12 19", false, () => insertCol(col)));
        menu.Items.Add(CreateMenuItem(TableOcrPlugin.L("在右侧插入列", "Insert Column Right"), "M5 12 L19 12 M12 5 L19 12 L12 19", false, () => insertCol(col + 1)));
        menu.Items.Add(CreateMenuSeparator());
        menu.Items.Add(CreateMenuItem(TableOcrPlugin.L("删除当前行", "Delete Row"), "M3 6 L21 6 M8 6 L8 4 L16 4 L16 6 M19 6 L18 20 L6 20 L5 6", true, () => deleteRow(row)));
        menu.Items.Add(CreateMenuItem(TableOcrPlugin.L("删除当前列", "Delete Column"), "M3 6 L21 6 M8 6 L8 4 L16 4 L16 6 M19 6 L18 20 L6 20 L5 6", true, () => deleteCol(col)));
        return menu;
    }

    private static ControlTemplate BuildFluentContextMenuTemplate()
    {
        var template = new ControlTemplate(typeof(ContextMenu));
        var shadowBox = new FrameworkElementFactory(typeof(Border));
        shadowBox.SetValue(FrameworkElement.MarginProperty, new Thickness(8));
        shadowBox.SetValue(UIElement.EffectProperty, new DropShadowEffect
        {
            Color = Color.FromRgb(15, 23, 42),
            BlurRadius = 18,
            ShadowDepth = 4,
            Opacity = 0.14
        });

        var card = new FrameworkElementFactory(typeof(Border));
        card.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        card.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        card.SetValue(Border.PaddingProperty, new Thickness(5));
        card.SetValue(FrameworkElement.MinWidthProperty, 176.0);
        card.SetValue(Border.BackgroundProperty, WindowChromeHelper.GetBrush("SurfaceCard", "#FFFFFF"));
        card.SetValue(Border.BorderBrushProperty, WindowChromeHelper.GetBrush("BorderLight", "#E5E7EB"));

        var items = new FrameworkElementFactory(typeof(ItemsPresenter));
        card.AppendChild(items);
        shadowBox.AppendChild(card);
        template.VisualTree = shadowBox;
        return template;
    }

    private static Separator CreateMenuSeparator()
    {
        var sepTemplate = new ControlTemplate(typeof(Separator));
        var line = new FrameworkElementFactory(typeof(Border));
        line.SetValue(FrameworkElement.HeightProperty, 1.0);
        line.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 3, 6, 3));
        line.SetValue(Border.BackgroundProperty, WindowChromeHelper.GetBrush("BorderLight", "#E5E7EB"));
        sepTemplate.VisualTree = line;

        return new Separator { Template = sepTemplate };
    }

    private static MenuItem CreateMenuItem(string header, string iconData, bool isDanger, Action onClick)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(iconData),
            StrokeThickness = 1.75,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetBinding(System.Windows.Shapes.Path.StrokeProperty, new Binding(Control.ForegroundProperty.Name)
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(MenuItem), 1)
        });

        var text = new TextBlock
        {
            Text = header,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(icon);
        row.Children.Add(text);

        var template = new ControlTemplate(typeof(MenuItem));
        var bd = new FrameworkElementFactory(typeof(Border), "ItemBd");
        bd.SetValue(FrameworkElement.HeightProperty, 30.0);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.PaddingProperty, new Thickness(9, 0, 10, 0));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        template.VisualTree = bd;

        var hl = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
        if (isDanger)
        {
            hl.Setters.Add(new Setter(Border.BackgroundProperty, WindowChromeHelper.DangerSoftBrush, "ItemBd"));
            hl.Setters.Add(new Setter(Control.ForegroundProperty, WindowChromeHelper.DangerBrush));
            text.SetBinding(TextBlock.ForegroundProperty, new Binding(Control.ForegroundProperty.Name)
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(MenuItem), 1)
            });
        }
        else
        {
            hl.Setters.Add(new Setter(Border.BackgroundProperty, WindowChromeHelper.HoverBrush, "ItemBd"));
            hl.Setters.Add(new Setter(Control.ForegroundProperty, WindowChromeHelper.GetBrush("BrandBlue", "#0078D4")));
        }
        template.Triggers.Add(hl);

        var item = new MenuItem
        {
            Header = row,
            Cursor = Cursors.Hand,
            Template = template
        };
        item.SetResourceReference(Control.ForegroundProperty, "TextMuted");
        item.Click += (_, _) => onClick();
        return item;
    }
}
