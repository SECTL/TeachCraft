using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Recognition;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using TeachCraft.Shared;

namespace Homework.Core.Grading;

/// <summary>答案卷导入后的一行确认项：题号、题面、读到的答案（null 表示未读到）及可选分值。</summary>
public sealed record GradingAnswerSheetRow(string QuestionId, string Label, string? Answer, double? Score = null)
{
    /// <summary>是否读到了这道题的答案；未读到的题由界面标成「未读到」。</summary>
    public bool IsRead => Answer is not null;

    /// <summary>确认列表的状态文案。</summary>
    public string StatusText => IsRead ? "已读到" : "未读到";
}

/// <summary>答案卷完整导入结果：逐题答案 + 可选分值 + 答案卷页预览 JPEG（供编辑器预览与保存）。</summary>
public sealed record AnswerSheetImportResult(
    IReadOnlyDictionary<string, string> Answers,
    IReadOnlyDictionary<string, double> Scores,
    IReadOnlyList<byte[]> PageJpegs);

/// <summary>
/// 答案卷导入与按题号对齐。按 <see cref="GradingTemplate.ResolveLayoutMode"/> 分两条路：
/// 同版式逐题裁切后问「转录这道题的答案」；独立文档整页送模型并问「按题号输出每题答案」。
/// <para>
/// 对齐只认题号：某题没读到就不进字典，绝不把后一题的答案挪到前一题。
/// 打印的答案卷优先，手写的答案卷走同一条路。一题都没读到抛可读中文异常，绝不静默成功。
/// </para>
/// </summary>
public static class GradingAnswerSheetImporter
{
    /// <summary>一次导入的图片张数上限。</summary>
    public const int MaxImagesPerImport = 12;

    /// <summary>单份 PDF 的大小上限。</summary>
    public const long MaxPdfBytes = 10L * 1024 * 1024;

    /// <summary>单张图片的大小上限。</summary>
    public const long MaxImageBytes = 5L * 1024 * 1024;

    /// <summary>整页解码的长边，与原型 max_edge 一致。</summary>
    public const int PageMaxEdge = 2400;

    /// <summary>单题裁片的长边，与原型 crop_max_edge 一致。</summary>
    public const int CropMaxEdge = 1280;

    /// <summary>裁切外扩比例，与原型 crop_margin 一致；学生多写一行不会被切掉。</summary>
    public const double CropMarginRatio = 0.004d;

    private static readonly Regex NumberedLine = new(
        @"^\s*(?:[-*•]\s*)?(?:第\s*|题号\s*)?(?<id>\d+(?:[.．]\d+)?)\s*(?:题)?\s*(?:[.、:：．)）]\s*|\s+)(?<answer>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TrailingScoreMarker = new(
        @"\s*[（(\[【]\s*(?:满分\s*|共\s*)?(?<score>\d+(?:\.\d+)?)\s*分\s*[）)\]】]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingScoreMarker = new(
        @"^\s*[（(\[【]\s*(?:满分\s*|共\s*)?(?<score>\d+(?:\.\d+)?)\s*分\s*[）)\]】]\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 导入一份答案卷并返回 questionId → 答案文本。缺题不会出现在字典里，后面的题仍按自己的题号对齐。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> ImportAsync(
        string answerPagePath,
        GradingTemplate template,
        IGradingEngine engine,
        CancellationToken token) =>
        (await ImportWithDetailsAsync(answerPagePath, template, engine, token).ConfigureAwait(false)).Answers;

    /// <summary>
    /// 导入一份答案卷（图片或最多 12 页 PDF），同时提取答案、卷面分值与每页预览图 JPEG。
    /// </summary>
    public static async Task<AnswerSheetImportResult> ImportWithDetailsAsync(
        string answerPagePath,
        GradingTemplate template,
        IGradingEngine engine,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(engine);

        ValidateSourceFile(answerPagePath);
        if (template.Questions.Count == 0)
            throw new HomeworkException("本次作业里还没有题目，无法按题号对齐答案卷。");
        token.ThrowIfCancellationRequested();

        var isPdf = string.Equals(Path.GetExtension(answerPagePath), ".pdf", StringComparison.OrdinalIgnoreCase);
        var pageNumbers = new List<int>();
        if (isPdf)
        {
            int pageCount;
            try
            {
                using var doc = PdfReader.Open(answerPagePath, PdfDocumentOpenMode.Import);
                if (doc.SecuritySettings.IsEncrypted)
                    throw new HomeworkException("这份答案卷 PDF 已加密，请先解除密码保护后再导入。");
                pageCount = Math.Min(doc.PageCount, MaxImagesPerImport);
            }
            catch (HomeworkException) { throw; }
            catch (Exception ex)
            {
                throw new HomeworkException(ErrorText.Describe(ex, "读取答案卷 PDF"), ex);
            }
            for (var p = 1; p <= pageCount; p++)
                pageNumbers.Add(p);
        }
        else
        {
            pageNumbers.Add(1);
        }

        var decodedPages = new List<Homework.Core.Pages.DecodedPageImage>(pageNumbers.Count);
        try
        {
            foreach (var pNo in pageNumbers)
            {
                token.ThrowIfCancellationRequested();
                var page = ToHomeworkPage(answerPagePath, pNo);
                var decoded = await Task.Run(
                    () => PageImageDecoder.DecodePage(page, PageMaxEdge, GradingOptions.PdfDpi), token)
                    .ConfigureAwait(false);
                decodedPages.Add(decoded);
            }

            if (decodedPages.Count == 0)
                throw new HomeworkException("答案卷文件里没有可读取的页面。");

            var previewJpegs = new List<byte[]>(decodedPages.Count);
            foreach (var decoded in decodedPages)
            {
                using var encoded = decoded.Bitmap.Encode(SKEncodedImageFormat.Jpeg, 85);
                if (encoded is not null && encoded.Size > 0)
                    previewJpegs.Add(encoded.ToArray());
            }

            var source = template.AnswerSource == GradingAnswerSource.AiSolved
                ? GradingAnswerSource.TeacherAnswerSheet
                : template.AnswerSource;

            var answers = new Dictionary<string, string>(StringComparer.Ordinal);
            var scores = new Dictionary<string, double>(StringComparer.Ordinal);
            if (template.ResolveLayoutMode() == GradingAnswerSheetForm.SameLayoutAsPaper)
            {
                var (a, s) = await ReadByRegionAsync(decodedPages[0].Bitmap, template, engine, source, token).ConfigureAwait(false);
                answers = a;
                scores = s;
            }
            else
            {
                foreach (var decoded in decodedPages)
                {
                    token.ThrowIfCancellationRequested();
                    var (pageAnswers, pageScores) = await ReadWholePageAsync(decoded.Bitmap, template, engine, source, token).ConfigureAwait(false);
                    foreach (var kv in pageAnswers)
                        answers.TryAdd(kv.Key, kv.Value);
                    foreach (var kv in pageScores)
                        scores.TryAdd(kv.Key, kv.Value);
                }
            }

            if (answers.Count == 0)
                throw new HomeworkException("没有读到任何答案，请检查答案卷是否清晰、题号是否与布置的作业一致。");
            return new AnswerSheetImportResult(answers, scores, previewJpegs);
        }
        finally
        {
            foreach (var d in decodedPages)
                d.Dispose();
        }
    }

    /// <summary>
    /// 导入后的确认列表：模板顺序逐题给出「已读到 / 未读到」与可选分值，老师可先改再写回模板。
    /// </summary>
    public static IReadOnlyList<GradingAnswerSheetRow> BuildConfirmationRows(
        GradingTemplate template,
        IReadOnlyDictionary<string, string> answers,
        IReadOnlyDictionary<string, double>? scores = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(answers);

        return template.Questions
            .Select(question =>
            {
                double? score = scores is not null && scores.TryGetValue(question.Id, out var sc) && sc > 0
                    ? sc
                    : (question.Score > 0 ? question.Score : null);
                return new GradingAnswerSheetRow(
                    question.Id,
                    question.Label,
                    answers.TryGetValue(question.Id, out var answer) ? CleanAnswer(answer) : null,
                    score);
            })
            .ToArray();
    }

    /// <summary>
    /// 老师确认后把答案（及可选分值）写进模板：只覆盖真正读到/确认的题，未读到的题保留原有值（绝不借用邻题答案）。
    /// </summary>
    public static GradingTemplate ApplyAnswers(
        GradingTemplate template,
        IReadOnlyDictionary<string, string> answers,
        IReadOnlyDictionary<string, double>? scores = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(answers);

        var questions = template.Questions
            .Select(question =>
            {
                var updated = question;
                if (answers.TryGetValue(question.Id, out var answer) && CleanAnswer(answer) is { } text)
                    updated = updated with { Answer = text };
                if (scores is not null && scores.TryGetValue(question.Id, out var score) && score > 0 && double.IsFinite(score))
                    updated = updated with { Score = score };
                return updated;
            })
            .ToArray();
        return template with { Questions = questions };
    }

    /// <summary>校验一次选择里的全部答案卷文件：张数上限 + 每份的大小与格式。</summary>
    public static void ValidateSourceFiles(IReadOnlyCollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
            throw new HomeworkException("请先选择答案卷文件。");
        if (paths.Count > MaxImagesPerImport)
            throw new HomeworkException(
                $"答案卷一次最多 {MaxImagesPerImport} 张，当前选择了 {paths.Count} 张，请分次导入。");

        foreach (var path in paths) ValidateSourceFile(path);
    }

    /// <summary>校验单份答案卷：存在、格式受支持、大小不超过 PDF 10 MB / 图片 5 MB。</summary>
    public static void ValidateSourceFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new HomeworkException("请先选择答案卷文件。");
        if (!File.Exists(path))
            throw new HomeworkException($"找不到答案卷文件：{Path.GetFileName(path)}");

        var length = new FileInfo(path).Length;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".pdf":
                if (length > MaxPdfBytes)
                    throw new HomeworkException(
                        $"答案卷 PDF 不能超过 10 MB（当前 {FormatMegabytes(length)}），请压缩后再导入。");
                return;
            case ".png":
            case ".jpg":
            case ".jpeg":
            case ".webp":
            case ".bmp":
                if (length > MaxImageBytes)
                    throw new HomeworkException(
                        $"答案卷图片不能超过 5 MB（当前 {FormatMegabytes(length)}），请压缩后再导入。");
                return;
            default:
                throw new HomeworkException(
                    "答案卷只支持 PNG / JPG / WebP / BMP 图片或 PDF，"
                    + $"当前文件：{Path.GetFileName(path)}");
        }
    }

    /// <summary>
    /// 解析独立答案文档的「题号. 答案」输出。只认模板里存在的题号；同号取第一次出现的非空答案。
    /// 缩进的续行并入上一题，顶格的无关文字忽略——宁可漏读，也不猜它属于哪一题。
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ParseNumberedAnswers(
        string? text, IReadOnlyList<GradingQuestion> questions) =>
        ParseNumberedAnswersAndScores(text, questions).Answers;

    internal static (Dictionary<string, string> Answers, Dictionary<string, double> Scores) ParseNumberedAnswersAndScores(
        string? text, IReadOnlyList<GradingQuestion> questions)
    {
        ArgumentNullException.ThrowIfNull(questions);
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text) || questions.Count == 0) return (answers, scores);

        var known = new HashSet<string>(questions.Select(question => question.Id), StringComparer.Ordinal);
        string? previousId = null;
        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n')
                     .Split('\n'))
        {
            if (rawLine.Trim().Length == 0)
            {
                previousId = null;
                continue;
            }

            var line = rawLine
                .Replace("**", string.Empty, StringComparison.Ordinal)
                .Replace("`", string.Empty, StringComparison.Ordinal)
                .TrimEnd();

            var match = NumberedLine.Match(line);
            if (match.Success)
            {
                // 只把题号归一成 ASCII（全角数字 / 全角点号），答案原文一个字符都不改。
                var id = match.Groups["id"].Value.Normalize(NormalizationForm.FormKC);
                if (!known.Contains(id))
                {
                    previousId = null;
                    continue;
                }

                var (answer, score) = ExtractScoreAndAnswer(match.Groups["answer"].Value);
                if (answer is not null && !answers.ContainsKey(id))
                    answers[id] = answer;
                if (score is > 0 && !scores.ContainsKey(id))
                    scores[id] = score.Value;
                previousId = id;
                continue;
            }

            // 只有缩进的续行才算上一题的一部分；顶格文字不猜归属。
            if (previousId is not null && char.IsWhiteSpace(rawLine[0]) &&
                CleanAnswer(line) is { } continuation &&
                answers.TryGetValue(previousId, out var existing))
            {
                answers[previousId] = existing + "\n" + continuation;
            }
        }

        return (answers, scores);
    }

    private static (string? Answer, double? Score) ExtractScoreAndAnswer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null);
        var text = raw.Trim();
        double? score = null;

        var trailing = TrailingScoreMarker.Match(text);
        if (trailing.Success &&
            double.TryParse(trailing.Groups["score"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var tScore) &&
            tScore > 0 && double.IsFinite(tScore))
        {
            score = tScore;
            text = text[..trailing.Index].Trim();
        }
        else
        {
            var leading = LeadingScoreMarker.Match(text);
            if (leading.Success &&
                double.TryParse(leading.Groups["score"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lScore) &&
                lScore > 0 && double.IsFinite(lScore))
            {
                score = lScore;
                text = text[leading.Length..].Trim();
            }
        }

        return (CleanAnswer(text), score);
    }

    private static async Task<(Dictionary<string, string> Answers, Dictionary<string, double> Scores)> ReadByRegionAsync(
        SKBitmap page,
        GradingTemplate template,
        IGradingEngine engine,
        GradingAnswerSource source,
        CancellationToken token)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var question in template.Questions)
        {
            token.ThrowIfCancellationRequested();
            using var crop = GradingRegionCropper.Crop(
                page, question.Rect, CropMarginRatio, CropMaxEdge);
            var result = await engine.GradeAsync(
                    crop,
                    GradingAnswerSheetPrompt.ToReadQuestion(question),
                    source,
                    token)
                .ConfigureAwait(false);

            var (answer, score) = ExtractScoreAndAnswer(result.StudentAnswer);
            if (answer is not null)
                answers[question.Id] = answer;
            if (score is > 0)
                scores[question.Id] = score.Value;
        }

        return (answers, scores);
    }

    private static async Task<(Dictionary<string, string> Answers, Dictionary<string, double> Scores)> ReadWholePageAsync(
        SKBitmap page,
        GradingTemplate template,
        IGradingEngine engine,
        GradingAnswerSource source,
        CancellationToken token)
    {
        var result = await engine.GradeAsync(
                page,
                GradingAnswerSheetPrompt.ToWholePageQuestion(template.Questions),
                source,
                token)
            .ConfigureAwait(false);

        return ParseNumberedAnswersAndScores(result.StudentAnswer, template.Questions);
    }

    public static HomeworkPage ToHomeworkPage(string path, int sourcePageNumber = 1) => new()
    {
        SourcePath = path,
        Kind = string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase)
            ? HomeworkPageKind.PdfPage
            : HomeworkPageKind.Image,
        SourcePageNumber = Math.Max(1, sourcePageNumber),
    };

    private static string? CleanAnswer(string? value)
    {
        if (value is null) return null;
        var text = value.Trim().Trim('"', '\'', '“', '”', '`').Trim();
        if (text.Length == 0) return null;
        return string.Equals(text, "null", StringComparison.OrdinalIgnoreCase) ? null : text;
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
}
