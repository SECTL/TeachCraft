using SkiaSharp;

namespace Homework.Core.Reporting;

/// <summary>
/// 普通试卷讲义渲染器（对齐图 3 + 要讲题目与错题名单）：
/// 1. 作业批阅总览（未提交学生提示 + 5 枚环形进度图 + 学生学层分析四档表）
/// 2. 题目分析讲评（四档讲评建议总表）
/// 3. 重点题目讲评（逐题卡片：题干文字、可选空白原卷裁图、参考答案与细则、完整做错学生名单或多数错切换）
/// </summary>
public static class PaperHandoutRenderer
{
    private abstract record Block(float Height);
    private sealed record TopBarBlock(string Title, string ClassLabel, float Height) : Block(Height);
    private sealed record OverviewBlock(PaperHandoutData Data, IReadOnlyList<string> UnsubmittedLines, float Height) : Block(Height);
    private sealed record StudentTierTableBlock(PaperHandoutData Data, IReadOnlyList<IReadOnlyList<string>> WrappedNames, IReadOnlyList<float> RowHeights, float Height) : Block(Height);
    private sealed record CenterHeadingBlock(string Title, float Height) : Block(Height);
    private sealed record AdviceTableBlock(PaperHandoutData Data, IReadOnlyList<IReadOnlyList<string>> WrappedLabels, IReadOnlyList<float> RowHeights, float Height) : Block(Height);
    private sealed record LectureSectionHeaderBlock(string Title, string Subtitle, float Height) : Block(Height);
    private sealed record EmptyLectureNoticeBlock(string Message, float Height) : Block(Height);
    private sealed record QuestionCardBlock(
        ReportQuestionDetail Question,
        ReportWrongListMajorityMode MajorityMode,
        IReadOnlyList<string> PromptLines,
        SKBitmap? CropImage,
        float CropDrawW,
        float CropDrawH,
        IReadOnlyList<string> AnswerLines,
        IReadOnlyList<string> RubricLines,
        string StudentListHeading,
        IReadOnlyList<string> StudentListLines,
        float Height) : Block(Height);

    public static IReadOnlyList<SKBitmap> RenderPages(
        HomeworkReportData report,
        HomeworkReportOptions? options = null,
        IReadOnlyList<string>? referencePaperPaths = null,
        float renderScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(report);
        var opts = options ?? HomeworkReportOptions.Default;
        var paper = report.PaperHandout;
        var s = Math.Clamp(renderScale, 0.25f, 1.5f);
        var (pageW, pageH) = HomeworkReportCanvasHelpers.GetCanvasSize(ReportOrientation.Portrait, s);
        var margin = HomeworkReportCanvasHelpers.PageMargin * s;
        var contentW = pageW - margin * 2f;
        var footerReserve = HomeworkReportCanvasHelpers.FooterReserve * s;

        using var typeface = HomeworkReportCanvasHelpers.ResolveTypeface();
        using var cropper = opts.IncludeQuestionCrop && report.CanIncludeQuestionCrop
            ? new HomeworkReportQuestionCropper(referencePaperPaths)
            : null;

        var blocks = BuildBlocks(report.Title, report.ClassLabel, paper, opts, cropper, contentW, typeface, s);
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
                        canvas, pageW, margin, report.Title, "作业讲义", p + 1, pageCount, typeface, s);
                }

                foreach (var item in placed)
                {
                    if (item.PageIndex != p) continue;
                    DrawBlock(canvas, margin, item.Y, contentW, item.Block, typeface, s);
                }

                var rateNote = paper.UsesScoreRate ? "按得分率统计" : "按全对正确率统计";
                var passNote = $"{paper.PassRateLabel}：{HomeworkReportText.PassRateModeLabel(opts.PassRateMode)}";
                HomeworkReportCanvasHelpers.DrawFooter(
                    canvas, pageW, pageH, margin,
                    $"知微 · 辑册试卷讲义（{rateNote} · {passNote}）", p + 1, pageCount, typeface, s);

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
        PaperHandoutData paper,
        HomeworkReportOptions opts,
        HomeworkReportQuestionCropper? cropper,
        float contentW,
        SKTypeface typeface,
        float s)
    {
        var blocks = new List<Block>
        {
            new TopBarBlock(title, classLabel, 76f * s),
        };

        // 基础概况（未提交学生 + 5 枚环形图）
        using var bodyFont = new SKFont(typeface, 19f * s);
        var unsubText = paper.UnsubmittedNames.Count > 0
            ? string.Join("、", paper.UnsubmittedNames)
            : "全部学生已提交";
        var unsubLines = HomeworkReportCanvasHelpers.WrapText(unsubText, bodyFont, contentW - 140f * s);
        var overviewH = 54f * s + unsubLines.Count * 28f * s + 256f * s;
        blocks.Add(new OverviewBlock(paper, unsubLines, overviewH));

        // 学生学层分析四档表
        var tierNamesW = contentW - 392f * s;
        var wrappedTierNames = new List<IReadOnlyList<string>>(paper.StudentTiers.Count);
        var tierRowHeights = new List<float>(paper.StudentTiers.Count);
        foreach (var tier in paper.StudentTiers)
        {
            var text = tier.StudentNames.Count > 0 ? string.Join("、", tier.StudentNames) : "—";
            var lines = HomeworkReportCanvasHelpers.WrapText(text, bodyFont, tierNamesW);
            wrappedTierNames.Add(lines);
            tierRowHeights.Add(Math.Max(58f * s, lines.Count * 28f * s + 26f * s));
        }
        blocks.Add(new StudentTierTableBlock(paper, wrappedTierNames, tierRowHeights, 102f * s + tierRowHeights.Sum()));

        // 题目分析讲评（四档讲评建议总表）
        blocks.Add(new CenterHeadingBlock("题目分析讲评", 82f * s));
        var adviceLabelW = contentW - 310f * s;
        var wrappedAdvice = new List<IReadOnlyList<string>>(paper.AdviceGroups.Count);
        var adviceRowHeights = new List<float>(paper.AdviceGroups.Count);
        foreach (var group in paper.AdviceGroups)
        {
            var text = group.DisplayLabels.Count > 0 ? string.Join("、", group.DisplayLabels) : "—";
            var lines = HomeworkReportCanvasHelpers.WrapText(text, bodyFont, adviceLabelW);
            wrappedAdvice.Add(lines);
            adviceRowHeights.Add(Math.Max(58f * s, lines.Count * 28f * s + 26f * s));
        }
        blocks.Add(new AdviceTableBlock(paper, wrappedAdvice, adviceRowHeights, 128f * s + adviceRowHeights.Sum()));

        // 重点题目讲评（放完作业情况后面放要讲的题目、答案与做错的人）
        var lectureSubtitle = opts.CustomQuestionIds is not null
            ? $"共手动选讲 {paper.SelectedLectureQuestions.Count} 题"
            : $"默认规则：{HomeworkReportText.FilterPresetLabel(opts.QuestionFilterPreset)} · 共 {paper.SelectedLectureQuestions.Count} 题";
        blocks.Add(new LectureSectionHeaderBlock("重点题目讲评", lectureSubtitle, 58f * s));

        if (paper.SelectedLectureQuestions.Count == 0)
        {
            blocks.Add(new EmptyLectureNoticeBlock(
                "当前筛选条件下没有需要展开讲评的题目；可在左侧切换筛选预设或手动勾选具体题号。",
                84f * s));
            return blocks;
        }

        using var promptFont = new SKFont(typeface, 19.5f * s);
        using var answerFont = new SKFont(typeface, 18.5f * s);
        using var listFont = new SKFont(typeface, 18f * s);
        var innerW = contentW - 44f * s;

        foreach (var q in paper.SelectedLectureQuestions)
        {
            var promptLines = HomeworkReportCanvasHelpers.WrapText(q.PromptText, promptFont, innerW);

            SKBitmap? crop = null;
            float cropW = 0f, cropH = 0f;
            if (cropper is not null && q.CropSpec is not null)
            {
                crop = cropper.GetOrCrop(q.QuestionId, q.CropSpec, maxEdge: 1200);
                if (crop is not null && crop.Width > 0 && crop.Height > 0)
                {
                    var maxW = innerW - 12f * s;
                    var maxH = 260f * s;
                    var scale = Math.Min(1f, Math.Min(maxW / crop.Width, maxH / crop.Height));
                    cropW = crop.Width * scale;
                    cropH = crop.Height * scale;
                }
            }

            var answerLines = HomeworkReportCanvasHelpers.WrapText($"参考答案：{q.ReferenceAnswer}", answerFont, innerW - 28f * s);
            var rubricLines = !string.IsNullOrWhiteSpace(q.Rubric)
                ? HomeworkReportCanvasHelpers.WrapText($"评分细则：{q.Rubric}", listFont, innerW - 28f * s)
                : Array.Empty<string>();

            string studentHeading;
            string studentBody;
            if (q.WrongStudents.Count == 0)
            {
                studentHeading = "做错学生：";
                studentBody = "全员答对";
            }
            else if (opts.WrongListMajorityMode == ReportWrongListMajorityMode.ShowCorrectWhenMajorityWrong && q.IsMajorityWrong)
            {
                studentHeading = $"多数同学答错（{q.WrongTotalCount}/{q.GradedCount} 人未全对） · 答对学生（{q.CorrectStudents.Count} 人）：";
                studentBody = q.CorrectStudents.Count > 0
                    ? string.Join("、", q.CorrectStudents.Select(m => m.DisplayName))
                    : "暂无答对学生";
            }
            else
            {
                var majoritySuffix = q.IsMajorityWrong ? " · 多数答错，已全员列出" : string.Empty;
                studentHeading = $"做错学生（{q.WrongStudents.Count} 人{majoritySuffix}）：";
                studentBody = string.Join("、", q.WrongStudents.Select(m =>
                    string.IsNullOrEmpty(m.Note) ? m.DisplayName : $"{m.DisplayName}({m.Note})"));
            }

            var studentLines = HomeworkReportCanvasHelpers.WrapText(studentBody, listFont, innerW);

            var cardH = 66f * s // 卡片顶栏
                        + 14f * s + promptLines.Count * 29f * s // 题干
                        + (crop is not null ? cropH + 22f * s : 0f) // 可选原卷裁图
                        + 14f * s + (answerLines.Count * 27f * s + (rubricLines.Count > 0 ? rubricLines.Count * 25f * s + 6f * s : 0f) + 24f * s) // 答案底框
                        + 16f * s + 26f * s + studentLines.Count * 26f * s + 18f * s; // 名单区

            blocks.Add(new QuestionCardBlock(
                q, opts.WrongListMajorityMode, promptLines, crop, cropW, cropH,
                answerLines, rubricLines, studentHeading, studentLines, cardH));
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
            var lookahead = b is LectureSectionHeaderBlock or CenterHeadingBlock && i + 1 < blocks.Count
                ? Math.Min(blocks[i + 1].Height, 160f * s)
                : 0f;
            var pageTop = page == 0 ? margin : margin + contHeader;
            if (y > pageTop + 1f && y + b.Height + lookahead > maxY)
            {
                page++;
                y = margin + contHeader;
            }

            list.Add(new Placed(page, y, b));
            y += b.Height + (b is QuestionCardBlock ? 18f * s : 16f * s);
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
                    canvas, width + x * 2f, x, top.Title, "作业批阅总览", top.ClassLabel, typeface, s);
                break;

            case OverviewBlock ov:
                DrawOverview(canvas, x, y, width, ov, typeface, s);
                break;

            case StudentTierTableBlock tier:
                DrawStudentTierTable(canvas, x, y, width, tier, typeface, s);
                break;

            case CenterHeadingBlock ch:
            {
                using var font = new SKFont(typeface, 38f * s) { Embolden = true };
                using var paint = new SKPaint { Color = HomeworkReportCanvasHelpers.PrimaryBlue, IsAntialias = true };
                var tw = font.MeasureText(ch.Title);
                canvas.DrawText(ch.Title, x + (width - tw) / 2f, y + 60f * s, font, paint);
                break;
            }

            case AdviceTableBlock adv:
                DrawAdviceTable(canvas, x, y, width, adv, typeface, s);
                break;

            case LectureSectionHeaderBlock lsh:
                HomeworkReportCanvasHelpers.DrawSectionHeading(canvas, x, y + 12f * s, lsh.Title, lsh.Subtitle, typeface, s);
                break;

            case EmptyLectureNoticeBlock empty:
                DrawEmptyNotice(canvas, x, y, width, empty, typeface, s);
                break;

            case QuestionCardBlock card:
                DrawQuestionCard(canvas, x, y, width, card, typeface, s);
                break;
        }
    }

    private static void DrawOverview(
        SKCanvas canvas, float x, float y, float width, OverviewBlock block, SKTypeface typeface, float s)
    {
        var data = block.Data;
        HomeworkReportCanvasHelpers.DrawSectionHeading(canvas, x, y, "基础概况", null, typeface, s);

        using var font = new SKFont(typeface, 19f * s);
        using var amberPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.AlertAmber, IsAntialias = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };

        var lineY = y + 58f * s;
        canvas.DrawText("未提交学生：", x + 6f * s, lineY, font, amberPaint);
        var namesX = x + 126f * s;
        for (var i = 0; i < block.UnsubmittedLines.Count; i++)
            canvas.DrawText(block.UnsubmittedLines[i], namesX, lineY + i * 28f * s, font, darkPaint);

        var ringCenterY = lineY + block.UnsubmittedLines.Count * 28f * s + 96f * s;
        var slotW = width / 5f;
        var ringR = Math.Min(82f * s, slotW * 0.34f);

        HomeworkReportCanvasHelpers.DrawRingProgress(
            canvas, x + slotW * 0.5f, ringCenterY, ringR, 24f * s,
            data.SubmissionRate, $"实交学生 {data.SubmittedCount}/{data.TotalStudents}", typeface, s);
        HomeworkReportCanvasHelpers.DrawRingProgress(
            canvas, x + slotW * 1.5f, ringCenterY, ringR, 24f * s,
            data.AverageRate, data.UsesScoreRate ? "平均得分率" : "平均正确率", typeface, s);
        HomeworkReportCanvasHelpers.DrawRingProgress(
            canvas, x + slotW * 2.5f, ringCenterY, ringR, 24f * s,
            data.ExcellentRate, "优秀率", typeface, s);
        HomeworkReportCanvasHelpers.DrawRingProgress(
            canvas, x + slotW * 3.5f, ringCenterY, ringR, 24f * s,
            data.GoodRate, "良好率", typeface, s);
        HomeworkReportCanvasHelpers.DrawRingProgress(
            canvas, x + slotW * 4.5f, ringCenterY, ringR, 24f * s,
            data.PassRate, data.PassRateLabel, typeface, s);
    }

    private static void DrawStudentTierTable(
        SKCanvas canvas, float x, float y, float width, StudentTierTableBlock block, SKTypeface typeface, float s)
    {
        HomeworkReportCanvasHelpers.DrawSectionHeading(canvas, x, y, "学生学层分析", null, typeface, s);

        var tblY = y + 48f * s;
        var hdrH = 54f * s;
        var col1W = 266f * s;
        var col2W = 114f * s;

        using var hdrBg = new SKPaint { Color = HomeworkReportCanvasHelpers.HeaderIndigo, IsAntialias = true };
        using var altBg = new SKPaint { Color = HomeworkReportCanvasHelpers.RowAltTint, IsAntialias = true };
        using var border = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, 1.3f * s), IsAntialias = true };
        using var thFont = new SKFont(typeface, 20f * s) { Embolden = true };
        using var bodyFont = new SKFont(typeface, 19f * s);
        using var whitePaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };

        canvas.DrawRect(new SKRect(x, tblY, x + width, tblY + hdrH), hdrBg);
        canvas.DrawText(block.Data.UsesScoreRate ? "得分率" : "正确率", x + 16f * s, tblY + 34f * s, thFont, whitePaint);
        canvas.DrawText("学生人数", x + col1W + 14f * s, tblY + 34f * s, thFont, whitePaint);
        canvas.DrawText("学生名单", x + col1W + col2W + 16f * s, tblY + 34f * s, thFont, whitePaint);

        var curY = tblY + hdrH;
        for (var i = 0; i < block.Data.StudentTiers.Count; i++)
        {
            var tier = block.Data.StudentTiers[i];
            var rh = block.RowHeights[i];
            var lines = block.WrappedNames[i];

            if (i % 2 == 1)
                canvas.DrawRect(new SKRect(x, curY, x + width, curY + rh), altBg);

            canvas.DrawRect(new SKRect(x, curY, x + width, curY + rh), border);
            canvas.DrawLine(x + col1W, curY, x + col1W, curY + rh, border);
            canvas.DrawLine(x + col1W + col2W, curY, x + col1W + col2W, curY + rh, border);

            canvas.DrawText(tier.Name, x + 16f * s, curY + 36f * s, bodyFont, darkPaint);
            canvas.DrawText(tier.RangeLabel, x + 100f * s, curY + 36f * s, bodyFont, mutedPaint);
            canvas.DrawText(tier.Count.ToString(), x + col1W + 46f * s, curY + 36f * s, bodyFont, darkPaint);

            var ly = curY + 36f * s;
            foreach (var line in lines)
            {
                canvas.DrawText(line, x + col1W + col2W + 16f * s, ly, bodyFont, darkPaint);
                ly += 28f * s;
            }
            curY += rh;
        }
    }

    private static void DrawAdviceTable(
        SKCanvas canvas, float x, float y, float width, AdviceTableBlock block, SKTypeface typeface, float s)
    {
        HomeworkReportCanvasHelpers.DrawSectionHeading(canvas, x, y, "题目整体分析", null, typeface, s);
        using var subFont = new SKFont(typeface, 19f * s);
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        canvas.DrawText("根据班级学生答题详情，为您推荐以下讲评建议：", x + 6f * s, y + 60f * s, subFont, mutedPaint);

        var tblY = y + 76f * s;
        var hdrH = 52f * s;
        var col1W = 290f * s;

        using var hdrBg = new SKPaint { Color = HomeworkReportCanvasHelpers.HeaderIndigo, IsAntialias = true };
        using var altBg = new SKPaint { Color = HomeworkReportCanvasHelpers.RowAltTint, IsAntialias = true };
        using var border = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, 1.3f * s), IsAntialias = true };
        using var thFont = new SKFont(typeface, 20f * s) { Embolden = true };
        using var bodyFont = new SKFont(typeface, 19f * s);
        using var whitePaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };

        canvas.DrawRect(new SKRect(x, tblY, x + width, tblY + hdrH), hdrBg);
        canvas.DrawText(block.Data.UsesScoreRate ? "得分率" : "正确率", x + 16f * s, tblY + 34f * s, thFont, whitePaint);
        canvas.DrawText("题号", x + col1W + 18f * s, tblY + 34f * s, thFont, whitePaint);

        var curY = tblY + hdrH;
        for (var i = 0; i < block.Data.AdviceGroups.Count; i++)
        {
            var group = block.Data.AdviceGroups[i];
            var rh = block.RowHeights[i];
            var lines = block.WrappedLabels[i];

            if (i % 2 == 1)
                canvas.DrawRect(new SKRect(x, curY, x + width, curY + rh), altBg);

            canvas.DrawRect(new SKRect(x, curY, x + width, curY + rh), border);
            canvas.DrawLine(x + col1W, curY, x + col1W, curY + rh, border);

            canvas.DrawText(group.Name, x + 16f * s, curY + 36f * s, bodyFont, darkPaint);
            canvas.DrawText(group.RangeLabel, x + 132f * s, curY + 36f * s, bodyFont, mutedPaint);

            var ly = curY + 36f * s;
            foreach (var line in lines)
            {
                canvas.DrawText(line, x + col1W + 18f * s, ly, bodyFont, darkPaint);
                ly += 28f * s;
            }
            curY += rh;
        }
    }

    private static void DrawEmptyNotice(
        SKCanvas canvas, float x, float y, float width, EmptyLectureNoticeBlock block, SKTypeface typeface, float s)
    {
        var rect = new SKRect(x, y, x + width, y + block.Height);
        using var bg = new SKPaint { Color = HomeworkReportCanvasHelpers.CardTintNeutral, IsAntialias = true };
        using var border = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, 1.3f * s), IsAntialias = true };
        canvas.DrawRoundRect(rect, 10f * s, 10f * s, bg);
        canvas.DrawRoundRect(rect, 10f * s, 10f * s, border);

        using var font = new SKFont(typeface, 19f * s);
        using var paint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        var tw = font.MeasureText(block.Message);
        canvas.DrawText(block.Message, rect.MidX - tw / 2f, rect.MidY + 7f * s, font, paint);
    }

    private static void DrawQuestionCard(
        SKCanvas canvas, float x, float y, float width, QuestionCardBlock card, SKTypeface typeface, float s)
    {
        var q = card.Question;
        var cardRect = new SKRect(x, y, x + width, y + card.Height);
        using var bg = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var border = new SKPaint { Color = HomeworkReportCanvasHelpers.CardBorder, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, 1.5f * s), IsAntialias = true };
        using var hdrBg = new SKPaint { Color = q.IsMajorityWrong ? HomeworkReportCanvasHelpers.AlertRedBg : HomeworkReportCanvasHelpers.CardTintBlue, IsAntialias = true };
        using var linePaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Hairline, StrokeWidth = Math.Max(1f, 1.2f * s), IsAntialias = true };

        canvas.DrawRoundRect(cardRect, 12f * s, 12f * s, bg);
        canvas.DrawRoundRect(cardRect, 12f * s, 12f * s, border);

        var hdrH = 56f * s;
        using (var clip = new SKPath())
        {
            clip.AddRoundRect(cardRect, 12f * s, 12f * s);
            canvas.Save();
            canvas.ClipPath(clip);
            canvas.DrawRect(new SKRect(x, y, x + width, y + hdrH), hdrBg);
            canvas.Restore();
        }
        canvas.DrawLine(x, y + hdrH, x + width, y + hdrH, linePaint);

        using var titleFont = new SKFont(typeface, 22f * s) { Embolden = true };
        using var badgeFont = new SKFont(typeface, 15.5f * s) { Embolden = true };
        using var statFont = new SKFont(typeface, 18f * s);
        using var darkPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkDark, IsAntialias = true };
        using var softPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.InkSoft, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.Muted, IsAntialias = true };
        using var redPaint = new SKPaint { Color = HomeworkReportCanvasHelpers.AlertRed, IsAntialias = true };

        var curX = x + 22f * s;
        canvas.DrawText(q.DisplayLabel, curX, y + 36f * s, titleFont, darkPaint);
        curX += titleFont.MeasureText(q.DisplayLabel) + 14f * s;

        curX += DrawPill(canvas, curX, y + 16f * s, q.AdviceGroupName,
            HomeworkReportCanvasHelpers.HeaderSoftBlue, HomeworkReportCanvasHelpers.PrimaryBlue, badgeFont, s) + 10f * s;

        if (q.IsMajorityWrong)
        {
            DrawPill(canvas, curX, y + 16f * s, "多数答错",
                new SKColor(254, 226, 226), HomeworkReportCanvasHelpers.AlertRed, badgeFont, s);
        }

        var statText = $"正确率 {HomeworkReportCanvasHelpers.FormatPercent(q.CorrectRate)}  ·  错 {q.WrongTotalCount}/{q.GradedCount} 人";
        if (q.PartialCount > 0) statText += $"（半对 {q.PartialCount}）";
        if (q.BlankCount > 0) statText += $"（未答 {q.BlankCount}）";
        var statW = statFont.MeasureText(statText);
        canvas.DrawText(statText, x + width - 22f * s - statW, y + 35f * s, statFont, q.IsMajorityWrong ? redPaint : softPaint);

        var padX = x + 22f * s;
        var innerW = width - 44f * s;
        var curY = y + hdrH + 34f * s;

        using var promptFont = new SKFont(typeface, 19.5f * s);
        foreach (var line in card.PromptLines)
        {
            canvas.DrawText(line, padX, curY, promptFont, darkPaint);
            curY += 29f * s;
        }

        if (card.CropImage is not null && card.CropDrawW > 0f && card.CropDrawH > 0f)
        {
            curY -= 12f * s;
            var imgX = padX + (innerW - card.CropDrawW) / 2f;
            var imgRect = new SKRect(imgX, curY, imgX + card.CropDrawW, curY + card.CropDrawH);
            using var image = SKImage.FromBitmap(card.CropImage);
            canvas.DrawImage(image, imgRect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            canvas.DrawRect(imgRect, border);
            curY += card.CropDrawH + 34f * s;
        }

        // 参考答案底框
        var ansBoxH = card.AnswerLines.Count * 27f * s + (card.RubricLines.Count > 0 ? card.RubricLines.Count * 25f * s + 6f * s : 0f) + 24f * s;
        var ansTop = curY - 14f * s;
        var ansRect = new SKRect(padX, ansTop, padX + innerW, ansTop + ansBoxH);
        using var ansBg = new SKPaint { Color = HomeworkReportCanvasHelpers.CardTintBlue, IsAntialias = true };
        using var ansBar = new SKPaint { Color = HomeworkReportCanvasHelpers.PrimaryBlue, IsAntialias = true };
        canvas.DrawRoundRect(ansRect, 8f * s, 8f * s, ansBg);
        canvas.DrawRect(new SKRect(ansRect.Left, ansRect.Top + 6f * s, ansRect.Left + 5f * s, ansRect.Bottom - 6f * s), ansBar);

        using var answerFont = new SKFont(typeface, 18.5f * s) { Embolden = true };
        using var listFont = new SKFont(typeface, 18f * s);
        var ay = ansTop + 30f * s;
        foreach (var line in card.AnswerLines)
        {
            canvas.DrawText(line, padX + 18f * s, ay, answerFont, darkPaint);
            ay += 27f * s;
        }
        if (card.RubricLines.Count > 0)
        {
            ay += 4f * s;
            foreach (var line in card.RubricLines)
            {
                canvas.DrawText(line, padX + 18f * s, ay, listFont, softPaint);
                ay += 25f * s;
            }
        }

        // 做错 / 答对学生名单
        var listY = ansRect.Bottom + 32f * s;
        using var listHeadFont = new SKFont(typeface, 18f * s) { Embolden = true };
        var headingColor = q.WrongStudents.Count > 0 && (card.MajorityMode == ReportWrongListMajorityMode.AlwaysListWrong || !q.IsMajorityWrong)
            ? redPaint
            : (q.WrongStudents.Count == 0 ? new SKPaint { Color = HomeworkReportCanvasHelpers.PassGreen, IsAntialias = true } : mutedPaint);
        try
        {
            canvas.DrawText(card.StudentListHeading, padX, listY, listHeadFont, headingColor);
        }
        finally
        {
            if (!ReferenceEquals(headingColor, redPaint) && !ReferenceEquals(headingColor, mutedPaint))
                headingColor.Dispose();
        }
        listY += 27f * s;
        foreach (var line in card.StudentListLines)
        {
            canvas.DrawText(line, padX, listY, listFont, darkPaint);
            listY += 26f * s;
        }
    }

    private static float DrawPill(
        SKCanvas canvas, float x, float y, string text, SKColor bg, SKColor fg, SKFont font, float s)
    {
        var padX = 10f * s;
        var w = font.MeasureText(text) + padX * 2f;
        var h = 26f * s;
        using var bgPaint = new SKPaint { Color = bg, IsAntialias = true };
        using var fgPaint = new SKPaint { Color = fg, IsAntialias = true };
        canvas.DrawRoundRect(new SKRect(x, y, x + w, y + h), 5f * s, 5f * s, bgPaint);
        canvas.DrawText(text, x + padX, y + 19f * s, font, fgPaint);
        return w;
    }
}
