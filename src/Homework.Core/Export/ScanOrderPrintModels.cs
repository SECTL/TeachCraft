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

/// <summary>打印/导出纸张尺寸策略（覆盖国内学校常用试卷与办公规格）。</summary>
public enum ScanOrderPaperMode
{
    AutoMatchPage,
    A4,
    A3,
    A5,
    B4,
    B5,
    B5Iso,
    K8,
    K8Small,
    K16,
    K16Small,
    Letter,
}

/// <summary>常用纸张规格尺寸定义（单位：毫米；短边在前、长边在后）。</summary>
public static class ScanOrderPaperCatalog
{
    public static (double ShortMm, double LongMm) ResolveDimensionsMm(ScanOrderPaperMode mode) => mode switch
    {
        ScanOrderPaperMode.A3 => (297d, 420d),
        ScanOrderPaperMode.A5 => (148d, 210d),
        ScanOrderPaperMode.B4 => (257d, 364d),
        ScanOrderPaperMode.B5 => (182d, 257d),
        ScanOrderPaperMode.B5Iso => (176d, 250d),
        ScanOrderPaperMode.K8 => (270d, 390d),
        ScanOrderPaperMode.K8Small => (260d, 368d),
        ScanOrderPaperMode.K16 => (195d, 270d),
        ScanOrderPaperMode.K16Small => (184d, 260d),
        ScanOrderPaperMode.Letter => (215.9d, 279.4d),
        _ => (210d, 297d), // AutoMatchPage 与 A4 均以标准 A4 为基准
    };

    public static string Label(ScanOrderPaperMode mode) => mode switch
    {
        ScanOrderPaperMode.AutoMatchPage => "自动适配原页",
        ScanOrderPaperMode.A4 => "A4（210×297 mm）",
        ScanOrderPaperMode.A3 => "A3（297×420 mm）",
        ScanOrderPaperMode.A5 => "A5（148×210 mm）",
        ScanOrderPaperMode.B4 => "B4（257×364 mm，JIS）",
        ScanOrderPaperMode.B5 => "B5（182×257 mm，JIS）",
        ScanOrderPaperMode.B5Iso => "B5（176×250 mm，ISO）",
        ScanOrderPaperMode.K8 => "8K（270×390 mm）",
        ScanOrderPaperMode.K8Small => "8K 正度（260×368 mm）",
        ScanOrderPaperMode.K16 => "16K（195×270 mm）",
        ScanOrderPaperMode.K16Small => "16K 正度（184×260 mm）",
        ScanOrderPaperMode.Letter => "Letter（216×279 mm）",
        _ => "自动适配原页",
    };

    public static string? NameKeyword(ScanOrderPaperMode mode) => mode switch
    {
        ScanOrderPaperMode.K8 or ScanOrderPaperMode.K8Small => "8K",
        ScanOrderPaperMode.K16 or ScanOrderPaperMode.K16Small => "16K",
        ScanOrderPaperMode.B5Iso => "B5",
        _ => null,
    };
}

/// <summary>按扫描顺序打印/导出时的页面范围筛选。</summary>
public enum ScanOrderPageFilter
{
    /// <summary>全部页（原卷 + 已插入的作文评价页，适合奇数页原卷双面套打直印背面）。</summary>
    AllPages,

    /// <summary>仅原卷留痕（跳过已插入的作文评价页，适合偶数页原卷先独立套打）。</summary>
    OriginalPagesOnly,

    /// <summary>仅作文评价页（只输出已插入的作文评价页，适合空白纸独立批量打印）。</summary>
    EssayEvaluationOnly,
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
    double OffsetYMm = 0d,
    ScanOrderPageFilter PageFilter = ScanOrderPageFilter.AllPages,
    bool PadMissingEssayBacks = true);

/// <summary>按扫描顺序打印/导出的单个输出页位（真实页面或自动补齐的空白背面占位页）。</summary>
public sealed record ScanOrderPrintSlot(
    Models.HomeworkPage? Page,
    int ReferenceWidthPx,
    int ReferenceHeightPx,
    Guid? StudentId,
    bool IsAutoBlankBackPlaceholder,
    string? PlaceholderReason = null);

/// <summary>按扫描顺序打印/导出的页位对齐规划与诊断摘要。</summary>
public sealed record ScanOrderAlignmentPlan(
    IReadOnlyList<ScanOrderPrintSlot> Slots,
    int TotalPackets,
    int PacketsWithEvaluation,
    int MissingEvaluationPackets,
    int AutoPaddedBlankCount,
    int ExplicitPlaceholderCount,
    int SkippedPlaceholderCount,
    int OverflowPacketCount,
    int EvenOriginalPacketCount,
    bool HasStrayEvaluationPage,
    int UnmatchedInMultiPageCount);

/// <summary>按扫描顺序打印/导出的页位统计。</summary>
public sealed record ScanOrderJobSummary(
    int TotalPages,
    int SelectedPages,
    int MatchedPages,
    int UnmatchedPages,
    int GradedPages,
    int UngradedPages,
    int EssayEvaluationPages = 0,
    int AutoBlankBackPages = 0,
    int SkippedPlaceholderPages = 0);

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
