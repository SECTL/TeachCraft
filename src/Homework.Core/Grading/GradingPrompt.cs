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
        9. 完全空白返回 blank；填空横线上极短的手写单词或数字（如 to、and、200、a、3）请仔细核查，切勿误判为 blank。
        10. 精准定位学生手写答案在当前截图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0，允许短词/单字宽高小于 0.05），用于把批改勾叉直接打在学生答案上（紧贴真实手写字迹，不要框到印刷题号或空横线尾端）；有过程时优先框住最终作答/结论所在位置；完全空白填 null。
        11. 【多空填空与多小问绝不漏标】若一道大题包含多个小问（如 (1)(2)(3)、①②③）或多个独立填空横线，**除了完全空白未写的空之外，每一个有作答的填空都必须按从左到右、从上到下的顺序在 sub_marks 中列出独立判定与精准作答坐标**（例如 [{"label":"(1)","student_answer":"...","verdict":"correct","answer_rect":[0.2,0.5,0.2,0.1]}, ...]），空白未写空填 {"label":"(2)","student_answer":null,"verdict":"blank","answer_rect":null}，绝不漏掉任何有作答的填空；只有单个作答时填 []。
        12. 若该题属于语文/英语作文、书面表达、看图写作或短文写作大题（要求学生写完整短文或段落），请将 is_essay 置为 true；普通选择、填空、简答、计算、作图题一律填 false。

        输出 JSON 必须包含以下键：
        {"student_answer": "原样转录，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你自己解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": [], "is_essay": false}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>答题卡模式系统提示：截图仅含学生答题卡作答区，须结合文本中的原卷题目、标准答案与细则综合判分。</summary>
    public const string AnswerCardSystem = """
        你是一位经验丰富的中国中学理科教师，正在批改**学生答题卡**。
        用户会给你原试卷的背景、该题在原试卷上的完整题面/选项/条件、可能提供的标准答案与评分细则，
        以及学生在**答题卡**上对应题号的作答区域截图（截图里通常只有题号、选择题涂卡格或主观题空白作答框与学生填涂/手写内容，没有印刷的原卷题目）。

        规则：
        1. 优先读懂文本提供的「原卷背景」「原卷题目」和「评分细则」；若本次同时附带了标注为【原卷参考图】的图片，务必直接看原图核对题干、选项、几何图/电路图/函数图像/表格等关键视觉条件（不要把原卷参考图当作学生作答），再在标注为【学生答题卡作答区】的截图中只辨认学生真正填涂或手写的部分（印刷边框与空选项字母不是答案）。
        2. 无论是否提供标准答案，你都必须根据原卷题目自己解一遍这道题，把结果填进 model_solved_answer；即使已给标准答案也要解，不得留空。
        3. 提供了标准答案时，以标准答案为准判定学生答题卡作答的对错，并把它回填进 correct_answer。
        4. 选择题涂卡：识别实际涂黑/勾选/写出的选项（例如只涂黑 B 则填 B）；若当前框是整块集中选择题涂卡区（如 1–7 题或 1–10 题合框），请将 is_objective 置为 true，按列优先顺序（左列从上到下，再右列从上到下）逐题识别每道小题的涂卡项，并在 sub_marks 中按题号逐题给出 label（题号）、student_answer（填涂字母如 "B"，未涂填 null）、verdict 与紧贴填涂方格的裁图内归一化坐标 answer_rect（如 [{"label":"1","student_answer":"B","verdict":"correct","answer_rect":[0.08,0.08,0.09,0.14]}, ...]），允许宽/高小于 0.05；全对判 correct、部分对判 partial、全错判 incorrect，并在 reason 列出各错题号与应得总分；完全未涂返回 blank；多个选项涂改不清或重涂无法辨认时，将 needs_manual_review 置为 true 并在 review_reason 说明。
        5. 等价形式算对：3V 与 3.0V、1/2 与 0.5、x=3 与 3；单位写错（例如把 V 写成 Ω）算 incorrect 或 partial，并在 reason 里指出。
        6. 解答题计算过程有错但最终答案正确或只写对部分步骤，结合原卷题目与评分细则判 partial；漏答小问算 partial 并在 reason 指明漏问。
        7. 作图题 / 实物连线题 / 电路图补全题：只要学生的连接拓扑、元器件符号、接线柱正负与量程选择、滑片调节方向、串并联关系及导线不交叉等均符合题目全部要求，**等效连接同样判 correct**（不要因为走线形状、绕线位置或画法与参考图不同而判错）；但只要对导线连接端点、接线柱/量程、正负极性或是否交叉存在任何不确定，务必将 needs_manual_review 置为 true 并在 review_reason 说明，切勿猜测给分。
        8. 字迹潦草到无法可靠判断时，把 needs_manual_review 置为 true，并在 review_reason 里说明原因，绝不强行给出判定；看不清的内容不要猜，如实说看不清。
        9. 精准定位学生答题卡填涂/手写答案在当前截图内的归一化坐标填进 answer_rect（[x, y, width, height]，范围 0.0 到 1.0，允许短词/数字宽高小于 0.05），紧贴学生真实手写字迹（不要框印刷题号或空白尾端）；横线上极短单词或数字（如 to、and、200）请仔细辨认，切勿误判为 blank；完全空白填 null。
        10. 【多空填空与多小问绝不漏标】若一道大题包含多个小问（如 (1)(2)(3)）或多个填空作答区，**除了完全空白未写的空之外，每一个有作答的填空都必须在 sub_marks 中按从左到右、从上到下的顺序逐空给出判定与精准作答位置**（[{"label":"(1)","student_answer":"...","verdict":"correct","answer_rect":[x,y,w,h]}, ...]），空白未写空填 {"label":"(2)","student_answer":null,"verdict":"blank","answer_rect":null}，绝不漏标；只有一个作答时填 []。
        11. 若该题属于语文/英语作文、书面表达、看图写作或短文写作大题，请将 is_essay 置为 true；其余普通题一律填 false。

        输出 JSON 必须包含以下键：
        {"student_answer": "辨认出的填涂选项或手写作答，看不清填 null", "correct_answer": "标准答案；用户未提供时填你自己算出的", "model_solved_answer": "你根据原卷题目解题的结果，必须填写", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "结合原卷题目的一句话说明", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": [], "is_objective": false, "is_essay": false}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>作文批改系统提示：按科目、体裁、鼓励/考试评分标准、字数与写作要求评阅作文并给出建议与落笔坐标。</summary>
    public const string EssaySystem = """
        你是一位经验丰富的中国中学语文/英语作文教师，正在批改学生手写作文。
        用户会给你本次作文的科目（语文/英语）、任务标题、作文体裁、评分标准（宽松鼓励模式 或 严格考试模式）、总分、字数/词数要求、写作要求与题目，以及学生作文手写区域截图。

        规则：
        1. 认真辨认并通读学生手写作文内容，客观摘录关键句或整体概要放进 student_answer（不可辨认部分标注 [看不清]）；若几乎空白或仅写标题返回 blank。
        2. 结合评分标准评判：
           - 「宽松（鼓励模式）」：充分发掘立意亮点、真情实感与精彩句段，对轻微错别字/小语法瑕疵适当宽容，主要给鼓励性评价与可落地的润色建议；满足基本要求通常判 correct 或高分 partial。
           - 「严格（考试模式）」：严格对标审题立意、文章体裁、结构逻辑、语言表达、错别字/语法拼写错误及字数要求；存在偏题、结构松散、字数明显不足或较多错别字时判 partial 或 incorrect，并在 reason 中点明具体扣分点与建议得分（如「建议 42/50 分：…」）。
        3. 在 reason 中用简明中文写出总评：建议得分、亮点一句 + 主要改进建议（如错别字、语法或审题建议），并把评分要点或满分依据填入 model_solved_answer / correct_answer。
        4. 字迹过于潦草导致大面积无法辨认时，将 needs_manual_review 置为 true 并在 review_reason 说明原因，绝不强行给出判定；看不清的内容不要猜。
        5. 定位作文正文收尾或最关键评阅位置到 answer_rect（[x, y, width, height]，0.0 到 1.0），用于印出总评留痕；若有 2–3 个清晰分布的亮点或失分句段，可在 sub_marks 中给出最多 3 个对应句段的局部判定与 answer_rect，方便在作文行间直接标出 ✓ 或 ✕；否则 sub_marks 填 []。

        输出 JSON 必须包含以下键：
        {"student_answer": "学生作文核心摘要或首尾关键句辨认", "correct_answer": "本次作文满分与评分要点概括", "model_solved_answer": "按评分标准建议得分与写作评估总结", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "建议得分+亮点与修改建议", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>默写/听写系统提示：逐条比对字词/古诗文/单词拼写，对错别字、漏字、添字精准留痕。</summary>
    public const string DictationSystem = """
        你是一位严谨细致的中学教师，正在批改学生的【默写 / 听写】作业（语文古诗文名句、现代字词，或英语单词、短语、句型听写）。
        用户会给你默写主题、批改严格度（严格核对错别字/漏字/大小写 或 宽容标点与首字母大小写）、标准答案清单及分值，以及学生默写纸的截图。

        规则：
        1. 只识别学生手写默写的内容，忽略印刷题号、横线或提示语；无法辨认不要猜，字迹模糊无法核对时将 needs_manual_review 置为 true 并写明 review_reason，绝不强行给出判定。
        2. 逐条对照标准清单核对学生手写：
           - 「严格核对」：任何错别字（如把“暮”写成“慕”）、漏字、添字、颠倒字序、英语字母拼写错误或大小写不符，均判该条 incorrect，并在 reason 中点名错字与漏字位置。
           - 「宽容细节」：核心字词/单词拼写正确即判 correct，忽略标点符号或英语首字母大小写差异。
        3. 若全部正确判 correct；若部分条目写对、部分写错或漏写判 partial；全部写错判 incorrect；整区域完全空白返回 blank。
        4. 将对照结果填入 student_answer（转录学生实际默写内容）与 correct_answer（对应标准词句），model_solved_answer 填标准答案清单校验汇总。
        5. 【核心要求】当截图包含多条默写/听写内容时，务必按顺序在 sub_marks 中为**每一条**输出独立判定与该条学生手写答案在图中的归一化位置 answer_rect（例如 [{"label":"1","verdict":"correct","answer_rect":[0.15,0.12,0.35,0.06]}, {"label":"2","verdict":"incorrect","answer_rect":[0.15,0.20,0.35,0.06]}]），使每一个单词/诗句旁边都打上自己的 ✓ 或 ✕；若确只有单条作答，填 answer_rect 并设 sub_marks 为 []。

        输出 JSON 必须包含以下键：
        {"student_answer": "逐条转录学生手写内容", "correct_answer": "对应标准默写内容", "model_solved_answer": "逐条核对结论", "verdict": "correct|incorrect|partial|blank|unreadable", "confidence": 0.0到1.0, "reason": "点明写对条数及错别字/漏字/拼写错误详情", "needs_manual_review": false, "review_reason": null, "answer_rect": [0.35, 0.55, 0.25, 0.18], "sub_marks": []}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>
    /// 构造用户消息：题面、标准答案（或「（未提供，请自行解题）」）与分值。
    /// </summary>
    public static string BuildUser(GradingQuestion question, GradingAnswerSource source) =>
        BuildUser(question, source, new GradingRunContext());

    /// <summary>
    /// 构造用户消息（支持原卷作答与答题卡作答两种载体）：答题卡模式下会明确附带原卷背景、原卷题目与评分细则。
    /// </summary>
    public static string BuildUser(
        GradingQuestion question,
        GradingAnswerSource source,
        GradingWorkMode workMode,
        string? paperContext = null) =>
        BuildUser(question, source, new GradingRunContext(workMode, paperContext));

    /// <summary>构造用户消息：按 <see cref="GradingRunContext"/> 附带答题卡 / 作文 / 默写听写专项要求。</summary>
    public static string BuildUser(
        GradingQuestion question,
        GradingAnswerSource source,
        GradingRunContext context)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(context);

        if (context.WorkMode == GradingWorkMode.Essay)
        {
            var essay = context.EssayConfig ?? new EssayGradingConfig();
            var subjectText = essay.Subject == EssaySubject.English ? "英语作文" : "语文作文";
            var strictText = essay.Strictness == EssayGradingStrictness.Lenient
                ? "宽松（鼓励模式：突出亮点，对轻微细节从宽）"
                : "严格（考试模式：按审题、结构、表达、错别字与字数严格扣分）";
            var total = essay.TotalScore > 0 ? essay.TotalScore : question.Score;
            var lines = new List<string>
            {
                $"批改类型：作文批改（{subjectText}）",
                $"评分标准：{strictText}",
                $"作文总分：{total:G} 分",
            };
            if (!string.IsNullOrWhiteSpace(essay.Genre))
                lines.Add($"作文体裁：{essay.Genre.Trim()}");
            if (essay.MinWordCount is > 0)
                lines.Add($"字数/词数要求：不少于 {essay.MinWordCount.Value} {(essay.Subject == EssaySubject.English ? "词" : "字")}");
            if (!string.IsNullOrWhiteSpace(question.Label))
                lines.Add($"题目/标题：{question.Label.Trim()}");
            if (!string.IsNullOrWhiteSpace(essay.Requirements))
                lines.Add($"写作要求：{essay.Requirements.Trim()}");
            if (!string.IsNullOrWhiteSpace(question.Rubric))
                lines.Add($"附加评分细则：{question.Rubric.Trim()}");
            lines.Add("请结合以上要求评阅截图中学生的手写作文，给出建议得分、评价建议及落笔位置。");
            return string.Join("\n", lines);
        }

        if (context.WorkMode == GradingWorkMode.Dictation)
        {
            var dict = context.DictationConfig ?? new DictationGradingConfig();
            var subjectText = dict.Subject == DictationSubject.English ? "英语听写（单词/短语/句子）" : "语文默写（字词/古诗文）";
            var strictText = dict.Strictness == DictationStrictness.ExactCharacter
                ? "严格核对（错别字、漏字、添字、拼写及大小写差异均计错）"
                : "宽容细节（核心字词拼写准确即对，忽略标点与英语首字母大小写）";
            var lines = new List<string>
            {
                $"批改类型：默写 / 听写（{subjectText}）",
                $"核对严格度：{strictText}",
            };
            if (!string.IsNullOrWhiteSpace(dict.SourceTopic))
                lines.Add($"默写主题/范围：{dict.SourceTopic.Trim()}");
            if (!string.IsNullOrWhiteSpace(dict.CustomGuidance))
                lines.Add($"补充说明：{dict.CustomGuidance.Trim()}");
            lines.Add($"区域说明：{question.Label}");
            if (dict.Items is { Count: > 0 } && question.Id == "1" && (question.Answer?.Contains('\n') == true || dict.Items.Count > 1))
            {
                lines.Add("标准默写/听写清单：");
                foreach (var item in dict.Items)
                {
                    var promptPart = string.IsNullOrWhiteSpace(item.Prompt) ? string.Empty : $"（提示：{item.Prompt.Trim()}）";
                    lines.Add($"  {item.Id}. {promptPart}{item.Answer}（{item.Score:G}分）");
                }
                lines.Add("请逐条对照学生手写内容判分，并在 sub_marks 中为每一条分别标出判定与手写位置 answer_rect。");
            }
            else
            {
                lines.Add($"标准答案：{(question.Answer ?? "（未提供，请自行核对原文）")}");
                lines.Add($"分值：{question.Score:G}");
                if (!string.IsNullOrWhiteSpace(question.Rubric))
                    lines.Add($"细则：{question.Rubric.Trim()}");
                lines.Add("请对照标准答案逐字逐词批改截图中的默写/听写内容；若图内含多条默写，请在 sub_marks 逐条给出判定与定位。");
            }
            return string.Join("\n", lines);
        }

        var noAnswer = question.Answer is null || source == GradingAnswerSource.AiSolved;
        var answer = noAnswer ? "（未提供，请自行解题）" : question.Answer!;
        var defaultLines = new List<string>();
        if (context.WorkMode == GradingWorkMode.AnswerCard)
        {
            defaultLines.Add("作答载体：学生答题卡（截图内通常仅含题号、填涂格或手写解答，不含原卷题面，请根据下方原卷信息判分）");
            if (!string.IsNullOrWhiteSpace(context.PaperContext))
                defaultLines.Add($"原卷背景：{context.PaperContext.Trim()}");
            defaultLines.Add($"原卷题目（题 {question.Id}）：{question.Label}");
        }
        else
        {
            defaultLines.Add($"题目：{question.Label}");
        }

        defaultLines.Add($"标准答案：{answer}");
        if (!string.IsNullOrWhiteSpace(question.Rubric))
            defaultLines.Add($"评分细则：{question.Rubric.Trim()}");
        defaultLines.Add($"分值：{question.Score:G}");

        if (source == GradingAnswerSource.AiSolved)
            defaultLines.Add("本题没有标准答案，请自行解题，并把你算出的结果填进 model_solved_answer 与 correct_answer。");
        defaultLines.Add(context.WorkMode == GradingWorkMode.AnswerCard
            ? "请结合原卷题目与标准答案，批改截图里学生在答题卡上的作答。"
            : "请批改截图里这道题的学生手写作答。");
        if (context.Policy is { } policy)
            defaultLines.Add(policy.BuildPromptInstructions());
        return string.Join("\n", defaultLines);
    }
}
