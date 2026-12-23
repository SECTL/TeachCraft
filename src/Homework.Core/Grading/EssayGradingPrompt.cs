using System.Globalization;
using System.Text.Json;
using Homework.Core.Recognition;

namespace Homework.Core.Grading;

/// <summary>
/// 试卷内嵌作文 / 独立作文的深度精批提示词与结构化 JSON 解析器（纯函数）。
/// 一次调用产出完整结构化 <see cref="EssayEvaluationReport"/>（含总评、5 维星级评分、优点、修改建议、
/// 字词纠错、佳句赏析、提升建议、病句修改、全文润色与自定义要求反馈），供后续本机实时重排重绘。
/// </summary>
public static class EssayGradingPrompt
{
    /// <summary>深度作文精批系统提示词：以「只输出一个 JSON 对象，不要 Markdown 代码块」结尾。</summary>
    public const string DeepEssaySystem = """
        你是一位资深且严谨细致的中国中学语文 / 英语作文阅卷专家与写作指导教师，正在批改学生手写作文（可能来自综合试卷中的书面表达/写作大题，或独立作文纸）。
        用户会给你作文科目（语文/英语）、作文体裁、评分标准（严格考试模式 或 宽松鼓励模式）、满分分值、字数/词数要求、题目/要求（若附带【原卷参考图】，请仔细核对图中的思维导图、提纲、图画与文字要求，但绝不把参考图当成学生作答），以及学生手写作文区的高清截图。

        规则：
        1. 认真通读并逐句辨认学生手写作文内容，客观转录进 essay_report.transcribed_text（极个别无法辨认处标注 [看不清]，绝不胡乱编造）；若作文区几乎空白或仅抄标题，verdict 填 "blank"、earned_score 填 0。
        2. 若大面积字迹模糊/严重歪斜/截断导致无法可靠评阅，必须将 needs_manual_review 置为 true 并在 review_reason 说明原因，绝不强行编造评语。
        3. 结合评分标准给出精准且有区分度的实得分 earned_score（允许 0.5 分步进，0 到 max_score）与 grade_label（如 A+ / A / B+ / B / C / D）：
           - 「严格（考试模式）」：对照中考/高考评分档次，严格核查审题立意、要点覆盖（如思维导图全部要点）、体裁格式、语法/错别字、衔接逻辑与字词数；漏要点、语法错误较多或字数不足须按标准扣分。
           - 「宽松（鼓励模式）」：充分肯定立意亮点与真诚表达，对轻微瑕疵适当从宽，但仍客观指出具体可改进处。
        4. 一次性输出完整结构化 essay_report（教师后续可按需隐藏部分模块，请保证每个字段内容详实且紧扣该生真实作文，严禁空泛套话）：
           - dimensions：固定 5 个维度（语文：内容切题、中心立意、文本选材、谋篇布局、语言表达；英语：内容要点、词汇运用、语法准确、篇章连贯、表达亮点），每项含 name、score、max_score、stars（1–5 整数）。
           - overall_comment：2–4 句综合总评（切题度、主要亮点、最需改进的核心方向）。
           - strengths：2–3 条优点，每条含简短 tag（2–6 字，如“要点齐全”“细节生动”）与 detail（结合学生原文具体说明）。
           - revision_suggestions：2–3 条修改建议，每条含简短 tag 与可落地的 detail。
           - word_corrections：学生实际出现的错别字、英语拼写错误、词形/时态/单复数错误列表（每条含 original、correction、note；无错误返回 []）。
           - good_sentences：1–3 处学生原文中的佳句或较佳表达（original_sentence 摘自学生原文，comment 为精辟点评）。
           - upgrade_suggestions：1–3 处表达平淡或可升格的句段（original_sentence、comment 为提升思路、revised_sentence 为更佳表达示范）。
           - sentence_fixes：1–3 处学生原文中的病句或明显语法错误（original_sentence、revised_sentence 为修改方案、comment 为精炼点评；无明显病句返回 []）。
           - polished_essay：在保留学生核心立意与要点前提下生成的完整「全文润色」示范稿（英语作文用自然地道的中考/高考英语写作，语文作文保持原素材提升结构与文采）。
           - custom_requirement_feedback：若老师提供了写作/自定义要求，简明核对完成情况；未提供填 null。
        5. 顶层 verdict 按得分率合理映射（得分率 ≥ 85% 填 "correct"，> 0 填 "partial"，0 分填 "incorrect"，空白填 "blank"），reason 写 1–2 句精炼总评（含建议分与核心优缺点），answer_rect 给出作文区右上方或结尾适合印轻量分数/等级的归一化坐标 [x, y, w, h]。

        输出 JSON 必须严格包含以下结构：
        {"student_answer":"学生作文前两句或核心摘要","correct_answer":"评分要点与要点覆盖说明","model_solved_answer":"建议得分与总评摘要","verdict":"partial","confidence":0.92,"reason":"建议 12.5/15 分（B+）：要点齐全，注意一般过去时与词形变化。","needs_manual_review":false,"review_reason":null,"answer_rect":[0.72,0.06,0.22,0.14],"sub_marks":[],"is_essay":true,"essay_report":{"subject":"English","earned_score":12.5,"max_score":15,"grade_label":"B+","detected_genre":"演讲稿","detected_word_count":86,"detected_title":"My Favourite Musician—Lang Lang","transcribed_text":"学生手写作文完整转录","dimensions":[{"name":"内容要点","score":2.5,"max_score":3,"stars":4},{"name":"词汇运用","score":2.5,"max_score":3,"stars":4},{"name":"语法准确","score":2.0,"max_score":3,"stars":3},{"name":"篇章连贯","score":2.5,"max_score":3,"stars":4},{"name":"表达亮点","score":3.0,"max_score":3,"stars":5}],"overall_comment":"综合总评内容","strengths":[{"tag":"要点完整","detail":"覆盖了思维导图全部三个方面。"}],"revision_suggestions":[{"tag":"时态统一","detail":"叙述过去经历时注意动词过去式一致。"}],"word_corrections":[{"original":"practise","correction":"practiced","note":"叙述过去经历应用过去式"}],"good_sentences":[{"original_sentence":"...","comment":"句式自然，过渡流畅。"}],"upgrade_suggestions":[{"original_sentence":"...","comment":"可改用高级句型增强感染力。","revised_sentence":"..."}],"sentence_fixes":[{"original_sentence":"...","revised_sentence":"...","comment":"主谓一致修正。"}],"polished_essay":"完整润色范文","custom_requirement_feedback":null}}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    public static string BuildDeepUser(
        GradingQuestion question,
        EssayGradingConfig essay,
        GradingRunContext context)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(essay);
        ArgumentNullException.ThrowIfNull(context);

        var subjectText = essay.Subject == EssaySubject.English ? "英语作文" : "语文作文";
        var strictText = essay.Strictness == EssayGradingStrictness.Lenient
            ? "宽松（鼓励模式：肯定亮点与真情实感，轻微瑕疵从宽）"
            : "严格（考试模式：按审题要点、结构逻辑、语法/错别字与字词数严格评分）";
        var total = essay.TotalScore > 0d ? essay.TotalScore : (question.Score > 0d ? question.Score : (essay.Subject == EssaySubject.English ? 15d : 50d));
        var wordUnit = essay.Subject == EssaySubject.English ? "词" : "字";

        var lines = new List<string>
        {
            $"批改任务：深度作文精批（{subjectText}）",
            $"评分标准：{strictText}",
            $"作文满分：{total:0.##} 分",
        };

        if (!string.IsNullOrWhiteSpace(context.PaperContext))
            lines.Add($"原卷背景：{context.PaperContext.Trim()}");
        if (!string.IsNullOrWhiteSpace(essay.Genre))
            lines.Add($"作文体裁：{essay.Genre.Trim()}");
        if (essay.MinWordCount is > 0)
            lines.Add($"最低字/词数要求：不少于 {essay.MinWordCount.Value} {wordUnit}");
        if (!string.IsNullOrWhiteSpace(question.Label))
            lines.Add($"题目与题干（题 {question.Id}）：{question.Label.Trim()}");
        if (!string.IsNullOrWhiteSpace(essay.Requirements))
            lines.Add($"写作要求与自定义要求：{essay.Requirements.Trim()}");
        if (!string.IsNullOrWhiteSpace(question.Rubric) &&
            !string.Equals(question.Rubric.Trim(), essay.Requirements?.Trim(), StringComparison.Ordinal))
            lines.Add($"评分细则：{question.Rubric.Trim()}");
        if (!string.IsNullOrWhiteSpace(question.Answer))
            lines.Add($"参考范文/要点参考：{question.Answer.Trim()}");

        lines.Add($"请仔细辨认截图中学生的手写{subjectText}，按要求一次性输出完整结构化 JSON（含 essay_report 全部维度、总评、优点、修改建议、字词纠错、旁批评点与全文润色）。");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 解析深度作文精批结果；解析失败回落可复核的 Unreadable，绝不抛异常。
    /// 若模型省略部分子字段，安全补齐分数、满分、维度与等级标签，确保后续渲染不崩溃。
    /// </summary>
    public static GradingResult ParseDeepResult(
        string? content,
        GradingQuestion question,
        EssayGradingConfig essay)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(essay);

        var maxScore = essay.TotalScore > 0d
            ? essay.TotalScore
            : (question.Score > 0d ? question.Score : (essay.Subject == EssaySubject.English ? 15d : 50d));

        if (string.IsNullOrWhiteSpace(content))
        {
            return GradingResult.Unreadable("作文精批服务未返回内容，请人工复核。") with
            {
                Rect = question.Rect,
                Score = 0d,
                MaxScore = maxScore,
                IsEssay = true,
            };
        }

        var baseResult = GradingResult.FromJson(content);
        if (baseResult.Verdict == GradingVerdict.Unreadable && baseResult.EssayReport is null)
        {
            return baseResult with
            {
                Rect = question.Rect,
                Score = 0d,
                MaxScore = maxScore,
                IsEssay = true,
            };
        }

        var report = baseResult.EssayReport ?? TryExtractReportFallback(content, essay, maxScore, baseResult);
        if (report is null)
        {
            // 模型仅返回基础 JSON 而缺少 essay_report 时，用已有 reason/student_answer 兜底构造一份可用报告。
            var fallbackEarned = baseResult.Verdict switch
            {
                GradingVerdict.Correct => maxScore,
                GradingVerdict.Partial => Math.Round(maxScore * 0.7d, 1),
                _ => 0d,
            };
            var ratio = maxScore > 0d ? fallbackEarned / maxScore : 0d;
            report = new EssayEvaluationReport(
                Subject: essay.Subject,
                EarnedScore: fallbackEarned,
                MaxScore: maxScore,
                GradeLabel: null,
                DetectedGenre: essay.Genre,
                DetectedWordCount: null,
                DetectedTitle: null,
                TranscribedText: baseResult.StudentAnswer,
                Dimensions: EssayEvaluationReport.DefaultDimensions(essay.Subject, ratio, maxScore),
                OverallComment: baseResult.Reason ?? baseResult.ModelSolvedAnswer);
        }
        else
        {
            var effectiveMax = report.MaxScore > 0d ? report.MaxScore : maxScore;
            var effectiveEarned = baseResult.Verdict == GradingVerdict.Blank
                ? 0d
                : Math.Clamp(Math.Round(report.EarnedScore, 2), 0d, effectiveMax);
            var ratio = effectiveMax > 0d ? effectiveEarned / effectiveMax : 0d;
            var dims = report.Dimensions is { Count: > 0 }
                ? report.Dimensions
                : EssayEvaluationReport.DefaultDimensions(report.Subject, ratio, effectiveMax);
            report = report with
            {
                MaxScore = effectiveMax,
                EarnedScore = effectiveEarned,
                Dimensions = dims,
                GradeLabel = report.ResolveGradeLabel(),
            };
        }

        var finalVerdict = baseResult.Verdict;
        if (finalVerdict is not (GradingVerdict.Blank or GradingVerdict.Unreadable) && report.MaxScore > 0d)
        {
            var ratio = report.EarnedScore / report.MaxScore;
            finalVerdict = ratio >= 0.85d
                ? GradingVerdict.Correct
                : report.EarnedScore > 0d
                    ? GradingVerdict.Partial
                    : GradingVerdict.Incorrect;
        }

        var summaryReason = !string.IsNullOrWhiteSpace(baseResult.Reason)
            ? baseResult.Reason
            : !string.IsNullOrWhiteSpace(report.OverallComment)
                ? $"{report.BuildHeadlineSummary()}：{report.OverallComment}"
                : report.BuildHeadlineSummary();

        return baseResult with
        {
            Verdict = finalVerdict,
            Rect = question.Rect,
            Score = report.EarnedScore,
            MaxScore = report.MaxScore,
            Reason = summaryReason,
            IsEssay = true,
            EssayReport = report,
        };
    }

    internal static EssayEvaluationReport? ParseReportElement(JsonElement node, EssaySubject defaultSubject, double defaultMaxScore)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;

        var subjectRaw = ReadString(node, "subject");
        var subject = string.Equals(subjectRaw, "English", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(subjectRaw, "英语", StringComparison.OrdinalIgnoreCase)
            ? EssaySubject.English
            : string.Equals(subjectRaw, "Chinese", StringComparison.OrdinalIgnoreCase)
              || string.Equals(subjectRaw, "语文", StringComparison.OrdinalIgnoreCase)
                ? EssaySubject.Chinese
                : defaultSubject;

        var maxScore = ReadDouble(node, "max_score") ?? ReadDouble(node, "maxScore") ?? defaultMaxScore;
        if (maxScore <= 0d) maxScore = defaultMaxScore > 0d ? defaultMaxScore : (subject == EssaySubject.English ? 15d : 50d);

        var earnedScore = ReadDouble(node, "earned_score")
                          ?? ReadDouble(node, "earnedScore")
                          ?? ReadDouble(node, "score")
                          ?? 0d;
        earnedScore = Math.Clamp(earnedScore, 0d, maxScore);

        var gradeLabel = ReadString(node, "grade_label") ?? ReadString(node, "gradeLabel") ?? ReadString(node, "grade");
        var detectedGenre = ReadString(node, "detected_genre") ?? ReadString(node, "detectedGenre") ?? ReadString(node, "genre");
        var detectedWordCount = ReadInt(node, "detected_word_count") ?? ReadInt(node, "detectedWordCount") ?? ReadInt(node, "word_count");
        var detectedTitle = ReadString(node, "detected_title") ?? ReadString(node, "detectedTitle") ?? ReadString(node, "title");
        var transcribed = ReadString(node, "transcribed_text") ?? ReadString(node, "transcribedText");
        var overall = ReadString(node, "overall_comment") ?? ReadString(node, "overallComment") ?? ReadString(node, "summary");
        var polished = ReadString(node, "polished_essay") ?? ReadString(node, "polishedEssay");
        var customFeedback = ReadString(node, "custom_requirement_feedback") ?? ReadString(node, "customRequirementFeedback");

        var dimensions = ReadDimensions(node);
        var strengths = ReadHighlightPoints(node, "strengths", "亮点");
        var revisionSuggestions = ReadHighlightPoints(node, "revision_suggestions", "建议", "revisionSuggestions");
        var wordCorrections = ReadWordCorrections(node);
        var goodSentences = ReadMarginNotes(node, "good_sentences", "goodSentences");
        var upgradeSuggestions = ReadMarginNotes(node, "upgrade_suggestions", "upgradeSuggestions");
        var sentenceFixes = ReadMarginNotes(node, "sentence_fixes", "sentenceFixes");

        return new EssayEvaluationReport(
            Subject: subject,
            EarnedScore: earnedScore,
            MaxScore: maxScore,
            GradeLabel: Clean(gradeLabel),
            DetectedGenre: Clean(detectedGenre),
            DetectedWordCount: detectedWordCount is > 0 ? detectedWordCount : null,
            DetectedTitle: Clean(detectedTitle),
            TranscribedText: Clean(transcribed),
            Dimensions: dimensions,
            OverallComment: Clean(overall),
            Strengths: strengths,
            RevisionSuggestions: revisionSuggestions,
            WordCorrections: wordCorrections,
            GoodSentences: goodSentences,
            UpgradeSuggestions: upgradeSuggestions,
            SentenceFixes: sentenceFixes,
            PolishedEssay: Clean(polished),
            CustomRequirementFeedback: Clean(customFeedback));
    }

    private static EssayEvaluationReport? TryExtractReportFallback(
        string json, EssayGradingConfig essay, double maxScore, GradingResult baseResult)
    {
        try
        {
            var first = json.IndexOf('{');
            var last = json.LastIndexOf('}');
            if (first < 0 || last <= first) return null;
            using var doc = JsonDocument.Parse(json[first..(last + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("essay_report", out var snake))
                return ParseReportElement(snake, essay.Subject, maxScore);
            if (root.TryGetProperty("essayReport", out var camel))
                return ParseReportElement(camel, essay.Subject, maxScore);

            // 若模型直接把 essay_report 字段平铺在顶层，也宽容兼容。
            if (root.TryGetProperty("overall_comment", out _) || root.TryGetProperty("polished_essay", out _) || root.TryGetProperty("dimensions", out _))
                return ParseReportElement(root, essay.Subject, maxScore);

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<EssayDimensionRating>? ReadDimensions(JsonElement root)
    {
        if (!root.TryGetProperty("dimensions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<EssayDimensionRating>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = Clean(ReadString(item, "name"));
            if (string.IsNullOrEmpty(name)) continue;
            var max = ReadDouble(item, "max_score") ?? ReadDouble(item, "maxScore") ?? 10d;
            if (max <= 0d) max = 10d;
            var score = Math.Clamp(ReadDouble(item, "score") ?? 0d, 0d, max);
            var stars = ReadInt(item, "stars") ?? Math.Clamp((int)Math.Round((score / max) * 5d, MidpointRounding.AwayFromZero), 1, 5);
            list.Add(new EssayDimensionRating(name, score, max, Math.Clamp(stars, 1, 5)));
        }
        return list.Count > 0 ? list : null;
    }

    private static IReadOnlyList<EssayHighlightPoint>? ReadHighlightPoints(
        JsonElement root, string primaryKey, string defaultTag, string? altKey = null)
    {
        if (!TryGetArray(root, out var arr, primaryKey, altKey))
            return null;
        var list = new List<EssayHighlightPoint>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = Clean(item.GetString());
                if (!string.IsNullOrEmpty(text))
                    list.Add(new EssayHighlightPoint(defaultTag, text));
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object) continue;
            var detail = Clean(ReadString(item, "detail") ?? ReadString(item, "content") ?? ReadString(item, "text"));
            if (string.IsNullOrEmpty(detail)) continue;
            var tag = Clean(ReadString(item, "tag") ?? ReadString(item, "title")) ?? defaultTag;
            list.Add(new EssayHighlightPoint(tag, detail));
        }
        return list.Count > 0 ? list : null;
    }

    private static IReadOnlyList<EssayWordCorrection>? ReadWordCorrections(JsonElement root)
    {
        if (!TryGetArray(root, out var arr, "word_corrections", "wordCorrections"))
            return null;
        var list = new List<EssayWordCorrection>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var orig = Clean(ReadString(item, "original") ?? ReadString(item, "wrong"));
            var corr = Clean(ReadString(item, "correction") ?? ReadString(item, "right"));
            if (string.IsNullOrEmpty(orig) && string.IsNullOrEmpty(corr)) continue;
            var note = Clean(ReadString(item, "note") ?? ReadString(item, "reason")) ?? string.Empty;
            list.Add(new EssayWordCorrection(orig ?? "—", corr ?? "—", note));
        }
        return list.Count > 0 ? list : null;
    }

    private static IReadOnlyList<EssayMarginNote>? ReadMarginNotes(
        JsonElement root, string primaryKey, string? altKey = null)
    {
        if (!TryGetArray(root, out var arr, primaryKey, altKey))
            return null;
        var list = new List<EssayMarginNote>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var orig = Clean(ReadString(item, "original_sentence") ?? ReadString(item, "originalSentence") ?? ReadString(item, "original"));
            var comment = Clean(ReadString(item, "comment") ?? ReadString(item, "detail") ?? ReadString(item, "analysis"));
            var revised = Clean(ReadString(item, "revised_sentence") ?? ReadString(item, "revisedSentence") ?? ReadString(item, "suggestion"));
            if (string.IsNullOrEmpty(orig) && string.IsNullOrEmpty(comment)) continue;
            list.Add(new EssayMarginNote(orig ?? "（见原文）", comment ?? string.Empty, revised));
        }
        return list.Count > 0 ? list : null;
    }

    private static bool TryGetArray(JsonElement root, out JsonElement array, params string?[] keys)
    {
        foreach (var key in keys)
        {
            if (string.IsNullOrEmpty(key)) continue;
            if (root.TryGetProperty(key, out array) && array.ValueKind == JsonValueKind.Array)
                return true;
        }
        array = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static double? ReadDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var e)) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d) && double.IsFinite(d)) return d;
        if (e.ValueKind == JsonValueKind.String &&
            double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed))
            return parsed;
        return null;
    }

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var e)) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n)) return n;
        if (e.ValueKind == JsonValueKind.String &&
            int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static string? Clean(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
