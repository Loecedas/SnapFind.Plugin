using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using SnapFind.Plugin.Abstractions;

namespace __PLUGIN_ID__;

public sealed class __CLASS_NAME__ : IPlugin, IPluginCommand
{
    private IHostServices? _host;
    private bool _enabled = true;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "__PLUGIN_ID__",
        Name = "__NAME_ZH__",
        NameEn = "__NAME_EN__",
        Version = "1.0.0",
        ApiVersion = 3,
        Author = "SnapFind Community",
        Description = "__DESC_ZH__",
        DescriptionEn = "__DESC_EN__",
        Entry = "__PLUGIN_ID__.dll",
        EntryType = "__PLUGIN_ID__.__CLASS_NAME__",
        Permissions = new List<string> { PluginPermissions.Clipboard, PluginPermissions.Config }
    };

    public string Id => "__PLUGIN_ID__.run";
    public string DisplayName => L("__NAME_ZH__", "__NAME_EN__");

    public Task InitializeAsync(IHostServices host)
    {
        _host = host;
        SyncSettings();
        return Task.CompletedTask;
    }

    public Task ActivateAsync()
    {
        SyncSettings();
        return Task.CompletedTask;
    }

    public Task DeactivateAsync() => Task.CompletedTask;

    public Task ExecuteAsync(PluginCommandContext context)
    {
        SyncSettings();
        if (!_enabled || _host == null) return Task.CompletedTask;

        _host.ShowNotification(
            L("__NAME_ZH__", "__NAME_EN__"),
            L("插件命令已执行。", "Plugin command executed."));
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _host = null;
    }

    internal static bool IsEnglish =>
        CultureInfo.CurrentUICulture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    internal static string L(string zh, string en) => IsEnglish ? en : zh;

    private void SyncSettings()
    {
        string? raw = _host?.GetSetting<string>("enabled");
        _enabled = !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
    }
}
