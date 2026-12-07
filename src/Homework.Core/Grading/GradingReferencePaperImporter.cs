using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Homework.Core.Models;
using Homework.Core.Pages;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using TeachCraft.Shared;

namespace Homework.Core.Grading;

/// <summary>从原试卷图片 / PDF 中识读出的单题参考信息（用于答题卡模式预填题干、答案、分值与评分细则）。</summary>
public sealed record ExtractedReferenceQuestion(
    string Id,
    string Label,
    string? Answer,
    double? Score,
    string? Rubric);

/// <summary>原试卷整体识读结果：试卷背景摘要 + 逐题信息清单。</summary>
public sealed record ReferencePaperExtraction(
    string PaperSummary,
    IReadOnlyList<ExtractedReferenceQuestion> Questions)
{
    public static readonly ReferencePaperExtraction Empty = new(string.Empty, []);
}

/// <summary>原试卷识读接口；仅在老师在「布置作业 · 答题卡模式」显式上传原卷时调用。</summary>
public interface IReferencePaperReader
{
    Task<ReferencePaperExtraction> ReadPaperAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        CancellationToken token);
}

/// <summary>原试卷识读提示词与 JSON 解析（纯函数）。</summary>
public static class GradingReferencePaperPrompt
{
    public const string System = """
        你是一位经验丰富的中学教师与教研助手，正在帮老师整理一份空白或带答案的【原试卷 / 原作业】以便后续批改学生的【答题卡】。
        用户会给你原试卷的一张或多张页面截图（不含任何学生作答），以及可选的已框选答题卡题号列表。

        任务：
        1. 用 1–3 句话总结整份原卷背景放进 paper_summary（例如学科、题型分布、统一作答/评分说明）。
        2. 逐题提取原卷上全部试题放入 questions 数组：
           - id：标准题号，只能是数字或「大题.小问」格式（如 "1"、"2"、"15.1"），必须与卷面题号对齐；
           - label：完整清晰的题面描述。选择题必须包含题干与 A/B/C/D 选项要点；含几何图/电路图/图像/表格的题必须把图中的关键已知条件与数值描述清楚，确保后续模型不看原图、只看此文字与学生答题卡也能准确判分；
           - answer：标准答案；若原卷附带答案则直接抄录，若未附答案则认真推导出准确的参考答案（无法确定填 null）；
           - score：满分分值（数字，卷面未标明可填 null）；
           - rubric：简明评分细则（如选择题给分规则、填空等效写法或解答题分步给分点，没有可填 null）。

        输出 JSON 必须严格符合以下格式：
        {"paper_summary": "八年级数学周测原卷，1-4为单选每题3分，5-6为解答题。", "questions": [{"id": "1", "label": "（单选）下列一次函数经过一、二、四象限的是（ ）。A. y=x+1 B. y=-x+2 C. y=x-1 D. y=-x-2", "answer": "B", "score": 3, "rubric": "涂对B得3分"}]}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    private static readonly Regex IdPattern = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    public static string BuildUser(IReadOnlyList<string> hintQuestionIds)
    {
        if (hintQuestionIds.Count == 0)
            return "请识读下面原试卷页面中的全部题目、参考答案、分值与评分要点，并输出结构化 JSON。";
        return $"答题卡上已框选以下题号：{string.Join("、", hintQuestionIds)}。请重点按这些题号提取原试卷对应的完整题面（含选项/图形条件）、参考答案、分值与评分要点，并输出结构化 JSON。";
    }

    public static ReferencePaperExtraction ParseExtraction(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return ReferencePaperExtraction.Empty;

        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        if (first < 0 || last <= first)
            return ReferencePaperExtraction.Empty;

        try
        {
            using var doc = JsonDocument.Parse(content[first..(last + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ReferencePaperExtraction.Empty;

            var summary = ReadString(root, "paper_summary")
                ?? ReadString(root, "paperSummary")
                ?? ReadString(root, "summary")
                ?? string.Empty;

            var list = new List<ExtractedReferenceQuestion>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in qArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var rawId = ReadString(item, "id")
                        ?? ReadString(item, "question_id")
                        ?? ReadString(item, "questionId");
                    var id = rawId?.Trim();
                    if (string.IsNullOrEmpty(id) || !IdPattern.IsMatch(id) || !seen.Add(id))
                        continue;

                    var label = (ReadString(item, "label")
                        ?? ReadString(item, "stem")
                        ?? ReadString(item, "question")
                        ?? $"第 {id} 题").Trim();
                    if (string.IsNullOrEmpty(label))
                        label = $"第 {id} 题";

                    var answerRaw = ReadString(item, "answer") ?? ReadString(item, "standard_answer");
                    var answer = string.IsNullOrWhiteSpace(answerRaw) ? null : answerRaw.Trim();
                    var score = ReadScore(item);
                    var rubricRaw = ReadString(item, "rubric") ?? ReadString(item, "grading_rubric");
                    var rubric = string.IsNullOrWhiteSpace(rubricRaw) ? null : rubricRaw.Trim();

                    list.Add(new ExtractedReferenceQuestion(id, label, answer, score, rubric));
                }
            }

            return new ReferencePaperExtraction(summary.Trim(), list);
        }
        catch (JsonException)
        {
            return ReferencePaperExtraction.Empty;
        }
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString()
            : null;

    private static double? ReadScore(JsonElement obj)
    {
        if (!obj.TryGetProperty("score", out var e)) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var n) && n >= 0 && double.IsFinite(n))
            return n;
        if (e.ValueKind == JsonValueKind.String &&
            double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0 && double.IsFinite(parsed))
            return parsed;
        return null;
    }
}

/// <summary>
/// 原试卷识读编排：校验原卷图片/PDF → 解码最多前 6 页 → 调用 <see cref="IReferencePaperReader"/> → 返回提取结果。
/// 只由用户在「布置作业 · 答题卡模式」点击「识读原卷…」显式触发，不写盘、不接触学生作业页。
/// </summary>
public static class GradingReferencePaperImporter
{
    public const int MaxPagesPerImport = 6;
    public const int PageMaxEdge = 2000;

    public static async Task<ReferencePaperExtraction> ImportAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> hintQuestionIds,
        IReferencePaperReader reader,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hintQuestionIds);
        ArgumentNullException.ThrowIfNull(reader);

        GradingAnswerSheetImporter.ValidateSourceFiles(paths);
        token.ThrowIfCancellationRequested();

        var decodedPages = new List<DecodedPageImage>();
        var bitmaps = new List<SKBitmap>();
        try
        {
            foreach (var path in paths)
            {
                if (bitmaps.Count >= MaxPagesPerImport) break;
                token.ThrowIfCancellationRequested();

                if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    int pageCount;
                    try
                    {
                        using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
                        pageCount = doc.PageCount;
                    }
                    catch (Exception ex)
                    {
                        throw new HomeworkException(ErrorText.Describe(ex, "读取原卷 PDF"), ex);
                    }

                    for (var p = 1; p <= pageCount && bitmaps.Count < MaxPagesPerImport; p++)
                    {
                        var page = GradingAnswerSheetImporter.ToHomeworkPage(path, p);
                        var decoded = await Task.Run(
                            () => PageImageDecoder.DecodePage(page, PageMaxEdge, GradingOptions.PdfDpi), token)
                            .ConfigureAwait(false);
                        decodedPages.Add(decoded);
                        bitmaps.Add(decoded.Bitmap);
                    }
                }
                else
                {
                    var page = GradingAnswerSheetImporter.ToHomeworkPage(path, 1);
                    var decoded = await Task.Run(
                        () => PageImageDecoder.DecodePage(page, PageMaxEdge, GradingOptions.PdfDpi), token)
                        .ConfigureAwait(false);
                    decodedPages.Add(decoded);
                    bitmaps.Add(decoded.Bitmap);
                }
            }

            if (bitmaps.Count == 0)
                throw new HomeworkException("原卷文件里没有可读取的页面。");

            var extraction = await reader
                .ReadPaperAsync(bitmaps, hintQuestionIds, token)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(extraction.PaperSummary) && extraction.Questions.Count == 0)
                throw new HomeworkException("未能从原卷识读出题目信息；请确认图片清晰，或直接在下方手写/粘贴原卷题干与背景。");

            return extraction;
        }
        finally
        {
            foreach (var d in decodedPages)
                d.Dispose();
        }
    }
}
