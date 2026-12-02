using System.Globalization;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 在作业页上落笔：题区右上角外侧画判定标记，可选画分数药丸。
/// 坐标全部来自调用方给的像素矩形，不读文件、不联网；与原型 grade.py 的 draw_mark / annotate 同构。
/// </summary>
public static class GradingMarkRenderer
{
    public static readonly SKColor CorrectColor = new(46, 160, 67);
    public static readonly SKColor IncorrectColor = new(200, 60, 50);
    public static readonly SKColor PartialColor = new(217, 119, 87);
    public static readonly SKColor BlankColor = new(130, 130, 130);
    public static readonly SKColor ReviewColor = new(130, 130, 130);
    public static readonly SKColor ManualReviewColor = new(217, 119, 87);

    /// <summary>
    /// 画一枚判定标记。<paramref name="needsManualReview"/> 优先级最高，其次是
    /// <paramref name="unstable"/>，两者都为假才画定论勾叉；Unreadable 永不画问号，
    /// 它必然带人工复核标记，由橙色标记接管。
    /// </summary>
    public static void Draw(SKCanvas canvas, SKRectI box, GradingVerdict verdict, double? score,
        int pageWidth, bool unstable = false, bool needsManualReview = false)
    {
        var radius = Math.Max(16, (int)Math.Round(pageWidth * 0.008d));
        // 右上角外侧 radius+6；右边界用 min 夹住，小页面再用 max 兜住非负坐标。
        var cx = Math.Max(radius, Math.Min(pageWidth - radius - 6, box.Right + radius + 6));
        var cy = Math.Max(radius, box.Top + radius + 6);

        var manual = needsManualReview || verdict == GradingVerdict.Unreadable;
        var color = manual ? ManualReviewColor
            : unstable ? ReviewColor
            : VerdictColor(verdict);

        using var fill = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawCircle(cx, cy, radius, fill);

        if (manual)
            DrawLabel(canvas, cx, cy, radius, "待人工审查", color);
        else if (unstable)
            DrawLabel(canvas, cx, cy, radius, "待复核", color);
        else
            DrawShape(canvas, cx, cy, radius, verdict, color);

        if (score.HasValue)
            DrawScore(canvas, cx, cy, radius, score.Value, color);
    }

    private static SKColor VerdictColor(GradingVerdict verdict) => verdict switch
    {
        GradingVerdict.Correct => CorrectColor,
        GradingVerdict.Incorrect => IncorrectColor,
        GradingVerdict.Partial => PartialColor,
        GradingVerdict.Blank => BlankColor,
        _ => BlankColor,
    };

    private static void DrawShape(SKCanvas canvas, float cx, float cy, int radius,
        GradingVerdict verdict, SKColor color)
    {
        var s = radius / 15f;
        var width = Math.Max(3, radius / 4);
        using var stroke = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = width,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
        };

        switch (verdict)
        {
            case GradingVerdict.Correct:
                using (var path = new SKPath())
                {
                    path.MoveTo(cx - 7 * s, cy);
                    path.LineTo(cx - 2 * s, cy + 6 * s);
                    path.LineTo(cx + 8 * s, cy - 7 * s);
                    canvas.DrawPath(path, stroke);
                }
                break;
            case GradingVerdict.Incorrect:
                canvas.DrawLine(cx - 6 * s, cy - 6 * s, cx + 6 * s, cy + 6 * s, stroke);
                canvas.DrawLine(cx + 6 * s, cy - 6 * s, cx - 6 * s, cy + 6 * s, stroke);
                break;
            case GradingVerdict.Partial:
                canvas.DrawLine(cx - 7 * s, cy, cx + 7 * s, cy, stroke);
                break;
            case GradingVerdict.Blank:
                stroke.StrokeWidth = Math.Max(2, width - 1);
                canvas.DrawLine(cx - 6 * s, cy, cx + 6 * s, cy, stroke);
                break;
        }

        // 勾的斜边离圆心仅约 2.2px、叉的两线交于圆心；补一枚同色小圆，
        // 让圆心保持判定色（QA 在圆心采样），笔画本身仍是原型的勾 / 叉。
        if (verdict is GradingVerdict.Correct or GradingVerdict.Incorrect)
        {
            using var dot = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = false };
            canvas.DrawCircle(cx, cy, Math.Max(2, radius / 8f), dot);
        }
    }

    /// <summary>复核标记的文字放在圆左侧，圆心保持纯色；字体不可用时只保留圆形标记。</summary>
    private static void DrawLabel(SKCanvas canvas, float cx, float cy, int radius, string label, SKColor color)
    {
        var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using (typeface)
        using (var font = new SKFont(typeface) { Size = Math.Max(12, radius * 1.1f) })
        using (var paint = new SKPaint { Color = color, IsAntialias = true })
        {
            var width = font.MeasureText(label);
            var baseline = cy - (font.Metrics.Ascent + font.Metrics.Descent) / 2f;
            canvas.DrawText(label, Math.Max(0, cx - radius - 6 - width), baseline, font, paint);
        }
    }

    private static void DrawScore(SKCanvas canvas, float cx, float cy, int radius, double score, SKColor color)
    {
        var typeface = ResolveCjkTypeface();
        if (typeface is null) return;
        using (typeface)
        using (var font = new SKFont(typeface) { Size = Math.Max(18, radius * 1.15f) })
        {
            var text = score.ToString("G", CultureInfo.InvariantCulture);
            var width = font.MeasureText(text);
            var height = font.Metrics.Descent - font.Metrics.Ascent;
            var pad = Math.Max(3, radius / 6f);
            var sx = cx - width / 2f;
            var sy = cy + radius + 2;
            var rect = new SKRect(sx - pad, sy - pad, sx + width + pad, sy + height + pad);

            using (var fill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true })
                canvas.DrawRoundRect(rect, pad, pad, fill);
            using (var outline = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(1, radius / 16f),
                IsAntialias = true,
            })
                canvas.DrawRoundRect(rect, pad, pad, outline);
            using (var textPaint = new SKPaint { Color = color, IsAntialias = true })
                canvas.DrawText(text, sx, sy - font.Metrics.Ascent, font, textPaint);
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
