using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.ClipboardHistory;

public sealed class ClipboardHistoryPlugin : IPlugin, IPluginCommand, IPluginSettingsAction
{
    private const string OpenHotkeyId = "open-history";

    private IHostServices? _host;
    private ClipboardConfig _config = new();
    private ClipboardStore? _store;
    private ClipboardMonitor? _monitor;
    private BackgroundOcrQueue? _ocrQueue;
    private IHotkeyHandle? _hotkeyHandle;
    private Timer? _cleanupTimer;
    private ClipboardHistoryWindow? _window;
    private IgnoredAppsWindow? _ignoredAppsWindow;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "SnapFind.Plugin.ClipboardHistory",
        Name = "剪贴板历史",
        NameEn = "Clipboard History",
        Version = "1.0.0",
        ApiVersion = 3,
        Author = "SnapFind Community",
        Description = "纯本地剪贴板历史工具：记录文本、富文本、图片、链接与文件，支持按需图片 OCR、自动粘贴及应用黑名单过滤。",
        DescriptionEn = "Offline clipboard history manager for text, rich text, images, links, and files, featuring on-demand OCR, auto-paste, and app exclusions.",
        HasHotkey = true,
        HotkeysInSettings = true,
        DefaultHotkey = ClipboardConfig.DefaultHotkey,
        Entry = "SnapFind.Plugin.ClipboardHistory.dll",
        EntryType = "SnapFind.Plugin.ClipboardHistory.ClipboardHistoryPlugin",
        Permissions = new List<string>
        {
            PluginPermissions.Hotkey,
            PluginPermissions.Clipboard,
            PluginPermissions.Config,
            PluginPermissions.Ui,
            PluginPermissions.Notifications,
            PluginPermissions.Ocr
        }
    };

    public string Id => "SnapFind.Plugin.ClipboardHistory.open";
    public string DisplayName => L("打开剪贴板历史", "Open Clipboard History");

    public IReadOnlyList<PluginHotkeyBinding> GetHotkeys() =>
        _host?.GetRegisteredHotkeys() ?? Array.Empty<PluginHotkeyBinding>();

    public bool TryRebindHotkey(string id, string gesture)
    {
        if (!string.Equals(id, OpenHotkeyId, StringComparison.OrdinalIgnoreCase)) return false;
        return _hotkeyHandle?.TryRebind(gesture) ?? false;
    }

    public Task InitializeAsync(IHostServices host)
    {
        _host = host;
        SyncSettings();
        _store = new ClipboardStore(host.PluginDataDirectory);
        _ocrQueue = new BackgroundOcrQueue(host, _store);
        _monitor = new ClipboardMonitor(() =>
        {
            SyncSettings();
            return _config;
        }, OnClipboardCaptured);
        return Task.CompletedTask;
    }

    public Task ActivateAsync()
    {
        if (_host == null || _store == null || _monitor == null) return Task.CompletedTask;

        SyncSettings();
        if (_config.AutoCleanup)
        {
            _store.CleanupExpired(_config.RetentionDays, _config.MaxItems);
        }

        _host.RunOnUiThread(() => _monitor.Start());

        string gesture = _host.GetSetting<string>(OpenHotkeyId) ?? ClipboardConfig.DefaultHotkey;
        _hotkeyHandle = _host.RegisterHotkeyEx(OpenHotkeyId, gesture, () => _host.RunOnUiThread(ToggleWindow));

        _cleanupTimer = new Timer(_ =>
        {
            SyncSettings();
            if (_config.AutoCleanup)
            {
                _store?.CleanupExpired(_config.RetentionDays, _config.MaxItems);
            }
        }, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));

        return Task.CompletedTask;
    }

    public Task DeactivateAsync()
    {
        _cleanupTimer?.Dispose();
        _cleanupTimer = null;

        _hotkeyHandle?.Dispose();
        _hotkeyHandle = null;

        _host?.RunOnUiThread(() =>
        {
            _monitor?.Stop();
            _ignoredAppsWindow?.Close();
            _ignoredAppsWindow = null;
            _window?.Close();
            _window = null;
        });

        return Task.CompletedTask;
    }

    public Task ExecuteAsync(PluginCommandContext context)
    {
        _host?.RunOnUiThread(ToggleWindow);
        return Task.CompletedTask;
    }

    public void ExecuteSettingsAction(string actionId)
    {
        if (_store == null || _host == null) return;
        SyncSettings();

        if (string.Equals(actionId, "manage-ignored-apps", StringComparison.OrdinalIgnoreCase))
        {
            _host.RunOnUiThread(() =>
            {
                if (_ignoredAppsWindow != null)
                {
                    _ignoredAppsWindow.Activate();
                    return;
                }
                _ignoredAppsWindow = new IgnoredAppsWindow(_host);
                _ignoredAppsWindow.Closed += (_, _) => _ignoredAppsWindow = null;
                _ignoredAppsWindow.ShowDialog();
            });
        }
        else if (string.Equals(actionId, "cleanup-expired", StringComparison.OrdinalIgnoreCase))
        {
            int removed = _store.CleanupExpired(_config.RetentionDays, _config.MaxItems);
            _host.ShowNotification(
                L("剪贴板历史", "Clipboard History"),
                L($"已清理 {removed} 条过期记录（收藏项已保留）。", $"Removed {removed} expired item(s) (starred kept)."));
        }
        else if (string.Equals(actionId, "clear-unpinned", StringComparison.OrdinalIgnoreCase))
        {
            _host.RunOnUiThread(() =>
            {
                if (_store == null || _host == null) return;
                IReadOnlyList<ClipboardEntry> all = _store.Search("", null, false, null, DateRangeFilter.All);
                int pinnedCount = 0;
                foreach (ClipboardEntry item in all)
                {
                    if (item.IsPinned) pinnedCount++;
                }
                int unpinnedCount = all.Count - pinnedCount;
                if (unpinnedCount <= 0)
                {
                    _host.ShowNotification(
                        L("剪贴板历史", "Clipboard History"),
                        L("当前没有可清空的未收藏记录。", "No unstarred clipboard items to clear."));
                    return;
                }

                var dlg = new ConfirmClearDialog(
                    L("确认清空未收藏历史", "Confirm Clear History"),
                    L($"确定要永久删除 {unpinnedCount} 条未收藏记录及对应缓存图片吗？",
                      $"Permanently delete {unpinnedCount} unstarred item(s) and cached images?"),
                    L($"此操作不可撤销；已加星收藏的 {pinnedCount} 条记录将保留。",
                      $"This cannot be undone; {pinnedCount} starred item(s) will be kept."),
                    L("取消", "Cancel"),
                    L("确认清空", "Clear All"));
                dlg.ShowDialog();
                if (!dlg.Confirmed) return;

                int removed = _store.ClearUnpinned();
                _host.ShowNotification(
                    L("剪贴板历史", "Clipboard History"),
                    L($"已清空 {removed} 条未收藏记录（已保留 {pinnedCount} 条收藏）。", $"Cleared {removed} unstarred item(s) ({pinnedCount} starred kept)."));
            });
        }
    }

    public void Dispose()
    {
        _cleanupTimer?.Dispose();
        _hotkeyHandle?.Dispose();
        _ocrQueue?.Dispose();
        _monitor?.Dispose();
        _ignoredAppsWindow = null;
        _window = null;
        _host = null;
    }

    private void OnClipboardCaptured(ClipboardEntry entry, byte[]? pngBytes)
    {
        if (_store == null) return;
        SyncSettings();

        ClipboardEntry saved = _store.AddOrPromote(entry, pngBytes, _config.MaxItems);
        if (saved.Type == ClipboardItemType.Image &&
            saved.OcrStatus == ClipboardOcrStatus.Pending &&
            string.Equals(_config.OcrMode, "auto", StringComparison.OrdinalIgnoreCase))
        {
            _ocrQueue?.Enqueue(saved.Id, force: false);
        }
    }

    private void ToggleWindow()
    {
        if (_host == null || _store == null || _monitor == null || _ocrQueue == null) return;
        SyncSettings();

        if (_window != null && _window.IsVisible)
        {
            _window.HideWithAnimation();
            return;
        }

        if (_window == null)
        {
            _window = new ClipboardHistoryWindow(_host, _store, _monitor, _ocrQueue, () =>
            {
                SyncSettings();
                return _config;
            });
            _window.Closed += (_, _) => _window = null;
        }

        _window.RefreshAndShow();
    }

    private void SyncSettings()
    {
        _config = ClipboardConfig.LoadFromHost(_host);
    }

    internal static bool IsEnglish =>
        CultureInfo.CurrentUICulture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    internal static string L(string zh, string en) => IsEnglish ? en : zh;
}
