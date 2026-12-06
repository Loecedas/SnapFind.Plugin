using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SnapFind.Plugin.SnapStudio;

public sealed class SnapStudioConfig
{
    public const string FileName = "snapstudio_config.json";

    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true
    };

    public string HotkeyModifiers { get; set; } = "Control,Shift";
    public string HotkeyKey { get; set; } = "A";
    public string DefaultSaveDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public bool SmartHoverDetectionEnabled { get; set; } = true;
    public int DefaultMosaicBlockSize { get; set; } = 12;
    public int DefaultGaussianRadius { get; set; } = 10;
    public string DefaultSolidBlockColor { get; set; } = "#0F172A";
    public bool SolidBlockLightBorder { get; set; } = true;
    public string DefaultStrokeColor { get; set; } = "#FF3B30";
    public double DefaultStrokeThickness { get; set; } = 3.0;
    public bool AlwaysShowMagnifier { get; set; } = false;
    public bool AutoCopyOnDoubleClick { get; set; } = true;
    public bool PreferPrintWindowCapture { get; set; } = true;
    public bool EnableTabWindowPicker { get; set; } = true;
    public bool EnableUiElementDetection { get; set; } = true;
    public string ImageQualityPreset { get; set; } = "lossless";
    public string VideoFormat { get; set; } = "mp4";
    public string VideoQualityPreset { get; set; } = "high";
    public bool RecordSystemAudio { get; set; } = true;

    public static SnapStudioConfig Load(string? configDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(configDir))
            {
                string path = Path.Combine(configDir, FileName);
                if (File.Exists(path))
                {
                    var cfg = JsonSerializer.Deserialize<SnapStudioConfig>(File.ReadAllText(path, Encoding.UTF8), ReadOpts);
                    if (cfg != null)
                    {
                        if (string.IsNullOrWhiteSpace(cfg.HotkeyKey)) cfg.HotkeyKey = "A";
                        if (string.IsNullOrWhiteSpace(cfg.DefaultSaveDirectory))
                            cfg.DefaultSaveDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                        cfg.DefaultMosaicBlockSize = Math.Clamp(cfg.DefaultMosaicBlockSize, 4, 48);
                        cfg.DefaultGaussianRadius = Math.Clamp(cfg.DefaultGaussianRadius, 2, 30);
                        if (string.IsNullOrWhiteSpace(cfg.DefaultSolidBlockColor))
                            cfg.DefaultSolidBlockColor = "#0F172A";
                        cfg.ImageQualityPreset = NormalizeImageQuality(cfg.ImageQualityPreset);
                        cfg.VideoFormat = NormalizeVideoFormat(cfg.VideoFormat);
                        cfg.VideoQualityPreset = NormalizeVideoQuality(cfg.VideoQualityPreset);
                        return cfg;
                    }
                }
            }
        }
        catch { }

        return new SnapStudioConfig();
    }

    public void Save(string? configDir)
    {
        if (string.IsNullOrWhiteSpace(configDir)) return;
        try
        {
            Directory.CreateDirectory(configDir);
            string path = Path.Combine(configDir, FileName);
            File.WriteAllText(path, JsonSerializer.Serialize(this, WriteOpts), new UTF8Encoding(false));
        }
        catch { }
    }

    public static string NormalizeImageQuality(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "high" => "high",
            "medium" => "medium",
            "low" => "low",
            _ => "lossless"
        };

    public static string NormalizeVideoFormat(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "mp3" => "mp3",
            "gif" => "gif",
            _ => "mp4"
        };

    public static string NormalizeVideoQuality(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "medium" => "medium",
            "low" => "low",
            _ => "high"
        };
}
