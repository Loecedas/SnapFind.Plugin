using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 读取当前程序里的选中文本，**不经过剪贴板**。
///
/// 主路径：UI Automation 的 TextPattern。Edge/Chrome、Word、记事本、VS Code、
/// 大部分 UIA/WinUI 控件都实现了它，能直接拿到选中字符串，不改变剪贴板，
/// 也不模拟任何按键。
///
/// 兜底：焦点元素取不到时，用 GetGUIThreadInfo 找到实际的焦点子窗口，
/// 再从该窗口的 AutomationElement 上再试一次 TextPattern（经典 Edit 控件
/// 通过 MSAA→UIA 桥接通常也能读）。
///
/// 两条都读不到时返回 null，由调用方决定提示用户改用「兼容模式」或打开翻译窗口。
/// </summary>
internal static class SelectionReader
{
    private const int MaxChars = 5000;

    /// <summary>返回选中的文本；读不到（或没有选区）返回 null。</summary>
    public static string? TryReadSelection()
    {
        string? direct = ReadWithAncestors(SafeFocusedElement());
        if (!string.IsNullOrWhiteSpace(direct)) return Normalize(direct);

        string? viaFocusHandle = ReadWithAncestors(SafeFocusElement());
        if (!string.IsNullOrWhiteSpace(viaFocusHandle)) return Normalize(viaFocusHandle);

        return null;
    }

    /// <summary>把剪贴板兼容模式取到的文本也走同一套规范化（多段 / 列表要保形）。</summary>
    public static string NormalizeExternal(string text) => Normalize(text);

    /// <summary>
    /// 选区的屏幕矩形（**物理像素**，多行时取并集）。
    ///
    /// 用来给划词结果窗口定位：矩形是区域，比光标点稳定得多——即使 DPI 换算
    /// 有 1~2px 误差也看不出来，而光标点一旦算错就整体偏移。
    /// 拿不到（老式程序、自绘控件、沙箱进程）返回 null，调用方退化成屏幕居中。
    /// </summary>
    public static Rect? TryReadSelectionBounds()
    {
        return ReadBoundsWithAncestors(SafeFocusedElement())
            ?? ReadBoundsWithAncestors(SafeFocusElement());
    }

    private static Rect? ReadBoundsWithAncestors(AutomationElement? element)
    {
        AutomationElement? current = element;
        for (int depth = 0; depth < 4 && current != null; depth++)
        {
            Rect? bounds = ReadBoundsFromElement(current);
            if (bounds.HasValue) return bounds;
            try { current = TreeWalker.ControlViewWalker.GetParent(current); }
            catch (Exception) { return null; }
        }
        return null;
    }

    private static Rect? ReadBoundsFromElement(AutomationElement? element)
    {
        if (element == null) return null;

        try
        {
            if (element.Current.IsPassword) return null;
            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out object pattern)) return null;

            TextPatternRange[] ranges = ((TextPattern)pattern).GetSelection();
            if (ranges == null || ranges.Length == 0) return null;

            Rect? union = null;
            foreach (TextPatternRange range in ranges)
            {
                Rect[] rects = range.GetBoundingRectangles();
                if (rects == null) continue;

                foreach (Rect part in rects)
                {
                    if (part.Width <= 0 || part.Height <= 0) continue;
                    union = union is { } acc ? Rect.Union(acc, part) : part;
                }
            }

            return union;
        }
        catch (Exception)
        {
            // 跨架构 / 沙箱进程上 UIA 会抛，按「拿不到」处理。
            return null;
        }
    }

    private static string Normalize(string text)
    {
        // 关键：UIA 给的换行**不一定是 \r\n**（WebView / Word / 部分 Win32 控件给的是单独 \r）。
        // 以前只 Replace("\r\n", "\n")，单独的 \r 被服务器当空白吐掉，多段选中的译文就
        // 被挤成一大段。这里把所有“换行类”字符统一成 \n，并把 3 个以上连续换行压成 2 个。
        string value = TranslationService.NormalizeBreaks(text);
        return value.Length > MaxChars ? value[..MaxChars] : value;
    }

    private static AutomationElement? SafeFocusedElement()
    {
        try { return AutomationElement.FocusedElement; }
        catch (Exception) { return null; }
    }

    /// <summary>由前台窗口的线程信息取出真正的焦点子窗口，再包成 UIA 元素。</summary>
    private static AutomationElement? SafeFocusElement()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return null;

            uint threadId = GetWindowThreadProcessId(foreground, out _);
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (!GetGUIThreadInfo(threadId, ref info) || info.hwndFocus == IntPtr.Zero) return null;

            return AutomationElement.FromHandle(info.hwndFocus);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 有些程序把焦点放在文档里的子元素（链接、行内控件），选中区其实在祖先的
    /// TextPattern 上。这里逐级向上找 4 层，显著提高浏览器 / Office 里的命中率。
    /// </summary>
    private static string? ReadWithAncestors(AutomationElement? element)
    {
        AutomationElement? current = element;
        for (int depth = 0; depth < 4 && current != null; depth++)
        {
            string? text = ReadFromElement(current);
            if (!string.IsNullOrWhiteSpace(text)) return text;
            try { current = TreeWalker.ControlViewWalker.GetParent(current); }
            catch (Exception) { return null; }
        }
        return null;
    }

    private static string? ReadFromElement(AutomationElement? element)
    {
        if (element == null) return null;

        try
        {
            // 密码框不读，避免把凭据带进翻译请求。
            if (element.Current.IsPassword) return null;

            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out object pattern)) return null;

            TextPatternRange[] ranges = ((TextPattern)pattern).GetSelection();
            if (ranges == null || ranges.Length == 0) return null;

            var builder = new StringBuilder();
            foreach (TextPatternRange range in ranges)
            {
                string part = range.GetText(MaxChars);
                if (!string.IsNullOrEmpty(part)) builder.Append(part);
                if (builder.Length >= MaxChars) break;
            }

            return builder.Length == 0 ? null : builder.ToString();
        }
        catch (Exception)
        {
            // 跨架构 / 沙箱进程上 UIA 会抛 ElementNotAvailable 或 COM 异常，按「读不到」处理。
            return null;
        }
    }

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }
}

internal static class SelectionGrab
{
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkShift = 0x10;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const byte VkC = 0x43;
    private const uint KeyEventFKeyUp = 0x0002;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static IntPtr GetForegroundWindow() => SelectionReader.GetForegroundWindow();

    public static async System.Threading.Tasks.Task WaitForModifiersReleasedAsync(int timeoutMs = 600)
    {
        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            if (!IsPressed(VkControl) && !IsPressed(VkMenu) && !IsPressed(VkShift) && !IsPressed(VkLWin) && !IsPressed(VkRWin))
                return;
            await System.Threading.Tasks.Task.Delay(25);
            elapsed += 25;
        }
    }

    public static void SimulateCopy()
    {
        keybd_event((byte)VkControl, 0, 0, UIntPtr.Zero);
        keybd_event(VkC, 0, 0, UIntPtr.Zero);
        keybd_event(VkC, 0, KeyEventFKeyUp, UIntPtr.Zero);
        keybd_event((byte)VkControl, 0, KeyEventFKeyUp, UIntPtr.Zero);
    }

    private static bool IsPressed(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;
}
