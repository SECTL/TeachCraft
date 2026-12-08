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

/// <summary>原试卷/默写练习卷识读接口；仅在老师在「布置作业」显式上传参考卷时调用。</summary>
public interface IReferencePaperReader
{
    Task<ReferencePaperExtraction> ReadPaperAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        CancellationToken token);

    /// <summary>按作业类型（答题卡原卷 / 默写听写参考卷）提取条目；默认回退到 <see cref="ReadPaperAsync"/>。</summary>
    Task<ReferencePaperExtraction> ReadPaperWithModeAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        GradingWorkMode workMode,
        string? topicHint,
        CancellationToken token) =>
        ReadPaperAsync(pages, hintQuestionIds, token);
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

    /// <summary>默写/听写练习卷识读提示词：从老师上传的手写/印刷参考卷中提取逐条默写提示与标准答案。</summary>
    public const string DictationSystem = """
        你是一位细心的中小学学科老师，正在帮老师识读一份【默写 / 听写参考卷】（可能是空白打印默写卷，也可能是老师写好的手写标准答案卷）。
        用户会给你参考卷截图及可选的主题说明。

        任务：
        1. 用 1 句话总结这份默写/听写卷的主题或单元范围，填进 paper_summary。
        2. 按从上到下、从左到右的阅读顺序提取所有默写/听写条目放进 questions 数组：
           - id：从 "1" 开始的顺序编号（若卷面自带编号且全数字，可沿用）；
           - label：卷面打印的提示语、课文上下句提示、中文释义或空白前导文字（没有提示只留默写正文时可填 "听写第 N 项"）；
           - answer：该条**准确无误的标准默写内容 / 英文单词或句子**；若图片上有老师手写答案则准确抄录，若为空白古诗文上句下句补写题则补全准确下句；
           - score：分值（未标明可填 1）。

        输出 JSON 必须严格符合以下格式：
        {"paper_summary": "九年级古诗文名句默写（共 5 句）", "questions": [{"id": "1", "label": "床前明月光，____", "answer": "疑是地上霜", "score": 1, "rubric": null}]}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    private static readonly Regex IdPattern = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    public static string BuildUser(IReadOnlyList<string> hintQuestionIds, GradingWorkMode workMode = GradingWorkMode.AnswerCard, string? topicHint = null)
    {
        if (workMode == GradingWorkMode.Dictation)
        {
            var topicLine = string.IsNullOrWhiteSpace(topicHint)
                ? string.Empty
                : $"主题提示：{topicHint.Trim()}\n";
            return $"{topicLine}请识读下面默写 / 听写练习卷截图中的每一条提示与标准答案，按从前到后的顺序输出结构化 JSON。";
        }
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
        CancellationToken token,
        GradingWorkMode workMode = GradingWorkMode.AnswerCard,
        string? topicHint = null)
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

            var extraction = workMode == GradingWorkMode.Dictation
                ? await reader.ReadPaperWithModeAsync(bitmaps, hintQuestionIds, workMode, topicHint, token).ConfigureAwait(false)
                : await reader.ReadPaperAsync(bitmaps, hintQuestionIds, token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(extraction.PaperSummary) && extraction.Questions.Count == 0)
                throw new HomeworkException("未能从参考卷识读出条目信息；请确认图片清晰，或直接手填/粘贴内容。");

            return extraction;
        }
        finally
        {
            foreach (var d in decodedPages)
                d.Dispose();
        }
    }
}

/// <summary>默写/听写条目的纯文本解析、格式化与 AI 生成提示词。</summary>
public static class GradingDictationListHelper
{
    public const string GeneratorSystem = """
        你是一位资深中小学语文 / 英语教研员，正在根据老师给出的课文标题、古诗文名篇或词汇范围生成一份可直接用于批改核对的【默写 / 听写标准清单】。

        要求：
        1. 根据学科（语文古诗文/字词 或 英语单词/短语/句型）与指定条数生成准确无误的标准条目。
        2. 语文古诗文默写请在 prompt 中给出上句/下句语境或提示（如 "《春望》：国破山河在，____"），在 answer 中只填学生应默写的准确答案句；字词听写可将词义或拼音放进 prompt，正确汉字放进 answer。
        3. 英语听写可将中文词义或音标/提示放进 prompt，准确英文单词/短语/句子放进 answer。
        4. 输出 JSON 格式：
        {"items": [{"id": "1", "prompt": "提示语（可选）", "answer": "准确标准答案", "score": 1}]}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    private static readonly Regex LeadingNumberPattern = new(@"^\s*(?:\(?\d+[.、)）]\s*)+", RegexOptions.Compiled);

    /// <summary>按行解析老师手输或粘贴的默写/听写清单：支持「提示 -> 答案」「提示 | 答案」及每行一条纯词句。</summary>
    public static IReadOnlyList<DictationItem> ParseTextLines(string? rawText, double defaultScore = 1d)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];

        var list = new List<DictationItem>();
        var idx = 1;
        foreach (var rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            var body = LeadingNumberPattern.Replace(trimmed, string.Empty).Trim();
            if (body.Length == 0) continue;

            string? prompt = null;
            var answer = body;
            string[] separators = ["->", "→", "|", "\t"];
            foreach (var sep in separators)
            {
                var pos = body.IndexOf(sep, StringComparison.Ordinal);
                if (pos > 0 && pos + sep.Length < body.Length)
                {
                    prompt = body[..pos].Trim();
                    answer = body[(pos + sep.Length)..].Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(answer)) continue;
            list.Add(new DictationItem(idx.ToString(CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(prompt) ? null : prompt, answer, Math.Max(0, defaultScore)));
            idx++;
        }
        return list;
    }

    public static string BuildGenerateUser(string topicOrSourceText, DictationSubject subject, int itemCount)
    {
        var subjText = subject == DictationSubject.English ? "英语（单词 / 短语 / 句型听写）" : "语文（古诗文默写 / 字词听写）";
        var count = Math.Clamp(itemCount, 1, 50);
        return $"科目：{subjText}\n条数：约 {count} 条\n范围 / 课文标题 / 原文片段：\n{topicOrSourceText.Trim()}\n\n请按顺序生成标准默写 / 听写清单 JSON。";
    }

    public static IReadOnlyList<DictationItem> ParseGeneratedItems(string? content, double defaultScore = 1d)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        if (first < 0 || last <= first) return [];

        try
        {
            using var doc = JsonDocument.Parse(content[first..(last + 1)]);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<DictationItem>();
            var seq = 1;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var ans = (el.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null)?.Trim();
                if (string.IsNullOrWhiteSpace(ans)) continue;

                var id = (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null)?.Trim();
                if (string.IsNullOrWhiteSpace(id)) id = seq.ToString(CultureInfo.InvariantCulture);

                var prompt = (el.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null)?.Trim();
                var score = defaultScore;
                if (el.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetDouble(out var d) && d >= 0)
                    score = d;

                result.Add(new DictationItem(id, string.IsNullOrWhiteSpace(prompt) ? null : prompt, ans, score));
                seq++;
            }
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string FormatConsolidatedAnswer(IReadOnlyList<DictationItem> items)
    {
        if (items.Count == 0) return string.Empty;
        return string.Join("\n", items.Select(i =>
            string.IsNullOrWhiteSpace(i.Prompt)
                ? $"{i.Id}. {i.Answer}"
                : $"{i.Id}. {i.Prompt} -> {i.Answer}"));
    }
}
