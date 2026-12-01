using System;
using System.Collections.Generic;
using System.Linq;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 基于宿主 OCR 文本块坐标（<see cref="OcrTextBlock"/>）的纯 C# 行列聚类与表格重建引擎。
/// 同时兼容有框线规则表、无框线对齐表与含空单元格的稀疏表格。
/// </summary>
public static class TableReconstructor
{
    public static List<List<string>> Reconstruct(IReadOnlyList<OcrTextBlock>? blocks, string? fallbackText = null)
    {
        var valid = (blocks ?? Array.Empty<OcrTextBlock>())
            .Where(b => !string.IsNullOrWhiteSpace(b.Text))
            .Select(b => new BlockItem(
                b.Text.Trim(),
                b.X,
                b.Y,
                Math.Max(1.0, b.Width),
                Math.Max(1.0, b.Height)))
            .ToList();

        if (valid.Count == 0)
        {
            return BuildFromFallbackText(fallbackText);
        }

        double medianHeight = ComputeMedian(valid.Select(b => b.Height).ToList());
        double rowThreshold = Math.Max(6.0, medianHeight * 0.55);

        // 1. 按垂直中心聚类成行
        var rows = ClusterRows(valid, rowThreshold);

        // 2. 确定全局列区间（支持居中/左对齐/右对齐以及空单元格）
        var columns = BuildColumns(rows, medianHeight);
        if (columns.Count == 0)
        {
            return BuildFromFallbackText(fallbackText);
        }

        // 3. 将每行文本块映射到对应列矩阵中
        var matrix = new List<List<string>>(rows.Count);
        foreach (var row in rows)
        {
            var cells = new List<string>(columns.Count);
            for (int c = 0; c < columns.Count; c++) cells.Add("");

            foreach (var item in row.Items.OrderBy(i => i.X))
            {
                int colIndex = FindBestColumn(item, columns);
                cells[colIndex] = string.IsNullOrEmpty(cells[colIndex])
                    ? item.Text
                    : $"{cells[colIndex]} {item.Text}";
            }
            matrix.Add(cells);
        }

        return NormalizeMatrix(matrix);
    }

    private static List<RowCluster> ClusterRows(List<BlockItem> items, double rowThreshold)
    {
        var sorted = items.OrderBy(i => i.CenterY).ThenBy(i => i.X).ToList();
        var clusters = new List<RowCluster>();

        foreach (var item in sorted)
        {
            RowCluster? best = null;
            double bestDist = double.MaxValue;

            foreach (var cluster in clusters)
            {
                double dist = Math.Abs(item.CenterY - cluster.AvgCenterY);
                bool verticalOverlap = HasStrongVerticalOverlap(item, cluster);
                if (dist <= rowThreshold || verticalOverlap)
                {
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = cluster;
                    }
                }
            }

            if (best == null)
            {
                clusters.Add(new RowCluster(item));
            }
            else
            {
                best.Add(item);
            }
        }

        return clusters.OrderBy(r => r.AvgCenterY).ToList();
    }

    private static bool HasStrongVerticalOverlap(BlockItem item, RowCluster cluster)
    {
        double top = Math.Max(item.Y, cluster.AvgTop);
        double bottom = Math.Min(item.Bottom, cluster.AvgBottom);
        double overlap = bottom - top;
        if (overlap <= 0) return false;
        double minH = Math.Min(item.Height, cluster.AvgHeight);
        return overlap >= minH * 0.45;
    }

    private static List<ColumnSpan> BuildColumns(List<RowCluster> rows, double medianHeight)
    {
        // 如果同一行里存在两个紧邻但明显属于不同列还是同一列？
        // 先收集所有行内块的水平区间，按水平重叠合并为列槽；对无重叠但水平中心非常接近的左/右/居中对齐块再合并。
        var allBlocks = rows.SelectMany(r => r.Items).OrderBy(b => b.X).ToList();
        if (allBlocks.Count == 0) return new List<ColumnSpan>();

        // 计算同一行内相邻块的最小间距，作为判定列分隔的参考
        var intraRowGaps = new List<double>();
        foreach (var row in rows)
        {
            var ordered = row.Items.OrderBy(i => i.X).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                double gap = ordered[i].X - ordered[i - 1].Right;
                if (gap > 0) intraRowGaps.Add(gap);
            }
        }

        // 水平合并容差：只允许极小间隔（同一单元格内的微小空隙）合并，
        // 避免把两列紧凑文本误合并成一列。
        double mergeTolerance = Math.Max(2.0, medianHeight * 0.2);

        // 先按水平投影区间合并出不重叠的列带
        var spans = new List<ColumnSpan>();
        foreach (var b in allBlocks)
        {
            // 若该块与某已有列带在同一行内已存在另一个块，则不能强行和它合并，必须保证同行不冲突
            var candidate = FindMergeableSpan(b, spans, rows, mergeTolerance);
            if (candidate == null)
            {
                spans.Add(new ColumnSpan(b));
            }
            else
            {
                candidate.Add(b);
            }
        }

        return spans.OrderBy(s => s.CenterX).ToList();
    }

    private static ColumnSpan? FindMergeableSpan(
        BlockItem block,
        List<ColumnSpan> spans,
        List<RowCluster> rows,
        double mergeTolerance)
    {
        RowCluster? ownerRow = rows.FirstOrDefault(r => r.Items.Contains(block));
        ColumnSpan? best = null;
        double bestOverlap = double.NegativeInfinity;

        foreach (var span in spans)
        {
            // 同一行内如果有其他块已经属于这个 span，则当前块必须另起一列（除非间距极小属于同一单元格）
            bool sameRowCollision = ownerRow != null &&
                ownerRow.Items.Any(other => !ReferenceEquals(other, block) && span.Items.Contains(other));

            double overlap = Math.Min(block.Right, span.Right) - Math.Max(block.X, span.Left);
            if (sameRowCollision)
            {
                // 同一行里相邻两个块：只有几乎紧贴在一起才归同一单元格
                double gap = Math.Max(block.X - span.Right, span.Left - block.Right);
                if (gap <= mergeTolerance * 0.6 && overlap > -mergeTolerance)
                {
                    if (overlap > bestOverlap) { bestOverlap = overlap; best = span; }
                }
                continue;
            }

            // 跨行对齐：只要水平投影有重叠（哪怕部分重叠，兼容左/右/居中对齐），即归入同一列
            if (overlap >= -mergeTolerance * 0.5)
            {
                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    best = span;
                }
            }
        }

        return best;
    }

    private static int FindBestColumn(BlockItem item, List<ColumnSpan> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i].Items.Contains(item)) return i;
        }

        int bestIdx = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < columns.Count; i++)
        {
            double dist = Math.Abs(item.CenterX - columns[i].CenterX);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static List<List<string>> BuildFromFallbackText(string? fallbackText)
    {
        if (string.IsNullOrWhiteSpace(fallbackText))
        {
            return new List<List<string>> { new() { "" } };
        }

        var lines = fallbackText
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var rows = new List<List<string>>();
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            string[] parts = line.Contains('\t')
                ? line.Split('\t')
                : System.Text.RegularExpressions.Regex.Split(line, @"\s{2,}");

            rows.Add(parts.Select(p => p.Trim()).ToList());
        }

        return rows.Count == 0
            ? new List<List<string>> { new() { "" } }
            : NormalizeMatrix(rows);
    }

    private static List<List<string>> NormalizeMatrix(List<List<string>> matrix)
    {
        if (matrix.Count == 0) return new List<List<string>> { new() { "" } };
        int maxCols = Math.Max(1, matrix.Max(r => r.Count));
        foreach (var row in matrix)
        {
            while (row.Count < maxCols) row.Add("");
        }
        return matrix;
    }

    private static double ComputeMedian(List<double> values)
    {
        if (values.Count == 0) return 16.0;
        values.Sort();
        int mid = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[mid - 1] + values[mid]) / 2.0
            : values[mid];
    }

    private sealed class BlockItem
    {
        public BlockItem(string text, double x, double y, double width, double height)
        {
            Text = text;
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public string Text { get; }
        public double X { get; }
        public double Y { get; }
        public double Width { get; }
        public double Height { get; }
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public double CenterX => X + Width / 2.0;
        public double CenterY => Y + Height / 2.0;
    }

    private sealed class RowCluster
    {
        public RowCluster(BlockItem first)
        {
            Items.Add(first);
            Recalculate();
        }

        public List<BlockItem> Items { get; } = new();
        public double AvgCenterY { get; private set; }
        public double AvgTop { get; private set; }
        public double AvgBottom { get; private set; }
        public double AvgHeight { get; private set; }

        public void Add(BlockItem item)
        {
            Items.Add(item);
            Recalculate();
        }

        private void Recalculate()
        {
            AvgCenterY = Items.Average(i => i.CenterY);
            AvgTop = Items.Average(i => i.Y);
            AvgBottom = Items.Average(i => i.Bottom);
            AvgHeight = Items.Average(i => i.Height);
        }
    }

    private sealed class ColumnSpan
    {
        public ColumnSpan(BlockItem first)
        {
            Items.Add(first);
            Left = first.X;
            Right = first.Right;
        }

        public List<BlockItem> Items { get; } = new();
        public double Left { get; private set; }
        public double Right { get; private set; }
        public double CenterX => (Left + Right) / 2.0;

        public void Add(BlockItem item)
        {
            Items.Add(item);
            Left = Math.Min(Left, item.X);
            Right = Math.Max(Right, item.Right);
        }
    }
}
