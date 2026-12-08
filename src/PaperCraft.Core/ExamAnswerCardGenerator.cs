using System.Text.RegularExpressions;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;

namespace PaperCraft.Core;

/// <summary>
/// 配套 A4 学生答题卡生成器：
/// 支持「按原卷题序（1→N 顺序不跳号）」与「按题型归类（选择集中 → 填空集中 → 解答集中）」两种样式，
/// 自动排版选择题 [A][B][C][D] 涂卡格、填空题横线区与解答题书写大框，
/// 并精确记录每道题的归一化坐标 <see cref="NormalizedRect"/>，供无缝推送到「辑册 · 布置作业」直接按卡判分。
/// </summary>
public static partial class ExamAnswerCardGenerator
{
    public const int CardPixelWidth = 1190;   // A4 @ ~144 DPI
    public const int CardPixelHeight = 1684;

    private static readonly SKColor InkBlack = SKColor.Parse("#141413");
    private static readonly SKColor InkMuted = SKColor.Parse("#5E5A50");
    private static readonly SKColor BoxBorder = SKColor.Parse("#9A9488");
    private static readonly SKColor AccentBorder = SKColor.Parse("#C6613F");

    private static readonly Regex BlankUnderscorePattern = new(@"_{2,}|（\s{2,}）|\(\s{2,}\)", RegexOptions.Compiled);
    private static readonly string[] ChineseSectionNumbers = ["一", "二", "三", "四", "五", "六", "七", "八"];

    public static (IReadOnlyList<SKBitmap> Pages, IReadOnlyList<GradingQuestion> QuestionBoxes) RenderAnswerCard(
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style = ExamAnswerCardStyle.ByPaperOrder)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(header);

        var w = (float)CardPixelWidth;
        var h = (float)CardPixelHeight;
        var marginX = 68f;
        var marginTop = 64f;
        var marginBottom = 72f;
        var contentW = w - marginX * 2f;

        using var bodyFace = ExamPaperPdfRenderer.ResolveBodyTypeface();
        using var boldFace = ExamPaperPdfRenderer.ResolveBoldTypeface(bodyFace);
        using var titleFont = new SKFont(boldFace, 28f);
        using var subFont = new SKFont(boldFace, 17f);
        using var boxFont = new SKFont(bodyFace, 18f);
        using var smallFont = new SKFont(bodyFace, 14f);

        using var inkPaint = new SKPaint { Color = InkBlack, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = InkMuted, IsAntialias = true };
        using var boxPaint = new SKPaint { Color = BoxBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
        using var accentPaint = new SKPaint { Color = AccentBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, IsAntialias = true };
        using var headerFill = new SKPaint { Color = SKColor.Parse("#FAF9F5"), Style = SKPaintStyle.Fill, IsAntialias = true };

        var pages = new List<SKBitmap>();
        var collectedBoxes = new List<GradingQuestion>();

        SKBitmap? bmp = null;
        SKCanvas? canvas = null;
        var pageNo = 0;
        var cursorY = marginTop;

        void NewPage()
        {
            if (bmp is not null)
            {
                pages.Add(bmp);
                canvas?.Dispose();
            }
            pageNo++;
            bmp = new SKBitmap(CardPixelWidth, CardPixelHeight);
            canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.White);
            cursorY = marginTop;

            if (pageNo == 1)
            {
                var cardTitle = $"{(string.IsNullOrWhiteSpace(header.MainTitle) ? paper.MainTitle : header.MainTitle)} · 答题卡";
                canvas.DrawText(cardTitle, w / 2f, cursorY + 26f, SKTextAlign.Center, titleFont, inkPaint);
                cursorY += 46f;

                // 姓名 / 班级 / 学号框
                canvas.DrawRect(marginX, cursorY, contentW, 64f, headerFill);
                canvas.DrawRect(marginX, cursorY, contentW, 64f, accentPaint);
                canvas.DrawText("班级：____________    姓名：____________    学号 / 考号：__________________",
                    marginX + 20f, cursorY + 40f, SKTextAlign.Left, boxFont, inkPaint);
                cursorY += 84f;
            }
        }

        void DrawSectionHeading(string heading)
        {
            var lines = ExamPaperPdfRenderer.WrapText(heading, subFont, contentW - 4f);
            var needed = lines.Count * 24f + 46f;
            if (cursorY + needed > h - marginBottom) NewPage();
            foreach (var line in lines)
            {
                canvas!.DrawText(line, marginX, cursorY + 19f, SKTextAlign.Left, subFont, inkPaint);
                cursorY += 24f;
            }
            cursorY += 6f;
        }

        void DrawChoiceGrid(string? initialHeading, IReadOnlyList<ParsedExamQuestion> choices)
        {
            if (choices.Count == 0) return;

            const float cellH = 44f;
            var colW = (contentW - 24f) / 2f;
            var offset = 0;
            var isContinued = false;

            while (offset < choices.Count)
            {
                var headingText = !isContinued
                    ? initialHeading
                    : (string.IsNullOrWhiteSpace(initialHeading) ? "选择题（续）" : $"{initialHeading.Split('（')[0]}（续）");

                var headerH = string.IsNullOrWhiteSpace(headingText) ? 0f : 32f;
                var availRows = (int)Math.Floor((h - marginBottom - cursorY - headerH - 24f) / cellH);
                if (availRows < 1)
                {
                    NewPage();
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(headingText))
                {
                    canvas!.DrawText(headingText, marginX, cursorY + 20f, SKTextAlign.Left, subFont, inkPaint);
                    cursorY += headerH;
                }

                var remainingItems = choices.Count - offset;
                var chunkCount = Math.Min(remainingItems, availRows * 2);
                var rows = (int)Math.Ceiling(chunkCount / 2d);

                var boxTop = cursorY;
                canvas!.DrawRect(marginX, boxTop, contentW, rows * cellH + 16f, boxPaint);
                cursorY += 10f;

                for (var i = 0; i < chunkCount; i++)
                {
                    var q = choices[offset + i];
                    var col = i % 2;
                    var row = i / 2;
                    var cx = marginX + 16f + col * (colW + 24f);
                    var cy = cursorY + row * cellH;
                    canvas.DrawText($"{q.Id,2}.   [ A ]   [ B ]   [ C ]   [ D ]", cx, cy + 28f, SKTextAlign.Left, boxFont, inkPaint);

                    var norm = new NormalizedRect(
                        (cx - 6f) / CardPixelWidth,
                        cy / CardPixelHeight,
                        (colW - 12f) / CardPixelWidth,
                        cellH / CardPixelHeight).Clamp();
                    collectedBoxes.Add(ToGradingQuestion(q, norm));
                }

                cursorY = boxTop + rows * cellH + 30f;
                offset += chunkCount;
                isContinued = true;
            }
        }

        void DrawSubjectiveQuestionBox(ParsedExamQuestion q)
        {
            var isFill = q.Kind == ParsedQuestionKind.FillBlank;
            var rawBlankHits = BlankUnderscorePattern.Matches(q.Stem).Count;
            var blankHits = isFill ? Math.Max(1, rawBlankHits) : 0;
            var lineUnits = isFill ? Math.Clamp(blankHits, 1, 3) : 1;
            var hasDrawingImages = ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q);

            const float cardScale = 2.0f;
            List<(IReadOnlyList<ExamImageRow> Rows, string? Caption)>? preparedBlocks = null;
            var rawDiagramsH = 0f;

            if (hasDrawingImages)
            {
                var contentImgBlocks = q.ContentBlocks?
                    .OfType<ExamImageBlock>()
                    .Where(b => b.Images.Count > 0)
                    .Select(b => ((IReadOnlyList<ParsedExamImage>)b.Images, b.Caption))
                    .ToList();

                var sourceBlocks = contentImgBlocks is { Count: > 0 }
                    ? contentImgBlocks
                    : [(q.EffectiveImages, (string?)null)];

                var totalImgCount = sourceBlocks.Sum(b => b.Item1.Count);
                var preset = totalImgCount == 1 ? ExamImageSizePreset.Large : ExamImageSizePreset.Balanced;
                var availWidthPt = (contentW - 64f) / cardScale;

                preparedBlocks = new List<(IReadOnlyList<ExamImageRow>, string?)>(sourceBlocks.Count);
                foreach (var (imgs, caption) in sourceBlocks)
                {
                    var rows = ExamImageLayoutHelper.ArrangeIntoRows(imgs, availWidthPt, preset);
                    if (rows.Count == 0)
                        continue;

                    preparedBlocks.Add((rows, caption));
                    foreach (var row in rows)
                        rawDiagramsH += (float)row.RowHeightPt * cardScale + 10f;
                    if (!string.IsNullOrWhiteSpace(caption))
                        rawDiagramsH += 22f;
                }

                if (preparedBlocks.Count == 0)
                    hasDrawingImages = false;
            }

            float qBoxH;
            var scaleAdjust = 1f;
            const float headerH = 38f;
            const float diagramPadTop = 10f;
            var drawBlankLines = isFill ? Math.Clamp(rawBlankHits, 0, 3) : 0;
            var fillFooterH = drawBlankLines > 0
                ? (drawBlankLines == 1 ? 42f : 26f + drawBlankLines * 34f)
                : 0f;
            var diagramPadBottom = fillFooterH > 0f ? 12f : 28f;

            if (hasDrawingImages && preparedBlocks is not null)
            {
                var maxBoxH = h - marginTop - marginBottom - 16f;
                var overheadH = headerH + diagramPadTop + diagramPadBottom + fillFooterH;
                var maxDiagramBudget = Math.Max(140f, maxBoxH - overheadH);
                if (rawDiagramsH > maxDiagramBudget)
                    scaleAdjust = maxDiagramBudget / rawDiagramsH;

                var renderedDiagramsH = rawDiagramsH * scaleAdjust;
                var baseMinH = isFill ? 44f + Math.Max(1, drawBlankLines) * 34f : 195f;
                qBoxH = Math.Min(maxBoxH, Math.Max(baseMinH, overheadH + renderedDiagramsH));
            }
            else
            {
                qBoxH = isFill
                    ? 44f + lineUnits * 34f
                    : (q.SectionTitle.Contains("计算", StringComparison.Ordinal) ? 235f : 195f);
            }

            if (cursorY + qBoxH > h - marginBottom)
                NewPage();

            canvas!.DrawRect(marginX, cursorY, contentW, qBoxH, boxPaint);
            if (hasDrawingImages && preparedBlocks is not null)
            {
                var headerText = drawBlankLines > 0
                    ? $"{q.Id}.  作图与填空作答（{q.Score:0.##}分）："
                    : $"{q.Id}.  作图作答区（{q.Score:0.##}分）：";
                canvas.DrawText(headerText, marginX + 16f, cursorY + 30f, SKTextAlign.Left, boxFont, inkPaint);

                var itemPxScale = cardScale * scaleAdjust;
                var imgCursorY = cursorY + headerH + diagramPadTop;

                foreach (var (rows, caption) in preparedBlocks)
                {
                    foreach (var row in rows)
                    {
                        var rowW = row.Items.Sum(it => (float)it.WidthPt * itemPxScale)
                            + Math.Max(0, row.Items.Count - 1) * ((float)row.GapPt * itemPxScale);
                        var rowH = (float)row.RowHeightPt * itemPxScale;
                        var drawX = marginX + Math.Max(20f, (contentW - rowW) / 2f);

                        foreach (var item in row.Items)
                        {
                            var drawW = (float)item.WidthPt * itemPxScale;
                            var drawH = (float)item.HeightPt * itemPxScale;
                            var yOffset = (rowH - drawH) / 2f;
                            using var imgBitmap = SKBitmap.Decode(item.Bytes);
                            if (imgBitmap is not null)
                            {
                                var dest = SKRect.Create(drawX, imgCursorY + yOffset, drawW, drawH);
                                canvas.DrawBitmap(imgBitmap, dest);
                            }

                            drawX += drawW + (float)row.GapPt * itemPxScale;
                        }

                        imgCursorY += rowH + 10f * scaleAdjust;
                    }

                    if (!string.IsNullOrWhiteSpace(caption))
                    {
                        canvas.DrawText(caption, marginX + contentW / 2f, imgCursorY + 8f,
                            SKTextAlign.Center, smallFont, mutedPaint);
                        imgCursorY += 22f * scaleAdjust;
                    }
                }

                if (drawBlankLines == 1)
                {
                    var fy = cursorY + qBoxH - 18f;
                    canvas.DrawText("填空：________________________________________________________",
                        marginX + 24f, fy, SKTextAlign.Left, boxFont, inkPaint);
                }
                else if (drawBlankLines > 1)
                {
                    var fyStart = cursorY + qBoxH - 14f - (drawBlankLines - 1) * 34f;
                    for (var li = 0; li < drawBlankLines; li++)
                    {
                        canvas.DrawText($"({li + 1}) __________________________________________________",
                            marginX + 24f, fyStart + li * 34f, SKTextAlign.Left, boxFont, inkPaint);
                    }
                }
            }
            else if (isFill)
            {
                if (lineUnits == 1)
                {
                    canvas.DrawText($"{q.Id}.  ________________________________________________________（填空）",
                        marginX + 16f, cursorY + 46f, SKTextAlign.Left, boxFont, inkPaint);
                }
                else
                {
                    canvas.DrawText($"{q.Id}.  填空作答（共 {lineUnits} 空）：",
                        marginX + 16f, cursorY + 30f, SKTextAlign.Left, boxFont, inkPaint);
                    for (var li = 0; li < lineUnits; li++)
                    {
                        var ly = cursorY + 64f + li * 34f;
                        canvas.DrawText($"({li + 1}) __________________________________________________",
                            marginX + 24f, ly, SKTextAlign.Left, boxFont, inkPaint);
                    }
                }
            }
            else
            {
                var label = q.SectionTitle.Contains("作图", StringComparison.Ordinal) ? "作图作答区" : "解答作答区";
                canvas.DrawText($"{q.Id}.  {label}（{q.Score:0.##}分）：",
                    marginX + 16f, cursorY + 32f, SKTextAlign.Left, boxFont, inkPaint);
            }

            var norm = new NormalizedRect(
                marginX / CardPixelWidth,
                cursorY / CardPixelHeight,
                contentW / CardPixelWidth,
                qBoxH / CardPixelHeight).Clamp();
            collectedBoxes.Add(ToGradingQuestion(q, norm));

            cursorY += qBoxH + 16f;
        }

        NewPage();

        if (style == ExamAnswerCardStyle.ByQuestionType)
        {
            var choiceQuestions = paper.Questions
                .Where(q => q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
                .ToList();
            var fillQuestions = paper.Questions
                .Where(q => q.Kind == ParsedQuestionKind.FillBlank)
                .ToList();
            var shortQuestions = paper.Questions
                .Where(q => q.Kind == ParsedQuestionKind.ShortAnswer)
                .ToList();

            var secIdx = 0;
            if (choiceQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                DrawChoiceGrid($"{cn}、选择题（用 2B 铅笔或黑色签字笔涂满对应选项框）", choiceQuestions);
            }
            if (fillQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                DrawSectionHeading($"{cn}、填空题（请在对应题号横线上填写答案）");
                foreach (var q in fillQuestions)
                    DrawSubjectiveQuestionBox(q);
            }
            if (shortQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                DrawSectionHeading($"{cn}、解答题（请在各题框内规范作答）");
                foreach (var q in shortQuestions)
                    DrawSubjectiveQuestionBox(q);
            }
        }
        else
        {
            // 按原卷题序依次排布（1→N 不跳序）
            var i = 0;
            string? printedSection = null;
            while (i < paper.Questions.Count)
            {
                var q = paper.Questions[i];
                var isChoice = q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice;
                if (isChoice)
                {
                    var runSection = q.SectionTitle;
                    var choiceRun = new List<ParsedExamQuestion>();
                    while (i < paper.Questions.Count)
                    {
                        var cur = paper.Questions[i];
                        var curChoice = cur.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice;
                        if (!curChoice || !string.Equals(cur.SectionTitle, runSection, StringComparison.Ordinal))
                            break;
                        choiceRun.Add(cur);
                        i++;
                    }
                    var secHead = string.Equals(runSection, printedSection, StringComparison.Ordinal)
                        ? null
                        : $"{FormatShortSectionTitle(runSection)}（用 2B 铅笔或黑色签字笔涂满对应选项框）";
                    printedSection = runSection;
                    DrawChoiceGrid(secHead, choiceRun);
                }
                else
                {
                    if (!string.Equals(q.SectionTitle, printedSection, StringComparison.Ordinal))
                    {
                        DrawSectionHeading(FormatShortSectionTitle(q.SectionTitle));
                        printedSection = q.SectionTitle;
                    }
                    DrawSubjectiveQuestionBox(q);
                    i++;
                }
            }
        }

        if (bmp is not null)
        {
            pages.Add(bmp);
            canvas?.Dispose();
        }

        for (var p = 0; p < pages.Count; p++)
        {
            using var fCanvas = new SKCanvas(pages[p]);
            var modeTag = style == ExamAnswerCardStyle.ByQuestionType ? "按题型" : "按题序";
            fCanvas.DrawText($"知微成卷配套答题卡（{modeTag}） · 第 {p + 1} 页 / 共 {pages.Count} 页",
                w / 2f, h - 26f, SKTextAlign.Center, smallFont, mutedPaint);
        }

        return (pages, collectedBoxes.OrderBy(q => ParseNumericId(q.Id)).ToArray());
    }

    public static IReadOnlyList<GradingQuestion> SaveAnswerCardPdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style = ExamAnswerCardStyle.ByPaperOrder)
    {
        var (pages, boxes) = RenderAnswerCard(paper, header, style);
        try
        {
            using var doc = new PdfDocument();
            doc.Info.Title = $"{paper.MainTitle} - 答题卡";
            foreach (var bmp in pages)
            {
                var page = doc.AddPage();
                page.Size = PageSize.A4;
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 95);
                using var ms = new MemoryStream(data.ToArray());
                using var xImg = XImage.FromStream(ms);
                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawImage(xImg, 0, 0, page.Width.Point, page.Height.Point);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            doc.Save(outputPath);
            return boxes;
        }
        finally
        {
            foreach (var p in pages) p.Dispose();
        }
    }

    private static string FormatShortSectionTitle(string sectionTitle)
    {
        var idx = sectionTitle.IndexOf('（');
        if (idx > 0) return sectionTitle[..idx].Trim();
        idx = sectionTitle.IndexOf('(');
        if (idx > 0) return sectionTitle[..idx].Trim();
        return sectionTitle.Trim();
    }

    private static GradingQuestion ToGradingQuestion(ParsedExamQuestion q, NormalizedRect rect)
    {
        var fullStem = string.IsNullOrWhiteSpace(q.OptionsText)
            ? q.Stem
            : $"{q.Stem}\n{q.OptionsText}";
        return new GradingQuestion(
            q.Id,
            fullStem,
            rect,
            string.IsNullOrWhiteSpace(q.Answer) ? null : q.Answer.Trim(),
            q.Score > 0 ? q.Score : 3d,
            string.IsNullOrWhiteSpace(q.Explanation) ? null : q.Explanation.Trim());
    }

    private static int ParseNumericId(string id) => int.TryParse(id, out var n) ? n : 0;
}
