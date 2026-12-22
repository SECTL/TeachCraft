using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>AI 自动框选题目时传入的已知题目提示（来自原卷识读或既有草稿）。</summary>
public sealed record GradingQuestionHint(
    string Id,
    string Label,
    double? Score = null,
    string? Answer = null);

/// <summary>AI 在样例页上自动定位出的单题框选结果（归一化坐标 + 可选分值与题面）。</summary>
public sealed record DetectedQuestionRegion(
    string Id,
    string Label,
    NormalizedRect Rect,
    double? Score = null,
    string? Answer = null,
    string? Rubric = null);

/// <summary>根据样例页（原卷或答题卡）自动检测并框选各题区域的接口；默认关闭或未配置时返回空列表。</summary>
public interface IQuestionRegionDetector
{
    Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        CancellationToken token);
}

/// <summary>AI 自动框选题目区域的提示词与响应解析器（纯函数）。</summary>
public static class GradingRegionDetectionPrompt
{
    public const string System = """
        你是一位经验丰富的阅卷版面分析助手，正在帮老师在【作业样例页 / 答题卡样例页】上自动框出每道题的作答区域。
        用户会给你一张整页截图，以及本次作业的模式（原卷作答 / 答题卡模式 / 默写听写）和可选的已知题目清单。

        要求：
        1. 按页内实际出现的题目逐题给出归一化矩形框 rect = [x, y, width, height]（全部为 0.0 到 1.0 之间的小数，原点在左上角，width/height 为正数）：
           - 答题卡模式：精准框住每道题对应的填涂选项行、填空横线或主观题答题框（若一张答题卡只包含部分题号，只框本页真正出现的题，绝不硬凑未出现的题）。
           - 原卷作答模式：框住每道题的题干及作答留白区域（互不无谓重叠，略留 1%~2% 边距以免切掉手写内容）。
        2. id 只能是数字或「大题.小问」格式（如 "1"、"2"、"15.1"），须与卷面题号及提示清单一致；全局不得重复。
        3. 若卷面标有该题满分分值，填进 score（数字，如 3、4.5）；未标明填 null。
        4. 若提供了题目提示清单，label 优先沿用对应题目的完整题面；否则简要抄录卷面题干或写 "第 X 题作答区"。
        5. answer 若样例页为空白卷/空白答题卡则填 null；若样例页已印有标准答案则照录。

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块：
        {"regions": [{"id": "1", "label": "第 1 题", "score": 3, "answer": null, "rect": [0.06, 0.12, 0.42, 0.05]}]}
        """;

    private static readonly Regex IdPattern = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    public static string BuildUser(
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode)
    {
        var modeText = workMode switch
        {
            GradingWorkMode.AnswerCard => "答题卡模式（请精准框出本页出现的各题涂卡区/填空框/解答作答框）",
            GradingWorkMode.Dictation => "默写 / 听写（请框出各默写空或整块听写区）",
            _ => "原卷作答模式（请框出每道题的题面与作答留白区）",
        };
        if (hints is not { Count: > 0 })
            return $"作业模式：{modeText}\n请识别本页上全部出现的题目编号、作答区域坐标（归一化 [x,y,width,height]）及卷面标注的分值，输出 JSON。";

        var listing = string.Join("\n", hints.Select(h =>
        {
            var scoreText = h.Score is > 0 ? $"（{h.Score.Value:0.##}分）" : string.Empty;
            var shortLabel = h.Label.Length > 60 ? h.Label[..60] + "…" : h.Label;
            return $"- {h.Id}{scoreText}：{shortLabel}";
        }));
        return $"作业模式：{modeText}\n已知原卷题目参考清单（只框本页真正出现的题号，按真实位置对齐）：\n{listing}\n\n请输出 JSON。";
    }

    public static IReadOnlyList<DetectedQuestionRegion> ParseRegions(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        if (first < 0 || last <= first) return [];

        try
        {
            using var doc = JsonDocument.Parse(content[first..(last + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];

            JsonElement arr;
            if (!root.TryGetProperty("regions", out arr)
                && !root.TryGetProperty("questions", out arr))
                return [];
            if (arr.ValueKind != JsonValueKind.Array) return [];

            var list = new List<DetectedQuestionRegion>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = (ReadString(item, "id") ?? ReadString(item, "question_id") ?? ReadString(item, "questionId"))?.Trim();
                if (string.IsNullOrEmpty(id) || !IdPattern.IsMatch(id) || !seen.Add(id))
                    continue;

                if (!TryReadRect(item, out var rawRect) || rawRect is null)
                    continue;
                var rect = rawRect.Clamp();
                if (!rect.IsUsable)
                    continue;

                var label = (ReadString(item, "label") ?? ReadString(item, "stem") ?? $"题{id}").Trim();
                if (string.IsNullOrEmpty(label)) label = $"题{id}";

                var score = ReadScore(item);
                var answer = CleanOptional(ReadString(item, "answer") ?? ReadString(item, "standard_answer"));
                var rubric = CleanOptional(ReadString(item, "rubric"));

                list.Add(new DetectedQuestionRegion(id, label, rect, score, answer, rubric));
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool TryReadRect(JsonElement item, out NormalizedRect? rect)
    {
        rect = null;
        JsonElement rectEl;
        if (!item.TryGetProperty("rect", out rectEl)
            && !item.TryGetProperty("bbox", out rectEl)
            && !item.TryGetProperty("region", out rectEl))
            return false;

        if (rectEl.ValueKind == JsonValueKind.Array && rectEl.GetArrayLength() == 4)
        {
            var vals = new double[4];
            for (var i = 0; i < 4; i++)
            {
                var el = rectEl[i];
                if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out vals[i]) || !double.IsFinite(vals[i]))
                    return false;
            }
            rect = new NormalizedRect(vals[0], vals[1], vals[2], vals[3]);
            return rect.Width > 0 && rect.Height > 0;
        }

        if (rectEl.ValueKind == JsonValueKind.Object)
        {
            if (TryReadDouble(rectEl, "x", out var x)
                && TryReadDouble(rectEl, "y", out var y)
                && (TryReadDouble(rectEl, "width", out var w) || TryReadDouble(rectEl, "w", out w))
                && (TryReadDouble(rectEl, "height", out var h) || TryReadDouble(rectEl, "h", out h)))
            {
                rect = new NormalizedRect(x, y, w, h);
                return rect.Width > 0 && rect.Height > 0;
            }
        }

        return false;
    }

    private static bool TryReadDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var el)
               && el.ValueKind == JsonValueKind.Number
               && el.TryGetDouble(out value)
               && double.IsFinite(value);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? CleanOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var t = value.Trim();
        return string.Equals(t, "null", StringComparison.OrdinalIgnoreCase) ? null : t;
    }

    private static double? ReadScore(JsonElement obj)
    {
        if (!obj.TryGetProperty("score", out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n) && n >= 0 && double.IsFinite(n))
            return n;
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0 && double.IsFinite(parsed))
            return parsed;
        return null;
    }
}
