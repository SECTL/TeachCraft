using System.Globalization;
using System.Text;
using SkiaSharp;
using TeachCraft.IO;

namespace PaperCraft.Core;

/// <summary>
/// 专业试卷 PDF 与实时预览排版渲染器：
/// - 真实支持 A4 单/双栏、B4/8K 横版双栏、A3 横版三栏、16K 单栏，并与 Word 共用 <see cref="ExamPageMargins"/>；
/// - 学生卷支持每页左侧装订密封线与卷头对齐控制；教师答案解析卷自动隐藏学生密封线并默认采用 A4 紧凑版式；
/// - 块级 Keep-With-Next（整题/大题标题/图文表防拆）与超长题跨栏/跨页自动标注「第 X 题（续）」；
/// - 原子词防断行（分值括号、物理单位、空括号不跨行拆断）、多图逐图独立居中图注、答题卡紧凑留白与末页孤行智能收拢。
/// </summary>
public static class ExamPaperPdfRenderer
{
    public const float DefaultBitmapDpi = 144f;
    public const float PreviewBitmapDpi = 288f;

    private static readonly SKColor InkBlack = SKColor.Parse("#141413");
    private static readonly SKColor InkMuted = SKColor.Parse("#5E5A50");
    private static readonly SKColor RuleGray = SKColor.Parse("#9A9488");
    private static readonly SKColor TableTint = SKColor.Parse("#F5F3EE");
    private static readonly SKColor AnswerAccent = SKColor.Parse("#A34A36");

    private sealed record LayoutMetrics(int TotalPages, float LastPageFillRatio);
    private sealed record LayoutAdjust(float GapScale, float LineSpacingDelta, bool BalanceSinglePageTeacherColumns);

    public static ExamPaperSize ResolveEffectivePaperSize(ExamTypesetSettings settings, bool teacherAnswerEdition) =>
        teacherAnswerEdition && settings.TeacherPaperMode == TeacherEditionPaperMode.CompactA4Single
            ? ExamPaperSize.A4Single
            : settings.PaperSize;

    public static IReadOnlyList<SKBitmap> RenderPages(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition = false,
        float dpi = DefaultBitmapDpi)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);

        var clampedDpi = Math.Clamp(dpi, 72f, 600f);
        var scale = clampedDpi / 72f;
        var effectiveSize = ResolveEffectivePaperSize(settings, teacherAnswerEdition);
        var (widthPt, heightPt, _, _) = ExamTypesetSettings.DescribePage(effectiveSize);
        var pageW = (int)Math.Round(widthPt * scale);
        var pageH = (int)Math.Round(heightPt * scale);

        var (adjust, totalPages) = ResolveBestLayout(paper, settings, teacherAnswerEdition, scale);

        var pages = new List<SKBitmap>();
        SKBitmap? activeBmp = null;
        SKCanvas? activeCanvas = null;

        RenderCore(
            paper,
            settings,
            teacherAnswerEdition,
            scale,
            adjust,
            countOnly: false,
            knownTotalPages: totalPages,
            beginPage: () =>
            {
                activeBmp = new SKBitmap(pageW, pageH);
                activeCanvas = new SKCanvas(activeBmp);
                activeCanvas.Clear(SKColors.White);
                return activeCanvas;
            },
            endPage: () =>
            {
                if (activeBmp is not null)
                    pages.Add(activeBmp);
                activeCanvas?.Dispose();
                activeCanvas = null;
                activeBmp = null;
            });

        return pages;
    }

    /// <summary>
    /// 把试卷排成 PDF 并写到 <paramref name="outputPath"/>。
    /// <para>
    /// 输出走本机输出事务：成品先写进目标同目录的暂存区，渲染完整结束才原子替换目标，
    /// 中途失败不会留下半截 PDF，也不会破坏目标位置原有的文件。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static void SavePdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition = false,
        OutputTransactionOptions? transactionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);

        AtomicExport.Write(
            outputPath,
            AtomicExport.SourcesOf(paper),
            staged =>
            {
                WritePdf(staged, paper, settings, teacherAnswerEdition);
                return 0;
            },
            transactionOptions);
    }

    /// <summary>
    /// 把试卷 PDF 直接写到 <paramref name="outputPath"/>；落盘策略（暂存 / 发布）由调用方负责，
    /// 「一键导出」的多文件事务也走这里，因此不再自己建目录。
    /// </summary>
    internal static void WritePdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition = false)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);

        var effectiveSize = ResolveEffectivePaperSize(settings, teacherAnswerEdition);
        var (widthPt, heightPt, _, _) = ExamTypesetSettings.DescribePage(effectiveSize);
        var pdfDpi = Math.Clamp(settings.PdfDpi, 150, 1200);

        var (adjust, totalPages) = ResolveBestLayout(paper, settings, teacherAnswerEdition, scale: 1.0f);

        var meta = new SKDocumentPdfMetadata
        {
            Title = teacherAnswerEdition ? $"{paper.MainTitle} · 参考答案" : paper.MainTitle,
            Creator = "知微 · 成卷 PaperCraft",
            RasterDpi = pdfDpi,
        };
        using var stream = File.Create(outputPath);
        using var pdfDoc = SKDocument.CreatePdf(stream, meta);
        RenderCore(
            paper,
            settings,
            teacherAnswerEdition,
            s: 1.0f,
            adjust,
            countOnly: false,
            knownTotalPages: totalPages,
            beginPage: () => pdfDoc.BeginPage((float)widthPt, (float)heightPt),
            endPage: () => pdfDoc.EndPage());
        pdfDoc.Close();
    }

    private static (LayoutAdjust Adjust, int TotalPages) ResolveBestLayout(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition,
        float scale)
    {
        var baseAdjust = new LayoutAdjust(1.0f, 0f, BalanceSinglePageTeacherColumns: false);
        using var dryBmp = new SKBitmap(1, 1);
        using var dryCanvas = new SKCanvas(dryBmp);

        var baseMetrics = RenderCore(
            paper,
            settings,
            teacherAnswerEdition,
            scale,
            baseAdjust,
            countOnly: true,
            knownTotalPages: null,
            beginPage: () => dryCanvas,
            endPage: () => { });

        // 教师卷多栏且单页只占左栏时，开启自动分栏均衡，避免右栏全空
        var effectiveSize = ResolveEffectivePaperSize(settings, teacherAnswerEdition);
        var (_, _, cols, _) = ExamTypesetSettings.DescribePage(effectiveSize);
        if (teacherAnswerEdition && cols > 1 && baseMetrics.TotalPages == 1 && baseMetrics.LastPageFillRatio < 0.48f)
        {
            return (new LayoutAdjust(1.0f, 0f, BalanceSinglePageTeacherColumns: true), baseMetrics.TotalPages);
        }

        // 学生卷末页孤行自动收拢：仅当末页有效填充率 < 18% 时轻度收紧间距与行距（绝不缩小字号）
        if (!teacherAnswerEdition &&
            settings.PreventOrphanLastPage &&
            baseMetrics.TotalPages >= 2 &&
            baseMetrics.LastPageFillRatio < 0.18f)
        {
            var compactAdjust = new LayoutAdjust(0.72f, -0.08f, BalanceSinglePageTeacherColumns: false);
            var compactMetrics = RenderCore(
                paper,
                settings,
                teacherAnswerEdition,
                scale,
                compactAdjust,
                countOnly: true,
                knownTotalPages: null,
                beginPage: () => dryCanvas,
                endPage: () => { });

            if (compactMetrics.TotalPages < baseMetrics.TotalPages)
                return (compactAdjust, compactMetrics.TotalPages);
        }

        return (baseAdjust, baseMetrics.TotalPages);
    }

    private static LayoutMetrics RenderCore(
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition,
        float s,
        LayoutAdjust adjust,
        bool countOnly,
        int? knownTotalPages,
        Func<SKCanvas> beginPage,
        Action endPage)
    {
        var effectiveSize = ResolveEffectivePaperSize(settings, teacherAnswerEdition);
        var (widthPt, heightPt, columnCount, _) = ExamTypesetSettings.DescribePage(effectiveSize);
        var pageW = (float)(widthPt * s);
        var pageH = (float)(heightPt * s);

        var header = settings.EffectiveHeader;
        var effectiveShowBinding = !teacherAnswerEdition && header.ShowBindingLine;
        var bindingStripW = effectiveShowBinding ? (float)ExamPageMargins.BindingStripPt * s : 0f;
        var marginTop = (float)ExamPageMargins.TopPt * s;
        var marginBottom = (float)ExamPageMargins.BottomPt * s;
        var marginLeft = (float)ExamPageMargins.LeftPt(effectiveShowBinding) * s;
        var marginRight = (float)ExamPageMargins.RightPt * s;
        var colGap = columnCount > 1 ? (float)ExamPageMargins.ColumnGapPt * s : 0f;
        var contentW = pageW - marginLeft - marginRight;
        var colW = (contentW - colGap * (columnCount - 1)) / columnCount;
        var fullColUsableH = pageH - marginTop - marginBottom;

        var bodyFontSize = (float)Math.Clamp(settings.BodyFontSizePt, 8.5d, 15d) * s;
        var titleFontSize = (float)Math.Clamp(settings.TitleFontSizePt, 13d, 24d) * s;
        var rawLineSpacing = (float)Math.Clamp(settings.LineSpacing, 1.15d, 2.0d);
        var lineSpacing = adjust.LineSpacingDelta < 0f
            ? Math.Max(1.25f, rawLineSpacing + adjust.LineSpacingDelta)
            : rawLineSpacing;
        var lineH = bodyFontSize * lineSpacing;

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

        SKCanvas? canvas = null;
        var pageIndex = 0;
        var colIndex = 0;
        var cursorY = marginTop;
        var firstPageBodyTopY = marginTop;
        string? activeContinuationQuestionId = null;

        float CurrentColumnTopY() => pageIndex == 1 ? firstPageBodyTopY : marginTop;

        void FinishPage()
        {
            if (canvas is null) return;
            if (!countOnly)
            {
                if (effectiveShowBinding)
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
                    var topAlign = header.HeaderAlignment == ExamHeaderAlignment.Left ? SKTextAlign.Left : SKTextAlign.Center;
                    var topX = header.HeaderAlignment == ExamHeaderAlignment.Left ? marginLeft : marginLeft + contentW / 2f;
                    canvas.DrawText(header.BindingFieldsText, topX, 20f * s, topAlign, smallFont, inkPaint);
                }

                if (knownTotalPages is int total)
                {
                    var label = teacherAnswerEdition
                        ? $"教师参考答案 · 第 {pageIndex} 页  共 {total} 页"
                        : $"第 {pageIndex} 页  共 {total} 页";
                    canvas.DrawText(label, (marginLeft + pageW - marginRight) / 2f, pageH - 15f * s,
                        SKTextAlign.Center, smallFont, mutedPaint);
                }
            }
            endPage();
            canvas = null;
        }

        void StartNewPage()
        {
            FinishPage();
            pageIndex++;
            colIndex = 0;
            canvas = beginPage();

            cursorY = marginTop;
            if (pageIndex == 1)
            {
                cursorY = DrawFirstPageHeader(
                    canvas, marginLeft, contentW, colW, marginTop, paper, settings, header,
                    teacherAnswerEdition, titleFont, subTitleFont, bodyFont, smallFont,
                    inkPaint, mutedPaint, rulePaint, fillTint, s);
                firstPageBodyTopY = cursorY;
            }

            if (columnCount > 1 && !countOnly)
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

        void DrawContinuationMarkerIfNeeded()
        {
            if (string.IsNullOrWhiteSpace(activeContinuationQuestionId)) return;
            var markerH = smallFont.Size * 1.45f;
            if (!countOnly)
            {
                var x = ColumnLeft(colIndex);
                canvas!.DrawText($"第 {activeContinuationQuestionId} 题（续）", x, cursorY + smallFont.Size,
                    SKTextAlign.Left, smallFont, mutedPaint);
            }
            cursorY += markerH;
        }

        void AdvanceColumnOrPage()
        {
            if (colIndex + 1 < columnCount)
            {
                colIndex++;
                cursorY = CurrentColumnTopY();
            }
            else
            {
                StartNewPage();
            }
            DrawContinuationMarkerIfNeeded();
        }

        void EnsureSpace(float neededH)
        {
            if (canvas is null) StartNewPage();
            if (cursorY + neededH <= pageH - marginBottom) return;

            var colTop = CurrentColumnTopY();
            // 已位于新栏顶部且所需高度大于整栏时不再死循环换栏
            if (cursorY <= colTop + 2f * s)
                return;

            AdvanceColumnOrPage();
            if (cursorY + neededH > pageH - marginBottom && cursorY > CurrentColumnTopY() + 2f * s)
                AdvanceColumnOrPage();
        }

        float MeasureImageBlockHeight(ExamImageBlock ib)
        {
            if (ib.Images.Count == 0) return 0f;
            var imageRows = ExamImageLayoutHelper.ArrangeIntoRows(
                ib.Images,
                (colW - 12f * s) / s,
                settings.ImageSizePreset);
            var total = 0f;
            foreach (var row in imageRows)
                total += (float)row.RowHeightPt * s + 4f * s;
            if (!string.IsNullOrWhiteSpace(ib.Caption))
                total += smallFont.Size * 1.45f;
            return total + 2f * s;
        }

        float MeasureTableBlockHeight(ExamTableBlock tbl)
        {
            if (tbl.Rows.Count == 0) return 0f;
            var colCount = tbl.Rows.Max(r => r.Count);
            if (colCount <= 0) return 0f;

            var tableW = Math.Min(colW - 10f * s, Math.Max(colW * 0.72f, colCount * 46f * s));
            var cellW = tableW / colCount;
            var smallLineH = smallFont.Size * 1.32f;
            var total = 8f * s;
            foreach (var row in tbl.Rows)
            {
                var maxLines = 1;
                for (var c = 0; c < colCount; c++)
                {
                    var text = c < row.Count ? row[c] : string.Empty;
                    if (!string.IsNullOrEmpty(text))
                    {
                        var lines = WrapText(text, smallFont, cellW - 8f * s);
                        if (lines.Count > maxLines) maxLines = lines.Count;
                    }
                }
                total += maxLines * smallLineH + 7f * s;
            }
            return total;
        }

        float MeasureOptionsHeight(IReadOnlyList<ParsedOptionItem> options)
        {
            if (options.Count == 0) return 0f;
            var indent = 12f * s;
            var availPt = (colW - indent - 2f * s) / s;
            var cols = ExamQuestionFormatHelper.ChooseOptionColumns(options, availPt, t => bodyFont.MeasureText(t) / s);
            if (cols >= 2)
                return (float)Math.Ceiling(options.Count / (double)cols) * lineH;

            var labelPrefixW = bodyFont.MeasureText("A．");
            var totalLines = 0;
            foreach (var opt in options)
            {
                var bodyLines = WrapText(opt.Body, bodyFont, colW - indent - labelPrefixW - 2f * s);
                totalLines += Math.Max(1, bodyLines.Count);
            }
            return totalLines * lineH;
        }

        float MeasureStudentQuestionHeight(ParsedExamQuestion q)
        {
            var prefix = ExamQuestionFormatHelper.FormatQuestionHeadingPrefix(q);
            var blocks = ExamQuestionFormatHelper.GetOrderedContentBlocks(q);
            var total = 0f;
            var prefixConsumed = false;

            foreach (var block in blocks)
            {
                switch (block)
                {
                    case ExamTextBlock tb:
                    {
                        var formatted = ExamQuestionFormatHelper.FormatStudentBlockText(q, tb.Text, settings.ChoiceParenthesisStyle);
                        var textToWrap = prefixConsumed ? formatted : $"{prefix}{formatted}";
                        prefixConsumed = true;
                        total += WrapText(textToWrap, bodyFont, colW - 4f * s).Count * lineH;
                        break;
                    }
                    case ExamImageBlock ib:
                        total += MeasureImageBlockHeight(ib);
                        break;
                    case ExamTableBlock tbl:
                        total += MeasureTableBlockHeight(tbl);
                        break;
                }
            }

            if (!prefixConsumed)
                total += lineH;

            total += MeasureOptionsHeight(ExamQuestionFormatHelper.ParseOptions(q.OptionsText));
            return total;
        }

        float MeasureTeacherQuestionHeight(ParsedExamQuestion q)
        {
            var ansText = $"【答案】{(string.IsNullOrWhiteSpace(q.Answer) ? "（暂无）" : q.Answer)}";
            var ansLines = WrapText($"{q.Id}．{ansText}", bodyFont, colW - 4f * s);
            var expLines = string.IsNullOrWhiteSpace(q.Explanation)
                ? new List<string>()
                : WrapText($"【解析】{q.Explanation}", smallFont, colW - 14f * s);
            return ansLines.Count * lineH + expLines.Count * lineH * 0.92f + lineH * 0.35f;
        }

        StartNewPage();

        // 多栏教师卷单页均衡阈值
        var teacherBalancedSplitAt = -1;
        if (teacherAnswerEdition && adjust.BalanceSinglePageTeacherColumns && columnCount > 1 && paper.Questions.Count >= 2)
        {
            teacherBalancedSplitAt = (int)Math.Ceiling(paper.Questions.Count / (double)columnCount);
        }

        string? lastSection = null;
        for (var qIdx = 0; qIdx < paper.Questions.Count; qIdx++)
        {
            var q = paper.Questions[qIdx];

            if (teacherBalancedSplitAt > 0 && qIdx > 0 && qIdx % teacherBalancedSplitAt == 0 && colIndex + 1 < columnCount)
            {
                colIndex++;
                cursorY = CurrentColumnTopY();
            }

            if (!string.Equals(q.SectionTitle, lastSection, StringComparison.Ordinal))
            {
                var secLines = WrapText(q.SectionTitle, sectionFont, colW - 4f * s);
                var secBlockH = secLines.Count * lineH * 1.15f + 6f * s;
                var firstQuestionH = teacherAnswerEdition
                    ? MeasureTeacherQuestionHeight(q)
                    : MeasureStudentQuestionHeight(q);
                var firstBindingH = Math.Min(firstQuestionH, fullColUsableH * 0.50f);

                // 大题标题必须与紧随其后的首题前部同栏同页，绝不孤立留在栏底
                EnsureSpace(secBlockH + firstBindingH);
                cursorY += 4f * s;
                foreach (var sl in secLines)
                {
                    EnsureSpace(lineH * 1.15f);
                    if (!countOnly)
                    {
                        var sx = ColumnLeft(colIndex);
                        canvas!.DrawText(sl, sx, cursorY + sectionFont.Size, SKTextAlign.Left, sectionFont, inkPaint);
                    }
                    cursorY += lineH * 1.15f;
                }
                cursorY += 2f * s;
                lastSection = q.SectionTitle;
            }

            if (teacherAnswerEdition)
                DrawTeacherQuestionBlock(q);
            else
                DrawStudentQuestionBlock(q);
        }

        if (!teacherAnswerEdition && settings.AnswerMode == AnswerOutputMode.CombinedWithAnswersAtEnd && paper.Questions.Any(q => q.Answer is not null))
        {
            StartNewPage();
            if (!countOnly)
                canvas!.DrawText("参考答案与解析", marginLeft, cursorY + sectionFont.Size, SKTextAlign.Left, sectionFont, answerPaint);
            cursorY += lineH * 1.5f;
            foreach (var q in paper.Questions)
                DrawTeacherQuestionBlock(q);
        }

        // 计算末页内容占比（供孤行防溢出判定）
        var lastPageColTop = CurrentColumnTopY();
        var lastPageColUsable = Math.Max(1f, pageH - marginBottom - lastPageColTop);
        var usedCols = colIndex + Math.Clamp((cursorY - lastPageColTop) / lastPageColUsable, 0f, 1f);
        var lastPageFillRatio = Math.Clamp(usedCols / columnCount, 0f, 1f);

        FinishPage();
        return new LayoutMetrics(pageIndex, lastPageFillRatio);

        void DrawStudentQuestionBlock(ParsedExamQuestion q)
        {
            var prefix = ExamQuestionFormatHelper.FormatQuestionHeadingPrefix(q);
            var blocks = ExamQuestionFormatHelper.GetOrderedContentBlocks(q);
            var optItems = ExamQuestionFormatHelper.ParseOptions(q.OptionsText);

            // 整题原子防拆：凡总高 <= 72% 单栏高度的题（含题图/表格/选项），整题一同换栏/换页
            var wholeH = MeasureStudentQuestionHeight(q);
            if (wholeH <= fullColUsableH * 0.72f)
            {
                EnsureSpace(wholeH);
            }
            else
            {
                // 超长综合题：至少保证首块前 3 行完整起始
                var rawFirstText = blocks.OfType<ExamTextBlock>().FirstOrDefault()?.Text ?? q.Stem;
                var firstText = ExamQuestionFormatHelper.FormatStudentBlockText(q, rawFirstText, settings.ChoiceParenthesisStyle);
                var firstLines = WrapText($"{prefix}{firstText}", bodyFont, colW - 4f * s);
                EnsureSpace(Math.Min(Math.Min(firstLines.Count, 3) * lineH + 4f * s, fullColUsableH * 0.40f));
            }

            // 进入本题后开启续题标识：若长题跨栏/跨页，新栏顶部自动印「第 X 题（续）」
            activeContinuationQuestionId = q.Id;
            try
            {
                var prefixConsumed = false;
                for (var bi = 0; bi < blocks.Count; bi++)
                {
                    var block = blocks[bi];
                    var nextVisualH = 0f;
                    if (bi + 1 < blocks.Count)
                    {
                        nextVisualH = blocks[bi + 1] switch
                        {
                            ExamImageBlock nextImg => MeasureImageBlockHeight(nextImg),
                            ExamTableBlock nextTbl => MeasureTableBlockHeight(nextTbl),
                            _ => 0f,
                        };
                    }

                    switch (block)
                    {
                        case ExamTextBlock tb:
                        {
                            var formatted = ExamQuestionFormatHelper.FormatStudentBlockText(q, tb.Text, settings.ChoiceParenthesisStyle);
                            var textToWrap = prefixConsumed ? formatted : $"{prefix}{formatted}";
                            prefixConsumed = true;
                            var lines = WrapText(textToWrap, bodyFont, colW - 4f * s);

                            // 若后面紧跟单图或单表，将本段末 2 行与紧随图/表绑定同栏
                            var bindTailStart = (nextVisualH > 0f && nextVisualH <= fullColUsableH * 0.55f)
                                ? Math.Max(0, lines.Count - 2)
                                : lines.Count;

                            for (var li = 0; li < lines.Count; li++)
                            {
                                if (li == bindTailStart)
                                {
                                    var tailLines = lines.Count - li;
                                    EnsureSpace(tailLines * lineH + nextVisualH);
                                }
                                else
                                {
                                    EnsureSpace(lineH);
                                }

                                if (!countOnly)
                                {
                                    var x = ColumnLeft(colIndex);
                                    canvas!.DrawText(lines[li], x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                                }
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
                    if (!countOnly)
                    {
                        var x = ColumnLeft(colIndex);
                        canvas!.DrawText(prefix, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                    }
                    cursorY += lineH;
                }

                if (optItems.Count > 0)
                    DrawAlignedOptions(optItems);
            }
            finally
            {
                activeContinuationQuestionId = null;
            }

            var postGapPt = ExamQuestionFormatHelper.EstimatePostQuestionGapPt(
                q, lineH / s, compactForAnswerCard: settings.CompactStudentGaps);
            cursorY += (float)postGapPt * s * adjust.GapScale;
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
                var itemCenters = new List<float>(row.Items.Count);

                foreach (var item in row.Items)
                {
                    var drawW = (float)item.WidthPt * s;
                    var drawH = (float)item.HeightPt * s;
                    itemCenters.Add(drawX + drawW / 2f);

                    if (!countOnly)
                    {
                        using var bmp = SKBitmap.Decode(item.Bytes);
                        if (bmp is not null && bmp.Width > 0 && bmp.Height > 0)
                        {
                            var yOffset = (rowH - drawH) / 2f;
                            var dest = new SKRect(drawX, cursorY + 2f * s + yOffset, drawX + drawW, cursorY + 2f * s + yOffset + drawH);
                            using var skImg = SKImage.FromBitmap(bmp);
                            canvas!.DrawImage(skImg, dest, new SKSamplingOptions(SKCubicResampler.Mitchell));
                        }
                    }

                    drawX += drawW + gapPx;
                }
                cursorY += rowH + 4f * s;

                if (isLastRow && hasCaption)
                {
                    if (!countOnly)
                    {
                        var perItemCaptions = imageRows.Count == 1
                            ? ExamQuestionFormatHelper.SplitFigureCaptions(ib.Caption, row.Items.Count)
                            : null;
                        if (perItemCaptions is not null && perItemCaptions.Count == itemCenters.Count)
                        {
                            for (var ci = 0; ci < perItemCaptions.Count; ci++)
                            {
                                canvas!.DrawText(perItemCaptions[ci], itemCenters[ci], cursorY + smallFont.Size,
                                    SKTextAlign.Center, smallFont, inkPaint);
                            }
                        }
                        else
                        {
                            canvas!.DrawText(ib.Caption!.Trim(), x + colW / 2f, cursorY + smallFont.Size,
                                SKTextAlign.Center, smallFont, inkPaint);
                        }
                    }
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
            if (totalH <= fullColUsableH)
                EnsureSpace(totalH);

            cursorY += 3f * s;
            for (var r = 0; r < wrappedRows.Count; r++)
            {
                var rh = rowHeights[r];
                EnsureSpace(rh + 2f * s);
                var xLeft = ColumnLeft(colIndex) + (colW - tableW) / 2f;

                if (!countOnly)
                {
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
                    if (!countOnly)
                    {
                        var x = ColumnLeft(colIndex) + indent;
                        var slice = Math.Min(cols, options.Count - i);
                        for (var c = 0; c < slice; c++)
                            canvas!.DrawText(options[i + c].FullText, x + c * cellW, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                    }
                    cursorY += lineH;
                }
                return;
            }

            var labelPrefixW = bodyFont.MeasureText("A．");
            foreach (var opt in options)
            {
                var labelPart = $"{opt.Label}．";
                var bodyLines = WrapText(opt.Body, bodyFont, colW - indent - labelPrefixW - 2f * s);
                if (bodyLines.Count == 0) bodyLines = [string.Empty];

                for (var li = 0; li < bodyLines.Count; li++)
                {
                    EnsureSpace(lineH);
                    if (!countOnly)
                    {
                        var x = ColumnLeft(colIndex) + indent;
                        if (li == 0)
                            canvas!.DrawText(labelPart, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                        canvas!.DrawText(bodyLines[li], x + labelPrefixW, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, inkPaint);
                    }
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
                if (!countOnly)
                {
                    var x = ColumnLeft(colIndex);
                    canvas!.DrawText(al, x, cursorY + bodyFontSize, SKTextAlign.Left, bodyFont, answerPaint);
                }
                cursorY += lineH;
            }
            foreach (var el in expLines)
            {
                EnsureSpace(lineH * 0.92f);
                if (!countOnly)
                {
                    var x = ColumnLeft(colIndex);
                    canvas!.DrawText(el, x + 10f * s, cursorY + bodyFontSize * 0.85f, SKTextAlign.Left, smallFont, mutedPaint);
                }
                cursorY += lineH * 0.92f;
            }
            cursorY += lineH * 0.35f;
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
        float pageH,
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

            var tokens = ExamQuestionFormatHelper.TokenizeForWrap(paragraph);
            var line = new StringBuilder();
            foreach (var token in tokens)
            {
                var candidate = line.ToString() + token;
                if (line.Length > 0 && font.MeasureText(candidate) > maxWidth)
                {
                    if (token.Length == 1 && ExamQuestionFormatHelper.EndsWithProhibitedLineStart(token[0]) && line.Length > 1)
                    {
                        var lastChar = line[^1];
                        line.Length -= 1;
                        result.Add(line.ToString());
                        line.Clear();
                        line.Append(lastChar).Append(token);
                    }
                    else if (line.Length > 1 && ExamQuestionFormatHelper.EndsWithProhibitedLineEnd(line[^1]))
                    {
                        var openChar = line[^1];
                        line.Length -= 1;
                        result.Add(line.ToString());
                        line.Clear();
                        line.Append(openChar);
                        if (token != " ") line.Append(token);
                    }
                    else
                    {
                        result.Add(line.ToString());
                        line.Clear();
                        if (token != " ")
                            AppendPossiblyOversizedToken(token, font, maxWidth, line, result);
                    }
                }
                else if (line.Length == 0 && font.MeasureText(token) > maxWidth)
                {
                    AppendPossiblyOversizedToken(token, font, maxWidth, line, result);
                }
                else
                {
                    line.Append(token);
                }
            }
            if (line.Length > 0) result.Add(line.ToString());
        }
        return result;
    }

    private static void AppendPossiblyOversizedToken(
        string token, SKFont font, float maxWidth, StringBuilder line, List<string> result)
    {
        if (token.Length <= 1 || font.MeasureText(token) <= maxWidth)
        {
            line.Append(token);
            return;
        }

        foreach (var ch in token)
        {
            var candidate = line.ToString() + ch;
            if (line.Length > 0 && font.MeasureText(candidate) > maxWidth)
            {
                result.Add(line.ToString());
                line.Clear();
            }
            line.Append(ch);
        }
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
