using SkiaSharp;

namespace Homework.Core.Reporting;

/// <summary>
/// 作文讲义渲染器（对齐图 1–2）：
/// 1. 基础概况（满分/均分/高分/低分 + 总人数/提交人数/提交率）
/// 2. 学生分层占比（甜甜圈图 + 图例 + 档位/人数/名单表，0 人档隐藏）
/// 3. 主文体评分标准得分情况（5 维平均分 + 水平堆叠条 + 等级区间与占比 + A+/D 名单）
/// 4. 班级作文精彩描写（姓名 + 原文 + 评语）
/// 5. 学生成绩（每块 10 人横向卡片表，防列挤窄与半行截断）
/// </summary>
public static class EssayHandoutRenderer
{
    private abstract record Block(float Height);
    private sealed record TopBarBlock(string Title, string ClassLabel, float Height) : Block(Height);
    private sealed record OverviewCardsBlock(EssayHandoutData Data, float Height) : Block(Height);
    private sealed record TierDonutBlock(EssayHandoutData Data, IReadOnlyList<IReadOnlyList<string>> WrappedNames, IReadOnlyList<float> RowHeights, float Height) : Block(Height);
    private sealed record SectionTitleBlock(string Title, string? Subtitle, float Height) : Block(Height);
    private sealed record DimensionHeaderBlock(float Height) : Block(Height);
    private sealed record DimensionRowBlock(
        EssayDimensionStat Stat,
        IReadOnlyList<string> APlusLines,
        IReadOnlyList<string> DLines,
        float Height) : Block(Height);
    private sealed record HighlightHeaderBlock(float Height) : Block(Height);
    private sealed record HighlightRowBlock(
        EssayHighlightEntry Entry,
        IReadOnlyList<string> OrigLines,
        IReadOnlyList<string> CommentLines,
        float Height) : Block(Height);
    private sealed record ScoreTableChunkBlock(
        IReadOnlyList<EssayStudentScoreEntry> Entries,
        float Height) : Block(Height);

    public static IReadOnlyList<SKBitmap> RenderPages(
        HomeworkReportData report,
        HomeworkReportOptions? options = null,
        float renderScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(report);
        var essay = report.EssayHandout
            ?? throw new HomeworkException("当前报告没有作文精批数据，无法生成作文讲义。");

        var s = Math.Clamp(renderScale, 0.25f, 1.5f);
        var (pageW, pageH) = HomeworkReportCanvasHelpers.GetCanvasSize(ReportOrientation.Portrait, s);
        var margin = HomeworkReportCanvasHelpers.PageMargin * s;
        var contentW = pageW - margin * 2f;
        var footerReserve = HomeworkReportCanvasHelpers.FooterReserve * s;

        using var typeface = HomeworkReportCanvasHelpers.ResolveTypeface();
        var blocks = BuildBlocks(report.Title, report.ClassLabel, essay, contentW, typeface, s);
        var placed = Paginate(blocks, pageH, margin, footerReserve, s, out var pageCount);

        var bitmaps = new List<SKBitmap>(pageCount);
        try
        {
            for (var p = 0; p < pageCount; p++)
            {
                var bmp = HomeworkReportCanvasHelpers.CreateWhiteBitmap(pageW, pageH);
                using var canvas = new SKCanvas(bmp);

                if (p > 0)
                {
                    HomeworkReportCanvasHelpers.DrawContinuationHeader(
                        canvas, pageW, margin, report.Title, "作文讲义", p + 1, pageCount, typeface, s);
                }

                foreach (var item in placed)
                {
                    if (item.PageIndex != p) continue;
                    DrawBlock(canvas, margin, item.Y, contentW, item.Block, typeface, s);
                }

                HomeworkReportCanvasHelpers.DrawFooter(
                    canvas, pageW, pageH, margin,
                    "知微 · 辑册作文讲义（本地生成）", p + 1, pageCount, typeface, s);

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

    private static List<Block> BuildBlocks(
        string title,
        string classLabel,
        EssayHandoutData essay,
        float contentW,
        SKTypeface typeface,
        float s)
    {
        var blocks = new List<Block>
        {
            new TopBarBlock(title, classLabel, 78f * s),
            new SectionTitleBlock("基础概况", null, 46f * s),
            new OverviewCardsBlock(essay, 152f * s),
        };

        // 学生分层占比卡
        using var nameFont = new SKFont(typeface, 18.5f * s);
        var tierColW = contentW * 0.56f;
        var namesColW = tierColW - 196f * s;
        var wrappedTierNames = new List<IReadOnlyList<string>>(essay.StudentTiers.Count);
        var rowHeights = new List<float>(essay.StudentTiers.Count);
        foreach (var tier in essay.StudentTiers)
        {
            var joined = tier.StudentNames.Count > 0 ? string.Join("   ", tier.StudentNames) : "—";
            var lines = HomeworkReportCanvasHelpers.WrapText(joined, nameFont, namesColW);
            wrappedTierNames.Add(lines);
            rowHeights.Add(Math.Max(66f * s, lines.Count * 28f * s + 24f * s));
        }
        var donutMinH = Math.Max(290f * s, 52f * s + essay.StudentTiers.Count * 22f * s);
        var tierTableH = 54f * s + rowHeights.Sum();
        var tierBlockH = Math.Max(donutMinH, tierTableH) + 54f * s;
        blocks.Add(new TierDonutBlock(essay, wrappedTierNames, rowHeights, tierBlockH));

        // 评分标准得分情况
        if (essay.DimensionStats.Count > 0)
        {
            blocks.Add(new SectionTitleBlock(
                $"{essay.DominantGenre}评分标准得分情况",
                $"文体分布：{essay.GenreDistributionText}（仅展示文体占比最高的评分标准得分情况）",
                50f * s));
            blocks.Add(new DimensionHeaderBlock(46f * s));

            using var smallFont = new SKFont(typeface, 17f * s);
            var barColW = contentW - 280f * s;
            foreach (var stat in essay.DimensionStats)
            {
                var aLines = stat.TopAPlusStudents.Count > 0
                    ? HomeworkReportCanvasHelpers.WrapText($"等级A+：{string.Join("   ", stat.TopAPlusStudents)}", smallFont, barColW)
                    : Array.Empty<string>();
                var dLines = stat.BottomDStudents.Count > 0
                    ? HomeworkReportCanvasHelpers.WrapText($"等级D：{string.Join("   ", stat.BottomDStudents)}", smallFont, barColW)
                    : Array.Empty<string>();

                var extraLines = aLines.Count + dLines.Count;
                var rowH = 148f * s + (extraLines > 0 ? extraLines * 25f * s + 10f * s : 0f);
                blocks.Add(new DimensionRowBlock(stat, aLines, dLines, rowH));
            }
        }

        // 班级作文精彩描写
        if (essay.Highlights.Count > 0)
        {
            blocks.Add(new SectionTitleBlock("班级作文精彩描写", null, 50f * s));
            blocks.Add(new HighlightHeaderBlock(48f * s));

            using var bodyFont = new SKFont(typeface, 18f * s);
            var detailW = contentW - 180f * s;
            foreach (var entry in essay.Highlights)
            {
                var origLines = HomeworkReportCanvasHelpers.WrapText($"原文：\"{entry.OriginalSentence}\"", bodyFont, detailW);
                var comLines = HomeworkReportCanvasHelpers.WrapText($"评语：{entry.Comment}", bodyFont, detailW);
                var h = Math.Max(78f * s, (origLines.Count + comLines.Count) * 27f * s + 34f * s);
                blocks.Add(new HighlightRowBlock(entry, origLines, comLines, h));
            }
        }

        // 学生成绩（每块 10 人）
        if (essay.StudentScores.Count > 0)
        {
            blocks.Add(new SectionTitleBlock("学生成绩", $"共 {essay.StudentScores.Count} 人（按得分降序）", 50f * s));
            const int chunkSize = 10;
            for (var i = 0; i < essay.StudentScores.Count; i += chunkSize)
            {
                var slice = essay.StudentScores.Skip(i).Take(chunkSize).ToList();
                blocks.Add(new ScoreTableChunkBlock(slice, 198f * s));
            }
        }

        return blocks;
    }

    private sealed record Placed(int PageIndex, float Y, Block Block);

    private static List<Placed> Paginate(
        IReadOnlyList<Block> blocks, float pageH, float margin, float footerReserve, float s, out int pageCount)
    {
        var list = new List<Placed>(blocks.Count);
        var page = 0;
        var contHeader = 58f * s;
        var y = margin;
        var maxY = pageH - margin * 0.55f - footerReserve;

        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            var lookahead = b is SectionTitleBlock or DimensionHeaderBlock or HighlightHeaderBlock && i + 1 < blocks.Count
                ? Math.Min(blocks[i + 1].Height, 130f * s)
                : 0f;
            var gap = b is DimensionRowBlock or HighlightRowBlock ? 0f : 18f * s;
            var pageTop = page == 0 ? margin : margin + contHeader;

            if (y > pageTop + 1f && y + b.Height + lookahead > maxY)
            {
                page++;
                y = margin + contHeader;

                // 跨页自动重复表格列头，读续页不需要往回翻。
                if (b is DimensionRowBlock)
                {
                    var hdr = new DimensionHeaderBlock(46f * s);
                    list.Add(new Placed(page, y, hdr));
                    y += hdr.Height;
                }
                else if (b is HighlightRowBlock)
                {
                    var hdr = new HighlightHeaderBlock(48f * s);
                    list.Add(new Placed(page, y, hdr));
                    y += hdr.Height;
                }
            }

            list.Add(new Placed(page, y, b));
            y += b.Height + gap;
        }

        pageCount = list.Count == 0 ? 1 : list.Max(x => x.PageIndex) + 1;
        return list;
    }

    private static void DrawBlock(
        SKCanvas canvas, float x, float y, float width, Block block, SKTypeface typeface, float s)
    {
        switch (block)
        {
            case TopBarBlock top:
                HomeworkReportCanvasHelpers.DrawReportTopBar(
                    canvas, width + x * 2f, x, top.Title, "作文讲义", top.ClassLabel, typeface, s);
                break;

            case SectionTitleBlock sec:
                HomeworkReportCanvasHelpers.DrawSectionHeading(canvas, x, y + 6f * s, sec.Title, sec.Subtitle, typeface, s);
                break;

            case OverviewCardsBlock ov:
                DrawOverviewCards(canvas, x, y, width, ov.Data, ov.Height, typeface, s);
                break;

            case TierDonutBlock tier:
                DrawTierDonutSection(canvas, x, y, width, tier, typeface, s);
                break;

            case DimensionHeaderBlock hdr:
                DrawDimensionHeader(canvas, x, y, width, hdr.Height, typeface, s);
                break;

            case DimensionRowBlock row:
                DrawDimensionRow(canvas, x, y, width, row, typeface, s);
                break;

            case HighlightHeaderBlock hhdr:
                DrawHighlightHeader(canvas, x, y, width, hhdr.Height, typeface, s);
                break;

            case HighlightRowBlock hrow:
                DrawHighlightRow(canvas, x, y, width, hrow, typeface, s);
                break;

            case ScoreTableChunkBlock chunk:
                DrawScoreTableChunk(canvas, x, y, width, chunk.Entries, chunk.Height, typeface, s);
                break;
        }
    }

    private static void DrawOverviewCards(
        SKCanvas canvas, float x, float y, float width, EssayHandoutData data, float h, SKTypeface typeface, float s)
    {
        var gap = 22f * s;
        var leftW = width * 0.59f;
        var rightW = width - leftW - gap;

        var leftRect = new SKRect(x, y, x + leftW, y + h);
        var rightRect = new SKRect(x + leftW + gap, y, x + width, y + h);

        using var cardBg = new SKPaint { Color = HomeworkReportCanvasHelpers.CardTintBlue, IsAntialias = true };
        using var cardBorder = new SKPaint
        {
            Color = HomeworkReportCanvasHelpers.CardBorder,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, 1.5f * s),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(leftRect, 14f * s, 14f * s, cardBg);
        canvas.DrawRoundRect(leftRect, 14f * s, 14f * s, cardBorder);
        canvas.DrawRoundRect(rightRect, 14f * s, 14f * s, cardBg);
        canvas.DrawRoundRect(rightRect, 14f * s, 14f * s, cardBorder);

        using var subFont = new SKFont(typeface, 20f * s);
        using var bluePaint = new SKPaint { Color = HomeworkReportCanvasHelpers.PrimaryBlue, IsAntialias = true };
        using var divPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, StrokeWidth = Math.Max(1f, 1.5f * s), IsAntialias = true };

        var leftSub = $"作文满分 {data.MaxScore:0.##} 分";
        canvas.DrawText(leftSub, leftRect.MidX - subFont.MeasureText(leftSub) / 2f, leftRect.Top + 38f * s, subFont, bluePaint);
        var rightSub = $"班级总共 {data.TotalStudents} 人";
        canvas.DrawText(rightSub, rightRect.MidX - subFont.MeasureText(rightSub) / 2f, rightRect.Top + 38f * s, subFont, bluePaint);

        var col3W = leftW / 3f;
        DrawMetricPair(canvas, leftRect.Left + col3W * 0.5f, leftRect.Top + 108f * s, "平均分", $"{data.AverageScore:0.#}", "分", typeface, s);
        canvas.DrawLine(leftRect.Left + col3W, leftRect.Top + 68f * s, leftRect.Left + col3W, leftRect.Bottom - 26f * s, divPaint);
        DrawMetricPair(canvas, leftRect.Left + col3W * 1.5f, leftRect.Top + 108f * s, "最高分", $"{data.HighestScore:0.##}", "分", typeface, s);
        canvas.DrawLine(leftRect.Left + col3W * 2f, leftRect.Top + 68f * s, leftRect.Left + col3W * 2f, leftRect.Bottom - 26f * s, divPaint);
        DrawMetricPair(canvas, leftRect.Left + col3W * 2.5f, leftRect.Top + 108f * s, "最低分", $"{data.LowestScore:0.##}", "分", typeface, s);

        var col2W = rightW / 2f;
        var submitPct = Math.Round(data.SubmissionRate * 100d, 0);
        DrawMetricPair(canvas, rightRect.Left + col2W * 0.5f, rightRect.Top + 108f * s, "提交人数", $"{data.SubmittedCount}", "人", typeface, s);
        canvas.DrawLine(rightRect.Left + col2W, rightRect.Top + 68f * s, rightRect.Left + col2W, rightRect.Bottom - 26f * s, divPaint);
        DrawMetricPair(canvas, rightRect.Left + col2W * 1.5f, rightRect.Top + 108f * s, "提交率", $"{submitPct:0}", "%", typeface, s);
    }

    private static void DrawMetricPair(
        SKCanvas canvas, float cx, float baseY, string label, string value, string unit, SKTypeface typeface, float s)
    {
        using var labelFont = new SKFont(typeface, 20f * s);
        using var valFont = new SKFont(typeface, 46f * s) { Embolden = true };
        using var unitFont = new SKFont(typeface, 20f * s);
        using var softPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkSoft, IsAntialias = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };

        var lw = labelFont.MeasureText(label);
        var vw = valFont.MeasureText(value);
        var uw = unitFont.MeasureText(unit);
        var gap = 8f * s;
        var total = lw + gap + vw + 4f * s + uw;
        var curX = cx - total / 2f;

        canvas.DrawText(label, curX, baseY, labelFont, softPaint);
        curX += lw + gap;
        canvas.DrawText(value, curX, baseY + 3f * s, valFont, darkPaint);
        curX += vw + 4f * s;
        canvas.DrawText(unit, curX, baseY, unitFont, softPaint);
    }

    private static void DrawTierDonutSection(
        SKCanvas canvas, float x, float y, float width, TierDonutBlock block, SKTypeface typeface, float s)
    {
        var data = block.Data;
        using var titleFont = new SKFont(typeface, 22f * s) { Embolden = true };
        using var subFont = new SKFont(typeface, 17f * s);
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, StrokeWidth = Math.Max(1f, 1.5f * s), IsAntialias = true };

        const string heading = "学生分层占比";
        canvas.DrawText(heading, x, y + 26f * s, titleFont, darkPaint);
        canvas.DrawText("（人数为0的档位不展示）", x + titleFont.MeasureText(heading) + 10f * s, y + 24f * s, subFont, mutedPaint);

        var bodyTop = y + 48f * s;
        var leftAreaW = width * 0.40f;
        var tableX = x + leftAreaW + 24f * s;
        var tableW = width - leftAreaW - 24f * s;

        var donutR = Math.Min(110f * s, leftAreaW * 0.34f);
        var donutCx = x + leftAreaW * 0.46f;
        var donutCy = bodyTop + donutR + 10f * s;

        var slices = data.StudentTiers
            .Select(t => (t.Ratio, HomeworkReportCanvasHelpers.ResolveTierColor(t.ColorKey)))
            .ToList();
        HomeworkReportCanvasHelpers.DrawDonutChart(canvas, donutCx, donutCy, donutR, 34f * s, slices, s);

        // 环形图下方图例
        var legY = donutCy + donutR + 30f * s;
        var legXStart = x + 16f * s;
        var legX = legXStart;
        foreach (var tier in data.StudentTiers)
        {
            var legText = $"{tier.Name} {tier.Count}人 {HomeworkReportCanvasHelpers.FormatPercent(tier.Ratio)}";
            var itemW = 24f * s + subFont.MeasureText(legText) + 20f * s;
            if (legX + itemW > x + leftAreaW && legX > legXStart + 2f)
            {
                legX = legXStart;
                legY += 28f * s;
            }
            using var swatchPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.ResolveTierColor(tier.ColorKey), IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(legX, legY - 14f * s, legX + 14f * s, legY), 3f * s, 3f * s, swatchPaint);
            canvas.DrawText(legText, legX + 20f * s, legY - 1f * s, subFont, darkPaint);
            legX += itemW;
        }

        // 右侧表格：档位 | 人数 | 学生名单
        using var thFont = new SKFont(typeface, 20f * s) { Embolden = true };
        using var nameFont = new SKFont(typeface, 18.5f * s);
        canvas.DrawText("档位", tableX + 8f * s, y + 26f * s, thFont, darkPaint);
        canvas.DrawText("人数", tableX + 132f * s, y + 26f * s, thFont, darkPaint);
        canvas.DrawText("学生名单", tableX + 206f * s, y + 26f * s, thFont, darkPaint);
        canvas.DrawLine(tableX, y + 40f * s, tableX + tableW, y + 40f * s, linePaint);

        var curY = bodyTop;
        for (var i = 0; i < data.StudentTiers.Count; i++)
        {
            var tier = data.StudentTiers[i];
            var rh = block.RowHeights[i];
            var lines = block.WrappedNames[i];

            using var swPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.ResolveTierColor(tier.ColorKey), IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(tableX + 8f * s, curY + 12f * s, tableX + 24f * s, curY + 28f * s), 3f * s, 3f * s, swPaint);
            canvas.DrawText(tier.Name, tableX + 32f * s, curY + 27f * s, nameFont, darkPaint);
            canvas.DrawText(tier.RangeLabel, tableX + 8f * s, curY + 52f * s, subFont, mutedPaint);
            canvas.DrawText(tier.Count.ToString(), tableX + 144f * s, curY + 30f * s, nameFont, darkPaint);

            var ly = curY + 27f * s;
            foreach (var line in lines)
            {
                canvas.DrawText(line, tableX + 206f * s, ly, nameFont, darkPaint);
                ly += 28f * s;
            }

            curY += rh;
            canvas.DrawLine(tableX, curY, tableX + tableW, curY, linePaint);
        }
    }

    private static void DrawDimensionHeader(
        SKCanvas canvas, float x, float y, float width, float h, SKTypeface typeface, float s)
    {
        using var font = new SKFont(typeface, 19.5f * s) { Embolden = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, StrokeWidth = Math.Max(1f, 2f * s), IsAntialias = true };

        canvas.DrawText("评分标准", x + 8f * s, y + 30f * s, font, darkPaint);
        canvas.DrawText("平均分", x + 178f * s, y + 30f * s, font, darkPaint);
        const string rightH = "人数（占比）/ 名单";
        canvas.DrawText(rightH, x + 276f * s, y + 30f * s, font, darkPaint);
        using var tipFont = new SKFont(typeface, 16.5f * s);
        canvas.DrawText("（仅展示最高等级A+和最低等级D的学生名单）", x + 276f * s + font.MeasureText(rightH) + 8f * s, y + 29f * s, tipFont, mutedPaint);
        canvas.DrawLine(x, y + h, x + width, y + h, linePaint);
    }

    private static void DrawDimensionRow(
        SKCanvas canvas, float x, float y, float width, DimensionRowBlock row, SKTypeface typeface, float s)
    {
        var stat = row.Stat;
        using var boldFont = new SKFont(typeface, 20f * s) { Embolden = true };
        using var smallFont = new SKFont(typeface, 16.5f * s);
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, StrokeWidth = Math.Max(1f, 1.4f * s), IsAntialias = true };

        canvas.DrawText(stat.Name, x + 8f * s, y + 38f * s, boldFont, darkPaint);
        canvas.DrawText($"满分{stat.MaxScore:0.##}分", x + 8f * s, y + 66f * s, smallFont, mutedPaint);
        canvas.DrawText($"{stat.AverageScore:0.#}", x + 194f * s, y + 38f * s, boldFont, darkPaint);

        var barX = x + 276f * s;
        var barW = width - 284f * s;
        var barSlices = stat.Segments
            .Select(seg => (seg.Ratio, HomeworkReportCanvasHelpers.ResolveTierColor(seg.ColorKey)))
            .ToList();
        HomeworkReportCanvasHelpers.DrawStackedBar(canvas, barX, y + 18f * s, barW, 18f * s, barSlices, s);

        // 各等级图例（最多 5 列并排）
        var slotW = barW / 5f;
        var legY = y + 62f * s;
        for (var i = 0; i < stat.Segments.Count && i < 5; i++)
        {
            var seg = stat.Segments[i];
            var sx = barX + i * slotW;
            using var swPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.ResolveTierColor(seg.ColorKey), IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(sx, legY - 13f * s, sx + 13f * s, legY), 3f * s, 3f * s, swPaint);
            canvas.DrawText($"等级：{seg.TierLabel}", sx + 18f * s, legY, smallFont, darkPaint);
            canvas.DrawText(seg.RangeText, sx + 18f * s, legY + 23f * s, smallFont, mutedPaint);
            canvas.DrawText($"{seg.Count}人 {HomeworkReportCanvasHelpers.FormatPercent(seg.Ratio)}", sx + 18f * s, legY + 46f * s, smallFont, mutedPaint);
        }

        var listY = y + 138f * s;
        foreach (var line in row.APlusLines)
        {
            canvas.DrawText(line, barX, listY, smallFont, darkPaint);
            listY += 25f * s;
        }
        foreach (var line in row.DLines)
        {
            canvas.DrawText(line, barX, listY, smallFont, darkPaint);
            listY += 25f * s;
        }

        canvas.DrawLine(x, y + row.Height, x + width, y + row.Height, linePaint);
    }

    private static void DrawHighlightHeader(
        SKCanvas canvas, float x, float y, float width, float h, SKTypeface typeface, float s)
    {
        using var bgPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.HeaderSoftBlue, IsAntialias = true };
        canvas.DrawRect(new SKRect(x, y, x + width, y + h), bgPaint);

        using var font = new SKFont(typeface, 20f * s) { Embolden = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        canvas.DrawText("姓名", x + 18f * s, y + 31f * s, font, darkPaint);
        canvas.DrawText("精彩描述 / 评语", x + 168f * s, y + 31f * s, font, darkPaint);
    }

    private static void DrawHighlightRow(
        SKCanvas canvas, float x, float y, float width, HighlightRowBlock row, SKTypeface typeface, float s)
    {
        using var nameFont = new SKFont(typeface, 19f * s) { Embolden = true };
        using var bodyFont = new SKFont(typeface, 18f * s);
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var softPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkSoft, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, StrokeWidth = Math.Max(1f, 1.4f * s), IsAntialias = true };

        canvas.DrawText(row.Entry.StudentName, x + 18f * s, y + 34f * s, nameFont, darkPaint);

        var curY = y + 32f * s;
        foreach (var line in row.OrigLines)
        {
            canvas.DrawText(line, x + 168f * s, curY, bodyFont, softPaint);
            curY += 27f * s;
        }
        curY += 3f * s;
        foreach (var line in row.CommentLines)
        {
            canvas.DrawText(line, x + 168f * s, curY, bodyFont, darkPaint);
            curY += 27f * s;
        }

        canvas.DrawLine(x, y + row.Height, x + width, y + row.Height, linePaint);
    }

    private static void DrawScoreTableChunk(
        SKCanvas canvas, float x, float y, float width, IReadOnlyList<EssayStudentScoreEntry> entries, float h, SKTypeface typeface, float s)
    {
        const int fixedSlots = 10;
        var labelColW = 104f * s;
        var dataColW = (width - labelColW) / fixedSlots;
        var rowH = h / 4f;

        using var bgLabel = new SKPaint { Color = HomeworkReportCanvasHelpers.HeaderSoftBlue, IsAntialias = true };
        using var border = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, 1.2f * s), IsAntialias = true };
        using var labelFont = new SKFont(typeface, 18.5f * s) { Embolden = true };
        using var valFont = new SKFont(typeface, 17.5f * s);
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };

        canvas.DrawRect(new SKRect(x, y, x + labelColW, y + h), bgLabel);
        canvas.DrawRect(new SKRect(x, y, x + width, y + h), border);

        string[] labels = ["姓名", "学号", "成绩", "等级"];
        for (var r = 0; r < 4; r++)
        {
            var ry = y + r * rowH;
            if (r > 0) canvas.DrawLine(x, ry, x + width, ry, border);
            var lw = labelFont.MeasureText(labels[r]);
            canvas.DrawText(labels[r], x + (labelColW - lw) / 2f, ry + rowH * 0.63f, labelFont, darkPaint);
        }

        for (var c = 0; c < fixedSlots; c++)
        {
            var cx = x + labelColW + c * dataColW;
            canvas.DrawLine(cx, y, cx, y + h, border);
            if (c >= entries.Count) continue;

            var e = entries[c];
            string[] values =
            [
                HomeworkReportCanvasHelpers.EllipsizeText(e.DisplayName, valFont, dataColW - 8f * s),
                HomeworkReportCanvasHelpers.EllipsizeText(e.ShortStudentNumber, valFont, dataColW - 8f * s),
                $"{e.EarnedScore:0.##}",
                e.GradeLabel,
            ];
            for (var r = 0; r < 4; r++)
            {
                var ry = y + r * rowH;
                var vw = valFont.MeasureText(values[r]);
                canvas.DrawText(values[r], cx + (dataColW - vw) / 2f, ry + rowH * 0.63f, valFont,
                    r == 1 ? mutedPaint : darkPaint);
            }
        }
    }
}
