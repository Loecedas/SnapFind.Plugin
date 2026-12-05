using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnapFind.Plugin.Abstractions;
using Xunit;

namespace SnapFind.Plugin.SnapStudio.Tests;

public class SnapStudioTests
{
    private static BitmapSource CreateSolidBgraBitmap(int w, int h, byte r, byte g, byte b)
    {
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = b;
            px[i + 1] = g;
            px[i + 2] = r;
            px[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        bmp.Freeze();
        return bmp;
    }

    [Fact]
    public void Config_SaveAndLoad_ClampsOutOfRangeValues()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "snapstudio_cfg_" + Guid.NewGuid().ToString("N"));
        try
        {
            var cfg = new SnapStudioConfig
            {
                DefaultMosaicBlockSize = 999,
                DefaultGaussianRadius = 1,
                HotkeyKey = "Q"
            };
            cfg.Save(tempDir);

            SnapStudioConfig loaded = SnapStudioConfig.Load(tempDir);
            Assert.Equal("Q", loaded.HotkeyKey);
            Assert.Equal(48, loaded.DefaultMosaicBlockSize);
            Assert.Equal(2, loaded.DefaultGaussianRadius);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ImageRedactionEngine_RenderFinalImage_AppliesMosaicBlurAndSolidWithoutErrors()
    {
        BitmapSource screen = CreateSolidBgraBitmap(160, 120, 40, 120, 200);
        var annotations = new List<AnnotationItem>
        {
            new() { Tool = AnnotationTool.Mosaic, StartPoint = new Point(10, 10), EndPoint = new Point(60, 50), RedactionStrength = 10 },
            new() { Tool = AnnotationTool.GaussianBlur, StartPoint = new Point(70, 10), EndPoint = new Point(120, 50), RedactionStrength = 8 },
            new() { Tool = AnnotationTool.SolidBlock, StartPoint = new Point(10, 60), EndPoint = new Point(80, 100), StrokeColor = Colors.Black }
        };

        BitmapSource rendered = ImageRedactionEngine.RenderFinalImage(screen, new Rect(0, 0, 160, 120), annotations);
        Assert.Equal(160, rendered.PixelWidth);
        Assert.Equal(120, rendered.PixelHeight);
    }

    [Fact]
    public void CaptureHistoryStore_RespectsMaxEntriesAndClonesAnnotations()
    {
        BitmapSource bmp = CreateSolidBgraBitmap(120, 80, 200, 200, 200);
        var snapshot = new ScreenSnapshot { Bitmap = bmp, PixelWidth = 120, PixelHeight = 80, Stride = 480 };
        var annos = new List<AnnotationItem>
        {
            new() { Tool = AnnotationTool.Rectangle, StartPoint = new Point(5, 5), EndPoint = new Point(40, 40) }
        };

        for (int i = 0; i < CaptureHistoryStore.MaxEntries + 3; i++)
        {
            CaptureHistoryStore.Push(
                $"Shot {i}",
                snapshot,
                bmp,
                new Rect(i * 10, 0, 50 + i * 5, 40 + i * 5),
                annos,
                stepCounter: i + 1);
        }

        Assert.Equal(CaptureHistoryStore.MaxEntries, CaptureHistoryStore.Count);
        CaptureHistoryEntry? latest = CaptureHistoryStore.GetLatest();
        Assert.NotNull(latest);
        Assert.Single(latest!.Annotations);
        Assert.NotSame(annos[0], latest.Annotations[0]);
    }

    [Fact]
    public async Task Plugin_ManifestAndLanguageSwitch_Work()
    {
        var host = new FakeHostServices { Language = "en-US" };
        using var plugin = new SnapStudioPlugin();

        Assert.Equal(2, plugin.Manifest.ApiVersion);
        Assert.Equal("1.0.1", plugin.Manifest.Version);

        await plugin.InitializeAsync(host);
        Assert.True(SnapStudioPlugin.IsEnglish);
        Assert.Equal("Saved", SnapStudioPlugin.L("已保存", "Saved"));

        host.Language = "zh-CN";
        Assert.False(SnapStudioPlugin.IsEnglish);
        Assert.Equal("已保存", SnapStudioPlugin.L("已保存", "Saved"));

        var cmds = System.Linq.Enumerable.ToList(plugin.GetCommands());
        Assert.Single(cmds);
        Assert.Equal("snapstudio.recent-captures", cmds[0].Id);
        Assert.Equal("最近截图", cmds[0].DisplayName);

        host.Language = "en-US";
        Assert.Equal("Recent Captures", cmds[0].DisplayName);
    }

    private sealed class FakeHostServices : IHostServices
    {
        public string AppVersion => "2.5.5";
        public string PluginDirectory => ".";
        public string PluginsRootDirectory => ".";
        public string ConfigDirectory => Path.GetTempPath();
        public string Language { get; set; } = "zh-CN";
        public void Log(string message, LogLevel level = LogLevel.Info) { }
        public bool RegisterHotkey(string key, Action callback) => true;
        public void UnregisterHotkey(string key) { }
    }
}
