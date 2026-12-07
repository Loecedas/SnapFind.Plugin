using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;
using Application = System.Windows.Application;

[assembly: InternalsVisibleTo("SnapFind.Plugin.TableOcr.Tests")]

namespace SnapFind.Plugin.TableOcr;

public sealed class TableOcrPlugin : IPlugin, IPluginCommand, IPluginSettingsAction
{
    private const string HotkeyCaptureTable = "capture-table";
    private const string DefaultCaptureGesture = "Control,Alt+T";

    private IHostServices? _host;
    private IHotkeyHandle? _hotkeyHandle;
    private readonly SlaNetTableEngine _slaNet = new();
    private readonly TableOcrWorkerClient _workerClient = new();
    private string _captureHotkey = DefaultCaptureGesture;
    private bool _autoCopy = true;
    private string _autoCopyFormat = "tsv";
    private bool _useStructureModel = true;
    private bool _isCapturing;
    private ModelDownloadWindow? _downloadWindow;
    private TableResultWindow? _resultWindow;
    private bool _disposed;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "SnapFind.Plugin.TableOcr",
        Name = "表格识别",
        NameEn = "Table OCR",
        Version = "1.0.3",
        Description = "框选表格即刻识别为可编辑网格，支持一键粘贴为 Excel 纯数据（TSV）、带格式表格（HTML）、CSV 与 Markdown。",
        DescriptionEn = "Capture tables into an editable grid and copy as TSV for spreadsheets, formatted HTML tables, CSV, or Markdown.",
        Author = "SnapFind Community",
        ApiVersion = 3,
        HotkeysInSettings = true,
        Entry = "SnapFind.Plugin.TableOcr.dll",
        EntryType = "SnapFind.Plugin.TableOcr.TableOcrPlugin",
        Permissions = new List<string> { "capture", "screenshot", "ocr", "clipboard", "config", "hotkey" },
        Hotkeys = new List<PluginHotkeyDeclaration>
        {
            new()
            {
                Id = HotkeyCaptureTable,
                Default = DefaultCaptureGesture,
                Description = "表格识别",
                DescriptionEn = "Capture table"
            }
        }
    };

    internal static bool IsEnglish =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase);

    internal static string L(string zh, string en) => IsEnglish ? en : zh;

    private static Dispatcher UiDispatcher =>
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public string Id => "table-ocr.capture";
    public string DisplayName => L("表格识别", "Table OCR");

    public Task InitializeAsync(IHostServices host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        SeedSettingsIfEmpty(host);
        SyncSettingsFromHost();
        return Task.CompletedTask;
    }

    public Task ActivateAsync()
    {
        RegisterCaptureHotkey(_captureHotkey);
        // 禁止激活时预加载 SLANet_plus 模型，避免未识别表格时白占 50–100 MB 内存；改为首次识别按需加载 + 20s 空闲自动卸载。
        return Task.CompletedTask;
    }

    private void PreloadStructureModelInBackground()
    {
        IHostServices? host = _host;
        if (host == null || _disposed || !_useStructureModel) return;

        string dataDir = host.PluginDataDirectory;
        if (!TableModelManager.IsModelReady(dataDir)) return;

        string modelPath = TableModelManager.GetModelPath(dataDir);
        _ = Task.Run(() =>
        {
            try { _slaNet.WarmUp(modelPath); }
            catch { }
        });
    }

    public Task DeactivateAsync()
    {
        _hotkeyHandle?.Dispose();
        _hotkeyHandle = null;
        DispatchUi(() =>
        {
            _downloadWindow?.Close();
            _downloadWindow = null;
            _resultWindow?.Close();
            _resultWindow = null;
        });
        return Task.CompletedTask;
    }

    public Task ExecuteAsync(PluginCommandContext context)
    {
        return CaptureAndShowAsync(CancellationToken.None);
    }

    public void ExecuteSettingsAction(string actionId)
    {
        IHostServices? host = _host;
        if (host == null) return;

        if (string.Equals(actionId, "download-model", StringComparison.OrdinalIgnoreCase))
        {
            DispatchUi(() =>
            {
                if (_downloadWindow != null)
                {
                    if (_downloadWindow.WindowState == WindowState.Minimized)
                        _downloadWindow.WindowState = WindowState.Normal;
                    _downloadWindow.Activate();
                    return;
                }

                var win = new ModelDownloadWindow(host.PluginDataDirectory);
                win.Closed += (_, _) => _downloadWindow = null;
                _downloadWindow = win;
                win.Show();
                win.Activate();
            });
        }
        else if (string.Equals(actionId, "open-model-dir", StringComparison.OrdinalIgnoreCase))
        {
            string dir = TableModelManager.GetModelsDirectory(host.PluginDataDirectory);
            Directory.CreateDirectory(dir);
            try { Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true }); } catch { }
        }
    }

    public bool TryRebindHotkey(string hotkeyId, string gesture)
    {
        if (!string.Equals(hotkeyId, HotkeyCaptureTable, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(hotkeyId, "default", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(gesture))
        {
            ClearHotkey(HotkeyCaptureTable);
            return true;
        }

        if (_host == null) return false;

        _hotkeyHandle?.Dispose();
        _hotkeyHandle = _host.RegisterHotkeyEx(HotkeyCaptureTable, gesture, OnCaptureHotkeyPressed);
        if (_hotkeyHandle == null || !_hotkeyHandle.IsRegistered)
        {
            // 若新键注册失败，尝试恢复旧键，保持状态一致
            if (!string.IsNullOrWhiteSpace(_captureHotkey))
            {
                _hotkeyHandle = _host.RegisterHotkeyEx(HotkeyCaptureTable, _captureHotkey, OnCaptureHotkeyPressed);
            }
            return false;
        }

        _captureHotkey = gesture;
        _host.SetSetting(HotkeyCaptureTable, gesture);
        return true;
    }

    public bool ClearHotkey(string hotkeyId)
    {
        if (!string.Equals(hotkeyId, HotkeyCaptureTable, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(hotkeyId, "default", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _hotkeyHandle?.Dispose();
        _hotkeyHandle = null;
        _captureHotkey = "";
        _host?.SetSetting(HotkeyCaptureTable, "");
        return true;
    }

    public bool TrySetHotkey(string modifiers, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            ClearHotkey(HotkeyCaptureTable);
            return true;
        }
        string gesture = string.IsNullOrWhiteSpace(modifiers) ? key : $"{modifiers},{key}";
        return TryRebindHotkey(HotkeyCaptureTable, gesture);
    }

    private void OnCaptureHotkeyPressed()
    {
        _ = CaptureAndShowAsync(CancellationToken.None);
    }

    internal async Task CaptureAndShowAsync(CancellationToken cancellationToken)
    {
        IHostServices? host = _host;
        if (host == null || _isCapturing || _disposed) return;
        _isCapturing = true;

        try
        {
            SyncSettingsFromHost();
            if (host.Tables == null) return;
            var sw = Stopwatch.StartNew();
            TableCaptureResult result = await host.Tables.CaptureTableAsync(cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (result.Canceled) return;

            var (matrix, engineTag) = BuildMatrixFromCaptureResult(host, result);
            int maxCols = matrix.Count > 0 ? matrix[0].Count : 0;

            string? autoCopiedMode = null;
            if (_autoCopy && maxCols >= 2)
            {
                string tsv = TableFormatter.ToTsv(matrix);
                bool asHtml = string.Equals(_autoCopyFormat, "html", StringComparison.OrdinalIgnoreCase);
                string? html = asHtml ? TableFormatter.ToHtmlFragment(matrix) : null;
                bool ok = await host.Tables.SetClipboardTableAsync(tsv, html, cancellationToken).ConfigureAwait(false);
                if (ok) autoCopiedMode = asHtml ? "HTML" : "TSV";
            }

            long elapsedMs = sw.ElapsedMilliseconds;
            DispatchUi(() => ShowResultWindow(matrix, elapsedMs, autoCopiedMode, engineTag));
        }
        catch (Exception ex)
        {
            host.Log($"Table capture failed: {ex.Message}", LogLevel.Error);
        }
        finally
        {
            _isCapturing = false;
        }
    }

    internal (List<List<string>> Matrix, string EngineTag) BuildMatrixFromCaptureResult(
        IHostServices host,
        TableCaptureResult result)
    {
        IReadOnlyList<TableRegionResult> regions = result.Regions.Count > 0
            ? result.Regions
            : new[]
            {
                new TableRegionResult
                {
                    Text = result.Text,
                    PngImage = result.PngImage,
                    Blocks = result.Blocks,
                    BlocksAvailable = result.BlocksAvailable
                }
            };

        var merged = new List<List<string>>();
        bool anyBlocksAvailable = false;
        int slaNetCount = 0;

        foreach (TableRegionResult region in regions)
        {
            if (region.BlocksAvailable) anyBlocksAvailable = true;
            var (regionMatrix, usedSlaNet) = ReconstructSingleRegion(host, region);
            if (usedSlaNet) slaNetCount++;

            if (regionMatrix.Count == 1 && regionMatrix[0].All(string.IsNullOrWhiteSpace))
                continue;

            merged.AddRange(regionMatrix);
        }

        if (merged.Count == 0)
            merged.Add(new List<string> { "" });

        int maxCols = Math.Max(1, merged.Max(r => r.Count));
        foreach (var row in merged)
        {
            while (row.Count < maxCols) row.Add("");
        }

        merged = CleanEmptyRowsAndColumns(merged);

        string engineTag;
        if (!anyBlocksAvailable)
        {
            host.Log("Table capture completed without OCR block coordinates; falling back to plain text.", LogLevel.Warn);
            engineTag = L("无坐标降级", "No-coord Fallback");
        }
        else if (slaNetCount == regions.Count)
        {
            engineTag = "SLANet_plus";
        }
        else if (slaNetCount > 0)
        {
            engineTag = L("SLANet_plus + 聚类", "SLANet_plus + Cluster");
        }
        else
        {
            engineTag = L("坐标聚类", "Cluster");
        }

        return (merged, engineTag);
    }

    private (List<List<string>> Matrix, bool UsedSlaNet) ReconstructSingleRegion(
        IHostServices host,
        TableRegionResult region)
    {
        List<List<string>>? matrix = null;
        bool usedSlaNet = false;

        if (_useStructureModel &&
            region.BlocksAvailable &&
            region.PngImage != null &&
            TableModelManager.IsModelReady(host.PluginDataDirectory))
        {
            try
            {
                string modelPath = TableModelManager.GetModelPath(host.PluginDataDirectory);
                if (!_workerClient.TryReconstruct(modelPath, region.PngImage, region.Blocks, out matrix))
                {
                    matrix = _slaNet.TryReconstruct(modelPath, region.PngImage, region.Blocks);
                }
                usedSlaNet = matrix != null;
            }
            catch (Exception ex)
            {
                host.Log($"SLANet_plus fallback to cluster: {ex.Message}", LogLevel.Warn);
                matrix = null;
            }
        }

        matrix ??= TableReconstructor.Reconstruct(
            region.BlocksAvailable ? region.Blocks : null,
            region.Text);

        return (matrix, usedSlaNet);
    }

    private static List<List<string>> CleanEmptyRowsAndColumns(List<List<string>> matrix)
    {
        var cleanedRows = new List<List<string>>(matrix.Count);
        foreach (var row in matrix)
        {
            if (row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                cleanedRows.Add(row);
        }
        if (cleanedRows.Count == 0)
        {
            if (matrix.Count > 0) cleanedRows.Add(matrix[0]);
            return cleanedRows;
        }

        int colCount = cleanedRows.Max(r => r.Count);
        var keepCols = new List<int>(colCount);
        for (int c = 0; c < colCount; c++)
        {
            bool colHasText = false;
            for (int r = 0; r < cleanedRows.Count; r++)
            {
                if (c < cleanedRows[r].Count && !string.IsNullOrWhiteSpace(cleanedRows[r][c]))
                {
                    colHasText = true;
                    break;
                }
            }
            if (colHasText) keepCols.Add(c);
        }

        if (keepCols.Count == 0 || keepCols.Count == colCount)
            return cleanedRows;

        var result = new List<List<string>>(cleanedRows.Count);
        foreach (var row in cleanedRows)
        {
            var newRow = new List<string>(keepCols.Count);
            foreach (int c in keepCols)
                newRow.Add(c < row.Count ? row[c] : "");
            result.Add(newRow);
        }
        return result;
    }

    private void ShowResultWindow(List<List<string>> matrix, long elapsedMs, string? autoCopiedMode, string engineTag)
    {
        IHostServices? host = _host;
        if (host == null || _disposed) return;

        _resultWindow?.Close();
        var win = new TableResultWindow(
            matrix,
            elapsedMs,
            autoCopiedMode,
            engineTag,
            copyToClipboard: async (tsv, html) => host.Tables != null && await host.Tables.SetClipboardTableAsync(tsv, html));

        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_resultWindow, win)) _resultWindow = null;
            _ = Task.Run(() =>
            {
                try
                {
                    System.Threading.Thread.Sleep(400);
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                }
                catch { }
            });
        };
        _resultWindow = win;
        win.Show();
        win.Activate();
    }

    private void RegisterCaptureHotkey(string gesture)
    {
        _hotkeyHandle?.Dispose();
        _hotkeyHandle = null;
        if (_host == null || string.IsNullOrWhiteSpace(gesture)) return;

        _hotkeyHandle = _host.RegisterHotkeyEx(HotkeyCaptureTable, gesture, OnCaptureHotkeyPressed);
        if (_hotkeyHandle == null || !_hotkeyHandle.IsRegistered)
        {
            _host.Log($"Table OCR hotkey registration failed: {gesture}", LogLevel.Warn);
        }
    }

    private void SeedSettingsIfEmpty(IHostServices host)
    {
        try
        {
            if (host.GetSetting<string>(HotkeyCaptureTable) == null)
                host.SetSetting(HotkeyCaptureTable, DefaultCaptureGesture);
            if (host.GetSetting<bool?>("autoCopy") == null)
                host.SetSetting("autoCopy", true);
            if (host.GetSetting<string>("autoCopyFormat") == null)
                host.SetSetting("autoCopyFormat", "tsv");
            if (host.GetSetting<bool?>("useStructureModel") == null)
                host.SetSetting("useStructureModel", true);
        }
        catch { }
    }

    private void SyncSettingsFromHost()
    {
        if (_host == null) return;
        try
        {
            string? hk = _host.GetSetting<string>(HotkeyCaptureTable);
            if (hk != null) _captureHotkey = hk;
            _autoCopy = _host.GetSetting<bool?>("autoCopy") ?? _autoCopy;
            string? fmt = _host.GetSetting<string>("autoCopyFormat");
            if (!string.IsNullOrWhiteSpace(fmt)) _autoCopyFormat = fmt;
            _useStructureModel = _host.GetSetting<bool?>("useStructureModel") ?? _useStructureModel;
        }
        catch { }
    }

    private static void DispatchUi(Action action)
    {
        Dispatcher d = UiDispatcher;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hotkeyHandle?.Dispose();
        _hotkeyHandle = null;
        _workerClient.Dispose();
        _slaNet.Dispose();
    }
}
