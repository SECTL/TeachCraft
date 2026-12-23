using System.Globalization;
using SkiaSharp;

namespace Homework.Core.Reporting;

/// <summary>小分表二维分页计划：先按列切题，再按行切学生。</summary>
public sealed record ScoreSheetPagePlan(
    int PageNumber,
    int TotalPages,
    int StartCol,
    int ColCount,
    int StartRow,
    int RowCount);

/// <summary>
/// 独立小分表渲染器（对齐图 4）：
/// - 斜线三分区表头（姓名 / 题号 / 正确率或得分）；
/// - 顶部重复「平均正确率」「错误人数」汇总行；
/// - 错题浅黄底高亮 + 红叉（或得分模式）；
/// - 题目或学生较多时自动二维分页并标注 (当前页/总页数)，不靠缩小字号硬塞。
/// </summary>
public static class ScoreSheetRenderer
{
    public const int PortraitMaxQuestionCols = 9;
    public const int LandscapeMaxQuestionCols = 14;

    public static IReadOnlyList<ScoreSheetPagePlan> PlanPagination(
        ScoreSheetData sheet,
        ReportOrientation orientation,
        int? maxColsOverride = null,
        int? maxRowsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var maxCols = maxColsOverride ?? (orientation == ReportOrientation.Landscape ? LandscapeMaxQuestionCols : PortraitMaxQuestionCols);
        var maxRows = maxRowsOverride ?? (orientation == ReportOrientation.Landscape ? 20 : 32);
        maxCols = Math.Max(1, maxCols);
        maxRows = Math.Max(1, maxRows);

        var colChunks = new List<(int Start, int Count)>();
        if (sheet.Questions.Count == 0)
        {
            colChunks.Add((0, 0));
        }
        else
        {
            for (var c = 0; c < sheet.Questions.Count; c += maxCols)
                colChunks.Add((c, Math.Min(maxCols, sheet.Questions.Count - c)));
        }

        var rowChunks = new List<(int Start, int Count)>();
        if (sheet.Rows.Count == 0)
        {
            rowChunks.Add((0, 0));
        }
        else
        {
            for (var r = 0; r < sheet.Rows.Count; r += maxRows)
                rowChunks.Add((r, Math.Min(maxRows, sheet.Rows.Count - r)));
        }

        var total = colChunks.Count * rowChunks.Count;
        var plans = new List<ScoreSheetPagePlan>(total);
        var pageNo = 1;
        foreach (var rc in rowChunks)
        {
            foreach (var cc in colChunks)
            {
                plans.Add(new ScoreSheetPagePlan(pageNo++, total, cc.Start, cc.Count, rc.Start, rc.Count));
            }
        }
        return plans;
    }

    public static IReadOnlyList<SKBitmap> RenderPages(
        ScoreSheetData sheet,
        HomeworkReportOptions? options = null,
        float renderScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var opts = options ?? HomeworkReportOptions.Default;
        var s = Math.Clamp(renderScale, 0.25f, 1.5f);
        var (pageW, pageH) = HomeworkReportCanvasHelpers.GetCanvasSize(opts.ScoreSheetOrientation, s);
        var margin = HomeworkReportCanvasHelpers.PageMargin * s;
        var contentW = pageW - margin * 2f;
        var footerReserve = HomeworkReportCanvasHelpers.FooterReserve * s;

        var headerH = 92f * s;
        var summaryRowH = 48f * s;
        var studentRowH = 50f * s;
        var titleBlockH = 62f * s;
        var usableTableH = pageH - margin - footerReserve - titleBlockH - headerH - summaryRowH * 2f - 16f * s;
        var maxRowsPerPage = Math.Max(6, (int)Math.Floor(usableTableH / studentRowH));

        var plans = PlanPagination(sheet, opts.ScoreSheetOrientation, maxRowsOverride: maxRowsPerPage);
        using var typeface = HomeworkReportCanvasHelpers.ResolveTypeface();

        var bitmaps = new List<SKBitmap>(plans.Count);
        try
        {
            foreach (var plan in plans)
            {
                var bmp = HomeworkReportCanvasHelpers.CreateWhiteBitmap(pageW, pageH);
                using var canvas = new SKCanvas(bmp);

                DrawTitleBar(canvas, margin, margin, contentW, sheet, plan, typeface, s);
                DrawTablePage(
                    canvas, margin, margin + titleBlockH, contentW,
                    headerH, summaryRowH, studentRowH,
                    sheet, plan, opts.ScoreSheetCellMode, typeface, s);

                var modeNote = HomeworkReportText.CellModeLabel(opts.ScoreSheetCellMode);
                HomeworkReportCanvasHelpers.DrawFooter(
                    canvas, pageW, pageH, margin,
                    $"知微 · 辑册小分表（{modeNote}）", plan.PageNumber, plan.TotalPages, typeface, s);

                bitmaps.Add(bmp);
            }
        }
        catch
        {
            foreach (var bmp in bitmaps) bmp.Dispose();
            throw;
        }

        return bitmaps;
    }

    private static void DrawTitleBar(
        SKCanvas canvas, float x, float y, float width,
        ScoreSheetData sheet, ScoreSheetPagePlan plan, SKTypeface typeface, float s)
    {
        using var titleFont = new SKFont(typeface, 30f * s) { Embolden = true };
        using var subFont = new SKFont(typeface, 20f * s);
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };

        var titleText = $"{sheet.Title}（{plan.PageNumber}/{plan.TotalPages}）";
        canvas.DrawText(HomeworkReportCanvasHelpers.EllipsizeText(titleText, titleFont, width * 0.72f),
            x, y + 36f * s, titleFont, darkPaint);

        var rightText = sheet.ClassLabel;
        var rw = subFont.MeasureText(rightText);
        canvas.DrawText(rightText, x + width - rw, y + 34f * s, subFont, mutedPaint);
    }

    private static void DrawTablePage(
        SKCanvas canvas, float x, float y, float width,
        float headerH, float summaryRowH, float studentRowH,
        ScoreSheetData sheet, ScoreSheetPagePlan plan, ScoreSheetCellMode cellMode,
        SKTypeface typeface, float s)
    {
        var showScoreSummary = cellMode == ScoreSheetCellMode.Score;
        var frozenGap = 16f * s;
        var nameColW = 148f * s;
        var statColW = 114f * s;
        var frozenW = nameColW + statColW;

        var rightX = x + frozenW + frozenGap;
        var rightW = Math.Max(120f * s, width - frozenW - frozenGap);
        var maxColsOnPage = plan.ColCount > 0 ? plan.ColCount : 1;
        var qColW = Math.Min(185f * s, rightW / maxColsOnPage);
        var rightTableW = plan.ColCount > 0 ? qColW * plan.ColCount : rightW;

        using var hdrBg = new SKPaint { Color = HomeworkReportCanvasHelpers.HeaderIndigo, IsAntialias = true };
        using var sum1Bg = new SKPaint { Color = HomeworkReportCanvasHelpers.SummaryRow1Tint, IsAntialias = true };
        using var sum2Bg = new SKPaint { Color = HomeworkReportCanvasHelpers.SummaryRow2Tint, IsAntialias = true };
        using var altBg = new SKPaint { Color = HomeworkReportCanvasHelpers.RowAltTint, IsAntialias = true };
        using var wrongBg = new SKPaint { Color = HomeworkReportCanvasHelpers.WrongCellBg, IsAntialias = true };
        using var partialBg = new SKPaint { Color = HomeworkReportCanvasHelpers.PartialCellBg, IsAntialias = true };
        using var border = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, 1.2f * s), IsAntialias = true };
        using var whiteFont = new SKFont(typeface, 20f * s) { Embolden = true };
        using var bodyFont = new SKFont(typeface, 19.5f * s);
        using var symFont = new SKFont(typeface, 23f * s) { Embolden = true };
        using var compactFont = new SKFont(typeface, 16.5f * s);
        using var whitePaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var softPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkSoft, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        using var redPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.AlertRed, IsAntialias = true };
        using var amberPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.AlertAmber, IsAntialias = true };

        // ---- 左冻结列斜线表头 ----
        HomeworkReportCanvasHelpers.DrawDiagonalHeaderCell(
            canvas,
            new SKRect(x, y, x + frozenW, y + headerH),
            "姓名", "题号", showScoreSummary ? "得分" : (sheet.UsesScoreRate ? "得分率" : "正确率"),
            typeface, s);

        // ---- 右题号表头 ----
        canvas.DrawRect(new SKRect(rightX, y, rightX + rightTableW, y + headerH), hdrBg);
        for (var ci = 0; ci < plan.ColCount; ci++)
        {
            var col = sheet.Questions[plan.StartCol + ci];
            var cx = rightX + ci * qColW;
            if (ci > 0)
            {
                using var vLine = new SKPaint { Color = SKColors.White.WithAlpha(65), StrokeWidth = Math.Max(1f, 1f * s) };
                canvas.DrawLine(cx, y + 6f * s, cx, y + headerH - 6f * s, vLine);
            }
            var lbl = HomeworkReportCanvasHelpers.EllipsizeText(col.DisplayLabel, whiteFont, qColW - 10f * s);
            var lw = whiteFont.MeasureText(lbl);
            canvas.DrawText(lbl, cx + (qColW - lw) / 2f, y + (showScoreSummary && col.MaxScore > 0d ? 38f * s : 49f * s), whiteFont, whitePaint);
            if (showScoreSummary && col.MaxScore > 0d)
            {
                using var maxF = new SKFont(typeface, 14.5f * s);
                var mt = $"({col.MaxScore:0.##}分)";
                canvas.DrawText(mt, cx + (qColW - maxF.MeasureText(mt)) / 2f, y + 64f * s, maxF, whitePaint);
            }
        }

        var rowY = y + headerH;

        // ---- 汇总行 1：平均正确率 / 平均得分 ----
        canvas.DrawRect(new SKRect(x, rowY, x + frozenW, rowY + summaryRowH), sum1Bg);
        canvas.DrawRect(new SKRect(rightX, rowY, rightX + rightTableW, rowY + summaryRowH), sum1Bg);
        var avgLabel = showScoreSummary ? "平均得分" : (sheet.UsesScoreRate ? "平均得分率" : "平均正确率");
        DrawCenteredCellText(canvas, x, rowY, nameColW, summaryRowH, avgLabel, bodyFont, darkPaint);
        var classVal = showScoreSummary
            ? $"{sheet.ClassAverageScore:0.#}"
            : HomeworkReportCanvasHelpers.FormatPercent(sheet.ClassAverageRate);
        DrawCenteredCellText(canvas, x + nameColW, rowY, statColW, summaryRowH, classVal, bodyFont, darkPaint);

        for (var ci = 0; ci < plan.ColCount; ci++)
        {
            var col = sheet.Questions[plan.StartCol + ci];
            var txt = showScoreSummary ? $"{col.AverageScore:0.#}" : HomeworkReportCanvasHelpers.FormatPercent(col.AverageRate);
            DrawCenteredCellText(canvas, rightX + ci * qColW, rowY, qColW, summaryRowH, txt, bodyFont, darkPaint);
        }
        rowY += summaryRowH;

        // ---- 汇总行 2：错误人数 ----
        canvas.DrawRect(new SKRect(x, rowY, x + frozenW, rowY + summaryRowH), sum2Bg);
        canvas.DrawRect(new SKRect(rightX, rowY, rightX + rightTableW, rowY + summaryRowH), sum2Bg);
        DrawCenteredCellText(canvas, x, rowY, nameColW, summaryRowH, "错误人数", bodyFont, darkPaint);
        DrawCenteredCellText(canvas, x + nameColW, rowY, statColW, summaryRowH, "-", bodyFont, mutedPaint);

        for (var ci = 0; ci < plan.ColCount; ci++)
        {
            var col = sheet.Questions[plan.StartCol + ci];
            DrawCenteredCellText(canvas, rightX + ci * qColW, rowY, qColW, summaryRowH,
                col.WrongCount.ToString(CultureInfo.InvariantCulture), bodyFont,
                col.WrongCount > 0 ? softPaint : mutedPaint);
        }
        rowY += summaryRowH;

        // ---- 学生明细行 ----
        var dataStartY = rowY;
        for (var ri = 0; ri < plan.RowCount; ri++)
        {
            var row = sheet.Rows[plan.StartRow + ri];
            if (ri % 2 == 1)
            {
                canvas.DrawRect(new SKRect(x, rowY, x + frozenW, rowY + studentRowH), altBg);
                canvas.DrawRect(new SKRect(rightX, rowY, rightX + rightTableW, rowY + studentRowH), altBg);
            }

            var displayName = HomeworkReportCanvasHelpers.EllipsizeText(row.DisplayName, bodyFont, nameColW - 14f * s);
            DrawCenteredCellText(canvas, x, rowY, nameColW, studentRowH, displayName, bodyFont,
                row.IsSubmitted ? darkPaint : mutedPaint);

            var statText = !row.IsSubmitted
                ? "未提交"
                : showScoreSummary
                    ? $"{row.TotalEarnedScore:0.##}"
                    : HomeworkReportCanvasHelpers.FormatPercent(Math.Max(0d, row.PersonalRate));
            DrawCenteredCellText(canvas, x + nameColW, rowY, statColW, studentRowH, statText, bodyFont,
                row.IsSubmitted ? darkPaint : mutedPaint);

            if (row.IsSubmitted)
            {
                for (var ci = 0; ci < plan.ColCount; ci++)
                {
                    var qIdx = plan.StartCol + ci;
                    if (qIdx >= row.Cells.Count) continue;
                    var cell = row.Cells[qIdx];
                    var cx = rightX + ci * qColW;
                    var cellRect = new SKRect(cx, rowY, cx + qColW, rowY + studentRowH);

                    if (cell.Kind == ScoreSheetCellKind.Incorrect || cell.Kind == ScoreSheetCellKind.Blank)
                        canvas.DrawRect(cellRect, wrongBg);
                    else if (cell.Kind == ScoreSheetCellKind.Partial)
                        canvas.DrawRect(cellRect, partialBg);

                    switch (cellMode)
                    {
                        case ScoreSheetCellMode.Score:
                            var scoreStr = cell.Kind == ScoreSheetCellKind.NotApplicable ? "—" : $"{cell.EarnedScore:0.##}";
                            DrawCenteredCellText(canvas, cx, rowY, qColW, studentRowH, scoreStr, bodyFont,
                                cell.Kind is ScoreSheetCellKind.Incorrect or ScoreSheetCellKind.Blank ? redPaint
                                : cell.Kind == ScoreSheetCellKind.Partial ? amberPaint
                                : cell.Kind == ScoreSheetCellKind.NotApplicable ? mutedPaint : darkPaint);
                            break;

                        case ScoreSheetCellMode.SymbolAndScore:
                            if (cell.Kind == ScoreSheetCellKind.Correct)
                            {
                                var scorePart = $"{cell.EarnedScore:0.##}";
                                var sw = compactFont.MeasureText(scorePart);
                                var iconSz = 14f * s;
                                var gap = 5f * s;
                                var startX = cx + (qColW - (iconSz + gap + sw)) / 2f;
                                HomeworkReportCanvasHelpers.DrawVectorCheck(
                                    canvas, startX + iconSz / 2f, rowY + studentRowH / 2f,
                                    iconSz, HomeworkReportCanvasHelpers.InkDark, 2.1f * s);
                                canvas.DrawText(scorePart, startX + iconSz + gap,
                                    rowY + studentRowH * 0.5f + compactFont.Size * 0.34f, compactFont, darkPaint);
                            }
                            else if (cell.Kind == ScoreSheetCellKind.Incorrect)
                            {
                                var scorePart = $"{cell.EarnedScore:0.##}";
                                var sw = compactFont.MeasureText(scorePart);
                                var iconSz = 13f * s;
                                var gap = 5f * s;
                                var startX = cx + (qColW - (iconSz + gap + sw)) / 2f;
                                HomeworkReportCanvasHelpers.DrawVectorCross(
                                    canvas, startX + iconSz / 2f, rowY + studentRowH / 2f,
                                    iconSz, HomeworkReportCanvasHelpers.AlertRed, 2.1f * s);
                                canvas.DrawText(scorePart, startX + iconSz + gap,
                                    rowY + studentRowH * 0.5f + compactFont.Size * 0.34f, compactFont, redPaint);
                            }
                            else
                            {
                                var combined = cell.Kind switch
                                {
                                    ScoreSheetCellKind.Partial => $"½ {cell.EarnedScore:0.##}",
                                    ScoreSheetCellKind.Blank => "空 0",
                                    ScoreSheetCellKind.Unreadable => "?",
                                    _ => "—",
                                };
                                DrawCenteredCellText(canvas, cx, rowY, qColW, studentRowH, combined, compactFont,
                                    cell.Kind == ScoreSheetCellKind.Blank ? redPaint
                                    : cell.Kind == ScoreSheetCellKind.Partial ? amberPaint
                                    : mutedPaint);
                            }
                            break;

                        default:
                            if (cell.Kind == ScoreSheetCellKind.Correct)
                            {
                                HomeworkReportCanvasHelpers.DrawVectorCheck(
                                    canvas, cx + qColW / 2f, rowY + studentRowH / 2f,
                                    18f * s, HomeworkReportCanvasHelpers.InkDark, 2.5f * s);
                            }
                            else if (cell.Kind == ScoreSheetCellKind.Incorrect)
                            {
                                HomeworkReportCanvasHelpers.DrawVectorCross(
                                    canvas, cx + qColW / 2f, rowY + studentRowH / 2f,
                                    16f * s, HomeworkReportCanvasHelpers.AlertRed, 2.6f * s);
                            }
                            else
                            {
                                var sym = cell.Kind switch
                                {
                                    ScoreSheetCellKind.Partial => "½",
                                    ScoreSheetCellKind.Blank => "空",
                                    ScoreSheetCellKind.Unreadable => "?",
                                    _ => "",
                                };
                                if (sym.Length > 0)
                                {
                                    DrawCenteredCellText(canvas, cx, rowY, qColW, studentRowH, sym,
                                        cell.Kind == ScoreSheetCellKind.Blank ? compactFont : symFont,
                                        cell.Kind == ScoreSheetCellKind.Partial ? amberPaint : mutedPaint);
                                }
                            }
                            break;
                    }
                }
            }

            rowY += studentRowH;
        }

        var bottomY = rowY;

        // ---- 清晰网格线 ----
        canvas.DrawRect(new SKRect(x, y + headerH, x + frozenW, bottomY), border);
        canvas.DrawLine(x + nameColW, y + headerH, x + nameColW, bottomY, border);
        canvas.DrawRect(new SKRect(rightX, y + headerH, rightX + rightTableW, bottomY), border);
        for (var ci = 1; ci < plan.ColCount; ci++)
            canvas.DrawLine(rightX + ci * qColW, y + headerH, rightX + ci * qColW, bottomY, border);

        canvas.DrawLine(x, y + headerH + summaryRowH, x + frozenW, y + headerH + summaryRowH, border);
        canvas.DrawLine(rightX, y + headerH + summaryRowH, rightX + rightTableW, y + headerH + summaryRowH, border);
        canvas.DrawLine(x, dataStartY, x + frozenW, dataStartY, border);
        canvas.DrawLine(rightX, dataStartY, rightX + rightTableW, dataStartY, border);

        for (var ri = 1; ri < plan.RowCount; ri++)
        {
            var ly = dataStartY + ri * studentRowH;
            canvas.DrawLine(x, ly, x + frozenW, ly, border);
            canvas.DrawLine(rightX, ly, rightX + rightTableW, ly, border);
        }
    }

    private static void DrawCenteredCellText(
        SKCanvas canvas, float x, float y, float w, float h, string text, SKFont font, SKPaint paint)
    {
        var tw = font.MeasureText(text);
        canvas.DrawText(text, x + (w - tw) / 2f, y + h * 0.5f + font.Size * 0.34f, font, paint);
    }
}
