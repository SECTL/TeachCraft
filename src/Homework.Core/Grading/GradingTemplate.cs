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

/// <summary>学生提交纸张形态：原卷作答（题干与作答同页）或答题卡作答（需结合原卷题意判分）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GradingWorkMode
{
    /// <summary>原卷作答：题目与学生作答在同一页上，默认。</summary>
    Paper,

    /// <summary>答题卡作答：作业页只有题号、涂卡区或作答框，批改时结合原卷题目与标准答案判分。</summary>
    AnswerCard,
}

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
    string? Rubric = null);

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
    string? ReferencePaperName = null)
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
            if (!seen.Add(question.Id))
                throw new HomeworkException($"题号“{question.Id}”重复，题号必须全局唯一。");
        }

        if (requireAnswers && AnswerSource != GradingAnswerSource.AiSolved && !Questions.Any(q => q.Answer is not null))
            throw new HomeworkException("所选答案来源没有任何答案");

        return this;
    }

    /// <summary>稳定序列化：枚举写成名字，字段顺序由记录声明固定。</summary>
    public static string ToJson(GradingTemplate template) => JsonSerializer.Serialize(template, JsonOptions);

    /// <summary>从 <see cref="ToJson"/> 产出的 JSON 还原模板。</summary>
    public static GradingTemplate FromJson(string json) =>
        JsonSerializer.Deserialize<GradingTemplate>(json, JsonOptions)
        ?? throw new HomeworkException("批改模板内容为空，无法读取。");
}
