using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SnapFind.Plugin.Translation;

// 语言表、语言判定与语言代码解析：纯逻辑，零 UI 依赖。

/// <summary>一个可选语言：代码 + 中英显示名 + 微软通道使用的语言代码。</summary>
public sealed class LanguageOption
{
    public string Code { get; init; } = "";

    public string ZhName { get; init; } = "";

    public string EnName { get; init; } = "";

    /// <summary>微软 Edge 通道用的代码（如 zh-Hans / en / ja）；本地繁简项为空。</summary>
    public string MicrosoftCode { get; init; } = "";

    /// <summary>本地繁简转换项（s2t / t2s），不联网。</summary>
    public bool IsLocalScript { get; init; }
}

/// <summary>语言表、语言判定与语言代码解析。</summary>
public static class Languages
{
    /// <summary>自动检测的代码。</summary>
    public const string AutoCode = "auto";

    /// <summary>下拉框顺序即此顺序，第一项是「自动检测」。</summary>
    public static IReadOnlyList<LanguageOption> All { get; } = new List<LanguageOption>
    {
        new() { Code = AutoCode,  ZhName = "自动检测",       EnName = "Auto-detect",        MicrosoftCode = "" },
        new() { Code = "zh-CN",  ZhName = "简体中文",       EnName = "Chinese Simplified", MicrosoftCode = "zh-Hans" },
        new() { Code = "zh-TW",  ZhName = "繁体中文",       EnName = "Chinese Traditional", MicrosoftCode = "zh-Hant" },
        new() { Code = "t2s",     ZhName = "繁体转简体",     EnName = "Traditional to Simplified", MicrosoftCode = "", IsLocalScript = true },
        new() { Code = "s2t",     ZhName = "简体转繁体",     EnName = "Simplified to Traditional", MicrosoftCode = "", IsLocalScript = true },
        new() { Code = "en",      ZhName = "英语",           EnName = "English",           MicrosoftCode = "en" },
        new() { Code = "ja",      ZhName = "日语",           EnName = "Japanese",           MicrosoftCode = "ja" },
        new() { Code = "ko",      ZhName = "韩语",           EnName = "Korean",             MicrosoftCode = "ko" },
        new() { Code = "fr",      ZhName = "法语",           EnName = "French",             MicrosoftCode = "fr" },
        new() { Code = "de",      ZhName = "德语",           EnName = "German",             MicrosoftCode = "de" },
        new() { Code = "ru",      ZhName = "俄语",           EnName = "Russian",            MicrosoftCode = "ru" },
        new() { Code = "es",      ZhName = "西班牙语",       EnName = "Spanish",            MicrosoftCode = "es" },
        new() { Code = "it",      ZhName = "意大利语",       EnName = "Italian",            MicrosoftCode = "it" },
        new() { Code = "pt",      ZhName = "葡萄牙语",       EnName = "Portuguese",         MicrosoftCode = "pt" },
        new() { Code = "ar",      ZhName = "阿拉伯语",       EnName = "Arabic",             MicrosoftCode = "ar" },
        new() { Code = "vi",      ZhName = "越南语",         EnName = "Vietnamese",         MicrosoftCode = "vi" },
        new() { Code = "th",      ZhName = "泰语",           EnName = "Thai",               MicrosoftCode = "th" },
    };

    /// <summary>按代码查找；null/未知代码回落到「自动检测」。</summary>
    public static LanguageOption Find(string? code)
    {
        if (!string.IsNullOrEmpty(code))
        {
            foreach (LanguageOption option in All)
            {
                if (string.Equals(option.Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    return option;
                }
            }
        }

        return All[0];
    }

    /// <summary>把请求里的目标语言解析成具体代码：auto → 文本含中文则 en，否则 zh-CN。</summary>
    public static string ResolveTargetCode(string? requestedCode, string text)
    {
        if (string.IsNullOrWhiteSpace(requestedCode) ||
            string.Equals(requestedCode, AutoCode, StringComparison.OrdinalIgnoreCase))
        {
            return IsPredominantlyChinese(text) ? "en" : "zh-CN";
        }

        return requestedCode;
    }

    /// <summary>
    /// 是否以中文为主。
    ///
    /// 只看「汉字 / 拉丁字母」比例是不够的：日语全用汉字写（今日はいい天気ですね）时汉字占比 100%，
    /// 会被当成中文，于是「中→英」规则把日文翻成了英语。所以先把假名、满文、韩文这类
    /// 「一定不是中文」的字符排除：只要出现假名或详文，就不可能是中文。
    /// </summary>
    public static bool IsPredominantlyChinese(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        int han = 0;
        int latin = 0;
        int otherCjk = 0;
        foreach (char c in text)
        {
            if (c >= '\u4e00' && c <= '\u9fff')
            {
                han++;
            }
            else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
            {
                latin++;
            }
            else if ((c >= '\u3040' && c <= '\u30ff')       // 平假名 + 片假名
                  || (c >= '\uac00' && c <= '\ud7af')        // 详文音节
                  || (c >= '\u1100' && c <= '\u11ff'))       // 详文字母
            {
                otherCjk++;
            }
        }

        // 出现假名/详文：按「日文/韩文」处理，不当中文。
        if (otherCjk > 0) return false;

        int denominator = han + latin;
        if (denominator == 0) return false;

        return (double)han / denominator >= 0.5;
    }

    /// <summary>源语言代码：中文 → zh-CN，纯拉丁 → en，其余按自动。</summary>
    public static string OriginCodeFor(string? text)
    {
        if (IsPredominantlyChinese(text)) return "zh-CN";
        if (string.IsNullOrWhiteSpace(text)) return AutoCode;
        int latin = 0;
        int other = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsDigit(c)) continue;
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) latin++;
            else other++;
        }
        return latin >= other ? "en" : AutoCode;
    }

    /// <summary>粗粒度语言判断，只用于「识别为 X」这类提示，不参与翻译逻辑。</summary>
    public static string DetectNameZh(string? text)
    {
        if (HasKana(text)) return "日语";
        if (HasHangul(text)) return "韩语";
        if (IsPredominantlyChinese(text)) return "中文";
        if (string.IsNullOrWhiteSpace(text)) return "未知";
        int latin = 0;
        int other = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsDigit(c)) continue;
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) latin++;
            else other++;
        }
        return latin >= other ? "英语" : "其他语言";
    }

    public static string DetectNameEn(string? text)
    {
        if (HasKana(text)) return "Japanese";
        if (HasHangul(text)) return "Korean";
        if (IsPredominantlyChinese(text)) return "Chinese";
        if (string.IsNullOrWhiteSpace(text)) return "Unknown";
        int latin = 0;
        int other = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsDigit(c)) continue;
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) latin++;
            else other++;
        }
        return latin >= other ? "English" : "Other language";
    }

    private static bool HasKana(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c >= '\u3040' && c <= '\u30ff') return true;
        }
        return false;
    }

    private static bool HasHangul(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if ((c >= '\uac00' && c <= '\ud7af') || (c >= '\u1100' && c <= '\u11ff')) return true;
        }
        return false;
    }

    /// <summary>目标语言的中文名，用于哔哩哔哩 prompt（en → 英语、zh-CN → 中文 …）。</summary>
    public static string PromptTargetName(string? code)
    {
        switch ((code ?? string.Empty).ToLowerInvariant())
        {
            case "en": return "英语";
            case "zh":
            case "zh-CN":
            case "zh-TW": return "中文";
            case "ja": return "日语";
            case "ko": return "韩语";
            case "fr": return "法语";
            case "de": return "德语";
            case "ru": return "俄语";
            case "es": return "西班牙语";
            case "it": return "意大利语";
            case "pt": return "葡萄牙语";
            case "ar": return "阿拉伯语";
            case "vi": return "越南语";
            case "th": return "泰语";
            default: return "中文";
        }
    }

    // ────────────────────── 本地 Win32 繁简转换 ──────────────────────

    private const int LCMAP_SIMPLIFIED_CHINESE = 0x02000000;
    private const int LCMAP_TRADITIONAL_CHINESE = 0x04000000;
    private const int LOCALE_SYSTEM_DEFAULT = 0x0800;

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern int LCMapString(int locale, int mapFlags, string source, int sourceCount,
        StringBuilder? destination, int destinationCount);

    /// <summary>本地繁简转换：简体 → 繁体。空串返回空串；转换失败回退原串。</summary>
    public static string ToTraditional(string text) => Convert(text, LCMAP_TRADITIONAL_CHINESE);

    /// <summary>本地繁简转换：繁体 → 简体。空串返回空串；转换失败回退原串。</summary>
    public static string ToSimplified(string text) => Convert(text, LCMAP_SIMPLIFIED_CHINESE);

    private static string Convert(string? text, int mapFlags)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        int length = LCMapString(LOCALE_SYSTEM_DEFAULT, mapFlags, text, -1, null!, 0);
        if (length <= 0) return text;

        StringBuilder destination = new StringBuilder(length);
        int result = LCMapString(LOCALE_SYSTEM_DEFAULT, mapFlags, text, -1, destination, length);
        return result > 0 ? destination.ToString().TrimEnd('\0') : text;
    }
}
