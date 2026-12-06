using System;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace SnapFind.Plugin.SnapStudio;

internal static class ImageExportHelper
{
    public static int GetFilterIndexForPreset(string? preset) =>
        SnapStudioConfig.NormalizeImageQuality(preset) switch
        {
            "high" => 2,
            "medium" => 3,
            "low" => 4,
            _ => 1
        };

    public static string GetPresetForFilterIndex(int filterIndex) => filterIndex switch
    {
        2 => "high",
        3 => "medium",
        4 => "low",
        _ => "lossless"
    };

    public static string GetDefaultExtension(string? preset) =>
        SnapStudioConfig.NormalizeImageQuality(preset) == "lossless" ? ".png" : ".jpg";

    public static int GetJpegQuality(string? preset) =>
        SnapStudioConfig.NormalizeImageQuality(preset) switch
        {
            "medium" => 85,
            "low" => 70,
            _ => 95
        };

    public static string GetPresetDisplayName(string? preset) =>
        SnapStudioConfig.NormalizeImageQuality(preset) switch
        {
            "high" => SnapStudioPlugin.L("高画质 JPG (95%)", "High JPG (95%)"),
            "medium" => SnapStudioPlugin.L("标准画质 JPG (85%)", "Medium JPG (85%)"),
            "low" => SnapStudioPlugin.L("轻量压缩 JPG (70%)", "Low JPG (70%)"),
            _ => SnapStudioPlugin.L("无损画质 PNG", "Lossless PNG")
        };

    public static bool SaveWithDialog(
        BitmapSource bitmap,
        Window owner,
        SnapStudioConfig config,
        Action<SnapStudioConfig> onConfigChanged,
        string filePrefix = "SnapStudio")
    {
        string preset = SnapStudioConfig.NormalizeImageQuality(config.ImageQualityPreset);
        string ext = GetDefaultExtension(preset);

        var dlg = new SaveFileDialog
        {
            Title = SnapStudioPlugin.L("保存图片（可选择画质与格式）", "Save Image (Select Quality & Format)"),
            Filter = SnapStudioPlugin.L(
                "无损画质 PNG (*.png)|*.png|高画质 JPEG 95% (*.jpg)|*.jpg|标准画质 JPEG 85% (*.jpg)|*.jpg|轻量压缩 JPEG 70% (*.jpg)|*.jpg|BMP 位图 (*.bmp)|*.bmp",
                "Lossless PNG (*.png)|*.png|High Quality JPEG 95% (*.jpg)|*.jpg|Medium Quality JPEG 85% (*.jpg)|*.jpg|Low Quality JPEG 70% (*.jpg)|*.jpg|BMP Image (*.bmp)|*.bmp"),
            FilterIndex = GetFilterIndexForPreset(preset),
            FileName = $"{filePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}"
        };

        string initDir = !string.IsNullOrWhiteSpace(config.DefaultSaveDirectory) && Directory.Exists(config.DefaultSaveDirectory)
            ? config.DefaultSaveDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (Directory.Exists(initDir))
            dlg.InitialDirectory = initDir;

        bool wasTopmost = owner.Topmost;
        owner.Topmost = false;
        bool? ok = dlg.ShowDialog(owner);
        owner.Topmost = wasTopmost;

        if (ok != true) return false;

        string chosenExt = Path.GetExtension(dlg.FileName).ToLowerInvariant();
        string chosenPreset = chosenExt is ".jpg" or ".jpeg"
            ? (dlg.FilterIndex is >= 2 and <= 4 ? GetPresetForFilterIndex(dlg.FilterIndex) : (preset == "lossless" ? "high" : preset))
            : "lossless";

        SaveBitmapToFile(bitmap, dlg.FileName, chosenPreset);

        if (chosenExt != ".bmp")
            config.ImageQualityPreset = chosenPreset;
        config.DefaultSaveDirectory = Path.GetDirectoryName(dlg.FileName) ?? config.DefaultSaveDirectory;
        onConfigChanged(config);
        return true;
    }

    public static void SaveBitmapToFile(BitmapSource bitmap, string filePath, string? qualityPreset)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        BitmapEncoder encoder = ext switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = GetJpegQuality(qualityPreset) },
            ".bmp" => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };

        var frozen = bitmap.IsFrozen ? bitmap : (BitmapSource)bitmap.GetAsFrozen();
        encoder.Frames.Add(BitmapFrame.Create(frozen));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }
}
