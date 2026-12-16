using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SnapFind.Plugin.Translation;

// Provider 层契约骨架：类型与签名已冻结，窗口与 Plugin.cs 只依赖这里的公开成员。
// 本文件纯逻辑 + HttpClient，零 UI（WPF）依赖。

/// <summary>一条翻译结果的来源。</summary>
public enum TranslationProviderKind
{
    /// <summary>用户自定义的 OpenAI 兼容 AI 模型通道（DeepSeek / Kimi / OpenAI / Gemini 等）。</summary>
    CustomAi,

    /// <summary>哔哩哔哩 Index-Translate（OpenAI 兼容 chat/completions）。</summary>
    Bilibili,

    /// <summary>微软 Edge 在线翻译。</summary>
    MicrosoftEdge,

    /// <summary>本地 Win32 繁简转换（不联网）。</summary>
    LocalScript
}

/// <summary>哔哩哔哩端支持的模型 id（只有这三个可用，别自造）。</summary>
public static class TranslationModels
{
    public const string Small = "Index-Translate-2B";
    public const string Medium = "Index-Translate-9B";
    public const string Large = "Index-Translate-35B-A3B";
    public const string Default = Large;

    public static IReadOnlyList<string> All { get; } = new[] { Small, Medium, Large };
}

/// <summary>一次翻译请求：文本 + 语言 + 启用哪些通道。</summary>
public sealed class TranslationRequest
{
    public string Text { get; set; } = "";

    public string SourceLanguage { get; set; } = Languages.AutoCode;

    public string TargetLanguage { get; set; } = Languages.AutoCode;

    public bool UseBilibili { get; set; } = true;

    public bool UseMicrosoftEdge { get; set; }

    public string BilibiliModel { get; set; } = TranslationModels.Default;

    public bool UseCustomAi { get; set; }

    public string CustomAiProviderId { get; set; } = AiProviders.DefaultProviderId;

    public string CustomAiDisplayName { get; set; } = "DeepSeek";

    public string CustomAiBaseUrl { get; set; } = "";

    public string CustomAiApiKey { get; set; } = "";

    public string CustomAiModel { get; set; } = "";

    public string CustomAiSystemPrompt { get; set; } = "";

    /// <summary>v1.3 多引擎有序目标列表；非空时按该列表并发执行并保序返回（支持同/不同服务商的多 AI 模型并行）。</summary>
    public List<TranslationTargetSpec> Targets { get; set; } = new();
}

/// <summary>单个执行目标：描述一次并发翻译中的具体引擎（内置通道或某个 AI 服务商下的指定模型）。</summary>
public sealed class TranslationTargetSpec
{
    public string EngineId { get; init; } = "";
    public TranslationProviderKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string ModelName { get; init; } = "";
    public string AccentHex { get; init; } = "#0067C0";
    public string ProviderPresetId { get; init; } = AiProviders.DefaultProviderId;
    public string BaseUrl { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string SystemPrompt { get; init; } = "";
}

/// <summary>单个通道的翻译结果。失败也要返回一条，窗口按通道分区展示。</summary>
public sealed class ProviderTranslation
{
    public string EngineId { get; init; } = "";

    public TranslationProviderKind Kind { get; init; }

    public string DisplayName { get; init; } = "";

    public string ModelName { get; init; } = "";

    public string AccentHex { get; init; } = "#0067C0";

    public string ProviderPresetId { get; init; } = "";

    public bool Success { get; init; }

    public string Text { get; init; } = "";

    /// <summary>失败原因：技术性、语言中立（如 "HTTP 500" / "timeout after 10 s"），不要在窗口里再翻译。</summary>
    public string Error { get; init; } = "";

    public int ElapsedMs { get; init; }
}

/// <summary>翻译调度：按开关并发跑已启用的通道，各自失败互不影响。</summary>
public static class TranslationService
{
    private const string BilibiliEndpoint = "https://index-translate.bilibili.com/v1/chat/completions";
    private const string EdgeEndpoint = "https://edge.microsoft.com/translate/translatetext";
    private const int CustomAiTimeoutSeconds = 30;
    private const int BilibiliTimeoutSeconds = 20;
    private const int EdgeTimeoutSeconds = 10;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private static readonly Regex ThinkBlockRegex =
        new(@"<think>[\s\S]*?</think>", RegexOptions.Compiled);

    private static readonly object EdgeClientLock = new();
    private static HttpClient? _edgeClient;
    private static HttpClient? _bilibiliClient;
    private static HttpClient? _customAiClient;

    /// <summary>按 request 的开关跑翻译；返回的列表顺序为 Bilibili → MicrosoftEdge → LocalScript。</summary>
    public static async Task<IReadOnlyList<ProviderTranslation>> RunAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default,
        Action<ProviderTranslation>? onResult = null)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));

        // 发出去之前先把换行统一成 \n：
        // 单独 \r 会被服务端当空白，多段/列表内容就会被挤成一大段。
        request.Text = NormalizeBreaks(request.Text);

        string targetCode = request.TargetLanguage ?? Languages.AutoCode;
        bool isLocalScript = string.Equals(targetCode, "s2t", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(targetCode, "t2s", StringComparison.OrdinalIgnoreCase);

        if (!isLocalScript && request.Targets is { Count: > 0 })
        {
            List<Task<ProviderTranslation>> targetTasks = new();
            foreach (TranslationTargetSpec spec in request.Targets)
            {
                targetTasks.Add(RunTargetAsync(request, spec, cancellationToken));
            }

            Dictionary<string, ProviderTranslation> byEngine = new(StringComparer.OrdinalIgnoreCase);
            while (targetTasks.Count > 0)
            {
                Task<ProviderTranslation> done = await Task.WhenAny(targetTasks);
                targetTasks.Remove(done);
                ProviderTranslation result = AlignParagraphs(request.Text, await done);
                if (!string.IsNullOrEmpty(result.EngineId)) byEngine[result.EngineId] = result;
                try { onResult?.Invoke(result); } catch { }
                cancellationToken.ThrowIfCancellationRequested();
            }

            List<ProviderTranslation> orderedTargets = new();
            foreach (TranslationTargetSpec spec in request.Targets)
            {
                if (byEngine.TryGetValue(spec.EngineId, out ProviderTranslation? res))
                    orderedTargets.Add(res);
            }
            return orderedTargets;
        }

        List<Task<ProviderTranslation>> tasks = new();
        foreach (TranslationProviderKind kind in PlannedProviders(request))
        {
            switch (kind)
            {
                case TranslationProviderKind.CustomAi:
                    tasks.Add(RunCustomAiAsync(request, cancellationToken));
                    break;
                case TranslationProviderKind.Bilibili:
                    tasks.Add(RunBilibiliAsync(request, cancellationToken));
                    break;
                case TranslationProviderKind.MicrosoftEdge:
                    tasks.Add(RunEdgeAsync(request, cancellationToken));
                    break;
                case TranslationProviderKind.LocalScript:
                    tasks.Add(RunLocalScriptAsync(request, cancellationToken));
                    break;
            }
        }

        List<ProviderTranslation> finished = new();
        while (tasks.Count > 0)
        {
            Task<ProviderTranslation> done = await Task.WhenAny(tasks);
            tasks.Remove(done);
            ProviderTranslation result = AlignParagraphs(request.Text, await done);
            finished.Add(result);
            try { onResult?.Invoke(result); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
        }

        ProviderTranslation[] results = finished.ToArray();
        Dictionary<TranslationProviderKind, ProviderTranslation> byKind = new();
        foreach (ProviderTranslation result in results) byKind[result.Kind] = result;

        List<ProviderTranslation> ordered = new();
        foreach (TranslationProviderKind kind in new[]
                 {
                     TranslationProviderKind.CustomAi,
                     TranslationProviderKind.Bilibili,
                     TranslationProviderKind.MicrosoftEdge,
                     TranslationProviderKind.LocalScript
                 })
        {
            if (byKind.TryGetValue(kind, out ProviderTranslation? result)) ordered.Add(result);
        }

        return ordered;
    }

    /// <summary>纯函数：这次请求会用到哪些通道（供窗口分区与自测使用）。</summary>
    public static IReadOnlyList<TranslationProviderKind> PlannedProviders(TranslationRequest request)
    {
        string target = request?.TargetLanguage ?? Languages.AutoCode;
        if (string.Equals(target, "s2t", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(target, "t2s", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { TranslationProviderKind.LocalScript };
        }

        List<TranslationProviderKind> planned = new();
        if (request?.UseCustomAi == true) planned.Add(TranslationProviderKind.CustomAi);
        if (request?.UseBilibili == true) planned.Add(TranslationProviderKind.Bilibili);
        if (request?.UseMicrosoftEdge == true) planned.Add(TranslationProviderKind.MicrosoftEdge);
        return planned;
    }

    /// <summary>
    /// 把各种“换行类”字符统一成 <c>\n</c>，并把 3 个以上连续换行压成 1 个空行。
    /// UIA / 剪贴板 / OCR 三路来源的换行风格不一致（\r\n / \r / \u2028），必须先归一，
    /// 否则服务端把 \r 当空白，多段译文就挤成一段。
    /// </summary>
    public static string NormalizeBreaks(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            builder.Append(c is '\r' or '\u2028' or '\u2029' or '\v' or '\f' ? '\n' : c);
        }

        string value = Regex.Replace(builder.ToString(), "\n{3,}", "\n\n").Trim();

        // 补救：UIA 读浏览器里的多行 bullet 时，经常**只剩 • 没有了换行**。
        // 这种整段只有一行、又出现两个以上 bullet 的情况，在每个 bullet 前断行，
        // 否则模型会把它们当一句话揉成一段。
        if (!value.Contains('\n'))
        {
            int bullets = Regex.Matches(value, "[•·▪◦‣]").Count;
            if (bullets >= 2)
            {
                value = Regex.Replace(value, @"\s*([•·▪◦‣])\s*", "\n$1 ").Trim();
            }
        }

        return value;
    }

    /// <summary>
    /// 译文空行对齐原文：原文没有空行时，把模型自己加的「\n\n」压回一个换行。
    ///
    /// 哔哩哔哩通道是 chat/completions，回译文时爱在每条 bullet 之间空一行；
    /// 结果窗口里行高 20px，一行空行就是 20px——同样一块高度原本能放 6 条，
    /// 被空行挤到只剩 2 条，看起来就像“内容显示不全”。原文有空行时原样不动。
    /// </summary>
    public static ProviderTranslation AlignParagraphs(string? source, ProviderTranslation result)
    {
        if (result == null || !result.Success || string.IsNullOrEmpty(result.Text)) return result!;
        if (!string.IsNullOrEmpty(source) && Regex.IsMatch(source, "\n[ \t]*\n")) return result;

        string tightened = Regex.Replace(result.Text, "\n[ \t]*(?:\n[ \t]*)+", "\n").Trim();
        if (string.Equals(tightened, result.Text, StringComparison.Ordinal)) return result;

        return new ProviderTranslation
        {
            EngineId = result.EngineId,
            Kind = result.Kind,
            DisplayName = result.DisplayName,
            ModelName = result.ModelName,
            AccentHex = result.AccentHex,
            ProviderPresetId = result.ProviderPresetId,
            Success = result.Success,
            Text = tightened,
            Error = result.Error,
            ElapsedMs = result.ElapsedMs
        };
    }

    /// <summary>非空行数（用于判断译文是否把结构弄丢了）。</summary>
    public static int CountLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return text.Split('\n').Count(line => line.Trim().Length > 0);
    }

    /// <summary>
    /// 译文的换行数比原文少很多 → 说明引擎把多段/列表揉成了一段。
    /// 这时改成“逐行翻译”再把换行拼回去，结构一定能保住。
    /// </summary>
    public static bool LostLayout(string? source, string? translated)
    {
        int sourceLines = CountLines(source);
        int resultLines = CountLines(translated);
        if (sourceLines < 3) return false;
        return resultLines <= Math.Max(1, sourceLines / 3);
    }

    /// <summary>列表标记（• / - / * / 1. / 1)）——逐行翻译时要把标记保留下来。</summary>
    private static readonly Regex ListMarkerRegex =
        new(@"^\s*(?<marker>[-*•·–—]\s+|\d+[.)、]\s+)(?<body>.*)$", RegexOptions.Compiled);

    /// <summary>逐行（非空行）翻译，空行与列表标记原样保留，最后用 \n 拼回去。</summary>
    private static async Task<string> TranslateLineByLineAsync(
        string source,
        Func<string, CancellationToken, Task<string?>> translateOne,
        CancellationToken ct)
    {
        string[] lines = source.Split('\n');
        string?[] results = new string?[lines.Length];

        using var gate = new SemaphoreSlim(3);
        var tasks = new List<Task>();
        for (int i = 0; i < lines.Length; i++)
        {
            int index = i;
            string line = lines[i].TrimEnd();
            if (line.Trim().Length == 0) { results[index] = string.Empty; continue; }

            // 把列表标记拆出来，只翻正文，再把标记拼回去（否则模型会把 • 和 · 一起吐掉）
            Match marker = ListMarkerRegex.Match(line);
            string prefix = marker.Success ? marker.Groups["marker"].Value : "";
            string body = marker.Success ? marker.Groups["body"].Value : line.Trim();
            if (body.Length == 0) { results[index] = line; continue; }

            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    string? translated = await translateOne(body, ct).ConfigureAwait(false);
                    results[index] = prefix + (translated ?? body);
                }
                finally
                {
                    gate.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return string.Join("\n", results.Select(r => r ?? string.Empty)).Trim();
    }
    /// <summary>
    /// 纯函数：按官方 <c>call_api.py</c> 的 <c>build_prompt</c> 构造 prompt，
    /// 额外要求「保留段落与换行」——实测不写这一句，模型会把多段/列表揉成一段。
    /// </summary>
    public static string BuildPrompt(string text, string targetCode)
    {
        string resolved = Languages.ResolveTargetCode(targetCode, text ?? string.Empty);
        string targetName = Languages.PromptTargetName(resolved);
        return $"请将以下文本翻译为{targetName}，直接输出译文，不要解释，并保留原文的段落、换行与列表结构。\n\n{(text ?? string.Empty).Trim()}";
    }

    /// <summary>纯函数：剥离模型输出里的 &lt;think&gt;…&lt;/think&gt; 残留与首尾空白。</summary>
    public static string StripThink(string content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;

        string result = ThinkBlockRegex.Replace(content, string.Empty);

        // 孤立开头的 </think>（前面没有对应的 <think> 块）。
        string trimmedStart = result.TrimStart();
        if (trimmedStart.StartsWith("</think>", StringComparison.Ordinal))
        {
            int offset = result.Length - trimmedStart.Length;
            result = result.Substring(offset + "</think>".Length);
        }

        return result.Trim();
    }

    // ─────────────────────────── 自定义 OpenAI 兼容 AI 通道 ───────────────────────────

    private static HttpClient GetCustomAiClient()
    {
        if (_customAiClient != null) return _customAiClient;
        lock (EdgeClientLock)
        {
            _customAiClient ??= new HttpClient { Timeout = TimeSpan.FromSeconds(CustomAiTimeoutSeconds) };
            return _customAiClient;
        }
    }

    private static async Task<ProviderTranslation> RunTargetAsync(
        TranslationRequest parent,
        TranslationTargetSpec spec,
        CancellationToken ct)
    {
        ProviderTranslation raw = spec.Kind switch
        {
            TranslationProviderKind.CustomAi => await RunCustomAiAsync(new TranslationRequest
            {
                Text = parent.Text,
                SourceLanguage = parent.SourceLanguage,
                TargetLanguage = parent.TargetLanguage,
                UseCustomAi = true,
                CustomAiProviderId = spec.ProviderPresetId,
                CustomAiDisplayName = spec.DisplayName,
                CustomAiBaseUrl = spec.BaseUrl,
                CustomAiApiKey = spec.ApiKey,
                CustomAiModel = spec.ModelName,
                CustomAiSystemPrompt = spec.SystemPrompt
            }, ct).ConfigureAwait(false),
            TranslationProviderKind.Bilibili => await RunBilibiliAsync(new TranslationRequest
            {
                Text = parent.Text,
                SourceLanguage = parent.SourceLanguage,
                TargetLanguage = parent.TargetLanguage,
                UseBilibili = true,
                BilibiliModel = string.IsNullOrWhiteSpace(spec.ModelName) ? parent.BilibiliModel : spec.ModelName
            }, ct).ConfigureAwait(false),
            TranslationProviderKind.MicrosoftEdge => await RunEdgeAsync(parent, ct).ConfigureAwait(false),
            _ => await RunLocalScriptAsync(parent, ct).ConfigureAwait(false)
        };

        return new ProviderTranslation
        {
            EngineId = spec.EngineId,
            Kind = raw.Kind,
            DisplayName = spec.DisplayName,
            ModelName = spec.ModelName,
            AccentHex = spec.AccentHex,
            ProviderPresetId = spec.ProviderPresetId,
            Success = raw.Success,
            Text = raw.Text,
            Error = raw.Error,
            ElapsedMs = raw.ElapsedMs
        };
    }

    private static async Task<ProviderTranslation> RunCustomAiAsync(TranslationRequest request, CancellationToken ct)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            AiProviderPreset preset = AiProviders.Find(request.CustomAiProviderId);
            string baseUrl = string.IsNullOrWhiteSpace(request.CustomAiBaseUrl)
                ? preset.DefaultBaseUrl
                : request.CustomAiBaseUrl.Trim();
            string endpoint = AiProviders.ResolveChatCompletionsUrl(baseUrl);
            if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out _))
            {
                stopwatch.Stop();
                return Fail(TranslationProviderKind.CustomAi, stopwatch, "API URL not configured");
            }

            string model = string.IsNullOrWhiteSpace(request.CustomAiModel)
                ? preset.DefaultModel
                : request.CustomAiModel.Trim();
            if (string.IsNullOrWhiteSpace(model))
            {
                stopwatch.Stop();
                return Fail(TranslationProviderKind.CustomAi, stopwatch, "Model ID not configured");
            }

            (string? text, string? err) = await TranslateCustomAiUnitAsync(
                endpoint,
                request.CustomAiApiKey,
                model,
                request.CustomAiSystemPrompt,
                request.Text,
                request.TargetLanguage,
                ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(err))
            {
                stopwatch.Stop();
                return Fail(TranslationProviderKind.CustomAi, stopwatch, err);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                stopwatch.Stop();
                return Fail(TranslationProviderKind.CustomAi, stopwatch, "empty response");
            }

            if (LostLayout(request.Text, text))
            {
                text = await TranslateLineByLineAsync(request.Text,
                    async (line, token) =>
                    {
                        (string? part, _) = await TranslateCustomAiUnitAsync(
                            endpoint, request.CustomAiApiKey, model, request.CustomAiSystemPrompt,
                            line, request.TargetLanguage, token).ConfigureAwait(false);
                        return part;
                    },
                    ct).ConfigureAwait(false);
            }

            stopwatch.Stop();
            return new ProviderTranslation
            {
                Kind = TranslationProviderKind.CustomAi,
                Success = true,
                Text = text ?? string.Empty,
                ElapsedMs = ElapsedMs(stopwatch)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return Fail(TranslationProviderKind.CustomAi, stopwatch, MapNetworkError(ex, CustomAiTimeoutSeconds));
        }
    }

    private static async Task<(string? Text, string? Error)> TranslateCustomAiUnitAsync(
        string endpoint,
        string? apiKey,
        string model,
        string? customSystemPrompt,
        string text,
        string targetCode,
        CancellationToken ct)
    {
        string resolved = Languages.ResolveTargetCode(targetCode, text ?? string.Empty);
        string targetName = Languages.PromptTargetName(resolved);

        string systemPrompt = !string.IsNullOrWhiteSpace(customSystemPrompt)
            ? customSystemPrompt.Trim() + $"\nTarget language: {targetName}. Output only the translation."
            : $"You are a professional translator. Translate the user text into {targetName}. Output ONLY the translated text without explanations or markdown wrappers, and strictly preserve paragraphs, line breaks, and list formatting.";

        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = (text ?? string.Empty).Trim() }
            },
            temperature = 0.2
        };

        string jsonBody = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        using HttpResponseMessage response = await GetCustomAiClient().SendAsync(req, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string codeMsg = $"HTTP {(int)response.StatusCode}";
            try
            {
                using JsonDocument errDoc = JsonDocument.Parse(body);
                if (errDoc.RootElement.TryGetProperty("error", out JsonElement errObj) &&
                    errObj.ValueKind == JsonValueKind.Object &&
                    errObj.TryGetProperty("message", out JsonElement msgEl) &&
                    msgEl.ValueKind == JsonValueKind.String)
                {
                    string detail = (msgEl.GetString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(detail))
                        codeMsg = detail.Length > 80 ? $"{codeMsg}: {detail[..80]}…" : $"{codeMsg}: {detail}";
                }
            }
            catch { }
            return (null, codeMsg);
        }

        string? extracted = ExtractBilibiliContent(body);
        return (StripThink(extracted ?? string.Empty), null);
    }

    // ─────────────────────────── 哔哩哔哩通道 ───────────────────────────

    private static async Task<ProviderTranslation> RunBilibiliAsync(TranslationRequest request, CancellationToken ct)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            string model = TranslationModels.All.Contains(request.BilibiliModel)
                ? request.BilibiliModel
                : TranslationModels.Default;

            string? text = await TranslateBilibiliUnitAsync(request.Text, model, request.TargetLanguage, ct)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(text))
            {
                stopwatch.Stop();
                return Fail(TranslationProviderKind.Bilibili, stopwatch, "empty response");
            }

            // 模型把多段/列表揉成一段时，改成逐行翻一遍（结构一定能保住）。
            if (LostLayout(request.Text, text))
            {
                text = await TranslateLineByLineAsync(request.Text,
                    (line, token) => TranslateBilibiliUnitAsync(line, model, request.TargetLanguage, token),
                    ct).ConfigureAwait(false);
            }

            stopwatch.Stop();
            return new ProviderTranslation
            {
                Kind = TranslationProviderKind.Bilibili,
                Success = true,
                Text = text ?? string.Empty,
                ElapsedMs = ElapsedMs(stopwatch)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return Fail(TranslationProviderKind.Bilibili, stopwatch, MapNetworkError(ex, BilibiliTimeoutSeconds));
        }
    }

    /// <summary>哔哩哔哩单段翻译：一次 chat/completions，返回剥掉 think 的正文（失败返回 null）。</summary>
    private static async Task<string?> TranslateBilibiliUnitAsync(string text, string model, string targetCode,
        CancellationToken ct)
    {
        string prompt = BuildPrompt(text, targetCode);
        var payload = new
        {
            model,
            messages = new[] { new { role = "user", content = prompt } },
            temperature = 0,
            max_tokens = 1024,
            chat_template_kwargs = new { enable_thinking = false }
        };
        string jsonBody = JsonSerializer.Serialize(payload);

        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        using var response = await GetBilibiliClient().PostAsync(BilibiliEndpoint, content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return StripThink(ExtractBilibiliContent(body) ?? string.Empty);
    }

    private static string? ExtractBilibiliContent(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;

        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("choices", out JsonElement choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out JsonElement message) &&
            message.TryGetProperty("content", out JsonElement content) &&
            content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        return null;
    }

    // ─────────────────────────── 微软 Edge 通道 ───────────────────────────

    private static async Task<ProviderTranslation> RunEdgeAsync(TranslationRequest request, CancellationToken ct)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        string fromCode = Languages.Find(request.SourceLanguage).MicrosoftCode;
        string resolvedTarget = Languages.ResolveTargetCode(request.TargetLanguage, request.Text);
        string toCode = Languages.Find(resolvedTarget).MicrosoftCode;

        string? output = null;
        string? error = null;

        try
        {
            (output, error) = await TranslateEdgeUnitAsync(request.Text, fromCode, toCode, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(output) && LostLayout(request.Text, output))
            {
                // Edge 吞换行时（少见的输入形态）改成逐行翻
                output = await TranslateLineByLineAsync(request.Text,
                    async (line, token) =>
                    {
                        (string? part, _) = await TranslateEdgeUnitAsync(line, fromCode, toCode, token).ConfigureAwait(false);
                        return part;
                    },
                    ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = MapNetworkError(ex, EdgeTimeoutSeconds);
        }

        stopwatch.Stop();
        if (!string.IsNullOrWhiteSpace(output))
        {
            return new ProviderTranslation
            {
                Kind = TranslationProviderKind.MicrosoftEdge,
                Success = true,
                Text = output,
                ElapsedMs = ElapsedMs(stopwatch)
            };
        }

        return Fail(TranslationProviderKind.MicrosoftEdge, stopwatch, error ?? "unknown error");
    }

    /// <summary>Edge 单段翻译；首次失败会重建 HttpClient（刷新系统代理）后重试一次。</summary>
    private static async Task<(string? Text, string? Error)> TranslateEdgeUnitAsync(string text, string fromCode,
        string toCode, CancellationToken ct)
    {
        string url = $"{EdgeEndpoint}?from={Uri.EscapeDataString(fromCode)}&to={Uri.EscapeDataString(toCode)}&isEnterpriseClient=false";
        string jsonBody = JsonSerializer.Serialize(new[] { text ?? string.Empty });

        string? error = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var response = await GetEdgeClient().PostAsync(url, content, ct).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    error = $"HTTP {(int)response.StatusCode}";
                }
                else
                {
                    string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    string? output = ExtractEdgeTranslation(body);
                    if (!string.IsNullOrWhiteSpace(output)) return (output, null);
                    error = "empty response";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = MapNetworkError(ex, EdgeTimeoutSeconds);
            }

            if (attempt == 0) RecreateEdgeClient();
        }

        return (null, error ?? "unknown error");
    }

    private static string? ExtractEdgeTranslation(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;

        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array &&
            root.GetArrayLength() > 0 &&
            root[0].TryGetProperty("translations", out JsonElement translations) &&
            translations.ValueKind == JsonValueKind.Array &&
            translations.GetArrayLength() > 0 &&
            translations[0].TryGetProperty("text", out JsonElement text) &&
            text.ValueKind == JsonValueKind.String)
        {
            return text.GetString();
        }

        return null;
    }

    // ─────────────────────────── 本地繁简通道 ───────────────────────────

    private static Task<ProviderTranslation> RunLocalScriptAsync(TranslationRequest request, CancellationToken ct)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            string text = string.Equals(request.TargetLanguage, "s2t", StringComparison.OrdinalIgnoreCase)
                ? Languages.ToTraditional(request.Text)
                : Languages.ToSimplified(request.Text);

            stopwatch.Stop();
            ProviderTranslation result = new()
            {
                Kind = TranslationProviderKind.LocalScript,
                Success = true,
                Text = text,
                ElapsedMs = ElapsedMs(stopwatch)
            };
            return Task.FromResult(result);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return Task.FromResult(Fail(TranslationProviderKind.LocalScript, stopwatch, $"conversion error: {ex.Message}"));
        }
    }

    // ─────────────────────────── HttpClient 管理 ───────────────────────────

    private static HttpClient GetBilibiliClient() =>
        _bilibiliClient ??= CreateClient(TimeSpan.FromSeconds(BilibiliTimeoutSeconds));

    private static HttpClient GetEdgeClient()
    {
        lock (EdgeClientLock)
        {
            return _edgeClient ??= CreateClient(TimeSpan.FromSeconds(EdgeTimeoutSeconds));
        }
    }

    private static void RecreateEdgeClient()
    {
        lock (EdgeClientLock)
        {
            try { _edgeClient?.Dispose(); } catch { }
            _edgeClient = CreateClient(TimeSpan.FromSeconds(EdgeTimeoutSeconds));
        }
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new DynamicSystemWebProxy(),
            UseProxy = true,
            // 连接复用 3 分钟：2 秒就回收会让“隔几秒再翻一次”每次都重做 TCP+TLS（实测多付 300–800ms）。
            // 代理变了靠下面的重建客户端路径兑现，不靠高频回收。
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        return client;
    }

    // ─────────────────────────── 公共辅助 ───────────────────────────

    private static int ElapsedMs(Stopwatch stopwatch) => (int)stopwatch.ElapsedMilliseconds;

    /// <summary>
    /// 预热连接：窗口打开时先握一次手（TLS + 代理 CONNECT），用户真正翻译时不再付这笔钱。
    /// 失败不报错、不影响后续请求。
    /// </summary>
    public static async Task WarmupAsync(CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, BilibiliEndpoint);
            using var response = await GetBilibiliClient().SendAsync(request, ct);
        }
        catch
        {
            // 预热失败无所谓：真正的请求会再试。
        }
    }

    private static ProviderTranslation Fail(TranslationProviderKind kind, Stopwatch stopwatch, string error) => new()
    {
        Kind = kind,
        Success = false,
        Text = string.Empty,
        Error = error,
        ElapsedMs = ElapsedMs(stopwatch)
    };

    private static string MapNetworkError(Exception ex, int timeoutSeconds)
    {
        if (ex is TaskCanceledException || ex is TimeoutException)
        {
            return $"timeout after {timeoutSeconds} s";
        }

        return $"network error: {ex.Message}";
    }
}

/// <summary>动态感知 Windows 注册表系统代理状态的代理：代理开关或端口变动时无需重启即生效。</summary>
internal sealed class DynamicSystemWebProxy : IWebProxy
{
    public ICredentials? Credentials { get; set; }

    public Uri? GetProxy(Uri destination)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key != null)
            {
                if (key.GetValue("ProxyEnable") is int enableValue && enableValue == 1 &&
                    key.GetValue("ProxyServer") is string serverStr && !string.IsNullOrEmpty(serverStr))
                {
                    string proxyAddress = serverStr;
                    if (serverStr.Contains(';'))
                    {
                        string[] parts = serverStr.Split(';');
                        foreach (string part in parts)
                        {
                            if (part.StartsWith("https=", StringComparison.OrdinalIgnoreCase) &&
                                destination.Scheme == "https")
                            {
                                proxyAddress = part.Substring(6);
                                break;
                            }

                            if (part.StartsWith("http=", StringComparison.OrdinalIgnoreCase) &&
                                destination.Scheme == "http")
                            {
                                proxyAddress = part.Substring(5);
                                break;
                            }
                        }
                    }

                    if (!proxyAddress.Contains("://"))
                    {
                        proxyAddress = "http://" + proxyAddress;
                    }

                    return new Uri(proxyAddress);
                }
            }
        }
        catch
        {
            // 读取注册表失败时按直连处理。
        }

        return null;
    }

    public bool IsBypassed(Uri destination) => destination.IsLoopback;
}
