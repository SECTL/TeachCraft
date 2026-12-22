using Homework.Core.Recognition;

namespace Homework.Core.Grading;

/// <summary>
/// 答案卷转录用的提示词。批改引擎只暴露 <see cref="IGradingEngine.GradeAsync"/>，
/// 所以答案卷指令随合成题目的 Label 进入 <see cref="GradingPrompt.BuildUser"/> 组装的用户消息；
/// 模型把转录结果写回 student_answer，导入器据此按题号对齐。
/// <para>打印的答案卷优先；手写答案卷走同一条路，只是提示词里明确「手写的答案也照读」。</para>
/// </summary>
public static class GradingAnswerSheetPrompt
{
    /// <summary>答案卷的首选形态。界面文案与测试都钉住这一句。</summary>
    public const string PrintedAnswerSheetFirst = "打印的答案卷优先";

    /// <summary>
    /// 占位「标准答案」：<see cref="GradingPrompt.BuildUser"/> 在 Answer 为 null 时会写
    /// 「（未提供，请自行解题）」，那会把转录带偏；这里给一个非空占位，明确本次不需要解题。
    /// </summary>
    public const string NoStandardAnswerMarker = "（答案卷转录，不需要标准答案）";

    private const string TranscriptionRule =
        "这是一份老师答案卷，只做答案转录：不要判对错，也不要自行解题。" +
        PrintedAnswerSheetFirst + "；手写的答案也照读。\n" +
        "注意：卷面上的答案可能是印刷体；系统提示里「只转录学生手写的部分」不适用于本次转录，" +
        "印刷的答案同样要原样转录。";

    /// <summary>同版式逐题裁切时，问「转录这道题的答案」。</summary>
    public static string BuildQuestionPrompt(GradingQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        return TranscriptionRule + "\n"
            + $"题号：{question.Id}\n"
            + $"题面：{question.Label}\n"
            + "请把卷面上这道题的答案原样写进 student_answer；若卷面同时标明了本题分值，请在末尾附上「（X分）」，例如「B（3分）」；卷面没有作答就留空。";
    }

    /// <summary>独立答案文档时，整页送模型并问「按题号输出每题答案」。</summary>
    public static string BuildPagePrompt(IReadOnlyList<GradingQuestion> questions)
    {
        ArgumentNullException.ThrowIfNull(questions);
        if (questions.Count == 0)
            throw new HomeworkException("本次作业里还没有题目，无法按题号对齐答案卷。");

        var listing = string.Join(
            "\n", questions.Select(question => $"- {question.Id}：{question.Label}"));
        return TranscriptionRule + "\n"
            + "卷面上按题号排布了以下题目：\n"
            + listing + "\n"
            + "请按题号逐行输出每道题的答案，格式为「题号. 答案」，若卷面标明了分值请写成「题号. 答案（X分）」，例如「1. 100（3分）」；没标分值就不要编造分值。\n"
            + "若列表中某题对应一整块合题（如「1：一、选择题（1-7题）」或含多个小问的整道大题），请把该块内所有小题答案与合计分值合并写在该题号同一行（例如「1. 1.B 2.C 3.A 4.D 5.B 6.A 7.C（21分）」）。\n"
            + "只输出卷面上真正有作答的题号；某题没作答就不要输出该行，绝不要把上一题的答案挪到下一题。\n"
            + "把所有行原样写进 student_answer。";
    }

    /// <summary>把模板题目换成「转录这道题」的合成题目，题号保持不变以便对齐。</summary>
    internal static GradingQuestion ToReadQuestion(GradingQuestion question) =>
        new(question.Id, BuildQuestionPrompt(question), question.Rect, NoStandardAnswerMarker, 0d);

    /// <summary>整页转录的合成题目：题号用 0，区域是整页。</summary>
    internal static GradingQuestion ToWholePageQuestion(IReadOnlyList<GradingQuestion> questions) =>
        new("0", BuildPagePrompt(questions), new NormalizedRect(0d, 0d, 1d, 1d),
            NoStandardAnswerMarker, 0d);
}
