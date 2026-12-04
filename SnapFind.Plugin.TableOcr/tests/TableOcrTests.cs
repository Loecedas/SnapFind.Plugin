using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SnapFind.Plugin.Abstractions;
using Xunit;

namespace SnapFind.Plugin.TableOcr.Tests;

public class TableOcrTests
{
    [Fact]
    public void Reconstruct_AlignedBlocks_BuildsExpectedMatrix()
    {
        var blocks = new List<OcrTextBlock>
        {
            new() { Text = "项目名称", X = 10,  Y = 10, Width = 60, Height = 18 },
            new() { Text = "Q1 预算",  X = 120, Y = 10, Width = 50, Height = 18 },
            new() { Text = "Q2 预算",  X = 220, Y = 11, Width = 50, Height = 18 },

            new() { Text = "服务器",   X = 12,  Y = 44, Width = 45, Height = 18 },
            new() { Text = "¥42,000",  X = 122, Y = 45, Width = 52, Height = 18 },
            new() { Text = "¥38,500",  X = 221, Y = 44, Width = 52, Height = 18 },
        };

        List<List<string>> matrix = TableReconstructor.Reconstruct(blocks);

        Assert.Equal(2, matrix.Count);
        Assert.Equal(new[] { "项目名称", "Q1 预算", "Q2 预算" }, matrix[0]);
        Assert.Equal(new[] { "服务器", "¥42,000", "¥38,500" }, matrix[1]);
    }

    [Fact]
    public void Reconstruct_SparseCells_PreservesEmptyCellPlaceholders()
    {
        var blocks = new List<OcrTextBlock>
        {
            new() { Text = "项目",   X = 10,  Y = 10, Width = 40, Height = 18 },
            new() { Text = "负责人", X = 120, Y = 10, Width = 48, Height = 18 },
            new() { Text = "进度",   X = 230, Y = 10, Width = 36, Height = 18 },
            new() { Text = "备注",   X = 330, Y = 10, Width = 36, Height = 18 },

            // 第二行第 4 列为空
            new() { Text = "登录页", X = 10,  Y = 46, Width = 48, Height = 18 },
            new() { Text = "王小明", X = 120, Y = 46, Width = 48, Height = 18 },
            new() { Text = "80%",    X = 230, Y = 46, Width = 32, Height = 18 },

            // 第三行第 2 列为空，第 4 列有值，不能向左错位
            new() { Text = "数据看板", X = 10,  Y = 82, Width = 60, Height = 18 },
            new() { Text = "60%",      X = 232, Y = 82, Width = 30, Height = 18 },
            new() { Text = "二期",     X = 330, Y = 82, Width = 34, Height = 18 },
        };

        List<List<string>> matrix = TableReconstructor.Reconstruct(blocks);

        Assert.Equal(3, matrix.Count);
        Assert.Equal(new[] { "登录页", "王小明", "80%", "" }, matrix[1]);
        Assert.Equal(new[] { "数据看板", "", "60%", "二期" }, matrix[2]);
    }

    [Fact]
    public void Reconstruct_NoBlocks_UsesFallbackText()
    {
        List<List<string>> matrix = TableReconstructor.Reconstruct(null, "A\tB\n1\t2");
        Assert.Equal(2, matrix.Count);
        Assert.Equal(new[] { "A", "B" }, matrix[0]);
        Assert.Equal(new[] { "1", "2" }, matrix[1]);
    }

    [Fact]
    public void Formatter_ExportsTsvCsvMarkdownAndHtml()
    {
        var rows = new List<List<string>>
        {
            new() { "名称", "价格, 元", "备注" },
            new() { "A|B", "\"100\"", "" }
        };

        Assert.Equal("名称\t价格, 元\t备注\r\nA|B\t\"100\"\t", TableFormatter.ToTsv(rows));
        Assert.Equal("名称,\"价格, 元\",备注\r\nA|B,\"\"\"100\"\"\",", TableFormatter.ToCsv(rows));

        string md = TableFormatter.ToMarkdown(rows);
        Assert.Contains("| 名称 | 价格, 元 | 备注 |", md);
        Assert.Contains("| A\\|B | \"100\" |  |", md);

        string html = TableFormatter.ToHtmlFragment(rows);
        Assert.StartsWith("<table ", html);
        Assert.Contains("&quot;100&quot;", html);
        Assert.Contains("&nbsp;", html);
    }

    [Fact]
    public async Task Plugin_LifecycleAndHotkeyRebind_WorksWithHost()
    {
        var host = new FakeHostServices();
        using var plugin = new TableOcrPlugin();

        Assert.Equal(3, plugin.Manifest.ApiVersion);
        await plugin.InitializeAsync(host);
        Assert.Equal("Control,Alt+T", host.GetSetting<string>("capture-table"));
        Assert.True(host.GetSetting<bool?>("autoCopy"));
        Assert.Equal("tsv", host.GetSetting<string>("autoCopyFormat"));

        await plugin.ActivateAsync();
        Assert.Equal("Control,Alt+T", host.LastHotkeyGesture);

        Assert.True(plugin.TryRebindHotkey("capture-table", "Alt+B"));
        Assert.Equal("Alt+B", host.LastHotkeyGesture);

        Assert.True(plugin.ClearHotkey("capture-table"));
        Assert.Equal("", host.GetSetting<string>("capture-table"));

        await plugin.DeactivateAsync();
    }

    [Fact]
    public void ModelManager_PathAndReadyCheck_RespectsMinSize()
    {
        string tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "table_ocr_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.False(TableModelManager.IsModelReady(tempRoot));
            string modelsDir = TableModelManager.GetModelsDirectory(tempRoot);
            System.IO.Directory.CreateDirectory(modelsDir);
            string modelPath = TableModelManager.GetModelPath(tempRoot);
            System.IO.File.WriteAllBytes(modelPath, new byte[128]);
            Assert.False(TableModelManager.IsModelReady(tempRoot));
        }
        finally
        {
            if (System.IO.Directory.Exists(tempRoot))
                System.IO.Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BuildMatrixFromCaptureResult_MultiRegion_MergesRowsAndPadsColumns()
    {
        var host = new FakeHostServices();
        using var plugin = new TableOcrPlugin();

        var result = new TableCaptureResult
        {
            BlocksAvailable = true,
            Regions = new[]
            {
                new TableRegionResult
                {
                    BlocksAvailable = true,
                    Blocks = new List<OcrTextBlock>
                    {
                        new() { Text = "考点", X = 10, Y = 10, Width = 40, Height = 18 },
                        new() { Text = "分值", X = 120, Y = 10, Width = 40, Height = 18 },
                        new() { Text = "内存管理", X = 10, Y = 44, Width = 60, Height = 18 },
                        new() { Text = "1~2", X = 120, Y = 44, Width = 30, Height = 18 },
                    }
                },
                new TableRegionResult
                {
                    BlocksAvailable = true,
                    Blocks = new List<OcrTextBlock>
                    {
                        new() { Text = "分页存储", X = 10, Y = 10, Width = 60, Height = 18 },
                        new() { Text = "5~7", X = 120, Y = 10, Width = 30, Height = 18 },
                        new() { Text = "应用", X = 220, Y = 10, Width = 40, Height = 18 },
                    }
                }
            }
        };

        var (matrix, _) = plugin.BuildMatrixFromCaptureResult(host, result);

        Assert.Equal(3, matrix.Count);
        Assert.Equal(new[] { "考点", "分值", "" }, matrix[0]);
        Assert.Equal(new[] { "内存管理", "1~2", "" }, matrix[1]);
        Assert.Equal(new[] { "分页存储", "5~7", "应用" }, matrix[2]);
    }

    [Fact]
    public void BuildMatrixFromCaptureResult_NoBlocksAvailable_UsesFallbackTag()
    {
        var host = new FakeHostServices();
        using var plugin = new TableOcrPlugin();

        var result = new TableCaptureResult
        {
            Text = "A B\n1 2",
            BlocksAvailable = false
        };

        var (matrix, engineTag) = plugin.BuildMatrixFromCaptureResult(host, result);

        Assert.Equal(2, matrix.Count);
        Assert.Equal("无坐标降级", engineTag);
    }

    private sealed class FakeHostServices : IHostServices, IHostTableCommands
    {
        private readonly Dictionary<string, object?> _settings = new(StringComparer.OrdinalIgnoreCase);
        public string? LastHotkeyGesture { get; private set; }

        public string PluginDirectory => ".";
        public string ConfigDirectory => ".";
        public string AppVersion => "2.5.4";
        public string PluginsRootDirectory => ".";
        public IHostCommands Commands => throw new NotImplementedException();
        public IHostTableCommands? Tables => this;

        public string? GetConfig(string key) => null;
        public void SetConfig(string key, string value) { }
        public void Log(string message, LogLevel level = LogLevel.Info) { }
        public bool RegisterHotkey(string modifiers, string key, Action callback) => true;
        public bool RegisterHotkey(string id, Action callback) => true;
        public void UnregisterHotkey(string id) { }
        public void UnregisterHotkeys() { }

        public IHotkeyHandle? RegisterHotkeyEx(string id, string gesture, Action callback)
        {
            LastHotkeyGesture = gesture;
            return new FakeHotkeyHandle(id, gesture);
        }

        public T? GetSetting<T>(string key)
        {
            if (!_settings.TryGetValue(key, out object? val) || val == null) return default;
            if (val is T typed) return typed;
            return default;
        }

        public bool SetSetting<T>(string key, T value)
        {
            _settings[key] = value;
            return true;
        }

        public Task<TableCaptureResult> CaptureTableAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableCaptureResult { Canceled = true });

        public Task<OcrBlockResult> RecognizeBlocksAsync(byte[] pngImage, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OcrBlockResult());

        public Task<bool> SetClipboardTableAsync(string tsv, string? html, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        private sealed class FakeHotkeyHandle : IHotkeyHandle
        {
            public FakeHotkeyHandle(string id, string gesture)
            {
                Id = id;
                Gesture = gesture;
            }

            public string Id { get; }
            public bool IsRegistered { get; private set; } = true;
            public string Gesture { get; private set; }
            public bool TryRebind(string gesture)
            {
                Gesture = gesture;
                return true;
            }
            public void Dispose() => IsRegistered = false;
        }
    }
}
