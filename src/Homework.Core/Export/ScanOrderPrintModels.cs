namespace Homework.Core.Export;

/// <summary>按扫描顺序打印/导出的内容形态。</summary>
public enum ScanOrderContentMode
{
    /// <summary>含原卷打印：输出原始扫描页并叠印批改留痕（未批改页保留原卷）。</summary>
    WithOriginalPage,

    /// <summary>仅留痕套打：输出白底且只画批改留痕，便于把原始纸质卷重新放进打印机套打（未批改页输出空白页占位，绝不错位）。</summary>
    MarksOnlyOverlay,
}

/// <summary>单双面打印模式。</summary>
public enum ScanOrderDuplexMode
{
    Simplex,
    LongEdge,
    ShortEdge,
}

/// <summary>打印/导出纸张尺寸策略。</summary>
public enum ScanOrderPaperMode
{
    AutoMatchPage,
    A4,
    A3,
    B5,
}

/// <summary>按扫描顺序打印参数。</summary>
public sealed record ScanOrderPrintOptions(
    string? PrinterName,
    ScanOrderContentMode ContentMode = ScanOrderContentMode.WithOriginalPage,
    ScanOrderDuplexMode Duplex = ScanOrderDuplexMode.Simplex,
    ScanOrderPaperMode PaperMode = ScanOrderPaperMode.AutoMatchPage,
    int Copies = 1,
    string? PageRangeText = null,
    double OffsetXMm = 0d,
    double OffsetYMm = 0d);

/// <summary>按扫描顺序打印/导出的页位统计。</summary>
public sealed record ScanOrderJobSummary(
    int TotalPages,
    int SelectedPages,
    int MatchedPages,
    int UnmatchedPages,
    int GradedPages,
    int UngradedPages);

/// <summary>严格解析打印页码范围（1 基，按扫描顺序升序去重）。空串或「全部」返回 1..totalPages。</summary>
public static class ScanOrderPageRangeParser
{
    public static IReadOnlyList<int> Parse(string? text, int totalPages)
    {
        if (totalPages <= 0) return [];
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0 ||
            string.Equals(trimmed, "全部", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
        {
            return Enumerable.Range(1, totalPages).ToArray();
        }

        var normalized = trimmed
            .Replace('，', ',')
            .Replace('、', ',')
            .Replace('；', ',')
            .Replace(';', ',')
            .Replace('～', '-')
            .Replace('~', '-')
            .Replace('—', '-')
            .Replace('–', '-');

        var result = new SortedSet<int>();
        var parts = normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return Enumerable.Range(1, totalPages).ToArray();

        foreach (var part in parts)
        {
            var dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (!int.TryParse(part, out var single) || single < 1 || single > totalPages)
                    throw new HomeworkException($"页码范围无效：「{part}」。请输入 1 到 {totalPages} 之间的页码（如 1-10, 12）。");
                result.Add(single);
                continue;
            }

            if (part.IndexOf('-', dash + 1) >= 0)
                throw new HomeworkException($"页码范围格式错误：「{part}」（示例：1-10, 12, 15-18）。");

            var leftText = part[..dash].Trim();
            var rightText = part[(dash + 1)..].Trim();
            if (!int.TryParse(leftText, out var start) || !int.TryParse(rightText, out var end))
                throw new HomeworkException($"页码范围格式错误：「{part}」（示例：1-10, 12, 15-18）。");
            if (start < 1 || end < 1 || start > totalPages || end > totalPages)
                throw new HomeworkException($"页码范围超出总页数（1–{totalPages}）：「{part}」。");

            if (start > end) (start, end) = (end, start);
            for (var p = start; p <= end; p++)
                result.Add(p);
        }

        if (result.Count == 0)
            throw new HomeworkException($"未解析到任何有效页码（共 {totalPages} 页）。");

        return result.ToArray();
    }
}
