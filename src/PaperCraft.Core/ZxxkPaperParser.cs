using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using A = DocumentFormat.OpenXml.Drawing;
using Blip = DocumentFormat.OpenXml.Drawing.Blip;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace PaperCraft.Core;

/// <summary>
/// 学科网 / 组卷网下载试卷（.docx / .pdf）的离线解析器：
/// 自动清洗水印与版权页眉页脚，识别卷头标题、大题分组、题号、选项、嵌入式插图与物理尺寸，
/// 支持 Office Math 公式文本提取，并剥离或关联随题【答案】【解析】与文末参考答案段，生成结构化试题模型。
/// </summary>
public static partial class ZxxkPaperParser
{
    private static readonly Regex SectionHeaderPattern = new(
        @"^\s*([一二三四五六七八九十]+)\s*[、.．]\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex QuestionStartPattern = new(
        @"^\s*(\d{1,3})\s*([.．、\)）])\s*(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex SectionPerScorePattern = new(
        @"每[小]?题\s*(\d+(?:\.\d+)?)\s*分",
        RegexOptions.Compiled);

    private static readonly Regex InlineScorePattern = new(
        @"[（(]\s*(\d+(?:\.\d+)?)\s*分\s*[）)]",
        RegexOptions.Compiled);

    private static readonly Regex TrailingAnswerHeadPattern = new(
        @"^\s*(?:《[^》]+》\s*)?(?:【?\s*(?:参考)?答案(?:与解析|及解析)?\s*】?)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex BoilerplatePattern = new(
        @"学科网|组卷网|zxxk\.com|zujuan\.xkw\.com|原创精品资源|版权所有|精品试卷|关注公众号|第\s*\d+\s*页\s*[，,/／]?\s*共\s*\d+\s*页",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OptionLinePattern = new(
        @"(?:^|\s)[A-D]\s*[.．、]",
        RegexOptions.Compiled);

    private static readonly Regex ChoiceLettersOnlyPattern = new(
        @"^[A-D]{1,4}$",
        RegexOptions.Compiled);

    private static readonly Regex SubQuestionLinePattern = new(
        @"^\s*(?:[（(]\d+[）)]|[①②③④⑤⑥⑦⑧⑨⑩])",
        RegexOptions.Compiled);

    private static readonly Regex FigureCaptionPattern = new(
        @"^\s*(?:第\s*\d+\s*题图|图\s*[甲乙丙丁\d]+|\d+(?:[.．]\s*[（(]?\d+[）)]?)?\s*图|[甲乙丙丁](?:\s+[甲乙丙丁]){0,3})\s*$",
        RegexOptions.Compiled);

    public static ParsedExamPaper ParseFile(string path, bool cleanBoilerplate = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new PaperCraftException("请先选择要导入的试卷文件（.docx 或 .pdf）。");

        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
            throw new PaperCraftException($"找不到试卷文件：{Path.GetFileName(full)}");

        var ext = Path.GetExtension(full).ToLowerInvariant();
        return ext switch
        {
            ".docx" => ParseDocx(full, cleanBoilerplate),
            ".pdf" => ParsePdf(full, cleanBoilerplate),
            ".doc" => throw new PaperCraftException("暂不支持旧版 .doc 二进制格式，请在 Word/WPS 中另存为 .docx 或导出 PDF 后导入。"),
            _ => throw new PaperCraftException($"不支持的试卷格式「{ext}」，请选择 .docx 或 .pdf 文件。"),
        };
    }

    public static ParsedExamPaper ParseDocx(string path, bool cleanBoilerplate = true)
    {
        List<RawBlock> blocks = [];
        try
        {
            using var doc = WordprocessingDocument.Open(path, false);
            var main = doc.MainDocumentPart
                ?? throw new PaperCraftException("Word 文档内容为空，无法读取试卷。");
            var body = main.Document?.Body
                ?? throw new PaperCraftException("Word 文档缺少正文内容，无法解析。");

            foreach (var child in body.ChildElements)
            {
                if (child is Paragraph p)
                {
                    var text = ExtractParagraphText(p);
                    var images = ExtractParagraphImages(main, p);
                    blocks.Add(new RawBlock(text, images));
                }
                else if (child is Table table)
                {
                    var tableRows = new List<List<string>>();
                    var tableImages = new List<ParsedExamImage>();
                    var flatRowTexts = new List<string>();
                    foreach (var row in table.Elements<TableRow>())
                    {
                        var cells = new List<string>();
                        foreach (var cell in row.Elements<TableCell>())
                        {
                            var paras = cell.Elements<Paragraph>().ToList();
                            var cText = NormalizeWhitespace(string.Join(" ", paras.Select(ExtractParagraphText).Where(s => !string.IsNullOrWhiteSpace(s))));
                            cells.Add(cText);
                            foreach (var cp in paras)
                                tableImages.AddRange(ExtractParagraphImages(main, cp));
                        }
                        if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
                        {
                            tableRows.Add(cells);
                            flatRowTexts.Add(string.Join("  ", cells.Where(c => !string.IsNullOrWhiteSpace(c))));
                        }
                    }

                    if (tableRows.Count > 0 || tableImages.Count > 0)
                    {
                        blocks.Add(new RawBlock(string.Join("\n", flatRowTexts), tableImages, tableRows));
                    }
                }
            }
        }
        catch (PaperCraftException) { throw; }
        catch (Exception ex)
        {
            throw new PaperCraftException(TeachCraft.Shared.ErrorText.Describe(ex, "读取 Word 试卷"), ex);
        }

        return ParseBlocks(path, blocks, cleanBoilerplate);
    }

    public static ParsedExamPaper ParsePdf(string path, bool cleanBoilerplate = true)
    {
        List<RawBlock> blocks = [];
        try
        {
            using var pdf = PdfDocument.Open(path);
            foreach (var page in pdf.GetPages())
            {
                var lines = ExtractPdfPageLines(page);
                foreach (var line in lines)
                    blocks.Add(new RawBlock(line, []));
            }
        }
        catch (PaperCraftException) { throw; }
        catch (Exception ex)
        {
            throw new PaperCraftException(TeachCraft.Shared.ErrorText.Describe(ex, "读取 PDF 试卷"), ex);
        }

        return ParseBlocks(path, blocks, cleanBoilerplate);
    }

    internal static ParsedExamPaper ParseTextLines(string? sourcePath, IEnumerable<string> lines, bool cleanBoilerplate = true)
    {
        var blocks = lines.Select(l => new RawBlock(l, [])).ToList();
        return ParseBlocks(sourcePath, blocks, cleanBoilerplate);
    }

    private static ParsedExamPaper ParseBlocks(string? sourcePath, IReadOnlyList<RawBlock> rawBlocks, bool cleanBoilerplate)
    {
        var blocks = new List<RawBlock>();
        foreach (var b in rawBlocks)
        {
            if (b.TableRows is { Count: > 0 })
            {
                blocks.Add(b);
                continue;
            }
            var cleaned = NormalizeWhitespace(b.Text);
            if (cleanBoilerplate && !string.IsNullOrWhiteSpace(cleaned) && IsBoilerplateLine(cleaned))
                continue;
            if (string.IsNullOrWhiteSpace(cleaned) && b.Images.Count == 0)
                continue;
            blocks.Add(b with { Text = cleaned });
        }

        var warnings = new List<string>();
        var titleLines = new List<string>();
        var currentSection = "一、试题";
        var sectionDefaultScore = 3d;
        var currentSectionIsMultiple = false;
        var currentSectionIsChoice = false;
        var inTrailingAnswerBlock = false;

        var questions = new List<MutableQuestion>();
        MutableQuestion? current = null;
        var readingExplanation = false;
        var readingAnswer = false;
        var trailingAnswers = new Dictionary<string, (string? Ans, string? Exp)>(StringComparer.Ordinal);
        MutableQuestion? trailingCurrent = null;

        foreach (var block in blocks)
        {
            if (block.TableRows is { Count: > 0 } tableRows)
            {
                if (inTrailingAnswerBlock)
                {
                    List<string>? ids = null;
                    foreach (var row in tableRows)
                    {
                        var rowLine = NormalizeWhitespace(string.Join(" ", row.Where(c => !string.IsNullOrWhiteSpace(c))));
                        if (TryParseTrailingAnswerTableHeader(rowLine, out var hdrIds))
                        {
                            ids = hdrIds;
                        }
                        else if (ids is { Count: > 0 } && TryParseTrailingAnswerTableValues(rowLine, ids, out var pairs))
                        {
                            foreach (var (tid, ans) in pairs)
                            {
                                if (!trailingAnswers.TryGetValue(tid, out var prev) || string.IsNullOrWhiteSpace(prev.Ans))
                                    trailingAnswers[tid] = (ans, prev.Exp);
                            }
                            ids = null;
                        }
                    }
                    continue;
                }

                if (current is not null)
                {
                    var nonEmptyCells = tableRows.SelectMany(r => r).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
                    if (currentSectionIsChoice && nonEmptyCells.Count >= 2 && nonEmptyCells.All(c => OptionLinePattern.IsMatch(" " + c)))
                    {
                        foreach (var row in tableRows)
                        {
                            var lineStr = NormalizeWhitespace(string.Join("    ", row.Where(c => !string.IsNullOrWhiteSpace(c))));
                            if (!string.IsNullOrEmpty(lineStr))
                                AppendStemOrOption(current, lineStr, allowOptionSplit: true);
                        }
                    }
                    else
                    {
                        current.AddTable(tableRows);
                    }
                    current.AddImages(block.Images);
                }
                continue;
            }

            var line = block.Text;

            if (!inTrailingAnswerBlock && TrailingAnswerHeadPattern.IsMatch(line))
            {
                inTrailingAnswerBlock = true;
                current = null;
                readingAnswer = false;
                readingExplanation = false;
                continue;
            }

            if (inTrailingAnswerBlock)
            {
                var qMatch = QuestionStartPattern.Match(line);
                if (qMatch.Success && int.TryParse(qMatch.Groups[1].Value, out var qNum) && qNum <= 200)
                {
                    var idKey = qNum.ToString(CultureInfo.InvariantCulture);
                    trailingCurrent = new MutableQuestion(idKey, currentSection, 0, false);
                    var body = qMatch.Groups[3].Value.Trim();
                    if (TryExtractAnswerTag(body, out var a2, out var e2))
                    {
                        if (!string.IsNullOrWhiteSpace(a2)) trailingCurrent.AnswerLines.Add(a2);
                        if (!string.IsNullOrWhiteSpace(e2)) trailingCurrent.ExplanationLines.Add(e2);
                    }
                    else if (!string.IsNullOrWhiteSpace(body))
                    {
                        trailingCurrent.AnswerLines.Add(body);
                    }
                    MergeTrailingAnswer(trailingAnswers, trailingCurrent);
                    continue;
                }

                if (TryExtractAnswerTag(line, out var tAns, out var tExp))
                {
                    if (trailingCurrent is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(tAns)) trailingCurrent.AnswerLines.Add(tAns);
                        if (!string.IsNullOrWhiteSpace(tExp)) trailingCurrent.ExplanationLines.Add(tExp);
                        MergeTrailingAnswer(trailingAnswers, trailingCurrent);
                    }
                    continue;
                }

                if (trailingCurrent is not null && !string.IsNullOrWhiteSpace(line))
                {
                    if (trailingCurrent.ExplanationLines.Count > 0)
                        trailingCurrent.ExplanationLines.Add(line);
                    else
                        trailingCurrent.AnswerLines.Add(line);
                    MergeTrailingAnswer(trailingAnswers, trailingCurrent);
                }
                continue;
            }

            var secMatch = SectionHeaderPattern.Match(line);
            if (secMatch.Success)
            {
                currentSection = $"{secMatch.Groups[1].Value}、{secMatch.Groups[2].Value.Trim()}";
                var scoreMatch = SectionPerScorePattern.Match(line);
                if (scoreMatch.Success && double.TryParse(scoreMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sc))
                    sectionDefaultScore = sc;
                else
                    sectionDefaultScore = GuessDefaultScore(currentSection);

                currentSectionIsMultiple = currentSection.Contains("多选", StringComparison.Ordinal);
                currentSectionIsChoice = currentSectionIsMultiple || IsChoiceSection(currentSection);
                current = null;
                readingAnswer = false;
                readingExplanation = false;
                continue;
            }

            if (TryExtractAnswerTag(line, out var ansVal, out var expVal))
            {
                if (current is not null)
                {
                    if (ansVal is not null)
                    {
                        current.AnswerLines.Add(ansVal);
                        readingAnswer = true;
                        readingExplanation = false;
                    }
                    if (expVal is not null)
                    {
                        current.ExplanationLines.Add(expVal);
                        readingExplanation = true;
                        readingAnswer = false;
                    }
                }
                continue;
            }

            if (current is not null && !readingAnswer && !readingExplanation && current.TryAttachFigureCaption(line, block.Images))
                continue;

            var match = QuestionStartPattern.Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var qId) && qId <= 200)
            {
                var rest = match.Groups[3].Value.Trim();
                // 避免把卷头中的注意事项 "1. 答题前…" 误识别为第 1 题（当尚未遇到大题且含"注意"或卷首字样）
                if (questions.Count == 0 && titleLines.Any(t => t.Contains("注意", StringComparison.Ordinal)) && !OptionLinePattern.IsMatch(rest))
                {
                    titleLines.Add(line);
                    continue;
                }

                var inlineScore = InlineScorePattern.Match(rest);
                var qScore = inlineScore.Success && double.TryParse(inlineScore.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScore)
                    ? parsedScore
                    : sectionDefaultScore;

                current = new MutableQuestion(qId.ToString(CultureInfo.InvariantCulture), currentSection, qScore, currentSectionIsMultiple);
                if (!string.IsNullOrWhiteSpace(rest))
                    AppendStemOrOption(current, rest, allowOptionSplit: currentSectionIsChoice || questions.Count == 0);
                current.AddImages(block.Images);
                questions.Add(current);
                readingAnswer = false;
                readingExplanation = false;
                continue;
            }

            if (current is null)
            {
                if (!string.IsNullOrWhiteSpace(line) && titleLines.Count < 4)
                    titleLines.Add(line);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                current.AddImages(block.Images);
                continue;
            }

            if (readingExplanation)
                current.ExplanationLines.Add(line);
            else if (readingAnswer)
                current.AnswerLines.Add(line);
            else
            {
                AppendStemOrOption(current, line, allowOptionSplit: currentSectionIsChoice);
                current.AddImages(block.Images);
            }
        }

        // 回填文末参考答案表
        foreach (var q in questions)
        {
            if (q.AnswerLines.Count == 0 && trailingAnswers.TryGetValue(q.Id, out var pair))
            {
                if (!string.IsNullOrWhiteSpace(pair.Ans)) q.AnswerLines.Add(pair.Ans);
                if (!string.IsNullOrWhiteSpace(pair.Exp)) q.ExplanationLines.Add(pair.Exp);
            }
        }

        if (questions.Count == 0 && blocks.Count > 0)
        {
            // 保底拆分：若整卷没有标准题号格式，则将非空段落归为第 1 题，防止用户导入失败卡死。
            warnings.Add("未识别到标准题号（如 1. / 2.），已将正文整合并导入为第 1 题供手工微调。");
            var fallback = new MutableQuestion("1", "一、试卷正文", 10d, false);
            foreach (var b in blocks)
            {
                if (!string.IsNullOrWhiteSpace(b.Text)) fallback.AddStemText(b.Text);
                fallback.AddImages(b.Images);
            }
            questions.Add(fallback);
        }

        var validTitleLines = titleLines
            .Where(l => !l.Contains("注意", StringComparison.Ordinal)
                && !l.Contains("学校:", StringComparison.Ordinal)
                && !l.Contains("学校：", StringComparison.Ordinal)
                && !l.Contains("考试时间", StringComparison.Ordinal))
            .ToList();
        var mainTitle = validTitleLines.FirstOrDefault()
            ?? (sourcePath is not null ? Path.GetFileNameWithoutExtension(sourcePath) : "新组试卷");
        var subtitle = string.Empty;

        var parsedQuestions = questions
            .Select(q => q.Freeze())
            .ToArray();

        return new ParsedExamPaper(sourcePath, mainTitle, subtitle, parsedQuestions, warnings);
    }

    public static ParsedExamPaper CreateDemoPaper()
    {
        return new ParsedExamPaper(
            null,
            "2026 学年八年级上学期数学阶段性测试",
            "示例中学八年级备课组 · 合成演示卷",
            [
                new ParsedExamQuestion("1", "一、选择题（每小题 3 分）",
                    "下列一次函数的图像经过第一、二、四象限的是（    ）",
                    "A. y = x + 1    B. y = -x + 2    C. y = x - 1    D. y = -x - 2",
                    "B",
                    "由一次函数 k < 0、b > 0 经过一、二、四象限，只有 y = -x + 2 满足。",
                    3d, ParsedQuestionKind.SingleChoice),
                new ParsedExamQuestion("2", "一、选择题（每小题 3 分）",
                    "关于 x 的一元二次方程 x² - 4 = 0 的根为（    ）",
                    "A. x = 2    B. x = -2    C. x = ±2    D. 无解",
                    "C",
                    "移项得 x² = 4，开平方得 x = ±2。",
                    3d, ParsedQuestionKind.SingleChoice),
                new ParsedExamQuestion("3", "一、选择题（每小题 3 分）",
                    "若三角形两边长分别为 3 cm 和 5 cm，则第三边长可能为（    ）",
                    "A. 1 cm    B. 2 cm    C. 6 cm    D. 9 cm",
                    "C",
                    "根据三角形三边关系 5 - 3 < c < 5 + 3，即 2 < c < 8，故选 C。",
                    3d, ParsedQuestionKind.SingleChoice),
                new ParsedExamQuestion("4", "二、填空题（每小题 4 分）",
                    "已知矩形的一边长为 4 cm，面积为 12 cm²，则该矩形的周长为 ________ cm。",
                    null,
                    "14",
                    "另一边长为 12 ÷ 4 = 3 cm，故周长为 2 × (4 + 3) = 14 cm。",
                    4d, ParsedQuestionKind.FillBlank),
                new ParsedExamQuestion("5", "二、填空题（每小题 4 分）",
                    "化简代数式：2a(a + 3) - a² = ________。",
                    null,
                    "a² + 6a",
                    "去括号得 2a² + 6a - a² = a² + 6a。",
                    4d, ParsedQuestionKind.FillBlank),
                new ParsedExamQuestion("6", "三、解答题（共 18 分）",
                    "先化简，再求值：(1) 化简 x + 2x；(2) 展开 a(a + 3)；(3) 当 a = 3 时求 2a(a + 3) - a² 的值。",
                    null,
                    "(1) 3x；(2) a²+3a；(3) 27",
                    "分步合并同类项：2a(a+3)-a²=a²+6a，代入 a=3 得 9+18=27。",
                    8d, ParsedQuestionKind.ShortAnswer),
                new ParsedExamQuestion("7", "三、解答题（共 18 分）",
                    "如图，某学校综合实践小组测量教学楼前花坛周长，已知长与宽之比为 3:2，且长比宽多 4 米，求该花坛的面积。",
                    null,
                    "96 平方米",
                    "设长 3k、宽 2k，则 3k - 2k = 4 得 k = 4，长 12 米、宽 8 米，面积 96 平方米。",
                    10d, ParsedQuestionKind.ShortAnswer),
            ],
            []);
    }

    private static void AppendStemOrOption(MutableQuestion q, string text, bool allowOptionSplit = true)
    {
        if (allowOptionSplit && OptionLinePattern.IsMatch(text) && !q.StemLines.Any(SubQuestionLinePattern.IsMatch))
        {
            // 若题目与选项写在同一行（如 "题干（ ）A. ... B. ..."），按首个 A. 拆开
            var idxA = text.IndexOf("A.", StringComparison.Ordinal);
            if (idxA < 0) idxA = text.IndexOf("A．", StringComparison.Ordinal);
            if (idxA < 0) idxA = text.IndexOf("A、", StringComparison.Ordinal);
            if (idxA > 0)
            {
                q.AddStemText(text[..idxA].TrimEnd());
                q.OptionLines.Add(text[idxA..].Trim());
                return;
            }
            q.OptionLines.Add(text.Trim());
        }
        else
        {
            q.AddStemText(text.Trim());
        }
    }

    private static bool IsChoiceSection(string sectionTitle) =>
        sectionTitle.Contains("选择", StringComparison.Ordinal) ||
        sectionTitle.Contains("单选", StringComparison.Ordinal) ||
        sectionTitle.Contains("多选", StringComparison.Ordinal);

    private static bool TryParseTrailingAnswerTableHeader(string line, out List<string> ids)
    {
        ids = [];
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2 || !string.Equals(tokens[0], "题号", StringComparison.Ordinal))
            return false;

        for (var i = 1; i < tokens.Length; i++)
        {
            if (!int.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) || num <= 0 || num > 200)
                return false;
            ids.Add(num.ToString(CultureInfo.InvariantCulture));
        }
        return ids.Count > 0;
    }

    private static bool TryParseTrailingAnswerTableValues(
        string line,
        IReadOnlyList<string> ids,
        out List<(string Id, string Answer)> pairs)
    {
        pairs = [];
        if (line.StartsWith("答案：", StringComparison.Ordinal) || line.StartsWith("答案:", StringComparison.Ordinal))
            return false;

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2 || !string.Equals(tokens[0], "答案", StringComparison.Ordinal))
            return false;

        var count = Math.Min(ids.Count, tokens.Length - 1);
        for (var i = 0; i < count; i++)
            pairs.Add((ids[i], tokens[i + 1].Trim()));
        return pairs.Count > 0;
    }

    private static void MergeTrailingAnswer(
        Dictionary<string, (string? Ans, string? Exp)> map,
        MutableQuestion q)
    {
        var newAns = string.Join("\n", q.AnswerLines).Trim();
        var newExp = string.Join("\n", q.ExplanationLines).Trim();
        if (map.TryGetValue(q.Id, out var prev))
        {
            if (string.IsNullOrWhiteSpace(newAns) && !string.IsNullOrWhiteSpace(prev.Ans))
                newAns = prev.Ans;
            if (string.IsNullOrWhiteSpace(newExp) && !string.IsNullOrWhiteSpace(prev.Exp))
                newExp = prev.Exp;
        }
        map[q.Id] = (newAns, newExp);
    }

    private static bool TryExtractAnswerTag(string line, out string? answer, out string? explanation)
    {
        answer = null;
        explanation = null;

        var ansIdx = IndexOfAny(line, "【答案】", "[答案]", "答案：", "答案:");
        var expIdx = IndexOfAny(line, "【解析】", "【详解】", "【分析】", "[解析]", "解析：", "解析:");
        if (ansIdx < 0 && expIdx < 0) return false;

        if (ansIdx >= 0 && (expIdx < 0 || ansIdx < expIdx))
        {
            var tagLen = TagLengthAt(line, ansIdx);
            if (expIdx > ansIdx)
            {
                answer = line[(ansIdx + tagLen)..expIdx].Trim();
                var expLen = TagLengthAt(line, expIdx);
                explanation = line[(expIdx + expLen)..].Trim();
            }
            else
            {
                answer = line[(ansIdx + tagLen)..].Trim();
            }
            return true;
        }

        if (expIdx >= 0)
        {
            var expLen = TagLengthAt(line, expIdx);
            explanation = line[(expIdx + expLen)..].Trim();
            return true;
        }
        return false;
    }

    private static int IndexOfAny(string line, params string[] tags)
    {
        var best = -1;
        foreach (var t in tags)
        {
            var idx = line.IndexOf(t, StringComparison.Ordinal);
            if (idx >= 0 && (best < 0 || idx < best))
                best = idx;
        }
        return best;
    }

    private static int TagLengthAt(string line, int idx)
    {
        string[] all = ["【答案】", "【解析】", "【详解】", "【分析】", "[答案]", "[解析]", "答案：", "答案:", "解析：", "解析:"];
        foreach (var t in all)
            if (idx + t.Length <= line.Length && string.Compare(line, idx, t, 0, t.Length, StringComparison.Ordinal) == 0)
                return t.Length;
        return 0;
    }

    private static bool IsBoilerplateLine(string line) => BoilerplatePattern.IsMatch(line);

    private static double GuessDefaultScore(string sectionTitle)
    {
        if (sectionTitle.Contains("多选", StringComparison.Ordinal)) return 4d;
        if (IsChoiceSection(sectionTitle)) return 3d;
        if (sectionTitle.Contains("判断", StringComparison.Ordinal)) return 2d;
        if (sectionTitle.Contains("填空", StringComparison.Ordinal)) return 4d;
        if (sectionTitle.Contains("作图", StringComparison.Ordinal)) return 4d;
        return 8d;
    }

    private static string NormalizeWhitespace(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        return MultiSpacePattern().Replace(s.Replace('\u00A0', ' '), " ").Trim();
    }

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpacePattern();

    private static string ExtractParagraphText(Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var child in p.ChildElements)
            AppendParagraphElementText(child, sb);
        return sb.ToString();
    }

    private static void AppendParagraphElementText(OpenXmlElement elem, StringBuilder sb)
    {
        var local = elem.LocalName;
        if (local is "Fallback" or "del" or "delText" or "moveFrom" or "bookmarkStart" or "bookmarkEnd"
            or "pPr" or "rPr" or "oMathPr" or "ctrlPr" or "fPr" or "dPr" or "sSubPr" or "sSupPr"
            or "sSubSupPr" or "radPr" or "naryPr")
            return;

        if (elem is AlternateContent alt)
        {
            var chosen = alt.GetFirstChild<AlternateContentChoice>() ?? (OpenXmlElement?)alt.GetFirstChild<AlternateContentFallback>();
            if (chosen is not null)
                foreach (var c in chosen.ChildElements) AppendParagraphElementText(c, sb);
            return;
        }

        if (elem is Run wRun && wRun.RunProperties?.VerticalTextAlignment?.Val?.Value == VerticalPositionValues.Superscript)
        {
            var inner = new StringBuilder();
            foreach (var c in wRun.ChildElements) AppendParagraphElementText(c, inner);
            sb.Append(FormatSuperscript(inner.ToString()));
            return;
        }

        if (elem is TabChar || local == "tab" || elem is Break || local == "br")
        {
            sb.Append(' ');
            return;
        }

        if (local == "t")
        {
            sb.Append(elem.InnerText);
            return;
        }

        if (elem.NamespaceUri.Contains("officeDocument/2006/math", StringComparison.Ordinal))
        {
            switch (local)
            {
                case "f":
                {
                    var num = ExtractMathChildText(elem, "num");
                    var den = ExtractMathChildText(elem, "den");
                    if (!string.IsNullOrEmpty(num) || !string.IsNullOrEmpty(den))
                        sb.Append(WrapIfCompoundMath(num)).Append('/').Append(WrapIfCompoundMath(den));
                    return;
                }
                case "sSub":
                {
                    var b = ExtractMathChildText(elem, "e");
                    var sub = ExtractMathChildText(elem, "sub");
                    sb.Append(b).Append(sub);
                    return;
                }
                case "sSup":
                {
                    var b = ExtractMathChildText(elem, "e");
                    var sup = ExtractMathChildText(elem, "sup");
                    sb.Append(b).Append(FormatSuperscript(sup));
                    return;
                }
                case "sSubSup":
                {
                    var b = ExtractMathChildText(elem, "e");
                    var sub = ExtractMathChildText(elem, "sub");
                    var sup = ExtractMathChildText(elem, "sup");
                    sb.Append(b).Append(sub).Append(FormatSuperscript(sup));
                    return;
                }
                case "rad":
                {
                    var inner = ExtractMathChildText(elem, "e");
                    sb.Append('√').Append(WrapIfCompoundMath(inner));
                    return;
                }
                case "d":
                {
                    var dPr = elem.ChildElements.FirstOrDefault(c => c.LocalName == "dPr");
                    var beg = dPr?.ChildElements.FirstOrDefault(c => c.LocalName == "begChr")?.GetAttributes().FirstOrDefault(a => a.LocalName == "val").Value ?? "(";
                    var end = dPr?.ChildElements.FirstOrDefault(c => c.LocalName == "endChr")?.GetAttributes().FirstOrDefault(a => a.LocalName == "val").Value ?? ")";
                    var args = elem.ChildElements.Where(c => c.LocalName == "e").Select(e =>
                    {
                        var argSb = new StringBuilder();
                        foreach (var c in e.ChildElements) AppendParagraphElementText(c, argSb);
                        return argSb.ToString();
                    }).ToArray();
                    sb.Append(beg).Append(string.Join(", ", args)).Append(end);
                    return;
                }
            }
        }

        foreach (var child in elem.ChildElements)
            AppendParagraphElementText(child, sb);
    }

    private static string ExtractMathChildText(OpenXmlElement parent, string partName)
    {
        var part = parent.ChildElements.FirstOrDefault(c => c.LocalName == partName);
        if (part is null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var child in part.ChildElements)
            AppendParagraphElementText(child, sb);
        return sb.ToString().Trim();
    }

    private static string WrapIfCompoundMath(string value)
    {
        if (value.Length <= 2 || !value.Any(ch => ch is '+' or '-' or ' ' or '/' or '*'))
            return value;
        return $"({value})";
    }

    private static string FormatSuperscript(string sup)
    {
        if (string.IsNullOrEmpty(sup)) return string.Empty;
        var converted = new StringBuilder(sup.Length);
        foreach (var ch in sup)
        {
            var mapped = ch switch
            {
                '0' => '⁰', '1' => '¹', '2' => '²', '3' => '³', '4' => '⁴',
                '5' => '⁵', '6' => '⁶', '7' => '⁷', '8' => '⁸', '9' => '⁹',
                '+' => '⁺', '-' => '⁻',
                _ => '\0',
            };
            if (mapped == '\0')
                return sup.Length == 1 ? $"^{sup}" : $"^({sup})";
            converted.Append(mapped);
        }
        return converted.ToString();
    }

    private static List<ParsedExamImage> ExtractParagraphImages(MainDocumentPart main, Paragraph p)
    {
        var list = new List<ParsedExamImage>();
        foreach (var child in p.ChildElements)
            AppendParagraphImages(main, child, list);
        return list;
    }

    private static void AppendParagraphImages(MainDocumentPart main, OpenXmlElement elem, List<ParsedExamImage> output)
    {
        if (elem.LocalName is "Fallback" or "del" or "moveFrom") return;

        if (elem is AlternateContent alt)
        {
            var chosen = alt.GetFirstChild<AlternateContentChoice>() ?? (OpenXmlElement?)alt.GetFirstChild<AlternateContentFallback>();
            if (chosen is not null)
                foreach (var c in chosen.ChildElements) AppendParagraphImages(main, c, output);
            return;
        }

        if (elem is Drawing drawing)
        {
            var (prefW, prefH) = ReadDrawingExtentPt(drawing);
            var blip = drawing.Descendants<Blip>().FirstOrDefault();
            var relId = blip?.Embed?.Value;
            TryAddImagePart(main, relId, prefW, prefH, output);
            return;
        }

        if (elem.LocalName == "pict")
        {
            foreach (var shape in elem.Descendants().Where(d => d.LocalName is "shape" or "rect" or "oval"))
            {
                var (prefW, prefH) = ReadVmlShapeSizePt(shape);
                var relId = shape.Descendants()
                    .Where(d => d.LocalName == "imagedata")
                    .Select(d => d.GetAttributes().FirstOrDefault(a => a.LocalName == "id").Value)
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                if (!string.IsNullOrWhiteSpace(relId))
                    TryAddImagePart(main, relId, prefW, prefH, output);
            }
            return;
        }

        foreach (var child in elem.ChildElements)
            AppendParagraphImages(main, child, output);
    }

    private static void TryAddImagePart(
        MainDocumentPart main,
        string? relId,
        double? prefWidthPt,
        double? prefHeightPt,
        List<ParsedExamImage> output)
    {
        if (string.IsNullOrWhiteSpace(relId)) return;
        try
        {
            if (main.GetPartById(relId) is not ImagePart imgPart) return;
            using var stream = imgPart.GetStream();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            if (ms.Length == 0) return;

            var bytes = ms.ToArray();
            if (ExamImageLayoutHelper.IsDegenerateOrBlankImage(bytes, prefWidthPt, prefHeightPt))
                return;

            output.Add(new ParsedExamImage(bytes, prefWidthPt, prefHeightPt));
        }
        catch (ArgumentOutOfRangeException) { }
        catch (IOException) { }
    }

    private static (double? WidthPt, double? HeightPt) ReadDrawingExtentPt(Drawing drawing)
    {
        var wpExtent = drawing.Descendants<DW.Extent>().FirstOrDefault();
        if (wpExtent?.Cx?.Value is long cx && wpExtent.Cy?.Value is long cy && cx > 0 && cy > 0)
            return (cx / ExamImageLayoutHelper.EmusPerPoint, cy / ExamImageLayoutHelper.EmusPerPoint);

        var aExt = drawing.Descendants<A.Extents>().FirstOrDefault();
        if (aExt?.Cx?.Value is long ax && aExt.Cy?.Value is long ay && ax > 0 && ay > 0)
            return (ax / ExamImageLayoutHelper.EmusPerPoint, ay / ExamImageLayoutHelper.EmusPerPoint);

        return (null, null);
    }

    private static (double? WidthPt, double? HeightPt) ReadVmlShapeSizePt(OpenXmlElement shape)
    {
        var style = shape.GetAttributes().FirstOrDefault(a => a.LocalName == "style").Value;
        if (string.IsNullOrWhiteSpace(style)) return (null, null);
        return (ParseCssSizePt(style, "width"), ParseCssSizePt(style, "height"));
    }

    private static double? ParseCssSizePt(string style, string propName)
    {
        var m = Regex.Match(style, $@"\b{propName}\s*:\s*([\d.]+)\s*(pt|in|cm|mm|px)?", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val <= 0)
            return null;
        return m.Groups[2].Value.ToLowerInvariant() switch
        {
            "in" => val * 72d,
            "cm" => val * 72d / 2.54d,
            "mm" => val * 72d / 25.4d,
            "px" => val * 0.75d,
            _ => val,
        };
    }

    private static List<string> ExtractPdfPageLines(UglyToad.PdfPig.Content.Page page)
    {
        var words = page.GetWords().ToList();
        if (words.Count == 0)
        {
            return page.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();
        }

        // 按 Y 坐标由上到下聚合成行，同 Y 容差内的词按 X 排序拼接。
        var ordered = words
            .OrderByDescending(w => Math.Round(w.BoundingBox.Bottom / 5d))
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();

        var lines = new List<string>();
        var currentLine = new StringBuilder();
        double? currentY = null;
        foreach (var w in ordered)
        {
            var bucketY = Math.Round(w.BoundingBox.Bottom / 5d);
            if (currentY is not null && Math.Abs(bucketY - currentY.Value) > 0.5)
            {
                var lineStr = currentLine.ToString().Trim();
                if (lineStr.Length > 0) lines.Add(lineStr);
                currentLine.Clear();
            }
            if (currentLine.Length > 0) currentLine.Append(' ');
            currentLine.Append(w.Text);
            currentY = bucketY;
        }
        if (currentLine.Length > 0)
        {
            var last = currentLine.ToString().Trim();
            if (last.Length > 0) lines.Add(last);
        }
        return lines;
    }

    private sealed record RawBlock(string Text, List<ParsedExamImage> Images, List<List<string>>? TableRows = null);

    private sealed class MutableQuestion(string id, string section, double score, bool sectionMultiple)
    {
        public string Id { get; } = id;
        public string SectionTitle { get; } = section;
        public double Score { get; } = score;
        public bool SectionMultiple { get; } = sectionMultiple;
        public List<string> StemLines { get; } = [];
        public List<string> OptionLines { get; } = [];
        public List<string> AnswerLines { get; } = [];
        public List<string> ExplanationLines { get; } = [];
        public List<ParsedExamImage> Images { get; } = [];
        public List<ExamContentBlock> ContentBlocks { get; } = [];

        public void AddStemText(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            StemLines.Add(line);
            if (ContentBlocks.Count > 0 && ContentBlocks[^1] is ExamTextBlock tb)
                ContentBlocks[^1] = new ExamTextBlock($"{tb.Text}\n{line}");
            else
                ContentBlocks.Add(new ExamTextBlock(line));
        }

        public void AddImages(IReadOnlyList<ParsedExamImage> imgs)
        {
            if (imgs.Count == 0) return;
            Images.AddRange(imgs);
            if (ContentBlocks.Count > 0 && ContentBlocks[^1] is ExamImageBlock ib && string.IsNullOrEmpty(ib.Caption))
            {
                ContentBlocks[^1] = new ExamImageBlock(ib.Images.Concat(imgs).ToArray(), ib.Caption);
            }
            else
            {
                ContentBlocks.Add(new ExamImageBlock(imgs.ToArray()));
            }
        }

        public void AddTable(IReadOnlyList<IReadOnlyList<string>> rows)
        {
            if (rows.Count == 0) return;
            foreach (var r in rows)
            {
                var line = NormalizeWhitespace(string.Join("  ", r.Where(c => !string.IsNullOrWhiteSpace(c))));
                if (!string.IsNullOrWhiteSpace(line))
                    StemLines.Add(line);
            }
            ContentBlocks.Add(new ExamTableBlock(rows.Select(r => (IReadOnlyList<string>)r.ToArray()).ToArray()));
        }

        public bool TryAttachFigureCaption(string line, IReadOnlyList<ParsedExamImage> blockImages)
        {
            if (blockImages.Count == 0 &&
                ContentBlocks.Count > 0 &&
                ContentBlocks[^1] is ExamImageBlock ib &&
                string.IsNullOrEmpty(ib.Caption) &&
                FigureCaptionPattern.IsMatch(line))
            {
                ContentBlocks[^1] = ib with { Caption = line.Trim() };
                return true;
            }
            return false;
        }

        public ParsedExamQuestion Freeze()
        {
            var stem = string.Join("\n", StemLines).Trim();
            var opts = OptionLines.Count > 0 ? string.Join("    ", OptionLines).Trim() : null;
            var ans = AnswerLines.Count > 0 ? string.Join(" ", AnswerLines).Trim() : null;
            var exp = ExplanationLines.Count > 0 ? string.Join(" ", ExplanationLines).Trim() : null;

            ParsedQuestionKind kind;
            if (opts is not null || IsChoiceSection(SectionTitle))
            {
                var cleanAns = (ans ?? string.Empty).Trim().ToUpperInvariant();
                kind = (SectionMultiple || (cleanAns.Length > 1 && ChoiceLettersOnlyPattern.IsMatch(cleanAns)))
                    ? ParsedQuestionKind.MultipleChoice
                    : ParsedQuestionKind.SingleChoice;
            }
            else if (SectionTitle.Contains("填空", StringComparison.Ordinal) ||
                     (!ExamQuestionFormatHelper.IsExplicitNonFillSubjectiveSection(SectionTitle) &&
                      (stem.Contains("____", StringComparison.Ordinal) || stem.Contains("（  ", StringComparison.Ordinal))))
            {
                kind = ParsedQuestionKind.FillBlank;
            }
            else
            {
                kind = ParsedQuestionKind.ShortAnswer;
            }

            var rawBytes = Images.Count > 0 ? Images.Select(i => i.Bytes).ToArray() : null;
            var meta = Images.Count > 0 ? Images.ToArray() : null;
            var blocks = ContentBlocks.Count > 0 ? ContentBlocks.ToArray() : null;
            return new ParsedExamQuestion(
                Id,
                SectionTitle,
                string.IsNullOrWhiteSpace(stem) ? $"第 {Id} 题" : stem,
                opts,
                ans,
                exp,
                Score > 0 ? Score : 3d,
                kind,
                rawBytes,
                meta,
                blocks);
        }
    }
}
