using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;
using MessageBox = System.Windows.MessageBox;

[assembly: InternalsVisibleTo("SnapFind.Plugin.SnapStudio.Tests")]

namespace SnapFind.Plugin.SnapStudio;

public sealed class SnapStudioPlugin : IPlugin, IUiContribution, IPluginCommandProvider
{
    private static SnapStudioPlugin? _instance;
    private IHostServices? _host;
    private SnapStudioConfig _config = new();
    private readonly GlobalKeyboardHook _hook = new();
    private IHotkeyHandle? _hotkeyHandle;
    private CaptureOverlayWindow? _activeOverlay;
    private CaptureHistoryWindow? _historyWindow;
    private readonly List<PinWindow> _pinWindows = new();
    private System.Threading.Timer? _trimTimer;

    [System.Runtime.InteropServices.DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);
    private bool _disposed;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "SnapFind.Plugin.SnapStudio",
        Name = "截图工坊",
        NameEn = "SnapStudio",
        Version = "1.2.1",
        Description = "离线截图、多图拼图、录屏（MP4/MP3/GIF）与标注钉屏工具。",
        DescriptionEn = "Offline screenshot, collage, screen recording (MP4/MP3/GIF), annotation, and pinning studio.",
        Author = "SnapFind Community",
        ApiVersion = 2,
        Entry = "SnapFind.Plugin.SnapStudio.dll",
        EntryType = "SnapFind.Plugin.SnapStudio.SnapStudioPlugin",
        HasHotkey = true,
        DefaultHotkey = "Control,Shift+A"
    };

    public string CurrentHotkeyModifiers => _config.HotkeyModifiers;
    public string CurrentHotkeyKey => _config.HotkeyKey;
    public bool HasSettingsDialog => true;

    private static Dispatcher UiDispatcher =>
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    internal static bool IsEnglish =>
        _instance?._host?.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;

    internal static string L(string zh, string en) => IsEnglish ? en : zh;

    public Task InitializeAsync(IHostServices host)
    {
        _instance = this;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _config = SnapStudioConfig.Load(host.ConfigDirectory);
        SeedSettingsIfEmpty(host);
        SyncConfigFromHost();
        return Task.CompletedTask;
    }

    public Task ActivateAsync()
    {
        DispatchAsync(() =>
        {
            RegisterOrFallbackHotkey(_config.HotkeyModifiers, _config.HotkeyKey);
        });
        _ = Task.Run(async () =>
        {
            await Task.Delay(400).ConfigureAwait(false);
            SmartRegionDetector.WarmUp();
            _ = WindowService.EnumerateTopLevelWindows(loadIcons: false);
        });
        return Task.CompletedTask;
    }

    public Task DeactivateAsync()
    {
        DispatchAsync(() =>
        {
            _hotkeyHandle?.Dispose();
            _hotkeyHandle = null;
            _hook.Stop();
            _activeOverlay?.Close();
            _activeOverlay = null;
            _historyWindow?.Close();
            _historyWindow = null;
            foreach (var pin in _pinWindows.ToArray()) pin.Close();
            _pinWindows.Clear();
            _trimTimer?.Dispose();
            _trimTimer = null;
        });
        return Task.CompletedTask;
    }

    public bool TrySetHotkey(string modifiers, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return ApplyHotkey(modifiers, key);
    }

    public bool TryRebindHotkey(string hotkeyId, string gesture)
    {
        if (!string.Equals(hotkeyId, "default", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(gesture))
        {
            ApplyHotkey("", "");
            return true;
        }
        var (mods, key) = ParseGesture(gesture);
        return !string.IsNullOrWhiteSpace(key) && ApplyHotkey(mods, key);
    }

    public FrameworkElement? CreateOcrPanel(System.Windows.Controls.TextBox resultTextBox) => null;
    public FrameworkElement? CreateSettingsSection() => null;

    public FrameworkElement? CreateSettingsDialogContent() => null;

    public void ShowSettingsDialog() { }

    public bool ApplyHotkey(string modifiers, string key)
    {
        _config.HotkeyModifiers = modifiers;
        _config.HotkeyKey = key;
        SaveConfig(_config);
        bool ok = true;
        DispatchAsync(() => ok = RegisterOrFallbackHotkey(modifiers, key));
        return ok;
    }

    private bool RegisterOrFallbackHotkey(string modifiers, string key)
    {
        _hotkeyHandle?.Dispose();
        _hotkeyHandle = null;
        _hook.Stop();

        if (string.IsNullOrWhiteSpace(key)) return true;

        string gesture = string.IsNullOrWhiteSpace(modifiers) ? key : $"{modifiers},{key}";
        if (_host != null)
        {
            _hotkeyHandle = _host.RegisterHotkeyEx("default", gesture, TriggerCaptureFromHook);
            if (_hotkeyHandle is { IsRegistered: true }) return true;
        }
        return _hook.TryStart(modifiers, key, TriggerCaptureFromHook);
    }

    private static (string Modifiers, string Key) ParseGesture(string gesture)
    {
        var tokens = gesture.Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return ("", "");
        var mods = new List<string>();
        string key = "";
        foreach (string raw in tokens)
        {
            string lower = raw.ToLowerInvariant();
            if (lower is "ctrl" or "control") { if (!mods.Contains("Control")) mods.Add("Control"); }
            else if (lower == "alt") { if (!mods.Contains("Alt")) mods.Add("Alt"); }
            else if (lower == "shift") { if (!mods.Contains("Shift")) mods.Add("Shift"); }
            else if (lower is "win" or "windows") { if (!mods.Contains("Win")) mods.Add("Win"); }
            else key = raw;
        }
        return (string.Join(",", mods), key);
    }

    private void SaveConfig(SnapStudioConfig cfg)
    {
        _config = cfg;
        _config.Save(_host?.ConfigDirectory);
    }

    private void SeedSettingsIfEmpty(IHostServices host)
    {
        try
        {
            if (host.GetSetting<string>("default") == null)
            {
                string gesture = string.IsNullOrWhiteSpace(_config.HotkeyModifiers)
                    ? _config.HotkeyKey
                    : $"{_config.HotkeyModifiers},{_config.HotkeyKey}";
                host.SetSetting("default", gesture);
            }
            if (host.GetSetting<string>("defaultSaveDirectory") == null)
                host.SetSetting("defaultSaveDirectory", _config.DefaultSaveDirectory);
            if (host.GetSetting<bool?>("enableTabWindowPicker") == null)
                host.SetSetting("enableTabWindowPicker", _config.EnableTabWindowPicker);
            if (host.GetSetting<bool?>("enableUiElementDetection") == null)
                host.SetSetting("enableUiElementDetection", _config.EnableUiElementDetection);
            if (host.GetSetting<bool?>("preferPrintWindowCapture") == null)
                host.SetSetting("preferPrintWindowCapture", _config.PreferPrintWindowCapture);
            if (host.GetSetting<bool?>("smartHoverDetectionEnabled") == null)
                host.SetSetting("smartHoverDetectionEnabled", _config.SmartHoverDetectionEnabled);
            if (host.GetSetting<bool?>("alwaysShowMagnifier") == null)
                host.SetSetting("alwaysShowMagnifier", _config.AlwaysShowMagnifier);
            if (host.GetSetting<bool?>("autoCopyOnDoubleClick") == null)
                host.SetSetting("autoCopyOnDoubleClick", _config.AutoCopyOnDoubleClick);
            if (host.GetSetting<string>("imageQualityPreset") == null)
                host.SetSetting("imageQualityPreset", _config.ImageQualityPreset);
            if (host.GetSetting<string>("videoFormat") == null)
                host.SetSetting("videoFormat", _config.VideoFormat);
            if (host.GetSetting<string>("videoQualityPreset") == null)
                host.SetSetting("videoQualityPreset", _config.VideoQualityPreset);
            if (host.GetSetting<bool?>("recordSystemAudio") == null)
                host.SetSetting("recordSystemAudio", _config.RecordSystemAudio);
        }
        catch { }
    }

    private void SyncConfigFromHost()
    {
        if (_host == null) return;
        try
        {
            string? rawHotkey = _host.GetSetting<string>("default");
            if (!string.IsNullOrWhiteSpace(rawHotkey))
            {
                var (mods, key) = ParseGesture(rawHotkey);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    _config.HotkeyModifiers = mods;
                    _config.HotkeyKey = key;
                }
            }
            string? dir = _host.GetSetting<string>("defaultSaveDirectory");
            if (!string.IsNullOrWhiteSpace(dir)) _config.DefaultSaveDirectory = dir;
            _config.EnableTabWindowPicker = _host.GetSetting<bool?>("enableTabWindowPicker") ?? _config.EnableTabWindowPicker;
            _config.EnableUiElementDetection = _host.GetSetting<bool?>("enableUiElementDetection") ?? _config.EnableUiElementDetection;
            _config.PreferPrintWindowCapture = _host.GetSetting<bool?>("preferPrintWindowCapture") ?? _config.PreferPrintWindowCapture;
            _config.SmartHoverDetectionEnabled = _host.GetSetting<bool?>("smartHoverDetectionEnabled") ?? _config.SmartHoverDetectionEnabled;
            _config.AlwaysShowMagnifier = _host.GetSetting<bool?>("alwaysShowMagnifier") ?? _config.AlwaysShowMagnifier;
            _config.AutoCopyOnDoubleClick = _host.GetSetting<bool?>("autoCopyOnDoubleClick") ?? _config.AutoCopyOnDoubleClick;
            _config.ImageQualityPreset = SnapStudioConfig.NormalizeImageQuality(_host.GetSetting<string>("imageQualityPreset") ?? _config.ImageQualityPreset);
            _config.VideoFormat = SnapStudioConfig.NormalizeVideoFormat(_host.GetSetting<string>("videoFormat") ?? _config.VideoFormat);
            _config.VideoQualityPreset = SnapStudioConfig.NormalizeVideoQuality(_host.GetSetting<string>("videoQualityPreset") ?? _config.VideoQualityPreset);
            _config.RecordSystemAudio = _host.GetSetting<bool?>("recordSystemAudio") ?? _config.RecordSystemAudio;
        }
        catch { }
    }

    private void TriggerCaptureFromHook()
    {
        UiDispatcher.BeginInvoke(new Action(StartCapture));
    }

    public IEnumerable<IPluginCommand> GetCommands()
    {
        yield return new RecentCapturesCommand(this);
        yield return new CollageStudioCommand(this);
    }

    private void OpenCollageWindow(Window? owner = null)
    {
        DispatchAsync(() =>
        {
            SyncConfigFromHost();
            var win = new CollageWindow(_config, SaveConfig, OnPinRequested, null, _host);
            if (owner != null && owner.IsVisible) win.Owner = owner;
            win.Show();
            win.Activate();
        });
    }

    public void StartCapture() => StartCaptureInternal(null);

    private void StartCaptureInternal(CaptureHistoryEntry? initialHistory)
    {
        DispatchAsync(() =>
        {
            if (_activeOverlay != null)
            {
                _activeOverlay.Activate();
                return;
            }

            try
            {
                SyncConfigFromHost();
                var overlay = new CaptureOverlayWindow(_config, _host, OnPinRequested, SaveConfig, initialHistory);
                overlay.Closed += (_, _) =>
                {
                    _activeOverlay = null;
                    ScheduleMemoryTrim();
                };
                _activeOverlay = overlay;
                overlay.Show();
                overlay.Activate();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SnapStudio] Capture failed: {ex}");
                MessageBox.Show(
                    L($"截图启动失败：{ex.Message}", $"Failed to start capture: {ex.Message}"),
                    L("截图工坊", "SnapStudio"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        });
    }

    private void OpenHistoryWindow(Window? owner = null)
    {
        DispatchAsync(() =>
        {
            if (_historyWindow != null)
            {
                _historyWindow.RefreshList();
                _historyWindow.Activate();
                return;
            }

            var win = new CaptureHistoryWindow(
                entry => StartCaptureInternal(entry),
                PinHistoryEntry,
                StartCapture,
                owner);
            win.Closed += (_, _) =>
            {
                _historyWindow = null;
                ScheduleMemoryTrim();
            };
            _historyWindow = win;
            win.Show();
            win.Activate();
        });
    }

    private void PinHistoryEntry(CaptureHistoryEntry entry)
    {
        var source = entry.LoadFullCompositedOrSnapshotBitmap();
        if (source == null) return;
        var rendered = ImageRedactionEngine.RenderFinalImage(source, entry.SelectionPixelRect, entry.Annotations);
        double sx = 1.0, sy = 1.0;
        if (Application.Current?.MainWindow != null)
        {
            var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow);
            if (dpi.DpiScaleX > 0.1) sx = dpi.DpiScaleX;
            if (dpi.DpiScaleY > 0.1) sy = dpi.DpiScaleY;
        }
        OnPinRequested(rendered, sx, sy, null, null);
    }

    public void PinClipboardImage()
    {
        DispatchAsync(() =>
        {
            if (!Clipboard.ContainsImage())
            {
                MessageBox.Show("当前剪贴板中没有图片。", "截图工坊", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var img = Clipboard.GetImage();
            if (img != null)
            {
                double sx = 1.0, sy = 1.0;
                if (Application.Current?.MainWindow != null)
                {
                    var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow);
                    sx = dpi.DpiScaleX;
                    sy = dpi.DpiScaleY;
                }
                OnPinRequested(img, sx, sy, null, null);
            }
        });
    }

    private void OnPinRequested(BitmapSource image, double dpiScaleX, double dpiScaleY, double? left, double? top)
    {
        var pin = new PinWindow(image, dpiScaleX, dpiScaleY, left, top, _config.DefaultSaveDirectory, RecognizePinnedImageAsync);
        pin.Closed += (_, _) =>
        {
            _pinWindows.Remove(pin);
            ScheduleMemoryTrim();
        };
        _pinWindows.Add(pin);
        pin.Show();
    }

    private async Task<bool> RecognizePinnedImageAsync(BitmapSource image)
    {
        var host = _host;
        if (host == null) return false;

        var frozen = image.IsFrozen ? image : (BitmapSource)image.GetAsFrozen();
        byte[] pngBytes = await Task.Run(() =>
        {
            using var ms = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frozen));
            encoder.Save(ms);
            return ms.ToArray();
        }).ConfigureAwait(false);

        var commands = host.Commands;
        if (commands == null) return false;

        string text = await commands.RecognizeAsync(pngBytes).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
            return false;

        await commands.ShowResultAsync(text).ConfigureAwait(false);
        return true;
    }

    private void ScheduleMemoryTrim()
    {
        if (_activeOverlay != null || _historyWindow != null || _pinWindows.Count > 0)
            return;

        _trimTimer ??= new System.Threading.Timer(_ =>
        {
            try
            {
                if (_activeOverlay != null || _historyWindow != null || _pinWindows.Count > 0)
                    return;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                using var proc = Process.GetCurrentProcess();
                EmptyWorkingSet(proc.Handle);
            }
            catch { }
        }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

        _trimTimer.Change(600, System.Threading.Timeout.Infinite);
    }

    private sealed class RecentCapturesCommand : IPluginCommand
    {
        private readonly SnapStudioPlugin _plugin;

        public RecentCapturesCommand(SnapStudioPlugin plugin) => _plugin = plugin;

        public string Id => "snapstudio.recent-captures";
        public string DisplayName => L("最近截图", "Recent Captures");
        public string? Description => L("查看并恢复编辑或钉屏最近截图", "View, restore, or pin recent captures");

        public Task ExecuteAsync(PluginCommandContext context)
        {
            _plugin.OpenHistoryWindow(context.Owner);
            return Task.CompletedTask;
        }
    }

    private sealed class CollageStudioCommand : IPluginCommand
    {
        private readonly SnapStudioPlugin _plugin;

        public CollageStudioCommand(SnapStudioPlugin plugin) => _plugin = plugin;

        public string Id => "snapstudio.collage";
        public string DisplayName => L("拼图工坊", "Collage Studio");
        public string? Description => L("使用多种模板拼接多张截图或本地图片", "Combine multiple screenshots or images using layout templates");

        public Task ExecuteAsync(PluginCommandContext context)
        {
            _plugin.OpenCollageWindow(context.Owner);
            return Task.CompletedTask;
        }
    }

    private static void DispatchAsync(Action action)
    {
        var d = UiDispatcher;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hook.Dispose();
    }
}
