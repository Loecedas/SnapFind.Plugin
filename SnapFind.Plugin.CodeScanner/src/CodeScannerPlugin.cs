using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;

namespace SnapFind.Plugin.CodeScanner;

/// <summary>
/// 二维码 / 条形码插件：以截图前置识别（IOcrPreProcessor）的身份融进 Ctrl+Alt+S，
/// 与 OCR 引擎选择无关（RapidOCR / PaddleOCR 都会先过它）。
/// 设置走宿主统一弹窗（plugin.json 的 settings[]），插件不再自绘设置窗口。
/// </summary>
public sealed class CodeScannerPlugin : IPlugin, IOcrPreProcessor, IResultActionProvider, IUiContribution, IPluginSettingsAction
{
    public const string ScanClipboardActionId = "scan-clipboard";

    private IHostServices? _host;
    private readonly List<QrPinWindow> _qrWindows = new();
    private bool _disposed;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "SnapFind.Plugin.CodeScanner",
        Name = "二维码与条码",
        NameEn = "CodeScanner",
        Version = "1.0.0",
        Description = "截图时自动识别二维码与条形码，命中即直接输出码内容，未命中则照常走文字 OCR；支持同框多码、深色反色、小码放大与离线生成二维码钉屏。",
        DescriptionEn = "Automatically decodes QR codes and barcodes during capture and outputs their payloads directly, falling back to OCR when none are found. Supports multi-code, dark-mode inversion, small-code upscaling, and offline QR pinning.",
        Author = "SnapFind Community",
        ApiVersion = 4,
        Entry = "bin/SnapFind.Plugin.CodeScanner.dll",
        EntryType = "SnapFind.Plugin.CodeScanner.CodeScannerPlugin",
        HasHotkey = false,
        HotkeysInSettings = false
    };

    /// <summary>每次现读宿主设置：设置弹窗写完后无需重启或重载插件即可生效。</summary>
    private CodeScannerConfig Config => CodeScannerConfig.FromHost(_host);

    private bool IsEnglish =>
        _host?.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;

    private string L(string zh, string en) => IsEnglish ? en : zh;

    public string Id => "codescanner-pre";
    public string DisplayName => L("二维码与条码前置识别", "QR & Barcode Pre-processor");
    public int Priority => 10;
    public bool IsEnabled => Config.EnablePreProcessor;

    private static Dispatcher UiDispatcher =>
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public Task InitializeAsync(IHostServices host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        return Task.CompletedTask;
    }

    public Task ActivateAsync() => Task.CompletedTask;

    public Task DeactivateAsync()
    {
        DispatchAsync(() =>
        {
            foreach (var w in _qrWindows.ToArray()) w.Close();
            _qrWindows.Clear();
        });
        return Task.CompletedTask;
    }

    public Task<OcrPreProcessResult?> TryProcessAsync(OcrEngineRequest request)
    {
        CodeScannerConfig config = Config;

        if (!config.EnablePreProcessor || request == null || request.PngImage.Length == 0)
            return Task.FromResult<OcrPreProcessResult?>(null);

        var codes = BarcodeDecodeEngine.DecodePng(
            request.PngImage,
            config.EnableDarkInvertAndUpscale,
            request.CancellationToken);

        if (codes.Count == 0)
            return Task.FromResult<OcrPreProcessResult?>(null);

        string formatted = PayloadParser.FormatResults(
            codes, config.FormatStructuredPayloads, addSectionHeader: false, isEnglish: IsEnglish);
        return Task.FromResult<OcrPreProcessResult?>(new OcrPreProcessResult
        {
            Handled = true,
            Text = formatted
        });
    }

    public IEnumerable<IResultAction> GetResultActions()
    {
        if (_host == null) yield break;
        yield return new GenerateQrResultAction(() => Config, L, ShowQrPinWindow);
    }

    public FrameworkElement? CreateOcrPanel(System.Windows.Controls.TextBox resultTextBox) => null;
    public FrameworkElement? CreateSettingsSection() => null;

    /// <summary>设置页里的动作按钮（plugin.json 中 type=action 的行）。</summary>
    public void ExecuteSettingsAction(string actionId)
    {
        if (!string.Equals(actionId, ScanClipboardActionId, StringComparison.OrdinalIgnoreCase)) return;

        DispatchAsync(() =>
        {
            (bool ok, string message) = ScanClipboardImage();
            try { _host?.ShowNotification(L("二维码与条码", "CodeScanner"), message); } catch { }
            _ = ok;
        });
    }

    private void ShowQrPinWindow(string content, Window? owner)
    {
        DispatchAsync(() =>
        {
            try
            {
                // 不设置 Owner = ResultWindow：ResultWindow 失去焦点 600ms 后会自动 Close()，
                // 若绑定 Owner 会连带关闭刚刚打开的二维码钉屏窗口或导致模态卡死。
                var pin = new QrPinWindow(content, Config.DefaultQrErrorCorrection, IsEnglish);
                pin.WindowStartupLocation = WindowStartupLocation.CenterScreen;

                pin.Closed += (_, _) => _qrWindows.Remove(pin);
                _qrWindows.Add(pin);
                pin.Show();
                pin.Activate();
            }
            catch (Exception ex)
            {
                _host?.Log($"ShowQrPinWindow failed: {ex.Message}");
                try { _host?.ShowNotification(L("二维码与条码", "CodeScanner"), L("生成二维码失败：", "Failed to generate QR code: ") + ex.Message); } catch { }
            }
        });
    }

    /// <summary>识别剪贴板图片里的码：结果进剪贴板 + 结果窗口，返回给用户的一句反馈。</summary>
    private (bool Ok, string Message) ScanClipboardImage()
    {
        if (!Clipboard.ContainsImage())
            return (false, L("剪贴板里没有图片：先复制一张带二维码的图，再点这里。", "No image found on the clipboard."));

        System.Windows.Media.Imaging.BitmapSource? img;
        try { img = Clipboard.GetImage(); }
        catch { img = null; }

        if (img == null)
            return (false, L("读不出剪贴板里的图片。", "Failed to read the clipboard image."));

        CodeScannerConfig config = Config;
        var codes = BarcodeDecodeEngine.DecodeBitmapSource(img, config.EnableDarkInvertAndUpscale, CancellationToken.None);
        if (codes.Count == 0)
            return (false, L("这张图里没检测到二维码或条形码。", "No QR code or barcode detected in the image."));

        string formatted = PayloadParser.FormatResults(
            codes, config.FormatStructuredPayloads, addSectionHeader: false, isEnglish: IsEnglish);
        try { Clipboard.SetText(formatted); } catch { }

        try { _ = _host?.Commands?.ShowResultAsync(formatted); } catch { }

        return (true, L($"已识别 {codes.Count} 个码，内容已复制到剪贴板。", $"Decoded {codes.Count} code(s) and copied to clipboard."));
    }

    private static void DispatchAsync(Action action)
    {
        var d = UiDispatcher;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
