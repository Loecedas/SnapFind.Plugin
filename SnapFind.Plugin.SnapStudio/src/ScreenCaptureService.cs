using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapFind.Plugin.SnapStudio;

internal static class Win32Native
{
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    public const int SRCCOPY = 0x00CC0020;
    public const int CAPTUREBLT = 0x40000000;

    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(
        IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("gdi32.dll")]
    public static extern int GetDIBits(
        IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
        [Out] byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    public const int RGN_OR = 2;
    public const int RGN_DIFF = 4;

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

    [DllImport("gdi32.dll")]
    public static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("user32.dll")]
    public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetCursorPos(int X, int Y);

    private const uint WM_MOUSEWHEEL = 0x020A;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT Point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static bool PostMouseWheel(int screenX, int screenY, int wheelDelta)
    {
        try
        {
            IntPtr targetHwnd = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (targetHwnd != IntPtr.Zero)
            {
                IntPtr wParam = new IntPtr((wheelDelta & 0xFFFF) << 16);
                IntPtr lParam = new IntPtr(((screenY & 0xFFFF) << 16) | (screenX & 0xFFFF));
                return PostMessage(targetHwnd, WM_MOUSEWHEEL, wParam, lParam);
            }
        }
        catch { }
        return false;
    }

    public static void SendInputMouseWheel(int wheelDelta)
    {
        try
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                mi = new MOUSEINPUT
                {
                    mouseData = wheelDelta,
                    dwFlags = MOUSEEVENTF_WHEEL
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }
        catch { }
    }

    public static bool TryGetCursorPos(out int x, out int y)
    {
        if (GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

    public static void ForceForegroundWindow(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero) return;
        try
        {
            BringWindowToTop(targetHwnd);
            SetForegroundWindow(targetHwnd);
        }
        catch { }
    }

    public static void ApplyWin11FluentFrame(IntPtr hwnd, bool darkMode = false)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = darkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = 2;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int borderNone = unchecked((int)0xFFFFFFFE);
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderNone, sizeof(int));
        }
        catch { }
    }
}

public sealed class ScreenSnapshot
{
    public BitmapSource Bitmap { get; init; } = null!;
    public byte[] Pixels { get; init; } = Array.Empty<byte>();
    public int Stride { get; init; }
    public int VirtualLeft { get; init; }
    public int VirtualTop { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public List<Rect> WindowRects { get; init; } = new();
}

public static class ScreenCaptureService
{
    public static ScreenSnapshot CaptureVirtualScreen()
    {
        int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
        int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
        int vw = Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN);
        int vh = Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN);

        var (bitmap, _, stride) = CaptureRegionBgra32(vx, vy, vw, vh);
        var windowRects = new List<Rect>();

        return new ScreenSnapshot
        {
            Bitmap = bitmap,
            Pixels = Array.Empty<byte>(),
            Stride = stride,
            VirtualLeft = vx,
            VirtualTop = vy,
            PixelWidth = vw,
            PixelHeight = vh,
            WindowRects = windowRects
        };
    }

    public static byte[] CaptureRegionPixels(int x, int y, int width, int height)
    {
        var (_, pixels, _) = CaptureRegionBgra32(x, y, width, height);
        return pixels;
    }

    public static void CaptureRegionPixelsInto(int x, int y, int width, int height, byte[] destination)
    {
        IntPtr screenDc = Win32Native.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("Failed to acquire desktop DC.");

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            memDc = Win32Native.CreateCompatibleDC(screenDc);
            hBitmap = Win32Native.CreateCompatibleBitmap(screenDc, width, height);
            oldObj = Win32Native.SelectObject(memDc, hBitmap);

            Win32Native.BitBlt(
                memDc, 0, 0, width, height,
                screenDc, x, y,
                Win32Native.SRCCOPY | Win32Native.CAPTUREBLT);

            var bmi = new Win32Native.BITMAPINFO
            {
                bmiHeader = new Win32Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            Win32Native.GetDIBits(memDc, hBitmap, 0, (uint)height, destination, ref bmi, 0);
            for (int i = 3; i < destination.Length; i += 4)
                destination[i] = 255;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) Win32Native.SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero) Win32Native.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) Win32Native.DeleteDC(memDc);
            Win32Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    internal static (BitmapSource Bitmap, byte[] Pixels, int Stride) CaptureRegionBgra32(int x, int y, int width, int height)
    {
        IntPtr screenDc = Win32Native.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("Failed to acquire desktop DC.");

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            memDc = Win32Native.CreateCompatibleDC(screenDc);
            hBitmap = Win32Native.CreateCompatibleBitmap(screenDc, width, height);
            oldObj = Win32Native.SelectObject(memDc, hBitmap);

            Win32Native.BitBlt(
                memDc, 0, 0, width, height,
                screenDc, x, y,
                Win32Native.SRCCOPY | Win32Native.CAPTUREBLT);

            var bmi = new Win32Native.BITMAPINFO
            {
                bmiHeader = new Win32Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            int stride = width * 4;
            int totalBytes = stride * height;
            byte[] pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                Win32Native.GetDIBits(memDc, hBitmap, 0, (uint)height, pixels, ref bmi, 0);

                for (int i = 3; i < totalBytes; i += 4)
                    pixels[i] = 255;

                var bmp = BitmapSource.Create(
                    width, height,
                    96.0, 96.0,
                    PixelFormats.Bgra32,
                    null,
                    pixels,
                    stride);
                bmp.Freeze();
                return (bmp, Array.Empty<byte>(), stride);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
            }
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                Win32Native.SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero)
                Win32Native.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                Win32Native.DeleteDC(memDc);
            Win32Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
