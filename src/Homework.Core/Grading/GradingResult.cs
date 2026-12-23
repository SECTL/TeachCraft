using System.Text.Json;
using Homework.Core.Recognition;

namespace Homework.Core.Grading;

/// <summary>逐题判定。Unreadable 表示无法可靠判定，必须进人工复核。</summary>
public enum GradingVerdict
{
    Correct,
    Incorrect,
    Partial,
    Blank,
    Unreadable,
}

/// <summary>
/// 大题内的单个小题 / 填空 / 作答步骤留痕：当一道框选区域包含多个小问或多项作答时，
/// 渲染层与导出层据此逐项把 ✓ / ✕ / ✓/ 直接打在对应小题答案位置上。
/// </summary>
public sealed record GradingSubMark(
    string? Label,
    GradingVerdict Verdict,
    NormalizedRect? AnswerRect = null,
    string? StudentAnswer = null);

/// <summary>
/// 一道题的批改结论。Rect / Score 由引擎从 GradingQuestion 抄进来，导出端只读本记录即可落笔。
/// <para>
/// TeacherNote 是老师对作答的评价，与模型的 Reason 分开存；ShowScore 来自模板 ScoreMode，
/// 随结果走，导出端据此决定印不印分数；IsManual 表示老师逐题确认过的结论，批量操作不算；
/// SubMarks 不为空时可在同一道大题内为各小题分别落笔打勾或打叉。
/// </para>
/// </summary>
public sealed record GradingResult(
    GradingVerdict Verdict,
    string? StudentAnswer,
    string? CorrectAnswer,
    string? ModelSolvedAnswer,
    double? Confidence,
    string? Reason,
    string Model,
    DateTimeOffset GradedAt,
    NormalizedRect Rect,
    double Score,
    bool Unstable = false,
    bool NeedsManualReview = false,
    string? ReviewReason = null,
    string? TeacherNote = null,
    bool ShowScore = true,
    bool IsManual = false,
    NormalizedRect? AnswerRect = null,
    IReadOnlyList<GradingSubMark>? SubMarks = null,
    double? MaxScore = null,
    string? StepBreakdown = null,
    bool? IsObjective = null,
    bool IsEssay = false,
    EssayEvaluationReport? EssayReport = null)
{
    /// <summary>落笔优先锚定区域：已知学生作答框时直接落在答案上，否则回退到整道题区域。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NormalizedRect EffectiveMarkRect =>
        AnswerRect is { IsUsableSubMark: true } ans ? ans.Clamp()
        : SubMarks?.FirstOrDefault(s => s.AnswerRect is { IsUsableSubMark: true })?.AnswerRect is { IsUsableSubMark: true } subAns ? subAns.Clamp()
        : Rect;
    /// <summary>
    /// 把一页的批改结果序列化成云存档旁车 JSON（枚举写成名字，方便老师日后打开阅读）；
    /// 没有结果时返回 null，不产出空旁车。云存档入口（todo 31）用它组装 <see cref="CloudArchivePaper"/>。
    /// </summary>
    public static string? ToJson(IReadOnlyDictionary<string, GradingResult>? grading)
    {
        if (grading is null || grading.Count == 0) return null;
        return JsonSerializer.Serialize(grading, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            WriteIndented = true,
        });
    }

    /// <summary>模型输出不可信：解析失败一律回落成可复核的 Unreadable，绝不抛异常。</summary>
    public static GradingResult FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Unreadable("批改结果为空，请人工复核。");

        try
        {
            var first = json.IndexOf('{');
            var last = json.LastIndexOf('}');
            if (first < 0 || last <= first)
                return Unreadable("批改结果不是有效的 JSON，请人工复核。");

            using var document = JsonDocument.Parse(json[first..(last + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Unreadable("批改结果不是有效的 JSON 对象，请人工复核。");
            if (HasUnexpectedTypes(root))
                return Unreadable("批改结果字段格式不正确，请人工复核。");

            var verdict = GradingVerdict.Unreadable;
            string? verdictProblem = "批改结果缺少判定，请人工复核。";
            if (root.TryGetProperty("verdict", out var verdictNode))
            {
                if (verdictNode.ValueKind == JsonValueKind.String &&
                    Enum.TryParse(verdictNode.GetString(), ignoreCase: true, out GradingVerdict parsed) &&
                    Enum.IsDefined(parsed))
                {
                    verdict = parsed;
                    verdictProblem = null;
                }
                else
                {
                    verdictProblem = "批改结果的判定无法识别，请人工复核。";
                }
            }

            var confidence = ReadDouble(root, "confidence");
            var needsReview = ReadBool(root, "needs_manual_review") ?? false;
            var reviewReason = ReadString(root, "review_reason");
            var reason = ReadString(root, "reason");

            if (verdict == GradingVerdict.Unreadable ||
                (confidence.HasValue && confidence.Value < 0.6d) ||
                LooksUnreadable(reviewReason) || LooksUnreadable(reason))
                needsReview = true;

            var answerRect = verdict == GradingVerdict.Blank
                ? null
                : ReadAnswerRect(root);
            var subMarks = verdict == GradingVerdict.Blank
                ? null
                : ReadSubMarks(root);

            var isEssay = ReadBool(root, "is_essay") ?? ReadBool(root, "isEssay") ?? false;
            EssayEvaluationReport? essayReport = null;
            if (root.TryGetProperty("essay_report", out var snakeEssay) && snakeEssay.ValueKind == JsonValueKind.Object)
                essayReport = EssayGradingPrompt.ParseReportElement(snakeEssay, EssaySubject.Chinese, ReadDouble(root, "max_score") ?? ReadDouble(root, "maxScore") ?? 0d);
            else if (root.TryGetProperty("essayReport", out var camelEssay) && camelEssay.ValueKind == JsonValueKind.Object)
                essayReport = EssayGradingPrompt.ParseReportElement(camelEssay, EssaySubject.Chinese, ReadDouble(root, "max_score") ?? ReadDouble(root, "maxScore") ?? 0d);
            if (essayReport is not null) isEssay = true;

            return new GradingResult(
                verdict,
                ReadString(root, "student_answer"),
                ReadString(root, "correct_answer"),
                ReadString(root, "model_solved_answer"),
                confidence,
                verdictProblem ?? reason,
                "ai",
                DateTimeOffset.UtcNow,
                new NormalizedRect(0d, 0d, 0d, 0d),
                essayReport?.EarnedScore ?? 0d,
                NeedsManualReview: needsReview,
                ReviewReason: reviewReason,
                AnswerRect: answerRect,
                SubMarks: subMarks,
                MaxScore: essayReport?.MaxScore ?? ReadDouble(root, "max_score") ?? ReadDouble(root, "maxScore"),
                StepBreakdown: ReadString(root, "step_breakdown") ?? ReadString(root, "stepBreakdown"),
                IsObjective: ReadBool(root, "is_objective") ?? ReadBool(root, "isObjective"),
                IsEssay: isEssay,
                EssayReport: essayReport);
        }
        catch (Exception)
        {
            // 模型可能返回任何文本；解析异常在这里收口，调用方拿到的仍是一条可复核的结果。
            return Unreadable("批改结果解析失败，请人工复核。");
        }
    }

    /// <summary>无法判定时的统一出口，直接进入人工复核。</summary>
    public static GradingResult Unreadable(string reason) =>
        new(GradingVerdict.Unreadable, null, null, null, null, reason, "ai", DateTimeOffset.UtcNow,
            new NormalizedRect(0d, 0d, 0d, 0d), 0d, NeedsManualReview: true);

    /// <summary>老师从零批一道题：没有 AI 结果可 with，直接构造一条已确认的结论。</summary>
    public static GradingResult Manual(
        GradingVerdict verdict, double score, NormalizedRect rect, string? note, bool showScore) =>
        new(verdict, null, null, null, null, null, "manual", DateTimeOffset.UtcNow, rect, score,
            TeacherNote: note, ShowScore: showScore, IsManual: true);

    private static readonly (string Name, JsonValueKind Kind)[] StringFields =
    [
        ("student_answer", JsonValueKind.String),
        ("correct_answer", JsonValueKind.String),
        ("model_solved_answer", JsonValueKind.String),
        ("reason", JsonValueKind.String),
        ("review_reason", JsonValueKind.String),
    ];

    private static bool HasUnexpectedTypes(JsonElement root)
    {
        // 可选字段的 null 表示「未提供」（提示词示例里 review_reason 就是 null），不是类型错误。
        foreach (var (name, kind) in StringFields)
            if (root.TryGetProperty(name, out var node) &&
                node.ValueKind != JsonValueKind.Null &&
                node.ValueKind != kind)
                return true;

        if (root.TryGetProperty("confidence", out var confidence) &&
            confidence.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number))
            return true;

        if (root.TryGetProperty("needs_manual_review", out var review) &&
            review.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False))
            return true;

        return false;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    private static double? ReadDouble(JsonElement root, string name) =>
        root.TryGetProperty(name, out var node) &&
        node.ValueKind == JsonValueKind.Number &&
        node.TryGetDouble(out var value)
            ? value
            : null;

    private static bool? ReadBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var node)
            ? node.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static NormalizedRect? ReadAnswerRect(JsonElement root)
    {
        foreach (var key in new[] { "answer_rect", "answerRect", "answer_region", "answerRegion" })
        {
            if (!root.TryGetProperty(key, out var node)) continue;
            var parsed = ParseNormalizedRect(node, allowSubMarkSize: true);
            if (parsed is not null) return parsed;
        }
        return null;
    }

    private static IReadOnlyList<GradingSubMark>? ReadSubMarks(JsonElement root)
    {
        foreach (var key in new[] { "sub_marks", "subMarks", "sub_verdicts", "subVerdicts", "sub_questions", "subQuestions" })
        {
            if (!root.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            var list = new List<GradingSubMark>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var verdictRaw = ReadString(item, "verdict");
                if (string.IsNullOrWhiteSpace(verdictRaw)
                    || !Enum.TryParse<GradingVerdict>(verdictRaw.Trim(), ignoreCase: true, out var subVerdict)
                    || !Enum.IsDefined(subVerdict))
                    continue;

                var label = ReadString(item, "label")
                    ?? ReadString(item, "id")
                    ?? ReadString(item, "sub_id")
                    ?? ReadString(item, "subId");
                var subRect = subVerdict == GradingVerdict.Blank ? null : ReadSubMarkAnswerRect(item);
                var subAnswer = ReadString(item, "student_answer")
                    ?? ReadString(item, "studentAnswer")
                    ?? ReadString(item, "answer");
                list.Add(new GradingSubMark(
                    string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
                    subVerdict,
                    subRect,
                    string.IsNullOrWhiteSpace(subAnswer) ? null : subAnswer.Trim()));
            }
            if (list.Count > 0) return list;
        }
        return null;
    }

    private static NormalizedRect? ReadSubMarkAnswerRect(JsonElement root)
    {
        foreach (var key in new[] { "answer_rect", "answerRect", "answer_region", "answerRegion" })
        {
            if (!root.TryGetProperty(key, out var node)) continue;
            var parsed = ParseNormalizedRect(node, allowSubMarkSize: true);
            if (parsed is not null) return parsed;
        }
        return null;
    }

    private static NormalizedRect? ParseNormalizedRect(JsonElement node, bool allowSubMarkSize = false)
    {
        if (node.ValueKind == JsonValueKind.Array && node.GetArrayLength() >= 4)
        {
            if (TryGetFiniteDouble(node[0], out var x)
                && TryGetFiniteDouble(node[1], out var y)
                && TryGetFiniteDouble(node[2], out var w)
                && TryGetFiniteDouble(node[3], out var h))
            {
                var rect = new NormalizedRect(x, y, w, h).Clamp();
                return (allowSubMarkSize ? rect.IsUsableSubMark : rect.IsUsable) ? rect : null;
            }
            return null;
        }

        if (node.ValueKind == JsonValueKind.Object)
        {
            if (TryReadNumber(node, "x", out var x)
                && TryReadNumber(node, "y", out var y)
                && TryReadNumber(node, "width", out var w)
                && TryReadNumber(node, "height", out var h))
            {
                var rect = new NormalizedRect(x, y, w, h).Clamp();
                return (allowSubMarkSize ? rect.IsUsableSubMark : rect.IsUsable) ? rect : null;
            }
        }
        return null;
    }

    private static bool TryReadNumber(JsonElement obj, string name, out double value)
    {
        if (obj.TryGetProperty(name, out var prop))
            return TryGetFiniteDouble(prop, out value);
        value = 0;
        return false;
    }

    private static bool TryGetFiniteDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }

    private static bool LooksUnreadable(string? text) =>
        text is not null &&
        (text.Contains("看不清", StringComparison.Ordinal) ||
         text.Contains("无法辨认", StringComparison.Ordinal) ||
         text.Contains("难以辨认", StringComparison.Ordinal) ||
         text.Contains("字迹潦草", StringComparison.Ordinal));
}
