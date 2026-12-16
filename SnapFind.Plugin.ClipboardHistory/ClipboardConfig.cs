using System;
using System.Collections.Generic;
using System.Linq;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.ClipboardHistory;

public sealed class ClipboardConfig
{
    public const string DefaultHotkey = "Control,Shift+V";

    /// <summary>
    /// 内置静默保护的常见密码管理器进程（由 IgnoreWindowsSensitive 统一控制，不污染用户「已屏蔽」列表）。
    /// </summary>
    public static readonly string[] BuiltInPasswordManagers =
    {
        "Bitwarden.exe",
        "1Password.exe",
        "KeePass.exe",
        "KeePassXC.exe",
        "Enpass.exe",
        "Dashlane.exe"
    };

    public bool AutoPaste { get; set; } = true;
    public int RetentionDays { get; set; } = 7;
    public bool AutoCleanup { get; set; } = true;
    public int MaxItems { get; set; } = 500;
    public int MaxImageMb { get; set; } = 20;
    public string OcrMode { get; set; } = "manual"; // manual | auto | off
    public bool HoverPreview { get; set; } = false;
    public bool IgnoreWindowsSensitive { get; set; } = true;
    public string IgnoredProcessesRaw { get; set; } = "";

    public List<string> GetIgnoredTokens()
    {
        if (string.IsNullOrWhiteSpace(IgnoredProcessesRaw)) return new List<string>();
        return IgnoredProcessesRaw
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool IsSourceIgnored(string? processName, string? appDisplayName = null)
    {
        IEnumerable<string> rules = GetIgnoredTokens();
        if (IgnoreWindowsSensitive)
        {
            rules = rules.Concat(BuiltInPasswordManagers);
        }

        string proc = (processName ?? "").Trim();
        string procNoExe = proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? proc[..^4] : proc;
        string app = (appDisplayName ?? "").Trim();

        foreach (string rule in rules)
        {
            string r = rule.Trim();
            if (r.Length == 0) continue;
            string rNoExe = r.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? r[..^4] : r;

            if (proc.Length > 0 &&
                (string.Equals(proc, r, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(procNoExe, rNoExe, StringComparison.OrdinalIgnoreCase) ||
                 (rNoExe.Length >= 2 && procNoExe.Contains(rNoExe, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            if (app.Length > 0 &&
                (string.Equals(app, rNoExe, StringComparison.OrdinalIgnoreCase) ||
                 (rNoExe.Length >= 2 && app.Contains(rNoExe, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    public static void SaveIgnoredTokens(IHostServices? host, IEnumerable<string> tokens)
    {
        if (host == null) return;
        string joined = string.Join(", ",
            tokens.Select(t => t.Trim())
                  .Where(t => t.Length > 0)
                  .Distinct(StringComparer.OrdinalIgnoreCase));
        host.SetSetting("ignoredProcesses", joined);
    }

    public static ClipboardConfig LoadFromHost(IHostServices? host)
    {
        var cfg = new ClipboardConfig();
        if (host == null) return cfg;

        cfg.AutoPaste = ParseBool(host.GetSetting<string>("autoPaste"), true);
        cfg.RetentionDays = ParseInt(host.GetSetting<string>("retentionDays"), 7, 0, 3650);
        cfg.AutoCleanup = ParseBool(host.GetSetting<string>("autoCleanup"), true);
        cfg.MaxItems = ParseInt(host.GetSetting<string>("maxItems"), 500, 50, 5000);
        cfg.MaxImageMb = ParseInt(host.GetSetting<string>("maxImageMb"), 20, 1, 100);

        string? ocrMode = host.GetSetting<string>("ocrMode")?.Trim().ToLowerInvariant();
        if (ocrMode is "auto" or "manual" or "off") cfg.OcrMode = ocrMode;

        cfg.HoverPreview = ParseBool(host.GetSetting<string>("hoverPreview"), false);
        cfg.IgnoreWindowsSensitive = ParseBool(host.GetSetting<string>("ignoreWindowsSensitive"), true);

        string? ignored = host.GetSetting<string>("ignoredProcesses");
        if (ignored != null) cfg.IgnoredProcessesRaw = ignored;

        return cfg;
    }

    private static bool ParseBool(string? raw, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
        if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s == "0") return false;
        return fallback;
    }

    private static int ParseInt(string? raw, int fallback, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double d))
        {
            return Math.Clamp((int)Math.Round(d), min, max);
        }
        return fallback;
    }
}
