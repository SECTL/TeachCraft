using System.Globalization;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;

namespace PaperCraft.Core;

/// <summary>
/// 专业试卷 PDF 与实时预览排版渲染器：
/// - 真实支持 A4 单/双栏、B4/8K 横版双栏、A3 横版三栏、16K 单栏；
/// - 绘制左侧装订密封线（学校/班级/姓名/考号填写条 + 「装订线内不要答题」）；
/// - 绘制卷头主副标题、考生注意事项与题号总分评分栏；
/// - 支持学生考卷、独立教师参考答案解析卷，以及正反分页页脚。
/// </summary>
public static class ExamPaperPdfRenderer
{
    private const float RenderScale = 2.0f; // 144 DPI 清晰字形 + 合理 PDF 体积
    private static readonly SKColor InkBlack = SKColor.Parse("#141413");
    private static readonly SKColor InkMuted = SKColor.Parse("#5E5A50");
    private static readonly SKColor RuleGray = SKColor.Parse("#9A9488");
    private static readonly SKColor TableTint = SKColor.Parse("#F5F3EE");
    private static readonly SKColor AnswerAccent = SKColor.Parse("#A34A36");

    public static IReadOnlyList<SKBitmap> RenderPages(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition = false)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);

        var (widthPt, heightPt, columnCount, _) = ExamTypesetSettings.DescribePage(settings.PaperSize);
        var pageW = (int)Math.Round(widthPt * RenderScale);
        var pageH = (int)Math.Round(heightPt * RenderScale);
        var s = RenderScale;

        var header = settings.EffectiveHeader;
        var bindingStripW = header.ShowBindingLine ? 52f * s : 0f;
        var marginTop = 34f * s;
        var marginBottom = 38f * s;
        var marginLeft = (header.ShowBindingLine ? 12f : 38f) * s + bindingStripW;
        var marginRight = 34f * s;
        var colGap = columnCount > 1 ? 22f * s : 0f;
        var contentW = pageW - marginLeft - marginRight;
        var colW = (contentW - colGap * (columnCount - 1)) / columnCount;

        var bodyFontSize = (float)Math.Clamp(settings.BodyFontSizePt, 8.5d, 15d) * s;
        var titleFontSize = (float)Math.Clamp(settings.TitleFontSizePt, 13d, 24d) * s;
        var lineSpacing = (float)Math.Clamp(settings.LineSpacing, 1.15d, 2.0d);

        using var bodyFace = ResolveBodyTypeface();
        using var boldFace = ResolveBoldTypeface(bodyFace);
        using var titleFont = new SKFont(boldFace, titleFontSize);
        using var subTitleFont = new SKFont(boldFace, bodyFontSize * 1.24f);
        using var sectionFont = new SKFont(boldFace, bodyFontSize * 1.08f);
        using var bodyFont = new SKFont(bodyFace, bodyFontSize);
        using var smallFont = new SKFont(bodyFace, bodyFontSize * 0.86f);
        using var bindingFont = new SKFont(bodyFace, 9.0f * s);

        using var inkPaint = new SKPaint { Color = InkBlack, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = InkMuted, IsAntialias = true };
        using var answerPaint = new SKPaint { Color = AnswerAccent, IsAntialias = true };
        using var rulePaint = new SKPaint { Color = RuleGray, Style = SKPaintStyle.Stroke, StrokeWidth = 0.85f * s, IsAntialias = true };
        using var thinRulePaint = new SKPaint { Color = SKColor.Parse("#D4CEC4"), Style = SKPaintStyle.Stroke, StrokeWidth = 0.65f * s, IsAntialias = true };
        using var dashPaint = new SKPaint
        {
            Color = InkMuted,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.0f * s,
            PathEffect = SKPathEffect.CreateDash([5f * s, 4f * s], 0),
            IsAntialias = true,
        };
        using var fillTint = new SKPaint { Color = TableTint, Style = SKPaintStyle.Fill, IsAntialias = true };

        var pages = new List<SKBitmap>();
        SKBitmap? currentPage = null;
        SKCanvas? canvas = null;
        var pageIndex = 0;
        var colIndex = 0;
        var cursorY = marginTop;
        var firstPageBodyTopY = marginTop;

        void FinishPage()
        {
            if (currentPage is null || canvas is null) return;
            if (header.ShowBindingLine)
            {
                DrawBindingStrip(
                    canvas,
                    pageH,
                    bindingStripW,
                    header.ShowCandidateFields ? header.BindingFieldsText : null,
                    bindingFont,
                    inkPaint,
                    mutedPaint,
                    dashPaint,
                    s);
            }
            else if (header.ShowCandidateFields && !teacherAnswerEdition && !string.IsNullOrWhiteSpace(header.BindingFieldsText))
            {
                // 未开启左侧装订密封线时，仍可在每张纸页眉顶部预留考生信息填写栏
                var topAlign = header.HeaderAlignment == ExamHeaderAlignment.Left ? SKTextAlign.Left : SKTextAlign.Center;
                var topX = header.HeaderAlignment == ExamHeaderAlignment.Left ? marginLeft : marginLeft + contentW / 2f;
                canvas.DrawText(header.BindingFieldsText, topX, 20f * s, topAlign, smallFont, inkPaint);
            }
            pages.Add(currentPage);
            canvas.Dispose();
            canvas = null;
            currentPage = null;
        }

        void StartNewPage()
        {
            FinishPage();
            pageIndex++;
            colIndex = 0;
            currentPage = new SKBitmap(pageW, pageH);
            canvas = new SKCanvas(currentPage);
            canvas.Clear(SKColors.White);

            cursorY = marginTop;
            if (pageIndex == 1)
            {
                cursorY = DrawFirstPageHeader(
                    canvas, marginLeft, contentW, colW, marginTop, paper, settings, header,
                    teacherAnswerEdition, titleFont, subTitleFont, bodyFont, smallFont,
                    inkPaint, mutedPaint, rulePaint, fillTint, s);
                firstPageBodyTopY = cursorY;
            }

            if (columnCount > 1)
            {
                var divTop = pageIndex == 1 ? Math.Max(marginTop, firstPageBodyTopY - 2f * s) : marginTop;
                if (divTop < pageH - marginBottom)
                {
                    for (var c = 1; c < columnCount; c++)
                    {
                        var divX = marginLeft + c * colW + (c - 0.5f) * colGap;
                        canvas.DrawLine(divX, divTop, divX, pageH - marginBottom, thinRulePaint);
                    }
                }
            }
        }

        float ColumnLeft(int c) => marginLeft + c * (colW + colGap);

        void EnsureSpace(float neededH)
        {
            if (currentPage is null) StartNewPage();
            if (cursorY + neededH <= pageH - marginBottom) return;

            if (colIndex + 1 < columnCount)
            {
                colIndex++;
                cursorY = pageIndex == 1 ? firstPageBodyTopY : marginTop;
                if (cursorY + neededH <= pageH - marginBottom) return;
            }
            StartNewPage();
        }

        StartNewPage();

        string? lastSection = null;
        var lineH = bodyFontSize * lineSpacing;

        foreach (var q in paper.Questions)
        {
            if (!string.Equals(q.SectionTitle, lastSection, StringComparison.Ordinal))
            {
                var secLines = WrapText(q.SectionTitle, sectionFont, colW - 4f * s);
                var secBlockH = secLines.Count * lineH * 1.15f;
                EnsureSpace(secBlockH + lineH * 2.4f);
                cursorY += 4f * s;
                foreach (var sl in secLines)
                {
                    EnsureSpace(lineH * 1.15f);
                    var sx = ColumnLeft(colIndex);
                    canvas!.DrawText(sl, sx, cursorY + sectionFont.Size, SKTextAlign.Left, sectionFont, inkPaint);
                    cursorY += lineH * 1.15f;
                }
                cursorY += 2f * s;
                lastSection = q.SectionTitle;
            }

            if (teacherAnswerEdition)
            {
                DrawTeacherQuestionBlock(q);
            }
            else
            {
                DrawStudentQuestionBlock(q);
            }
        }

        if (!teacherAnswerEdition && settings.AnswerMode == AnswerOutputMode.CombinedWithAnswersAtEnd && paper.Questions.Any(q => q.Answer is not null))
        {
            StartNewPage();
            canvas!.DrawText("参考答案与解析", marginLeft, cursorY + sectionFont.Size, SKTextAlign.Left, sectionFont, answerPaint);
            cursorY += lineH * 1.5f;
            foreach (var q in paper.Questions)
                DrawTeacherQuestionBlock(q);
        }

        FinishPage();

        // 回写清晰简洁页脚：「第 X 页  共 Y 页」
        var totalPages = pages.Count;
        for (var i = 0; i < totalPages; i++)
        {
            using var footerCanvas = new SKCanvas(pages[i]);
            var label = teacherAnswerEdition
                ? $"教师参考答案 · 第 {i + 1} 页  共 {totalPages} 页"
                : $"第 {i + 1} 页  共 {totalPages} 页";
            footerCanvas.DrawText(label, (marginLeft + pageW - marginRight) / 2f, pageH - 15f * s,
                SKTextAlign.Center, smallFont, mutedPaint);
        }

        return pages;

        void DrawStudentQuestionBlock(ParsedExamQuestion q)
        {
            var x = ColumnLeft(colIndex);
            var prefix = ExamQuestionFormatHelper.FormatQuestionHeadingPrefix(q);
            var blocks = ExamQuestionFormatHelper.GetOrderedContentBlocks(q);

            // 预判首块换行行数，避免题号单独孤立留在栏尾
            var firstText = blocks.OfType<ExamTextBlock>().FirstOrDefault()?.Text ?? q.Stem;
            var firstLines = WrapText($"{prefix}{firstText}", bodyFont, colW - 4f * s);
            var optItems = ExamQuestionFormatHelper.ParseOptions(q.OptionsText);
            var estLines = Math.Min(firstLines.Count, 3) + (optItems.Count > 0 ? 1 : 0);
            EnsureSpace(Math.Min(estLines * lineH + 4f * s, (pageH - marginTop - marginBottom) * 0.45f));

            var prefixConsumed = false;
            foreach (var block in blocks)
            {
                switch (block)
                {
                    case ExamTextBlock tb:
                    {
                        var textToWrap = prefixConsumed ? tb.Text : $"{prefix}{tb.Text}";
                        prefixConsumed = true;
                        var lines = WrapText(textToWrap, bodyFont, colW - 4f * s);
                        foreach (var line in lines)
                        {
                            EnsureSpace(lineH);
                            x = ColumnLeft(colIndex);
                            canvas!.DrawText(line, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                            cursorY += lineH;
                        }
                        break;
                    }
                    case ExamImageBlock ib:
                    {
                        DrawCenteredImageBlock(ib);
                        break;
                    }
                    case ExamTableBlock tbl:
                    {
                        DrawCenteredTableBlock(tbl);
                        break;
                    }
                }
            }

            if (!prefixConsumed)
            {
                EnsureSpace(lineH);
                x = ColumnLeft(colIndex);
                canvas!.DrawText(prefix, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                cursorY += lineH;
            }

            if (optItems.Count > 0)
                DrawAlignedOptions(optItems);

            cursorY += (float)ExamQuestionFormatHelper.EstimatePostQuestionGapPt(q, lineH / s) * s;
        }

        void DrawCenteredImageBlock(ExamImageBlock ib)
        {
            if (ib.Images.Count == 0) return;
            var imageRows = ExamImageLayoutHelper.ArrangeIntoRows(
                ib.Images,
                (colW - 12f * s) / s,
                settings.ImageSizePreset);
            var hasCaption = !string.IsNullOrWhiteSpace(ib.Caption);
            var capH = hasCaption ? smallFont.Size * 1.45f : 0f;

            for (var rIdx = 0; rIdx < imageRows.Count; rIdx++)
            {
                var row = imageRows[rIdx];
                var rowH = (float)row.RowHeightPt * s;
                var isLastRow = rIdx == imageRows.Count - 1;
                EnsureSpace(rowH + (isLastRow ? capH : 0f) + 6f * s);

                var x = ColumnLeft(colIndex);
                var gapPx = (float)row.GapPt * s;
                var totalRowW = row.Items.Sum(it => (float)it.WidthPt * s) + Math.Max(0, row.Items.Count - 1) * gapPx;
                var drawX = x + Math.Max(0f, (colW - totalRowW) / 2f);

                foreach (var item in row.Items)
                {
                    using var bmp = SKBitmap.Decode(item.Bytes);
                    if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) continue;
                    var drawW = (float)item.WidthPt * s;
                    var drawH = (float)item.HeightPt * s;
                    var yOffset = (rowH - drawH) / 2f;
                    var dest = new SKRect(drawX, cursorY + 2f * s + yOffset, drawX + drawW, cursorY + 2f * s + yOffset + drawH);
                    canvas!.DrawBitmap(bmp, dest);
                    drawX += drawW + gapPx;
                }
                cursorY += rowH + 4f * s;

                if (isLastRow && hasCaption)
                {
                    canvas!.DrawText(ib.Caption!.Trim(), x + colW / 2f, cursorY + smallFont.Size, SKTextAlign.Center, smallFont, inkPaint);
                    cursorY += smallFont.Size * 1.45f;
                }
            }
            cursorY += 2f * s;
        }

        void DrawCenteredTableBlock(ExamTableBlock tbl)
        {
            if (tbl.Rows.Count == 0) return;
            var colCount = tbl.Rows.Max(r => r.Count);
            if (colCount <= 0) return;

            var tableW = Math.Min(colW - 10f * s, Math.Max(colW * 0.72f, colCount * 46f * s));
            var cellW = tableW / colCount;
            var smallLineH = smallFont.Size * 1.32f;

            // 先计算各行行高
            var wrappedRows = new List<List<List<string>>>(tbl.Rows.Count);
            var rowHeights = new List<float>(tbl.Rows.Count);
            foreach (var row in tbl.Rows)
            {
                var rowCells = new List<List<string>>(colCount);
                var maxLines = 1;
                for (var c = 0; c < colCount; c++)
                {
                    var text = c < row.Count ? row[c] : string.Empty;
                    var lines = string.IsNullOrEmpty(text) ? [""] : WrapText(text, smallFont, cellW - 8f * s);
                    if (lines.Count > maxLines) maxLines = lines.Count;
                    rowCells.Add(lines);
                }
                wrappedRows.Add(rowCells);
                rowHeights.Add(maxLines * smallLineH + 7f * s);
            }

            var totalH = rowHeights.Sum() + 8f * s;
            if (totalH <= pageH - marginTop - marginBottom)
                EnsureSpace(totalH);

            var xLeft = ColumnLeft(colIndex) + (colW - tableW) / 2f;
            cursorY += 3f * s;
            for (var r = 0; r < wrappedRows.Count; r++)
            {
                var rh = rowHeights[r];
                EnsureSpace(rh + 2f * s);
                xLeft = ColumnLeft(colIndex) + (colW - tableW) / 2f;

                if (r == 0)
                    canvas!.DrawRect(xLeft, cursorY, tableW, rh, fillTint);
                canvas!.DrawRect(xLeft, cursorY, tableW, rh, rulePaint);

                for (var c = 0; c < colCount; c++)
                {
                    var cx = xLeft + c * cellW;
                    if (c > 0)
                        canvas.DrawLine(cx, cursorY, cx, cursorY + rh, rulePaint);

                    var lines = wrappedRows[r][c];
                    var blockTextH = lines.Count * smallLineH;
                    var textTop = cursorY + (rh - blockTextH) / 2f;
                    foreach (var ln in lines)
                    {
                        canvas.DrawText(ln, cx + cellW / 2f, textTop + smallFont.Size * 0.9f, SKTextAlign.Center, smallFont, inkPaint);
                        textTop += smallLineH;
                    }
                }
                cursorY += rh;
            }
            cursorY += 5f * s;
        }

        void DrawAlignedOptions(IReadOnlyList<ParsedOptionItem> options)
        {
            var indent = 12f * s;
            var availPt = (colW - indent - 2f * s) / s;
            var cols = ExamQuestionFormatHelper.ChooseOptionColumns(options, availPt, t => bodyFont.MeasureText(t) / s);

            if (cols >= 2)
            {
                var cellW = (colW - indent - 2f * s) / cols;
                for (var i = 0; i < options.Count; i += cols)
                {
                    EnsureSpace(lineH);
                    var x = ColumnLeft(colIndex) + indent;
                    var slice = Math.Min(cols, options.Count - i);
                    for (var c = 0; c < slice; c++)
                        canvas!.DrawText(options[i + c].FullText, x + c * cellW, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                    cursorY += lineH;
                }
                return;
            }

            // 单栏换行悬挂缩进
            var labelPrefixW = bodyFont.MeasureText("A．");
            foreach (var opt in options)
            {
                var labelPart = $"{opt.Label}．";
                var bodyLines = WrapText(opt.Body, bodyFont, colW - indent - labelPrefixW - 2f * s);
                if (bodyLines.Count == 0) bodyLines = [string.Empty];

                for (var li = 0; li < bodyLines.Count; li++)
                {
                    EnsureSpace(lineH);
                    var x = ColumnLeft(colIndex) + indent;
                    if (li == 0)
                        canvas!.DrawText(labelPart, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                    canvas!.DrawText(bodyLines[li], x + labelPrefixW, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                    cursorY += lineH;
                }
            }
        }

        void DrawTeacherQuestionBlock(ParsedExamQuestion q)
        {
            var ansText = $"【答案】{(string.IsNullOrWhiteSpace(q.Answer) ? "（暂无）" : q.Answer)}";
            var ansLines = WrapText($"{q.Id}．{ansText}", bodyFont, colW - 4f * s);
            var expLines = string.IsNullOrWhiteSpace(q.Explanation)
                ? new List<string>()
                : WrapText($"【解析】{q.Explanation}", smallFont, colW - 14f * s);

            EnsureSpace((ansLines.Count + expLines.Count + 0.5f) * lineH);
            foreach (var al in ansLines)
            {
                EnsureSpace(lineH);
                var x = ColumnLeft(colIndex);
                canvas!.DrawText(al, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, answerPaint);
                cursorY += lineH;
            }
            foreach (var el in expLines)
            {
                EnsureSpace(lineH * 0.92f);
                var x = ColumnLeft(colIndex);
                canvas!.DrawText(el, x + 10f * s, cursorY + bodyFontSize * 0.85f, SKTextAlign.Left, smallFont, mutedPaint);
                cursorY += lineH * 0.92f;
            }
            cursorY += lineH * 0.35f;
        }
    }

    public static void SavePdf(string outputPath, ParsedExamPaper paper, ExamTypesetSettings settings, bool teacherAnswerEdition = false)
    {
        var pages = RenderPages(paper, settings, teacherAnswerEdition);
        var (widthPt, heightPt, _, _) = ExamTypesetSettings.DescribePage(settings.PaperSize);
        try
        {
            using var doc = new PdfDocument();
            doc.Info.Title = teacherAnswerEdition ? $"{paper.MainTitle} · 参考答案" : paper.MainTitle;
            foreach (var bmp in pages)
            {
                var pdfPage = doc.AddPage();
                pdfPage.Width = XUnit.FromPoint(widthPt);
                pdfPage.Height = XUnit.FromPoint(heightPt);
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 95);
                using var ms = new MemoryStream(data.ToArray());
                using var xImg = XImage.FromStream(ms);
                using var gfx = XGraphics.FromPdfPage(pdfPage);
                gfx.DrawImage(xImg, 0, 0, widthPt, heightPt);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            doc.Save(outputPath);
        }
        finally
        {
            foreach (var p in pages) p.Dispose();
        }
    }

    private static float DrawFirstPageHeader(
        SKCanvas canvas,
        float marginLeft,
        float contentW,
        float colW,
        float marginTop,
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        ExamHeaderConfig header,
        bool teacherAnswerEdition,
        SKFont titleFont,
        SKFont subTitleFont,
        SKFont bodyFont,
        SKFont smallFont,
        SKPaint inkPaint,
        SKPaint mutedPaint,
        SKPaint rulePaint,
        SKPaint fillTint,
        float s)
    {
        var isLeft = header.HeaderAlignment == ExamHeaderAlignment.Left;
        var centerX = marginLeft + contentW / 2f;
        var anchorX = isLeft ? marginLeft : centerX;
        var textAlign = isLeft ? SKTextAlign.Left : SKTextAlign.Center;
        var y = marginTop;
        var drewAny = false;

        if (header.ShowMainTitle)
        {
            var title = settings.Header is null ? paper.MainTitle : header.MainTitle;
            if (teacherAnswerEdition && !string.IsNullOrWhiteSpace(title)) title += "（教师参考答案与解析）";
            if (!string.IsNullOrWhiteSpace(title))
            {
                var titleLines = WrapText(title, titleFont, contentW - (isLeft ? 8f : 24f) * s);
                foreach (var tl in titleLines)
                {
                    canvas.DrawText(tl, anchorX, y + titleFont.Size, textAlign, titleFont, inkPaint);
                    y += titleFont.Size * 1.38f;
                }
                drewAny = true;
            }
        }

        if (header.ShowSubtitle)
        {
            var subtitle = settings.Header is null ? paper.Subtitle : header.Subtitle;
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                var subLines = WrapText(subtitle, subTitleFont, contentW - (isLeft ? 8f : 24f) * s);
                foreach (var sl in subLines)
                {
                    canvas.DrawText(sl, anchorX, y + subTitleFont.Size, textAlign, subTitleFont, inkPaint);
                    y += subTitleFont.Size * 1.35f;
                }
                drewAny = true;
            }
        }

        if (header.ShowMetaLine && !string.IsNullOrWhiteSpace(header.MetaLine))
        {
            y += 2f * s;
            canvas.DrawText(header.MetaLine, anchorX, y + smallFont.Size, textAlign, smallFont, inkPaint);
            y += smallFont.Size * 1.55f;
            drewAny = true;
        }

        if (header.ShowScoreTable && !teacherAnswerEdition)
        {
            var sections = paper.Questions
                .Select(q => q.SectionTitle)
                .Distinct(StringComparer.Ordinal)
                .Take(6)
                .Select(sec => sec.Split('、')[0])
                .ToList();
            if (sections.Count == 0) sections.Add("一");
            sections.Add("总分");

            var tableW = Math.Min(contentW * 0.85f, (sections.Count + 1) * 56f * s);
            var tableLeft = isLeft ? marginLeft : centerX - tableW / 2f;
            var rowH = 15.5f * s;
            var colCellW = tableW / (sections.Count + 1);

            canvas.DrawRect(tableLeft, y, tableW, rowH, fillTint);
            canvas.DrawRect(tableLeft, y, tableW, rowH * 2f, rulePaint);
            canvas.DrawLine(tableLeft, y + rowH, tableLeft + tableW, y + rowH, rulePaint);

            DrawCenteredCellText(canvas, "题号", tableLeft, y, colCellW, rowH, smallFont, inkPaint);
            DrawCenteredCellText(canvas, "得分", tableLeft, y + rowH, colCellW, rowH, smallFont, inkPaint);
            for (var i = 0; i < sections.Count; i++)
            {
                var cx = tableLeft + (i + 1) * colCellW;
                canvas.DrawLine(cx, y, cx, y + rowH * 2f, rulePaint);
                DrawCenteredCellText(canvas, sections[i], cx, y, colCellW, rowH, smallFont, inkPaint);
            }
            y += rowH * 2f + 6f * s;
            drewAny = true;
        }

        if (header.ShowNoticeLine && !string.IsNullOrWhiteSpace(header.NoticeLine) && !teacherAnswerEdition)
        {
            var noticeLines = WrapText(header.NoticeLine, smallFont, contentW - 8f * s);
            var noticeAlign = noticeLines.Count > 1 ? SKTextAlign.Left : textAlign;
            var noticeX = noticeAlign == SKTextAlign.Left ? marginLeft : anchorX;
            foreach (var nl in noticeLines)
            {
                canvas.DrawText(nl, noticeX, y + smallFont.Size, noticeAlign, smallFont, mutedPaint);
                y += smallFont.Size * 1.45f;
            }
            drewAny = true;
        }

        if (!drewAny)
            return marginTop;

        canvas.DrawLine(marginLeft, y + 3f * s, marginLeft + contentW, y + 3f * s, rulePaint);
        return y + 10f * s;
    }

    private static void DrawCenteredCellText(
        SKCanvas canvas, string text, float x, float y, float w, float h, SKFont font, SKPaint paint)
    {
        var baseline = y + (h + font.Size * 0.72f) / 2f;
        canvas.DrawText(text, x + w / 2f, baseline, SKTextAlign.Center, font, paint);
    }

    private static void DrawBindingStrip(
        SKCanvas canvas,
        int pageH,
        float stripW,
        string? bindingFields,
        SKFont bindingFont,
        SKPaint inkPaint,
        SKPaint mutedPaint,
        SKPaint dashPaint,
        float s)
    {
        var dashX = stripW - 6f * s;
        canvas.DrawLine(dashX, 28f * s, dashX, pageH - 28f * s, dashPaint);

        var hasFields = !string.IsNullOrWhiteSpace(bindingFields);
        var sealX = hasFields ? dashX - 14f * s : Math.Max(14f * s, dashX / 2f + 2f * s);
        canvas.Save();
        canvas.Translate(sealX, pageH / 2f);
        canvas.RotateDegrees(-90);
        canvas.DrawText("··········  装   订   线   内   不   要   答   题  ··········", 0, 0, SKTextAlign.Center, bindingFont, mutedPaint);
        canvas.Restore();

        if (hasFields)
        {
            canvas.Save();
            canvas.Translate(18f * s, pageH / 2f);
            canvas.RotateDegrees(-90);
            canvas.DrawText(bindingFields!, 0, 0, SKTextAlign.Center, bindingFont, inkPaint);
            canvas.Restore();
        }
    }

    internal static List<string> WrapText(string text, SKFont font, float maxWidth)
    {
        var result = new List<string>();
        foreach (var rawParagraph in text.Split('\n'))
        {
            var paragraph = rawParagraph.TrimEnd();
            if (paragraph.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            var line = new System.Text.StringBuilder();
            for (var i = 0; i < paragraph.Length; i++)
            {
                var ch = paragraph[i];
                var candidate = line.ToString() + ch;
                if (line.Length > 0 && font.MeasureText(candidate) > maxWidth)
                {
                    // 避头尾规则：行首不允许出现逗号、句号、反括号、单位百分号等标点
                    if (ExamQuestionFormatHelper.EndsWithProhibitedLineStart(ch) && line.Length > 1)
                    {
                        var lastChar = line[^1];
                        line.Length -= 1;
                        result.Add(line.ToString());
                        line.Clear();
                        line.Append(lastChar).Append(ch);
                    }
                    else
                    {
                        result.Add(line.ToString());
                        line.Clear();
                        if (ch != ' ') line.Append(ch);
                    }
                }
                else
                {
                    line.Append(ch);
                }
            }
            if (line.Length > 0) result.Add(line.ToString());
        }
        return result;
    }

    internal static SKTypeface ResolveBodyTypeface()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["SimSun", "Microsoft YaHei", "DengXian"]
            : OperatingSystem.IsMacOS()
                ? ["Songti SC", "PingFang SC"]
                : ["Noto Serif CJK SC", "Noto Sans CJK SC", "DejaVu Sans"];
        foreach (var name in candidates)
        {
            var tf = SKTypeface.FromFamilyName(name);
            if (tf is not null) return tf;
        }
        return SKFontManager.Default.MatchCharacter('试') ?? SKTypeface.Default;
    }

    internal static SKTypeface ResolveBoldTypeface(SKTypeface fallback)
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["SimHei", "Microsoft YaHei"]
            : OperatingSystem.IsMacOS()
                ? ["PingFang SC", "Heiti SC"]
                : ["Noto Sans CJK SC", "DejaVu Sans"];
        foreach (var name in candidates)
        {
            var tf = SKTypeface.FromFamilyName(name, SKFontStyle.Bold);
            if (tf is not null) return tf;
        }
        return fallback;
    }
}
