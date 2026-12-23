using System.Text.RegularExpressions;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.IO;

namespace PaperCraft.Core;

/// <summary>
/// 配套 A4 学生答题卡生成器：
/// 支持「按原卷题序（1→N 顺序不跳号）」与「按题型归类（选择 → 判断 → 填空 → 解答 → 作文）」两种样式，
/// 自动排版选择题 [A][B][C][D] 涂卡格（多选显式标注）、判断题紧凑 [√][×] 网格、带引导上下文的填空横线、
/// 按分值与题型动态计算的解答/作图框以及 20 格/行标准作文方格纸（支持跨页续格与续页大题标题），
/// 并精确记录每道题的归一化坐标 <see cref="NormalizedRect"/>，供无缝推送到「辑册 · 布置作业」直接按卡判分。
/// </summary>
public static partial class ExamAnswerCardGenerator
{
    public const int CardPixelWidth = 1190;   // A4 @ ~144 DPI
    public const int CardPixelHeight = 1684;

    private static readonly SKColor InkBlack = SKColor.Parse("#141413");
    private static readonly SKColor InkMuted = SKColor.Parse("#5E5A50");
    private static readonly SKColor BoxBorder = SKColor.Parse("#9A9488");
    private static readonly SKColor GridLine = SKColor.Parse("#C9C3B8");
    private static readonly SKColor AccentBorder = SKColor.Parse("#C6613F");

    private static readonly Regex SubQuestionPattern = new(@"(?:^|\n|\s)[（(]\s*[1-9]\s*[）)]", RegexOptions.Compiled);
    private static readonly string[] ChineseSectionNumbers = ["一", "二", "三", "四", "五", "六", "七", "八", "九", "十"];

    private sealed record CardLayoutPass(
        IReadOnlyList<SKPicture> Pictures,
        IReadOnlyList<GradingQuestion> Boxes,
        int LastPageBoxCount,
        float LastPageUsedHeight,
        bool LastPageHasEssay);

    public static (IReadOnlyList<SKBitmap> Pages, IReadOnlyList<GradingQuestion> QuestionBoxes) RenderAnswerCard(
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style = ExamAnswerCardStyle.ByPaperOrder,
        float dpi = 144f,
        bool preventOrphanLastPage = true,
        ZhixueAnswerCardConfig? zhixueConfig = null)
    {
        if (style == ExamAnswerCardStyle.Zhixuewang)
        {
            var zx = ZhixueAnswerCardRenderer.RenderWithMetadata(paper, header, zhixueConfig, dpi);
            return (zx.Pages, zx.QuestionBoxes);
        }

        var scale = Math.Clamp(dpi, 72f, 600f) / 144f;
        var (pictures, boxes) = BuildCardPictures(paper, header, style, preventOrphanLastPage);
        var pages = new List<SKBitmap>(pictures.Count);
        var outW = (int)Math.Round(CardPixelWidth * scale);
        var outH = (int)Math.Round(CardPixelHeight * scale);
        try
        {
            using var bodyFace = ExamPaperPdfRenderer.ResolveBodyTypeface();
            using var smallFont = new SKFont(bodyFace, 14f);
            using var mutedPaint = new SKPaint { Color = InkMuted, IsAntialias = true };
            var modeTag = style == ExamAnswerCardStyle.ByQuestionType ? "按题型" : "按题序";
            for (var p = 0; p < pictures.Count; p++)
            {
                var bmp = new SKBitmap(outW, outH);
                using var c = new SKCanvas(bmp);
                c.Clear(SKColors.White);
                c.Scale(scale, scale);
                c.DrawPicture(pictures[p]);
                c.DrawText($"知微成卷配套答题卡（{modeTag}） · 第 {p + 1} 页 / 共 {pictures.Count} 页",
                    CardPixelWidth / 2f, CardPixelHeight - 26f, SKTextAlign.Center, smallFont, mutedPaint);
                pages.Add(bmp);
            }
            return (pages, boxes);
        }
        finally
        {
            foreach (var pic in pictures) pic.Dispose();
        }
    }

    private static (IReadOnlyList<SKPicture> Pictures, IReadOnlyList<GradingQuestion> Boxes) BuildCardPictures(
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style,
        bool preventOrphanLastPage)
    {
        var first = RecordAnswerCardPictures(paper, header, style, subjectiveHeightScale: 1.0f);
        const float usableH = CardPixelHeight - 64f - 72f;

        // 末页孤框收拢：若非作文末页只有 1 个框且占页不足 24%，适度收紧主观框高度尝试收回上一页
        if (preventOrphanLastPage &&
            first.Pictures.Count >= 2 &&
            !first.LastPageHasEssay &&
            first.LastPageBoxCount == 1 &&
            first.LastPageUsedHeight < usableH * 0.24f)
        {
            var compact = RecordAnswerCardPictures(paper, header, style, subjectiveHeightScale: 0.85f);
            if (compact.Pictures.Count < first.Pictures.Count)
            {
                foreach (var pic in first.Pictures) pic.Dispose();
                return (compact.Pictures, compact.Boxes);
            }
            foreach (var pic in compact.Pictures) pic.Dispose();
        }

        return (first.Pictures, first.Boxes);
    }

    private static CardLayoutPass RecordAnswerCardPictures(
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style,
        float subjectiveHeightScale)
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
        using var tinyFont = new SKFont(bodyFace, 11.5f);

        using var inkPaint = new SKPaint { Color = InkBlack, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = InkMuted, IsAntialias = true };
        using var boxPaint = new SKPaint { Color = BoxBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
        using var gridPaint = new SKPaint { Color = GridLine, Style = SKPaintStyle.Stroke, StrokeWidth = 0.9f, IsAntialias = true };
        using var accentPaint = new SKPaint { Color = AccentBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, IsAntialias = true };
        using var headerFill = new SKPaint { Color = SKColor.Parse("#FAF9F5"), Style = SKPaintStyle.Fill, IsAntialias = true };

        var pictures = new List<SKPicture>();
        var collectedBoxes = new List<GradingQuestion>();

        SKPictureRecorder? recorder = null;
        SKCanvas? canvas = null;
        var pageNo = 0;
        var cursorY = marginTop;
        var boxesOnCurrentPage = 0;
        var currentPageHasEssay = false;
        string? activeSectionTitle = null;

        void NewPage(string? continuationHeading = null)
        {
            if (recorder is not null)
            {
                pictures.Add(recorder.EndRecording());
                recorder.Dispose();
            }
            pageNo++;
            boxesOnCurrentPage = 0;
            currentPageHasEssay = false;
            recorder = new SKPictureRecorder();
            canvas = recorder.BeginRecording(SKRect.Create(0, 0, w, h));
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
            else if (!string.IsNullOrWhiteSpace(continuationHeading))
            {
                canvas.DrawText(continuationHeading, marginX, cursorY + 19f, SKTextAlign.Left, subFont, inkPaint);
                cursorY += 30f;
            }
        }

        void DrawSectionHeading(string heading, float firstItemMinHeight)
        {
            var lines = ExamPaperPdfRenderer.WrapText(heading, subFont, contentW - 4f);
            var headingH = lines.Count * 24f + 6f;
            var needed = headingH + Math.Min(firstItemMinHeight, h - marginTop - marginBottom - 40f);
            if (cursorY > marginTop + 20f && cursorY + needed > h - marginBottom)
                NewPage();
            foreach (var line in lines)
            {
                canvas!.DrawText(line, marginX, cursorY + 19f, SKTextAlign.Left, subFont, inkPaint);
                cursorY += 24f;
            }
            cursorY += 6f;
            activeSectionTitle = FormatShortSectionTitle(heading);
        }

        void DrawCompactTwoColumnGrid(
            string? initialHeading,
            string fallbackContinuedTitle,
            IReadOnlyList<ParsedExamQuestion> items,
            Func<ParsedExamQuestion, string> formatCell)
        {
            if (items.Count == 0) return;

            const float cellH = 44f;
            var colW = (contentW - 24f) / 2f;
            var offset = 0;
            var isContinued = false;

            while (offset < items.Count)
            {
                var headingText = !isContinued
                    ? initialHeading
                    : (string.IsNullOrWhiteSpace(initialHeading)
                        ? fallbackContinuedTitle
                        : $"{FormatShortSectionTitle(initialHeading)}（续）");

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

                var remainingItems = items.Count - offset;
                var chunkCount = Math.Min(remainingItems, availRows * 2);
                var rows = (int)Math.Ceiling(chunkCount / 2d);

                var boxTop = cursorY;
                canvas!.DrawRect(marginX, boxTop, contentW, rows * cellH + 16f, boxPaint);
                cursorY += 10f;

                for (var i = 0; i < chunkCount; i++)
                {
                    var q = items[offset + i];
                    var col = i % 2;
                    var row = i / 2;
                    var cx = marginX + 16f + col * (colW + 24f);
                    var cy = cursorY + row * cellH;
                    canvas.DrawText(formatCell(q), cx, cy + 28f, SKTextAlign.Left, boxFont, inkPaint);

                    var norm = new NormalizedRect(
                        (cx - 6f) / CardPixelWidth,
                        cy / CardPixelHeight,
                        (colW - 12f) / CardPixelWidth,
                        cellH / CardPixelHeight).Clamp();
                    collectedBoxes.Add(ToGradingQuestion(q, norm, pageNo));
                }

                boxesOnCurrentPage += chunkCount;
                cursorY = boxTop + rows * cellH + 30f;
                offset += chunkCount;
                isContinued = true;
            }
        }

        void DrawChoiceGrid(string? initialHeading, IReadOnlyList<ParsedExamQuestion> choices)
        {
            DrawCompactTwoColumnGrid(
                initialHeading,
                "选择题（续）",
                choices,
                q => q.Kind == ParsedQuestionKind.MultipleChoice
                    ? $"{q.Id,2}.(多选) [A]  [B]  [C]  [D]"
                    : $"{q.Id,2}.   [ A ]   [ B ]   [ C ]   [ D ]");
        }

        void DrawJudgmentGrid(string? initialHeading, IReadOnlyList<ParsedExamQuestion> judgments)
        {
            DrawCompactTwoColumnGrid(
                initialHeading,
                "判断题（续）",
                judgments,
                q => $"{q.Id,2}.   [ √ ]     [ × ]");
        }

        void DrawCleanFillBlankLines(float boxLeft, float startLineY, float innerW, int blankCount, float rowStep)
        {
            if (blankCount <= 0) return;
            var cols = blankCount <= 2 ? blankCount : 3;
            const float gap = 28f;
            var lineW = (innerW - gap * (cols - 1)) / cols;
            var rem = blankCount;
            var r = 0;
            while (rem > 0)
            {
                var slots = Math.Min(cols, rem);
                var ly = startLineY + r * rowStep;
                for (var c = 0; c < slots; c++)
                {
                    var lx = boxLeft + c * (lineW + gap);
                    canvas!.DrawRect(lx, ly, lineW, 1.5f, inkPaint);
                }
                rem -= slots;
                r++;
            }
        }

        void DrawCleanFillBlankBox(
            string? initialHeading,
            string fallbackContinuedTitle,
            IReadOnlyList<ParsedExamQuestion> items)
        {
            if (items.Count == 0) return;

            var maxBlanks = items.Max(q => Math.Max(1, ExamQuestionFormatHelper.CountBlankSlots(q)));
            var multiCols = maxBlanks == 2 ? 2 : 3;

            var rows = new List<(List<ParsedExamQuestion>? Singles, ParsedExamQuestion? Multi, bool ShowId, int Slots)>();
            var i = 0;
            while (i < items.Count)
            {
                var q = items[i];
                var blanks = Math.Max(1, ExamQuestionFormatHelper.CountBlankSlots(q));
                if (blanks == 1)
                {
                    var packed = new List<ParsedExamQuestion>(3);
                    while (i < items.Count && packed.Count < 3 && Math.Max(1, ExamQuestionFormatHelper.CountBlankSlots(items[i])) == 1)
                    {
                        packed.Add(items[i]);
                        i++;
                    }
                    rows.Add((packed, null, true, packed.Count));
                }
                else
                {
                    var rem = blanks;
                    var firstRow = true;
                    while (rem > 0)
                    {
                        var take = Math.Min(multiCols, rem);
                        rows.Add((null, q, firstRow, take));
                        rem -= take;
                        firstRow = false;
                    }
                    i++;
                }
            }

            const float topPad = 48f;
            const float rowStep = 50f;
            const float bottomPad = 30f;
            const float padLeft = 18f;
            const float padRight = 24f;
            const float gap = 26f;
            var singleSlotW = (contentW - padLeft - padRight - gap * 2f) / 3f;
            const float multiLineLeftOffset = 58f;
            var multiLineW = (contentW - multiLineLeftOffset - padRight - gap * (multiCols - 1)) / multiCols;

            var recorded = new HashSet<string>(StringComparer.Ordinal);
            var offset = 0;
            var isContinued = false;
            while (offset < rows.Count)
            {
                var headingText = !isContinued
                    ? initialHeading
                    : (string.IsNullOrWhiteSpace(initialHeading)
                        ? fallbackContinuedTitle
                        : $"{FormatShortSectionTitle(initialHeading)}（续）");
                var headerH = string.IsNullOrWhiteSpace(headingText) ? 0f : 32f;
                var availH = h - marginBottom - cursorY - headerH - topPad - bottomPad + rowStep - 14f;
                var maxRowsHere = (int)Math.Floor(availH / rowStep);
                if (maxRowsHere < 1)
                {
                    NewPage();
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(headingText))
                {
                    canvas!.DrawText(headingText, marginX, cursorY + 20f, SKTextAlign.Left, subFont, inkPaint);
                    cursorY += headerH;
                }

                var rowsHere = Math.Min(rows.Count - offset, maxRowsHere);
                var boxTop = cursorY;
                var boxH = topPad + (rowsHere - 1) * rowStep + bottomPad;
                canvas!.DrawRect(marginX, boxTop, contentW, boxH, boxPaint);

                var multiBounds = new Dictionary<ParsedExamQuestion, (float Top, float Bottom)>();
                for (var r = 0; r < rowsHere; r++)
                {
                    var entry = rows[offset + r];
                    var lineY = boxTop + topPad + r * rowStep;
                    var textY = lineY - 3f;

                    if (entry.Singles is { Count: > 0 } singlesRow)
                    {
                        for (var c = 0; c < singlesRow.Count; c++)
                        {
                            var q = singlesRow[c];
                            var sx = marginX + padLeft + c * (singleSlotW + gap);
                            var label = $"{q.Id}.";
                            canvas.DrawText(label, sx, textY, SKTextAlign.Left, boxFont, inkPaint);
                            var lStart = sx + boxFont.MeasureText(label) + 10f;
                            var lEnd = sx + singleSlotW;
                            canvas.DrawRect(lStart, lineY, Math.Max(60f, lEnd - lStart), 1.5f, inkPaint);

                            if (recorded.Add(q.Id))
                            {
                                var norm = new NormalizedRect(
                                    (sx - 4f) / CardPixelWidth,
                                    (lineY - 34f) / CardPixelHeight,
                                    singleSlotW / CardPixelWidth,
                                    rowStep / CardPixelHeight).Clamp();
                                collectedBoxes.Add(ToGradingQuestion(q, norm, pageNo));
                                boxesOnCurrentPage++;
                            }
                        }
                    }
                    else if (entry.Multi is { } mq)
                    {
                        var lx = marginX + padLeft;
                        var firstStart = marginX + multiLineLeftOffset;
                        if (entry.ShowId)
                        {
                            var label = $"{mq.Id}.";
                            canvas.DrawText(label, lx, textY, SKTextAlign.Left, boxFont, inkPaint);
                            firstStart = Math.Max(firstStart, lx + boxFont.MeasureText(label) + 10f);
                        }

                        for (var c = 0; c < entry.Slots; c++)
                        {
                            var sLeft = c == 0 ? firstStart : marginX + multiLineLeftOffset + c * (multiLineW + gap);
                            var sRight = marginX + multiLineLeftOffset + c * (multiLineW + gap) + multiLineW;
                            canvas.DrawRect(sLeft, lineY, Math.Max(60f, sRight - sLeft), 1.5f, inkPaint);
                        }

                        var rTop = lineY - 36f;
                        var rBot = lineY + 14f;
                        if (multiBounds.TryGetValue(mq, out var prev))
                            multiBounds[mq] = (Math.Min(prev.Top, rTop), Math.Max(prev.Bottom, rBot));
                        else
                            multiBounds[mq] = (rTop, rBot);
                    }
                }

                foreach (var (mq, (top, bot)) in multiBounds)
                {
                    if (recorded.Add(mq.Id))
                    {
                        var norm = new NormalizedRect(
                            (marginX + 8f) / CardPixelWidth,
                            top / CardPixelHeight,
                            (contentW - 16f) / CardPixelWidth,
                            Math.Max(rowStep, bot - top) / CardPixelHeight).Clamp();
                        collectedBoxes.Add(ToGradingQuestion(mq, norm, pageNo));
                        boxesOnCurrentPage++;
                    }
                }

                cursorY = boxTop + boxH + 18f;
                offset += rowsHere;
                isContinued = true;
            }
        }

        int GetSubjectiveBlankCount(ParsedExamQuestion q)
        {
            var raw = ExamQuestionFormatHelper.CountBlankSlots(q);
            if (q.Kind == ParsedQuestionKind.FillBlank)
                return Math.Max(1, raw);
            if (raw > 0 &&
                (q.SectionTitle.Contains("实验", StringComparison.Ordinal) ||
                 q.SectionTitle.Contains("探究", StringComparison.Ordinal) ||
                 q.SectionTitle.Contains("综合", StringComparison.Ordinal) ||
                 q.SectionTitle.Contains("填空", StringComparison.Ordinal)))
            {
                return raw;
            }
            return 0;
        }

        void DrawEssayGridBox(ParsedExamQuestion q)
        {
            const int colsPerRow = 20;
            const float cellH = 42f;
            const float rowGap = 11f;
            const float rowStep = cellH + rowGap;
            const float headerH = 44f;
            const float bottomPad = 14f;
            const float padX = 12f;

            var targetChars = ExamQuestionFormatHelper.ExtractEssayTargetChars(q);
            var totalCells = ((targetChars + 100 + colsPerRow - 1) / colsPerRow) * colsPerRow;
            var totalRows = totalCells / colsPerRow;
            var gridW = contentW - padX * 2f;
            var cellW = gridW / colsPerRow;

            var minStartH = headerH + 6 * rowStep + bottomPad;
            if (cursorY > marginTop + 20f && cursorY + minStartH > h - marginBottom)
                NewPage();

            var rowsDrawn = 0;
            var recordedFirstBox = false;

            while (rowsDrawn < totalRows)
            {
                var availH = h - marginBottom - cursorY - headerH - bottomPad;
                var maxRowsHere = (int)Math.Floor(availH / rowStep);
                if (maxRowsHere < 4)
                {
                    NewPage();
                    continue;
                }

                var chunkRows = Math.Min(totalRows - rowsDrawn, maxRowsHere);
                var boxH = headerH + chunkRows * rowStep + bottomPad;
                var boxTop = cursorY;

                canvas!.DrawRect(marginX, boxTop, contentW, boxH, boxPaint);
                var titleText = rowsDrawn == 0
                    ? $"{q.Id}.  作文作答区（{q.Score:0.##}分 · 目标 {targetChars} 字，共 {totalCells} 格）："
                    : $"{q.Id}.  作文作答区（续）：";
                canvas.DrawText(titleText, marginX + 16f, boxTop + 30f, SKTextAlign.Left, boxFont, inkPaint);

                var gridLeft = marginX + padX;
                var y = boxTop + headerH;
                for (var r = 0; r < chunkRows; r++)
                {
                    canvas.DrawRect(gridLeft, y, gridW, cellH, gridPaint);
                    for (var c = 1; c < colsPerRow; c++)
                    {
                        var vx = gridLeft + c * cellW;
                        canvas.DrawLine(vx, y, vx, y + cellH, gridPaint);
                    }

                    var cumulativeChars = (rowsDrawn + r + 1) * colsPerRow;
                    if (cumulativeChars % 200 == 0)
                    {
                        canvas.DrawText($"▲ {cumulativeChars}字", gridLeft + gridW - 2f, y + cellH + 9.5f,
                            SKTextAlign.Right, tinyFont, mutedPaint);
                    }

                    y += rowStep;
                }

                if (!recordedFirstBox)
                {
                    var norm = new NormalizedRect(
                        marginX / CardPixelWidth,
                        boxTop / CardPixelHeight,
                        contentW / CardPixelWidth,
                        boxH / CardPixelHeight).Clamp();
                    collectedBoxes.Add(ToGradingQuestion(q, norm, pageNo));
                    recordedFirstBox = true;
                }

                boxesOnCurrentPage++;
                currentPageHasEssay = true;
                rowsDrawn += chunkRows;
                cursorY = boxTop + boxH + 16f;

                if (rowsDrawn < totalRows)
                    NewPage();
            }
        }

        (float BoxHeight,
         bool HasDrawingImages,
         List<(IReadOnlyList<ExamImageRow> Rows, string? Caption)>? PreparedBlocks,
         float ScaleAdjust,
         int RawBlankHits,
         int LineUnits) MeasureSubjectiveBox(ParsedExamQuestion q)
        {
            var isFill = q.Kind == ParsedQuestionKind.FillBlank;
            var rawBlankHits = GetSubjectiveBlankCount(q);
            var blankCols = rawBlankHits <= 2 ? Math.Max(1, rawBlankHits) : 3;
            var lineUnits = rawBlankHits > 0 ? (int)Math.Ceiling(rawBlankHits / (double)blankCols) : (isFill ? 1 : 0);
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
            var fillFooterH = lineUnits > 0
                ? 24f + lineUnits * 44f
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
                var baseMinH = isFill ? 52f + Math.Max(1, lineUnits) * 44f : 185f;
                qBoxH = Math.Min(maxBoxH, Math.Max(baseMinH, overheadH + renderedDiagramsH));
            }
            else if (isFill)
            {
                qBoxH = 44f + Math.Max(1, lineUnits) * 46f;
            }
            else
            {
                float baseH = q.Score switch
                {
                    <= 3d => 125f,
                    <= 6d => 170f,
                    <= 9d => 220f,
                    <= 12d => 275f,
                    _ => 330f,
                };
                if (q.SectionTitle.Contains("计算", StringComparison.Ordinal))
                    baseH += 25f;
                var subQCount = SubQuestionPattern.Matches(q.Stem).Count;
                if (subQCount >= 2)
                    baseH += Math.Min(3, subQCount - 1) * 26f;

                var minWithLines = lineUnits > 0 ? 58f + lineUnits * 46f + 22f : 108f;
                qBoxH = Math.Max(minWithLines, baseH * subjectiveHeightScale);
            }

            return (qBoxH, hasDrawingImages, preparedBlocks, scaleAdjust, rawBlankHits, lineUnits);
        }

        void DrawSubjectiveQuestionBox(ParsedExamQuestion q)
        {
            if (ExamQuestionFormatHelper.IsEssayQuestion(q))
            {
                DrawEssayGridBox(q);
                return;
            }

            var isFill = q.Kind == ParsedQuestionKind.FillBlank;
            var (qBoxH, hasDrawingImages, preparedBlocks, scaleAdjust, rawBlankHits, lineUnits) = MeasureSubjectiveBox(q);
            const float cardScale = 2.0f;
            const float headerH = 38f;
            const float diagramPadTop = 10f;

            if (cursorY + qBoxH > h - marginBottom)
            {
                var contHeading = string.IsNullOrWhiteSpace(activeSectionTitle)
                    ? null
                    : $"{activeSectionTitle}（续）";
                NewPage(contHeading);
            }

            canvas!.DrawRect(marginX, cursorY, contentW, qBoxH, boxPaint);
            if (hasDrawingImages && preparedBlocks is not null)
            {
                var headerText = rawBlankHits > 0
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
                                using var skImg = SKImage.FromBitmap(imgBitmap);
                                canvas.DrawImage(skImg, dest, new SKSamplingOptions(SKCubicResampler.Mitchell));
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

                if (rawBlankHits > 0)
                {
                    var fyStart = cursorY + qBoxH - 22f - (lineUnits - 1) * 44f;
                    DrawCleanFillBlankLines(marginX + 36f, fyStart, contentW - 72f, rawBlankHits, 44f);
                }
            }
            else if (isFill)
            {
                var count = Math.Max(1, rawBlankHits);
                canvas.DrawText($"{q.Id}.", marginX + 18f, cursorY + 46f, SKTextAlign.Left, boxFont, inkPaint);
                DrawCleanFillBlankLines(marginX + 58f, cursorY + 49f, contentW - 82f, count, 46f);
            }
            else
            {
                var label = ExamQuestionFormatHelper.IsDrawingSection(q.SectionTitle) ? "作图作答区" : "解答作答区";
                canvas.DrawText($"{q.Id}.  {label}（{q.Score:0.##}分）：",
                    marginX + 16f, cursorY + 32f, SKTextAlign.Left, boxFont, inkPaint);
                if (rawBlankHits > 0)
                {
                    var fyStart = cursorY + qBoxH - 24f - (lineUnits - 1) * 46f;
                    DrawCleanFillBlankLines(marginX + 36f, fyStart, contentW - 72f, rawBlankHits, 46f);
                }
            }

            var norm = new NormalizedRect(
                marginX / CardPixelWidth,
                cursorY / CardPixelHeight,
                contentW / CardPixelWidth,
                qBoxH / CardPixelHeight).Clamp();
            collectedBoxes.Add(ToGradingQuestion(q, norm, pageNo));

            boxesOnCurrentPage++;
            cursorY += qBoxH + 16f;
        }

        float FirstItemMinHeight(ParsedExamQuestion q)
        {
            if (ExamQuestionFormatHelper.IsEssayQuestion(q))
                return 44f + 6 * 53f + 14f;
            if (ExamQuestionFormatHelper.IsJudgmentQuestion(q))
                return 60f;
            return MeasureSubjectiveBox(q).BoxHeight;
        }

        NewPage();

        if (style == ExamAnswerCardStyle.ByQuestionType)
        {
            var choiceQuestions = paper.Questions
                .Where(q => q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
                .ToList();
            var judgmentQuestions = paper.Questions
                .Where(ExamQuestionFormatHelper.IsJudgmentQuestion)
                .ToList();
            var fillQuestions = paper.Questions
                .Where(ExamQuestionFormatHelper.IsTrueFillBlankQuestion)
                .ToList();
            var essayQuestions = paper.Questions
                .Where(ExamQuestionFormatHelper.IsEssayQuestion)
                .ToList();
            var shortQuestions = paper.Questions
                .Where(q => q.Kind is not (ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
                            && !ExamQuestionFormatHelper.IsJudgmentQuestion(q)
                            && !ExamQuestionFormatHelper.IsTrueFillBlankQuestion(q)
                            && !ExamQuestionFormatHelper.IsEssayQuestion(q))
                .ToList();

            var secIdx = 0;
            if (choiceQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                var hasMulti = choiceQuestions.Any(q => q.Kind == ParsedQuestionKind.MultipleChoice);
                var note = hasMulti
                    ? "用 2B 铅笔或黑色签字笔涂满对应选项框，标注(多选)的题目可涂多个"
                    : "用 2B 铅笔或黑色签字笔涂满对应选项框";
                DrawChoiceGrid($"{cn}、选择题（{note}）", choiceQuestions);
            }
            if (judgmentQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                DrawJudgmentGrid($"{cn}、判断题（正确涂 [ √ ]，错误涂 [ × ]）", judgmentQuestions);
            }
            if (fillQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                var fillHeading = $"{cn}、填空题";
                activeSectionTitle = fillHeading;
                var drewFillHead = false;
                var pureFillRun = new List<ParsedExamQuestion>();
                foreach (var q in fillQuestions)
                {
                    if (ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q))
                    {
                        if (pureFillRun.Count > 0)
                        {
                            DrawCleanFillBlankBox(drewFillHead ? null : fillHeading, $"{fillHeading}（续）", pureFillRun);
                            pureFillRun.Clear();
                            drewFillHead = true;
                        }
                        if (!drewFillHead)
                        {
                            DrawSectionHeading(fillHeading, FirstItemMinHeight(q));
                            drewFillHead = true;
                        }
                        DrawSubjectiveQuestionBox(q);
                    }
                    else
                    {
                        pureFillRun.Add(q);
                    }
                }
                if (pureFillRun.Count > 0)
                    DrawCleanFillBlankBox(drewFillHead ? null : fillHeading, $"{fillHeading}（续）", pureFillRun);
            }
            if (shortQuestions.Count > 0)
            {
                // 保留作图题 / 实验题 / 计算题 / 综合题等真实大题分类，不再全部合并成“解答题”
                var grouped = new List<(string Title, List<ParsedExamQuestion> Items)>();
                var map = new Dictionary<string, List<ParsedExamQuestion>>(StringComparer.Ordinal);
                foreach (var q in shortQuestions)
                {
                    var fallback = ExamQuestionFormatHelper.IsDrawingSection(q.SectionTitle) ? "作图题" : "解答题";
                    var title = ExamQuestionFormatHelper.NormalizeCardSectionHeading(q.SectionTitle, fallback);
                    if (!map.TryGetValue(title, out var list))
                    {
                        list = [];
                        map[title] = list;
                        grouped.Add((title, list));
                    }
                    list.Add(q);
                }

                foreach (var (title, items) in grouped)
                {
                    var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                    DrawSectionHeading($"{cn}、{title}", FirstItemMinHeight(items[0]));
                    foreach (var q in items)
                        DrawSubjectiveQuestionBox(q);
                }
            }
            if (essayQuestions.Count > 0)
            {
                var cn = ChineseSectionNumbers[Math.Min(secIdx++, ChineseSectionNumbers.Length - 1)];
                DrawSectionHeading($"{cn}、作文题（请在方格纸内规范书写）", FirstItemMinHeight(essayQuestions[0]));
                foreach (var q in essayQuestions)
                    DrawEssayGridBox(q);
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
                var isJudgment = ExamQuestionFormatHelper.IsJudgmentQuestion(q);
                var isPureFill = ExamQuestionFormatHelper.IsTrueFillBlankQuestion(q) &&
                                 !ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q);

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
                    activeSectionTitle = FormatShortSectionTitle(runSection);
                    DrawChoiceGrid(secHead, choiceRun);
                }
                else if (isJudgment)
                {
                    var runSection = q.SectionTitle;
                    var judgeRun = new List<ParsedExamQuestion>();
                    while (i < paper.Questions.Count)
                    {
                        var cur = paper.Questions[i];
                        if (!ExamQuestionFormatHelper.IsJudgmentQuestion(cur) || !string.Equals(cur.SectionTitle, runSection, StringComparison.Ordinal))
                            break;
                        judgeRun.Add(cur);
                        i++;
                    }
                    var secHead = string.Equals(runSection, printedSection, StringComparison.Ordinal)
                        ? null
                        : $"{FormatShortSectionTitle(runSection)}（正确涂 [ √ ]，错误涂 [ × ]）";
                    printedSection = runSection;
                    activeSectionTitle = FormatShortSectionTitle(runSection);
                    DrawJudgmentGrid(secHead, judgeRun);
                }
                else if (isPureFill)
                {
                    var runSection = q.SectionTitle;
                    var fillRun = new List<ParsedExamQuestion>();
                    while (i < paper.Questions.Count)
                    {
                        var cur = paper.Questions[i];
                        var curPureFill = ExamQuestionFormatHelper.IsTrueFillBlankQuestion(cur) &&
                                          !ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(cur);
                        if (!curPureFill || !string.Equals(cur.SectionTitle, runSection, StringComparison.Ordinal))
                            break;
                        fillRun.Add(cur);
                        i++;
                    }
                    var shortTitle = FormatShortSectionTitle(runSection);
                    var secHead = string.Equals(runSection, printedSection, StringComparison.Ordinal)
                        ? null
                        : shortTitle;
                    printedSection = runSection;
                    activeSectionTitle = shortTitle;
                    DrawCleanFillBlankBox(secHead, $"{shortTitle}（续）", fillRun);
                }
                else
                {
                    if (!string.Equals(q.SectionTitle, printedSection, StringComparison.Ordinal))
                    {
                        DrawSectionHeading(FormatShortSectionTitle(q.SectionTitle), FirstItemMinHeight(q));
                        printedSection = q.SectionTitle;
                    }
                    DrawSubjectiveQuestionBox(q);
                    i++;
                }
            }
        }

        if (recorder is not null)
        {
            pictures.Add(recorder.EndRecording());
            recorder.Dispose();
        }

        return new CardLayoutPass(
            pictures,
            collectedBoxes.OrderBy(q => ParseNumericId(q.Id)).ToArray(),
            boxesOnCurrentPage,
            Math.Max(0f, cursorY - marginTop),
            currentPageHasEssay);
    }

    /// <summary>
    /// 把配套答题卡排成 PDF 并写到 <paramref name="outputPath"/>。
    /// <para>
    /// 输出走本机输出事务：成品先写进目标同目录的暂存区，渲染完整结束才原子替换目标，
    /// 中途失败不会留下半截 PDF，也不会破坏目标位置原有的文件。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static IReadOnlyList<GradingQuestion> SaveAnswerCardPdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style = ExamAnswerCardStyle.ByPaperOrder,
        int pdfDpi = 600,
        bool preventOrphanLastPage = true,
        ZhixueAnswerCardConfig? zhixueConfig = null,
        OutputTransactionOptions? transactionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(header);

        return AtomicExport.Write(
            outputPath,
            AtomicExport.SourcesOf(paper),
            staged => WriteAnswerCardPdf(staged, paper, header, style, pdfDpi, preventOrphanLastPage, zhixueConfig),
            transactionOptions);
    }

    /// <summary>
    /// 把配套答题卡 PDF 直接写到 <paramref name="outputPath"/>；落盘策略（暂存 / 发布）由调用方负责，
    /// 「一键导出」的多文件事务也走这里，因此不再自己建目录。
    /// </summary>
    internal static IReadOnlyList<GradingQuestion> WriteAnswerCardPdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ExamAnswerCardStyle style,
        int pdfDpi,
        bool preventOrphanLastPage,
        ZhixueAnswerCardConfig? zhixueConfig = null)
    {
        if (style == ExamAnswerCardStyle.Zhixuewang)
            return ZhixueAnswerCardRenderer.WritePdf(outputPath, paper, header, zhixueConfig, pdfDpi);

        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(header);

        var clampedDpi = Math.Clamp(pdfDpi, 150, 1200);
        var (pictures, boxes) = BuildCardPictures(paper, header, style, preventOrphanLastPage);
        try
        {
            using var bodyFace = ExamPaperPdfRenderer.ResolveBodyTypeface();
            using var smallFont = new SKFont(bodyFace, 14f);
            using var mutedPaint = new SKPaint { Color = InkMuted, IsAntialias = true };
            const float a4W = 595.28f;
            const float a4H = 841.89f;
            const float ptScale = a4W / CardPixelWidth;
            var meta = new SKDocumentPdfMetadata
            {
                Title = $"{paper.MainTitle} - 答题卡",
                Creator = "知微 · 成卷 PaperCraft",
                RasterDpi = clampedDpi,
            };
            using var stream = File.Create(outputPath);
            using var pdfDoc = SKDocument.CreatePdf(stream, meta);
            var modeTag = style == ExamAnswerCardStyle.ByQuestionType ? "按题型" : "按题序";
            for (var p = 0; p < pictures.Count; p++)
            {
                var pdfCanvas = pdfDoc.BeginPage(a4W, a4H);
                pdfCanvas.Save();
                pdfCanvas.Scale(ptScale, ptScale);
                pdfCanvas.DrawPicture(pictures[p]);
                pdfCanvas.DrawText($"知微成卷配套答题卡（{modeTag}） · 第 {p + 1} 页 / 共 {pictures.Count} 页",
                    CardPixelWidth / 2f, CardPixelHeight - 26f, SKTextAlign.Center, smallFont, mutedPaint);
                pdfCanvas.Restore();
                pdfDoc.EndPage();
            }
            pdfDoc.Close();
            return boxes;
        }
        finally
        {
            foreach (var pic in pictures) pic.Dispose();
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

    private static GradingQuestion ToGradingQuestion(ParsedExamQuestion q, NormalizedRect rect, int pageNumber)
    {
        var fullStem = string.IsNullOrWhiteSpace(q.OptionsText)
            ? q.Stem
            : $"{q.Stem}\n{q.OptionsText}";
        var isEnglishEssay = ExamQuestionFormatHelper.IsEnglishEssayQuestion(q);
        var isEssay = isEnglishEssay || ExamQuestionFormatHelper.IsEssayQuestion(q);
        var score = q.Score > 0 ? q.Score : (isEssay ? (isEnglishEssay ? 15d : 50d) : 3d);
        EssayGradingConfig? essayConfig = isEssay
            ? new EssayGradingConfig(
                Subject: isEnglishEssay ? EssaySubject.English : EssaySubject.Chinese,
                TotalScore: score,
                Requirements: string.IsNullOrWhiteSpace(fullStem) ? null : fullStem.Trim())
            : null;
        return new GradingQuestion(
            q.Id,
            fullStem,
            rect,
            string.IsNullOrWhiteSpace(q.Answer) ? null : q.Answer.Trim(),
            score,
            string.IsNullOrWhiteSpace(q.Explanation) ? null : q.Explanation.Trim(),
            PageNumber: Math.Max(1, pageNumber),
            IsEssay: isEssay ? true : null,
            EssayConfig: essayConfig);
    }

    private static int ParseNumericId(string id) => int.TryParse(id, out var n) ? n : 0;
}
