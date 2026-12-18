using PaperCraft.Core;
using RetryBook.Core.Models;

namespace RetryBook.Core.Sheets;

/// <summary>重练卷的生成设置。</summary>
public sealed record RetrySheetSettings(
    string Title = "错题重练卷",
    string Subtitle = "",
    double ScorePerQuestion = 5,
    bool GroupByKnowledgePoint = true,
    bool GenerateAnswerCard = false,
    ExamPaperSize PaperSize = ExamPaperSize.A4Single,
    ExamAnswerCardStyle AnswerCardStyle = ExamAnswerCardStyle.ByPaperOrder)
{
    public const double DefaultScorePerQuestion = 5;

    public RetrySheetSettings Normalized() => this with
    {
        Title = string.IsNullOrWhiteSpace(Title) ? "错题重练卷" : Title.Trim(),
        Subtitle = (Subtitle ?? string.Empty).Trim(),
        ScorePerQuestion = double.IsFinite(ScorePerQuestion) ? Math.Clamp(ScorePerQuestion, 0, 100) : DefaultScorePerQuestion,
    };
}

/// <summary>生成后的重练卷：卷面模型、答题卡开关与题目来源清单（用于导出时保护来源）。</summary>
public sealed record RetrySheet(
    ParsedExamPaper Paper,
    RetrySheetSettings Settings,
    IReadOnlyList<WrongItem> Items);

/// <summary>
/// 把选中的错题装配成成卷可排版的 <see cref="ParsedExamPaper"/>：
/// 每题一个 <see cref="ParsedExamQuestion"/>，Id 是纯数字 1..N（满足成卷题号规则）；
/// 题干用 <see cref="ExamImageBlock"/> 承载裁图（裁图由调用方传入字节，不存在时退回文字占位）。
/// </summary>
public static class RetrySheetBuilder
{
    /// <summary>
    /// 装配重练卷。<paramref name="cropProvider"/> 按错题 Id 提供裁图 PNG 字节（可为 null，则用文字占位）。
    /// 不读写任何文件；排版与导出由调用方接成卷引擎。
    /// </summary>
    public static RetrySheet Build(
        IReadOnlyList<WrongItem> items,
        RetrySheetSettings settings,
        Func<Guid, byte[]?>? cropProvider = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var normalized = (settings ?? new RetrySheetSettings()).Normalized();

        if (items.Count == 0)
            throw new RetryBookException("还没有选中任何错题，无法生成重练卷。");

        // 按知识点分组时按首次出现顺序分节，节内保持选入顺序；不分组时全卷一个节。
        var ordered = normalized.GroupByKnowledgePoint
            ? items.GroupBy(ItemSectionKey, StringComparer.Ordinal).SelectMany(g => g).ToList()
            : items.ToList();

        var questions = new List<ParsedExamQuestion>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            var section = normalized.GroupByKnowledgePoint ? ItemSectionKey(item) : "错题重练";
            var bytes = cropProvider?.Invoke(item.Id);
            var stem = string.IsNullOrWhiteSpace(item.Note) ? string.Empty : item.Note.Trim();
            // 先放一个文字块（可为空串）：成卷渲染器在第一个文字块前画题号前缀；
            // 没有文字块时题号会被画到图片之后。
            var blocks = new List<ExamContentBlock> { new ExamTextBlock(stem) };
            if (bytes is { Length: > 0 })
            {
                blocks.Add(new ExamImageBlock([new ParsedExamImage(bytes)]));
            }
            else
            {
                blocks.Add(new ExamTextBlock("（缺少裁图：请回到错题本重新采集这条错题。）"));
            }

            questions.Add(new ParsedExamQuestion(
                Id: (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                SectionTitle: section,
                Stem: stem,
                OptionsText: null,
                Answer: null,
                Explanation: null,
                Score: normalized.ScorePerQuestion,
                Kind: ParsedQuestionKind.ShortAnswer,
                ContentBlocks: blocks.Count > 0 ? blocks : null));
        }

        var paper = new ParsedExamPaper(
            SourcePath: null,
            MainTitle: normalized.Title,
            Subtitle: normalized.Subtitle,
            Questions: questions,
            Warnings: Array.Empty<string>());

        return new RetrySheet(paper, normalized, ordered);
    }

    /// <summary>节标题：知识点非空时用「知识点：XXX」，空知识点归入「未分类知识点」。</summary>
    public static string ItemSectionKey(WrongItem item) =>
        string.IsNullOrWhiteSpace(item.KnowledgePoint)
            ? "未分类知识点"
            : $"知识点：{item.KnowledgePoint.Trim()}";

    /// <summary>把设置转成成卷排版设置：默认 A4 单栏、只出学生卷（不含答案解析）、是否带答题卡。</summary>
    public static ExamTypesetSettings ToTypesetSettings(RetrySheetSettings settings)
    {
        var normalized = settings.Normalized();
        return new ExamTypesetSettings(
            PaperSize: normalized.PaperSize,
            Header: new ExamHeaderConfig(
                MainTitle: normalized.Title,
                Subtitle: normalized.Subtitle,
                ShowBindingLine: false,
                ShowCandidateFields: false,
                NoticeLine: ExamHeaderConfig.DefaultPaperOnlyNotice),
            AnswerMode: AnswerOutputMode.StudentOnly,
            GenerateAnswerCard: normalized.GenerateAnswerCard,
            ExportDocx: false,
            ExportPdf: true,
            AnswerCardStyle: normalized.AnswerCardStyle);
    }
}
