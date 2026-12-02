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
/// 一道题的批改结论。Rect / Score 由引擎从 GradingQuestion 抄进来，导出端只读本记录即可落笔。
/// <para>
/// TeacherNote 是老师对作答的评价，与模型的 Reason 分开存；ShowScore 来自模板 ScoreMode，
/// 随结果走，导出端据此决定印不印分数；IsManual 表示老师逐题确认过的结论，批量操作不算。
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
    bool IsManual = false)
{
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
                0d,
                NeedsManualReview: needsReview,
                ReviewReason: reviewReason);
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

    private static bool LooksUnreadable(string? text) =>
        text is not null &&
        (text.Contains("看不清", StringComparison.Ordinal) ||
         text.Contains("无法辨认", StringComparison.Ordinal) ||
         text.Contains("难以辨认", StringComparison.Ordinal) ||
         text.Contains("字迹潦草", StringComparison.Ordinal));
}
