using System;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.CodeScanner;

/// <summary>
/// 插件运行配置。值全部来自宿主的声明式设置（plugin.json 的 settings[]，由宿主设置弹窗写入），
/// 插件自己不再落一份 json —— 宿主没存过值时用这里的默认值兜底。
/// </summary>
public sealed class CodeScannerConfig
{
    public bool EnablePreProcessor { get; init; } = true;
    public bool EnableDarkInvertAndUpscale { get; init; } = true;
    public bool FormatStructuredPayloads { get; init; } = true;
    public bool ShowGenerateQrAction { get; init; } = true;

    /// <summary>生成二维码时的默认纠错级别（L / M / Q / H）。</summary>
    public string DefaultQrErrorCorrection { get; init; } = "M";

    public static CodeScannerConfig Default { get; } = new();

    /// <summary>
    /// 读取宿主存下来的设置。宿主 <c>GetSetting</c> 只返回“已存值”，
    /// 没存过时返回 null —— 这里补上与 plugin.json 一致的默认值。
    /// </summary>
    public static CodeScannerConfig FromHost(IHostServices? host)
    {
        if (host == null) return Default;

        try
        {
            return new CodeScannerConfig
            {
                EnablePreProcessor = host.GetSetting<bool?>("enablePreProcessor") ?? true,
                EnableDarkInvertAndUpscale = host.GetSetting<bool?>("enhanceDecode") ?? true,
                FormatStructuredPayloads = host.GetSetting<bool?>("smartFormat") ?? true,
                ShowGenerateQrAction = host.GetSetting<bool?>("showQrAction") ?? true
            };
        }
        catch
        {
            return Default;
        }
    }
}
