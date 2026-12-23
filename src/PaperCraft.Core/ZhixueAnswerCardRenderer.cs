using System.Globalization;
using System.Text.RegularExpressions;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.IO;

namespace PaperCraft.Core;

/// <summary>智学网样式答题卡渲染结果（附带纸张逻辑尺寸与准考证号填涂区坐标，供同步到「辑册」复用）。</summary>
public sealed record ZhixueAnswerCardRenderResult(
    IReadOnlyList<SKBitmap> Pages,
    IReadOnlyList<GradingQuestion> QuestionBoxes,
    int LogicalWidth,
    int LogicalHeight,
    NormalizedRect? ExamIdFillInRect);

/// <summary>
/// 智学网风格网阅答题卡渲染器（按原版导出 PDF 矢量坐标 1:1 校准，原生 pt 坐标系）：
/// - 两栏标准版面：1188.00 × 842.00 pt（双 A4 / A3 / 8K / B4 同 √2 比例），一栏：594.00 × 842.00 pt（A4 竖版）；
/// - 定位块：四角 14.22×13.85 pt 实心黑方 + 左侧 5.24×14.22 pt 竖条 + 中缝/右侧 14.22×5.62 pt 横条（y 步距 140 pt）；
/// - 第 1 子页卷头严格对齐原版比例：顶部 41.17 pt 二维码与 8.48 pt 报告查询、左侧 41.17 pt 二维码 + 16.41 pt 粗体标题、
///   紧凑 67.37 pt 姓名/班级下划线、267.99×80.85 pt 注意事项框、267.99×20.21 pt 填涂标记栏、
///   右侧错层对齐（与姓名下划线平齐起于 y=122.02 pt、止于 y=288.20 pt）的 183.40 pt 准考证号填涂表；
/// - 客观题 5 题一竖列（列距 99.02 pt、选项步距 17.97 pt、8.48 pt 宋体）、填空题 3 列横排（行距 27.70 pt）、
///   解答/作图共享 0.75 pt 横线分格、语文作文 22×22.66 pt 正方格（5.24 pt 行缝、每 100 字精准标 ▲N）、
///   英语作文 10 行通栏横线（行距 27.70 pt）、#EDEDED 浅灰禁止作答区与底部三枚页码识别块。
/// </summary>
public static class ZhixueAnswerCardRenderer
{
    // 原版 PDF 精确尺寸（单位：pt，1 pt = 1/72 in）
    private const float TwoColWidthPt = 1188.00f;
    private const float TwoColHeightPt = 842.00f;
    private const float OneColWidthPt = 594.00f;
    private const float OneColHeightPt = 842.00f;

    // 关键版心坐标（单位：pt）
    private const float SubLeft0Pt = 43.04f;
    private const float SubLeft1Pt = 636.67f;
    private const float SubWidthPt = 509.78f;
    private const float SubTopPt = 56.89f;
    private const float SubBottomPt = 784.89f;

    private static readonly SKColor InkBlack = SKColors.Black;
    private static readonly SKColor BannerGray = SKColor.Parse("#444444");
    private static readonly SKColor ForbiddenFill = new(237, 237, 237); // rgb(0.929, 0.929, 0.929)
    private static readonly Regex SubQuestionPattern = new(@"(?:^|\n|\s)[（(]\s*[1-9]\s*[）)]", RegexOptions.Compiled);

    public static (int LogicalWidth, int LogicalHeight, float WidthPt, float HeightPt) DescribeSheet(ZhixueCardLayout layout) =>
        layout == ZhixueCardLayout.OneColumnA4
            ? ((int)Math.Round(OneColWidthPt * 2f), (int)Math.Round(OneColHeightPt * 2f), OneColWidthPt, OneColHeightPt)
            : ((int)Math.Round(TwoColWidthPt * 2f), (int)Math.Round(TwoColHeightPt * 2f), TwoColWidthPt, TwoColHeightPt);

    public static ZhixueAnswerCardRenderResult RenderWithMetadata(
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ZhixueAnswerCardConfig? config = null,
        float dpi = 144f)
    {
        var cfg = config ?? new ZhixueAnswerCardConfig();
        var (logicalW, logicalH, widthPt, heightPt) = DescribeSheet(cfg.Layout);
        var pxPerPt = Math.Clamp(dpi, 72f, 600f) / 72f;
        var (pictures, boxes, totalSubPages, examIdRect) = RecordSheetPictures(paper, header, cfg);
        var pages = new List<SKBitmap>(pictures.Count);
        var outW = (int)Math.Round(widthPt * pxPerPt);
        var outH = (int)Math.Round(heightPt * pxPerPt);
        try
        {
            using var bodyFace = ResolveSimSunTypeface();
            using var footerFont = new SKFont(bodyFace, 9.90f) { Subpixel = true };
            using var inkFill = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var boxStroke = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
            using var diagStroke = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 1.0f, IsAntialias = true };

            var subsPerSheet = cfg.Layout == ZhixueCardLayout.TwoColumnB4 ? 2 : 1;
            for (var s = 0; s < pictures.Count; s++)
            {
                var bmp = new SKBitmap(outW, outH);
                using var c = new SKCanvas(bmp);
                c.Clear(SKColors.White);
                c.Scale(pxPerPt, pxPerPt);
                c.DrawPicture(pictures[s]);
                if (cfg.ShowPageFooter)
                {
                    DrawSheetSubPageFooters(c, cfg.Layout, s, subsPerSheet, totalSubPages, footerFont, inkFill, boxStroke, diagStroke);
                }
                pages.Add(bmp);
            }
            return new ZhixueAnswerCardRenderResult(pages, boxes, logicalW, logicalH, examIdRect);
        }
        finally
        {
            foreach (var pic in pictures) pic.Dispose();
        }
    }

    /// <summary>
    /// 把智学网样式答题卡排成 PDF 并写到 <paramref name="outputPath"/>。
    /// <para>
    /// 输出走本机输出事务：成品先写进目标同目录的暂存区，渲染完整结束才原子替换目标，
    /// 中途失败不会留下半截 PDF，也不会破坏目标位置原有的文件。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static IReadOnlyList<GradingQuestion> SavePdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ZhixueAnswerCardConfig? config = null,
        int pdfDpi = 600,
        OutputTransactionOptions? transactionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(header);

        return AtomicExport.Write(
            outputPath,
            AtomicExport.SourcesOf(paper),
            staged => WritePdf(staged, paper, header, config, pdfDpi),
            transactionOptions);
    }

    /// <summary>
    /// 把智学网样式答题卡 PDF 直接写到 <paramref name="outputPath"/>；落盘策略（暂存 / 发布）由调用方负责，
    /// 「一键导出」的多文件事务也走这里，因此不再自己建目录。
    /// </summary>
    internal static IReadOnlyList<GradingQuestion> WritePdf(
        string outputPath,
        ParsedExamPaper paper,
        ExamHeaderConfig header,
        ZhixueAnswerCardConfig? config,
        int pdfDpi)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(header);

        var cfg = config ?? new ZhixueAnswerCardConfig();
        var (_, _, widthPt, heightPt) = DescribeSheet(cfg.Layout);
        var clampedDpi = Math.Clamp(pdfDpi, 150, 1200);
        var (pictures, boxes, totalSubPages, _) = RecordSheetPictures(paper, header, cfg);
        try
        {
            using var bodyFace = ResolveSimSunTypeface();
            using var footerFont = new SKFont(bodyFace, 9.90f) { Subpixel = true };
            using var inkFill = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var boxStroke = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
            using var diagStroke = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 1.0f, IsAntialias = true };

            var meta = new SKDocumentPdfMetadata
            {
                Title = $"{paper.MainTitle} - 智学网样式答题卡",
                Creator = "知微 · 成卷 PaperCraft",
                RasterDpi = clampedDpi,
            };
            using var stream = File.Create(outputPath);
            using var pdfDoc = SKDocument.CreatePdf(stream, meta);
            var subsPerSheet = cfg.Layout == ZhixueCardLayout.TwoColumnB4 ? 2 : 1;

            for (var s = 0; s < pictures.Count; s++)
            {
                var pdfCanvas = pdfDoc.BeginPage(widthPt, heightPt);
                pdfCanvas.DrawPicture(pictures[s]);
                if (cfg.ShowPageFooter)
                {
                    DrawSheetSubPageFooters(pdfCanvas, cfg.Layout, s, subsPerSheet, totalSubPages, footerFont, inkFill, boxStroke, diagStroke);
                }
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

    private static (
        IReadOnlyList<SKPicture> Pictures,
        IReadOnlyList<GradingQuestion> Boxes,
        int TotalSubPages,
        NormalizedRect? ExamIdRect) RecordSheetPictures(
            ParsedExamPaper paper,
            ExamHeaderConfig header,
            ZhixueAnswerCardConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(header);

        var (_, _, sheetW, sheetH) = DescribeSheet(cfg.Layout);
        var isTwoCol = cfg.Layout == ZhixueCardLayout.TwoColumnB4;
        var subsPerSheet = isTwoCol ? 2 : 1;

        using var simSun = ResolveSimSunTypeface();
        using var simSunBold = ResolveBoldCjkTypeface(simSun);
        using var timesFace = ResolveTimesTypeface(simSun);

        // 所有字号均 1:1 对齐原版智学网 PDF 实测值（pt）
        using var titleFont = new SKFont(simSunBold, 16.41f) { Subpixel = true };
        using var labelBoldFont = new SKFont(simSunBold, 11.31f) { Subpixel = true };
        using var sectionBoldFont = new SKFont(simSunBold, 10.48f) { Subpixel = true };
        using var markBoldFont = new SKFont(simSunBold, 8.48f) { Subpixel = true };
        using var qNumFont = new SKFont(timesFace, 10.48f) { Subpixel = true };
        using var bodySmallFont = new SKFont(simSun, 8.48f) { Subpixel = true };
        using var essayCountFont = new SKFont(simSun, 7.07f) { Subpixel = true };
        using var forbiddenFont = new SKFont(simSun, 28.29f) { Subpixel = true };

        using var inkPaint = new SKPaint { Color = InkBlack, IsAntialias = true };
        using var fauxBoldPaint = new SKPaint { Color = InkBlack, Style = SKPaintStyle.StrokeAndFill, StrokeWidth = 0.36f, IsAntialias = true };
        using var bannerPaint = new SKPaint { Color = BannerGray, IsAntialias = true };
        using var blackFill = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Fill, IsAntialias = false };
        using var borderPaint = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 0.85f, IsAntialias = true };
        using var hairlinePaint = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 0.65f, IsAntialias = true };
        using var thickSquarePaint = new SKPaint { Color = InkBlack, Style = SKPaintStyle.Stroke, StrokeWidth = 5.6f, IsAntialias = false };
        using var dashPaint = new SKPaint
        {
            Color = InkBlack,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0.85f,
            PathEffect = SKPathEffect.CreateDash([4.5f, 3.0f], 0),
            IsAntialias = true,
        };
        using var forbiddenFillPaint = new SKPaint { Color = ForbiddenFill, Style = SKPaintStyle.Fill, IsAntialias = true };

        var pictures = new List<SKPicture>();
        var collectedBoxes = new List<GradingQuestion>();
        NormalizedRect? examIdRect = null;

        SKPictureRecorder? recorder = null;
        SKCanvas? canvas = null;
        var sheetNo = 0;
        var subSlot = 0; // 0 = left (or single), 1 = right
        var totalSubPagesUsed = 0;
        var cursorY = SubTopPt;
        var rightSubPageTouched = false;

        float CurrentSubLeft() => subSlot == 0 ? SubLeft0Pt : SubLeft1Pt;

        void DrawHeavyText(string text, float x, float baseY, SKTextAlign align, SKFont font)
        {
            canvas!.DrawText(text, x, baseY, align, font, fauxBoldPaint);
        }

        void StartNewSheet()
        {
            if (recorder is not null)
            {
                pictures.Add(recorder.EndRecording());
                recorder.Dispose();
            }
            sheetNo++;
            subSlot = 0;
            rightSubPageTouched = false;
            recorder = new SKPictureRecorder();
            canvas = recorder.BeginRecording(SKRect.Create(0, 0, sheetW, sheetH));
            DrawSheetRegistrationMarks(canvas, cfg.Layout, sheetW, blackFill);
            totalSubPagesUsed = sheetNo * subsPerSheet;
            cursorY = SubTopPt;
        }

        void NextSubPage()
        {
            if (isTwoCol && subSlot == 0)
            {
                subSlot = 1;
                rightSubPageTouched = true;
                cursorY = SubTopPt;
            }
            else
            {
                StartNewSheet();
            }
        }

        void DrawSubPage1Header()
        {
            // 以下所有坐标 1:1 取自原版智学网导出 PDF（x0 = 43.04, subW = 509.78）
            var yShift = cfg.ShowTopReportBannerAndQr ? 0f : -36f;

            if (cfg.ShowTopReportBannerAndQr)
            {
                // 顶部报告查询提示 + App 二维码 (x=383.27, y=6.74, 41.17×41.17 pt)
                canvas!.DrawText("报告查询:登录zhixue.com或扫描二维码下载App", 260.24f, 25.45f, SKTextAlign.Center, bodySmallFont, bannerPaint);
                canvas.DrawText("(用户名和初始密码均为准考证号)", 260.24f, 36.68f, SKTextAlign.Center, bodySmallFont, bannerPaint);
                DrawLocalQrGraphic(canvas, 383.27f, 6.74f, 41.17f, "https://www.zhixue.com/app", 29, blackFill);
            }

            var title = string.IsNullOrWhiteSpace(header.MainTitle) ? paper.MainTitle : header.MainTitle;
            if (cfg.ShowTopReportBannerAndQr)
            {
                // 左上角学科/卡号二维码 (x=42.67, y=56.89, 41.17×41.17 pt)
                DrawLocalQrGraphic(canvas!, 42.67f, 56.89f, 41.17f, $"ZX-CARD-{title}", 21, blackFill);
                // 标题在 x=98.81..545.71 区域居中（中心 322.26 pt, baseline 71.86 pt）
                DrawTitleWrapped(canvas!, title, 322.26f, 71.86f, 430f, titleFont, fauxBoldPaint);
            }
            else
            {
                DrawTitleWrapped(canvas!, title, SubLeft0Pt + SubWidthPt / 2f, 71.86f + yShift, 490f, titleFont, fauxBoldPaint);
            }

            // 左侧考生信息（精确对齐 x=48.08 pt，11.31 pt 粗体，短横线 67.37 pt）
            var nameBaseY = 120.52f + yShift;
            var nameLineY = 122.02f + yShift;
            DrawHeavyText("姓名：", 48.08f, nameBaseY, SKTextAlign.Left, labelBoldFont);
            canvas!.DrawRect(82.34f, nameLineY, 67.37f, 0.75f, blackFill);

            DrawHeavyText("班级：", 149.86f, nameBaseY, SKTextAlign.Left, labelBoldFont);
            canvas.DrawRect(184.15f, nameLineY, 67.37f, 0.75f, blackFill);

            var seatBaseY = 139.24f + yShift;
            var seatLineY = 140.73f + yShift;
            DrawHeavyText("考场/座位号：", 48.08f, seatBaseY, SKTextAlign.Left, labelBoldFont);
            canvas.DrawRect(121.27f, seatLineY, 68.12f, 0.75f, blackFill);

            // 注意事项框：x=48.28, y=157.58, w=267.99, h=80.85 pt
            const float leftBoxX = 48.28f;
            const float leftBoxW = 267.99f;
            var noticeTop = 157.58f + yShift;
            const float noticeH = 80.85f;
            canvas.DrawRect(leftBoxX, noticeTop, leftBoxW, noticeH, borderPaint);
            DrawHeavyText("注意事项", leftBoxX + leftBoxW / 2f, noticeTop + 12.35f, SKTextAlign.Center, labelBoldFont);

            string[] rules =
            [
                "1．答题前请将姓名、班级、考场、准考证号填写清楚。",
                "2．客观题答题，必须使用2B铅笔填涂，修改时用橡皮擦干净。",
                "3．主观题答题，必须使用黑色签字笔书写。",
                "4．必须在题号对应的答题区域内作答，超出答题区域书写无效。",
                "5．保持答卷清洁、完整。",
            ];
            for (var i = 0; i < rules.Length; i++)
            {
                canvas.DrawText(rules[i], 51.65f, noticeTop + 22.83f + i * 12.72f, SKTextAlign.Left, bodySmallFont, inkPaint);
            }

            // 正确填涂 / 缺考标记栏：x=48.28, y=248.16, w=267.99, h=20.21 pt
            var markTop = 248.16f + yShift;
            const float markH = 20.21f;
            canvas.DrawRect(leftBoxX, markTop, leftBoxW, markH, borderPaint);
            var markBaseY = markTop + 13.10f;
            DrawHeavyText("正确填涂", 50.80f, markBaseY, SKTextAlign.Left, markBoldFont);
            canvas.DrawRect(142.23f, markTop + 6.36f, 12.73f, 6.74f, blackFill);
            DrawHeavyText("缺考标记", 182.83f, markBaseY, SKTextAlign.Left, markBoldFont);
            canvas.DrawRect(276.60f, markTop + 6.73f, 11.98f, 5.99f, borderPaint);

            // 右侧准考证号填涂表（错层布局：顶部与姓名横线 y=122.02 平齐，底部延伸至 y=288.20！）
            var idTop = 122.02f + yShift;
            const float idHdrH = 14.22f;
            const float idWriteH = 14.22f;
            const float idBodyH = 137.73f;
            const float idTotalH = idHdrH + idWriteH + idBodyH; // 166.17 pt -> 止于 288.19 pt

            if (cfg.ExamIdMode == ZhixueExamIdMode.FillInGrid)
            {
                var digits = Math.Clamp(cfg.ExamIdDigits, 4, 12);
                // 原版 8 位：x=345.10, w=183.40 pt（单列 22.925 pt，右缘 528.50 pt 留白 24.3 pt）
                var tableW = digits <= 8
                    ? Math.Max(112f, digits * 22.925f)
                    : Math.Min(212f, digits * 22.0f);
                var tableX = digits == 8
                    ? 345.10f
                    : 436.80f - tableW / 2f; // 围绕原版表格中心 436.80 pt 居中
                var colW = tableW / digits;

                canvas.DrawRect(tableX, idTop, tableW, idTotalH, hairlinePaint);
                canvas.DrawLine(tableX, idTop + idHdrH, tableX + tableW, idTop + idHdrH, hairlinePaint);
                canvas.DrawLine(tableX, idTop + idHdrH + idWriteH, tableX + tableW, idTop + idHdrH + idWriteH, hairlinePaint);
                canvas.DrawText("准考证号", tableX + tableW / 2f, idTop + 10.48f, SKTextAlign.Center, bodySmallFont, inkPaint);

                for (var c = 1; c < digits; c++)
                {
                    var vx = tableX + c * colW;
                    canvas.DrawLine(vx, idTop + idHdrH, vx, idTop + idTotalH, hairlinePaint);
                }

                var gridTop = idTop + idHdrH + idWriteH;
                using var digitFont = digits > 10
                    ? new SKFont(simSun, 7.2f) { Subpixel = true }
                    : new SKFont(simSun, 8.48f) { Subpixel = true };
                for (var d = 0; d <= 9; d++)
                {
                    var cy = gridTop + 12.72f + d * 13.47f;
                    var label = $"[{d}]";
                    for (var c = 0; c < digits; c++)
                    {
                        canvas.DrawText(label, tableX + (c + 0.5f) * colW, cy, SKTextAlign.Center, digitFont, inkPaint);
                    }
                }

                examIdRect = new NormalizedRect(
                    tableX / sheetW,
                    gridTop / sheetH,
                    tableW / sheetW,
                    idBodyH / sheetH).Clamp();
            }
            else
            {
                // 条形码粘贴区：位于原版右侧考号位置，与左侧注意事项/填涂栏视觉齐平
                const float barX = 345.10f;
                const float barW = 183.40f;
                var barTop = 148.0f + yShift;
                const float barH = 120.37f;
                canvas.DrawRect(barX, barTop, barW, barH, dashPaint);
                DrawHeavyText("贴条形码区", barX + barW / 2f, barTop + barH * 0.46f, SKTextAlign.Center, labelBoldFont);
                canvas.DrawText("（正面朝上，切勿贴出虚线方框）", barX + barW / 2f, barTop + barH * 0.62f, SKTextAlign.Center, bodySmallFont, bannerPaint);
            }

            // 原版客观题标题 baseline 在 312.91 pt，方框顶部在 319.27 pt（距 288.20 约 16 pt）
            cursorY = idTop + idTotalH + 14.5f;
        }

        void DrawObjectiveSection(string heading, IReadOnlyList<ParsedExamQuestion> items, bool isJudgment = false)
        {
            if (items.Count == 0) return;

            // 原版精确参数：每带 5 行 × 5 列（25 题），列距 99.02 pt，选项步距 17.97 pt，行距 14.04 pt，带间空 14.4 pt
            const int rowsPerBand = 5;
            const int colsPerBand = 5;
            const int itemsPerBand = rowsPerBand * colsPerBand;
            const float rowStep = 14.04f;
            const float bandGap = 14.40f;
            const float topPadToFirstBase = 17.59f;
            const float bottomPadAfterLastBase = 11.60f;
            const float headingBlockH = 16.6f; // baseline 在 +10.2pt，方框在 +16.6pt
            const float firstOptionOffsetX = 22.78f; // 65.82 - 43.04
            const float colStepX = 99.02f;           // 164.84 - 65.82
            const float optionStepX = 17.97f;        // 83.78 - 65.82

            var totalBands = (int)Math.Ceiling(items.Count / (double)itemsPerBand);
            var bandOffset = 0;
            var isContinued = false;

            while (bandOffset < totalBands)
            {
                var bandH = rowsPerBand * rowStep;
                var availH = SubBottomPt - cursorY - headingBlockH - topPadToFirstBase - bottomPadAfterLastBase + rowStep;
                var maxBandsHere = Math.Max(0, (int)Math.Floor((availH + bandGap) / (bandH + bandGap)));
                if (maxBandsHere < 1)
                {
                    NextSubPage();
                    continue;
                }

                var bandsHere = Math.Min(totalBands - bandOffset, maxBandsHere);
                var x0 = CurrentSubLeft();
                var titleText = isContinued ? $"{heading.Split('(')[0]}（续）" : heading;
                DrawHeavyText(titleText, x0 + 5.04f, cursorY + 10.20f, SKTextAlign.Left, sectionBoldFont);
                var boxTop = cursorY + headingBlockH;

                var boxH = topPadToFirstBase
                    + (bandsHere * rowsPerBand - 1) * rowStep
                    + Math.Max(0, bandsHere - 1) * bandGap
                    + bottomPadAfterLastBase;
                canvas!.DrawRect(x0, boxTop, SubWidthPt, boxH, borderPaint);

                for (var b = 0; b < bandsHere; b++)
                {
                    var globalBand = bandOffset + b;
                    var bandStartIdx = globalBand * itemsPerBand;
                    var bandFirstBaseY = boxTop + topPadToFirstBase + b * (rowsPerBand * rowStep + bandGap);

                    for (var c = 0; c < colsPerBand; c++)
                    {
                        var optAX = x0 + firstOptionOffsetX + c * colStepX;
                        for (var r = 0; r < rowsPerBand; r++)
                        {
                            var idx = bandStartIdx + c * rowsPerBand + r;
                            if (idx >= items.Count) break;
                            var q = items[idx];
                            var baseY = bandFirstBaseY + r * rowStep;

                            // 题号右对齐于 [A] 左侧 4.24 pt（与原版 x=57.34/53.10 -> [A] x=65.82 完全一致）
                            canvas.DrawText(q.Id, optAX - 4.24f, baseY, SKTextAlign.Right, bodySmallFont, inkPaint);

                            if (isJudgment)
                            {
                                canvas.DrawText("[√]", optAX, baseY, SKTextAlign.Left, bodySmallFont, inkPaint);
                                canvas.DrawText("[×]", optAX + optionStepX * 1.3f, baseY, SKTextAlign.Left, bodySmallFont, inkPaint);
                            }
                            else
                            {
                                canvas.DrawText("[A]", optAX, baseY, SKTextAlign.Left, bodySmallFont, inkPaint);
                                canvas.DrawText("[B]", optAX + optionStepX, baseY, SKTextAlign.Left, bodySmallFont, inkPaint);
                                canvas.DrawText("[C]", optAX + optionStepX * 2f, baseY, SKTextAlign.Left, bodySmallFont, inkPaint);
                                canvas.DrawText("[D]", optAX + optionStepX * 3f, baseY, SKTextAlign.Left, bodySmallFont, inkPaint);
                            }

                            var norm = BuildUsableNormalizedRect(
                                optAX - 16f, baseY - 10f, colStepX - 8f, rowStep, sheetW, sheetH);
                            collectedBoxes.Add(ToGradingQuestion(q, norm, sheetNo));
                        }
                    }
                }

                cursorY = boxTop + boxH + 11.2f;
                bandOffset += bandsHere;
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

        void DrawCleanBlankRowsInBox(float x0, float startLineY, int blankCount, float rowStep)
        {
            if (blankCount <= 0) return;
            var cols = blankCount <= 2 ? blankCount : 3;
            var leftPad = 24.0f;
            var rightPad = 18.0f;
            var gap = 16.0f;
            var lineW = (SubWidthPt - leftPad - rightPad - gap * (cols - 1)) / cols;

            var remaining = blankCount;
            var r = 0;
            while (remaining > 0)
            {
                var slots = Math.Min(cols, remaining);
                var ly = startLineY + r * rowStep;
                for (var c = 0; c < slots; c++)
                {
                    var sx = x0 + leftPad + c * (lineW + gap);
                    canvas!.DrawRect(sx, ly, lineW, 0.75f, blackFill);
                }
                remaining -= slots;
                r++;
            }
        }

        void DrawPureFillBlankRun(string heading, IReadOnlyList<ParsedExamQuestion> run, ref bool drewHeadingOnce)
        {
            if (run.Count == 0) return;

            // 原版智学网 & 标准网阅卡填空区：纯题号 + 整齐横线，不印题干文字与非作图附图
            // - 连续单空题：3 题/行（1:1 匹配原版 111.pdf：41.___ 42.___ 43.___）
            // - 多空题：每题独立占行，2~3 列垂直对齐纯横线（超 3 空自动续行缩进，匹配实拍图 1）
            var maxBlanksInRun = run.Max(q => Math.Max(1, ExamQuestionFormatHelper.CountBlankSlots(q)));
            var multiCols = maxBlanksInRun == 2 ? 2 : 3;

            var visualRows = new List<(List<ParsedExamQuestion>? Singles, ParsedExamQuestion? Multi, bool ShowId, int Slots)>();
            var i = 0;
            while (i < run.Count)
            {
                var q = run[i];
                var blanks = Math.Max(1, ExamQuestionFormatHelper.CountBlankSlots(q));
                if (blanks == 1)
                {
                    var packed = new List<ParsedExamQuestion>(3);
                    while (i < run.Count && packed.Count < 3 && Math.Max(1, ExamQuestionFormatHelper.CountBlankSlots(run[i])) == 1)
                    {
                        packed.Add(run[i]);
                        i++;
                    }
                    visualRows.Add((packed, null, true, packed.Count));
                }
                else
                {
                    var rem = blanks;
                    var firstRow = true;
                    while (rem > 0)
                    {
                        var take = Math.Min(multiCols, rem);
                        visualRows.Add((null, q, firstRow, take));
                        rem -= take;
                        firstRow = false;
                    }
                    i++;
                }
            }

            const float headingBlockH = 17.3f;
            const float topPadToLine1 = 28.08f;
            const float rowStep = 28.50f;
            const float bottomPad = 24.0f;
            float[] singleLabelOffsets = [5.23f, 168.05f, 330.87f];
            float[] singleLineOffsets = [23.58f, 186.03f, 349.22f];
            float[] singleLineWidths = [139.24f, 139.24f, 136.99f];

            var multiLeft = 28.0f;
            var multiRight = 18.0f;
            var multiGap = 16.0f;
            var multiLineW = (SubWidthPt - multiLeft - multiRight - multiGap * (multiCols - 1)) / multiCols;

            var recordedIds = new HashSet<string>(StringComparer.Ordinal);
            var rowOffset = 0;
            while (rowOffset < visualRows.Count)
            {
                var showHeading = !drewHeadingOnce || rowOffset > 0;
                var hH = showHeading ? headingBlockH : 0f;
                var availH = SubBottomPt - cursorY - hH - topPadToLine1 - bottomPad + rowStep;
                var maxRowsHere = (int)Math.Floor(availH / rowStep);
                if (maxRowsHere < 1)
                {
                    NextSubPage();
                    continue;
                }

                var rowsHere = Math.Min(visualRows.Count - rowOffset, maxRowsHere);
                var x0 = CurrentSubLeft();
                if (showHeading)
                {
                    var labelHeading = drewHeadingOnce ? $"{heading}（续）" : heading;
                    DrawHeavyText(labelHeading, x0 + 5.04f, cursorY + 10.20f, SKTextAlign.Left, sectionBoldFont);
                    drewHeadingOnce = true;
                }

                var boxTop = cursorY + hH;
                var boxH = topPadToLine1 + (rowsHere - 1) * rowStep + bottomPad;
                canvas!.DrawRect(x0, boxTop, SubWidthPt, boxH, borderPaint);

                var multiBounds = new Dictionary<ParsedExamQuestion, (float Top, float Bottom)>();
                for (var r = 0; r < rowsHere; r++)
                {
                    var entry = visualRows[rowOffset + r];
                    var lineY = boxTop + topPadToLine1 + r * rowStep;
                    var textBaseY = lineY - 2.25f;

                    if (entry.Singles is { Count: > 0 } singlesRow)
                    {
                        for (var c = 0; c < singlesRow.Count; c++)
                        {
                            var q = singlesRow[c];
                            var lx = x0 + singleLabelOffsets[c];
                            var label = $"{q.Id}.";
                            canvas.DrawText(label, lx, textBaseY, SKTextAlign.Left, qNumFont, inkPaint);

                            var labelEnd = lx + qNumFont.MeasureText(label) + 2.5f;
                            var lineStart = Math.Max(x0 + singleLineOffsets[c], labelEnd);
                            var lineEnd = x0 + singleLineOffsets[c] + singleLineWidths[c];
                            canvas.DrawRect(lineStart, lineY, Math.Max(40f, lineEnd - lineStart), 0.75f, blackFill);

                            if (recordedIds.Add(q.Id))
                            {
                                var norm = BuildUsableNormalizedRect(lx, lineY - 20f, lineEnd - lx, rowStep, sheetW, sheetH);
                                collectedBoxes.Add(ToGradingQuestion(q, norm, sheetNo));
                            }
                        }
                    }
                    else if (entry.Multi is { } mq)
                    {
                        var labelStartX = x0 + 5.6f;
                        var firstSlotStart = x0 + multiLeft;
                        if (entry.ShowId)
                        {
                            var label = $"{mq.Id}.";
                            canvas.DrawText(label, labelStartX, textBaseY, SKTextAlign.Left, qNumFont, inkPaint);
                            firstSlotStart = Math.Max(firstSlotStart, labelStartX + qNumFont.MeasureText(label) + 4.0f);
                        }

                        for (var c = 0; c < entry.Slots; c++)
                        {
                            var slotLeft = c == 0 ? firstSlotStart : x0 + multiLeft + c * (multiLineW + multiGap);
                            var slotRight = x0 + multiLeft + c * (multiLineW + multiGap) + multiLineW;
                            canvas.DrawRect(slotLeft, lineY, Math.Max(40f, slotRight - slotLeft), 0.75f, blackFill);
                        }

                        var rTop = lineY - 21f;
                        var rBot = lineY + 7.5f;
                        if (multiBounds.TryGetValue(mq, out var prev))
                            multiBounds[mq] = (Math.Min(prev.Top, rTop), Math.Max(prev.Bottom, rBot));
                        else
                            multiBounds[mq] = (rTop, rBot);
                    }
                }

                foreach (var (mq, (top, bot)) in multiBounds)
                {
                    if (recordedIds.Add(mq.Id))
                    {
                        var norm = BuildUsableNormalizedRect(x0 + 4f, top, SubWidthPt - 8f, Math.Max(rowStep, bot - top), sheetW, sheetH);
                        collectedBoxes.Add(ToGradingQuestion(mq, norm, sheetNo));
                    }
                }

                cursorY = boxTop + boxH + 11.2f;
                rowOffset += rowsHere;
            }
        }

        void DrawFillBlankSection(string heading, IReadOnlyList<ParsedExamQuestion> fills)
        {
            if (fills.Count == 0) return;

            var drewHeadingOnce = false;
            var pureRun = new List<ParsedExamQuestion>();
            foreach (var q in fills)
            {
                if (ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q))
                {
                    if (pureRun.Count > 0)
                    {
                        DrawPureFillBlankRun(heading, pureRun, ref drewHeadingOnce);
                        pureRun.Clear();
                    }
                    // 仅当填空题本身含作图任务时才印出附图，并保持原题序不跳号
                    DrawSubjectiveSection(heading, [q], suppressHeading: drewHeadingOnce);
                    drewHeadingOnce = true;
                }
                else
                {
                    pureRun.Add(q);
                }
            }

            if (pureRun.Count > 0)
                DrawPureFillBlankRun(heading, pureRun, ref drewHeadingOnce);
        }

        float MeasureSubjectiveHeightPt(
            ParsedExamQuestion q,
            out List<(IReadOnlyList<ExamImageRow> Rows, string? Caption)>? preparedBlocks,
            out float scaleAdjust)
        {
            preparedBlocks = null;
            scaleAdjust = 1f;
            var hasDrawing = ExamQuestionFormatHelper.ShouldRenderImagesOnAnswerCard(q);
            var isFill = q.Kind == ParsedQuestionKind.FillBlank;
            var blankCount = GetSubjectiveBlankCount(q);
            var blankCols = blankCount <= 2 ? Math.Max(1, blankCount) : 3;
            var blankRows = blankCount > 0 ? (int)Math.Ceiling(blankCount / (double)blankCols) : 0;

            if (hasDrawing)
            {
                var imgBlocks = q.ContentBlocks?
                    .OfType<ExamImageBlock>()
                    .Where(b => b.Images.Count > 0)
                    .Select(b => ((IReadOnlyList<ParsedExamImage>)b.Images, b.Caption))
                    .ToList();
                var sourceBlocks = imgBlocks is { Count: > 0 }
                    ? imgBlocks
                    : [(q.EffectiveImages, (string?)null)];

                var totalImgs = sourceBlocks.Sum(b => b.Item1.Count);
                var preset = totalImgs == 1 ? ExamImageSizePreset.Large : ExamImageSizePreset.Balanced;
                var availWidthPt = SubWidthPt - 36d;
                preparedBlocks = new List<(IReadOnlyList<ExamImageRow>, string?)>(sourceBlocks.Count);
                var rawH = 0f;
                foreach (var (imgs, caption) in sourceBlocks)
                {
                    var rows = ExamImageLayoutHelper.ArrangeIntoRows(imgs, availWidthPt, preset);
                    if (rows.Count == 0) continue;
                    preparedBlocks.Add((rows, caption));
                    foreach (var row in rows)
                        rawH += (float)row.RowHeightPt + 6f;
                    if (!string.IsNullOrWhiteSpace(caption))
                        rawH += 13f;
                }

                if (preparedBlocks.Count > 0)
                {
                    var maxH = SubBottomPt - SubTopPt - 28f;
                    var footerH = blankRows > 0 ? 18f + blankRows * 26.5f : 18f;
                    var overhead = 28f + footerH;
                    var budget = Math.Max(90f, maxH - overhead);
                    if (rawH > budget) scaleAdjust = budget / rawH;
                    return Math.Min(maxH, Math.Max(130f, overhead + rawH * scaleAdjust));
                }
            }

            if (isFill)
                return 28f + Math.Max(1, blankRows) * 28.5f + 16f;

            // 原版标准解答题每格 141.48 pt（5 题刚好铺满一整个子页 56.89..784.89）
            float baseH = q.Score switch
            {
                <= 3d => 96f,
                <= 6d => 126f,
                <= 9d => 141.48f,
                <= 12d => 162f,
                _ => 185f,
            };
            if (q.SectionTitle.Contains("计算", StringComparison.Ordinal))
                baseH += 12f;
            var subQ = SubQuestionPattern.Matches(q.Stem).Count;
            if (subQ >= 2)
                baseH += Math.Min(2, subQ - 1) * 14f;
            if (blankRows > 0)
            {
                var linesMinH = 38f + blankRows * 27.5f + 20f;
                return Math.Max(baseH * 0.78f, linesMinH);
            }
            return baseH;
        }

        void DrawSubjectiveSection(string heading, IReadOnlyList<ParsedExamQuestion> items, bool suppressHeading = false)
        {
            if (items.Count == 0) return;

            const float headingBlockH = 17.3f;
            var idx = 0;
            var drewHeadingOnce = suppressHeading;

            while (idx < items.Count)
            {
                var firstH = MeasureSubjectiveHeightPt(items[idx], out _, out _);
                var needHeadingH = !drewHeadingOnce ? headingBlockH : 0f;
                if (cursorY + needHeadingH + firstH > SubBottomPt)
                {
                    NextSubPage();
                    needHeadingH = !drewHeadingOnce ? headingBlockH : 0f;
                }

                var x0 = CurrentSubLeft();
                if (!drewHeadingOnce)
                {
                    DrawHeavyText(heading, x0 + 5.04f, cursorY + 10.20f, SKTextAlign.Left, sectionBoldFont);
                    cursorY += headingBlockH;
                    drewHeadingOnce = true;
                }

                var groupStartY = cursorY;
                while (idx < items.Count)
                {
                    var q = items[idx];
                    var qH = MeasureSubjectiveHeightPt(q, out var preparedBlocks, out var scaleAdjust);
                    if (cursorY > groupStartY && cursorY + qH > SubBottomPt)
                        break;
                    if (cursorY == groupStartY && cursorY + qH > SubBottomPt)
                        qH = Math.Max(90f, SubBottomPt - cursorY);

                    // 共享 0.75 pt 边框（与原版 x=43.04 / 636.67, w=509.78 一致）
                    canvas!.DrawRect(x0, cursorY, SubWidthPt, qH, hairlinePaint);
                    canvas.DrawText($"{q.Id}.", x0 + 5.74f, cursorY + 24.5f, SKTextAlign.Left, qNumFont, inkPaint);

                    if (preparedBlocks is { Count: > 0 })
                    {
                        var imgY = cursorY + 24f;
                        foreach (var (rows, caption) in preparedBlocks)
                        {
                            foreach (var row in rows)
                            {
                                var rowW = row.Items.Sum(it => (float)it.WidthPt * scaleAdjust)
                                    + Math.Max(0, row.Items.Count - 1) * ((float)row.GapPt * scaleAdjust);
                                var rowH = (float)row.RowHeightPt * scaleAdjust;
                                var drawX = x0 + Math.Max(14f, (SubWidthPt - rowW) / 2f);
                                foreach (var item in row.Items)
                                {
                                    var dw = (float)item.WidthPt * scaleAdjust;
                                    var dh = (float)item.HeightPt * scaleAdjust;
                                    var yOff = (rowH - dh) / 2f;
                                    using var bmp = SKBitmap.Decode(item.Bytes);
                                    if (bmp is not null)
                                    {
                                        using var skImg = SKImage.FromBitmap(bmp);
                                        canvas.DrawImage(skImg, SKRect.Create(drawX, imgY + yOff, dw, dh),
                                            new SKSamplingOptions(SKCubicResampler.Mitchell));
                                    }
                                    drawX += dw + (float)row.GapPt * scaleAdjust;
                                }
                                imgY += rowH + 6f * scaleAdjust;
                            }
                            if (!string.IsNullOrWhiteSpace(caption))
                            {
                                canvas.DrawText(caption, x0 + SubWidthPt / 2f, imgY + 6f, SKTextAlign.Center, bodySmallFont, bannerPaint);
                                imgY += 13f * scaleAdjust;
                            }
                        }
                    }

                    var blankCount = GetSubjectiveBlankCount(q);
                    if (blankCount > 0)
                    {
                        var blankCols = blankCount <= 2 ? blankCount : 3;
                        var blankRows = (int)Math.Ceiling(blankCount / (double)blankCols);
                        const float bStep = 26.5f;
                        var startLineY = cursorY + qH - 18f - (blankRows - 1) * bStep;
                        DrawCleanBlankRowsInBox(x0, startLineY, blankCount, bStep);
                    }

                    var norm = BuildUsableNormalizedRect(x0, cursorY, SubWidthPt, qH, sheetW, sheetH);
                    collectedBoxes.Add(ToGradingQuestion(q, norm, sheetNo));

                    cursorY += qH;
                    idx++;
                }

                cursorY += 11.2f;
            }
        }

        void DrawChineseEssay(ParsedExamQuestion q, bool drawSectionTitle)
        {
            // 原版语文作文精确参数：22 格/行，内框宽 498.55 pt，单格 22.66×22.66 pt 正方形，行缝 5.24 pt，步距 27.90 pt
            const int colsPerRow = 22;
            const float gridInsetX = 5.62f;
            const float gridW = SubWidthPt - gridInsetX * 2f; // 498.54 pt
            const float cellW = gridW / colsPerRow;           // 22.66 pt
            const float cellH = 22.66f;
            const float rowGap = 5.24f;
            const float rowStep = cellH + rowGap;             // 27.90 pt
            const float headingBlockH = 16.6f;

            var targetChars = ExamQuestionFormatHelper.ExtractEssayTargetChars(q);
            // 22 格/行：800 字 + 66 格（3 行余量）= 880 格（40 行 = 首栏 15 行 + 右栏 25 行），避免第 41 行孤行溢出到次页
            var totalCells = ((Math.Max(targetChars, 600) + 66 + colsPerRow - 1) / colsPerRow) * colsPerRow;
            var totalRows = totalCells / colsPerRow;

            var minStartH = (drawSectionTitle ? headingBlockH : 0f) + 26f + 5 * rowStep + 10f;
            if (cursorY > SubTopPt + 15f && cursorY + minStartH > SubBottomPt)
                NextSubPage();

            var rowsDrawn = 0;
            var recordedFirst = false;

            while (rowsDrawn < totalRows)
            {
                var isFirstChunk = rowsDrawn == 0;
                var secH = isFirstChunk && drawSectionTitle ? headingBlockH : 0f;
                var innerTopPad = isFirstChunk ? 25.83f : 8.0f; // 354.08 - 328.25 = 25.83 pt
                var availH = SubBottomPt - cursorY - secH - innerTopPad - 10f;
                var maxRowsHere = (int)Math.Floor((availH + rowGap) / rowStep);
                if (maxRowsHere < 4)
                {
                    NextSubPage();
                    continue;
                }

                var x0 = CurrentSubLeft();
                if (isFirstChunk && drawSectionTitle)
                {
                    DrawHeavyText("语文作文题", x0 + 5.04f, cursorY + 10.20f, SKTextAlign.Left, sectionBoldFont);
                    cursorY += headingBlockH;
                }

                var chunkRows = Math.Min(totalRows - rowsDrawn, maxRowsHere);
                var gridTotalH = chunkRows * cellH + Math.Max(0, chunkRows - 1) * rowGap;
                var contentBoxH = innerTopPad + gridTotalH + 10f;
                var boxTop = cursorY;
                var outerH = !isFirstChunk ? Math.Max(contentBoxH, SubBottomPt - boxTop) : Math.Max(contentBoxH, Math.Min(455.89f, SubBottomPt - boxTop));

                canvas!.DrawRect(x0, boxTop, SubWidthPt, outerH, borderPaint);
                if (isFirstChunk)
                    canvas.DrawText($"{q.Id}.", x0 + 8.62f, boxTop + 14.60f, SKTextAlign.Left, qNumFont, inkPaint);

                var gridLeft = x0 + gridInsetX;
                var y = boxTop + innerTopPad;
                for (var r = 0; r < chunkRows; r++)
                {
                    var globalRow = rowsDrawn + r;
                    canvas.DrawRect(gridLeft, y, gridW, cellH, hairlinePaint);
                    for (var c = 1; c < colsPerRow; c++)
                    {
                        var vx = gridLeft + c * cellW;
                        canvas.DrawLine(vx, y, vx, y + cellH, hairlinePaint);
                    }

                    // 每 100 字精准标在对应格正下方（小黑三角 + 7.07 pt 数字）
                    var rowStartChar = globalRow * colsPerRow + 1;
                    var rowEndChar = (globalRow + 1) * colsPerRow;
                    var hundredMark = (rowEndChar / 100) * 100;
                    if (hundredMark >= rowStartChar && hundredMark <= rowEndChar)
                    {
                        var cellIdx = hundredMark - rowStartChar;
                        var triX = gridLeft + (cellIdx + 0.5f) * cellW;
                        var triTopY = y + cellH + 0.4f;
                        using var tri = new SKPath();
                        tri.MoveTo(triX, triTopY);
                        tri.LineTo(triX - 2.3f, triTopY + 3.4f);
                        tri.LineTo(triX + 2.3f, triTopY + 3.4f);
                        tri.Close();
                        canvas.DrawPath(tri, blackFill);
                        canvas.DrawText(hundredMark.ToString(CultureInfo.InvariantCulture),
                            triX + 3.0f, y + cellH + 4.9f, SKTextAlign.Left, essayCountFont, inkPaint);
                    }

                    y += rowStep;
                }

                if (!recordedFirst)
                {
                    collectedBoxes.Add(ToGradingQuestion(q, BuildUsableNormalizedRect(x0, boxTop, SubWidthPt, outerH, sheetW, sheetH), sheetNo));
                    recordedFirst = true;
                }

                rowsDrawn += chunkRows;
                cursorY = boxTop + outerH + 11.2f;
                if (rowsDrawn < totalRows)
                    NextSubPage();
            }
        }

        void DrawEnglishEssay(ParsedExamQuestion q, bool drawSectionTitle)
        {
            // 原版英语作文精确参数：外框 h=300.93 pt，10 条 0.75 pt 通栏横线，行距 27.70 pt
            const int lineCount = 10;
            const float topPadToLine1 = 28.07f;
            const float rowStep = 27.70f;
            const float boxH = 300.93f;
            const float headingBlockH = 15.67f;

            if (cursorY + (drawSectionTitle ? headingBlockH : 0f) + boxH > SubBottomPt)
                NextSubPage();

            var x0 = CurrentSubLeft();
            if (drawSectionTitle)
            {
                DrawHeavyText("英语作文题", x0 + 5.04f, cursorY + 8.56f, SKTextAlign.Left, sectionBoldFont);
                cursorY += headingBlockH;
            }

            var boxTop = cursorY;
            canvas!.DrawRect(x0, boxTop, SubWidthPt, boxH, borderPaint);

            for (var li = 0; li < lineCount; li++)
            {
                var lineY = boxTop + topPadToLine1 + li * rowStep;
                if (li == 0)
                {
                    var label = $"{q.Id}.";
                    var labelX = x0 + 11.45f;
                    canvas.DrawText(label, labelX, lineY - 2.24f, SKTextAlign.Left, qNumFont, inkPaint);
                    var startX = Math.Max(x0 + 22.09f, labelX + qNumFont.MeasureText(label) + 2.5f);
                    canvas.DrawRect(startX, lineY, x0 + 495.94f - startX, 0.75f, blackFill);
                }
                else
                {
                    canvas.DrawRect(x0 + 11.61f, lineY, 482.84f, 0.75f, blackFill);
                }
            }

            collectedBoxes.Add(ToGradingQuestion(q, BuildUsableNormalizedRect(x0, boxTop, SubWidthPt, boxH, sheetW, sheetH), sheetNo));
            cursorY = boxTop + boxH + 11.2f;
        }

        void DrawForbiddenZone(float x0, float yTop, float boxW, float boxH)
        {
            canvas!.DrawRect(x0, yTop, boxW, boxH, forbiddenFillPaint);
            canvas.DrawRect(x0, yTop, boxW, boxH, borderPaint);

            // 顶部居中粗边空心定位方框：原版 28.45×27.70 pt，线宽约 5.6 pt，y=yTop+3.4 pt
            const float sqW = 28.45f;
            const float sqH = 27.70f;
            canvas.DrawRect(x0 + (boxW - sqW) / 2f, yTop + 3.4f, sqW, sqH, thickSquarePaint);

            // 居中两行提示语：原版 28.29 pt SimSun，行步距 31.4 pt
            var midBaseY = yTop + boxH * 0.488f;
            canvas.DrawText("请勿在此区域作答或", x0 + boxW / 2f, midBaseY, SKTextAlign.Center, forbiddenFont, inkPaint);
            canvas.DrawText("者做任何标记", x0 + boxW / 2f, midBaseY + 31.44f, SKTextAlign.Center, forbiddenFont, inkPaint);
        }

        // 启动第 1 张纸并绘制 1:1 智学网第 1 子页卷头
        StartNewSheet();
        DrawSubPage1Header();

        // 1) 顶部客观题（单选 / 多选）与判断题集中涂卡区（标准智学网网阅卡规范）
        var singles = paper.Questions.Where(q => q.Kind == ParsedQuestionKind.SingleChoice).ToList();
        var multiples = paper.Questions.Where(q => q.Kind == ParsedQuestionKind.MultipleChoice).ToList();
        var judgments = paper.Questions.Where(ExamQuestionFormatHelper.IsJudgmentQuestion).ToList();

        if (cfg.SplitSingleAndMultipleChoice)
        {
            if (singles.Count > 0) DrawObjectiveSection($"单选题({FormatIdRange(singles)})", singles);
            if (multiples.Count > 0) DrawObjectiveSection($"多选题({FormatIdRange(multiples)})", multiples);
        }
        else
        {
            var allChoices = paper.Questions
                .Where(q => q.Kind is ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
                .ToList();
            if (allChoices.Count > 0)
            {
                var parts = new List<string>();
                if (singles.Count > 0) parts.Add($"{FormatIdRange(singles)}为单选题");
                if (multiples.Count > 0) parts.Add($"{FormatIdRange(multiples)}为多选题");
                var heading = parts.Count > 0 ? $"客观题({string.Join(";", parts)})" : "客观题";
                DrawObjectiveSection(heading, allChoices);
            }
        }

        if (judgments.Count > 0)
            DrawObjectiveSection($"判断题({FormatIdRange(judgments)})", judgments, isJudgment: true);

        // 2) 其余全部非选择题严格保留原卷大题顺序与原大题名（如 填空题 → 作图题 → 实验题 → 计算题 → 综合题 → 作文题），
        //    避免实验/综合题被强行提前到填空区，也避免作图题被误标为“解答题”或遗漏任何题目。
        static (int KindCode, string Heading) ClassifyNonObjective(ParsedExamQuestion q)
        {
            if (ExamQuestionFormatHelper.IsEnglishEssayQuestion(q))
                return (3, "英语作文题");
            if (ExamQuestionFormatHelper.IsEssayQuestion(q))
                return (2, "语文作文题");
            if (ExamQuestionFormatHelper.IsTrueFillBlankQuestion(q))
                return (1, ExamQuestionFormatHelper.NormalizeCardSectionHeading(q.SectionTitle, "填空题"));
            var fallback = ExamQuestionFormatHelper.IsDrawingSection(q.SectionTitle) ? "作图题" : "解答题";
            return (0, ExamQuestionFormatHelper.NormalizeCardSectionHeading(q.SectionTitle, fallback));
        }

        var remaining = paper.Questions
            .Where(q => q.Kind is not (ParsedQuestionKind.SingleChoice or ParsedQuestionKind.MultipleChoice)
                        && !ExamQuestionFormatHelper.IsJudgmentQuestion(q))
            .ToList();

        var drewChineseEssayHeading = false;
        var drewEnglishEssayHeading = false;
        var remIdx = 0;
        while (remIdx < remaining.Count)
        {
            var bucket = ClassifyNonObjective(remaining[remIdx]);
            var group = new List<ParsedExamQuestion> { remaining[remIdx] };
            remIdx++;
            while (remIdx < remaining.Count && ClassifyNonObjective(remaining[remIdx]) == bucket)
            {
                group.Add(remaining[remIdx]);
                remIdx++;
            }

            switch (bucket.KindCode)
            {
                case 1:
                    DrawFillBlankSection(bucket.Heading, group);
                    break;
                case 2:
                    foreach (var eq in group)
                    {
                        DrawChineseEssay(eq, drawSectionTitle: !drewChineseEssayHeading);
                        drewChineseEssayHeading = true;
                    }
                    break;
                case 3:
                    foreach (var eq in group)
                    {
                        DrawEnglishEssay(eq, drawSectionTitle: !drewEnglishEssayHeading);
                        drewEnglishEssayHeading = true;
                    }
                    break;
                default:
                    DrawSubjectiveSection(bucket.Heading, group);
                    break;
            }
        }

        // 禁止作答区（与原版一致：空右栏占 432.68 pt，或在当前栏余白 >= 180 pt 时填充）
        if (cfg.EnableForbiddenZone)
        {
            if (isTwoCol && subSlot == 0 && !rightSubPageTouched)
            {
                DrawForbiddenZone(SubLeft1Pt, SubTopPt, SubWidthPt, 432.68f);
            }
            else if (SubBottomPt - cursorY >= 180f)
            {
                var fH = Math.Min(SubBottomPt - cursorY - 6f, 432.68f);
                DrawForbiddenZone(CurrentSubLeft(), cursorY + 4f, SubWidthPt, fH);
            }
        }

        if (recorder is not null)
        {
            pictures.Add(recorder.EndRecording());
            recorder.Dispose();
        }

        return (pictures, collectedBoxes.OrderBy(q => ParseNumericId(q.Id)).ToArray(), totalSubPagesUsed, examIdRect);
    }

    private static void DrawTitleWrapped(
        SKCanvas canvas, string title, float centerX, float firstBaseY, float maxW, SKFont font, SKPaint paint)
    {
        var lines = ExamPaperPdfRenderer.WrapText(title, font, maxW);
        if (lines.Count <= 1)
        {
            canvas.DrawText(title, centerX, firstBaseY, SKTextAlign.Center, font, paint);
            return;
        }
        var y = firstBaseY - 4f;
        foreach (var line in lines.Take(2))
        {
            canvas.DrawText(line, centerX, y, SKTextAlign.Center, font, paint);
            y += font.Size * 1.24f;
        }
    }

    private static void DrawSheetRegistrationMarks(
        SKCanvas canvas, ZhixueCardLayout layout, float sheetW, SKPaint blackFill)
    {
        // 原版精确坐标（pt）
        const float leftX = 17.22f;
        var rightCornerX = sheetW - 17.22f - 14.22f; // 1156.56 (原版 1157.31)
        const float sqW = 14.22f;
        const float sqH = 13.85f;
        const float topY = 30.70f;
        const float botY = 794.62f;

        // 四角实心黑方定位块
        canvas.DrawRect(leftX, topY, sqW, sqH, blackFill);
        canvas.DrawRect(rightCornerX, topY, sqW, sqH, blackFill);
        canvas.DrawRect(leftX, botY, sqW, sqH, blackFill);
        canvas.DrawRect(rightCornerX, botY, sqW, sqH, blackFill);

        // 5 组精确 y 坐标：139.98, 279.97, 419.95, 559.94, 699.92 pt
        float[] barYs = [139.98f, 279.97f, 419.95f, 559.94f, 699.92f];
        foreach (var y in barYs)
        {
            // 左外缘竖条 (5.24 × 14.22 pt)
            canvas.DrawRect(leftX, y, 5.24f, 14.22f, blackFill);
            // 右外缘横条 (14.22 × 5.62 pt)
            canvas.DrawRect(rightCornerX, y, 14.22f, 5.62f, blackFill);
            // 双栏中缝横条 (x=586.89, 14.22 × 5.62 pt)
            if (layout == ZhixueCardLayout.TwoColumnB4)
                canvas.DrawRect(586.89f, y, 14.22f, 5.62f, blackFill);
        }
    }

    private static void DrawSheetSubPageFooters(
        SKCanvas canvas,
        ZhixueCardLayout layout,
        int sheetIndex,
        int subsPerSheet,
        int totalSubPages,
        SKFont footerFont,
        SKPaint inkFill,
        SKPaint boxStroke,
        SKPaint diagStroke)
    {
        // 原版精确坐标：第 1 栏方块 x=198.37/219.33/240.29，文字 x=263.11，y=794.99，baseY=820.5 pt
        // 同一张物理纸的左右两栏共享纸张编号（sheetNo = 1 -> [⧄][⧄][■], 2 -> [⧄][■][⧄]）
        var sheetCode = (sheetIndex + 1) % 8;
        if (sheetCode == 0) sheetCode = 1;

        for (var s = 0; s < subsPerSheet; s++)
        {
            var subLeft = (layout == ZhixueCardLayout.TwoColumnB4 && s == 1) ? SubLeft1Pt : SubLeft0Pt;
            var startX = subLeft + 155.33f; // 43.04 + 155.33 = 198.37; 636.67 + 155.33 = 792.00
            const float boxY = 795.00f;
            const float boxSz = 12.73f;
            const float stepX = 21.00f;

            for (var bit = 0; bit < 3; bit++)
            {
                var bx = startX + bit * stepX;
                var isSet = ((sheetCode >> (2 - bit)) & 1) == 1;
                if (isSet)
                {
                    canvas.DrawRect(bx, boxY, boxSz, boxSz, inkFill);
                }
                else
                {
                    canvas.DrawRect(bx, boxY, boxSz, boxSz, boxStroke);
                    canvas.DrawLine(bx, boxY, bx + boxSz, boxY + boxSz, diagStroke);
                }
            }

            var subPageNo = sheetIndex * subsPerSheet + s + 1;
            canvas.DrawText($"第{subPageNo}页  共{totalSubPages}页",
                subLeft + 220.07f, 820.45f, SKTextAlign.Left, footerFont, inkFill);
        }
    }

    /// <summary>纯本地确定性 QR 矩阵矢量绘制（标准三定位图形 + 校正图形 + 时序线 + 哈希模块，零联网）。</summary>
    private static void DrawLocalQrGraphic(
        SKCanvas canvas, float x, float y, float size, string seedText, int modules, SKPaint blackFill)
    {
        var cell = size / modules;
        var grid = new bool[modules, modules];

        void StampFinder(int r0, int c0)
        {
            for (var r = 0; r < 7; r++)
            {
                for (var c = 0; c < 7; c++)
                {
                    var onBorder = r == 0 || r == 6 || c == 0 || c == 6;
                    var inCenter = r is >= 2 and <= 4 && c is >= 2 and <= 4;
                    grid[r0 + r, c0 + c] = onBorder || inCenter;
                }
            }
        }

        bool InFinderZone(int r, int c) =>
            (r < 8 && c < 8) || (r < 8 && c >= modules - 8) || (r >= modules - 8 && c < 8);

        StampFinder(0, 0);
        StampFinder(0, modules - 7);
        StampFinder(modules - 7, 0);

        // 版本 >= 2 时绘制右下角 5×5 对齐图形，视觉更贴近真实二维码
        var hasAlign = modules >= 25;
        var alignCenter = modules - 7;
        bool InAlignZone(int r, int c) =>
            hasAlign && Math.Abs(r - alignCenter) <= 2 && Math.Abs(c - alignCenter) <= 2;
        if (hasAlign)
        {
            for (var dr = -2; dr <= 2; dr++)
                for (var dc = -2; dc <= 2; dc++)
                    grid[alignCenter + dr, alignCenter + dc] = Math.Abs(dr) == 2 || Math.Abs(dc) == 2 || (dr == 0 && dc == 0);
        }

        for (var i = 8; i < modules - 8; i++)
        {
            grid[6, i] = i % 2 == 0;
            grid[i, 6] = i % 2 == 0;
        }

        uint hash = 2166136261u;
        foreach (var ch in seedText)
            hash = (hash ^ ch) * 16777619u;

        for (var r = 0; r < modules; r++)
        {
            for (var c = 0; c < modules; c++)
            {
                if (InFinderZone(r, c) || InAlignZone(r, c) || r == 6 || c == 6) continue;
                hash ^= hash << 13;
                hash ^= hash >> 17;
                hash ^= hash << 5;
                grid[r, c] = (hash & 1u) == 1u;
            }
        }

        for (var r = 0; r < modules; r++)
        {
            for (var c = 0; c < modules; c++)
            {
                if (grid[r, c])
                    canvas.DrawRect(x + c * cell, y + r * cell, cell + 0.08f, cell + 0.08f, blackFill);
            }
        }
    }

    private static SKTypeface ResolveSimSunTypeface() => ExamPaperPdfRenderer.ResolveBodyTypeface();

    private static SKTypeface ResolveBoldCjkTypeface(SKTypeface fallback) =>
        ExamPaperPdfRenderer.ResolveBoldTypeface(fallback);

    private static SKTypeface ResolveTimesTypeface(SKTypeface fallback)
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["Times New Roman", "SimSun"]
            : OperatingSystem.IsMacOS()
                ? ["Times New Roman", "Times", "Songti SC"]
                : ["Liberation Serif", "DejaVu Serif", "Noto Serif CJK SC"];
        foreach (var name in candidates)
        {
            var tf = SKTypeface.FromFamilyName(name);
            if (tf is not null) return tf;
        }
        return fallback;
    }

    private static string FormatIdRange(IReadOnlyList<ParsedExamQuestion> items)
    {
        if (items.Count == 0) return string.Empty;
        if (items.Count == 1) return items[0].Id;
        return $"{items[0].Id}~{items[^1].Id}";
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

    private static NormalizedRect BuildUsableNormalizedRect(
        float x, float y, float w, float h, float sheetW, float sheetH)
    {
        const double minNorm = 0.024d;
        var nw = Math.Max(w / (double)sheetW, minNorm);
        var nh = Math.Max(h / (double)sheetH, minNorm);
        var cx = (x + w / 2d) / sheetW;
        var cy = (y + h / 2d) / sheetH;
        var nx = Math.Clamp(cx - nw / 2d, 0d, Math.Max(0d, 1d - nw));
        var ny = Math.Clamp(cy - nh / 2d, 0d, Math.Max(0d, 1d - nh));
        return new NormalizedRect(nx, ny, nw, nh).Clamp();
    }

    private static int ParseNumericId(string id) => int.TryParse(id, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
