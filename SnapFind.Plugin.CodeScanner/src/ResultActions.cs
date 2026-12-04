using System;
using System.Threading.Tasks;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.CodeScanner;

public sealed class GenerateQrResultAction : IResultAction
{
    private readonly Func<CodeScannerConfig> _getConfig;
    private readonly Func<string, string, string> _localize;
    private readonly Action<string, System.Windows.Window?> _openQrWindow;

    public GenerateQrResultAction(
        Func<CodeScannerConfig> getConfig,
        Func<string, string, string> localize,
        Action<string, System.Windows.Window?> openQrWindow)
    {
        _getConfig = getConfig;
        _localize = localize;
        _openQrWindow = openQrWindow;
    }

    public string Id => "generate-qr";
    public string DisplayName => _localize("生成二维码", "Generate QR");
    public string Tooltip => _localize(
        "将当前识别文本离线生成二维码并悬浮钉屏，方便手机直接扫码",
        "Generate an offline QR code from the current text and pin it on screen");
    public bool IsPrimary => true;
    public bool IsEnabled => _getConfig().ShowGenerateQrAction;

    public Task<bool> ExecuteAsync(ResultActionContext context)
    {
        string text = context?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return Task.FromResult(false);

        _openQrWindow(text, context?.Owner);
        return Task.FromResult(true);
    }
}
