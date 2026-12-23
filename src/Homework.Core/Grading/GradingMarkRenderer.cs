using System.Globalization;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 在作业页上落笔：采用手写笔锋风格批阅符号（流畅带笔锋对勾、微弯交叉斜叉、斜撇半对与轻盈复核胶囊），
/// 带微透明纸色光晕以清晰覆盖在铅笔/黑笔字迹之上；已知学生作答框时直接把留痕打在答案位置，
/// 否则退回题框内偏右位置。坐标全部来自调用方像素矩形，不读文件、不联网。
/// </summary>
public static class GradingMarkRenderer
{
    public static readonly SKColor CorrectColor = new(46, 160, 67);
    public static readonly SKColor IncorrectColor = new(200, 60, 50);
    public static readonly SKColor PartialColor = new(217, 119, 87);
    public static readonly SKColor BlankColor = new(130, 130, 130);
    public static readonly SKColor ReviewColor = new(130, 130, 130);
    public static readonly SKColor ManualReviewColor = new(217, 119, 87);

    private static readonly SKColor HaloPaperColor = new(250, 249, 245, 170);
    private static readonly SKColor ReviewPillBg = new(253, 244, 236, 236);
    private static readonly SKColor ScorePillBg = new(255, 255, 255, 235);

    /// <summary>
    /// 统一锚点定位：优先落到 <paramref name="answerBox"/>（学生手写答案末尾 ~78% 处），
    /// 未提供时落在 <paramref name="box"/> 题框内右侧作答区，并安全夹在页面以内。
    /// </summary>
    public static (int X, int Y, int Radius) ResolveAnchor(
        SKRectI box,
        SKRectI? answerBox,
        int pageWidth,
        int pageHeight = int.MaxValue)
    {
        pageWidth = Math.Max(1, pageWidth);
        var safeHeight = pageHeight <= 0 ? int.MaxValue : pageHeight;
        var radius = Math.Max(16, (int)Math.Round(pageWidth * 0.012d));

        int targetX;
        int targetY;
        if (answerBox is { Width: >= 2, Height: >= 2 } ans)
        {
            // 直接打在学生作答位置（覆盖作答主体偏右末端，清晰却不遮死前半部过程）。
            targetX = ans.Left + (int)Math.Round(ans.Width * 0.78d);
            targetY = ans.Top + (int)Math.Round(ans.Height * 0.46d);
        }
        else
        {
            targetX = box.Width >= radius * 3
                ? box.Right - radius - 8
                : box.Right;
            targetY = box.Height > 0
                ? box.Top + Math.Min((int)Math.Round(box.Height * 0.48d), radius + 14)
                : box.Top + radius + 6;
        }

        var cx = pageWidth < radius * 2 + 12
            ? Math.Clamp(targetX, 0, Math.Max(0, pageWidth - 1))
            : Math.Clamp(targetX, radius + 4, pageWidth - radius - 8);

        int cy;
        if (safeHeight == int.MaxValue)
            cy = Math.Max(radius + 4, targetY);
        else if (safeHeight < radius * 2 + 12)
            cy = Math.Clamp(targetY, 0, Math.Max(0, safeHeight - 1));
        else
            cy = Math.Clamp(targetY, radius + 4, safeHeight - radius - 8);

        return (cx, cy, radius);
    }

    /// <summary>
    /// 统一整题落笔入口：若大题包含 2 个及以上分项留痕（<see cref="GradingResult.SubMarks"/>），
    /// 则逐小问将 ✓ / ✕ / ✓/ 打到对应小题答案上，并在总结锚点处叠加整题分值与（若需）复核胶囊；
    /// 否则走既有单题落笔路径。
    /// </summary>
    public static void DrawResult(
        SKCanvas canvas,
        GradingResult result,
        int pageWidth,
        int pageHeight = int.MaxValue) =>
        DrawResult(canvas, result, pageWidth, pageHeight, style: null);

    /// <summary>
    /// 按指定留痕样式落笔：未传入 <paramref name="style"/> 时保持与既有版本完全一致的默认绿/橙/红笔锋与分数胶囊；
    /// 传入 <paramref name="style"/> 时使用所选笔迹形状、墨色、错题批注（正确答案 / 错因 / 步骤得分）与 +N / -N 给分。
    /// </summary>
    public static void DrawResult(
        SKCanvas canvas,
        GradingResult result,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle? style,
        bool answerCardMode = false) =>
        DrawResultCore(canvas, result, pageWidth, pageHeight, style, drawFrame: true, answerCardMode: answerCardMode);

    private static void DrawProcessFrame(
        SKCanvas canvas,
        GradingResult result,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle? style)
    {
        if (style?.ShowProcessGradingFrame != true) return;
        var box = result.Rect.ToPixelRect(pageWidth, pageHeight);
        if (box.Width < 8 || box.Height < 8) return;

        var frameManual = result.NeedsManualReview || result.Verdict == GradingVerdict.Unreadable;
        var frameColor = frameManual ? ManualReviewColor
            : result.Unstable ? ReviewColor
            : VerdictColor(result.Verdict, style);
        using var framePaint = new SKPaint
        {
            Color = frameColor.WithAlpha(125),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.2f, pageWidth * 0.0018f),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(box.Left, box.Top, box.Width, box.Height, 4f, 4f, framePaint);
    }

    private static void DrawResultCore(
        SKCanvas canvas,
        GradingResult result,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle? style,
        bool drawFrame,
        bool answerCardMode = false)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(result);

        var box = result.Rect.ToPixelRect(pageWidth, pageHeight);
        if (drawFrame)
            DrawProcessFrame(canvas, result, pageWidth, pageHeight, style);

        if (result.SubMarks is { Count: >= 2 } subMarks)
        {
            if (ShouldDrawChoiceColorBoxes(result, style, answerCardMode))
            {
                DrawChoiceColorBoxes(canvas, box, result, subMarks, pageWidth, pageHeight, style!);
                return;
            }

            var (fallbackX, fallbackY, baseR) = ResolveAnchor(box, null, pageWidth, pageHeight);
            var subRadius = Math.Max(14, (int)Math.Round(baseR * 0.88d));
            if (style is not null && box.Height > 0 && box.Height < subRadius * 2.1d)
                subRadius = Math.Clamp((int)Math.Round(box.Height * 0.44d), 8, subRadius);
            var rightmostAnchor = (X: int.MinValue, Y: 0);

            for (var i = 0; i < subMarks.Count; i++)
            {
                var sub = subMarks[i];
                // 空白未填的小空不画多余标记，确保只对真正有作答的每个填空/小问精准落笔。
                if (sub.Verdict == GradingVerdict.Blank) continue;

                var (sx, sy) = ResolveSubMarkAnchor(box, sub, i, subMarks.Count, subRadius, pageWidth, pageHeight);
                var subColor = sub.Verdict == GradingVerdict.Unreadable
                    ? ManualReviewColor
                    : VerdictColor(sub.Verdict, style);
                DrawPenStrokeMark(canvas, sx, sy, subRadius, sub.Verdict, subColor, style);
                if (style?.ShowSubQuestionScore == true)
                    DrawSubQuestionScoreTag(canvas, sx, sy, subRadius, sub, subMarks.Count, result, subColor, pageWidth);
                if (sx > rightmostAnchor.X || (sx == rightmostAnchor.X && sy > rightmostAnchor.Y))
                    rightmostAnchor = (sx, sy);
            }

            if (rightmostAnchor.X == int.MinValue)
                rightmostAnchor = (fallbackX, fallbackY);

            var manual = result.NeedsManualReview || result.Verdict == GradingVerdict.Unreadable;
            var summaryColor = manual ? ManualReviewColor
                : result.Unstable ? ReviewColor
                : VerdictColor(result.Verdict, style);

            var (sumX, sumY) = rightmostAnchor;
            var showCallout = style is null
                ? result.ShowScore
                : (style.ShouldDrawSingleScorePill || style.ShowMainQuestionScore) && (result.ShowScore || result.MaxScore.HasValue || style.ShowMainQuestionScore);

            if (manual || result.Unstable)
            {
                var pillLabel = manual ? "待人工审查" : "待复核";
                DrawReviewPillLabel(canvas, sumX, sumY, subRadius, pillLabel, summaryColor, pageWidth,
                    preferRightOfMark: true, hasScorePill: showCallout);
            }

            if (showCallout)
            {
                if (style?.ShowMainQuestionScore == true && !style.ShouldDrawSingleScorePill)
                    DrawMainQuestionScoreTag(canvas, sumX, sumY, subRadius, result, summaryColor, pageWidth, pageHeight);
                else
                    DrawScoreCalloutForResult(canvas, sumX, sumY, subRadius, result, summaryColor, pageWidth, pageHeight, style);
            }
            if (style is not null)
                DrawResultAnnotation(canvas, box, sumX, sumY, subRadius, result, summaryColor, pageWidth, pageHeight, style, hasScorePill: showCallout);
            return;
        }

        var singleAnswer = result.AnswerRect is { IsUsableSubMark: true } directAns
            ? directAns
            : result.SubMarks?.FirstOrDefault(s => s.AnswerRect is { IsUsableSubMark: true })?.AnswerRect;
        SKRectI? answerBox = singleAnswer is { IsUsableSubMark: true } validAns
            ? validAns.ToPixelRect(pageWidth, pageHeight)
            : null;
        var (cx, cy, radius) = ResolveAnchor(box, answerBox, pageWidth, pageHeight);
        // 紧凑单行填空格（如 21–25、66–75、76–80）自动收小笔锋半径，避免勾叉跨行压到邻空。
        var effectiveRadius = style is not null && box.Height > 0 && box.Height < radius * 2.1d
            ? Math.Clamp((int)Math.Round(box.Height * 0.44d), 8, radius)
            : radius;
        var isManual = result.NeedsManualReview || result.Verdict == GradingVerdict.Unreadable;
        var color = isManual ? ManualReviewColor
            : result.Unstable ? ReviewColor
            : VerdictColor(result.Verdict, style);
        var drawSingleScore = style is null
            ? result.ShowScore
            : (style.ShouldDrawSingleScorePill || style.ShowMainQuestionScore) && (result.ShowScore || result.MaxScore.HasValue || style.ShowMainQuestionScore);

        if (isManual || result.Unstable)
        {
            var pillLabel = isManual ? "待人工审查" : "待复核";
            var onAnswer = answerBox is { Width: >= 2, Height: >= 2 };
            DrawReviewBadge(canvas, cx, cy, effectiveRadius, pillLabel, color, pageWidth, result.Verdict,
                preferRightOfMark: onAnswer, hasScorePill: drawSingleScore, style: style);
        }
        else
        {
            DrawPenStrokeMark(canvas, cx, cy, effectiveRadius, result.Verdict, color, style);
        }

        if (drawSingleScore)
        {
            if (style?.ShowMainQuestionScore == true && !style.ShouldDrawSingleScorePill)
                DrawMainQuestionScoreTag(canvas, cx, cy, effectiveRadius, result, color, pageWidth, pageHeight);
            else
                DrawScoreCalloutForResult(canvas, cx, cy, effectiveRadius, result, color, pageWidth, pageHeight, style);
        }
        if (style is not null)
            DrawResultAnnotation(canvas, box, cx, cy, effectiveRadius, result, color, pageWidth, pageHeight, style, hasScorePill: drawSingleScore);
    }

    /// <summary>
    /// 整页落笔入口：逐题按样式绘制勾叉与错题批注，并按 <paramref name="style"/> 在统一位置绘制
    /// 汇总制式（分数制 / 得分率 / 等级制）与批改日期；<paramref name="showSummaryBadge"/> 为 false 时
    /// （例如试卷/答题卡背面）仅画逐题标记，不画总分/得分率/等级制与批改日期。
    /// </summary>
    /// <summary>
    /// 统一解析一道批改结果的「实得分 / 满分」。
    /// 由于 AI 批改链路历史上将题面满分写入 <see cref="GradingResult.Score"/>（见 GradingBatchPrompt / HttpGradingEngine），
    /// 直接累加 Score 会把错题/空白/超时题误算成满分；此处按判定结果严格换算实得分，预览、导出与加减分胶囊共用同一口径。
    /// </summary>
    public static (double Earned, double Max) ResolveScores(GradingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.EssayReport is { } essay && essay.MaxScore > 0d)
        {
            var maxEssay = essay.MaxScore;
            var earnedEssay = result.Verdict is GradingVerdict.Blank or GradingVerdict.Unreadable
                ? 0d
                : Math.Clamp(essay.EarnedScore, 0d, maxEssay);
            return (Math.Max(0d, earnedEssay), Math.Max(0d, maxEssay));
        }

        var max = result.MaxScore is double explicitMax && explicitMax > 0d
            ? explicitMax
            : Math.Max(result.Score, 0d);

        double earned;
        switch (result.Verdict)
        {
            case GradingVerdict.Correct:
                earned = result.MaxScore is double cm && cm > 0d
                    ? (result.Score > 0d ? Math.Clamp(result.Score, 0d, cm) : cm)
                    : max;
                break;

            case GradingVerdict.Partial:
                if (result.Score > 0d && max > 0d && result.Score < max)
                {
                    earned = result.Score;
                }
                else if (result.SubMarks is { Count: >= 2 } subs && max > 0d)
                {
                    var units = subs.Sum(s => s.Verdict switch
                    {
                        GradingVerdict.Correct => 1d,
                        GradingVerdict.Partial => 0.5d,
                        _ => 0d,
                    });
                    earned = Math.Round(max * (units / subs.Count), 2);
                }
                else
                {
                    earned = Math.Round(max * 0.5d, 2);
                }
                break;

            default:
                // Incorrect / Blank / Unreadable 均不得计入满分
                earned = 0d;
                break;
        }

        return (Math.Max(0d, earned), Math.Max(0d, max));
    }

    /// <summary>判断是否应以答题卡「色块框选」方式直接框印选择题原填涂项。</summary>
    public static bool ShouldDrawChoiceColorBoxes(
        GradingResult result, GradingMarkStyle? style, bool answerCardMode = false)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (style is null || style.ChoiceMarkMode != GradingChoiceMarkMode.ColorBox) return false;
        if (result.SubMarks is not { Count: >= 2 }) return false;
        if (result.IsEssay) return false;
        if (result.IsObjective == true && (answerCardMode || GradingChoiceBubbleLocator.LooksLikeChoiceResult(result)))
            return true;
        return result.IsObjective != false && GradingChoiceBubbleLocator.LooksLikeChoiceResult(result);
    }

    private static void DrawChoiceColorBoxes(
        SKCanvas canvas,
        SKRectI box,
        GradingResult result,
        IReadOnlyList<GradingSubMark> subMarks,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style)
    {
        var safeHeight = pageHeight <= 0 ? int.MaxValue : pageHeight;
        var count = subMarks.Count;

        for (var i = 0; i < count; i++)
        {
            var sub = subMarks[i];
            if (sub.Verdict == GradingVerdict.Blank) continue;

            var targetRect = sub.AnswerRect is { IsUsableSubMark: true } subAns
                ? ToFloatPixelRect(subAns, pageWidth, safeHeight)
                : ResolveFallbackChoiceCellRect(box, i, count);
            if (targetRect.Width < 2f || targetRect.Height < 2f) continue;

            var subColor = sub.Verdict == GradingVerdict.Unreadable
                ? ManualReviewColor
                : VerdictColor(sub.Verdict, style);
            var minDim = Math.Min(targetRect.Width, targetRect.Height);
            var pad = Math.Clamp(minDim * 0.14f, 1.2f, 4f);
            var fillRect = new SKRect(
                Math.Max(0f, targetRect.Left - pad),
                Math.Max(0f, targetRect.Top - pad),
                Math.Min(pageWidth, targetRect.Right + pad),
                safeHeight == int.MaxValue ? targetRect.Bottom + pad : Math.Min(safeHeight, targetRect.Bottom + pad));
            var cornerR = Math.Clamp(minDim * 0.16f, 2f, 5f);
            var fillAlpha = sub.Verdict == GradingVerdict.Correct ? (byte)96 : (byte)112;
            var strokeW = Math.Clamp(minDim * 0.11f, 1.2f, 2.4f);

            using (var fill = new SKPaint
            {
                Color = subColor.WithAlpha(fillAlpha),
                Style = SKPaintStyle.Fill,
                IsAntialias = true,
            })
            {
                canvas.DrawRoundRect(fillRect, cornerR, cornerR, fill);
            }

            using (var stroke = new SKPaint
            {
                Color = subColor.WithAlpha(232),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeW,
                IsAntialias = true,
            })
            {
                canvas.DrawRoundRect(fillRect, cornerR, cornerR, stroke);
            }
        }

        // 块级角标：放在涂卡区右上角，不压住任何选项气泡。
        var (earned, max) = ResolveScores(result);
        var manual = result.NeedsManualReview || result.Verdict == GradingVerdict.Unreadable;
        var summaryColor = manual ? ManualReviewColor
            : result.Unstable ? ReviewColor
            : VerdictColor(result.Verdict, style);

        string? cornerText = null;
        SKColor cornerColor = summaryColor;
        if (style.ShouldDrawSingleScorePill)
        {
            if (style.ScoreCalloutMode == GradingScoreCalloutMode.DeductedPoints && max > 0d)
            {
                var deducted = Math.Max(0d, max - earned);
                if (deducted > 0.001d)
                {
                    cornerText = $"-{deducted:0.##}";
                    cornerColor = GradingMarkStyle.ResolveColor(style.IncorrectColor);
                }
            }
            else if (style.ScoreCalloutMode == GradingScoreCalloutMode.EarnedPoints)
            {
                cornerText = earned > 0d ? $"+{earned:0.##}" : "0";
            }
        }
        else if (style.ShowMainQuestionScore)
        {
            cornerText = max > 0d ? $"{earned:0.##}/{max:0.##}" : $"{earned:0.##}";
        }

        if (!string.IsNullOrEmpty(cornerText))
            DrawChoiceBlockCornerText(canvas, box, cornerText, cornerColor, pageWidth, safeHeight);

        if (manual || result.Unstable)
        {
            var pillLabel = manual ? "待人工审查" : "待复核";
            var radius = Math.Max(14, (int)Math.Round(pageWidth * 0.011d));
            DrawReviewPillLabel(canvas, box.Left + radius, Math.Max(radius + 4, box.Top - radius), radius,
                pillLabel, summaryColor, pageWidth, preferRightOfMark: false, hasScorePill: false);
        }

        if (style.ShowObjectiveCorrectAnswer &&
            result.Verdict is GradingVerdict.Incorrect or GradingVerdict.Partial &&
            !string.IsNullOrWhiteSpace(result.CorrectAnswer) &&
            pageWidth >= 220)
        {
            var note = $"正解：{result.CorrectAnswer.Trim()}";
            DrawChoiceBlockBottomNote(canvas, box, note, summaryColor, pageWidth, safeHeight);
        }
    }

    private static SKRect ToFloatPixelRect(Homework.Core.Recognition.NormalizedRect r, int pageWidth, int safeHeight)
    {
        var c = r.Clamp();
        var hBase = safeHeight == int.MaxValue ? pageWidth : safeHeight;
        return new SKRect(
            (float)(c.X * pageWidth),
            (float)(c.Y * hBase),
            (float)((c.X + c.Width) * pageWidth),
            (float)((c.Y + c.Height) * hBase));
    }

    private static SKRect ResolveFallbackChoiceCellRect(SKRectI box, int index, int totalCount)
    {
        var count = Math.Max(1, totalCount);
        var rows = count % 5 == 0 && count / 5 <= 6 ? 5 : Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count)));
        var cols = Math.Max(1, (int)Math.Ceiling(count / (double)rows));
        var ci = index / rows;
        var ri = index % rows;
        var cellW = box.Width / (float)cols;
        var cellH = box.Height / (float)rows;
        var boxW = Math.Clamp(cellW * 0.30f, 10f, 28f);
        var boxH = Math.Clamp(cellH * 0.62f, 8f, 22f);
        var cx = box.Left + (ci + 0.62f) * cellW;
        var cy = box.Top + (ri + 0.50f) * cellH;
        return new SKRect(cx - boxW / 2f, cy - boxH / 2f, cx + boxW / 2f, cy + boxH / 2f);
    }

    private static void DrawChoiceBlockCornerText(
        SKCanvas canvas, SKRectI box, string text, SKColor color, int pageWidth, int safeHeight)
    {
        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        var size = Math.Clamp(box.Height * 0.24f, 14f, 26f);
        using var font = new SKFont(typeface) { Size = size, Embolden = true };
        var tw = font.MeasureText(text);
        var th = font.Metrics.Descent - font.Metrics.Ascent;
        var tx = Math.Clamp(box.Right - tw - 2f, 4f, Math.Max(4f, pageWidth - tw - 4f));
        var ty = box.Top - 2f;
        if (ty - th < 2f) ty = Math.Min(safeHeight - 4f, box.Top + th + 2f);

        using var halo = new SKPaint
        {
            Color = new SKColor(255, 255, 255, 245),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(3.4f, size * 0.26f),
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var ink = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, tx, ty, font, halo);
        canvas.DrawText(text, tx, ty, font, ink);
    }

    private static void DrawChoiceBlockBottomNote(
        SKCanvas canvas, SKRectI box, string text, SKColor color, int pageWidth, int safeHeight)
    {
        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        var fontSize = Math.Clamp(pageWidth * 0.0085f, 9.5f, 13f);
        using var font = new SKFont(typeface) { Size = fontSize };
        var maxW = Math.Max(60f, Math.Min(pageWidth - 12f, Math.Max(box.Width * 1.15f, 140f)));
        var clipped = text.Length > 48 ? text[..47] + "…" : text;
        var tw = Math.Min(maxW, font.MeasureText(clipped));
        var th = font.Metrics.Descent - font.Metrics.Ascent;
        var padX = 5f;
        var padY = 2.5f;
        var pw = tw + padX * 2f;
        var ph = th + padY * 2f;
        var px = Math.Clamp((float)box.Left, 4f, Math.Max(4f, pageWidth - pw - 4f));
        var py = box.Bottom + 3f;
        if (safeHeight != int.MaxValue && py + ph > safeHeight - 2f)
            py = Math.Max(2f, box.Top - ph - 3f);

        var rect = new SKRect(px, py, px + pw, py + ph);
        using var bg = new SKPaint { Color = new SKColor(255, 252, 248, 232), IsAntialias = true };
        using var border = new SKPaint { Color = color.WithAlpha(165), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        using var ink = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawRoundRect(rect, 3f, 3f, bg);
        canvas.DrawRoundRect(rect, 3f, 3f, border);
        canvas.Save();
        canvas.ClipRect(rect);
        canvas.DrawText(clipped, px + padX, py + padY - font.Metrics.Ascent, font, ink);
        canvas.Restore();
    }

    public static void DrawPage(
        SKCanvas canvas,
        IReadOnlyDictionary<string, GradingResult> grading,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle? style = null,
        DateTimeOffset? gradedAt = null,
        bool showSummaryBadge = true,
        GradingStudentStampInfo? studentInfo = null,
        IReadOnlyList<GradingResult>? summaryResults = null,
        bool? showStudentInfo = null,
        bool answerCardMode = false)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(grading);

        var orderedResults = grading
            .OrderBy(pair => pair.Key, GradingStatistics.QuestionIdComparer)
            .Select(pair => pair.Value)
            .ToList();

        // 严格三层绘制顺序（Z-order）：
        // Layer 1（底层）：全部过程批改框，避免后画题框压住前题的勾叉或批注胶囊；
        // Layer 2（中层）：按自然题号顺序（1, 2, ..., 9, 10）绘制全部勾叉、小题/大题得分与错因批注；
        // Layer 3（顶层）：首页统一绘制学生基础信息与作业汇总角标。
        if (style?.ShowProcessGradingFrame == true)
        {
            foreach (var result in orderedResults)
                DrawProcessFrame(canvas, result, pageWidth, pageHeight, style);
        }

        foreach (var result in orderedResults)
        {
            DrawResultCore(canvas, result, pageWidth, pageHeight, style, drawFrame: false, answerCardMode: answerCardMode);
        }

        var drawSummary = showSummaryBadge;
        var drawStudentInfo = showStudentInfo ?? showSummaryBadge;
        if ((!drawSummary && !drawStudentInfo) || style is null) return;

        var badgeSource = summaryResults is { Count: > 0 } ? summaryResults : grading.Values.ToArray();
        if (badgeSource.Count == 0) return;

        var effectiveDate = gradedAt ?? badgeSource.Max(r => r.GradedAt);
        if (drawStudentInfo)
            DrawStudentInfoBadge(canvas, studentInfo, pageWidth, pageHeight, style, effectiveDate);
        if (drawSummary)
            DrawPageSummaryBadge(canvas, badgeSource, pageWidth, pageHeight, style, effectiveDate);
    }

    /// <summary>学生基础信息角标（姓名 / 学号 / 打印日期）的统一几何测量结果。</summary>
    public readonly record struct StudentInfoBadgeLayout(
        SKRect Bounds,
        string PrimaryLine,
        string DateLine,
        float FontSize,
        float DateFontSize,
        SKColor BorderColor,
        SKColor TextColor,
        float Scale = 1f);

    public static StudentInfoBadgeLayout? MeasureStudentInfoBadge(
        GradingStudentStampInfo? studentInfo,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        DateTimeOffset? gradedAt = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (pageWidth < 200 || pageHeight <= 0) return null;
        if (!style.HasStudentIdentityItems) return null;

        var primaryParts = new List<string>(2);
        if (style.ShowStudentName)
        {
            var name = string.IsNullOrWhiteSpace(studentInfo?.Name) ? "未匹配" : studentInfo!.Name!.Trim();
            primaryParts.Add($"姓名：{name}");
        }
        if (style.ShowStudentNumber)
        {
            var num = string.IsNullOrWhiteSpace(studentInfo?.Number) ? "—" : studentInfo!.Number!.Trim();
            primaryParts.Add($"学号：{num}");
        }

        var primaryLine = string.Join("   ", primaryParts);
        var dateLine = style.ShowGradedDate
            ? (gradedAt ?? DateTimeOffset.Now).ToString("yyyy.MM.dd", CultureInfo.InvariantCulture)
            : string.Empty;
        if (string.IsNullOrEmpty(primaryLine) && string.IsNullOrEmpty(dateLine)) return null;

        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return null;

        var scale = (float)style.EffectiveStudentInfoScale;
        var fontSize = Math.Max(9f, pageWidth * 0.0175f * scale);
        var dateFontSize = Math.Max(8f, pageWidth * 0.0145f * scale);
        var padX = 10f * scale;
        var padY = 6f * scale;
        var lineGap = 4f * scale;
        float maxW = 0f, totalH = 0f;

        if (!string.IsNullOrEmpty(primaryLine))
        {
            using var f = new SKFont(typeface) { Size = fontSize, Embolden = true };
            maxW = Math.Max(maxW, f.MeasureText(primaryLine));
            totalH += fontSize + 2f * scale;
        }
        if (!string.IsNullOrEmpty(dateLine))
        {
            using var df = new SKFont(typeface) { Size = dateFontSize };
            maxW = Math.Max(maxW, df.MeasureText(dateLine));
            if (totalH > 0f) totalH += lineGap;
            totalH += dateFontSize + 2f * scale;
        }

        var blockW = maxW + padX * 2f;
        var blockH = totalH + padY * 2f;
        const float edgePad = 6f;

        float blockLeft, blockTop;
        if (style.HasCustomStudentInfoAnchor)
        {
            var cx = (float)Math.Clamp(style.StudentInfoAnchorX!.Value, 0d, 1d) * pageWidth;
            var cy = (float)Math.Clamp(style.StudentInfoAnchorY!.Value, 0d, 1d) * pageHeight;
            blockLeft = Math.Clamp(cx - blockW / 2f, edgePad, Math.Max(edgePad, pageWidth - blockW - edgePad));
            blockTop = Math.Clamp(cy - blockH / 2f, edgePad, Math.Max(edgePad, pageHeight - blockH - edgePad));
        }
        else
        {
            blockLeft = Math.Max(edgePad, Math.Max(22f, pageWidth * 0.048f));
            blockTop = Math.Max(edgePad, Math.Max(24f, pageHeight * 0.055f) - 4f);
        }

        var borderColor = GradingMarkStyle.ResolveColor(style.CorrectColor);
        var textColor = new SKColor(38, 42, 38);
        return new StudentInfoBadgeLayout(
            new SKRect(blockLeft, blockTop, blockLeft + blockW, blockTop + blockH),
            primaryLine,
            dateLine,
            fontSize,
            dateFontSize,
            borderColor,
            textColor,
            scale);
    }

    /// <summary>
    /// 整页汇总角标（分数制 / 得分率 / 等级制 / 错误作答数 / 正确率及可选批改日期）的统一几何测量结果。
    /// 渲染器与交互拖动/缩放层共用同一套布局计算，确保所见即导出所得。
    /// </summary>
    public readonly record struct SummaryBadgeLayout(
        SKRect Bounds,
        SKRect HaloRect,
        float SummaryX,
        float BaselineY,
        float SummaryFontSize,
        string SummaryText,
        string DateText,
        float DateX,
        float DateY,
        float DateFontSize,
        SKColor BadgeColor,
        IReadOnlyList<string>? DetailChips = null,
        bool UseChipBox = false,
        float Scale = 1f,
        bool IsHandwritten = false);

    public static SummaryBadgeLayout? MeasurePageSummaryBadge(
        IEnumerable<GradingResult> results,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        DateTimeOffset? gradedAt = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(style);
        if (pageWidth < 200 || pageHeight <= 0) return null;

        var list = results as IReadOnlyCollection<GradingResult> ?? results.ToList();
        if (list.Count == 0) return null;

        var earned = 0d;
        var total = 0d;
        foreach (var item in list)
        {
            var (itemEarned, itemMax) = ResolveScores(item);
            earned += itemEarned;
            total += itemMax;
        }
        if (total <= 0d) total = 100d;
        var wrongCount = list.Count(r => r.Verdict == GradingVerdict.Incorrect);
        var correctCount = list.Count(r => r.Verdict == GradingVerdict.Correct);
        var accuracyPct = list.Count > 0 ? Math.Clamp(correctCount * 100d / list.Count, 0d, 100d) : 0d;
        var scoreRatePct = total > 0d ? Math.Clamp(earned / total * 100d, 0d, 999d) : 0d;

        // 当启用了学生基础信息块时，打印日期随学生信息块一起展示，不重复画在汇总角标下。
        var effectiveDate = gradedAt ?? list.Max(r => r.GradedAt);
        var dateText = style.ShowGradedDate && !style.HasStudentIdentityItems
            ? effectiveDate.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture)
            : string.Empty;

        var chips = new List<string>();
        string summaryText = string.Empty;
        var useChipBox = false;

        if (style.HasCustomSummaryItems)
        {
            if (style.ShowSummaryScore) chips.Add($"总分 {earned:0.##}");
            if (style.ShowSummaryGrade) chips.Add(total > 0d ? style.ResolveGradeLabel(earned / total) : "—");
            if (style.ShowSummaryWrongCount) chips.Add($"错误作答:{wrongCount}个");
            if (style.ShowSummaryAccuracyRate) chips.Add($"正确率:{accuracyPct:0}%");
            if (style.ShowSummaryScoreRate) chips.Add($"得分率:{scoreRatePct:0}%");

            if (chips.Count == 1 && !style.ShowSummaryWrongCount && !style.ShowSummaryAccuracyRate && !style.ShowSummaryScoreRate)
            {
                summaryText = style.ShowSummaryScore
                    ? $"{earned:0.##}"
                    : (total > 0d ? style.ResolveGradeLabel(earned / total) : "—");
            }
            else if (chips.Count == 1 && style.ShowSummaryScoreRate)
            {
                summaryText = total > 0d ? $"{scoreRatePct:0}%" : "—";
            }
            else if (chips.Count > 0)
            {
                useChipBox = true;
                summaryText = string.Join("  ", chips);
            }
        }
        else
        {
            summaryText = style.FormatSummaryText(earned, total);
        }

        if (string.IsNullOrEmpty(summaryText) && string.IsNullOrEmpty(dateText)) return null;

        var badgeColor = GradingMarkStyle.ResolveColor(style.IncorrectColor);
        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return null;

        var scale = (float)style.EffectiveSummaryScale;
        var bigFontSize = useChipBox
            ? Math.Max(10f, pageWidth * 0.021f * scale)
            : Math.Max(18f, pageWidth * 0.068f * scale);
        var dateFontSize = Math.Max(8.5f, pageWidth * 0.017f * scale);
        var isHandwritten = !useChipBox && !string.IsNullOrEmpty(summaryText);
        float summaryBoxW = 0f, summaryBoxH = 0f, dateW = 0f, dateGap = 0f, dateH = 0f;
        var padX = 8f * scale;
        var padTop = 6f * scale;
        var padBottom = 6f * scale;
        float inkBottomOffset = 0f;

        if (useChipBox)
        {
            using var chipFont = new SKFont(typeface) { Size = bigFontSize, Embolden = true };
            var maxLineW = Math.Max(220f * scale, pageWidth * Math.Min(0.86f, 0.44f * Math.Max(1f, scale)));
            float rowW = 0f, maxRowW = 0f;
            var rows = 1;
            var chipPadX = 10f * scale;
            var chipGapX = 8f * scale;
            var chipGapY = 6f * scale;
            var chipH = bigFontSize + 10f * scale;

            foreach (var chip in chips)
            {
                var cw = chipFont.MeasureText(chip) + chipPadX * 2f;
                if (rowW > 0f && rowW + chipGapX + cw > maxLineW)
                {
                    maxRowW = Math.Max(maxRowW, rowW);
                    rowW = cw;
                    rows++;
                }
                else
                {
                    rowW = rowW == 0f ? cw : rowW + chipGapX + cw;
                }
            }
            maxRowW = Math.Max(maxRowW, rowW);
            summaryBoxW = maxRowW + 12f * scale;
            summaryBoxH = rows * chipH + (rows - 1) * chipGapY + 12f * scale;
        }
        else if (!string.IsNullOrEmpty(summaryText))
        {
            using var handFace = HandwrittenScoreRenderer.ResolveHandwrittenCjkTypeface();
            var hwMetrics = HandwrittenScoreRenderer.Measure(summaryText, bigFontSize, handFace);
            padX = Math.Max(10f, bigFontSize * 0.21f);
            padTop = Math.Max(6f, bigFontSize * 0.11f);
            padBottom = Math.Max(6f, bigFontSize * 0.09f);
            inkBottomOffset = hwMetrics.InkBottomOffset;
            summaryBoxW = hwMetrics.Width + padX * 2f;
            summaryBoxH = hwMetrics.Height + padTop + padBottom;
        }

        if (!string.IsNullOrEmpty(dateText))
        {
            using var dateFace = HandwrittenScoreRenderer.ResolveHandwrittenCjkTypeface() ?? typeface;
            using var dateFont = new SKFont(dateFace) { Size = dateFontSize };
            dateW = dateFont.MeasureText(dateText) + 4f * scale;
            dateGap = string.IsNullOrEmpty(summaryText) ? 0f : 5f * scale;
            dateH = dateFontSize + 4f * scale;
        }

        var blockW = Math.Max(summaryBoxW, dateW + 4f * scale);
        var blockH = summaryBoxH + dateGap + dateH;
        const float edgePad = 6f;

        float blockLeft, blockTop;
        var hasCustom = style.HasCustomSummaryAnchor;
        if (hasCustom)
        {
            var centerX = (float)Math.Clamp(style.SummaryAnchorX!.Value, 0d, 1d) * pageWidth;
            var centerY = (float)Math.Clamp(style.SummaryAnchorY!.Value, 0d, 1d) * pageHeight;
            blockLeft = Math.Clamp(centerX - blockW / 2f, edgePad, Math.Max(edgePad, pageWidth - blockW - edgePad));
            blockTop = Math.Clamp(centerY - blockH / 2f, edgePad, Math.Max(edgePad, pageHeight - blockH - edgePad));
        }
        else
        {
            var rightMargin = Math.Max(22f, pageWidth * 0.048f);
            blockTop = Math.Max(24f, pageHeight * 0.055f) - 4f;
            blockLeft = Math.Max(edgePad, pageWidth - rightMargin + 8f - blockW);
        }

        var cursorTop = blockTop;
        var haloRect = SKRect.Empty;
        float summaryX = blockLeft, baselineY = blockTop;

        if (!string.IsNullOrEmpty(summaryText))
        {
            var summaryLeft = hasCustom
                ? blockLeft + (blockW - summaryBoxW) / 2f
                : blockLeft + (blockW - summaryBoxW);
            summaryX = summaryLeft + (useChipBox ? 6f * scale : padX);
            baselineY = useChipBox ? cursorTop + 6f * scale : cursorTop + padTop + inkBottomOffset;
            haloRect = new SKRect(summaryLeft, cursorTop, summaryLeft + summaryBoxW, cursorTop + summaryBoxH);
            cursorTop = haloRect.Bottom + dateGap;
        }

        float dateX = blockLeft, dateY = cursorTop + dateFontSize;
        if (!string.IsNullOrEmpty(dateText))
        {
            dateX = hasCustom
                ? blockLeft + (blockW - dateW) / 2f
                : blockLeft + blockW - 6f * scale - dateW;
            dateY = cursorTop + dateFontSize;
        }

        var bounds = new SKRect(blockLeft, blockTop, blockLeft + blockW, blockTop + blockH);
        return new SummaryBadgeLayout(
            bounds, haloRect, summaryX, baselineY, bigFontSize,
            summaryText, dateText, dateX, dateY, dateFontSize, badgeColor,
            useChipBox ? chips : null, useChipBox, scale, isHandwritten);
    }

    /// <summary>单独将当前汇总角标（手写总分 / 得分率 / 等级制 / 多选汇总框 + 日期）渲染到紧凑透明位图，供交互拖动/缩放期间流畅显示。</summary>
    public static SKBitmap? RenderSummaryBadgeOnly(
        IEnumerable<GradingResult> results,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        DateTimeOffset? gradedAt = null,
        int padding = 0)
    {
        var list = results as IReadOnlyCollection<GradingResult> ?? results.ToList();
        if (list.Count == 0) return null;
        var effectiveDate = gradedAt ?? list.Max(r => r.GradedAt);
        if (MeasurePageSummaryBadge(list, pageWidth, pageHeight, style, effectiveDate) is not { } layout)
            return null;

        var pad = Math.Max(0, padding);
        var w = Math.Max(8, (int)Math.Ceiling(layout.Bounds.Width) + pad * 2);
        var h = Math.Max(8, (int)Math.Ceiling(layout.Bounds.Height) + pad * 2);
        var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-layout.Bounds.Left + pad, -layout.Bounds.Top + pad);
        DrawSummaryBadgeFromLayout(canvas, layout);
        return bmp;
    }

    /// <summary>单独将当前学生基础信息角标（姓名 / 学号 / 打印日期）渲染到紧凑透明位图，供交互拖动/缩放期间流畅显示。</summary>
    public static SKBitmap? RenderStudentInfoBadgeOnly(
        GradingStudentStampInfo? studentInfo,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        DateTimeOffset? gradedAt = null,
        int padding = 0)
    {
        if (MeasureStudentInfoBadge(studentInfo, pageWidth, pageHeight, style, gradedAt) is not { } layout)
            return null;

        var pad = Math.Max(0, padding);
        var w = Math.Max(8, (int)Math.Ceiling(layout.Bounds.Width) + pad * 2);
        var h = Math.Max(8, (int)Math.Ceiling(layout.Bounds.Height) + pad * 2);
        var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-layout.Bounds.Left + pad, -layout.Bounds.Top + pad);
        DrawStudentInfoBadgeFromLayout(canvas, layout);
        return bmp;
    }

    /// <summary>
    /// 计算第 <paramref name="index"/> 个小题的落笔坐标：优先直落该小问答案框，
    /// 若缺失（如空白小问或未回传局部坐标）则在题框内按横/竖排均匀分布，保证多小题永不叠在同一点。
    /// </summary>
    public static (int X, int Y) ResolveSubMarkAnchor(
        SKRectI box,
        GradingSubMark sub,
        int index,
        int totalCount,
        int radius,
        int pageWidth,
        int pageHeight = int.MaxValue)
    {
        if (sub.AnswerRect is { IsUsableSubMark: true } subAns)
        {
            var ansBox = subAns.ToPixelRect(pageWidth, pageHeight);
            var (ax, ay, _) = ResolveAnchor(box, ansBox, pageWidth, pageHeight);
            return (ax, ay);
        }

        pageWidth = Math.Max(1, pageWidth);
        var safeHeight = pageHeight <= 0 ? int.MaxValue : pageHeight;
        var count = Math.Max(1, totalCount);
        var ratio = (index + 0.5d) / count;
        int rawX;
        int rawY;
        if (box.Height >= box.Width * 0.45d)
        {
            rawX = box.Width >= radius * 3
                ? box.Right - radius - 10
                : box.Left + (int)Math.Round(box.Width * 0.78d);
            rawY = box.Top + (int)Math.Round(box.Height * (0.20d + 0.65d * ratio));
        }
        else
        {
            rawX = box.Left + (int)Math.Round(box.Width * (0.25d + 0.65d * ratio));
            rawY = box.Top + (int)Math.Round(box.Height * 0.55d);
        }

        var cx = pageWidth < radius * 2 + 12
            ? Math.Clamp(rawX, 0, Math.Max(0, pageWidth - 1))
            : Math.Clamp(rawX, radius + 4, pageWidth - radius - 8);
        var cy = safeHeight == int.MaxValue
            ? Math.Max(radius + 4, rawY)
            : safeHeight < radius * 2 + 12
                ? Math.Clamp(rawY, 0, Math.Max(0, safeHeight - 1))
                : Math.Clamp(rawY, radius + 4, safeHeight - radius - 8);
        return (cx, cy);
    }

    /// <summary>
    /// 画一枚老师手写风格的批阅留痕。<paramref name="needsManualReview"/> 优先级最高，
    /// 其次是 <paramref name="unstable"/>，两者都为假才画定论符号。
    /// </summary>
    public static void Draw(
        SKCanvas canvas,
        SKRectI box,
        GradingVerdict verdict,
        double? score,
        int pageWidth,
        bool unstable = false,
        bool needsManualReview = false,
        SKRectI? answerBox = null,
        int pageHeight = int.MaxValue)
    {
        var (cx, cy, radius) = ResolveAnchor(box, answerBox, pageWidth, pageHeight);
        var manual = needsManualReview || verdict == GradingVerdict.Unreadable;
        var color = manual ? ManualReviewColor
            : unstable ? ReviewColor
            : VerdictColor(verdict);

        if (manual || unstable)
        {
            var pillLabel = manual ? "待人工审查" : "待复核";
            var onAnswer = answerBox is { Width: >= 2, Height: >= 2 };
            DrawReviewBadge(canvas, cx, cy, radius, pillLabel, color, pageWidth, verdict,
                preferRightOfMark: onAnswer, hasScorePill: score.HasValue);
        }
        else
        {
            DrawPenStrokeMark(canvas, cx, cy, radius, verdict, color);
        }

        if (score.HasValue)
            DrawScorePill(canvas, cx, cy, radius, score.Value, color, pageWidth, pageHeight);
    }

    private static SKColor VerdictColor(GradingVerdict verdict, GradingMarkStyle? style = null) => verdict switch
    {
        GradingVerdict.Correct => style is null ? CorrectColor : GradingMarkStyle.ResolveColor(style.CorrectColor),
        GradingVerdict.Incorrect => style is null ? IncorrectColor : GradingMarkStyle.ResolveColor(style.IncorrectColor),
        GradingVerdict.Partial => style is null ? PartialColor : GradingMarkStyle.ResolveColor(style.PartialColor),
        GradingVerdict.Blank => BlankColor,
        _ => BlankColor,
    };

    private static void DrawPenStrokeMark(
        SKCanvas canvas,
        float cx,
        float cy,
        int radius,
        GradingVerdict verdict,
        SKColor color,
        GradingMarkStyle? style = null)
    {
        var u = Math.Max(8f, radius * 1.12f);
        var baseWidth = Math.Max(2.0f, radius * 0.22f);
        var haloExtra = Math.Max(2.4f, baseWidth * 0.9f);

        using var haloPaint = new SKPaint
        {
            Color = HaloPaperColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = baseWidth + haloExtra,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };

        using var inkPaint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = baseWidth,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };

        switch (verdict)
        {
            case GradingVerdict.Correct:
                DrawCheckmarkVariant(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint,
                    style?.CorrectStroke ?? CorrectMarkStroke.ClassicCheck);
                break;

            case GradingVerdict.Partial:
                DrawPartialVariant(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint,
                    style?.PartialStroke ?? PartialMarkStroke.CheckSlash);
                break;

            case GradingVerdict.Incorrect:
                DrawIncorrectVariant(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint,
                    style?.IncorrectStroke ?? IncorrectMarkStroke.Cross);
                break;

            case GradingVerdict.Blank:
                DrawBlankMark(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;

            case GradingVerdict.Unreadable:
                DrawReviewRingAndDot(canvas, cx, cy, radius, inkPaint);
                break;
        }
    }

    private static void DrawCheckmarkVariant(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint, CorrectMarkStroke variant)
    {
        switch (variant)
        {
            case CorrectMarkStroke.SoftCheck:
            {
                using var path = new SKPath();
                path.MoveTo(cx - 0.68f * u, cy + 0.02f * u);
                path.QuadTo(cx - 0.34f * u, cy + 0.36f * u, cx - 0.14f * u, cy + 0.44f * u);
                path.QuadTo(cx + 0.25f * u, cy + 0.04f * u, cx + 0.88f * u, cy - 0.56f * u);
                haloPaint.StrokeWidth = baseWidth * 1.15f + haloExtra;
                canvas.DrawPath(path, haloPaint);
                inkPaint.StrokeWidth = baseWidth * 1.15f;
                canvas.DrawPath(path, inkPaint);
                break;
            }
            case CorrectMarkStroke.CrispCheck:
            {
                using var path = new SKPath();
                path.MoveTo(cx - 0.62f * u, cy + 0.02f * u);
                path.LineTo(cx - 0.16f * u, cy + 0.46f * u);
                path.LineTo(cx + 0.86f * u, cy - 0.68f * u);
                haloPaint.StrokeWidth = baseWidth * 0.92f + haloExtra;
                canvas.DrawPath(path, haloPaint);
                inkPaint.StrokeWidth = baseWidth * 0.92f;
                canvas.DrawPath(path, inkPaint);
                break;
            }
            default:
                DrawCheckmarkPath(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;
        }
    }

    private static void DrawPartialVariant(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint, PartialMarkStroke variant)
    {
        switch (variant)
        {
            case PartialMarkStroke.SlashOnly:
            {
                using var slash = new SKPath();
                slash.MoveTo(cx + 0.52f * u, cy - 0.64f * u);
                slash.QuadTo(cx + 0.02f * u, cy + 0.04f * u, cx - 0.56f * u, cy + 0.66f * u);
                haloPaint.StrokeWidth = baseWidth * 1.02f + haloExtra;
                canvas.DrawPath(slash, haloPaint);
                inkPaint.StrokeWidth = baseWidth * 1.02f;
                canvas.DrawPath(slash, inkPaint);
                break;
            }
            case PartialMarkStroke.HalfCheck:
            {
                using var check = new SKPath();
                check.MoveTo(cx - 0.64f * u, cy + 0.02f * u);
                check.LineTo(cx - 0.18f * u, cy + 0.44f * u);
                check.LineTo(cx + 0.54f * u, cy - 0.28f * u);
                using var tick = new SKPath();
                tick.MoveTo(cx + 0.34f * u, cy - 0.50f * u);
                tick.LineTo(cx + 0.72f * u, cy - 0.12f * u);
                haloPaint.StrokeWidth = baseWidth * 0.95f + haloExtra;
                canvas.DrawPath(check, haloPaint);
                canvas.DrawPath(tick, haloPaint);
                inkPaint.StrokeWidth = baseWidth * 0.95f;
                canvas.DrawPath(check, inkPaint);
                canvas.DrawPath(tick, inkPaint);
                break;
            }
            default:
                DrawCheckmarkPath(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                DrawPartialSlash(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;
        }
    }

    private static void DrawIncorrectVariant(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint, IncorrectMarkStroke variant)
    {
        switch (variant)
        {
            case IncorrectMarkStroke.Circle:
            {
                var r = 0.64f * u;
                haloPaint.StrokeWidth = baseWidth * 0.98f + haloExtra;
                canvas.DrawOval(new SKRect(cx - r * 1.12f, cy - r * 0.92f, cx + r * 1.12f, cy + r * 0.92f), haloPaint);
                inkPaint.StrokeWidth = baseWidth * 0.98f;
                canvas.DrawOval(new SKRect(cx - r * 1.12f, cy - r * 0.92f, cx + r * 1.12f, cy + r * 0.92f), inkPaint);
                break;
            }
            case IncorrectMarkStroke.Backslash:
            {
                using var slash = new SKPath();
                slash.MoveTo(cx + 0.64f * u, cy - 0.62f * u);
                slash.QuadTo(cx - 0.02f * u, cy + 0.02f * u, cx - 0.68f * u, cy + 0.62f * u);
                haloPaint.StrokeWidth = baseWidth * 1.08f + haloExtra;
                canvas.DrawPath(slash, haloPaint);
                inkPaint.StrokeWidth = baseWidth * 1.08f;
                canvas.DrawPath(slash, inkPaint);
                break;
            }
            default:
                DrawIncorrectCross(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;
        }
    }

    private static void DrawReviewRingAndDot(SKCanvas canvas, float cx, float cy, int radius, SKPaint stroke)
    {
        var ringR = Math.Max(6f, radius * 0.54f);
        using var bg = new SKPaint { Color = ReviewPillBg, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawCircle(cx, cy, ringR, bg);
        canvas.DrawCircle(cx, cy, ringR, stroke);
        using var dot = new SKPaint { Color = stroke.Color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawCircle(cx, cy, Math.Max(3f, ringR * 0.42f), dot);
    }

    private static void DrawCheckmarkPath(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint)
    {
        // 手写笔锋：起笔略顿重 → 转折处自然圆弧 → 右上方渐细出锋收尖
        using var downPath = new SKPath();
        downPath.MoveTo(cx - 0.72f * u, cy - 0.08f * u);
        downPath.QuadTo(cx - 0.40f * u, cy + 0.16f * u, cx - 0.14f * u, cy + 0.46f * u);

        using var sweepPath = new SKPath();
        sweepPath.MoveTo(cx - 0.14f * u, cy + 0.46f * u);
        sweepPath.QuadTo(cx + 0.22f * u, cy - 0.04f * u, cx + 0.68f * u, cy - 0.47f * u);

        using var taperPath = new SKPath();
        taperPath.MoveTo(cx + 0.56f * u, cy - 0.36f * u);
        taperPath.QuadTo(cx + 0.76f * u, cy - 0.54f * u, cx + 0.94f * u, cy - 0.69f * u);

        using var tipPath = new SKPath();
        tipPath.MoveTo(cx + 0.84f * u, cy - 0.60f * u);
        tipPath.QuadTo(cx + 0.98f * u, cy - 0.72f * u, cx + 1.12f * u, cy - 0.83f * u);

        haloPaint.StrokeWidth = baseWidth * 1.14f + haloExtra;
        canvas.DrawPath(downPath, haloPaint);
        haloPaint.StrokeWidth = baseWidth * 0.96f + haloExtra;
        canvas.DrawPath(sweepPath, haloPaint);
        haloPaint.StrokeWidth = baseWidth * 0.74f + haloExtra * 0.85f;
        canvas.DrawPath(taperPath, haloPaint);
        haloPaint.StrokeWidth = baseWidth * 0.46f + haloExtra * 0.6f;
        canvas.DrawPath(tipPath, haloPaint);

        inkPaint.StrokeWidth = baseWidth * 1.14f;
        canvas.DrawPath(downPath, inkPaint);
        inkPaint.StrokeWidth = baseWidth * 0.96f;
        canvas.DrawPath(sweepPath, inkPaint);
        inkPaint.StrokeWidth = baseWidth * 0.74f;
        canvas.DrawPath(taperPath, inkPaint);
        inkPaint.StrokeWidth = baseWidth * 0.46f;
        canvas.DrawPath(tipPath, inkPaint);
    }

    private static void DrawPartialSlash(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint)
    {
        // 中国教师常用「半对」笔划：对勾右翼上加一记短斜撇
        using var slash = new SKPath();
        slash.MoveTo(cx + 0.18f * u, cy - 0.36f * u);
        slash.QuadTo(cx + 0.44f * u, cy - 0.15f * u, cx + 0.68f * u, cy + 0.06f * u);

        haloPaint.StrokeWidth = baseWidth * 0.90f + haloExtra;
        canvas.DrawPath(slash, haloPaint);
        inkPaint.StrokeWidth = baseWidth * 0.90f;
        canvas.DrawPath(slash, inkPaint);
    }

    private static void DrawIncorrectCross(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint)
    {
        // 微带弧度的手写斜叉：两撇错落交叉，中心保持干净饱满笔色，不打补丁洞
        using var mainSweep = new SKPath();
        mainSweep.MoveTo(cx + 0.68f * u, cy - 0.62f * u);
        mainSweep.QuadTo(cx + 0.04f * u, cy - 0.02f * u, cx - 0.72f * u, cy + 0.66f * u);

        using var counterSweep = new SKPath();
        counterSweep.MoveTo(cx - 0.62f * u, cy - 0.54f * u);
        counterSweep.QuadTo(cx + 0.02f * u, cy + 0.02f * u, cx + 0.66f * u, cy + 0.58f * u);

        haloPaint.StrokeWidth = baseWidth * 1.04f + haloExtra;
        canvas.DrawPath(mainSweep, haloPaint);
        haloPaint.StrokeWidth = baseWidth * 0.94f + haloExtra;
        canvas.DrawPath(counterSweep, haloPaint);

        inkPaint.StrokeWidth = baseWidth * 1.04f;
        canvas.DrawPath(mainSweep, inkPaint);
        inkPaint.StrokeWidth = baseWidth * 0.94f;
        canvas.DrawPath(counterSweep, inkPaint);
    }

    private static void DrawBlankMark(
        SKCanvas canvas, float cx, float cy, float u, float baseWidth, float haloExtra,
        SKPaint haloPaint, SKPaint inkPaint)
    {
        var r = 0.52f * u;
        haloPaint.StrokeWidth = Math.Max(2f, baseWidth * 0.72f) + haloExtra;
        canvas.DrawCircle(cx, cy, r, haloPaint);
        canvas.DrawLine(cx - 0.26f * u, cy, cx + 0.26f * u, cy, haloPaint);

        inkPaint.StrokeWidth = Math.Max(2f, baseWidth * 0.72f);
        canvas.DrawCircle(cx, cy, r, inkPaint);
        canvas.DrawLine(cx - 0.26f * u, cy, cx + 0.26f * u, cy, inkPaint);
    }

    private static void DrawReviewBadge(
        SKCanvas canvas, float cx, float cy, int radius, string label,
        SKColor color, int pageWidth, GradingVerdict verdict,
        bool preferRightOfMark = false, bool hasScorePill = false, GradingMarkStyle? style = null)
    {
        // 先在落点画轻量笔迹轮廓（部分对仍轻画半对勾，待审画细圈点），再在旁配纸色胶囊标签
        var u = Math.Max(14f, radius * 1.05f);
        var baseWidth = Math.Max(2.6f, radius * 0.18f);
        var haloExtra = Math.Max(3.2f, baseWidth * 0.85f);

        using (var halo = new SKPaint
        {
            Color = HaloPaperColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = baseWidth + haloExtra,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        })
        using (var stroke = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = baseWidth,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        })
        {
            if (verdict == GradingVerdict.Partial)
            {
                DrawPartialVariant(canvas, cx, cy, u, baseWidth, haloExtra, halo, stroke,
                    style?.PartialStroke ?? PartialMarkStroke.CheckSlash);
            }
            else
            {
                DrawReviewRingAndDot(canvas, cx, cy, radius, stroke);
            }
        }

        DrawReviewPillLabel(canvas, cx, cy, radius, label, color, pageWidth, preferRightOfMark, hasScorePill);
    }

    private static void DrawReviewPillLabel(
        SKCanvas canvas, float cx, float cy, int radius, string label,
        SKColor color, int pageWidth, bool preferRightOfMark, bool hasScorePill)
    {
        if (pageWidth < 140) return;

        var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using (typeface)
        using (var font = new SKFont(typeface) { Size = Math.Max(12f, radius * 0.92f) })
        {
            var textW = font.MeasureText(label);
            var textH = font.Metrics.Descent - font.Metrics.Ascent;
            var padX = Math.Max(6f, radius * 0.36f);
            var padY = Math.Max(3f, radius * 0.18f);
            var pillW = textW + padX * 2f;
            var pillH = textH + padY * 2f;

            float px;
            if (preferRightOfMark)
            {
                // 直接打在答案上时，学生字迹在左侧，复核胶囊优先摆在笔迹右侧空白处以免遮住原答案。
                px = cx + radius * 1.28f;
                if (px + pillW > pageWidth - 4f)
                    px = Math.Max(4f, cx - radius * 0.95f - pillW);
            }
            else
            {
                px = cx - radius * 0.85f - pillW;
                if (px < 4f) px = Math.Min(Math.Max(4f, pageWidth - pillW - 4f), cx + radius * 0.95f);
            }

            var py = preferRightOfMark && hasScorePill && px >= cx
                ? cy - pillH * 0.85f
                : cy - pillH / 2f;
            if (py < 2f) py = 2f;
            var rect = new SKRect(px, py, px + pillW, py + pillH);

            using (var fill = new SKPaint { Color = ReviewPillBg, Style = SKPaintStyle.Fill, IsAntialias = true })
                canvas.DrawRoundRect(rect, pillH / 2f, pillH / 2f, fill);
            using (var border = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(1f, radius / 14f),
                IsAntialias = true,
            })
                canvas.DrawRoundRect(rect, pillH / 2f, pillH / 2f, border);
            using (var textPaint = new SKPaint { Color = color, IsAntialias = true })
                canvas.DrawText(label, px + padX, py + padY - font.Metrics.Ascent, font, textPaint);
        }
    }

    private static void DrawScorePill(
        SKCanvas canvas, float cx, float cy, int radius, double score,
        SKColor color, int pageWidth, int pageHeight) =>
        DrawScorePillText(canvas, cx, cy, radius, score.ToString("G", CultureInfo.InvariantCulture), color, pageWidth, pageHeight);

    private static void DrawScoreCalloutForResult(
        SKCanvas canvas, float cx, float cy, int radius, GradingResult result,
        SKColor color, int pageWidth, int pageHeight, GradingMarkStyle? style)
    {
        var (earned, max) = ResolveScores(result);
        string text;
        if (style is null || style.ScoreCalloutMode == GradingScoreCalloutMode.None)
        {
            text = earned.ToString("0.##", CultureInfo.InvariantCulture);
        }
        else if (style.ScoreCalloutMode == GradingScoreCalloutMode.EarnedPoints)
        {
            text = earned > 0d ? $"+{earned:0.##}" : "0";
        }
        else
        {
            // DeductedPoints：已知满分时显示「-扣分」；无满分时仅在非全对题显示扣分提示。
            if (max > 0d)
            {
                var deducted = Math.Max(0d, max - earned);
                if (deducted <= 0.001d) return;
                text = $"-{deducted:0.##}";
            }
            else
            {
                if (result.Verdict == GradingVerdict.Correct) return;
                text = "−";
            }
        }

        DrawScorePillText(canvas, cx, cy, radius, text, color, pageWidth, pageHeight);
    }

    private static void DrawScorePillText(
        SKCanvas canvas, float cx, float cy, int radius, string text,
        SKColor color, int pageWidth, int pageHeight)
    {
        var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using (typeface)
        using (var font = new SKFont(typeface) { Size = Math.Max(14f, radius * 0.96f) })
        {
            var textW = font.MeasureText(text);
            var textH = font.Metrics.Descent - font.Metrics.Ascent;
            var padX = Math.Max(5f, radius * 0.28f);
            var padY = Math.Max(2f, radius * 0.12f);
            var pillW = textW + padX * 2f;
            var pillH = textH + padY * 2f;

            var maxRight = Math.Max(pillW + 2f, pageWidth - 3f);
            var sx = Math.Clamp(cx + radius * 0.38f, 2f, maxRight - pillW);
            var maxBottom = pageHeight is <= 0 or int.MaxValue
                ? float.MaxValue
                : Math.Max(pillH + 2f, pageHeight - 3f);
            var sy = Math.Clamp(cy + radius * 0.36f, 2f, maxBottom - pillH);

            var rect = new SKRect(sx, sy, sx + pillW, sy + pillH);

            using (var fill = new SKPaint { Color = ScorePillBg, Style = SKPaintStyle.Fill, IsAntialias = true })
                canvas.DrawRoundRect(rect, pillH / 2f, pillH / 2f, fill);
            using (var outline = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(1f, radius / 15f),
                IsAntialias = true,
            })
                canvas.DrawRoundRect(rect, pillH / 2f, pillH / 2f, outline);
            using (var textPaint = new SKPaint { Color = color, IsAntialias = true })
                canvas.DrawText(text, sx + padX, sy + padY - font.Metrics.Ascent, font, textPaint);
        }
    }

    private static void DrawResultAnnotation(
        SKCanvas canvas,
        SKRectI box,
        float cx,
        float cy,
        int radius,
        GradingResult result,
        SKColor color,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        bool hasScorePill = false)
    {
        if (result.Verdict is not (GradingVerdict.Incorrect or GradingVerdict.Partial)) return;
        if (pageWidth < 220) return;

        var notes = new List<string>();
        if (result.IsObjective is true)
        {
            if (style.ShowObjectiveCorrectAnswer && !string.IsNullOrWhiteSpace(result.CorrectAnswer))
                notes.Add($"正解：{result.CorrectAnswer.Trim()}");
        }
        else if (result.IsObjective is false)
        {
            if (style.ShowSubjectiveCorrectAnswer && !string.IsNullOrWhiteSpace(result.CorrectAnswer))
                notes.Add($"正解：{result.CorrectAnswer.Trim()}");
            if (style.ShowSubjectiveErrorReason && !string.IsNullOrWhiteSpace(result.Reason))
                notes.Add($"错因：{result.Reason.Trim()}");
            if (style.ShowStepScores && !string.IsNullOrWhiteSpace(result.StepBreakdown))
                notes.Add($"步骤：{result.StepBreakdown.Trim()}");
        }
        else
        {
            // 模型未显式标注题型时，不再按题框高度猜测丢弃用户勾选的正解 / 错因 / 步骤得分。
            if ((style.ShowObjectiveCorrectAnswer || style.ShowSubjectiveCorrectAnswer)
                && !string.IsNullOrWhiteSpace(result.CorrectAnswer))
                notes.Add($"正解：{result.CorrectAnswer.Trim()}");
            if (style.ShowSubjectiveErrorReason && !string.IsNullOrWhiteSpace(result.Reason))
                notes.Add($"错因：{result.Reason.Trim()}");
            if (style.ShowStepScores && !string.IsNullOrWhiteSpace(result.StepBreakdown))
                notes.Add($"步骤：{result.StepBreakdown.Trim()}");
        }

        if (notes.Count == 0) return;
        var text = string.Join("  ", notes);
        if (text.Length > 42) text = text[..41] + "…";

        var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using (typeface)
        using (var font = new SKFont(typeface) { Size = Math.Max(11f, radius * 0.72f) })
        {
            var textW = font.MeasureText(text);
            var textH = font.Metrics.Descent - font.Metrics.Ascent;
            var padX = 6f;
            var padY = 3f;
            var pillW = Math.Min(pageWidth - 12f, textW + padX * 2f);
            var pillH = textH + padY * 2f;

            // 有单题给分药丸（+N / -N）时下移避让，确保互不遮挡。
            var tx = hasScorePill
                ? Math.Clamp(cx - radius * 0.2f, 6f, Math.Max(6f, pageWidth - pillW - 6f))
                : cx + radius * 1.15f;
            if (tx + pillW > pageWidth - 6f)
                tx = Math.Max(6f, box.Left + 8f);
            var verticalOffset = hasScorePill ? radius * 2.05f : radius * 0.85f;
            var ty = Math.Clamp(cy + verticalOffset, 4f,
                pageHeight is <= 0 or int.MaxValue ? cy + verticalOffset : Math.Max(4f, pageHeight - pillH - 4f));

            var rect = new SKRect(tx, ty, tx + pillW, ty + pillH);
            using var bg = new SKPaint { Color = new SKColor(255, 252, 248, 232), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var border = new SKPaint { Color = color.WithAlpha(150), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
            using var ink = new SKPaint { Color = color, IsAntialias = true };
            canvas.DrawRoundRect(rect, 4f, 4f, bg);
            canvas.DrawRoundRect(rect, 4f, 4f, border);
            canvas.Save();
            canvas.ClipRect(rect);
            canvas.DrawText(text, tx + padX, ty + padY - font.Metrics.Ascent, font, ink);
            canvas.Restore();
        }
    }

    private static void DrawMainQuestionScoreTag(
        SKCanvas canvas, float cx, float cy, int radius, GradingResult result, SKColor color, int pageWidth, int pageHeight)
    {
        var (earned, max) = ResolveScores(result);
        var label = max > 0d
            ? $"{earned:0.##}/{max:0.##}分"
            : $"{earned:0.##}分";
        DrawScorePillText(canvas, cx, cy, radius, label, color, pageWidth, pageHeight);
    }

    private static void DrawSubQuestionScoreTag(
        SKCanvas canvas, float sx, float sy, int subRadius, GradingSubMark sub, int subCount,
        GradingResult parent, SKColor color, int pageWidth)
    {
        var (_, parentMax) = ResolveScores(parent);
        string text;
        if (parentMax > 0d && subCount > 0)
        {
            var unit = parentMax / subCount;
            text = sub.Verdict switch
            {
                GradingVerdict.Correct => $"+{unit:0.##}分",
                GradingVerdict.Incorrect => "0分",
                GradingVerdict.Blank => "0分",
                _ => "半对",
            };
        }
        else
        {
            text = sub.Verdict switch
            {
                GradingVerdict.Correct => "对",
                GradingVerdict.Incorrect => "错",
                GradingVerdict.Partial => "半对",
                _ => "—",
            };
        }
        if (!string.IsNullOrWhiteSpace(sub.Label))
            text = $"{sub.Label.Trim()} {text}";

        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using var font = new SKFont(typeface) { Size = Math.Max(9.5f, subRadius * 0.56f), Embolden = true };
        var tw = font.MeasureText(text);
        var th = font.Metrics.Descent - font.Metrics.Ascent;
        var tx = Math.Clamp(sx - tw / 2f - 4f, 4f, Math.Max(4f, pageWidth - tw - 12f));
        var ty = sy + subRadius * 0.78f;
        var rect = new SKRect(tx, ty, tx + tw + 8f, ty + th + 4f);
        using var bg = new SKPaint { Color = new SKColor(255, 252, 248, 232), IsAntialias = true };
        using var border = new SKPaint { Color = color.WithAlpha(160), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        using var ink = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawRoundRect(rect, 3f, 3f, bg);
        canvas.DrawRoundRect(rect, 3f, 3f, border);
        canvas.DrawText(text, tx + 4f, ty + 2f - font.Metrics.Ascent, font, ink);
    }

    private static void DrawStudentInfoBadge(
        SKCanvas canvas,
        GradingStudentStampInfo? studentInfo,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        DateTimeOffset gradedAt)
    {
        if (MeasureStudentInfoBadge(studentInfo, pageWidth, pageHeight, style, gradedAt) is not { } layout)
            return;

        DrawStudentInfoBadgeFromLayout(canvas, layout);
    }

    private static void DrawStudentInfoBadgeFromLayout(SKCanvas canvas, StudentInfoBadgeLayout layout)
    {
        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return;

        var scale = layout.Scale;
        var padX = 10f * scale;
        var padY = 6f * scale;
        var lineGap = 4f * scale;

        using var bg = new SKPaint { Color = HaloPaperColor, IsAntialias = true };
        using var border = new SKPaint
        {
            Color = layout.BorderColor.WithAlpha(140),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.0f, layout.FontSize * 0.08f),
            IsAntialias = true,
        };
        var corner = Math.Max(3f, 5f * scale);
        canvas.DrawRoundRect(layout.Bounds, corner, corner, bg);
        canvas.DrawRoundRect(layout.Bounds, corner, corner, border);

        var cy = layout.Bounds.Top + padY;
        if (!string.IsNullOrEmpty(layout.PrimaryLine))
        {
            using var font = new SKFont(typeface) { Size = layout.FontSize, Embolden = true };
            using var ink = new SKPaint { Color = layout.TextColor, IsAntialias = true };
            canvas.DrawText(layout.PrimaryLine, layout.Bounds.Left + padX, cy + layout.FontSize * 0.88f, font, ink);
            cy += layout.FontSize + 2f * scale + lineGap;
        }
        if (!string.IsNullOrEmpty(layout.DateLine))
        {
            using var df = new SKFont(typeface) { Size = layout.DateFontSize };
            using var dInk = new SKPaint { Color = layout.BorderColor, IsAntialias = true };
            canvas.DrawText(layout.DateLine, layout.Bounds.Left + padX, cy + layout.DateFontSize * 0.88f, df, dInk);
        }
    }

    private static void DrawPageSummaryBadge(
        SKCanvas canvas,
        IEnumerable<GradingResult> results,
        int pageWidth,
        int pageHeight,
        GradingMarkStyle style,
        DateTimeOffset gradedAt)
    {
        if (MeasurePageSummaryBadge(results, pageWidth, pageHeight, style, gradedAt) is not { } layout)
            return;

        DrawSummaryBadgeFromLayout(canvas, layout);
    }

    private static void DrawSummaryBadgeFromLayout(SKCanvas canvas, SummaryBadgeLayout layout)
    {
        using var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        var scale = layout.Scale;

        if (layout.UseChipBox && layout.DetailChips is { Count: > 0 } chips)
        {
            using var chipFont = new SKFont(typeface) { Size = layout.SummaryFontSize, Embolden = true };
            using var outerBg = new SKPaint { Color = new SKColor(255, 252, 248, 224), IsAntialias = true };
            using var outerBorder = new SKPaint { Color = layout.BadgeColor.WithAlpha(85), Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(0.8f, scale), IsAntialias = true };
            var outerR = Math.Max(3f, 6f * scale);
            canvas.DrawRoundRect(layout.HaloRect, outerR, outerR, outerBg);
            canvas.DrawRoundRect(layout.HaloRect, outerR, outerR, outerBorder);

            var outerPad = 6f * scale;
            var maxRight = layout.HaloRect.Right - outerPad;
            var chipPadX = 10f * scale;
            var chipGapX = 8f * scale;
            var chipGapY = 6f * scale;
            var chipH = layout.SummaryFontSize + 10f * scale;
            var cx = layout.HaloRect.Left + outerPad;
            var cy = layout.HaloRect.Top + outerPad;

            using var chipBg = new SKPaint { Color = HaloPaperColor, IsAntialias = true };
            using var chipBorder = new SKPaint { Color = layout.BadgeColor.WithAlpha(165), Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(0.9f, 1.2f * scale), IsAntialias = true };
            using var chipInk = new SKPaint { Color = layout.BadgeColor, IsAntialias = true };
            var chipR = Math.Max(2.5f, 4f * scale);

            foreach (var chip in chips)
            {
                var cw = chipFont.MeasureText(chip) + chipPadX * 2f;
                if (cx > layout.HaloRect.Left + outerPad && cx + cw > maxRight)
                {
                    cx = layout.HaloRect.Left + outerPad;
                    cy += chipH + chipGapY;
                }
                var chipRect = new SKRect(cx, cy, cx + cw, cy + chipH);
                canvas.DrawRoundRect(chipRect, chipR, chipR, chipBg);
                canvas.DrawRoundRect(chipRect, chipR, chipR, chipBorder);
                canvas.DrawText(chip, cx + chipPadX, cy + (chipH + layout.SummaryFontSize * 0.72f) / 2f, chipFont, chipInk);
                cx += cw + chipGapX;
            }
        }
        else if (!string.IsNullOrEmpty(layout.SummaryText))
        {
            using var handFace = HandwrittenScoreRenderer.ResolveHandwrittenCjkTypeface();
            HandwrittenScoreRenderer.Draw(
                canvas,
                layout.SummaryText,
                layout.SummaryX,
                layout.BaselineY,
                layout.SummaryFontSize,
                layout.BadgeColor,
                HaloPaperColor,
                handFace ?? typeface);
        }

        if (!string.IsNullOrEmpty(layout.DateText))
        {
            using var dateFace = HandwrittenScoreRenderer.ResolveHandwrittenCjkTypeface();
            using var dateFont = new SKFont(dateFace ?? typeface) { Size = layout.DateFontSize };
            using var dateInk = new SKPaint { Color = layout.BadgeColor.WithAlpha(220), IsAntialias = true };
            canvas.Save();
            canvas.Translate(layout.DateX, layout.DateY);
            canvas.Skew(-0.08f, -0.01f);
            canvas.DrawText(layout.DateText, 0f, 0f, dateFont, dateInk);
            canvas.Restore();
        }
    }

    /// <summary>与 ImageToolbox.ResolveCjkTypeface 同款候选表；全部落空时退回 Skia 默认字体。</summary>
    internal static SKTypeface? ResolveCjkTypeface()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "Microsoft YaHei", "DengXian", "SimHei", "SimSun" }
            : OperatingSystem.IsMacOS()
                ? new[] { "PingFang SC", "Hiragino Sans GB", "Songti SC" }
                : new[] { "Noto Sans CJK SC", "WenQuanYi Micro Hei", "DejaVu Sans" };

        foreach (var name in candidates)
        {
            var face = SKTypeface.FromFamilyName(name);
            if (face is not null) return face;
        }

        return SKFontManager.Default.MatchCharacter('微') ?? SKTypeface.Default;
    }
}
