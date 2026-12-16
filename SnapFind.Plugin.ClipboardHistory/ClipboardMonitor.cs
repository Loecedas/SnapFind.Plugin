using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapFind.Plugin.ClipboardHistory;

/// <summary>
/// 基于 Win32 AddClipboardFormatListener 的零轮询剪贴板监听器：
/// - 支持原生 PNG / DIB / Alpha=0 空白截图修复
/// - 过滤 Electron/IDE 纯文本携带的空壳 CF_HTML
/// - 支持进程名 + 软件显示名双维度隐私屏蔽与 Windows 敏感标记检测
/// </summary>
public sealed partial class ClipboardMonitor : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;

    private static readonly string[] SensitiveClipboardFormats =
    {
        "ExcludeClipboardContentFromMonitorProcessing",
        "CanIncludeInClipboardHistory",
        "Clipboard Viewer Ignore"
    };

    private readonly Func<ClipboardConfig> _getConfig;
    private readonly Action<ClipboardEntry, byte[]?> _onCaptured;
    private HwndSource? _hwndSource;
    private bool _isListening;
    private bool _isPaused;
    private DateTime _suppressUntilUtc = DateTime.MinValue;

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public ClipboardMonitor(Func<ClipboardConfig> getConfig, Action<ClipboardEntry, byte[]?> onCaptured)
    {
        _getConfig = getConfig;
        _onCaptured = onCaptured;
    }

    public void Start()
    {
        if (_isListening) return;

        var parameters = new HwndSourceParameters("SnapFindClipboardHistoryListener")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3) // HWND_MESSAGE
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        _isListening = AddClipboardFormatListener(_hwndSource.Handle);
    }

    public void Stop()
    {
        if (_hwndSource != null)
        {
            if (_isListening)
            {
                RemoveClipboardFormatListener(_hwndSource.Handle);
                _isListening = false;
            }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    public bool WritePlainText(string text)
    {
        return WriteBack(new ClipboardEntry
        {
            Type = ClipboardItemType.Text,
            PlainText = text ?? ""
        }, null!, plainTextOnly: true);
    }

    public bool WriteBack(ClipboardEntry entry, ClipboardStore store, bool plainTextOnly)
    {
        _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(800);
        try
        {
            if (plainTextOnly)
            {
                string text = entry.Type == ClipboardItemType.Files
                    ? string.Join(Environment.NewLine, entry.FilePaths)
                    : entry.Type == ClipboardItemType.Image
                        ? entry.OcrText
                        : entry.PlainText;
                return SetClipboardWithRetry(() => Clipboard.SetText(text ?? ""));
            }

            switch (entry.Type)
            {
                case ClipboardItemType.RichText:
                {
                    var data = new DataObject();
                    if (!string.IsNullOrEmpty(entry.PlainText))
                        data.SetData(DataFormats.UnicodeText, entry.PlainText);
                    if (!string.IsNullOrEmpty(entry.RtfContent))
                        data.SetData(DataFormats.Rtf, entry.RtfContent);
                    if (!string.IsNullOrEmpty(entry.HtmlContent))
                        data.SetData(DataFormats.Html, entry.HtmlContent);
                    return SetClipboardWithRetry(() => Clipboard.SetDataObject(data, true));
                }
                case ClipboardItemType.Image:
                {
                    if (string.IsNullOrEmpty(entry.ImageFileName) || store == null) return false;
                    string path = store.GetImagePath(entry.ImageFileName);
                    if (!File.Exists(path)) return false;

                    DataObject? data = BuildImageDataObject(path);
                    if (data == null) return false;
                    return SetClipboardWithRetry(() => Clipboard.SetDataObject(data, true));
                }
                case ClipboardItemType.Files:
                {
                    if (entry.IsSingleImageFile())
                    {
                        string originalPath = entry.FilePaths[0];
                        if (File.Exists(originalPath))
                        {
                            var files = new StringCollection { originalPath };
                            DataObject? imgData = BuildImageDataObject(originalPath, files);
                            if (imgData != null)
                            {
                                return SetClipboardWithRetry(() => Clipboard.SetDataObject(imgData, true));
                            }
                            return SetClipboardWithRetry(() => Clipboard.SetFileDropList(files));
                        }

                        // 原文件已移除但有缓存缩略图时，自动回退写回缓存位图 + PNG 流
                        if (!string.IsNullOrEmpty(entry.ImageFileName) && store != null)
                        {
                            string cachedPath = store.GetImagePath(entry.ImageFileName);
                            if (File.Exists(cachedPath))
                            {
                                DataObject? cachedData = BuildImageDataObject(cachedPath);
                                if (cachedData != null)
                                {
                                    return SetClipboardWithRetry(() => Clipboard.SetDataObject(cachedData, true));
                                }
                            }
                        }
                    }

                    var allFiles = new StringCollection();
                    foreach (string p in entry.FilePaths) allFiles.Add(p);
                    return SetClipboardWithRetry(() => Clipboard.SetFileDropList(allFiles));
                }
                default:
                {
                    return SetClipboardWithRetry(() => Clipboard.SetText(entry.PlainText ?? ""));
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool SetClipboardWithRetry(Action setAction)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                setAction();
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(25);
            }
        }
        return false;
    }

    private static DataObject? BuildImageDataObject(string imagePath, StringCollection? fileDropList = null)
    {
        try
        {
            byte[] rawBytes = File.ReadAllBytes(imagePath);
            if (rawBytes.Length == 0) return null;

            var bitmap = new BitmapImage();
            using (var ms = new MemoryStream(rawBytes))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();
            }

            byte[] pngBytes;
            if (imagePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                pngBytes = rawBytes;
            }
            else
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var outMs = new MemoryStream();
                encoder.Save(outMs);
                pngBytes = outMs.ToArray();
            }

            var data = new DataObject();
            if (fileDropList != null && fileDropList.Count > 0)
            {
                data.SetFileDropList(fileDropList);
            }
            data.SetImage(bitmap);
            data.SetData("PNG", new MemoryStream(pngBytes));
            return data;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsProcessIgnored(string? processName, ClipboardConfig config, string? appDisplayName = null) =>
        config.IsSourceIgnored(processName, appDisplayName);

    /// <summary>
    /// 检测 Bgra32 / Pbgra32 字节缓冲区是否全像素 Alpha=0（常见于 GDI BitBlt 截图工具写入的 CF_DIB），
    /// 若是则返回 true 以便调用方转为 Bgr32 压实为不透明图像。
    /// </summary>
    public static bool HasAllZeroAlpha(byte[] bgraPixels)
    {
        if (bgraPixels.Length < 4) return false;
        for (int i = 3; i < bgraPixels.Length; i += 4)
        {
            if (bgraPixels[i] != 0) return false;
        }
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate)
        {
            TryCaptureClipboard();
        }
        return IntPtr.Zero;
    }

    private void TryCaptureClipboard()
    {
        if (_isPaused || DateTime.UtcNow < _suppressUntilUtc) return;

        ClipboardConfig config = _getConfig();
        (string appName, string processName) = GetSourceProcessInfo();
        if (IsProcessIgnored(processName, config, appName)) return;

        try
        {
            IDataObject? data = Clipboard.GetDataObject();
            if (data == null) return;

            if (config.IgnoreWindowsSensitive && HasSensitiveFormat(data))
            {
                return;
            }

            // 1. 文件列表 (CF_HDROP)
            if (data.GetDataPresent(DataFormats.FileDrop))
            {
                if (data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    List<string> list = files.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
                    if (list.Count == 0) return;

                    var entry = new ClipboardEntry
                    {
                        Type = ClipboardItemType.Files,
                        FilePaths = list,
                        PlainText = string.Join(Environment.NewLine, list),
                        ContentHash = ClipboardStore.ComputeHash("FILES:" + string.Join("|", list)),
                        SourceApp = appName,
                        SourceProcess = processName,
                        CreatedUtc = DateTime.UtcNow
                    };
                    byte[]? thumbPng = entry.IsSingleImageFile() ? TryBuildFileThumbnailPng(list[0], 480) : null;
                    _onCaptured(entry, thumbPng);
                    return;
                }
            }

            // 2. 图片（优先提取剪贴板原生 PNG 流，否则读取 BitmapSource 并修复 Alpha=0 空白通道）
            if (TryCaptureImage(data, config, appName, processName, out ClipboardEntry? imgEntry, out byte[]? pngBytes) &&
                imgEntry != null && pngBytes != null)
            {
                _onCaptured(imgEntry, pngBytes);
                return;
            }

            // 3. 富文本（仅保留真正的富文本结构，过滤 Electron/IDE 纯文本携带的空壳 CF_HTML）
            bool hasRtf = data.GetDataPresent(DataFormats.Rtf);
            bool hasHtml = data.GetDataPresent(DataFormats.Html);
            if ((hasRtf || hasHtml) && data.GetDataPresent(DataFormats.UnicodeText))
            {
                string plain = data.GetData(DataFormats.UnicodeText) as string ?? "";
                if (string.IsNullOrWhiteSpace(plain)) return;

                string? rtf = hasRtf ? data.GetData(DataFormats.Rtf) as string : null;
                string? html = hasHtml ? data.GetData(DataFormats.Html) as string : null;

                if (IsMeaningfulRichText(rtf, html))
                {
                    var entry = new ClipboardEntry
                    {
                        Type = ClipboardItemType.RichText,
                        PlainText = plain,
                        RtfContent = rtf,
                        HtmlContent = html,
                        ContentHash = ClipboardStore.ComputeHash("RTF:" + plain + "|" + (rtf?.Length ?? 0) + "|" + (html?.Length ?? 0)),
                        SourceApp = appName,
                        SourceProcess = processName,
                        CreatedUtc = DateTime.UtcNow
                    };
                    _onCaptured(entry, null);
                    return;
                }
            }

            // 4. 纯文本
            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (string.IsNullOrWhiteSpace(text)) return;

                var entry = new ClipboardEntry
                {
                    Type = ClipboardItemType.Text,
                    PlainText = text,
                    ContentHash = ClipboardStore.ComputeHash("TXT:" + text),
                    SourceApp = appName,
                    SourceProcess = processName,
                    CreatedUtc = DateTime.UtcNow
                };
                _onCaptured(entry, null);
            }
        }
        catch
        {
            // 剪贴板短暂被其他进程锁定时静默跳过
        }
    }

    private static bool TryCaptureImage(
        IDataObject data,
        ClipboardConfig config,
        string appName,
        string processName,
        out ClipboardEntry? entry,
        out byte[]? pngBytes)
    {
        entry = null;
        pngBytes = null;
        long maxBytes = Math.Max(1, config.MaxImageMb) * 1024L * 1024L;

        // 优先尝试剪贴板原生 PNG 流（无损且保留真实透明通道）
        if (data.GetDataPresent("PNG", false) && data.GetData("PNG", false) is MemoryStream pngStream && pngStream.Length > 0)
        {
            byte[] rawPng = pngStream.ToArray();
            if (rawPng.Length <= maxBytes)
            {
                try
                {
                    var decoder = new PngBitmapDecoder(new MemoryStream(rawPng), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count > 0)
                    {
                        BitmapFrame frame = decoder.Frames[0];
                        pngBytes = rawPng;
                        entry = CreateImageEntry(frame.PixelWidth, frame.PixelHeight, rawPng, config, appName, processName);
                        return true;
                    }
                }
                catch { }
            }
        }

        if (!Clipboard.ContainsImage()) return false;

        BitmapSource? bmp = Clipboard.GetImage();
        if (bmp == null) return false;

        BitmapSource normalized = NormalizeOpaqueIfZeroAlpha(bmp);
        byte[] encoded = EncodePng(normalized);
        if (encoded.Length == 0 || encoded.Length > maxBytes) return false;

        pngBytes = encoded;
        entry = CreateImageEntry(normalized.PixelWidth, normalized.PixelHeight, encoded, config, appName, processName);
        return true;
    }

    private static ClipboardEntry CreateImageEntry(
        int width,
        int height,
        byte[] pngBytes,
        ClipboardConfig config,
        string appName,
        string processName)
    {
        return new ClipboardEntry
        {
            Type = ClipboardItemType.Image,
            ImageWidth = width,
            ImageHeight = height,
            ImageSizeBytes = pngBytes.Length,
            ContentHash = ClipboardStore.ComputeHash(pngBytes),
            OcrStatus = config.OcrMode == "auto" ? ClipboardOcrStatus.Pending : ClipboardOcrStatus.None,
            SourceApp = appName,
            SourceProcess = processName,
            CreatedUtc = DateTime.UtcNow
        };
    }

    private static BitmapSource NormalizeOpaqueIfZeroAlpha(BitmapSource source)
    {
        if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32)
        {
            return source;
        }

        try
        {
            int stride = source.PixelWidth * 4;
            int totalBytes = stride * source.PixelHeight;
            if (totalBytes <= 0) return source;

            byte[] pixels = new byte[totalBytes];
            source.CopyPixels(pixels, stride, 0);

            if (HasAllZeroAlpha(pixels))
            {
                // GDI BitBlt 写入的 32 位位图 Alpha 全为 0，直接按原 BGR 字节创建 Bgr32 强制设为不透明，
                // 避免 FormatConvertedBitmap 对 Pbgra32 做反预乘导致像素变黑
                var opaque = BitmapSource.Create(
                    source.PixelWidth,
                    source.PixelHeight,
                    source.DpiX > 0 ? source.DpiX : 96,
                    source.DpiY > 0 ? source.DpiY : 96,
                    PixelFormats.Bgr32,
                    null,
                    pixels,
                    stride);
                opaque.Freeze();
                return opaque;
            }
        }
        catch { }

        return source;
    }

    private static byte[]? TryBuildFileThumbnailPng(string filePath, int maxDecodeWidth)
    {
        try
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = maxDecodeWidth;
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsMeaningfulRichText(string? rtf, string? html)
    {
        if (!string.IsNullOrWhiteSpace(rtf)) return true;
        if (string.IsNullOrWhiteSpace(html)) return false;

        // 仅含单层无样式 span/div 的编辑器纯文本外壳视为普通文本
        return RichHtmlTagRegex().IsMatch(html);
    }

    private static bool HasSensitiveFormat(IDataObject data)
    {
        foreach (string fmt in SensitiveClipboardFormats)
        {
            if (!data.GetDataPresent(fmt, false)) continue;

            if (string.Equals(fmt, "CanIncludeInClipboardHistory", StringComparison.OrdinalIgnoreCase))
            {
                if (data.GetData(fmt, false) is MemoryStream ms && ms.Length >= 4)
                {
                    byte[] buf = ms.ToArray();
                    int flag = BitConverter.ToInt32(buf, 0);
                    if (flag == 0) return true;
                }
                continue;
            }

            return true;
        }
        return false;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static (string AppName, string ProcessName) GetSourceProcessInfo()
    {
        try
        {
            IntPtr hwnd = GetClipboardOwner();
            if (hwnd == IntPtr.Zero) hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return ("Windows", "");

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return ("Windows", "");

            using Process proc = Process.GetProcessById((int)pid);
            string exeName = proc.ProcessName + ".exe";
            string displayName = proc.ProcessName switch
            {
                "WINWORD" => "Word",
                "EXCEL" => "Excel",
                "POWERPNT" => "PowerPoint",
                "Code" => "VS Code",
                "chrome" => "Chrome",
                "msedge" => "Edge",
                "WeChat" => "微信",
                "Weixin" => "微信",
                "explorer" => "资源管理器",
                "WindowsTerminal" => "终端",
                _ => GetFriendlyDescription(proc) ?? proc.ProcessName
            };
            return (displayName, exeName);
        }
        catch
        {
            return ("Windows", "");
        }
    }

    private static string? GetFriendlyDescription(Process proc)
    {
        try
        {
            string? desc = proc.MainModule?.FileVersionInfo.FileDescription?.Trim();
            return !string.IsNullOrWhiteSpace(desc) ? desc : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => Stop();

    [GeneratedRegex(@"<(table|img|ul|ol|h[1-6]|strong|b|em|i|a\s|blockquote|pre)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RichHtmlTagRegex();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
