using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnapFind.Plugin.Abstractions;
using Xunit;

namespace SnapFind.Plugin.CodeScanner.Tests;

public class CodeScannerTests
{
    private static byte[] EncodePng(BitmapSource bmp)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static byte[] CreateDarkInvertedQrPng(string content, int size = 240)
    {
        BitmapSource src = BarcodeEncodeEngine.GenerateQrCodeBitmap(content, size);
        int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
        byte[] px = new byte[stride * h];
        src.CopyPixels(px, stride, 0);
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = (byte)(255 - px[i]);
            px[i + 1] = (byte)(255 - px[i + 1]);
            px[i + 2] = (byte)(255 - px[i + 2]);
        }
        var inv = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        return EncodePng(inv);
    }

    [Fact]
    public async Task PureNumericQr_ReturnsHandledCleanDigits()
    {
        var host = new FakeHostServices();
        using var plugin = new CodeScannerPlugin();
        await plugin.InitializeAsync(host);

        byte[] png = EncodePng(BarcodeEncodeEngine.GenerateQrCodeBitmap("1234567890", 240));
        OcrPreProcessResult? res = await plugin.TryProcessAsync(new OcrEngineRequest { PngImage = png });

        Assert.NotNull(res);
        Assert.True(res!.Handled);
        Assert.Equal("1234567890", res.Text);
    }

    [Fact]
    public async Task PureUrlQr_ReturnsHandledCleanUrl()
    {
        var host = new FakeHostServices();
        using var plugin = new CodeScannerPlugin();
        await plugin.InitializeAsync(host);

        const string url = "https://meeting.example.com/j/8821374";
        byte[] png = EncodePng(BarcodeEncodeEngine.GenerateQrCodeBitmap(url, 260));
        OcrPreProcessResult? res = await plugin.TryProcessAsync(new OcrEngineRequest { PngImage = png });

        Assert.NotNull(res);
        Assert.True(res!.Handled);
        Assert.Equal(url, res.Text);
    }

    [Fact]
    public async Task BlankImageWithoutCode_ReturnsNullToFallBackToOcr()
    {
        var host = new FakeHostServices();
        using var plugin = new CodeScannerPlugin();
        await plugin.InitializeAsync(host);

        byte[] blank = new byte[100 * 100 * 4];
        for (int i = 0; i < blank.Length; i++) blank[i] = 255;
        byte[] png = EncodePng(BitmapSource.Create(100, 100, 96, 96, PixelFormats.Bgra32, null, blank, 400));

        OcrPreProcessResult? res = await plugin.TryProcessAsync(new OcrEngineRequest { PngImage = png });
        Assert.Null(res);
    }

    [Fact]
    public void DarkInvertedQr_WithEnhancement_DecodesSuccessfully()
    {
        byte[] darkPng = CreateDarkInvertedQrPng("DARK-MODE-CODE");
        var codes = BarcodeDecodeEngine.DecodePng(darkPng, enableEnhancement: true, CancellationToken.None);

        Assert.Single(codes);
        Assert.Equal("DARK-MODE-CODE", codes[0].RawText);
    }

    [Fact]
    public void FormatResults_MultiCodeAndWifi_MatchesPreviewDraft()
    {
        var codes = new List<DecodedBarcode>
        {
            new("QR_CODE", "WIFI:T:WPA2;S:CoffeeLab-5G;P:latte2024;;", 10, 10),
            new("QR_CODE", "https://shop.example.com/menu", 10, 200)
        };

        string formatted = PayloadParser.FormatResults(codes, formatStructured: true, addSectionHeader: true);

        Assert.StartsWith("［二维码/条码］\r\n\r\n① Wi-Fi", formatted);
        Assert.Contains("   网络：CoffeeLab-5G\u3000 加密：WPA2", formatted);
        Assert.Contains("   密码：latte2024", formatted);
        Assert.Contains("② https://shop.example.com/menu", formatted);
    }

    [Fact]
    public async Task EnglishActionLocalization_AndQrPinWindowConstruction_WorkWithoutXaml()
    {
        var host = new FakeHostServices { Language = "en-US" };
        using var plugin = new CodeScannerPlugin();
        await plugin.InitializeAsync(host);

        var actions = new List<IResultAction>(plugin.GetResultActions());
        Assert.Single(actions);
        Assert.Equal("Generate QR", actions[0].DisplayName);

        // 在 STA 线程验证纯 C# QrPinWindow 构造与超长文本编码兜底，不依赖 BAML 资源
        Exception? uiError = null;
        var thread = new Thread(() =>
        {
            try
            {
                string longText = new string('A', 2500);
                var win = new QrPinWindow(longText, "H", isEnglish: true);
                Assert.Equal("Pinned QR", win.Title);
                win.Close();
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(uiError);
    }

    private sealed class FakeHostServices : IHostServices
    {
        private readonly Dictionary<string, object?> _settings = new(StringComparer.OrdinalIgnoreCase);

        public string AppVersion => "2.5.5";
        public string PluginDirectory => ".";
        public string PluginsRootDirectory => ".";
        public string ConfigDirectory => ".";
        public string Language { get; set; } = "zh-CN";
        public IHostCommands? Commands => null;

        public void Log(string message, LogLevel level = LogLevel.Info) { }
        public bool RegisterHotkey(string key, Action callback) => true;
        public void UnregisterHotkey(string key) { }
        public void RunOnUiThread(Action action) => action();
        public void OpenUrl(string url) { }
        public void ShowNotification(string title, string message) { }
        public bool SetClipboardText(string text) => true;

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
    }
}
