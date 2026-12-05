using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace SnapFind.Plugin.SnapStudio;

public sealed class UiElementCandidate
{
    public IntPtr ParentWindowHandle { get; init; }
    public Rect BoundsPixels { get; init; }
    public string ControlTypeName { get; init; } = "元素";
    public string Name { get; init; } = string.Empty;
    public double Area => BoundsPixels.Width * BoundsPixels.Height;

    public string FormatBadge()
    {
        int w = (int)Math.Round(BoundsPixels.Width);
        int h = (int)Math.Round(BoundsPixels.Height);
        if (!string.IsNullOrWhiteSpace(Name))
        {
            string shortName = Name.Length > 18 ? Name.Substring(0, 18) + "…" : Name;
            return $"[{ControlTypeName}] {shortName} · {w} × {h}";
        }
        return $"[{ControlTypeName}] · {w} × {h}";
    }
}

public static class UiElementDetector
{
    private const int MaxWindowsToScan = 4;
    private const int MaxElementsTotal = 260;
    private const int MaxTreeDepth = 5;
    private const int TimeBudgetMs = 420;
    private const double MinElementSize = 18.0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, Win32Native.EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    public static Task<List<UiElementCandidate>> PreScanVisibleElementsAsync(
        IReadOnlyList<WindowCandidate> windows,
        int virtualLeft,
        int virtualTop,
        int screenPixelWidth,
        int screenPixelHeight,
        IntPtr excludeHandle,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var results = new List<UiElementCandidate>(128);
            if (windows == null || windows.Count == 0 || ct.IsCancellationRequested)
                return results;

            var sw = Stopwatch.StartNew();
            var screenRect = new Rect(0, 0, screenPixelWidth, screenPixelHeight);
            var seenRects = new HashSet<long>();
            int scannedWindows = 0;

            foreach (var win in windows)
            {
                if (ct.IsCancellationRequested || sw.ElapsedMilliseconds >= TimeBudgetMs || results.Count >= MaxElementsTotal)
                    break;
                if (win.Handle == IntPtr.Zero || win.Handle == excludeHandle)
                    continue;

                var winRel = new Rect(
                    win.Bounds.X - virtualLeft,
                    win.Bounds.Y - virtualTop,
                    win.Bounds.Width,
                    win.Bounds.Height);
                winRel.Intersect(screenRect);
                if (winRel.IsEmpty || winRel.Width < 40 || winRel.Height < 40)
                    continue;

                scannedWindows++;
                if (scannedWindows > MaxWindowsToScan)
                    break;

                // 1) Fast Win32 child window scan (< 2ms)
                ScanWin32ChildWindows(win.Handle, winRel, virtualLeft, virtualTop, results, seenRects, ct);

                // 2) UI Automation bounded BFS scan (WPF / WinUI / Chrome / Edge / Electron / Office)
                ScanUiaSubtree(win.Handle, winRel, virtualLeft, virtualTop, results, seenRects, sw, ct);
            }

            return results;
        }, ct);
    }

    public static UiElementCandidate? FindBestElementAt(
        IReadOnlyList<UiElementCandidate> elements,
        Point pxPos,
        IntPtr parentWindowHandle,
        Rect parentWindowRelRect)
    {
        if (elements == null || elements.Count == 0) return null;

        UiElementCandidate? best = null;
        double minArea = double.MaxValue;
        double parentArea = parentWindowRelRect.Width * parentWindowRelRect.Height;

        for (int i = 0; i < elements.Count; i++)
        {
            var el = elements[i];
            if (parentWindowHandle != IntPtr.Zero && el.ParentWindowHandle != parentWindowHandle)
                continue;
            if (!el.BoundsPixels.Contains(pxPos))
                continue;

            // Skip elements that are effectively identical to the whole parent window
            if (parentArea > 0 && el.Area > parentArea * 0.94)
                continue;

            if (el.Area < minArea)
            {
                minArea = el.Area;
                best = el;
            }
        }

        return best;
    }

    private static void ScanWin32ChildWindows(
        IntPtr parentHwnd,
        Rect parentRel,
        int virtualLeft,
        int virtualTop,
        List<UiElementCandidate> results,
        HashSet<long> seenRects,
        CancellationToken ct)
    {
        var clsBuf = new StringBuilder(64);
        try
        {
            EnumChildWindows(parentHwnd, (childHwnd, _) =>
            {
                if (ct.IsCancellationRequested || results.Count >= MaxElementsTotal)
                    return false;
                if (!Win32Native.IsWindowVisible(childHwnd))
                    return true;
                if (!Win32Native.GetWindowRect(childHwnd, out var rc))
                    return true;

                var rel = new Rect(rc.Left - virtualLeft, rc.Top - virtualTop, rc.Width, rc.Height);
                rel.Intersect(parentRel);
                if (rel.IsEmpty || rel.Width < MinElementSize || rel.Height < MinElementSize)
                    return true;

                long key = QuantizeRectKey(rel);
                if (!seenRects.Add(key))
                    return true;

                clsBuf.Clear();
                GetClassName(childHwnd, clsBuf, clsBuf.Capacity);
                string cls = clsBuf.ToString();
                string label = MapWin32ClassLabel(cls);

                results.Add(new UiElementCandidate
                {
                    ParentWindowHandle = parentHwnd,
                    BoundsPixels = rel,
                    ControlTypeName = label,
                    Name = string.Empty
                });
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    private static void ScanUiaSubtree(
        IntPtr parentHwnd,
        Rect parentRel,
        int virtualLeft,
        int virtualTop,
        List<UiElementCandidate> results,
        HashSet<long> seenRects,
        Stopwatch sw,
        CancellationToken ct)
    {
        try
        {
            var root = AutomationElement.FromHandle(parentHwnd);
            if (root == null) return;

            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<(AutomationElement Element, int Depth)>();
            queue.Enqueue((root, 0));

            while (queue.Count > 0 && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < TimeBudgetMs && results.Count < MaxElementsTotal)
            {
                var (node, depth) = queue.Dequeue();
                if (depth >= MaxTreeDepth) continue;

                AutomationElement? child = null;
                try { child = walker.GetFirstChild(node); }
                catch { continue; }

                int siblingCount = 0;
                while (child != null && siblingCount < 32 && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < TimeBudgetMs && results.Count < MaxElementsTotal)
                {
                    siblingCount++;
                    try
                    {
                        var cur = child.Current;
                        if (!cur.IsOffscreen)
                        {
                            var br = cur.BoundingRectangle;
                            if (!br.IsEmpty && !double.IsInfinity(br.Width) && !double.IsInfinity(br.Height) &&
                                br.Width >= MinElementSize && br.Height >= MinElementSize)
                            {
                                var rel = new Rect(br.X - virtualLeft, br.Y - virtualTop, br.Width, br.Height);
                                rel.Intersect(parentRel);
                                if (!rel.IsEmpty && rel.Width >= MinElementSize && rel.Height >= MinElementSize)
                                {
                                    long key = QuantizeRectKey(rel);
                                    if (seenRects.Add(key))
                                    {
                                        results.Add(new UiElementCandidate
                                        {
                                            ParentWindowHandle = parentHwnd,
                                            BoundsPixels = rel,
                                            ControlTypeName = MapControlTypeName(cur.ControlType),
                                            Name = (cur.Name ?? string.Empty).Trim()
                                        });
                                    }

                                    if (depth + 1 < MaxTreeDepth)
                                    {
                                        queue.Enqueue((child, depth + 1));
                                    }
                                }
                            }
                        }
                    }
                    catch { }

                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            }
        }
        catch { }
    }

    private static long QuantizeRectKey(Rect r)
    {
        long x = ((long)Math.Round(r.X / 2.0)) & 0xFFFF;
        long y = ((long)Math.Round(r.Y / 2.0)) & 0xFFFF;
        long w = ((long)Math.Round(r.Width / 2.0)) & 0xFFFF;
        long h = ((long)Math.Round(r.Height / 2.0)) & 0xFFFF;
        return (x << 48) | (y << 32) | (w << 16) | h;
    }

    private static string MapWin32ClassLabel(string cls)
    {
        if (string.IsNullOrEmpty(cls)) return "控件";
        string lower = cls.ToLowerInvariant();
        if (lower.Contains("button")) return "按钮";
        if (lower.Contains("edit")) return "输入框";
        if (lower.Contains("listview") || lower.Contains("listbox")) return "列表";
        if (lower.Contains("toolbar")) return "工具栏";
        if (lower.Contains("tab")) return "标签页";
        return "子面板";
    }

    private static string MapControlTypeName(ControlType? ct)
    {
        if (ct == null) return "元素";
        if (ct == ControlType.Button) return "按钮";
        if (ct == ControlType.Edit) return "输入框";
        if (ct == ControlType.ListItem) return "列表项";
        if (ct == ControlType.DataItem) return "数据行";
        if (ct == ControlType.TabItem) return "标签页";
        if (ct == ControlType.ToolBar) return "工具栏";
        if (ct == ControlType.MenuItem) return "菜单项";
        if (ct == ControlType.Group || ct == ControlType.Pane) return "区域卡片";
        if (ct == ControlType.Document) return "文档区";
        if (ct == ControlType.Image) return "图片";
        if (ct == ControlType.TreeItem) return "树节点";
        if (ct == ControlType.TitleBar) return "标题栏";
        return "控件";
    }
}
