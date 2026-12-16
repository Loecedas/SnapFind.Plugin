using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnapFind.Plugin.Abstractions;
using Xunit;

namespace SnapFind.Plugin.ClipboardHistory.Tests;

public sealed class PluginTests : IDisposable
{
    private readonly string _tempDir;

    public PluginTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SnapFindClipboardTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Manifest_MatchesExpectedIdentityAndPermissions()
    {
        using var plugin = new ClipboardHistoryPlugin();
        Assert.Equal("SnapFind.Plugin.ClipboardHistory", plugin.Manifest.Id);
        Assert.Equal("1.2.10", plugin.Manifest.Version);
        Assert.Equal(3, plugin.Manifest.ApiVersion);
        Assert.Contains(PluginPermissions.Clipboard, plugin.Manifest.Permissions);
        Assert.Contains(PluginPermissions.Ocr, plugin.Manifest.Permissions);
    }

    [Fact]
    public void Config_DefaultsToOnDemandOcr()
    {
        var config = new ClipboardConfig();
        Assert.Equal("manual", config.OcrMode);
        Assert.True(config.AutoPaste);
    }

    [Fact]
    public void CleanupExpired_RemovesOldUnpinnedAndKeepsPinned()
    {
        var store = new ClipboardStore(_tempDir);
        DateTime now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

        store.AddOrPromote(new ClipboardEntry
        {
            Id = "old-unpinned",
            Type = ClipboardItemType.Text,
            PlainText = "expired note",
            ContentHash = ClipboardStore.ComputeHash("expired note"),
            CreatedUtc = now.AddDays(-10),
            IsPinned = false
        }, null, 500);

        store.AddOrPromote(new ClipboardEntry
        {
            Id = "old-pinned",
            Type = ClipboardItemType.Text,
            PlainText = "pinned forever",
            ContentHash = ClipboardStore.ComputeHash("pinned forever"),
            CreatedUtc = now.AddDays(-30),
            IsPinned = true
        }, null, 500);

        store.AddOrPromote(new ClipboardEntry
        {
            Id = "fresh-item",
            Type = ClipboardItemType.Text,
            PlainText = "recent",
            ContentHash = ClipboardStore.ComputeHash("recent"),
            CreatedUtc = now.AddDays(-2),
            IsPinned = false
        }, null, 500);

        int removed = store.CleanupExpired(retentionDays: 7, maxItems: 500, utcNowOverride: now);

        Assert.Equal(1, removed);
        Assert.Null(store.GetById("old-unpinned"));
        Assert.NotNull(store.GetById("old-pinned"));
        Assert.NotNull(store.GetById("fresh-item"));
    }

    [Fact]
    public void CleanupExpired_PrunesOrphanImageFiles()
    {
        var store = new ClipboardStore(_tempDir);
        string orphanPath = store.GetImagePath("orphan-test.png");
        File.WriteAllBytes(orphanPath, new byte[] { 1, 2, 3, 4 });

        store.CleanupExpired(retentionDays: 7, maxItems: 500);

        Assert.False(File.Exists(orphanPath));
    }

    [Fact]
    public void Search_SupportsSemanticColorAndLinkTabs()
    {
        var store = new ClipboardStore(_tempDir);
        store.AddOrPromote(new ClipboardEntry
        {
            Id = "clr-1",
            Type = ClipboardItemType.Text,
            PlainText = "#0067C0",
            ContentHash = "C1"
        }, null, 500);

        store.AddOrPromote(new ClipboardEntry
        {
            Id = "lnk-1",
            Type = ClipboardItemType.Text,
            PlainText = "https://github.com/Loecedas/SnapFind.Plugin",
            ContentHash = "L1"
        }, null, 500);

        var colors = store.Search("", null, false, null, DateRangeFilter.All, semanticTab: "color");
        Assert.Single(colors);
        Assert.Equal("clr-1", colors[0].Id);

        var links = store.Search("", null, false, null, DateRangeFilter.All, semanticTab: "link");
        Assert.Single(links);
        Assert.Equal("lnk-1", links[0].Id);
    }

    [Fact]
    public void HasAllZeroAlpha_DetectsGdiBlankAlphaBuffer()
    {
        byte[] blankAlpha = { 255, 255, 255, 0, 12, 34, 56, 0 };
        byte[] normalAlpha = { 255, 255, 255, 255, 12, 34, 56, 0 };

        Assert.True(ClipboardMonitor.HasAllZeroAlpha(blankAlpha));
        Assert.False(ClipboardMonitor.HasAllZeroAlpha(normalAlpha));
    }

    [Fact]
    public void PrivacyFilter_MatchesBothProcessAndFriendlyAppName()
    {
        var config = new ClipboardConfig
        {
            IgnoredProcessesRaw = "Bitwarden.exe, 微信, sniplite"
        };

        Assert.True(ClipboardMonitor.IsProcessIgnored("bitwarden.exe", config, "Bitwarden"));
        Assert.True(ClipboardMonitor.IsProcessIgnored("WeChat.exe", config, "微信"));
        Assert.True(ClipboardMonitor.IsProcessIgnored("sniplite_1.6.2_portable_x64.exe", config, "SnipLite"));
        Assert.False(ClipboardMonitor.IsProcessIgnored("Code.exe", config, "VS Code"));
    }

    [Fact]
    public void NormalizeOcrText_StripsLeadingIconOffsetSpaces()
    {
        string raw = "管理忽略的来源应用\r\n  管理忽略的来源应用 已屏蔽0个\n   正在运行 (13)\n\n\n   Eagle.exe  ";
        string cleaned = BackgroundOcrQueue.NormalizeOcrText(raw);
        string[] lines = cleaned.Split(new[] { Environment.NewLine }, StringSplitOptions.None);
        Assert.Equal("管理忽略的来源应用", lines[0]);
        Assert.Equal("管理忽略的来源应用 已屏蔽0个", lines[1]);
        Assert.Equal("正在运行 (13)", lines[2]);
        Assert.Equal(string.Empty, lines[3]);
        Assert.Equal("Eagle.exe", lines[4]);
    }

    [Fact]
    public void PrepareOcrPngBytes_CompositesTransparentBackgroundOntoWhite()
    {
        // 2x1 Bgra32: 左像素全透明黑 (0,0,0,0)，右像素不透明黑字 (0,0,0,255)
        byte[] pixels = { 0, 0, 0, 0, 0, 0, 0, 255 };
        byte[] rawPng = EncodePng(2, 1, PixelFormats.Bgra32, pixels);

        byte[] ocrPng = BackgroundOcrQueue.PrepareOcrPngBytes(rawPng);
        byte[] outPixels = DecodeBgr24Pixels(ocrPng, out int w, out int h, out PixelFormat outFormat);

        Assert.Equal(PixelFormats.Bgr24, outFormat);
        Assert.Equal(2, w);
        Assert.Equal(1, h);
        // 左像素（透明背景）合成为纯白
        Assert.Equal(255, outPixels[0]);
        Assert.Equal(255, outPixels[1]);
        Assert.Equal(255, outPixels[2]);
        // 右像素（黑字）保持黑色
        Assert.Equal(0, outPixels[3]);
        Assert.Equal(0, outPixels[4]);
        Assert.Equal(0, outPixels[5]);
    }

    [Fact]
    public void PrepareOcrPngBytes_PreservesRgbWhenAllAlphaZero()
    {
        // 2x1 Bgra32 全零 Alpha（GDI 写入的虚假透明 PNG）：左像素 (10,20,30,0)，右像素 (255,255,255,0)
        byte[] pixels = { 10, 20, 30, 0, 255, 255, 255, 0 };
        byte[] rawPng = EncodePng(2, 1, PixelFormats.Bgra32, pixels);

        byte[] ocrPng = BackgroundOcrQueue.PrepareOcrPngBytes(rawPng);
        byte[] outPixels = DecodeBgr24Pixels(ocrPng, out int w, out int h, out PixelFormat outFormat);

        Assert.Equal(PixelFormats.Bgr24, outFormat);
        Assert.Equal(2, w);
        Assert.Equal(1, h);
        Assert.Equal(10, outPixels[0]);
        Assert.Equal(20, outPixels[1]);
        Assert.Equal(30, outPixels[2]);
        Assert.Equal(255, outPixels[3]);
        Assert.Equal(255, outPixels[4]);
        Assert.Equal(255, outPixels[5]);
    }

    [Fact]
    public void PrepareOcrPngBytes_ConvertsBgr32ToBgr24()
    {
        // 2x1 Bgr32（第 4 字节为 0，模拟 ClipboardMonitor 保存的不透明图）
        byte[] pixels = { 15, 25, 35, 0, 200, 210, 220, 0 };
        byte[] rawPng = EncodePng(2, 1, PixelFormats.Bgr32, pixels);

        byte[] ocrPng = BackgroundOcrQueue.PrepareOcrPngBytes(rawPng);
        byte[] outPixels = DecodeBgr24Pixels(ocrPng, out int w, out int h, out PixelFormat outFormat);

        Assert.Equal(PixelFormats.Bgr24, outFormat);
        Assert.Equal(2, w);
        Assert.Equal(1, h);
        Assert.Equal(15, outPixels[0]);
        Assert.Equal(25, outPixels[1]);
        Assert.Equal(35, outPixels[2]);
        Assert.Equal(200, outPixels[3]);
        Assert.Equal(210, outPixels[4]);
        Assert.Equal(220, outPixels[5]);
    }

    private static byte[] EncodePng(int width, int height, PixelFormat format, byte[] pixels)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[] DecodeBgr24Pixels(byte[] pngBytes, out int width, out int height, out PixelFormat format)
    {
        using var ms = new MemoryStream(pngBytes);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames[0];
        width = frame.PixelWidth;
        height = frame.PixelHeight;
        format = frame.Format;
        byte[] pixels = new byte[width * height * 3];
        frame.CopyPixels(pixels, width * 3, 0);
        return pixels;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }
}
