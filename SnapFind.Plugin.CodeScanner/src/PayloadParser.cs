using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SnapFind.Plugin.CodeScanner;

public sealed record DecodedBarcode(string FormatName, string RawText, double SortY, double SortX);

public static class PayloadParser
{
    private static readonly string[] CircleNumbers = { "①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧", "⑨", "⑩" };

    private static readonly Regex UrlRegex = new(
        @"https?://[^\s<>""'\)\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WifiPasswordRegex = new(
        @"(?:^|\n)\s*(?:密码|Password)\s*[：:]\s*(.+)$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static string FormatResults(
        IReadOnlyList<DecodedBarcode> codes,
        bool formatStructured,
        bool addSectionHeader,
        bool isEnglish = false)
    {
        if (codes.Count == 0) return string.Empty;

        var items = codes
            .Select(c => formatStructured ? FormatSinglePayload(c.RawText, isEnglish) : c.RawText.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (items.Count == 0) return string.Empty;

        string body = items.Count == 1
            ? items[0]
            : string.Join(Environment.NewLine + Environment.NewLine, items.Select((t, i) => $"{FormatIndex(i)} {t}"));

        if (!addSectionHeader) return body;

        string header = isEnglish ? "[QR / Barcode]" : "［二维码/条码］";
        return $"{header}{Environment.NewLine}{Environment.NewLine}{body}";
    }

    private static string FormatIndex(int zeroBasedIndex) =>
        zeroBasedIndex >= 0 && zeroBasedIndex < CircleNumbers.Length
            ? CircleNumbers[zeroBasedIndex]
            : $"[{zeroBasedIndex + 1}]";

    public static string FormatSinglePayload(string raw, bool isEnglish = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();

        if (trimmed.StartsWith("WIFI:", StringComparison.OrdinalIgnoreCase))
            return ParseWifi(trimmed, isEnglish);

        if (trimmed.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
            return ParseVCard(trimmed);

        if (trimmed.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            return ParseOtpAuth(trimmed);

        return trimmed;
    }

    public static string? TryExtractFirstUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = UrlRegex.Match(text);
        return m.Success ? m.Value.TrimEnd('.', ',', ';') : null;
    }

    public static string? TryExtractWifiPassword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Contains("WIFI:", StringComparison.OrdinalIgnoreCase))
        {
            var fields = SplitWifiFields(text);
            if (fields.TryGetValue("P", out var pw) && !string.IsNullOrEmpty(pw))
                return pw;
        }
        var m = WifiPasswordRegex.Match(text);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static string ParseWifi(string raw, bool isEnglish)
    {
        var fields = SplitWifiFields(raw);
        if (!fields.TryGetValue("S", out var ssid) || string.IsNullOrEmpty(ssid))
            return raw;

        fields.TryGetValue("T", out var auth);
        fields.TryGetValue("P", out var pass);

        var sb = new StringBuilder();
        sb.Append("Wi-Fi");
        sb.AppendLine().Append(isEnglish ? "   Network: " : "   网络：").Append(ssid);
        if (!string.IsNullOrEmpty(auth))
            sb.Append(isEnglish ? "  Security: " : "　加密：").Append(auth);
        if (!string.IsNullOrEmpty(pass))
            sb.AppendLine().Append(isEnglish ? "   Password: " : "   密码：").Append(pass);
        return sb.ToString();
    }

    private static Dictionary<string, string> SplitWifiFields(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int start = raw.IndexOf("WIFI:", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return dict;

        string payload = raw[(start + 5)..];
        var sb = new StringBuilder();
        var tokens = new List<string>();
        bool escaped = false;

        foreach (char ch in payload)
        {
            if (escaped)
            {
                sb.Append(ch);
                escaped = false;
            }
            else if (ch == '\\')
            {
                escaped = true;
            }
            else if (ch == ';')
            {
                if (sb.Length > 0)
                {
                    tokens.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                sb.Append(ch);
            }
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());

        foreach (string token in tokens)
        {
            int colon = token.IndexOf(':');
            if (colon <= 0) continue;
            dict[token[..colon]] = token[(colon + 1)..];
        }
        return dict;
    }

    private static string ParseVCard(string raw)
    {
        var lines = raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var outLines = new List<string>();
        foreach (string line in lines)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string key = line[..colon].ToUpperInvariant();
            string val = line[(colon + 1)..].Trim();
            if (string.IsNullOrEmpty(val)) continue;

            if (key == "FN") outLines.Add($"姓名：{val}");
            else if (key.StartsWith("TEL")) outLines.Add($"电话：{val}");
            else if (key.StartsWith("EMAIL")) outLines.Add($"邮箱：{val}");
            else if (key == "ORG") outLines.Add($"组织：{val.Replace(';', ' ').Trim()}");
            else if (key == "TITLE") outLines.Add($"职位：{val}");
        }
        return outLines.Count > 0 ? string.Join(Environment.NewLine, outLines) : raw;
    }

    private static string ParseOtpAuth(string raw)
    {
        try
        {
            var uri = new Uri(raw);
            string label = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
            string query = uri.Query.TrimStart('?');
            string? secret = null;
            string? issuer = null;

            foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string k = pair[..eq].ToLowerInvariant();
                string v = Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (k == "secret") secret = v;
                else if (k == "issuer") issuer = v;
            }

            var sb = new StringBuilder();
            sb.Append("2FA 账号：").Append(string.IsNullOrEmpty(label) ? raw : label);
            if (!string.IsNullOrEmpty(issuer)) sb.AppendLine().Append("发行方：").Append(issuer);
            if (!string.IsNullOrEmpty(secret)) sb.AppendLine().Append("密钥：").Append(secret);
            return sb.ToString();
        }
        catch
        {
            return raw;
        }
    }
}
