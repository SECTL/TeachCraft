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
    string? Rubric,
    int? ReferencePageNumber = null,
    int? ReferencePageEnd = null,
    bool IsEssay = false,
    EssaySubject? EssaySubject = null,
    string? EssayGenre = null,
    int? EssayMinWordCount = null);

/// <summary>原试卷整体识读结果：试卷背景摘要 + 逐题信息清单 + 跳过统计 + 可选原卷参考图 JPEG（仅内存，不随 JSON 序列化）。</summary>
public sealed record ReferencePaperExtraction(
    string PaperSummary,
    IReadOnlyList<ExtractedReferenceQuestion> Questions,
    int SkippedPageCount = 0,
    int SkippedQuestionCount = 0,
    IReadOnlyList<byte[]>? ReferencePageJpegs = null)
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

    /// <summary>带小问拆分粒度（统一拆小问或按大题整框）的原卷识读入口；默认回退到旧重载。</summary>
    Task<ReferencePaperExtraction> ReadPaperWithModeAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        GradingWorkMode workMode,
        string? topicHint,
        GradingRegionGranularity granularity,
        CancellationToken token) =>
        ReadPaperWithModeAsync(pages, hintQuestionIds, workMode, topicHint, token);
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
           - page_number：该题位于本次上传原卷图片中的起始页码（从 1 开始的整数，不确定填 null）；
           - page_end：若该题跨页（例如题干在上一页、配图/表格/小问在下一页），填结束页码（从 1 开始的整数，单页题填 null）；
           - label：完整清晰的题面描述。选择题必须包含题干与 A/B/C/D 选项要点；含几何图/电路图/图像/表格的题必须把图中的关键已知条件与数值描述清楚，确保后续模型不看原图、只看此文字与学生答题卡也能准确判分；
           - answer：标准答案；若原卷附带答案则直接抄录，若未附答案则认真推导出准确的参考答案（无法确定填 null）；
           - score：满分分值（数字，卷面未标明可填 null）；
           - rubric：简明评分细则（如选择题给分规则、填空等效写法或解答题分步给分点；作图/实物连线题请写清全部约束条件并注明“符合题目要求的等效连接亦可”，没有可填 null）；
           - is_essay：若该题是语文作文、英语书面表达、短文写作或看图写作大题填 true，否则填 false；当 is_essay 为 true 时，补充 essay_subject（"Chinese" 或 "English"）、essay_genre（如 "记叙文" / "演讲稿" / "书信"，不确定填 null）和 essay_min_words（最低字/词数整数，如 80 或 600，未标明填 null）。

        输出 JSON 必须严格符合以下格式：
        {"paper_summary": "八年级数学周测原卷，1-4为单选每题3分，5-6为解答题。", "questions": [{"id": "1", "page_number": 1, "page_end": null, "label": "（单选）下列一次函数经过一、二、四象限的是（ ）。A. y=x+1 B. y=-x+2 C. y=x-1 D. y=-x-2", "answer": "B", "score": 3, "rubric": "涂对B得3分", "is_essay": false, "essay_subject": null, "essay_genre": null, "essay_min_words": null}]}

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

    public static string BuildUser(
        IReadOnlyList<string> hintQuestionIds,
        GradingWorkMode workMode = GradingWorkMode.AnswerCard,
        string? topicHint = null,
        GradingRegionGranularity granularity = GradingRegionGranularity.WholeQuestions)
    {
        if (workMode == GradingWorkMode.Dictation)
        {
            var topicLine = string.IsNullOrWhiteSpace(topicHint)
                ? string.Empty
                : $"主题提示：{topicHint.Trim()}\n";
            return $"{topicLine}请识读下面默写 / 听写练习卷截图中的每一条提示与标准答案，按从前到后的顺序输出结构化 JSON。";
        }
        if (hintQuestionIds.Count == 0)
        {
            var rule = granularity == GradingRegionGranularity.WholeQuestions
                ? "题块粒度（按大题/整块，全卷严格统一）：①连续客观选择题（如一、选择题 1–7 题）合并为 1 条（id 取首题号如 \"1\"，label 写明「一、选择题（1-7题）」并含各题干与选项要点，answer 逐题列出如「1.B 2.C 3.A…」，score 填选择题合计总分如 21，rubric 注明每题分值与逐题判分规则）；②填空题每道编号题一条（如 8–14）；③作图题、实验题、计算题、解答题、综合能力题一律每道大题合并为 1 条（如 15、16、17、18、19、20、21、22、23，score 为该大题总分，label/answer/rubric 完整保留其全部 (1)(2)(3) 小问与给分点），严禁使用小数点题号，绝不把计算题或综合题拆成 19.1/19.2！"
                : "题块粒度（拆小题模式，全卷统一）：①连续客观选择题仍合并为 1 条（id 取首题号如 \"1\"，总分合计、答案逐题列明）；②计算题、解答题、证明题、综合能力题等在答题卡上为大片空白作答框的题目，一律保持大题整条（如 19、20、21、22、23，严禁拆成 19.1/19.2，否则裁图看不全学生步骤）；③仅对答题卡上有独立印刷分格或明显独立行位的小问（如作图题 (1)(2)(3)）拆为「大题.1」「大题.2」，保持同类题型统一。";
            return $"{rule}\n请识读下面原试卷页面中的全部题目、参考答案、分值与评分要点，并输出结构化 JSON。";
        }
        return $"答题卡上已框选以下题号：{string.Join("、", hintQuestionIds)}。请严格按这些题号提取原试卷对应的完整题面（含选项/图形条件）、参考答案、分值与评分要点（不要擅自拆分或合并已有题号），并输出结构化 JSON。";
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
            var skippedQuestions = 0;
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
                    {
                        skippedQuestions++;
                        continue;
                    }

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
                    var refPage = ReadPositiveInt(item, "page_number")
                        ?? ReadPositiveInt(item, "reference_page")
                        ?? ReadPositiveInt(item, "page");
                    var refPageEnd = ReadPositiveInt(item, "page_end")
                        ?? ReadPositiveInt(item, "reference_page_end");
                    if (item.TryGetProperty("page_numbers", out var pnArr) && pnArr.ValueKind == JsonValueKind.Array)
                    {
                        var nums = new List<int>();
                        foreach (var el in pnArr.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var pn) && pn >= 1)
                                nums.Add(pn);
                        }
                        if (nums.Count > 0)
                        {
                            refPage ??= nums.Min();
                            var maxPn = nums.Max();
                            if (maxPn > refPage.Value) refPageEnd = maxPn;
                        }
                    }
                    if (refPage is null || (refPageEnd is { } re && re <= refPage.Value))
                        refPageEnd = null;

                    var isEssay = ReadBool(item, "is_essay") ?? ReadBool(item, "isEssay") ?? false;
                    var essaySubject = ParseEssaySubject(ReadString(item, "essay_subject") ?? ReadString(item, "essaySubject"));
                    var essayGenreRaw = ReadString(item, "essay_genre") ?? ReadString(item, "essayGenre");
                    var essayGenre = string.IsNullOrWhiteSpace(essayGenreRaw) ? null : essayGenreRaw.Trim();
                    var essayMinWords = ReadPositiveInt(item, "essay_min_words") ?? ReadPositiveInt(item, "essayMinWords");

                    list.Add(new ExtractedReferenceQuestion(
                        id, label, answer, score, rubric, refPage, refPageEnd,
                        isEssay, essaySubject, essayGenre, essayMinWords));
                }
            }

            return new ReferencePaperExtraction(summary.Trim(), list, SkippedQuestionCount: skippedQuestions);
        }
        catch (JsonException)
        {
            return ReferencePaperExtraction.Empty;
        }
    }

    private static bool? ReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e)
            ? e.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static EssaySubject? ParseEssaySubject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Contains("eng", StringComparison.OrdinalIgnoreCase) || raw.Contains("英", StringComparison.Ordinal))
            return EssaySubject.English;
        if (raw.Contains("chi", StringComparison.OrdinalIgnoreCase) || raw.Contains("语", StringComparison.Ordinal) || raw.Contains("中", StringComparison.Ordinal))
            return EssaySubject.Chinese;
        return null;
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

    private static int? ReadPositiveInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var e)) return null;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) && n >= 1)
            return n;
        if (e.ValueKind == JsonValueKind.String &&
            int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 1)
            return parsed;
        return null;
    }
}

/// <summary>
/// 原试卷识读编排：校验原卷图片/PDF → 解码最多前 12 页 → 调用 <see cref="IReferencePaperReader"/> → 返回提取结果。
/// 只由用户在「布置作业 · 答题卡模式」点击「识读原卷…」显式触发，不写盘、不接触学生作业页。
/// </summary>
public static class GradingReferencePaperImporter
{
    public const int MaxPagesPerImport = 12;
    public const int PageMaxEdge = 2000;
    public const int MaxFilesPerImport = GradingAnswerSheetImporter.MaxImagesPerImport;

    /// <summary>校验原卷 / 参考卷文件：给出专属提示文案，不与「答案卷」混淆。</summary>
    public static void ValidateReferenceFiles(IReadOnlyCollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
            throw new HomeworkException("请先选择原卷 / 参考卷文件。");
        if (paths.Count > MaxFilesPerImport)
            throw new HomeworkException(
                $"原卷 / 参考卷一次最多选择 {MaxFilesPerImport} 个文件，当前选择了 {paths.Count} 个，请分批识读。");

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new HomeworkException("请先选择原卷 / 参考卷文件。");
            if (!File.Exists(path))
                throw new HomeworkException($"找不到原卷 / 参考卷文件：{Path.GetFileName(path)}");

            var length = new FileInfo(path).Length;
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".pdf":
                    if (length > GradingAnswerSheetImporter.MaxPdfBytes)
                        throw new HomeworkException(
                            $"原卷 / 参考卷 PDF 不能超过 10 MB（当前 {(length / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture)} MB），请压缩后再识读。");
                    break;
                case ".png":
                case ".jpg":
                case ".jpeg":
                case ".webp":
                case ".bmp":
                    if (length > GradingAnswerSheetImporter.MaxImageBytes)
                        throw new HomeworkException(
                            $"原卷 / 参考卷图片不能超过 5 MB（当前 {(length / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture)} MB），请压缩后再识读。");
                    break;
                default:
                    throw new HomeworkException(
                        $"原卷 / 参考卷只支持 PNG / JPG / WebP / BMP 图片或 PDF，当前文件：{Path.GetFileName(path)}");
            }
        }
    }

    public static async Task<ReferencePaperExtraction> ImportAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> hintQuestionIds,
        IReferencePaperReader reader,
        CancellationToken token,
        GradingWorkMode workMode = GradingWorkMode.AnswerCard,
        string? topicHint = null,
        GradingRegionGranularity granularity = GradingRegionGranularity.WholeQuestions)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hintQuestionIds);
        ArgumentNullException.ThrowIfNull(reader);

        ValidateReferenceFiles(paths);
        token.ThrowIfCancellationRequested();

        var decodedPages = new List<DecodedPageImage>();
        var bitmaps = new List<SKBitmap>();
        var skippedPages = 0;
        try
        {
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();

                if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    int pageCount;
                    try
                    {
                        using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
                        if (doc.SecuritySettings.IsEncrypted)
                            throw new HomeworkException("这份原卷 PDF 已加密，请先解除密码保护后再识读。");
                        pageCount = doc.PageCount;
                    }
                    catch (HomeworkException) { throw; }
                    catch (Exception ex)
                    {
                        throw new HomeworkException(ErrorText.Describe(ex, "读取原卷 PDF"), ex);
                    }

                    for (var p = 1; p <= pageCount; p++)
                    {
                        if (bitmaps.Count >= MaxPagesPerImport)
                        {
                            skippedPages++;
                            continue;
                        }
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
                    if (bitmaps.Count >= MaxPagesPerImport)
                    {
                        skippedPages++;
                        continue;
                    }
                    var page = GradingAnswerSheetImporter.ToHomeworkPage(path, 1);
                    var decoded = await Task.Run(
                        () => PageImageDecoder.DecodePage(page, PageMaxEdge, GradingOptions.PdfDpi), token)
                        .ConfigureAwait(false);
                    decodedPages.Add(decoded);
                    bitmaps.Add(decoded.Bitmap);
                }
            }

            if (bitmaps.Count == 0)
                throw new HomeworkException(workMode == GradingWorkMode.Dictation
                    ? "默写参考卷里没有可读取的页面。"
                    : "原卷文件里没有可读取的页面。");

            var extraction = await reader
                .ReadPaperWithModeAsync(bitmaps, hintQuestionIds, workMode, topicHint, granularity, token)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(extraction.PaperSummary) && extraction.Questions.Count == 0)
                throw new HomeworkException(workMode == GradingWorkMode.Dictation
                    ? "未能从默写参考卷识读出条目信息；请确认图片清晰，或直接手填/粘贴内容。"
                    : "未能从原卷识读出题目信息；请确认图片清晰，或直接填写原卷背景与题目。");

            IReadOnlyList<byte[]>? referencePageJpegs = null;
            if (workMode == GradingWorkMode.AnswerCard)
            {
                var jpegs = new List<byte[]>(bitmaps.Count);
                foreach (var bmp in bitmaps)
                {
                    using var encoded = bmp.Encode(SKEncodedImageFormat.Jpeg, 90);
                    if (encoded is not null && encoded.Size > 0)
                        jpegs.Add(encoded.ToArray());
                }
                if (jpegs.Count > 0)
                    referencePageJpegs = jpegs;
            }

            return extraction with
            {
                SkippedPageCount = extraction.SkippedPageCount + skippedPages,
                ReferencePageJpegs = referencePageJpegs,
            };
        }
        finally
        {
            foreach (var d in decodedPages)
                d.Dispose();
        }
    }

    /// <summary>
    /// 按批改请求内的题目挑选需要附带的原卷参考图：
    /// 若所有题都标注了有效的 <see cref="GradingQuestion.ReferencePageNumber"/> 且命中已存页图，则按去重升序只附对应页；
    /// 否则（如成卷导出或未标页码的老模板）附全部已存原卷页（上限 <see cref="MaxPagesPerImport"/>），避免漏看跨题共用图形。
    /// </summary>
    public static IReadOnlyList<ReferencePageImage> SelectPagesForQuestions(
        IReadOnlyList<ReferencePageImage>? allPages,
        IReadOnlyList<GradingQuestion> questions)
    {
        if (allPages is not { Count: > 0 }) return [];

        var byPage = new Dictionary<int, ReferencePageImage>(allPages.Count);
        foreach (var p in allPages)
        {
            if (p.PageNumber >= 1 && p.JpegBytes is { Length: > 0 })
                byPage[p.PageNumber] = p;
        }
        if (byPage.Count == 0) return [];

        var allMapped = questions.Count > 0;
        var needed = new SortedSet<int>();
        foreach (var q in questions)
        {
            if (q.ReferencePageNumber is { } rp && byPage.ContainsKey(rp))
            {
                var end = q.ReferencePageEnd is { } re && re >= rp ? re : rp;
                for (var p = rp; p <= end; p++)
                {
                    if (byPage.ContainsKey(p))
                        needed.Add(p);
                }
            }
            else
            {
                allMapped = false;
            }
        }

        if (allMapped && needed.Count > 0)
            return needed.Take(MaxPagesPerImport).Select(p => byPage[p]).ToArray();

        return byPage.OrderBy(kv => kv.Key).Take(MaxPagesPerImport).Select(kv => kv.Value).ToArray();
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
