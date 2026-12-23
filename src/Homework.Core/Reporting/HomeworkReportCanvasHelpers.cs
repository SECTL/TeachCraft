using System.Globalization;
using Homework.Core.Grading;
using SkiaSharp;

namespace Homework.Core.Reporting;

/// <summary>
/// 作业 / 批次报告绘图共享基础（SkiaSharp 200 DPI A4 印刷画布）：
/// 统一色板、字体回退、环形图、甜甜圈图、水平堆叠条、斜线表头、精确中英文混排换行与页眉页脚。
/// </summary>
internal static class HomeworkReportCanvasHelpers
{
    // A4 200 DPI 标准画布像素尺寸（与表单/奖状同级印刷清晰度，体积可控）
    public const int A4PortraitW = 1654;
    public const int A4PortraitH = 2339;
    public const int A4LandscapeW = 2339;
    public const int A4LandscapeH = 1654;

    public const float ScaleBase = 1f;
    public const float PageMargin = 78f;
    public const float FooterReserve = 56f;

    // 对齐图 1–4 的清爽印刷级蓝紫教学配色（黑白打印仍具有清晰明度层次）
    public static readonly SKColor PaperWhite = SKColors.White;
    public static readonly SKColor InkDark = new(31, 35, 41);
    public static readonly SKColor InkSoft = new(68, 74, 84);
    public static readonly SKColor Muted = new(115, 121, 132);
    public static readonly SKColor Hairline = new(226, 230, 238);
    public static readonly SKColor CardBorder = new(220, 226, 240);
    public static readonly SKColor CardTintBlue = new(244, 247, 253);
    public static readonly SKColor CardTintNeutral = new(248, 249, 251);
    public static readonly SKColor RowAltTint = new(247, 248, 252);
    public static readonly SKColor SummaryRow1Tint = new(237, 241, 253);
    public static readonly SKColor SummaryRow2Tint = new(244, 246, 253);

    public static readonly SKColor PrimaryBlue = new(79, 108, 232);
    public static readonly SKColor HeaderIndigo = new(101, 126, 235);
    public static readonly SKColor HeaderSoftBlue = new(230, 237, 253);
    public static readonly SKColor RingTrack = new(221, 228, 248);

    public static readonly SKColor TierGreen = new(103, 194, 96);
    public static readonly SKColor TierTeal = new(77, 194, 194);
    public static readonly SKColor TierIndigo = new(82, 117, 236);
    public static readonly SKColor TierBlue = new(96, 152, 234);
    public static readonly SKColor TierPurple = new(142, 99, 206);
    public static readonly SKColor TierAmber = new(242, 190, 74);

    public static readonly SKColor AlertRed = new(217, 72, 72);
    public static readonly SKColor AlertRedBg = new(254, 240, 240);
    public static readonly SKColor AlertAmber = new(186, 116, 28);
    public static readonly SKColor WrongCellBg = new(254, 243, 199);
    public static readonly SKColor PartialCellBg = new(255, 237, 213);
    public static readonly SKColor PassGreen = new(46, 134, 78);

    public static SKColor ResolveTierColor(string? colorKey) => colorKey switch
    {
        "green" => TierGreen,
        "teal" => TierTeal,
        "indigo" => TierIndigo,
        "blue" => TierBlue,
        "purple" => TierPurple,
        "amber" => TierAmber,
        _ => PrimaryBlue,
    };

    public static SKTypeface ResolveTypeface() =>
        GradingMarkRenderer.ResolveCjkTypeface() ?? SKTypeface.Default;

    public static (int Width, int Height) GetCanvasSize(ReportOrientation orientation, float renderScale = 1f)
    {
        var baseW = orientation == ReportOrientation.Landscape ? A4LandscapeW : A4PortraitW;
        var baseH = orientation == ReportOrientation.Landscape ? A4LandscapeH : A4PortraitH;
        var s = Math.Clamp(renderScale, 0.25f, 1.5f);
        return (Math.Max(320, (int)Math.Round(baseW * s)), Math.Max(320, (int)Math.Round(baseH * s)));
    }

    public static SKBitmap CreateWhiteBitmap(int width, int height)
    {
        var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(PaperWhite);
        return bmp;
    }

    public static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static void DrawReportTopBar(
        SKCanvas canvas,
        float pageW,
        float margin,
        string leftTitle,
        string centerTitle,
        string rightLabel,
        SKTypeface typeface,
        float s)
    {
        var topY = margin + 40f * s;
        using var sideFont = new SKFont(typeface, 23f * s);
        using var centerFont = new SKFont(typeface, 44f * s) { Embolden = true };
        using var softPaint = new SKPaint { Color = InkSoft, IsAntialias = true };
        using var centerPaint = new SKPaint { Color = PrimaryBlue, IsAntialias = true };

        var maxSideW = (pageW - margin * 2f) * 0.31f;
        var leftText = EllipsizeText(leftTitle, sideFont, maxSideW);
        var rightText = EllipsizeText(rightLabel, sideFont, maxSideW);

        canvas.DrawText(leftText, margin, topY, sideFont, softPaint);

        var rightW = sideFont.MeasureText(rightText);
        canvas.DrawText(rightText, pageW - margin - rightW, topY, sideFont, softPaint);

        var centerW = centerFont.MeasureText(centerTitle);
        canvas.DrawText(centerTitle, (pageW - centerW) / 2f, topY + 8f * s, centerFont, centerPaint);
    }

    public static void DrawContinuationHeader(
        SKCanvas canvas,
        float pageW,
        float margin,
        string title,
        string sectionTag,
        int pageNumber,
        int totalPages,
        SKTypeface typeface,
        float s)
    {
        var y = margin + 24f * s;
        using var font = new SKFont(typeface, 20f * s);
        using var mutedPaint = new SKPaint { Color = Muted, IsAntialias = true };
        using var linePaint = new SKPaint { Color = Hairline, StrokeWidth = Math.Max(1f, 1.5f * s), IsAntialias = true };

        var left = $"{title}  ·  {sectionTag}（续）";
        var right = $"第 {pageNumber}/{totalPages} 页";
        canvas.DrawText(EllipsizeText(left, font, pageW * 0.65f), margin, y, font, mutedPaint);
        var rw = font.MeasureText(right);
        canvas.DrawText(right, pageW - margin - rw, y, font, mutedPaint);
        canvas.DrawLine(margin, y + 16f * s, pageW - margin, y + 16f * s, linePaint);
    }

    public static void DrawFooter(
        SKCanvas canvas,
        float pageW,
        float pageH,
        float margin,
        string leftNote,
        int pageNumber,
        int totalPages,
        SKTypeface typeface,
        float s)
    {
        var y = pageH - margin * 0.45f;
        using var font = new SKFont(typeface, 17f * s);
        using var paint = new SKPaint { Color = Muted, IsAntialias = true };
        using var linePaint = new SKPaint { Color = Hairline, StrokeWidth = Math.Max(1f, 1f * s), IsAntialias = true };

        canvas.DrawLine(margin, y - 24f * s, pageW - margin, y - 24f * s, linePaint);
        canvas.DrawText(leftNote, margin, y, font, paint);
        var right = $"第 {pageNumber} / {totalPages} 页";
        var rw = font.MeasureText(right);
        canvas.DrawText(right, pageW - margin - rw, y, font, paint);
    }

    public static void DrawSectionHeading(
        SKCanvas canvas,
        float x,
        float y,
        string title,
        string? subtitle,
        SKTypeface typeface,
        float s)
    {
        var badgeR = 11.5f * s;
        var badgeCx = x + badgeR + 2f * s;
        var badgeCy = y + 17f * s;
        using var badgePaint = new SKPaint { Color = PrimaryBlue, IsAntialias = true };
        DrawFivePointStar(canvas, badgeCx, badgeCy, badgeR * 0.96f, badgeR * 0.50f, badgePaint);

        using var titleFont = new SKFont(typeface, 25f * s) { Embolden = true };
        using var titlePaint = new SKPaint { Color = PrimaryBlue, IsAntialias = true };
        var titleX = x + badgeR * 2f + 12f * s;
        canvas.DrawText(title, titleX, y + 26f * s, titleFont, titlePaint);

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var titleW = titleFont.MeasureText(title);
            using var subFont = new SKFont(typeface, 17.5f * s);
            using var subPaint = new SKPaint { Color = Muted, IsAntialias = true };
            canvas.DrawText(subtitle, titleX + titleW + 16f * s, y + 24f * s, subFont, subPaint);
        }
    }

    private static void DrawFivePointStar(
        SKCanvas canvas, float cx, float cy, float outerR, float innerR, SKPaint paint)
    {
        using var path = new SKPath();
        for (var i = 0; i < 10; i++)
        {
            var r = i % 2 == 0 ? outerR : innerR;
            var angle = (-90d + i * 36d) * Math.PI / 180d;
            var px = cx + (float)(Math.Cos(angle) * r);
            var py = cy + (float)(Math.Sin(angle) * r);
            if (i == 0) path.MoveTo(px, py);
            else path.LineTo(px, py);
        }
        path.Close();
        canvas.DrawPath(path, paint);
    }

    /// <summary>绘制带白缝隙的甜甜圈占比图（对齐图 1）。</summary>
    public static void DrawDonutChart(
        SKCanvas canvas,
        float cx,
        float cy,
        float outerRadius,
        float strokeWidth,
        IReadOnlyList<(double Ratio, SKColor Color)> slices,
        float s)
    {
        var radius = outerRadius - strokeWidth / 2f;
        var oval = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);

        var active = slices.Where(x => x.Ratio > 0.0001d).ToList();
        if (active.Count == 0)
        {
            using var emptyPaint = new SKPaint
            {
                Color = RingTrack,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                IsAntialias = true,
            };
            canvas.DrawOval(oval, emptyPaint);
            return;
        }

        var total = active.Sum(x => x.Ratio);
        var startDeg = -90f;
        var gapDeg = active.Count > 1 ? 2.4f : 0f;

        foreach (var (ratio, color) in active)
        {
            var sweep = (float)(ratio / total * 360d);
            var drawSweep = Math.Max(0.8f, sweep - gapDeg);
            using var path = new SKPath();
            path.AddArc(oval, startDeg + gapDeg / 2f, drawSweep);
            using var paint = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                StrokeCap = SKStrokeCap.Butt,
                IsAntialias = true,
            };
            canvas.DrawPath(path, paint);
            startDeg += sweep;
        }
    }

    /// <summary>绘制单指标环形进度圈 + 居中大小号百分比文字（对齐图 3）。</summary>
    public static void DrawRingProgress(
        SKCanvas canvas,
        float cx,
        float cy,
        float radius,
        float strokeWidth,
        double ratio,
        string caption,
        SKTypeface typeface,
        float s)
    {
        var clamped = Math.Clamp(ratio, 0d, 1d);
        var oval = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);

        using var trackPaint = new SKPaint
        {
            Color = RingTrack,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeWidth,
            IsAntialias = true,
        };
        canvas.DrawOval(oval, trackPaint);

        if (clamped > 0.0005d)
        {
            using var arcPaint = new SKPaint
            {
                Color = PrimaryBlue,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true,
            };
            using var path = new SKPath();
            path.AddArc(oval, -90f, (float)(clamped * 360d));
            canvas.DrawPath(path, arcPaint);
        }

        // 居中百分比：整数大字 + 小数与 % 稍小（对齐图 3）
        var pct = Math.Round(clamped * 100d, 1, MidpointRounding.AwayFromZero);
        var intPart = ((int)Math.Floor(pct)).ToString(CultureInfo.InvariantCulture);
        var frac = Math.Round(pct - Math.Floor(pct), 1);
        var decPart = frac >= 0.05d ? $".{(int)Math.Round(frac * 10d)}%" : "%";

        using var bigFont = new SKFont(typeface, radius * 0.56f) { Embolden = true };
        using var smallFont = new SKFont(typeface, radius * 0.30f);
        using var textPaint = new SKPaint { Color = InkDark, IsAntialias = true };

        var bigW = bigFont.MeasureText(intPart);
        var smallW = smallFont.MeasureText(decPart);
        var startX = cx - (bigW + smallW) / 2f;
        var baseY = cy + bigFont.Size * 0.34f;
        canvas.DrawText(intPart, startX, baseY, bigFont, textPaint);
        canvas.DrawText(decPart, startX + bigW + 1f * s, baseY, smallFont, textPaint);

        using var capFont = new SKFont(typeface, 21f * s);
        using var capPaint = new SKPaint { Color = InkDark, IsAntialias = true };
        var capW = capFont.MeasureText(caption);
        canvas.DrawText(caption, cx - capW / 2f, cy + radius + strokeWidth * 0.5f + 34f * s, capFont, capPaint);
    }

    /// <summary>绘制水平分段圆角进度条（对齐图 1–2 评分标准得分条）。</summary>
    public static void DrawStackedBar(
        SKCanvas canvas,
        float x,
        float y,
        float width,
        float height,
        IReadOnlyList<(double Ratio, SKColor Color)> segments,
        float s)
    {
        var bgRect = new SKRect(x, y, x + width, y + height);
        using var bgPaint = new SKPaint { Color = RingTrack, IsAntialias = true };
        canvas.DrawRoundRect(bgRect, 5f * s, 5f * s, bgPaint);

        var active = segments.Where(seg => seg.Ratio > 0.0001d).ToList();
        if (active.Count == 0) return;

        var total = active.Sum(seg => seg.Ratio);
        var gap = active.Count > 1 ? 3.5f * s : 0f;
        var usableW = Math.Max(10f, width - gap * (active.Count - 1));
        var curX = x;

        for (var i = 0; i < active.Count; i++)
        {
            var segW = i == active.Count - 1
                ? Math.Max(4f * s, x + width - curX)
                : Math.Max(4f * s, (float)(active[i].Ratio / total * usableW));
            if (curX + segW > x + width) segW = x + width - curX;
            if (segW <= 0f) break;

            using var paint = new SKPaint { Color = active[i].Color, IsAntialias = true };
            var r = new SKRect(curX, y, curX + segW, y + height);
            canvas.DrawRoundRect(r, 4f * s, 4f * s, paint);
            curX += segW + gap;
        }
    }

    /// <summary>绘制小分表左上角斜线三分区表头（姓名 / 题号 / 正确率或得分，对齐图 4）。</summary>
    public static void DrawDiagonalHeaderCell(
        SKCanvas canvas,
        SKRect rect,
        string bottomLeftLabel,
        string topRightLabel,
        string bottomRightLabel,
        SKTypeface typeface,
        float s)
    {
        using var bgPaint = new SKPaint { Color = HeaderIndigo, IsAntialias = true };
        canvas.DrawRect(rect, bgPaint);

        using var linePaint = new SKPaint
        {
            Color = SKColors.White.WithAlpha(185),
            StrokeWidth = Math.Max(1f, 1.4f * s),
            IsAntialias = true,
        };
        // 对齐图 4 斜线表头：从左上到右下斜分两区，右下小字位于斜线上方右侧，避免压线。
        canvas.DrawLine(rect.Left, rect.Top, rect.Right, rect.Bottom, linePaint);

        using var mainFont = new SKFont(typeface, 20f * s) { Embolden = true };
        using var subFont = new SKFont(typeface, 15.5f * s) { Embolden = true };
        using var whitePaint = new SKPaint { Color = SKColors.White, IsAntialias = true };

        var trW = mainFont.MeasureText(topRightLabel);
        canvas.DrawText(topRightLabel, rect.Right - trW - 14f * s, rect.Top + 28f * s, mainFont, whitePaint);

        canvas.DrawText(bottomLeftLabel, rect.Left + 18f * s, rect.Bottom - 26f * s, mainFont, whitePaint);

        var brW = subFont.MeasureText(bottomRightLabel);
        canvas.DrawText(bottomRightLabel, rect.Right - brW - 12f * s, rect.Top + 56f * s, subFont, whitePaint);
    }

    /// <summary>矢量绘制对勾（避免 Microsoft YaHei 缺少 U+2713 渲染为方块）。</summary>
    public static void DrawVectorCheck(
        SKCanvas canvas, float cx, float cy, float size, SKColor color, float strokeWidth)
    {
        var half = size * 0.5f;
        using var path = new SKPath();
        path.MoveTo(cx - half * 0.85f, cy + half * 0.05f);
        path.LineTo(cx - half * 0.18f, cy + half * 0.72f);
        path.LineTo(cx + half * 0.90f, cy - half * 0.65f);
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.6f, strokeWidth),
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        canvas.DrawPath(path, paint);
    }

    /// <summary>矢量绘制清晰红叉。</summary>
    public static void DrawVectorCross(
        SKCanvas canvas, float cx, float cy, float size, SKColor color, float strokeWidth)
    {
        var half = size * 0.48f;
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1.6f, strokeWidth),
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
        };
        canvas.DrawLine(cx - half, cy - half, cx + half, cy + half, paint);
        canvas.DrawLine(cx + half, cy - half, cx - half, cy + half, paint);
    }

    public static IReadOnlyList<string> WrapText(string? text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var limit = Math.Max(20f, maxWidth);
        var result = new List<string>();

        foreach (var rawParagraph in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (rawParagraph.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            var lineStart = 0;
            while (lineStart < rawParagraph.Length)
            {
                var remaining = rawParagraph.Length - lineStart;
                var span = rawParagraph.AsSpan(lineStart, remaining);
                if (font.MeasureText(span.ToString()) <= limit)
                {
                    result.Add(span.ToString());
                    break;
                }

                // 二分查找本行可容纳的最大字符数
                var lo = 1;
                var hi = remaining;
                var best = 1;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    var w = font.MeasureText(rawParagraph.Substring(lineStart, mid));
                    if (w <= limit)
                    {
                        best = mid;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }

                // 尽量在空白或顿号等自然断点折行，避免把英文单词劈开
                var cut = best;
                if (cut < remaining)
                {
                    for (var i = cut; i > Math.Max(1, cut - 14); i--)
                    {
                        var ch = rawParagraph[lineStart + i - 1];
                        if (ch is ' ' or '、' or '，' or ',' or '；' or ';')
                        {
                            cut = i;
                            break;
                        }
                    }
                }

                var piece = rawParagraph.Substring(lineStart, cut).TrimEnd();
                result.Add(piece.Length > 0 ? piece : rawParagraph.Substring(lineStart, cut));
                lineStart += cut;
                while (lineStart < rawParagraph.Length && rawParagraph[lineStart] == ' ')
                    lineStart++;
            }
        }

        return result;
    }

    public static string EllipsizeText(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
            return text;
        const string ellipsis = "…";
        var len = text.Length;
        while (len > 1 && font.MeasureText(text[..len] + ellipsis) > maxWidth)
            len--;
        return text[..len] + ellipsis;
    }

    public static string FormatPercent(double ratio)
    {
        var pct = Math.Round(Math.Clamp(ratio, 0d, 1d) * 100d, 1, MidpointRounding.AwayFromZero);
        return pct == Math.Floor(pct)
            ? $"{pct:0}%"
            : $"{pct:0.#}%";
    }
}
