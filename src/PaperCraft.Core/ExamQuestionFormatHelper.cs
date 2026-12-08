using System.Globalization;
using System.Text.RegularExpressions;

namespace PaperCraft.Core;

internal sealed record ParsedOptionItem(string Label, string Body)
{
    public string FullText => string.IsNullOrEmpty(Body) ? $"{Label}．" : $"{Label}．{Body}";
}

/// <summary>
/// 试卷题干编号、分值省略规则、选项分栏对齐、以及图文表流式块构建辅助类（PDF 与 Word 共用）。
/// 对照标准中考试卷排版惯例：
/// 1) 大题标题已注明“每小题 X 分 / 每空 X 分”时，不再在每道小题号后重复标注“（X分）”；
/// 2) 四个选择题选项按实际文本宽度智能排成 4 栏一行、2×2 两行对齐或逐行悬挂缩进；
/// 3) 题干与多小问之间穿插的插图、图注、数据表格严格保持原卷顺序；
/// 4) 计算题留足作答空白，选择/填空/阅读综合题保持紧凑。
/// </summary>
internal static partial class ExamQuestionFormatHelper
{
    private static readonly Regex UniformSectionScorePattern = new(
        @"每[小]?(?:题|空)\s*\d+(?:\.\d+)?\s*分",
        RegexOptions.Compiled);

    private static readonly Regex StemContainsScorePattern = new(
        @"[（(]\s*\d+(?:\.\d+)?\s*分\s*[）)]",
        RegexOptions.Compiled);

    private static readonly Regex OptionSplitPattern = new(
        @"(?=(?:^|\s)[A-F]\s*[.．、])",
        RegexOptions.Compiled);

    private static readonly Regex SingleOptionPattern = new(
        @"^\s*([A-F])\s*[.．、]\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex DrawingTaskPattern = new(
        @"作[图出]|画[图出线]|绘制|示意图|笔画线|连线|连接(?:[^\n，。]{0,12})?(?:电路|实物|完整)|虚线框|在图[^\n。]{0,15}(?:画|标|填|连)|[○〇][^\n。]{0,8}填|方框内[^\n。]{0,8}(?:画|填)|标[出明]|打[“""']?×[”""']?|重新画|光路|力臂",
        RegexOptions.Compiled);

    public static string FormatQuestionHeadingPrefix(ParsedExamQuestion q)
    {
        var showInlineScore = q.Score > 0
            && !UniformSectionScorePattern.IsMatch(q.SectionTitle)
            && !StemContainsScorePattern.IsMatch(q.Stem);

        return showInlineScore
            ? $"{q.Id}．({q.Score:0.##}分) "
            : $"{q.Id}．";
    }

    public static IReadOnlyList<ExamContentBlock> GetOrderedContentBlocks(ParsedExamQuestion q)
    {
        if (q.ContentBlocks is { Count: > 0 })
            return q.ContentBlocks;

        var list = new List<ExamContentBlock>();
        if (!string.IsNullOrWhiteSpace(q.Stem))
            list.Add(new ExamTextBlock(q.Stem));
        if (q.EffectiveImages.Count > 0)
            list.Add(new ExamImageBlock(q.EffectiveImages));
        return list;
    }

    public static IReadOnlyList<ParsedOptionItem> ParseOptions(string? optionsText)
    {
        if (string.IsNullOrWhiteSpace(optionsText)) return [];
        var segments = OptionSplitPattern.Split(optionsText.Trim())
            .Select(s => s.Trim())
            .Where(s => s.Length > 0);

        var list = new List<ParsedOptionItem>();
        foreach (var seg in segments)
        {
            var m = SingleOptionPattern.Match(seg);
            if (m.Success)
                list.Add(new ParsedOptionItem(m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.Trim()));
            else if (list.Count > 0)
                list[^1] = list[^1] with { Body = $"{list[^1].Body} {seg}".Trim() };
        }
        return list;
    }

    public static int ChooseOptionColumns(
        IReadOnlyList<ParsedOptionItem> options,
        double availableWidthPt,
        Func<string, double> measurePt)
    {
        if (options.Count < 2) return 1;

        var maxItemW = 0d;
        foreach (var opt in options)
        {
            var w = measurePt(opt.FullText);
            if (w > maxItemW) maxItemW = w;
        }

        if (options.Count <= 4)
        {
            var col4W = availableWidthPt / options.Count;
            if (maxItemW <= col4W - 8d)
                return options.Count;
        }

        var col2W = availableWidthPt / 2d;
        if (maxItemW <= col2W - 10d)
            return 2;

        return 1;
    }

    public static double EstimateTextWidthPt(string text, double fontSizePt)
    {
        var total = 0d;
        foreach (var ch in text)
        {
            if (ch <= 0x007F)
                total += ch == ' ' ? 0.30d * fontSizePt : 0.56d * fontSizePt;
            else
                total += fontSizePt;
        }
        return total;
    }

    public static double EstimatePostQuestionGapPt(ParsedExamQuestion q, double lineHeightPt)
    {
        if (q.Kind != ParsedQuestionKind.ShortAnswer)
            return lineHeightPt * 0.45d;

        if (q.SectionTitle.Contains("计算", StringComparison.Ordinal))
            return lineHeightPt * 4.5d;

        if (q.SectionTitle.Contains("作图", StringComparison.Ordinal))
            return lineHeightPt * 1.1d;

        if (q.SectionTitle.Contains("实验", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("综合", StringComparison.Ordinal) ||
            q.Stem.Contains("____", StringComparison.Ordinal))
        {
            return lineHeightPt * 0.75d;
        }

        return lineHeightPt * 2.6d;
    }

    public static bool EndsWithProhibitedLineStart(char ch) =>
        ch is '，' or '。' or '；' or '：' or '、' or '？' or '！' or '）' or '》' or '”' or '’'
            or '%' or '℃' or 'Ω' or '·' or ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']';

    /// <summary>
    /// 判断非选择题是否需要在配套答题卡的作答框内一并印出原题附图（如作图题、画线连接电路题）。
    /// </summary>
    public static bool ShouldRenderImagesOnAnswerCard(ParsedExamQuestion q)
    {
        if (q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
            return false;

        if (q.EffectiveImages.Count == 0)
            return false;

        if (q.SectionTitle.Contains("作图", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("画图", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("绘图", StringComparison.Ordinal))
        {
            return true;
        }

        return DrawingTaskPattern.IsMatch(q.Stem);
    }
}
