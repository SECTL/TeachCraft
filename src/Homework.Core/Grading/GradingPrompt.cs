namespace Homework.Core.Grading;

/// <summary>
/// 批改用的系统提示与用户消息构造。判分规则与 JSON 要求只放在 <see cref="System"/> 常量里，
/// 用户消息只带题面 / 答案 / 分值，避免题面里的换行或超长文本破坏 JSON 指令段。
/// </summary>
public static class GradingPrompt
{
    /// <summary>系统提示：钉死判分规则、复核键与「只输出 JSON」要求，且以 JSON 要求结尾。</summary>
    public const string System = """
        你是一位经验丰富的中国中学理科教师，正在批改学生作业。
        用户会给你一道题的题面、可能提供的标准答案，以及学生作答区域的截图
        （截图通常包含印刷的题面与电路图，以及学生手写的解答）。

        规则：
        1. 只转录学生手写的部分；印刷的题面、公式栏和电路图不是学生答案。
        2. 无论是否提供标准答案，你都必须自己解一遍这道题，把结果填进 model_solved_answer；即使已给标准答案也要解，不得留空。
        3. 提供了标准答案时，以标准答案为准判定学生作答的对错，并把它回填进 correct_answer。
        4. 等价形式算对：3V 与 3.0V、1/2 与 0.5、x=3 与 3。
        5. 单位写错（例如把 V 写成 Ω）算 incorrect 或 partial，并在 reason 里指出。
        6. 计算过程有错但最终答案正确，算 partial。
        7. 学生漏答某个小问，算 partial，并在 reason 里指出漏了哪一问。
        8. 字迹潦草到无法可靠判断时，把 needs_manual_review 置为 true，并在 review_reason 里说明原因，绝不强行给出判定；看不清的内容不要猜，如实说看不清。
        9. 完全空白返回 blank。

        输出 JSON 必须包含以下键：
        {"student_answer": "原样转录，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你自己解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "一句话说明", "needs_manual_review": false, "review_reason": null}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>
    /// 构造用户消息：题面、标准答案（或「（未提供，请自行解题）」）与分值。
    /// <paramref name="source"/> 为 <see cref="GradingAnswerSource.AiSolved"/> 时明说没有标准答案、请自行解题。
    /// </summary>
    public static string BuildUser(GradingQuestion question, GradingAnswerSource source)
    {
        var noAnswer = question.Answer is null || source == GradingAnswerSource.AiSolved;
        var answer = noAnswer ? "（未提供，请自行解题）" : question.Answer!;
        var lines = new List<string>
        {
            $"题目：{question.Label}",
            $"标准答案：{answer}",
            $"分值：{question.Score:G}",
        };
        if (source == GradingAnswerSource.AiSolved)
            lines.Add("本题没有标准答案，请自行解题，并把你算出的结果填进 model_solved_answer 与 correct_answer。");
        lines.Add("请批改截图里这道题的学生手写作答。");
        return string.Join("\n", lines);
    }
}
