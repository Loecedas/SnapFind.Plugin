using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 插件自带的控件样式（<c>PluginStyles.xaml</c>）：下拉、下拉项、开关、划词气泡的按钮与通道切换。
///
/// 为什么不用宿主的：插件是给别人导入到**官方宿主**里用的，宿主模板的细节（下拉弹层投影、
/// 悬停与选中同色、勾选态悬停把白滑块刷黑）我们改不了，也不能要求用户换宿主。
///
/// 加载方式刻意用**相对 pack URI**（和 XAML 生成的 InitializeComponent 同一套）：
/// 插件被宿主加载进独立 AssemblyLoadContext 时，绝对 pack URI 可能解析不到程序集；
/// 失败就回退到宿主模板，宁可样式普通也不能让窗口打不开。
/// </summary>
internal static class PluginStyles
{
    private const string DictionaryUri = "/SnapFind.Plugin.Translation;component/PluginStyles.xaml";

    private static Dictionary<string, object?>? _resources;

    /// <summary>按 key 取插件自带样式；资源字典没加载起来时返回 null，调用方自行降级。</summary>
    public static Style? Style(string key) => Resource(key) as Style;

    /// <summary>按 key 取插件自带模板（目前只用到宿主降级路径，保留对称入口）。</summary>
    public static ControlTemplate? Template(string key) => Resource(key) as ControlTemplate;

    public static void ApplyComboBox(ComboBox combo)
    {
        if (Style("PluginComboBox") is { } style)
        {
            combo.Style = style;
            if (Style("PluginComboBoxItem") is { } itemStyle) combo.ItemContainerStyle = itemStyle;
            return;
        }

        // 降级：用宿主的模板，至少能正常下拉。
        if (Application.Current?.TryFindResource("ThemeComboBoxTemplate") is ControlTemplate hostTemplate)
        {
            combo.Template = hostTemplate;
        }
    }

    public static void ApplySwitch(CheckBox toggle)
    {
        if (Style("PluginSwitch") is { } style) toggle.Style = style;
        else if (Application.Current?.TryFindResource("FluentSwitchStyle") is Style hostSwitch) toggle.Style = hostSwitch;
    }

    private static object? Resource(string key)
    {
        Dictionary<string, object?>? resources = EnsureLoaded();
        if (resources == null) return null;
        return resources.TryGetValue(key, out object? value) ? value : null;
    }

    private static Dictionary<string, object?>? EnsureLoaded()
    {
        if (_resources != null) return _resources;

        try
        {
            var dictionary = (ResourceDictionary)Application.LoadComponent(
                new Uri(DictionaryUri, UriKind.Relative));

            // 一次性拷进普通字典：后续查找不依赖 ResourceDictionary 的键枚举语义。
            var resources = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (object key in dictionary.Keys)
            {
                if (key is string name) resources[name] = dictionary[key];
            }

            _resources = resources;
        }
        catch (Exception)
        {
            // 资源加载失败：调用方回退到宿主模板。标记成空字典，避免每次调用都重试。
            _resources = new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        return _resources;
    }
}
