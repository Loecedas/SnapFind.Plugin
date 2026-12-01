using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnapFind.Plugin.Abstractions;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;
using MessageBox = System.Windows.MessageBox;

namespace SnapFind.Plugin.SnapStudio;

public sealed class SnapStudioPlugin : IPlugin, IUiContribution
{
    private IHostServices? _host;
    private SnapStudioConfig _config = new();
    private readonly GlobalKeyboardHook _hook = new();
    private IHotkeyHandle? _hotkeyHandle;
    private CaptureOverlayWindow? _activeOverlay;
    private readonly List<PinWindow> _pinWindows = new();
    private bool _disposed;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "SnapFind.Plugin.SnapStudio",
        Name = "截图工坊",
        NameEn = "SnapStudio",
        Version = "1.0.7",
        Description = "离线截图、标注与钉屏工具：支持窗口列表无遮挡捕获、马赛克与高斯模糊智能打码、一键还原及本体 OCR 联动。",
        DescriptionEn = "Offline screenshot, annotation, and pinning studio with window capture, smart mosaic/Gaussian blur redaction, and host OCR.",
        Author = "SnapFind Community",
        ApiVersion = 1,
        Entry = "bin/SnapFind.Plugin.SnapStudio.dll",
        EntryType = "SnapFind.Plugin.SnapStudio.SnapStudioPlugin",
        HasHotkey = true,
        DefaultHotkey = "Control,Shift+A"
    };

    public string CurrentHotkeyModifiers => _config.HotkeyModifiers;
    public string CurrentHotkeyKey => _config.HotkeyKey;
    public bool HasSettingsDialog => true;

    private static Dispatcher UiDispatcher =>
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public Task InitializeAsync(IHostServices host)
    {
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
            foreach (var pin in _pinWindows.ToArray()) pin.Close();
            _pinWindows.Clear();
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
            if (host.GetSetting<bool?>("preferPrintWindowCapture") == null)
                host.SetSetting("preferPrintWindowCapture", _config.PreferPrintWindowCapture);
            if (host.GetSetting<bool?>("smartHoverDetectionEnabled") == null)
                host.SetSetting("smartHoverDetectionEnabled", _config.SmartHoverDetectionEnabled);
            if (host.GetSetting<bool?>("alwaysShowMagnifier") == null)
                host.SetSetting("alwaysShowMagnifier", _config.AlwaysShowMagnifier);
            if (host.GetSetting<bool?>("autoCopyOnDoubleClick") == null)
                host.SetSetting("autoCopyOnDoubleClick", _config.AutoCopyOnDoubleClick);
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
            _config.PreferPrintWindowCapture = _host.GetSetting<bool?>("preferPrintWindowCapture") ?? _config.PreferPrintWindowCapture;
            _config.SmartHoverDetectionEnabled = _host.GetSetting<bool?>("smartHoverDetectionEnabled") ?? _config.SmartHoverDetectionEnabled;
            _config.AlwaysShowMagnifier = _host.GetSetting<bool?>("alwaysShowMagnifier") ?? _config.AlwaysShowMagnifier;
            _config.AutoCopyOnDoubleClick = _host.GetSetting<bool?>("autoCopyOnDoubleClick") ?? _config.AutoCopyOnDoubleClick;
        }
        catch { }
    }

    private void TriggerCaptureFromHook()
    {
        UiDispatcher.BeginInvoke(new Action(StartCapture));
    }

    public void StartCapture()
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
                var overlay = new CaptureOverlayWindow(_config, _host, OnPinRequested, SaveConfig);
                overlay.Closed += (_, _) => _activeOverlay = null;
                _activeOverlay = overlay;
                overlay.Show();
                overlay.Activate();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SnapStudio] Capture failed: {ex}");
                MessageBox.Show($"截图启动失败：{ex.Message}", "截图工坊", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        });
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
        var pin = new PinWindow(image, dpiScaleX, dpiScaleY, left, top, _config.DefaultSaveDirectory);
        pin.Closed += (_, _) => _pinWindows.Remove(pin);
        _pinWindows.Add(pin);
        pin.Show();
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
