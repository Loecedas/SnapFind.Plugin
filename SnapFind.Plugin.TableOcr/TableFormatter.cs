using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

namespace SnapFind.Plugin.TableOcr;

/// <summary>将二维表格矩阵转换为 TSV、HTML 表格片段（CF_HTML）、CSV、Markdown 与纯文本。</summary>
public static class TableFormatter
{
    public static string ToTsv(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0) return "";
        return string.Join("\r\n", rows.Select(r =>
            string.Join("\t", r.Select(SanitizeInline))));
    }

    public static string ToCsv(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0) return "";
        return string.Join("\r\n", rows.Select(r =>
            string.Join(",", r.Select(EscapeCsvCell))));
    }

    public static string ToMarkdown(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0) return "";
        int cols = Math.Max(1, rows.Max(r => r.Count));
        var sb = new StringBuilder();

        AppendMarkdownRow(sb, rows[0], cols);
        sb.Append("| ");
        sb.Append(string.Join(" | ", Enumerable.Repeat("---", cols)));
        sb.AppendLine(" |");

        for (int i = 1; i < rows.Count; i++)
        {
            AppendMarkdownRow(sb, rows[i], cols);
        }
        return sb.ToString().TrimEnd();
    }

    public static string ToPlainText(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0) return "";
        return string.Join(Environment.NewLine, rows.Select(r =>
            string.Join("  ", r.Select(SanitizeInline))));
    }

    /// <summary>生成仅包含 <c>&lt;table&gt;</c> 的 HTML 片段，供宿主 <c>SetClipboardTableAsync</c> 封装为 CF_HTML。</summary>
    public static string ToHtmlFragment(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0) return "<table></table>";

        var sb = new StringBuilder();
        sb.Append("<table style=\"border-collapse:collapse;font-family:'Microsoft YaHei UI',Segoe UI,sans-serif;font-size:13px;\">");
        for (int r = 0; r < rows.Count; r++)
        {
            bool isHeader = r == 0;
            sb.Append("<tr>");
            foreach (string cell in rows[r])
            {
                string tag = isHeader ? "th" : "td";
                string bg = isHeader ? "background:#F1F5F9;font-weight:600;" : "";
                string encoded = WebUtility.HtmlEncode(SanitizeInline(cell));
                if (encoded.Length == 0) encoded = "&nbsp;";
                sb.Append($"<{tag} style=\"border:1px solid #CBD5E1;padding:6px 10px;text-align:left;{bg}\">{encoded}</{tag}>");
            }
            sb.Append("</tr>");
        }
        sb.Append("</table>");
        return sb.ToString();
    }

    private static void AppendMarkdownRow(StringBuilder sb, IReadOnlyList<string> row, int cols)
    {
        sb.Append("| ");
        for (int c = 0; c < cols; c++)
        {
            if (c > 0) sb.Append(" | ");
            string cell = c < row.Count ? SanitizeInline(row[c]).Replace("|", "\\|") : "";
            sb.Append(cell);
        }
        sb.AppendLine(" |");
    }

    private static string EscapeCsvCell(string cell)
    {
        string value = cell ?? "";
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }

    private static string SanitizeInline(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
    }
}
