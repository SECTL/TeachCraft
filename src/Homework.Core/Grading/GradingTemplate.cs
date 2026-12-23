using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Homework.Core.Recognition;

namespace Homework.Core.Grading;

/// <summary>标准答案的来源。只由模板拥有，设置里不再存第二份。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingAnswerSource
{
    /// <summary>答案写在作业上（参考图风格），隐含与作业同版式。</summary>
    TeacherOnPaper,

    /// <summary>老师另出答案卷，默认来源。</summary>
    TeacherAnswerSheet,

    /// <summary>没有标准答案，由模型自行解题；显式选项。</summary>
    AiSolved,
}

/// <summary>答案卷的形态，只对 <see cref="GradingAnswerSource.TeacherAnswerSheet"/> 有意义。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingAnswerSheetForm
{
    /// <summary>答案与作业同版式，按题号区域对齐。</summary>
    SameLayoutAsPaper,

    /// <summary>答案是另一份文档，按题号对齐而非按坐标。</summary>
    SeparateDocument,
}

/// <summary>判分呈现方式：只判对错，或印出每题分值。</summary>
public enum GradingScoreMode
{
    /// <summary>只判对错，不印分数，默认。</summary>
    Correctness,

    /// <summary>印出每题分值。</summary>
    Points,
}

/// <summary>学生提交纸张形态 / 批改作业类型。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingWorkMode
{
    /// <summary>原卷作答：题目与学生作答在同一页上，默认。</summary>
    Paper,

    /// <summary>答题卡作答：作业页只有题号、涂卡区或作答框，批改时结合原卷题目与标准答案判分。</summary>
    AnswerCard,

    /// <summary>作文批改：语文 / 英语作文，结合体裁、鼓励/考试评分标准、总分与写作要求综合评阅。</summary>
    Essay,

    /// <summary>默写 / 听写：字词、古诗文默写或英语听写，支持严格字词拼写逐条打分与留痕。</summary>
    Dictation,
}

/// <summary>作文科目。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EssaySubject
{
    Chinese,
    English,
}

/// <summary>作文评分标准：宽松鼓励模式 vs 严格考试模式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EssayGradingStrictness
{
    /// <summary>宽松（鼓励模式）：肯定亮点与表达意图，对轻微瑕疵从宽。</summary>
    Lenient,

    /// <summary>严格（考试模式）：严格对标立意、结构、用词、错别字/语法与字数扣分。</summary>
    Strict,
}

/// <summary>作文模式专属配置。</summary>
public sealed record EssayGradingConfig(
    EssaySubject Subject = EssaySubject.Chinese,
    string? Genre = null,
    EssayGradingStrictness Strictness = EssayGradingStrictness.Strict,
    double TotalScore = 50d,
    string? Requirements = null,
    int? MinWordCount = null);

/// <summary>默写 / 听写科目。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DictationSubject
{
    Chinese,
    English,
}

/// <summary>默写 / 听写批改严格度。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DictationStrictness
{
    /// <summary>严格核对：错别字、漏字、添字、拼写及大小写差异均判错。</summary>
    ExactCharacter,

    /// <summary>宽容细节：重点看核心词句正确性，忽略常见标点与英语大小写。</summary>
    IgnoreCaseAndPunctuation,
}

/// <summary>默写 / 听写清单创建来源。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DictationCreationMethod
{
    ManualList,
    ReferencePaper,
    AiGenerated,
}

/// <summary>单条默写 / 听写条目。</summary>
public sealed record DictationItem(
    string Id,
    string? Prompt,
    string Answer,
    double Score = 1d);

/// <summary>默写 / 听写模式专属配置。</summary>
public sealed record DictationGradingConfig(
    DictationSubject Subject = DictationSubject.Chinese,
    DictationStrictness Strictness = DictationStrictness.ExactCharacter,
    DictationCreationMethod CreationMethod = DictationCreationMethod.ManualList,
    string? SourceTopic = null,
    string? CustomGuidance = null,
    IReadOnlyList<DictationItem>? Items = null);

/// <summary>
/// 一道题（或一个小问）的批改区域与答案。Id 支持小问编号（"15"、"15.2"、"16.3"），
/// 只允许数字与单个点号，且在同一模板内全局唯一；Rubric 为可选评分细则（尤其适用于答题卡或主观步骤给分）。
/// </summary>
public sealed record GradingQuestion(
    string Id,
    string Label,
    NormalizedRect Rect,
    string? Answer,
    double Score,
    string? Rubric = null,
    int? PageNumber = null,
    int? ReferencePageNumber = null,
    int? ReferencePageEnd = null,
    bool? IsEssay = null,
    EssayGradingConfig? EssayConfig = null);

/// <summary>
/// 布置作业配置：页面尺寸、答案来源、答案卷形态、判分方式、题目区域清单，以及可选的答题卡原卷背景。
/// <para>答案来源只有这一处所有者；导入统一走 <see cref="ResolveLayoutMode"/>。</para>
/// </summary>
public sealed record GradingTemplate(
    Guid Id,
    string Name,
    int PageWidth,
    int PageHeight,
    GradingAnswerSource AnswerSource,
    GradingAnswerSheetForm AnswerSheetForm,
    GradingScoreMode ScoreMode,
    IReadOnlyList<GradingQuestion> Questions,
    GradingWorkMode WorkMode = GradingWorkMode.Paper,
    string? PaperContext = null,
    string? ReferencePaperName = null,
    EssayGradingConfig? EssayConfig = null,
    DictationGradingConfig? DictationConfig = null,
    GradingPolicy? Policy = null,
    GradingMarkStyle? MarkStyle = null,
    IReadOnlyList<string>? ReferencePaperPages = null,
    IReadOnlyList<string>? AnswerSheetPages = null,
    IReadOnlyList<string>? BlankCardPages = null,
    EssayEvaluationTraceSettings? EssayTraceSettings = null)
{
    /// <summary>新建模板时的默认答案来源。</summary>
    public const GradingAnswerSource DefaultAnswerSource = GradingAnswerSource.TeacherAnswerSheet;

    /// <summary>新建模板时的默认判分方式。</summary>
    public const GradingScoreMode DefaultScoreMode = GradingScoreMode.Correctness;

    private static readonly Regex IdPattern = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>按默认来源 / 版式 / 判分方式造一份模板。</summary>
    public static GradingTemplate CreateDefault(
        Guid id, string name, int pageWidth, int pageHeight, IReadOnlyList<GradingQuestion> questions) =>
        new(id, name, pageWidth, pageHeight, DefaultAnswerSource,
            GradingAnswerSheetForm.SameLayoutAsPaper, DefaultScoreMode, questions);

    /// <summary>
    /// 导入时统一解析答案卷版式：写在作业上 ⇒ 同版式；老师答案卷 ⇒ 模板里选的形态；
    /// 模型自行解题 ⇒ 不适用，原样返回且不抛异常（由调用方按文档行为处理）。
    /// </summary>
    public GradingAnswerSheetForm ResolveLayoutMode() => AnswerSource switch
    {
        GradingAnswerSource.TeacherOnPaper => GradingAnswerSheetForm.SameLayoutAsPaper,
        GradingAnswerSource.TeacherAnswerSheet => AnswerSheetForm,
        _ => AnswerSheetForm,
    };

    /// <summary>
    /// 校验题号格式、区域可用性与唯一性，并按答案来源校验答案是否齐备；通过后返回自身。
    /// <para>
    /// <paramref name="requireAnswers"/> 只给「导入答案卷前的草稿物化」用：那时答案正是要导入的东西，
    /// 答案检查必然不过；题号 / 区域校验仍要走同一把尺子。保存路径保持默认 true，行为不变。
    /// </para>
    /// </summary>
    public GradingTemplate Normalize(bool requireAnswers = true)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in Questions)
        {
            if (!IdPattern.IsMatch(question.Id))
                throw new HomeworkException($"题号只能由数字与单个点号组成：{question.Id}");
            if (!question.Rect.IsUsable)
                throw new HomeworkException($"题号“{question.Id}”的区域太小，请重新框选。");
            if (question.PageNumber is < 1)
                throw new HomeworkException($"题号“{question.Id}”的页码必须大于等于 1。");
            if (question.ReferencePageNumber is < 1)
                throw new HomeworkException($"题号“{question.Id}”的原卷页码必须大于等于 1。");
            if (question.ReferencePageEnd is < 1)
                throw new HomeworkException($"题号“{question.Id}”的原卷结束页码必须大于等于 1。");
            if (question.ReferencePageNumber is { } refStart && question.ReferencePageEnd is { } refEnd && refEnd < refStart)
                throw new HomeworkException($"题号“{question.Id}”的原卷结束页码不能小于起始页码。");
            if (!seen.Add(question.Id))
                throw new HomeworkException($"题号“{question.Id}”重复，题号必须全局唯一。");
        }

        if (requireAnswers
            && WorkMode != GradingWorkMode.Essay
            && AnswerSource != GradingAnswerSource.AiSolved
            && !Questions.Any(q => q.Answer is not null)
            && !Questions.All(q => q.IsEssay == true))
            throw new HomeworkException("所选答案来源没有任何答案");

        return this;
    }

    public bool HasMultiPageQuestions => Questions.Any(q => q.PageNumber is > 1);

    /// <summary>某道题是否适用于指定学生答卷页码（1 起）；未启用多页页码或该题页码为空时适用于所有页。</summary>
    public bool QuestionAppliesToPage(GradingQuestion question, int studentPageNumber) =>
        !HasMultiPageQuestions || question.PageNumber is null || question.PageNumber.Value == studentPageNumber;

    /// <summary>按学生答卷页码（1 起）筛出适用题目；未标注多页页码的旧模板返回全部题目。</summary>
    public IReadOnlyList<GradingQuestion> QuestionsForPage(int studentPageNumber)
    {
        if (!HasMultiPageQuestions) return Questions;
        return Questions
            .Where(q => q.PageNumber is null || q.PageNumber.Value == studentPageNumber)
            .ToArray();
    }

    /// <summary>按学生已匹配原卷页序（Index 升序）计算每页在该生答卷内的 1-based 页码；跳过生成的作文评价页。</summary>
    public static Dictionary<Guid, int> BuildStudentPageNumbers(IReadOnlyList<Homework.Core.Models.HomeworkPage> pages)
    {
        var map = new Dictionary<Guid, int>();
        foreach (var group in pages
            .Where(p => p.StudentId is not null && p.Kind != Homework.Core.Models.HomeworkPageKind.EssayEvaluation)
            .GroupBy(p => p.StudentId!.Value))
        {
            var pageNo = 1;
            foreach (var page in group.OrderBy(p => p.Index))
                map[page.Id] = pageNo++;
        }
        return map;
    }

    /// <summary>
    /// 判断某页是否为该生试卷/答题卡的背面（第 2 页及以上）。
    /// 生成的作文评价页一律返回 false；已匹配页按该生原卷页序判定；未匹配页且「每人应交页数 &gt; 1」时按连续未匹配原卷页偏移取模判定。
    /// </summary>
    public static bool IsBackSidePage(
        IReadOnlyList<Homework.Core.Models.HomeworkPage> pages,
        Homework.Core.Models.HomeworkPage page,
        int expectedPagesPerStudent)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(page);

        if (page.Kind == Homework.Core.Models.HomeworkPageKind.EssayEvaluation)
            return false;

        if (page.StudentId is { } studentId)
        {
            var ordered = pages
                .Where(p => p.StudentId == studentId && p.Kind != Homework.Core.Models.HomeworkPageKind.EssayEvaluation)
                .OrderBy(p => p.Index)
                .ToList();
            var pos = ordered.FindIndex(p => p.Id == page.Id);
            return pos > 0;
        }

        if (expectedPagesPerStudent > 1)
        {
            var allOrdered = pages
                .Where(p => p.Kind != Homework.Core.Models.HomeworkPageKind.EssayEvaluation)
                .OrderBy(p => p.Index)
                .ToList();
            var idx = allOrdered.FindIndex(p => p.Id == page.Id);
            if (idx > 0)
            {
                var runOffset = 0;
                for (var i = idx - 1; i >= 0 && allOrdered[i].StudentId is null; i--)
                    runOffset++;
                if (runOffset % expectedPagesPerStudent != 0)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 收集指定页所属学生的全部已批改结果（跨正反面多页合并），供正面统一汇总角标计算整份答卷总分、得分率、等级制、错误数与正确率。
    /// 未匹配学生时仅返回本页结果。
    /// </summary>
    public static IReadOnlyList<GradingResult> CollectStudentGradingResults(
        IReadOnlyList<Homework.Core.Models.HomeworkPage> pages,
        Homework.Core.Models.HomeworkPage page)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(page);

        if (page.StudentId is not { } studentId)
            return page.Grading?.Values.ToArray() ?? [];

        var collected = new List<GradingResult>();
        foreach (var p in pages.Where(x => x.StudentId == studentId).OrderBy(x => x.Index))
        {
            if (p.Grading is { Count: > 0 })
                collected.AddRange(p.Grading.Values);
        }
        return collected;
    }

    /// <summary>稳定序列化：枚举写成名字，字段顺序由记录声明固定。</summary>
    public static string ToJson(GradingTemplate template) => JsonSerializer.Serialize(template, JsonOptions);

    /// <summary>从 <see cref="ToJson"/> 产出的 JSON 还原模板。</summary>
    public static GradingTemplate FromJson(string json) =>
        JsonSerializer.Deserialize<GradingTemplate>(json, JsonOptions)
        ?? throw new HomeworkException("批改模板内容为空，无法读取。");
}
