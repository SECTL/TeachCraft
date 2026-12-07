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
        int pageHeight = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(result);

        var box = result.Rect.ToPixelRect(pageWidth, pageHeight);
        if (result.SubMarks is { Count: >= 2 } subMarks)
        {
            var (_, _, baseR) = ResolveAnchor(box, null, pageWidth, pageHeight);
            var subRadius = Math.Max(14, (int)Math.Round(baseR * 0.88d));
            var rightmostAnchor = (X: int.MinValue, Y: 0);

            for (var i = 0; i < subMarks.Count; i++)
            {
                var sub = subMarks[i];
                var (sx, sy) = ResolveSubMarkAnchor(box, sub, i, subMarks.Count, subRadius, pageWidth, pageHeight);
                var subColor = sub.Verdict == GradingVerdict.Unreadable
                    ? ManualReviewColor
                    : VerdictColor(sub.Verdict);
                DrawPenStrokeMark(canvas, sx, sy, subRadius, sub.Verdict, subColor);
                if (sx > rightmostAnchor.X || (sx == rightmostAnchor.X && sy > rightmostAnchor.Y))
                    rightmostAnchor = (sx, sy);
            }

            var manual = result.NeedsManualReview || result.Verdict == GradingVerdict.Unreadable;
            var summaryColor = manual ? ManualReviewColor
                : result.Unstable ? ReviewColor
                : VerdictColor(result.Verdict);

            var (sumX, sumY) = rightmostAnchor;

            if (manual || result.Unstable)
            {
                var pillLabel = manual ? "待人工审查" : "待复核";
                DrawReviewPillLabel(canvas, sumX, sumY, subRadius, pillLabel, summaryColor, pageWidth,
                    preferRightOfMark: true, hasScorePill: result.ShowScore);
            }

            if (result.ShowScore)
                DrawScorePill(canvas, sumX, sumY, subRadius, result.Score, summaryColor, pageWidth, pageHeight);
            return;
        }

        var singleAnswer = result.AnswerRect is { IsUsable: true } directAns
            ? directAns
            : result.SubMarks?.FirstOrDefault(s => s.AnswerRect is { IsUsable: true })?.AnswerRect;
        SKRectI? answerBox = singleAnswer is { IsUsable: true } validAns
            ? validAns.ToPixelRect(pageWidth, pageHeight)
            : null;
        Draw(
            canvas,
            box,
            result.Verdict,
            result.ShowScore ? result.Score : null,
            pageWidth,
            result.Unstable,
            result.NeedsManualReview,
            answerBox,
            pageHeight);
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
        if (sub.AnswerRect is { IsUsable: true } subAns)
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

    private static SKColor VerdictColor(GradingVerdict verdict) => verdict switch
    {
        GradingVerdict.Correct => CorrectColor,
        GradingVerdict.Incorrect => IncorrectColor,
        GradingVerdict.Partial => PartialColor,
        GradingVerdict.Blank => BlankColor,
        _ => BlankColor,
    };

    private static void DrawPenStrokeMark(
        SKCanvas canvas, float cx, float cy, int radius, GradingVerdict verdict, SKColor color)
    {
        var u = Math.Max(14f, radius * 1.12f);
        var baseWidth = Math.Max(3.2f, radius * 0.22f);
        var haloExtra = Math.Max(3.6f, baseWidth * 0.9f);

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
                DrawCheckmarkPath(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;

            case GradingVerdict.Partial:
                DrawCheckmarkPath(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                DrawPartialSlash(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;

            case GradingVerdict.Incorrect:
                DrawIncorrectCross(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;

            case GradingVerdict.Blank:
                DrawBlankMark(canvas, cx, cy, u, baseWidth, haloExtra, haloPaint, inkPaint);
                break;

            case GradingVerdict.Unreadable:
                DrawReviewRingAndDot(canvas, cx, cy, radius, inkPaint);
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
        bool preferRightOfMark = false, bool hasScorePill = false)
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
                DrawCheckmarkPath(canvas, cx, cy, u, baseWidth, haloExtra, halo, stroke);
                DrawPartialSlash(canvas, cx, cy, u, baseWidth, haloExtra, halo, stroke);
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
        SKColor color, int pageWidth, int pageHeight)
    {
        var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using (typeface)
        using (var font = new SKFont(typeface) { Size = Math.Max(14f, radius * 0.96f) })
        {
            var text = score.ToString("G", CultureInfo.InvariantCulture);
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

    /// <summary>与 ImageToolbox.ResolveCjkTypeface 同款候选表；全部落空时退回 Skia 默认字体。</summary>
    private static SKTypeface? ResolveCjkTypeface()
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
