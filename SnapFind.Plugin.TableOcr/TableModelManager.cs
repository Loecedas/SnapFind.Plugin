using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SnapFind.Plugin.TableOcr;

public readonly record struct ModelDownloadProgress(string SourceName, long BytesRead, long? TotalBytes);

/// <summary>
/// 负责按需下载与管理 <c>slanet-plus.onnx</c> 表格结构模型（存放在插件专属可写目录，不占主程序体积）。
/// 下载源采用三层兜底：魔搭社区（ModelScope） → hf-mirror.com 镜像 → Hugging Face 官方源。
/// </summary>
public static class TableModelManager
{
    public const string ModelFileName = "slanet-plus.onnx";
    private const long MinValidModelBytes = 1_000_000;

    private static readonly (string Name, string Url)[] DownloadSources =
    {
        ("魔搭社区", "https://www.modelscope.cn/models/RapidAI/RapidTable/resolve/master/slanet-plus.onnx"),
        ("hf-mirror",  "https://hf-mirror.com/opticsWolf/slanet-plus-onnx/resolve/main/slanet-plus.onnx"),
        ("Hugging Face","https://huggingface.co/opticsWolf/slanet-plus-onnx/resolve/main/slanet-plus.onnx")
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(120)
    };

    public static string GetModelsDirectory(string pluginDataDir) =>
        Path.Combine(pluginDataDir, "models");

    public static string GetModelPath(string pluginDataDir) =>
        Path.Combine(GetModelsDirectory(pluginDataDir), ModelFileName);

    public static bool IsModelReady(string? pluginDataDir)
    {
        if (string.IsNullOrWhiteSpace(pluginDataDir)) return false;
        string path = GetModelPath(pluginDataDir);
        if (!File.Exists(path)) return false;
        try
        {
            return new FileInfo(path).Length >= MinValidModelBytes;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Ok, string Source, string? Error)> DownloadModelAsync(
        string pluginDataDir,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        IProgress<ModelDownloadProgress>? detailedProgress = null)
    {
        string modelsDir = GetModelsDirectory(pluginDataDir);
        Directory.CreateDirectory(modelsDir);

        string targetPath = GetModelPath(pluginDataDir);
        string tempPath = targetPath + ".tmp";
        string? lastError = null;

        foreach (var (sourceName, url) in DownloadSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(TableOcrPlugin.L($"正在从 {sourceName} 下载模型…", $"Downloading from {sourceName}..."));
            detailedProgress?.Report(new ModelDownloadProgress(sourceName, 0, null));

            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);

                using HttpResponseMessage resp = await Http.GetAsync(
                    url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long? totalBytes = resp.Content.Headers.ContentLength;
                detailedProgress?.Report(new ModelDownloadProgress(sourceName, 0, totalBytes));
                await using (Stream src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (FileStream dst = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buf = new byte[81920];
                    long readTotal = 0;
                    int lastPct = -1;
                    long lastReportedBytes = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                        readTotal += n;
                        if (totalBytes is > 0)
                        {
                            int pct = (int)(readTotal * 100 / totalBytes.Value);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                detailedProgress?.Report(new ModelDownloadProgress(sourceName, readTotal, totalBytes));
                                if (pct % 10 == 0)
                                {
                                    progress?.Report(TableOcrPlugin.L(
                                        $"正在从 {sourceName} 下载（{pct}%）…",
                                        $"Downloading from {sourceName} ({pct}%)..."));
                                }
                            }
                        }
                        else if (readTotal - lastReportedBytes >= 131072)
                        {
                            lastReportedBytes = readTotal;
                            detailedProgress?.Report(new ModelDownloadProgress(sourceName, readTotal, null));
                        }
                    }
                }

                long finalSize = new FileInfo(tempPath).Length;
                if (finalSize < MinValidModelBytes)
                {
                    throw new InvalidDataException($"Downloaded file too small ({finalSize} bytes).");
                }

                File.Move(tempPath, targetPath, overwrite: true);
                return (true, sourceName, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = $"{sourceName}: {ex.Message}";
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        return (false, "", lastError ?? "All download sources failed.");
    }
}
