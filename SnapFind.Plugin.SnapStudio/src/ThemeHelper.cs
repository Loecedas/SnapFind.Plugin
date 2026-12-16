using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace SnapFind.Plugin.SnapStudio;

public sealed class FluentPalette
{
    public bool IsDark { get; init; }
    public SolidColorBrush WindowBg { get; init; } = null!;
    public SolidColorBrush TitlebarBg { get; init; } = null!;
    public SolidColorBrush CardBg { get; init; } = null!;
    public SolidColorBrush SurfaceBg { get; init; } = null!;
    public SolidColorBrush InputBg { get; init; } = null!;
    public SolidColorBrush BorderBrush { get; init; } = null!;
    public SolidColorBrush DialogBorderBrush { get; init; } = null!;
    public SolidColorBrush CloseHoverBg { get; init; } = null!;
    public SolidColorBrush TextMain { get; init; } = null!;
    public SolidColorBrush TextSub { get; init; } = null!;
    public SolidColorBrush HoverBg { get; init; } = null!;
    public SolidColorBrush Accent { get; init; } = null!;
}

public static class ThemeHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch { }
        return false;
    }

    public static FluentPalette GetCurrentPalette()
    {
        bool dark = IsDarkTheme();
        return dark
            ? new FluentPalette
            {
                IsDark = true,
                WindowBg = Freeze(Color.FromRgb(0x20, 0x20, 0x20)),
                TitlebarBg = Freeze(Color.FromRgb(0x24, 0x24, 0x29)),
                CardBg = Freeze(Color.FromRgb(0x26, 0x26, 0x2B)),
                SurfaceBg = Freeze(Color.FromRgb(0x1A, 0x1A, 0x1E)),
                InputBg = Freeze(Color.FromRgb(0x17, 0x17, 0x1A)),
                BorderBrush = Freeze(Color.FromRgb(0x50, 0x50, 0x5A)),
                DialogBorderBrush = Freeze(Color.FromRgb(0x5A, 0x5A, 0x66)),
                CloseHoverBg = Freeze(Color.FromRgb(0x38, 0x38, 0x3F)),
                TextMain = Freeze(Color.FromRgb(0xF4, 0xF4, 0xF5)),
                TextSub = Freeze(Color.FromRgb(0xA1, 0xA1, 0xAA)),
                HoverBg = Freeze(Color.FromRgb(0x32, 0x32, 0x3A)),
                Accent = Freeze(Color.FromRgb(0x38, 0xBD, 0xF8))
            }
            : new FluentPalette
            {
                IsDark = false,
                WindowBg = Freeze(Color.FromRgb(0xF3, 0xF3, 0xF3)),
                TitlebarBg = Freeze(Color.FromRgb(0xF3, 0xF3, 0xF3)),
                CardBg = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF)),
                SurfaceBg = Freeze(Color.FromRgb(0xF3, 0xF3, 0xF3)),
                InputBg = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF)),
                BorderBrush = Freeze(Color.FromRgb(0xE5, 0xE5, 0xE5)),
                DialogBorderBrush = Freeze(Color.FromRgb(0xD6, 0xD6, 0xD6)),
                CloseHoverBg = Freeze(Color.FromRgb(0xED, 0xED, 0xED)),
                TextMain = Freeze(Color.FromRgb(0x18, 0x18, 0x1B)),
                TextSub = Freeze(Color.FromRgb(0x52, 0x52, 0x5B)),
                HoverBg = Freeze(Color.FromRgb(0xED, 0xED, 0xED)),
                Accent = Freeze(Color.FromRgb(0x00, 0x78, 0xD4))
            };
    }

    public static void ApplyPaletteResources(FrameworkElement target)
    {
        var p = GetCurrentPalette();
        target.Resources["ThemeWindowBg"] = p.WindowBg;
        target.Resources["ThemeTitlebarBg"] = p.TitlebarBg;
        target.Resources["ThemeCardBg"] = p.CardBg;
        target.Resources["ThemeSurfaceBg"] = p.SurfaceBg;
        target.Resources["ThemeInputBg"] = p.InputBg;
        target.Resources["ThemeBorderBrush"] = p.BorderBrush;
        target.Resources["ThemeDialogBorder"] = p.DialogBorderBrush;
        target.Resources["ThemeCloseHoverBg"] = p.CloseHoverBg;
        target.Resources["ThemeTextMain"] = p.TextMain;
        target.Resources["ThemeTextSub"] = p.TextSub;
        target.Resources["ThemeHoverBg"] = p.HoverBg;
        target.Resources["ThemeAccent"] = p.Accent;
    }

    public static void ApplyDwmWindowChrome(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = IsDarkTheme() ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            var v = Environment.OSVersion.Version;
            if (v.Major > 10 || (v.Major == 10 && v.Build >= 22000))
            {
                int corner = DWMWCP_ROUND;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            }
        }
        catch { }
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
