using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SnapFind.Plugin.ClipboardHistory;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ClipboardItemType
{
    Text,
    RichText,
    Image,
    Files
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ClipboardOcrStatus
{
    None,
    Pending,
    Done,
    Skipped,
    Failed
}

public enum DateRangeFilter
{
    All,
    Today,
    Yesterday,
    Last3Days,
    Last7Days
}

public sealed partial class ClipboardEntry
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"
    };

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ClipboardItemType Type { get; set; } = ClipboardItemType.Text;
    public string ContentHash { get; set; } = "";
    public string PlainText { get; set; } = "";
    public string? RtfContent { get; set; }
    public string? HtmlContent { get; set; }

    public string? ImageFileName { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public long ImageSizeBytes { get; set; }

    public string OcrText { get; set; } = "";
    public ClipboardOcrStatus OcrStatus { get; set; } = ClipboardOcrStatus.None;

    public List<string> FilePaths { get; set; } = new();

    public string SourceApp { get; set; } = "Windows";
    public string SourceProcess { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public bool IsPinned { get; set; }

    public bool IsExpired(int retentionDays, DateTime utcNow)
    {
        if (IsPinned || retentionDays <= 0) return false;
        return (utcNow - CreatedUtc) > TimeSpan.FromDays(retentionDays);
    }

    public bool IsSingleImageFile()
    {
        if (Type != ClipboardItemType.Files || FilePaths.Count != 1) return false;
        string ext = Path.GetExtension(FilePaths[0]);
        return !string.IsNullOrEmpty(ext) && ImageExtensions.Contains(ext);
    }

    public string? GetSingleImageFilePath() => IsSingleImageFile() ? FilePaths[0] : null;

    public bool IsColorHex(out string normalizedHex, out string rgbSummary)
    {
        normalizedHex = "";
        rgbSummary = "";
        if (Type is ClipboardItemType.Image or ClipboardItemType.Files) return false;
        string raw = PlainText.Trim();
        if (!HexColorRegex().IsMatch(raw)) return false;

        string hex = raw.StartsWith("#", StringComparison.Ordinal) ? raw[1..] : raw;
        if (hex.Length == 3)
        {
            hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
        }
        if (hex.Length != 6) return false;

        byte r = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte g = byte.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte b = byte.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        normalizedHex = "#" + hex.ToUpperInvariant();
        rgbSummary = $"RGB({r}, {g}, {b})";
        return true;
    }

    public bool IsHttpUrl(out string domain)
    {
        domain = "";
        if (Type is ClipboardItemType.Image or ClipboardItemType.Files) return false;
        string raw = PlainText.Trim();
        if (raw.Contains('\n') || raw.Contains(' ')) return false;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        domain = uri.Host;
        return !string.IsNullOrEmpty(domain);
    }

    public bool LooksLikeCode()
    {
        if (Type is ClipboardItemType.Image or ClipboardItemType.Files) return false;
        string raw = PlainText.Trim();
        if (raw.Length < 12) return false;
        return raw.Contains("=>") || raw.Contains("();") || raw.Contains("public ") ||
               raw.Contains("private ") || raw.Contains("const ") || raw.Contains("function ") ||
               raw.Contains("import ") || raw.Contains("[DllImport") || raw.Contains("</");
    }

    public bool NeedsDetailPreview()
    {
        if (Type != ClipboardItemType.Text) return true;
        return PlainText.Length > 56 || PlainText.Contains('\n');
    }

    [GeneratedRegex("^#?(?:[0-9A-Fa-f]{3}|[0-9A-Fa-f]{6})$")]
    private static partial Regex HexColorRegex();
}
