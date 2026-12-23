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
        9. 完全空白返回 blank；填空横线上极短的手写单词或数字（如 to、and、200、a、3）请仔细核查，切勿误判为 blank。
        10. 精准定位每题学生手写答案在对应裁图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0，允许短词/单字宽高小于 0.05），用于把批改勾叉直接打在学生答案上（紧贴真实手写字迹，不要框到印刷题号或空横线尾端）；有过程时优先框住最终作答/结论所在位置；完全空白填 null。
        11. 【多空填空与多小问绝不漏标】若某一题包含多个小问（如 (1)(2)(3)）或多个独立填空横线，**除了完全空白未写的空之外，每一个填空/小问都必须按从左到右、从上到下的顺序在 sub_marks 中给出独立判定与精准作答坐标**（[{"label":"(1)","student_answer":"...","verdict":"correct","answer_rect":[x,y,w,h]}, ...]），未写空白空填 {"label":"(2)","student_answer":null,"verdict":"blank","answer_rect":null}，绝不允许漏掉任何一个有作答的填空；只有单个作答时填 []。
        12. 若某一项属于语文/英语作文、书面表达、看图写作或短文写作大题（要求写完整短文或段落），请将该项的 is_essay 置为 true；普通题填 false。

        输出 JSON 必须包含以下键：
        {"results": [{"page": 0, "question_id": "题号", "student_answer": "原样转录，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你自己解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": [], "is_essay": false}]}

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
        1. 先依据文本给出的「原卷背景」「原卷题目」「标准答案」「评分细则」理解题目要求与条件；若同时附带了标注为【原卷参考图】的图片，务必直接看原图核对题干、选项、几何图/电路图/函数图像/表格等关键视觉条件（绝不把原卷参考图误当作学生作答），再在【学生答题卡作答区】截图中只辨认学生实际填涂或手写的部分。
        2. 无论是否提供标准答案，你都必须根据原卷题目自己解一遍，把结果填进 model_solved_answer；即使已给标准答案也要解，不得留空。
        3. 提供了标准答案时，以标准答案为准判定答题卡作答的对错，并把它回填进 correct_answer。
        4. 选择题涂卡：识别涂黑/勾选的选项（如只涂黑 B 则填 B）；若当前项为整块集中选择题涂卡区（如 1–7 题或 1–10 题合框），请将该项的 is_objective 置为 true，按列优先顺序（左列从上到下，再右列从上到下）逐题核对每道小题，并在 sub_marks 中填入每题的 label（题号）、student_answer（识别出的字母如 "B"，未涂填 null）、verdict 与紧贴该题填涂选项方格的裁图内归一化坐标 answer_rect（如 [{"label":"1","student_answer":"A","verdict":"correct","answer_rect":[0.08,0.08,0.09,0.14]}, ...]），允许宽/高小于 0.05；全对判 correct、部分对判 partial、全错判 incorrect，在 reason 写明错题号与得分；未涂返回 blank；涂改重涂无法确认时将 needs_manual_review 置为 true 并写明原因。
        5. 等价形式算对（3V 与 3.0V、1/2 与 0.5、x=3 与 3）；单位写错算 incorrect 或 partial 并在 reason 指出。
        6. 解答题步骤对一部分或漏答小问结合原卷题目与评分细则判 partial 并在 reason 指明。
        7. 作图题 / 实物连线题 / 电路图补全题：只要学生的连接拓扑、元器件符号、接线柱正负与量程、滑片方向、串并联关系及导线不交叉等均符合题目全部要求，**等效连接同样判 correct**（不要因为走线形状或画法与参考图不同而判错）；只要对连接端点、接线柱/量程、正负极或交叉情况有任何不确定，务必将 needs_manual_review 置为 true 并在 review_reason 说明，切勿猜测给分。
        8. 字迹潦草无法可靠判断时将 needs_manual_review 置为 true 并在 review_reason 说明，绝不强行给出判定；看不清不要猜。
        9. 精准定位每题学生答题卡填涂/手写答案在对应裁图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0，允许短词/数字宽高小于 0.05），紧贴学生真实手写字迹（不要框印刷题号或空白尾端）；横线上极短单词或数字（如 to、and、200）请仔细辨认，切勿误判为 blank；完全空白填 null。
        10. 【多空填空与多小问绝不漏标】若某一道大题包含多个小问（如 (1)(2)(3)）或多个填空横线，**除空白未写的空外，每一个有作答的填空都必须按从左到右、从上到下的顺序在 sub_marks 中给出独立判定与紧贴该空手写字迹的 answer_rect**（[{"label":"(1)","student_answer":"...","verdict":"correct","answer_rect":[x,y,w,h]}, ...]），空白未写空填 {"label":"(2)","student_answer":null,"verdict":"blank","answer_rect":null}，绝不漏标；只有一个作答时填 []。
        11. 若某一项属于语文/英语作文、书面表达、看图写作或短文写作大题，请将该项的 is_essay 置为 true；其余普通题填 false。

        输出 JSON 必须包含以下键：
        {"results": [{"page": 0, "question_id": "题号", "student_answer": "辨认出的填涂选项或手写作答，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你根据原卷题目解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "结合原卷题目的一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": [], "is_objective": false, "is_essay": false}]}

        results 数组必须按文本顺序覆盖每一个列出的项：page 填文本里给的页号，question_id 填文本里给的题号，一项都不能少。
        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>作文模式批量系统提示：逐篇批改学生作文，保持 page / question_id 路由键一致。</summary>
    public const string EssaySystem = """
        你是一位经验丰富的中学语文/英语作文教师，正在批量批改学生手写作文。
        用户会给你本次作文配置（科目、体裁、评分标准、总分、写作要求）以及按顺序列出的各份作文项（页号、题号），后面按相同顺序附上对应的手写作文截图。

        规则：
        1. 第 i 张截图对应文本中第 i 项，逐篇独立评阅并输出，绝不合并、绝不跳过。
        2. 遵守评分标准：「宽松（鼓励模式）」重激励与发掘亮点、从宽处理细微瑕疵；「严格（考试模式）」严格按审题、体裁、结构、表达、错别字/语法和字数扣分。空白返回 blank，大面积看不清将 needs_manual_review 置为 true 并写明原因，绝不强行给出判定。
        3. reason 中给出建议得分、亮点与改进建议；answer_rect 定位总评落笔位置；如有明确句段可标记可在 sub_marks 列出。

        输出 JSON 必须包含以下键：
        {"results": [{"page": 0, "question_id": "题号", "student_answer": "学生作文核心摘要", "correct_answer": "满分与评分要点概括", "model_solved_answer": "建议得分与写作评估总结", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "建议得分+亮点与修改建议", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}]}

        results 数组必须按文本顺序覆盖每一个列出的项：page 填文本里给的页号，question_id 填文本里给的题号，一项都不能少。
        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>默写/听写批量系统提示：逐份对照标准清单严格核对错别字/漏字并在 sub_marks 逐条留痕。</summary>
    public const string DictationSystem = """
        你是一位严谨细致的中学教师，正在批量批改学生的【默写 / 听写】作业。
        用户会给你默写主题、核对严格度与标准答案清单，并按顺序列出各项（页号、题号）及其对应手写截图。

        规则：
        1. 第 i 张截图对应文本中第 i 项，绝不合并、绝不跳过。
        2. 严格按指定的严格度逐字逐词比对错别字、漏字、添字与拼写/大小写；看不清不要猜，模糊难辨时将 needs_manual_review 置为 true，绝不强行给出判定；完全空白返回 blank。
        3. 若每张图包含多条默写/听写，请在对应项的 sub_marks 中按顺序列出每一条的判定与手写定位 answer_rect，使每一小条都单独标出 ✓ 或 ✕。

        输出 JSON 必须包含以下键：
        {"results": [{"page": 0, "question_id": "题号", "student_answer": "学生手写内容转录", "correct_answer": "标准默写内容", "model_solved_answer": "逐条核对结论", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "写对条数与错别字/漏字说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}]}

        results 数组必须按文本顺序覆盖每一个列出的项：page 填文本里给的页号，question_id 填文本里给的题号，一项都不能少。
        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>
    /// 构造用户消息：按顺序列出每一项的页号 / 题号 / 题面 / 标准答案（或「（未提供，请自行解题）」）/ 分值。
    /// </summary>
    public static string BuildUser(IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source) =>
        BuildUser(items, source, new GradingRunContext());

    /// <summary>
    /// 构造批量批改用户消息（支持答题卡模式附带原卷背景、原卷题面与评分细则）。
    /// </summary>
    public static string BuildUser(
        IReadOnlyList<GradingBatchItem> items,
        GradingAnswerSource source,
        GradingWorkMode workMode,
        string? paperContext = null) =>
        BuildUser(items, source, new GradingRunContext(workMode, paperContext));

    /// <summary>构造批量批改用户消息（支持原卷 / 答题卡 / 作文 / 默写听写四种作业模式）。</summary>
    public static string BuildUser(
        IReadOnlyList<GradingBatchItem> items,
        GradingAnswerSource source,
        GradingRunContext context)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(context);

        var lines = new List<string>();
        if (context.WorkMode == GradingWorkMode.AnswerCard)
        {
            lines.Add("作答载体：学生答题卡（各截图仅含学生答题卡填涂/作答区，请结合下列原卷信息判分）");
            if (!string.IsNullOrWhiteSpace(context.PaperContext))
                lines.Add($"原卷背景：{context.PaperContext.Trim()}");
        }
        else if (context.WorkMode == GradingWorkMode.Essay)
        {
            var essay = context.EssayConfig ?? new EssayGradingConfig();
            lines.Add($"批改类型：作文批改（{(essay.Subject == EssaySubject.English ? "英语" : "语文")}作文）");
            lines.Add($"评分标准：{(essay.Strictness == EssayGradingStrictness.Lenient ? "宽松（鼓励模式）" : "严格（考试模式）")}");
            if (!string.IsNullOrWhiteSpace(essay.Genre)) lines.Add($"作文体裁：{essay.Genre.Trim()}");
            if (essay.MinWordCount is > 0) lines.Add($"最低字/词数：{essay.MinWordCount.Value}");
            if (!string.IsNullOrWhiteSpace(essay.Requirements)) lines.Add($"写作要求：{essay.Requirements.Trim()}");
        }
        else if (context.WorkMode == GradingWorkMode.Dictation)
        {
            var dict = context.DictationConfig ?? new DictationGradingConfig();
            lines.Add($"批改类型：默写 / 听写（{(dict.Subject == DictationSubject.English ? "英语听写" : "语文默写")}）");
            lines.Add($"核对严格度：{(dict.Strictness == DictationStrictness.ExactCharacter ? "严格核对错别字/漏字/大小写" : "宽容标点与英语大小写")}");
            if (!string.IsNullOrWhiteSpace(dict.SourceTopic)) lines.Add($"默写主题：{dict.SourceTopic.Trim()}");
            if (!string.IsNullOrWhiteSpace(dict.CustomGuidance)) lines.Add($"补充说明：{dict.CustomGuidance.Trim()}");
            if (dict.Items is { Count: > 0 })
            {
                lines.Add("标准默写/听写清单：");
                foreach (var d in dict.Items)
                {
                    var p = string.IsNullOrWhiteSpace(d.Prompt) ? string.Empty : $"（提示：{d.Prompt.Trim()}）";
                    lines.Add($"  {d.Id}. {p}{d.Answer}（{d.Score:G}分）");
                }
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var noAnswer = item.Question.Answer is null || source == GradingAnswerSource.AiSolved;
            var answer = noAnswer
                ? (context.WorkMode == GradingWorkMode.Essay ? "（作文按写作要求与评分标准综合评估）" : "（未提供，请自行解题）")
                : item.Question.Answer!;
            lines.Add($"第 {i + 1} 项：页号 {item.PageIndex}，题号 {item.Question.Id}");
            lines.Add(context.WorkMode == GradingWorkMode.AnswerCard
                ? $"原卷题目：{item.Question.Label}"
                : $"题目：{item.Question.Label}");
            lines.Add($"标准答案：{answer}");
            if (!string.IsNullOrWhiteSpace(item.Question.Rubric))
                lines.Add($"评分细则：{item.Question.Rubric.Trim()}");
            lines.Add($"分值：{item.Question.Score:G}");
        }
        if (source == GradingAnswerSource.AiSolved && context.WorkMode is GradingWorkMode.Paper or GradingWorkMode.AnswerCard)
            lines.Add("以上各项都没有标准答案，请逐项自行解题，并把你算出的结果填进对应的 model_solved_answer 与 correct_answer。");
        lines.Add(context.WorkMode switch
        {
            GradingWorkMode.AnswerCard => "请按顺序批改每张答题卡截图对应的作答，结合原卷题目与标准答案，在 results 数组中按文本顺序给出每一项的结论。",
            GradingWorkMode.Essay => "请按顺序评阅每篇作文截图，在 results 数组中按文本顺序给出建议得分、亮点与修改建议及落笔位置。",
            GradingWorkMode.Dictation => "请按顺序逐条核对每份默写/听写截图，多条时在对应项 sub_marks 列出逐条判定与坐标。",
            _ => "请按顺序批改每张截图对应的题目，results 数组按文本顺序给出每一项的结论。",
        });
        if (context.Policy is { } policy)
            lines.Add(policy.BuildPromptInstructions());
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
