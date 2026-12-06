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
        Assert.Equal("1.1.1", plugin.Manifest.Version);

        await plugin.InitializeAsync(host);
        Assert.True(SnapStudioPlugin.IsEnglish);
        Assert.Equal("Saved", SnapStudioPlugin.L("已保存", "Saved"));

        host.Language = "zh-CN";
        Assert.False(SnapStudioPlugin.IsEnglish);
        Assert.Equal("已保存", SnapStudioPlugin.L("已保存", "Saved"));

        var cmds = System.Linq.Enumerable.ToList(plugin.GetCommands());
        Assert.Equal(2, cmds.Count);
        Assert.Equal("snapstudio.recent-captures", cmds[0].Id);
        Assert.Equal("最近截图", cmds[0].DisplayName);
        Assert.Equal("snapstudio.collage", cmds[1].Id);
        Assert.Equal("拼图工坊", cmds[1].DisplayName);

        host.Language = "en-US";
        Assert.Equal("Recent Captures", cmds[0].DisplayName);
        Assert.Equal("Collage Studio", cmds[1].DisplayName);
    }

    [Fact]
    public void ConfigNormalization_And_ImageQualityPresets_Work()
    {
        Assert.Equal("lossless", SnapStudioConfig.NormalizeImageQuality("unknown"));
        Assert.Equal("high", SnapStudioConfig.NormalizeImageQuality("HIGH"));
        Assert.Equal("medium", SnapStudioConfig.NormalizeImageQuality("medium"));
        Assert.Equal("low", SnapStudioConfig.NormalizeImageQuality("low"));

        Assert.Equal("mp4", SnapStudioConfig.NormalizeVideoFormat("avi"));
        Assert.Equal("mp3", SnapStudioConfig.NormalizeVideoFormat("MP3"));
        Assert.Equal("gif", SnapStudioConfig.NormalizeVideoFormat("GIF"));

        Assert.Equal("high", SnapStudioConfig.NormalizeVideoQuality("invalid"));
        Assert.Equal("medium", SnapStudioConfig.NormalizeVideoQuality("medium"));
        Assert.Equal("low", SnapStudioConfig.NormalizeVideoQuality("low"));

        Assert.Equal(95, ImageExportHelper.GetJpegQuality("high"));
        Assert.Equal(85, ImageExportHelper.GetJpegQuality("medium"));
        Assert.Equal(70, ImageExportHelper.GetJpegQuality("low"));
    }

    [Fact]
    public void CollageTemplateCatalog_ComputesValidSlotRects()
    {
        Assert.Equal(8, CollageTemplateCatalog.All.Count);
        foreach (var tpl in CollageTemplateCatalog.All)
        {
            Assert.True(tpl.Slots.Count >= 2);
            foreach (var slot in tpl.Slots)
            {
                var rect = CollageTemplateCatalog.ComputeSlotPixelRect(slot, 1600, 1200, 20, 12);
                Assert.True(rect.Width > 0);
                Assert.True(rect.Height > 0);
                Assert.True(rect.Right <= 1600);
                Assert.True(rect.Bottom <= 1200);
            }
        }

        // 验证从 4 宫格切换到 2 宫格时，第 3/4 格图片自动前移到前 2 格空格中
        var imgs = new List<object?> { null, "img2", "img3", null };
        var tfs = new List<CollageSlotTransform>
        {
            new(),
            new(0.2, 0.0, 1.0),
            new(-0.4, 0.5, 1.5),
            new()
        };
        CollageTemplateCatalog.CompactOverflowSlots(imgs, tfs, 2);
        Assert.Equal("img3", imgs[0]);
        Assert.Equal("img2", imgs[1]);
        Assert.Null(imgs[2]);
        Assert.Equal(-0.4, tfs[0].OffsetX);
    }

    [Fact]
    public void RecordingProfile_And_GifLoopInjection_Work()
    {
        var mp4High = RecordingProfile.Create("mp4", "high");
        Assert.Equal(30, mp4High.TargetFps);
        Assert.Equal(1.0, mp4High.ScaleFactor);

        var gifLow = RecordingProfile.Create("gif", "low");
        Assert.Equal(6, gifLow.TargetFps);
        Assert.Equal(0.5, gifLow.ScaleFactor);

        // 构造最小 GIF 头 + GCE
        byte[] fakeGif = new byte[]
        {
            (byte)'G',(byte)'I',(byte)'F',(byte)'8',(byte)'9',(byte)'a',
            1,0,1,0,0,0,0,
            0x21, 0xF9, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x3B
        };
        byte[] patched = ScreenRecorderSession.InjectGifLoopAndDelay(fakeGif, 10);
        Assert.Contains((byte)'N', patched);
        Assert.Contains((byte)'E', patched);
        Assert.Contains((byte)'T', patched);

        // 验证垂直翻转：2x3 BGRA 图像第 0 行与第 2 行互换
        byte[] img = new byte[2 * 3 * 4];
        img[0] = 11; // row 0
        img[8] = 22; // row 1
        img[16] = 33; // row 2
        ScreenRecorderSession.FlipVerticalInPlace(img, 2, 3);
        Assert.Equal(33, img[0]);
        Assert.Equal(22, img[8]);
        Assert.Equal(11, img[16]);
    }

    [Fact]
    public void CollageWindow_CanInstantiate_OnStaThread()
    {
        Exception? caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var win = new CollageWindow(new SnapStudioConfig(), _ => { }, (_, _, _, _, _) => { });
                win.Close();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(caught);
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
