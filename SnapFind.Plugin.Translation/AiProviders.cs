using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SnapFind.Plugin.Translation;

/// <summary>主流 OpenAI 兼容 AI 服务商预设定义。</summary>
public sealed class AiProviderPreset
{
    public string Id { get; init; } = "";
    public string NameZh { get; init; } = "";
    public string NameEn { get; init; } = "";
    public string ShortNameZh { get; init; } = "";
    public string ShortNameEn { get; init; } = "";
    public string DefaultBaseUrl { get; init; } = "";
    public string DefaultModel { get; init; } = "";
    public string AccentHex { get; init; } = "#0067C0";
    public string[] SuggestedModels { get; init; } = Array.Empty<string>();

    public string DisplayName(bool isEnglish) => isEnglish ? NameEn : NameZh;
    public string ShortName(bool isEnglish) => isEnglish ? ShortNameEn : ShortNameZh;
}

/// <summary>AI 服务商目录、端点拼接与 /models 自动拉取。</summary>
public static class AiProviders
{
    public const string CustomId = "custom";
    public const string DefaultProviderId = "deepseek";

    public static readonly string[] CustomPalette =
    {
        "#0D9488",
        "#6366F1",
        "#DB2777",
        "#64748B",
        "#EA580C"
    };

    private static readonly HttpClient ModelHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    /// <summary>9 个主流 OpenAI 兼容服务商列表（扁平顺序，无分组标题）。</summary>
    public static IReadOnlyList<AiProviderPreset> All { get; } = new List<AiProviderPreset>
    {
        new()
        {
            Id = "deepseek",
            NameZh = "DeepSeek",
            NameEn = "DeepSeek",
            ShortNameZh = "DeepSeek",
            ShortNameEn = "DeepSeek",
            DefaultBaseUrl = "https://api.deepseek.com/v1",
            DefaultModel = "deepseek-chat",
            AccentHex = "#2563EB",
            SuggestedModels = new[] { "deepseek-chat", "deepseek-reasoner" }
        },
        new()
        {
            Id = "kimi",
            NameZh = "Kimi",
            NameEn = "Kimi",
            ShortNameZh = "Kimi",
            ShortNameEn = "Kimi",
            DefaultBaseUrl = "https://api.moonshot.cn/v1",
            DefaultModel = "moonshot-v1-8k",
            AccentHex = "#0EA5E9",
            SuggestedModels = new[] { "moonshot-v1-8k", "moonshot-v1-32k", "kimi-k2-0711-preview" }
        },
        new()
        {
            Id = "zhipu",
            NameZh = "智谱 GLM",
            NameEn = "Zhipu GLM",
            ShortNameZh = "智谱 GLM",
            ShortNameEn = "Zhipu GLM",
            DefaultBaseUrl = "https://open.bigmodel.cn/api/paas/v4",
            DefaultModel = "glm-4-flash",
            AccentHex = "#4F46E5",
            SuggestedModels = new[] { "glm-4-flash", "glm-4-plus", "glm-4-air" }
        },
        new()
        {
            Id = "openai",
            NameZh = "OpenAI",
            NameEn = "OpenAI",
            ShortNameZh = "OpenAI",
            ShortNameEn = "OpenAI",
            DefaultBaseUrl = "https://api.openai.com/v1",
            DefaultModel = "gpt-4o-mini",
            AccentHex = "#10A37F",
            SuggestedModels = new[] { "gpt-4o-mini", "gpt-4o", "gpt-4.1-mini" }
        },
        new()
        {
            Id = "gemini",
            NameZh = "Google Gemini",
            NameEn = "Google Gemini",
            ShortNameZh = "Gemini",
            ShortNameEn = "Gemini",
            DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
            DefaultModel = "gemini-2.5-flash",
            AccentHex = "#1A73E8",
            SuggestedModels = new[] { "gemini-2.5-flash", "gemini-2.5-pro" }
        },
        new()
        {
            Id = "openrouter",
            NameZh = "OpenRouter",
            NameEn = "OpenRouter",
            ShortNameZh = "OpenRouter",
            ShortNameEn = "OpenRouter",
            DefaultBaseUrl = "https://openrouter.ai/api/v1",
            DefaultModel = "deepseek/deepseek-chat",
            AccentHex = "#7C3AED",
            SuggestedModels = new[] { "deepseek/deepseek-chat", "anthropic/claude-sonnet-4", "openai/gpt-4o-mini" }
        },
        new()
        {
            Id = "xai",
            NameZh = "xAI",
            NameEn = "xAI",
            ShortNameZh = "xAI",
            ShortNameEn = "xAI",
            DefaultBaseUrl = "https://api.x.ai/v1",
            DefaultModel = "grok-4.7",
            AccentHex = "#111827",
            SuggestedModels = new[] { "grok-4.7", "grok-3-mini" }
        },
        new()
        {
            Id = "zenmux",
            NameZh = "ZenMux",
            NameEn = "ZenMux",
            ShortNameZh = "ZenMux",
            ShortNameEn = "ZenMux",
            DefaultBaseUrl = "https://zenmux.ai/api/v1",
            DefaultModel = "openai/gpt-4o",
            AccentHex = "#D97706",
            SuggestedModels = new[] { "openai/gpt-4o", "anthropic/claude-sonnet-4", "google/gemini-2.5-flash" }
        },
        new()
        {
            Id = CustomId,
            NameZh = "自定义 OpenAI 兼容",
            NameEn = "Custom OpenAI-Compatible",
            ShortNameZh = "自定义 AI",
            ShortNameEn = "Custom AI",
            DefaultBaseUrl = "",
            DefaultModel = "",
            AccentHex = "#0D9488",
            SuggestedModels = Array.Empty<string>()
        }
    };

    public static AiProviderPreset Find(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (AiProviderPreset preset in All)
            {
                if (string.Equals(preset.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return preset;
                }
            }
        }
        return All[0];
    }

    public static string ResolveChatCompletionsUrl(string? baseUrl)
    {
        string clean = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(clean)) return "";
        if (clean.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return clean;
        return clean + "/chat/completions";
    }

    public static string ResolveModelsUrl(string? baseUrl)
    {
        string clean = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(clean)) return "";
        if (clean.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^"/chat/completions".Length].TrimEnd('/');
        if (clean.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            return clean;
        return clean + "/models";
    }

    /// <summary>调用 GET {BaseUrl}/models 自动拉取当前账号可用的模型 ID 列表。</summary>
    public static async Task<(bool Success, IReadOnlyList<string> Models, string Error)> FetchModelsAsync(
        string? baseUrl,
        string? apiKey,
        CancellationToken ct = default)
    {
        string url = ResolveModelsUrl(baseUrl);
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return (false, Array.Empty<string>(), "API 地址无效");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using HttpResponseMessage resp = await ModelHttpClient.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, Array.Empty<string>(), $"HTTP {(int)resp.StatusCode}");
            }

            List<string> ids = ParseModelIds(body);
            if (ids.Count == 0)
            {
                return (false, Array.Empty<string>(), "接口返回为空");
            }

            return (true, ids, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return (false, Array.Empty<string>(), "请求超时");
        }
        catch (Exception ex)
        {
            return (false, Array.Empty<string>(), ex.Message);
        }
    }

    /// <summary>解析 OpenAI 标准 { data: [{ id }] } 以及常见兼容返回格式。</summary>
    public static List<string> ParseModelIds(string json)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out JsonElement dataArr) &&
                dataArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in dataArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("id", out JsonElement idEl) &&
                        idEl.ValueKind == JsonValueKind.String)
                    {
                        string id = (idEl.GetString() ?? "").Trim();
                        if (!string.IsNullOrEmpty(id)) result.Add(id);
                    }
                    else if (item.ValueKind == JsonValueKind.String)
                    {
                        string id = (item.GetString() ?? "").Trim();
                        if (!string.IsNullOrEmpty(id)) result.Add(id);
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("models", out JsonElement modelsArr) &&
                     modelsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in modelsArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        string id = "";
                        if (item.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                            id = (idEl.GetString() ?? "").Trim();
                        else if (item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                            id = (nameEl.GetString() ?? "").Trim();
                        if (id.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                            id = id["models/".Length..];
                        if (!string.IsNullOrEmpty(id)) result.Add(id);
                    }
                }
            }
        }
        catch { }

        return result.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>发送极短测试翻译，验证当前 BaseUrl / ApiKey / Model 是否可用（自定义本地接口允许 Key 留空）。</summary>
    public static async Task<(bool Success, int ElapsedMs, string Detail)> TestConnectionAsync(
        string baseUrl,
        string apiKey,
        string model,
        string? systemPrompt,
        CancellationToken ct = default)
    {
        var req = new TranslationRequest
        {
            Text = "Hello",
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            UseBilibili = false,
            UseMicrosoftEdge = false,
            UseCustomAi = true,
            CustomAiBaseUrl = baseUrl,
            CustomAiApiKey = apiKey,
            CustomAiModel = model,
            CustomAiSystemPrompt = systemPrompt ?? ""
        };

        Stopwatch sw = Stopwatch.StartNew();
        IReadOnlyList<ProviderTranslation> results = await TranslationService.RunAsync(req, ct).ConfigureAwait(false);
        sw.Stop();
        ProviderTranslation? res = results.FirstOrDefault(r => r.Kind == TranslationProviderKind.CustomAi);
        if (res == null) return (false, (int)sw.ElapsedMilliseconds, "未触发 AI 请求");
        if (res.Success) return (true, res.ElapsedMs, res.Text.Trim());
        return (false, res.ElapsedMs, res.Error);
    }
}

/// <summary>基于 Win32 DPAPI（CurrentUser）的零依赖本地密钥加密存储。</summary>
internal static class AiSecretStore
{
    private const string Prefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            byte[] input = Encoding.UTF8.GetBytes(plain);
            DATA_BLOB inBlob = CreateBlob(input);
            try
            {
                if (CryptProtectData(ref inBlob, "SnapFind.Translation.AiKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DATA_BLOB outBlob))
                {
                    try
                    {
                        byte[] encrypted = ReadBlob(outBlob);
                        return Prefix + Convert.ToBase64String(encrypted);
                    }
                    finally
                    {
                        if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                    }
                }
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            }
        }
        catch { }

        return plain;
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
            return stored;

        try
        {
            byte[] encrypted = Convert.FromBase64String(stored[Prefix.Length..]);
            DATA_BLOB inBlob = CreateBlob(encrypted);
            try
            {
                if (CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DATA_BLOB outBlob))
                {
                    try
                    {
                        byte[] plainBytes = ReadBlob(outBlob);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                    finally
                    {
                        if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                    }
                }
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            }
        }
        catch { }

        return "";
    }

    private static DATA_BLOB CreateBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DATA_BLOB { cbData = bytes.Length, pbData = ptr };
    }

    private static byte[] ReadBlob(DATA_BLOB blob)
    {
        byte[] bytes = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, bytes, 0, blob.cbData);
        return bytes;
    }
}
