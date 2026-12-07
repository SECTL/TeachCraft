using System.Text.Json;

namespace Homework.Core.Grading;

/// <summary>
/// 批量批改的线协议：文本按顺序列出每一项（页号 / 题号 / 题面 / 标准答案 / 分值），
/// 裁图按同样顺序附在后面；响应解析也在这里——判分规则与单题 <see cref="GradingPrompt"/> 一致，
/// 输出要求改成 results 数组并钉死 page / question_id 两个路由键。
/// </summary>
public static class GradingBatchPrompt
{
    /// <summary>系统提示：第 i 张图对应列出的第 i 项，绝不合并、绝不跳过，以 JSON 要求结尾。</summary>
    public const string System = """
        你是一位经验丰富的中国中学理科教师，正在批改学生作业。
        用户会给你一批题：文本按顺序列出每一项（页号、题号、题面、标准答案、分值），
        并按同样的顺序附上每一项作答区域的截图。第 i 张截图对应文本列出的第 i 项；
        每一项独立批改、独立给结论，绝不合并、绝不跳过任何一项。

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
        10. 定位每题学生手写答案在对应裁图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0），用于把批改勾叉直接打在学生答案上；有过程时优先框住最终作答/结论所在位置；完全空白填 null。
        11. 若某一题包含多个小问、小题（如 (1)(2)(3)）或多个独立填空，请同时按顺序在 sub_marks 中给出各小问的判定与对应答题位置（[{"label":"(1)","verdict":"correct","answer_rect":[x,y,w,h]}, ...]），使每一小题单独打上 ✓ 或 ✕；只有一个作答时填 []。

        输出 JSON 必须包含以下键：
        {"results": [{"page": 0, "question_id": "题号", "student_answer": "原样转录，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你自己解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}]}

        results 数组必须按文本顺序覆盖每一个列出的项：page 填文本里给的页号，question_id 填文本里给的题号，一项都不能少。
        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>答题卡模式批量系统提示：每张图是学生在答题卡上的作答区，结合原卷题目/答案/细则批量判分。</summary>
    public const string AnswerCardSystem = """
        你是一位经验丰富的中国中学理科教师，正在批量批改**学生答题卡**。
        用户会给你原试卷的背景说明，以及按顺序列出的一批题目信息（页号、题号、原卷题面、标准答案、评分细则、分值），
        并按同样的顺序附上每一项学生在**答题卡**上作答区域的截图（截图中往往只有题号、选择题涂卡格或手写区，不含原卷题干）。
        第 i 张截图对应文本列出的第 i 项；每一项独立理解原卷题目并与答题卡截图对照给分，绝不合并、绝不跳过任何一项。

        规则：
        1. 先依据文本给出的「原卷背景」「原卷题目」「标准答案」「评分细则」理解题目要求与条件，再在答题卡截图中只辨认学生实际填涂或手写的部分。
        2. 无论是否提供标准答案，你都必须根据原卷题目自己解一遍，把结果填进 model_solved_answer；即使已给标准答案也要解，不得留空。
        3. 提供了标准答案时，以标准答案为准判定答题卡作答的对错，并把它回填进 correct_answer。
        4. 选择题涂卡：识别涂黑/勾选的选项（如只涂黑 B 则填 B）；未涂返回 blank；涂改重涂无法确认时将 needs_manual_review 置为 true 并写明原因。
        5. 等价形式算对（3V 与 3.0V、1/2 与 0.5、x=3 与 3）；单位写错算 incorrect 或 partial 并在 reason 指出。
        6. 解答题步骤对一部分或漏答小问结合原卷题目与评分细则判 partial 并在 reason 指明。
        7. 字迹潦草无法可靠判断时将 needs_manual_review 置为 true 并在 review_reason 说明，绝不强行给出判定；看不清不要猜。
        8. 定位每题学生答题卡填涂/手写答案在对应裁图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0），用于把批改勾叉直接打在学生答案上；完全空白填 null。
        9. 若某一道大题包含多个小问（如 (1)(2)(3)）或多个填空作答区，请在 sub_marks 中逐小问给出判定及各自坐标（[{"label":"(1)","verdict":"correct","answer_rect":[x,y,w,h]}, ...]），让每一小题都单独打上 ✓ 或 ✕；只有一个作答时填 []。

        输出 JSON 必须包含以下键：
        {"results": [{"page": 0, "question_id": "题号", "student_answer": "辨认出的填涂选项或手写作答，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你根据原卷题目解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "结合原卷题目的一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}]}

        results 数组必须按文本顺序覆盖每一个列出的项：page 填文本里给的页号，question_id 填文本里给的题号，一项都不能少。
        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>
    /// 构造用户消息：按顺序列出每一项的页号 / 题号 / 题面 / 标准答案（或「（未提供，请自行解题）」）/ 分值。
    /// </summary>
    public static string BuildUser(IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source) =>
        BuildUser(items, source, GradingWorkMode.Paper, null);

    /// <summary>
    /// 构造批量批改用户消息（支持答题卡模式附带原卷背景、原卷题面与评分细则）。
    /// </summary>
    public static string BuildUser(
        IReadOnlyList<GradingBatchItem> items,
        GradingAnswerSource source,
        GradingWorkMode workMode,
        string? paperContext = null)
    {
        var lines = new List<string>();
        if (workMode == GradingWorkMode.AnswerCard)
        {
            lines.Add("作答载体：学生答题卡（各截图仅含学生答题卡填涂/作答区，请结合下列原卷信息判分）");
            if (!string.IsNullOrWhiteSpace(paperContext))
                lines.Add($"原卷背景：{paperContext.Trim()}");
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var noAnswer = item.Question.Answer is null || source == GradingAnswerSource.AiSolved;
            var answer = noAnswer ? "（未提供，请自行解题）" : item.Question.Answer!;
            lines.Add($"第 {i + 1} 项：页号 {item.PageIndex}，题号 {item.Question.Id}");
            lines.Add(workMode == GradingWorkMode.AnswerCard
                ? $"原卷题目：{item.Question.Label}"
                : $"题目：{item.Question.Label}");
            lines.Add($"标准答案：{answer}");
            if (!string.IsNullOrWhiteSpace(item.Question.Rubric))
                lines.Add($"评分细则：{item.Question.Rubric.Trim()}");
            lines.Add($"分值：{item.Question.Score:G}");
        }
        if (source == GradingAnswerSource.AiSolved)
            lines.Add("以上各项都没有标准答案，请逐项自行解题，并把你算出的结果填进对应的 model_solved_answer 与 correct_answer。");
        lines.Add(workMode == GradingWorkMode.AnswerCard
            ? "请按顺序批改每张答题卡截图对应的作答，结合原卷题目与标准答案，在 results 数组中按文本顺序给出每一项的结论。"
            : "请按顺序批改每张截图对应的题目，results 数组按文本顺序给出每一项的结论。");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 把模型返回的 results 数组按 (page, question_id) 回填到各项，结果顺序与输入一致。
    /// 缺失项给 Unreadable 进人工复核；信封整体不可解析时全部项 Unreadable；
    /// 重复键先到先得，未知项与未知元素一律忽略，绝不抛异常（网络 / 鉴权失败除外）。
    /// </summary>
    public static IReadOnlyList<GradingBatchResult> ParseResults(
        string? content, IReadOnlyList<GradingBatchItem> items)
    {
        var byKey = ExtractResultsByKey(content);
        if (byKey is null)
        {
            var unreadable = GradingResult.Unreadable("批改服务未返回可解析的批改结果，请人工复核。");
            return items
                .Select(item => new GradingBatchResult(item.PageId, item.Question.Id,
                    unreadable with { Rect = item.Question.Rect, Score = item.Question.Score }))
                .ToList();
        }

        var results = new List<GradingBatchResult>(items.Count);
        foreach (var item in items)
        {
            var result = byKey.TryGetValue((item.PageIndex, item.Question.Id), out var elementJson)
                ? GradingResult.FromJson(elementJson) with
                  { Rect = item.Question.Rect, Score = item.Question.Score }
                : GradingResult.Unreadable("模型未返回该题结果") with
                  { Rect = item.Question.Rect, Score = item.Question.Score };
            results.Add(new GradingBatchResult(item.PageId, item.Question.Id, result));
        }
        return results;
    }

    /// <summary>
    /// 取出 results 数组并按 (page, question_id) 建索引，值为每个元素的原文：
    /// 信封对象里的 results 数组优先，之外的裸数组也接受；
    /// 都取不到（模型只回了散文或残缺 JSON）返回 null。重复键先到先得。
    /// </summary>
    private static Dictionary<(int Page, string QuestionId), string>? ExtractResultsByKey(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        var firstBrace = content.IndexOf('{');
        var lastBrace = content.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            try
            {
                using var document = JsonDocument.Parse(content[firstBrace..(lastBrace + 1)]);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("results", out var results) &&
                    results.ValueKind == JsonValueKind.Array)
                    return CollectResultsByKey(results);
            }
            catch (JsonException)
            {
                // 对象不是合法 JSON（常见于裸数组被花括号匹配切坏），落到裸数组分支再试。
            }
        }

        var firstBracket = content.IndexOf('[');
        var lastBracket = content.LastIndexOf(']');
        if (firstBracket < 0 || lastBracket <= firstBracket) return null;
        try
        {
            using var document = JsonDocument.Parse(content[firstBracket..(lastBracket + 1)]);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? CollectResultsByKey(document.RootElement)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<(int Page, string QuestionId), string> CollectResultsByKey(JsonElement array)
    {
        var byKey = new Dictionary<(int Page, string QuestionId), string>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            var page = ReadIntOrNull(element, "page");
            var questionId = ReadStringOrNull(element, "question_id");
            if (page is null || questionId is null) continue;
            byKey.TryAdd((page.Value, questionId), element.GetRawText());
        }
        return byKey;
    }

    private static int? ReadIntOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number
            && e.TryGetInt32(out var value) ? value : null;

    private static string? ReadStringOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() : null;
}
