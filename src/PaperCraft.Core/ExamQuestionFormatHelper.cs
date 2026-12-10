using System.Globalization;
using System.Text.RegularExpressions;

namespace PaperCraft.Core;

public sealed record ParsedOptionItem(string Label, string Body)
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
public static partial class ExamQuestionFormatHelper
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
        @"作[图出]|(?<!未)画(?:图|出|线)|(?<!已)绘制(?!的)|(?:请用|画出|作出)[^\n，。]{0,6}示意图|力的示意图[^\n，。]{0,12}表示|笔画线|连线|连接完整|连成完整|(?:请|将)[^\n，。]{0,14}(?:实物|电路)[^\n，。]{0,8}连(?:接|成)完整|请(?:用[^\n，。]{0,10})?连接[^\n，。]{0,10}(?:电路|实物)|虚线框[内中]?[^\n，。]{0,8}(?:画|填|补)|在图[^\n。]{0,15}(?:画|标|填|连)|[○〇][^\n。]{0,8}填|方框[内中]?[^\n。]{0,8}(?:画|填)|(?:请|并)标[出明]|标出[^\n，。]{0,12}(?:极|方向|力|正负|位置|点|名称|电流|磁场|N|S)|打[“""']?×[”""']?|重新画|(?:画出|作出|补全|完成)[^\n，。]{0,6}(?:光路|力臂)",
        RegexOptions.Compiled);

    private static readonly Regex LeadingChineseSectionNumberPattern = new(
        @"^\s*[一二三四五六七八九十百]+\s*[、.．]\s*",
        RegexOptions.Compiled);

    private static readonly Regex TrailingSectionNotePattern = new(
        @"\s*[（(][^（）()]*[）)]\s*$",
        RegexOptions.Compiled);

    private static readonly Regex EmptyChoiceParenPattern = new(
        @"[（(][\s\u00A0\u3000]*[）)]",
        RegexOptions.Compiled);

    private static readonly Regex JudgmentCuePattern = new(
        @"判断(?:下列|正误|对错)|正确(?:的)?(?:画|打)[“""']?[√✓]|错误(?:的)?(?:画|打)[“""']?[×✗]",
        RegexOptions.Compiled);

    private static readonly Regex EssayCuePattern = new(
        @"作文|写作|半命题|材料作文|写一篇|不少于\s*\d{3,4}\s*字",
        RegexOptions.Compiled);

    private static readonly Regex EnglishEssayCuePattern = new(
        @"英语作文|书面表达|英文写作|writing|write\s+(?:a|an)\s+|about\s+\d{2,3}\s+words|\d{2,3}\s*词左右|Dear\s+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EssayWordCountPattern = new(
        @"(?:不少于|至少|约|在)\s*(\d{3,4})\s*字|(\d{3,4})\s*字(?:左右|以上|以内)",
        RegexOptions.Compiled);

    private static readonly Regex BlankSlotPattern = new(
        @"_{2,}|（\s{2,}）|\(\s{2,}\)",
        RegexOptions.Compiled);

    private static readonly Regex TrailingUnitPattern = new(
        @"^\s*(cm|mm|m³|m²|m/s|km/h|kg|℃|°C|Ω|kΩ|mV|mA|kW|kJ|Pa|Hz|min|%|°|[gVmAWJNs](?![A-Za-z])|元|人|个|次|本|条|只|辆|米|厘米|千米|克|千克|秒|分|小时|度)",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpaceSplitPattern = new(
        @"\s{2,}|\t+",
        RegexOptions.Compiled);

    private static readonly Regex FigureLabelBoundaryPattern = new(
        @"(?=(?:第\s*\d+\s*题)?图\s*[甲乙丙丁\dA-Za-z])",
        RegexOptions.Compiled);

    private static readonly Regex AtomicWrapTokenPattern = new(
        @"[（(]\s*\d+(?:\.\d+)?\s*分\s*[）)]|[（(][\s\u00A0\u3000]*[）)]|\d+(?:\.\d+)?(?:\s*(?:cm|mm|m³|m²|m/s|km/h|kg|℃|°C|Ω|kΩ|mV|mA|kW|kJ|Pa|Hz|min|%|°|[gVmAWJNs](?![A-Za-z])))|[A-Za-z0-9∥⊥△∠°±×÷=<>≤≥_+-]{2,}|.",
        RegexOptions.Compiled);

    public static string NormalizeChoiceParentheses(string text, ChoiceParenthesisStyle style)
    {
        if (string.IsNullOrEmpty(text) || style == ChoiceParenthesisStyle.Original)
            return text;

        var replacement = style switch
        {
            ChoiceParenthesisStyle.CompactFullwidth => "（\u3000）",
            ChoiceParenthesisStyle.WideFullwidth => "（\u3000\u3000\u3000）",
            _ => "（\u3000\u3000）",
        };
        return EmptyChoiceParenPattern.Replace(text, replacement);
    }

    public static string FormatStudentBlockText(ParsedExamQuestion q, string text, ChoiceParenthesisStyle parenStyle) =>
        q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice
            ? NormalizeChoiceParentheses(text, parenStyle)
            : text;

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

    public static double EstimatePostQuestionGapPt(
        ParsedExamQuestion q,
        double lineHeightPt,
        bool compactForAnswerCard = false)
    {
        if (compactForAnswerCard)
        {
            return q.Kind == ParsedQuestionKind.ShortAnswer
                ? lineHeightPt * 0.65d
                : lineHeightPt * 0.40d;
        }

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

    public static bool IsJudgmentQuestion(ParsedExamQuestion q)
    {
        if (q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
            return false;
        if (q.SectionTitle.Contains("判断", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("正误", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("对错", StringComparison.Ordinal))
        {
            return true;
        }
        return JudgmentCuePattern.IsMatch(q.Stem);
    }

    public static bool IsEnglishEssayQuestion(ParsedExamQuestion q)
    {
        if (q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice or ParsedQuestionKind.FillBlank)
            return false;
        if (IsJudgmentQuestion(q))
            return false;
        if (q.SectionTitle.Contains("英语作文", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("书面表达", StringComparison.Ordinal))
        {
            return true;
        }
        return EnglishEssayCuePattern.IsMatch(q.Stem);
    }

    public static bool IsEssayQuestion(ParsedExamQuestion q)
    {
        if (q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice or ParsedQuestionKind.FillBlank)
            return false;
        if (IsJudgmentQuestion(q))
            return false;
        if (IsEnglishEssayQuestion(q))
            return true;
        if (q.Score >= 25d)
            return true;
        if (q.SectionTitle.Contains("作文", StringComparison.Ordinal) ||
            q.SectionTitle.Contains("写作", StringComparison.Ordinal))
        {
            return true;
        }
        return EssayCuePattern.IsMatch(q.Stem);
    }

    public static int ExtractEssayTargetChars(ParsedExamQuestion q)
    {
        var m = EssayWordCountPattern.Match(q.Stem);
        if (!m.Success)
            m = EssayWordCountPattern.Match(q.SectionTitle);
        if (m.Success)
        {
            var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (int.TryParse(raw, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 200 and <= 2000)
                return parsed;
        }

        return q.Score switch
        {
            >= 50d => 800,
            >= 30d => 600,
            _ => 400,
        };
    }

    public static IReadOnlyList<(string Prefix, string Unit)> ExtractBlankPrompts(ParsedExamQuestion q, int maxBlanks)
    {
        var matches = BlankSlotPattern.Matches(q.Stem);
        if (matches.Count == 0)
            return [];

        var take = Math.Min(matches.Count, Math.Max(1, maxBlanks));
        var list = new List<(string Prefix, string Unit)>(take);
        for (var i = 0; i < take; i++)
        {
            var m = matches[i];
            var start = Math.Max(0, m.Index - 16);
            var prev = q.Stem[start..m.Index];
            var stopIdx = prev.LastIndexOfAny(['\n', '。', '；', '，', '：', '？', '?', '、', ';', ',']);
            if (stopIdx >= 0)
                prev = prev[(stopIdx + 1)..];
            prev = prev.Trim();
            if (prev.Length > 8)
                prev = prev[^8..];

            var afterStart = m.Index + m.Length;
            var after = afterStart < q.Stem.Length
                ? q.Stem[afterStart..Math.Min(q.Stem.Length, afterStart + 8)]
                : string.Empty;
            var unitMatch = TrailingUnitPattern.Match(after);
            var unit = unitMatch.Success ? unitMatch.Groups[1].Value : string.Empty;

            list.Add((prev, unit));
        }
        return list;
    }

    public static IReadOnlyList<string>? SplitFigureCaptions(string? caption, int imageCount)
    {
        if (string.IsNullOrWhiteSpace(caption) || imageCount <= 1)
            return null;

        var trimmed = caption.Trim();
        var byMultiSpace = MultiSpaceSplitPattern.Split(trimmed)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();
        if (byMultiSpace.Length == imageCount)
            return byMultiSpace;

        var byFigureLabel = FigureLabelBoundaryPattern.Split(trimmed)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();
        if (byFigureLabel.Length == imageCount)
            return byFigureLabel;

        var bySingleSpace = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (bySingleSpace.Length == imageCount && bySingleSpace.All(s => s.Length <= 6))
            return bySingleSpace;

        return null;
    }

    public static IReadOnlyList<string> TokenizeForWrap(string paragraph)
    {
        if (string.IsNullOrEmpty(paragraph))
            return [];

        var matches = AtomicWrapTokenPattern.Matches(paragraph);
        var tokens = new List<string>(matches.Count);
        foreach (Match m in matches)
            tokens.Add(m.Value);
        return tokens;
    }

    public static bool EndsWithProhibitedLineStart(char ch) =>
        ch is '，' or '。' or '；' or '：' or '、' or '？' or '！' or '）' or '》' or '”' or '’'
            or '%' or '℃' or 'Ω' or '·' or ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']';

    public static bool EndsWithProhibitedLineEnd(char ch) =>
        ch is '（' or '(' or '【' or '《' or '“' or '‘';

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

    public static bool IsDrawingSection(string? sectionTitle) =>
        !string.IsNullOrWhiteSpace(sectionTitle) &&
        (sectionTitle.Contains("作图", StringComparison.Ordinal) ||
         sectionTitle.Contains("画图", StringComparison.Ordinal) ||
         sectionTitle.Contains("绘图", StringComparison.Ordinal));

    public static bool IsExplicitNonFillSubjectiveSection(string? sectionTitle) =>
        !string.IsNullOrWhiteSpace(sectionTitle) &&
        (sectionTitle.Contains("作图", StringComparison.Ordinal) ||
         sectionTitle.Contains("画图", StringComparison.Ordinal) ||
         sectionTitle.Contains("绘图", StringComparison.Ordinal) ||
         sectionTitle.Contains("实验", StringComparison.Ordinal) ||
         sectionTitle.Contains("探究", StringComparison.Ordinal) ||
         sectionTitle.Contains("计算", StringComparison.Ordinal) ||
         sectionTitle.Contains("解答", StringComparison.Ordinal) ||
         sectionTitle.Contains("简答", StringComparison.Ordinal) ||
         sectionTitle.Contains("综合", StringComparison.Ordinal) ||
         sectionTitle.Contains("应用", StringComparison.Ordinal) ||
         sectionTitle.Contains("论述", StringComparison.Ordinal) ||
         sectionTitle.Contains("证明", StringComparison.Ordinal) ||
         sectionTitle.Contains("分析", StringComparison.Ordinal) ||
         sectionTitle.Contains("阅读", StringComparison.Ordinal) ||
         sectionTitle.Contains("作文", StringComparison.Ordinal) ||
         sectionTitle.Contains("写作", StringComparison.Ordinal) ||
         sectionTitle.Contains("书面表达", StringComparison.Ordinal) ||
         sectionTitle.Contains("问答", StringComparison.Ordinal) ||
         sectionTitle.Contains("材料", StringComparison.Ordinal));

    public static bool IsTrueFillBlankQuestion(ParsedExamQuestion q) =>
        q.Kind == ParsedQuestionKind.FillBlank &&
        !IsJudgmentQuestion(q) &&
        (q.SectionTitle.Contains("填空", StringComparison.Ordinal) ||
         !IsExplicitNonFillSubjectiveSection(q.SectionTitle));

    public static int CountBlankSlots(ParsedExamQuestion q) =>
        BlankSlotPattern.Matches(q.Stem).Count;

    /// <summary>
    /// 提取用于答题卡大题栏的简洁题型名称（剥离“四、”序号与末尾分值/要求括号）。
    /// 例如“四、作图题（共 8 分）”→“作图题”；通用占位标题“一、试题”/“一、试卷正文”回退到 <paramref name="fallback"/>。
    /// </summary>
    public static string NormalizeCardSectionHeading(string? sectionTitle, string fallback)
    {
        if (string.IsNullOrWhiteSpace(sectionTitle))
            return fallback;

        var s = LeadingChineseSectionNumberPattern.Replace(sectionTitle.Trim(), string.Empty);
        while (true)
        {
            var next = TrailingSectionNotePattern.Replace(s, string.Empty).Trim();
            if (next.Length == s.Length) break;
            s = next;
        }

        if (string.IsNullOrWhiteSpace(s) ||
            string.Equals(s, "试题", StringComparison.Ordinal) ||
            string.Equals(s, "试卷正文", StringComparison.Ordinal))
        {
            return fallback;
        }

        return s.Length > 18 ? s[..18].TrimEnd() : s;
    }
}
