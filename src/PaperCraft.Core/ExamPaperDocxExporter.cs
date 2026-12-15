using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SkiaSharp;
using TeachCraft.IO;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace PaperCraft.Core;

/// <summary>
/// 精排 Word（.docx）导出器：
/// 使用 OpenXml 生成真正可由老师二次微调的多栏试卷（单栏 / A4双栏 / B4横版双栏 / A3三栏 / 16K），
/// 包含自定义卷头、总分评分表、装订密封线页眉标识、统一样式字体与嵌入式题目插图。
/// </summary>
public static class ExamPaperDocxExporter
{
    /// <summary>
    /// 把试卷排成 Word 并写到 <paramref name="outputPath"/>。
    /// <para>
    /// 输出走本机输出事务：成品先写进目标同目录的暂存区，整本工作簿写完才原子替换目标，
    /// 中途失败不会留下半截 docx，也不会破坏目标位置原有的文件。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static void SaveDocx(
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
                WriteDocx(staged, paper, settings, teacherAnswerEdition);
                return 0;
            },
            transactionOptions);
    }

    /// <summary>
    /// 把试卷 docx 直接写到 <paramref name="outputPath"/>；落盘策略（暂存 / 发布）由调用方负责，
    /// 「一键导出」的多文件事务也走这里，因此不再自己建目录。
    /// </summary>
    internal static void WriteDocx(
        string outputPath,
        ParsedExamPaper paper,
        ExamTypesetSettings settings,
        bool teacherAnswerEdition = false)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(settings);

        var effectiveSize = ExamPaperPdfRenderer.ResolveEffectivePaperSize(settings, teacherAnswerEdition);
        var (widthPt, heightPt, columnCount, _) = ExamTypesetSettings.DescribePage(effectiveSize);
        var widthTwips = (UInt32Value)(uint)Math.Round(widthPt * 20d);
        var heightTwips = (UInt32Value)(uint)Math.Round(heightPt * 20d);
        var isLandscape = widthPt > heightPt;
        var header = settings.EffectiveHeader;
        var effectiveShowBinding = !teacherAnswerEdition && header.ShowBindingLine;
        var effectiveShowCandidate = !teacherAnswerEdition && header.ShowCandidateFields && !string.IsNullOrWhiteSpace(header.BindingFieldsText);

        using var doc = WordprocessingDocument.Create(outputPath, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var body = main.Document.Body!;

        var headerAlign = header.HeaderAlignment == ExamHeaderAlignment.Left
            ? JustificationValues.Left
            : JustificationValues.Center;

        // 预先准备全卷每页共用的页脚；仅学生卷挂载装订密封线/考生信息页眉，教师卷不印学生栏
        var footerPart = main.AddNewPart<FooterPart>();
        footerPart.Footer = new Footer(CreatePageNumberFooterParagraph());
        var ftrRelId = main.GetIdOfPart(footerPart);

        string? hdrRelId = null;
        if (effectiveShowBinding || effectiveShowCandidate)
        {
            var headerPart = main.AddNewPart<HeaderPart>();
            var hdrText = BuildPerPageHeaderText(header);
            headerPart.Header = new Header(
                CreateSealingHeaderParagraph(hdrText, effectiveShowBinding, headerAlign));
            hdrRelId = main.GetIdOfPart(headerPart);
        }

        // 卷头段落（根据显隐与左/中对齐设置输出）
        if (header.ShowMainTitle)
        {
            var title = settings.Header is null ? paper.MainTitle : header.MainTitle;
            if (teacherAnswerEdition && !string.IsNullOrWhiteSpace(title)) title += "（教师参考答案与解析）";
            if (!string.IsNullOrWhiteSpace(title))
                body.Append(CreateParagraph(title, (int)Math.Round(settings.TitleFontSizePt * 2), bold: true, 0, 80, 1.25d, headerAlign));
        }

        if (header.ShowSubtitle)
        {
            var subtitle = settings.Header is null ? paper.Subtitle : header.Subtitle;
            if (!string.IsNullOrWhiteSpace(subtitle))
                body.Append(CreateParagraph(subtitle, (int)Math.Round(settings.BodyFontSizePt * 2.4), bold: true, 0, 60, 1.25d, headerAlign));
        }

        if (header.ShowMetaLine && !string.IsNullOrWhiteSpace(header.MetaLine))
            body.Append(CreateParagraph(header.MetaLine, (int)Math.Round(settings.BodyFontSizePt * 1.8), bold: false, 0, 80, 1.25d, headerAlign));

        if (header.ShowScoreTable && !teacherAnswerEdition)
            body.Append(CreateScoreTable(paper, header.HeaderAlignment));

        if (header.ShowNoticeLine && !string.IsNullOrWhiteSpace(header.NoticeLine) && !teacherAnswerEdition)
            body.Append(CreateParagraph(header.NoticeLine, (int)Math.Round(settings.BodyFontSizePt * 1.7), bold: false, 0, 80, settings.LineSpacing, headerAlign));

        // 连续分节符：卷头保持通栏，下面正文进入真实分栏（同时绑定共享页眉页脚，使第 1 页至末页全部显示密封线/考生信息）
        var headerSecProps = new SectionProperties(
            new SectionType { Val = SectionMarkValues.Continuous },
            new PageSize
            {
                Width = widthTwips,
                Height = heightTwips,
                Orient = isLandscape ? PageOrientationValues.Landscape : PageOrientationValues.Portrait,
            },
            CreatePageMargins(effectiveShowBinding),
            new Columns { ColumnCount = 1 });
        if (hdrRelId is not null)
            headerSecProps.PrependChild(new HeaderReference { Type = HeaderFooterValues.Default, Id = hdrRelId });
        headerSecProps.PrependChild(new FooterReference { Type = HeaderFooterValues.Default, Id = ftrRelId });
        body.Append(new Paragraph(new ParagraphProperties(headerSecProps)));

        var fontHalfPt = (int)Math.Round(settings.BodyFontSizePt * 2);
        var leftPt = ExamPageMargins.LeftPt(effectiveShowBinding);
        var rightPt = ExamPageMargins.RightPt;
        var gapPt = columnCount > 1 ? ExamPageMargins.ColumnGapPt : 0d;
        var colWidthPt = (widthPt - leftPt - rightPt - gapPt * (columnCount - 1)) / columnCount;
        string? lastSection = null;
        var imageCounter = 1u;

        foreach (var q in paper.Questions)
        {
            if (!string.Equals(q.SectionTitle, lastSection, StringComparison.Ordinal))
            {
                body.Append(CreateParagraph(q.SectionTitle, (int)Math.Round(fontHalfPt * 1.08), bold: true,
                    beforeTwips: 90, afterTwips: 60, settings.LineSpacing, JustificationValues.Left,
                    keepNext: true, keepLines: true));
                lastSection = q.SectionTitle;
            }

            if (teacherAnswerEdition)
            {
                AppendAnswerParagraphs(body, q, fontHalfPt, settings.LineSpacing);
            }
            else
            {
                AppendStudentQuestionBlocks(main, body, q, fontHalfPt, settings, colWidthPt, ref imageCounter);
            }
        }

        if (!teacherAnswerEdition && settings.AnswerMode == AnswerOutputMode.CombinedWithAnswersAtEnd && paper.Questions.Any(q => q.Answer is not null))
        {
            body.Append(new Paragraph(new Run(new Break { Type = BreakValues.Page })));
            body.Append(CreateCenteredParagraph("参考答案与解析", (int)Math.Round(settings.TitleFontSizePt * 1.65), bold: true, afterTwips: 120));
            foreach (var q in paper.Questions)
                AppendAnswerParagraphs(body, q, fontHalfPt, settings.LineSpacing);
        }

        var colSpaceTwips = ((int)Math.Round(ExamPageMargins.ColumnGapPt * 20d)).ToString(CultureInfo.InvariantCulture);
        var bodySec = new SectionProperties(
            new FooterReference { Type = HeaderFooterValues.Default, Id = ftrRelId },
            new PageSize
            {
                Width = widthTwips,
                Height = heightTwips,
                Orient = isLandscape ? PageOrientationValues.Landscape : PageOrientationValues.Portrait,
            },
            CreatePageMargins(effectiveShowBinding),
            new Columns { ColumnCount = (Int16Value)(short)columnCount, Space = colSpaceTwips, Separator = columnCount > 1 });
        if (hdrRelId is not null)
            bodySec.PrependChild(new HeaderReference { Type = HeaderFooterValues.Default, Id = hdrRelId });
        body.Append(bodySec);

        main.Document.Save();
    }

    private static PageMargin CreatePageMargins(bool showBindingLine) => new()
    {
        Top = (int)Math.Round(ExamPageMargins.TopPt * 20d),
        Bottom = (int)Math.Round(ExamPageMargins.BottomPt * 20d),
        Left = (UInt32Value)(uint)Math.Round(ExamPageMargins.LeftPt(showBindingLine) * 20d),
        Right = (UInt32Value)(uint)Math.Round(ExamPageMargins.RightPt * 20d),
        Header = 420,
        Footer = 420,
    };

    private static void AppendStudentQuestionBlocks(
        MainDocumentPart main,
        Body body,
        ParsedExamQuestion q,
        int fontHalfPt,
        ExamTypesetSettings settings,
        double colWidthPt,
        ref uint imageCounter)
    {
        var prefix = ExamQuestionFormatHelper.FormatQuestionHeadingPrefix(q);
        var blocks = ExamQuestionFormatHelper.GetOrderedContentBlocks(q);
        var optItems = ExamQuestionFormatHelper.ParseOptions(q.OptionsText);
        var prefixConsumed = false;

        for (var bi = 0; bi < blocks.Count; bi++)
        {
            var block = blocks[bi];
            var nextIsVisual = (bi + 1 < blocks.Count && blocks[bi + 1] is ExamImageBlock or ExamTableBlock)
                || (bi == blocks.Count - 1 && optItems.Count > 0);

            switch (block)
            {
                case ExamTextBlock tb:
                {
                    var lines = tb.Text.Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        var rawLineText = lines[i].TrimEnd();
                        var lineText = ExamQuestionFormatHelper.FormatStudentBlockText(
                            q, rawLineText, settings.ChoiceParenthesisStyle);
                        if (string.IsNullOrEmpty(lineText) && prefixConsumed) continue;
                        var combined = !prefixConsumed ? $"{prefix}{lineText}" : lineText;
                        prefixConsumed = true;
                        var isLastLine = i == lines.Length - 1;
                        body.Append(CreateBodyParagraph(combined, fontHalfPt, bold: false, afterTwips: 45, settings.LineSpacing,
                            keepNext: isLastLine && nextIsVisual, keepLines: true));
                    }
                    break;
                }
                case ExamImageBlock ib:
                {
                    var imageRows = ExamImageLayoutHelper.ArrangeIntoRows(ib.Images, colWidthPt - 6d, settings.ImageSizePreset);
                    var perItemCaptions = imageRows.Count == 1
                        ? ExamQuestionFormatHelper.SplitFigureCaptions(ib.Caption, imageRows[0].Items.Count)
                        : null;
                    if (perItemCaptions is not null && imageRows.Count == 1)
                    {
                        var captionedTable = TryCreateCaptionedImageRowTable(
                            main, imageRows[0], perItemCaptions, (int)Math.Round(fontHalfPt * 0.88), colWidthPt, ref imageCounter);
                        if (captionedTable is not null)
                        {
                            body.Append(captionedTable);
                            break;
                        }
                    }

                    foreach (var row in imageRows)
                    {
                        var p = TryCreateImageRowParagraph(main, row, ref imageCounter, keepNext: !string.IsNullOrWhiteSpace(ib.Caption));
                        if (p is not null) body.Append(p);
                    }
                    if (!string.IsNullOrWhiteSpace(ib.Caption))
                        body.Append(CreateCenteredParagraph(ib.Caption.Trim(), (int)Math.Round(fontHalfPt * 0.88), bold: false, afterTwips: 50));
                    break;
                }
                case ExamTableBlock tbl:
                {
                    body.Append(CreateContentTable(tbl.Rows, colWidthPt));
                    break;
                }
            }
        }

        if (!prefixConsumed)
            body.Append(CreateBodyParagraph(prefix, fontHalfPt, bold: false, afterTwips: 45, settings.LineSpacing, keepNext: optItems.Count > 0, keepLines: true));

        if (optItems.Count > 0)
            AppendAlignedOptionParagraphs(body, optItems, fontHalfPt, settings, colWidthPt);

        var postGapPt = ExamQuestionFormatHelper.EstimatePostQuestionGapPt(
            q, settings.BodyFontSizePt * settings.LineSpacing, compactForAnswerCard: settings.CompactStudentGaps);
        var postTwips = (int)Math.Clamp(Math.Round(postGapPt * 20d), 60d, 1500d);
        if (postTwips >= 300)
            body.Append(CreateBodyParagraph(string.Empty, fontHalfPt, bold: false, afterTwips: postTwips, settings.LineSpacing));
    }

    private static void AppendAlignedOptionParagraphs(
        Body body,
        IReadOnlyList<ParsedOptionItem> options,
        int fontHalfPt,
        ExamTypesetSettings settings,
        double colWidthPt)
    {
        var indentTwips = 240;
        var availPt = colWidthPt - indentTwips / 20d - 4d;
        var cols = ExamQuestionFormatHelper.ChooseOptionColumns(
            options,
            availPt,
            t => ExamQuestionFormatHelper.EstimateTextWidthPt(t, settings.BodyFontSizePt));

        var lineTwips = ((int)Math.Round(settings.LineSpacing * 240d)).ToString(CultureInfo.InvariantCulture);

        if (cols >= 2)
        {
            var stepTwips = (int)Math.Round(availPt * 20d / cols);
            for (var i = 0; i < options.Count; i += cols)
            {
                var slice = Math.Min(cols, options.Count - i);
                var tabs = new Tabs();
                for (var c = 1; c < cols; c++)
                    tabs.Append(new TabStop { Val = TabStopValues.Left, Position = indentTwips + c * stepTwips });

                var pPr = new ParagraphProperties(
                    tabs,
                    new Indentation { Left = indentTwips.ToString(CultureInfo.InvariantCulture) },
                    new SpacingBetweenLines { After = "45", Line = lineTwips, LineRule = LineSpacingRuleValues.Auto });

                var p = new Paragraph(pPr);
                for (var c = 0; c < slice; c++)
                {
                    if (c > 0) p.Append(new Run(new TabChar()));
                    p.Append(CreateStyledRun(options[i + c].FullText, fontHalfPt, bold: false));
                }
                body.Append(p);
            }
            return;
        }

        foreach (var opt in options)
        {
            var pPr = new ParagraphProperties(
                new Indentation { Left = "580", Hanging = "340" },
                new SpacingBetweenLines { After = "45", Line = lineTwips, LineRule = LineSpacingRuleValues.Auto });
            body.Append(new Paragraph(pPr, CreateStyledRun(opt.FullText, fontHalfPt, bold: false)));
        }
    }

    private static void AppendAnswerParagraphs(Body body, ParsedExamQuestion q, int fontHalfPt, double lineSpacing)
    {
        var ans = string.IsNullOrWhiteSpace(q.Answer) ? "（暂无）" : q.Answer;
        body.Append(CreateBodyParagraph($"{q.Id}. 【答案】{ans}", fontHalfPt, bold: true, afterTwips: 40, lineSpacing));
        if (!string.IsNullOrWhiteSpace(q.Explanation))
            body.Append(CreateBodyParagraph($"【解析】{q.Explanation}", (int)Math.Round(fontHalfPt * 0.92), bold: false, afterTwips: 80, lineSpacing));
    }

    private static Paragraph CreateCenteredParagraph(string text, int fontSizeHalfPt, bool bold, int afterTwips) =>
        CreateParagraph(text, fontSizeHalfPt, bold, 0, afterTwips, 1.25d, JustificationValues.Center);

    private static Paragraph CreateBodyParagraph(
        string text, int fontSizeHalfPt, bool bold, int afterTwips, double lineSpacing,
        bool keepNext = false, bool keepLines = false) =>
        CreateParagraph(text, fontSizeHalfPt, bold, 0, afterTwips, lineSpacing, JustificationValues.Left, keepNext, keepLines);

    private static Paragraph CreateParagraph(
        string text, int fontSizeHalfPt, bool bold, int beforeTwips, int afterTwips, double lineSpacing, JustificationValues align,
        bool keepNext = false, bool keepLines = false)
    {
        var lineTwips = ((int)Math.Round(lineSpacing * 240d)).ToString(CultureInfo.InvariantCulture);
        var pPr = new ParagraphProperties(
            new Justification { Val = align },
            new SpacingBetweenLines
            {
                Before = beforeTwips.ToString(CultureInfo.InvariantCulture),
                After = afterTwips.ToString(CultureInfo.InvariantCulture),
                Line = lineTwips,
                LineRule = LineSpacingRuleValues.Auto,
            });
        if (keepNext) pPr.Append(new KeepNext());
        if (keepLines) pPr.Append(new KeepLines());

        return new Paragraph(pPr, CreateStyledRun(text, fontSizeHalfPt, bold));
    }

    private static Run CreateStyledRun(string text, int fontSizeHalfPt, bool bold)
    {
        var rPr = new RunProperties(
            new RunFonts { Ascii = "Times New Roman", HighAnsi = "Times New Roman", EastAsia = bold ? "SimHei" : "SimSun" },
            new FontSize { Val = fontSizeHalfPt.ToString(CultureInfo.InvariantCulture) },
            new FontSizeComplexScript { Val = fontSizeHalfPt.ToString(CultureInfo.InvariantCulture) });
        if (bold) rPr.Append(new Bold());

        return new Run(rPr, new Text(text) { Space = SpaceProcessingModeValues.Preserve });
    }

    private static Paragraph CreatePageNumberFooterParagraph()
    {
        static Run FieldRun(string text) => new(
            new RunProperties(new FontSize { Val = "18" }),
            new FieldChar { FieldCharType = FieldCharValues.Begin });

        var p = new Paragraph(new ParagraphProperties(new Justification { Val = JustificationValues.Center }));
        p.Append(CreateStyledRun("第 ", 18, false));
        p.Append(FieldRun("PAGE"));
        p.Append(new Run(new FieldCode(" PAGE ") { Space = SpaceProcessingModeValues.Preserve }));
        p.Append(new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }));
        p.Append(CreateStyledRun("1", 18, false));
        p.Append(new Run(new FieldChar { FieldCharType = FieldCharValues.End }));
        p.Append(CreateStyledRun(" 页   共 ", 18, false));
        p.Append(FieldRun("NUMPAGES"));
        p.Append(new Run(new FieldCode(" NUMPAGES ") { Space = SpaceProcessingModeValues.Preserve }));
        p.Append(new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }));
        p.Append(CreateStyledRun("1", 18, false));
        p.Append(new Run(new FieldChar { FieldCharType = FieldCharValues.End }));
        p.Append(CreateStyledRun(" 页", 18, false));
        return p;
    }

    private static Table CreateContentTable(IReadOnlyList<IReadOnlyList<string>> rows, double colWidthPt)
    {
        var colCount = Math.Max(1, rows.Max(r => r.Count));
        var totalTwips = (int)Math.Round((colWidthPt - 10d) * 20d);
        var cellTwips = Math.Max(480, totalTwips / colCount).ToString(CultureInfo.InvariantCulture);

        var table = new Table(
            new TableProperties(
                new TableJustification { Val = TableRowAlignmentValues.Center },
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 4 },
                    new BottomBorder { Val = BorderValues.Single, Size = 4 },
                    new LeftBorder { Val = BorderValues.Single, Size = 4 },
                    new RightBorder { Val = BorderValues.Single, Size = 4 },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })));

        for (var r = 0; r < rows.Count; r++)
        {
            var tr = new TableRow();
            for (var c = 0; c < colCount; c++)
            {
                var cellText = c < rows[r].Count ? rows[r][c] : string.Empty;
                var tcProps = new TableCellProperties(
                    new TableCellWidth { Type = TableWidthUnitValues.Dxa, Width = cellTwips },
                    new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center });
                if (r == 0)
                    tcProps.Append(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F5F3EE" });
                tr.Append(new TableCell(tcProps, CreateCenteredParagraph(cellText, 18, bold: r == 0, afterTwips: 20)));
            }
            table.Append(tr);
        }

        return table;
    }

    private static string BuildPerPageHeaderText(ExamHeaderConfig header)
    {
        var hasFields = header.ShowCandidateFields && !string.IsNullOrWhiteSpace(header.BindingFieldsText);
        if (header.ShowBindingLine && hasFields)
            return $"【装订密封线】 {header.BindingFieldsText}    （装订线内请勿答题）";
        if (header.ShowBindingLine)
            return "··········  装  订  密  封  线  （装订线内请勿答题）  ··········";
        return header.BindingFieldsText;
    }

    private static Paragraph CreateSealingHeaderParagraph(string text, bool withDottedRule, JustificationValues align)
    {
        var pPr = new ParagraphProperties(
            new Justification { Val = withDottedRule ? JustificationValues.Center : align },
            new SpacingBetweenLines { Before = "0", After = "40", Line = "220", LineRule = LineSpacingRuleValues.Auto });
        if (withDottedRule)
        {
            pPr.Append(new ParagraphBorders(
                new BottomBorder { Val = BorderValues.Dotted, Size = 8, Space = 3u, Color = "777777" }));
        }
        return new Paragraph(pPr, CreateStyledRun(text, 16, bold: false));
    }

    private static Table CreateScoreTable(ParsedExamPaper paper, ExamHeaderAlignment alignment)
    {
        var sections = paper.Questions
            .Select(q => q.SectionTitle)
            .Distinct(StringComparer.Ordinal)
            .Take(6)
            .Select(sec => sec.Split('、')[0])
            .ToList();
        if (sections.Count == 0) sections.Add("一");
        sections.Add("总分");

        var tableAlign = alignment == ExamHeaderAlignment.Left
            ? TableRowAlignmentValues.Left
            : TableRowAlignmentValues.Center;

        var table = new Table(
            new TableProperties(
                new TableJustification { Val = tableAlign },
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 6 },
                    new BottomBorder { Val = BorderValues.Single, Size = 6 },
                    new LeftBorder { Val = BorderValues.Single, Size = 6 },
                    new RightBorder { Val = BorderValues.Single, Size = 6 },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })));

        var headerRow = new TableRow();
        var scoreRow = new TableRow();
        headerRow.Append(MakeCell("题号", bold: true));
        scoreRow.Append(MakeCell("得分", bold: false));
        foreach (var sec in sections)
        {
            headerRow.Append(MakeCell(sec, bold: true));
            scoreRow.Append(MakeCell(string.Empty, bold: false));
        }

        table.Append(headerRow, scoreRow);
        return table;

        static TableCell MakeCell(string text, bool bold) =>
            new(
                new TableCellProperties(new TableCellWidth { Type = TableWidthUnitValues.Dxa, Width = "980" }),
                CreateCenteredParagraph(text, 18, bold, afterTwips: 16));
    }

    private static Table? TryCreateCaptionedImageRowTable(
        MainDocumentPart main,
        ExamImageRow row,
        IReadOnlyList<string> captions,
        int captionFontHalfPt,
        double colWidthPt,
        ref uint imageCounter)
    {
        if (row.Items.Count == 0 || row.Items.Count != captions.Count) return null;

        var cellTwips = Math.Max(600, (int)Math.Round((colWidthPt - 8d) * 20d / row.Items.Count))
            .ToString(CultureInfo.InvariantCulture);

        var table = new Table(
            new TableProperties(
                new TableJustification { Val = TableRowAlignmentValues.Center },
                new TableBorders(
                    new TopBorder { Val = BorderValues.None },
                    new BottomBorder { Val = BorderValues.None },
                    new LeftBorder { Val = BorderValues.None },
                    new RightBorder { Val = BorderValues.None },
                    new InsideHorizontalBorder { Val = BorderValues.None },
                    new InsideVerticalBorder { Val = BorderValues.None })));

        var tr = new TableRow();
        var addedAny = false;
        for (var i = 0; i < row.Items.Count; i++)
        {
            var singleRow = new ExamImageRow([row.Items[i]], 0d, row.Items[i].HeightPt);
            var imgPara = TryCreateImageRowParagraph(main, singleRow, ref imageCounter, keepNext: true);
            if (imgPara is null) continue;
            addedAny = true;

            var capPara = CreateCenteredParagraph(captions[i], captionFontHalfPt, bold: false, afterTwips: 35);
            tr.Append(new TableCell(
                new TableCellProperties(
                    new TableCellWidth { Type = TableWidthUnitValues.Dxa, Width = cellTwips },
                    new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Bottom }),
                imgPara,
                capPara));
        }

        if (!addedAny) return null;
        table.Append(tr);
        return table;
    }

    private static Paragraph? TryCreateImageRowParagraph(
        MainDocumentPart main, ExamImageRow row, ref uint imageCounter, bool keepNext = false)
    {
        if (row.Items.Count == 0) return null;

        var pPr = new ParagraphProperties(
            new Justification { Val = JustificationValues.Center },
            new SpacingBetweenLines { Before = "25", After = "45", Line = "240", LineRule = LineSpacingRuleValues.Auto });
        if (keepNext) pPr.Append(new KeepNext());
        var paragraph = new Paragraph(pPr);

        var addedAny = false;
        foreach (var item in row.Items)
        {
            var (payload, partType) = NormalizeDocxImagePayload(item.Bytes);
            if (payload is null) continue;

            if (addedAny)
            {
                paragraph.Append(new Run(
                    new RunProperties(new FontSize { Val = "16" }),
                    new Text("   ") { Space = SpaceProcessingModeValues.Preserve }));
            }

            var cx = Math.Max(
                (long)Math.Round(16d * ExamImageLayoutHelper.EmusPerPoint),
                (long)Math.Round(item.WidthPt * ExamImageLayoutHelper.EmusPerPoint));
            var cy = Math.Max(
                (long)Math.Round(12d * ExamImageLayoutHelper.EmusPerPoint),
                (long)Math.Round(item.HeightPt * ExamImageLayoutHelper.EmusPerPoint));

            var part = main.AddImagePart(partType);
            using (var ms = new MemoryStream(payload))
                part.FeedData(ms);
            var relId = main.GetIdOfPart(part);
            var docId = imageCounter++;
            var ext = partType == ImagePartType.Jpeg ? "jpg" : partType == ImagePartType.Gif ? "gif" : "png";

            var drawing = new Drawing(
                new DW.Inline(
                    new DW.Extent { Cx = cx, Cy = cy },
                    new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                    new DW.DocProperties { Id = docId, Name = $"QuestionImage_{docId}" },
                    new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                    new A.Graphic(
                        new A.GraphicData(
                            new PIC.Picture(
                                new PIC.NonVisualPictureProperties(
                                    new PIC.NonVisualDrawingProperties { Id = 0U, Name = $"img_{docId}.{ext}" },
                                    new PIC.NonVisualPictureDrawingProperties()),
                                new PIC.BlipFill(
                                    new A.Blip { Embed = relId },
                                    new A.Stretch(new A.FillRectangle())),
                                new PIC.ShapeProperties(
                                    new A.Transform2D(
                                        new A.Offset { X = 0L, Y = 0L },
                                        new A.Extents { Cx = cx, Cy = cy }),
                                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
                { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U });

            paragraph.Append(new Run(drawing));
            addedAny = true;
        }

        return addedAny ? paragraph : null;
    }

    private static (byte[]? Payload, PartTypeInfo PartType) NormalizeDocxImagePayload(byte[] imgBytes)
    {
        if (imgBytes.Length >= 3 && imgBytes[0] == 0xFF && imgBytes[1] == 0xD8 && imgBytes[2] == 0xFF)
            return (imgBytes, ImagePartType.Jpeg);
        if (imgBytes.Length >= 8 && imgBytes[0] == 0x89 && imgBytes[1] == 0x50 && imgBytes[2] == 0x4E && imgBytes[3] == 0x47)
            return (imgBytes, ImagePartType.Png);
        if (imgBytes.Length >= 6 && imgBytes[0] == 0x47 && imgBytes[1] == 0x49 && imgBytes[2] == 0x46)
            return (imgBytes, ImagePartType.Gif);

        try
        {
            using var bmp = SKBitmap.Decode(imgBytes);
            if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) return (null, ImagePartType.Png);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 92);
            return (encoded.ToArray(), ImagePartType.Png);
        }
        catch (ArgumentException) { return (null, ImagePartType.Png); }
        catch (IOException) { return (null, ImagePartType.Png); }
    }
}
