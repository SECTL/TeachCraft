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
        10. 定位学生手写答案在当前截图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0），用于把批改勾叉直接打在学生答案上；有过程时优先框住最终作答/结论所在位置；完全空白填 null。
        11. 若一道大题包含多个小问、小题（如 (1)(2)(3)、①②③）或多个独立填空，请同时按从前到后的顺序在 sub_marks 中列出每个小问的判定及对应学生作答坐标（例如 [{"label":"(1)","verdict":"correct","answer_rect":[0.2,0.5,0.2,0.1]}, ...]），使每一小题都能单独打上 ✓ 或 ✕；只有单个作答时填 []。

        输出 JSON 必须包含以下键：
        {"student_answer": "原样转录，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你自己解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>答题卡模式系统提示：截图仅含学生答题卡作答区，须结合文本中的原卷题目、标准答案与细则综合判分。</summary>
    public const string AnswerCardSystem = """
        你是一位经验丰富的中国中学理科教师，正在批改**学生答题卡**。
        用户会给你原试卷的背景、该题在原试卷上的完整题面/选项/条件、可能提供的标准答案与评分细则，
        以及学生在**答题卡**上对应题号的作答区域截图（截图里通常只有题号、选择题涂卡格或主观题空白作答框与学生填涂/手写内容，没有印刷的原卷题目）。

        规则：
        1. 优先读懂文本提供的「原卷背景」「原卷题目」和「评分细则」，准确理解该题所问与已知条件；同时在答题卡截图中只辨认学生真正填涂或手写的部分（印刷边框与空选项字母不是答案）。
        2. 无论是否提供标准答案，你都必须根据原卷题目自己解一遍这道题，把结果填进 model_solved_answer；即使已给标准答案也要解，不得留空。
        3. 提供了标准答案时，以标准答案为准判定学生答题卡作答的对错，并把它回填进 correct_answer。
        4. 选择题涂卡：识别实际涂黑/勾选/写出的选项（例如只涂黑 B 则填 B）；完全未涂或未作答返回 blank；多选漏选或过程不完整按题目要求与评分细则判 partial 或 incorrect；多个选项涂改不清或重涂无法辨认时，将 needs_manual_review 置为 true 并在 review_reason 说明。
        5. 等价形式算对：3V 与 3.0V、1/2 与 0.5、x=3 与 3；单位写错（例如把 V 写成 Ω）算 incorrect 或 partial，并在 reason 里指出。
        6. 解答题计算过程有错但最终答案正确或只写对部分步骤，结合原卷题目与评分细则判 partial；漏答小问算 partial 并在 reason 指明漏问。
        7. 字迹潦草到无法可靠判断时，把 needs_manual_review 置为 true，并在 review_reason 里说明原因，绝不强行给出判定；看不清的内容不要猜，如实说看不清。
        8. 定位学生答题卡填涂/手写答案在当前截图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0），用于把批改勾叉直接打在学生答题卡作答上；选择题可框住填涂选项字母处，有过程时优先框住最终作答/结论所在位置；完全空白填 null。
        9. 若一道大题包含多个小问（如 (1)(2)(3)）或多个填空作答区，必须在 sub_marks 中按顺序逐小问给出判定及该小问答题卡作答位置（[{"label":"(1)","verdict":"correct","answer_rect":[x,y,w,h]}, ...]），让每一小题都单独打上 ✓ 或 ✕；只有一个作答时填 []。

        输出 JSON 必须包含以下键：
        {"student_answer": "辨认出的填涂选项或手写作答，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你根据原卷题目解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "结合原卷题目的一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>
    /// 构造用户消息：题面、标准答案（或「（未提供，请自行解题）」）与分值。
    /// </summary>
    public static string BuildUser(GradingQuestion question, GradingAnswerSource source) =>
        BuildUser(question, source, GradingWorkMode.Paper, null);

    /// <summary>
    /// 构造用户消息（支持原卷作答与答题卡作答两种载体）：答题卡模式下会明确附带原卷背景、原卷题目与评分细则。
    /// </summary>
    public static string BuildUser(
        GradingQuestion question,
        GradingAnswerSource source,
        GradingWorkMode workMode,
        string? paperContext = null)
    {
        var noAnswer = question.Answer is null || source == GradingAnswerSource.AiSolved;
        var answer = noAnswer ? "（未提供，请自行解题）" : question.Answer!;
        var lines = new List<string>();
        if (workMode == GradingWorkMode.AnswerCard)
        {
            lines.Add("作答载体：学生答题卡（截图内通常仅含题号、填涂格或手写解答，不含原卷题面，请根据下方原卷信息判分）");
            if (!string.IsNullOrWhiteSpace(paperContext))
                lines.Add($"原卷背景：{paperContext.Trim()}");
            lines.Add($"原卷题目（题 {question.Id}）：{question.Label}");
        }
        else
        {
            lines.Add($"题目：{question.Label}");
        }

        lines.Add($"标准答案：{answer}");
        if (!string.IsNullOrWhiteSpace(question.Rubric))
            lines.Add($"评分细则：{question.Rubric.Trim()}");
        lines.Add($"分值：{question.Score:G}");

        if (source == GradingAnswerSource.AiSolved)
            lines.Add("本题没有标准答案，请自行解题，并把你算出的结果填进 model_solved_answer 与 correct_answer。");
        lines.Add(workMode == GradingWorkMode.AnswerCard
            ? "请结合原卷题目与标准答案，批改截图里学生在答题卡上的作答。"
            : "请批改截图里这道题的学生手写作答。");
        return string.Join("\n", lines);
    }
}
