using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapFind.Plugin.SnapStudio;

public sealed class WindowCandidate
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public Int32Rect Bounds { get; init; }
    public BitmapSource? AppIcon { get; set; }
}

public static class WindowService
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int GWL_STYLE = -16;
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;

    private const uint WM_GETICON = 0x007F;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const int ICON_SMALL2 = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int GCLP_HICONSM = -34;
    private const int GCLP_HICON = -14;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow"
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static List<WindowCandidate> EnumerateTopLevelWindows(bool loadIcons = true)
    {
        var list = new List<WindowCandidate>();
        var titleBuf = new StringBuilder(256);
        var classBuf = new StringBuilder(128);

        Win32Native.EnumWindows((hWnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hWnd) || Win32Native.IsIconic(hWnd))
                return true;

            int style = Win32Native.GetWindowLong(hWnd, GWL_STYLE);
            if ((style & WS_CHILD) != 0)
                return true;

            int exStyle = Win32Native.GetWindowLong(hWnd, Win32Native.GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                return true;

            if (Win32Native.DwmGetWindowAttribute(hWnd, Win32Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            classBuf.Clear();
            GetClassName(hWnd, classBuf, classBuf.Capacity);
            if (IgnoredClasses.Contains(classBuf.ToString()))
                return true;

            titleBuf.Clear();
            GetWindowText(hWnd, titleBuf, titleBuf.Capacity);
            string title = titleBuf.ToString().Trim();
            if (string.IsNullOrEmpty(title))
                return true;

            Win32Native.RECT rect;
            int hr = Win32Native.DwmGetWindowAttribute(
                hWnd,
                Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS,
                out rect,
                Marshal.SizeOf<Win32Native.RECT>());

            if (hr != 0 && !Win32Native.GetWindowRect(hWnd, out rect))
                return true;

            if (rect.Width < 32 || rect.Height < 32)
                return true;

            string procName = string.Empty;
            string? exePath = null;
            try
            {
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != 0)
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                    try { exePath = proc.MainModule?.FileName; } catch { }
                }
            }
            catch { }

            BitmapSource? icon = loadIcons ? TryExtractWindowIcon(hWnd, exePath) : null;

            list.Add(new WindowCandidate
            {
                Handle = hWnd,
                Title = title,
                ProcessName = procName,
                Bounds = new Int32Rect(rect.Left, rect.Top, rect.Width, rect.Height),
                AppIcon = icon
            });

            return true;
        }, IntPtr.Zero);

        return list;
    }

    public static BitmapSource? TryExtractWindowIcon(IntPtr hWnd, string? exePath)
    {
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            if (SendMessageTimeout(hWnd, WM_GETICON, (IntPtr)ICON_BIG, IntPtr.Zero, SMTO_ABORTIFHUNG, 30, out IntPtr res) != IntPtr.Zero && res != IntPtr.Zero)
                hIcon = res;
            else if (SendMessageTimeout(hWnd, WM_GETICON, (IntPtr)ICON_SMALL2, IntPtr.Zero, SMTO_ABORTIFHUNG, 30, out res) != IntPtr.Zero && res != IntPtr.Zero)
                hIcon = res;
            else if (SendMessageTimeout(hWnd, WM_GETICON, (IntPtr)ICON_SMALL, IntPtr.Zero, SMTO_ABORTIFHUNG, 30, out res) != IntPtr.Zero && res != IntPtr.Zero)
                hIcon = res;
            else
            {
                hIcon = GetClassLongPtr(hWnd, GCLP_HICON);
                if (hIcon == IntPtr.Zero) hIcon = GetClassLongPtr(hWnd, GCLP_HICONSM);
            }

            if (hIcon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }

            if (!string.IsNullOrEmpty(exePath))
            {
                if (SHGetFileInfo(exePath, 0, out var shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON) != IntPtr.Zero &&
                    shfi.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        var src = Imaging.CreateBitmapSourceFromHIcon(shfi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze();
                        return src;
                    }
                    finally
                    {
                        DestroyIcon(shfi.hIcon);
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public static WindowCandidate? FindWindowAt(IReadOnlyList<WindowCandidate> candidates, int screenX, int screenY, IntPtr excludeHandle)
    {
        foreach (var w in candidates)
        {
            if (w.Handle == excludeHandle) continue;
            var b = w.Bounds;
            if (screenX >= b.X && screenX < b.X + b.Width && screenY >= b.Y && screenY < b.Y + b.Height)
                return w;
        }
        return null;
    }

    public static bool TryCaptureWindow(IntPtr hWnd, out byte[]? pixels, out int pixelWidth, out int pixelHeight)
    {
        pixels = null;
        pixelWidth = 0;
        pixelHeight = 0;

        if (hWnd == IntPtr.Zero || !Win32Native.IsWindowVisible(hWnd) || Win32Native.IsIconic(hWnd))
            return false;

        if (!Win32Native.GetWindowRect(hWnd, out var winRect) || winRect.Width < 16 || winRect.Height < 16)
            return false;

        int w = winRect.Width;
        int h = winRect.Height;

        IntPtr screenDc = Win32Native.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            memDc = Win32Native.CreateCompatibleDC(screenDc);
            hBitmap = Win32Native.CreateCompatibleBitmap(screenDc, w, h);
            oldObj = Win32Native.SelectObject(memDc, hBitmap);

            if (!PrintWindow(hWnd, memDc, PW_RENDERFULLCONTENT) && !PrintWindow(hWnd, memDc, 0))
                return false;

            var bmi = new Win32Native.BITMAPINFO
            {
                bmiHeader = new Win32Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            int stride = w * 4;
            byte[] fullPixels = new byte[stride * h];
            Win32Native.GetDIBits(memDc, hBitmap, 0, (uint)h, fullPixels, ref bmi, 0);

            // 检测是否为传统 GDI 窗口（整图 Alpha 全为 0）：
            // 若本身带有透明/半透明 Alpha 通道（如 WPF 圆角分层窗口），保留真实 Alpha 以避免圆角外侧变黑。
            bool hasAlpha = false;
            for (int i = 3; i < fullPixels.Length; i += 4)
            {
                if (fullPixels[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }
            if (!hasAlpha)
            {
                for (int i = 3; i < fullPixels.Length; i += 4)
                    fullPixels[i] = 255;
            }

            if (Win32Native.DwmGetWindowAttribute(
                    hWnd,
                    Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS,
                    out Win32Native.RECT extRect,
                    Marshal.SizeOf<Win32Native.RECT>()) == 0)
            {
                int cx = Math.Clamp(extRect.Left - winRect.Left, 0, w - 1);
                int cy = Math.Clamp(extRect.Top - winRect.Top, 0, h - 1);
                int cw = Math.Clamp(extRect.Width, 1, w - cx);
                int ch = Math.Clamp(extRect.Height, 1, h - cy);

                if (cx > 0 || cy > 0 || cw < w || ch < h)
                {
                    byte[] cropped = new byte[cw * ch * 4];
                    int dstStride = cw * 4;
                    for (int row = 0; row < ch; row++)
                    {
                        Buffer.BlockCopy(fullPixels, (cy + row) * stride + cx * 4, cropped, row * dstStride, dstStride);
                    }
                    pixels = cropped;
                    pixelWidth = cw;
                    pixelHeight = ch;
                    return true;
                }
            }

            pixels = fullPixels;
            pixelWidth = w;
            pixelHeight = h;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) Win32Native.SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero) Win32Native.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) Win32Native.DeleteDC(memDc);
            Win32Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
