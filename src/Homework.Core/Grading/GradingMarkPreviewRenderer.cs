using System.Globalization;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 批改过程的透明预览层：把判定标记画在一张透明 <see cref="SKBitmap"/> 上，供界面叠加在页面图像上。
/// 只画勾叉 / 分数 / 警示标记，绝不画页面内容；落笔与导出端 <see cref="GradingMarkRenderer"/> 完全同一套，
/// 不另写绘制。长边超过上限时等比缩小，避免高分辨率扫描页拖慢界面。
/// </summary>
public static class GradingMarkPreviewRenderer
{
    private const int MaxEdge = 1600;

    /// <summary>
    /// 渲染一页的标记层。<paramref name="width"/> / <paramref name="height"/> 是页面像素尺寸，
    /// 标记的归一化矩形按页面尺寸折算后落笔；没有标记时返回一张全透明的空层。
    /// </summary>
    public static SKBitmap Render(
        int width,
        int height,
        IReadOnlyList<GradingResult> marks,
        GradingMarkStyle? style = null,
        DateTimeOffset? gradedAt = null,
        bool showSummaryBadge = true,
        GradingStudentStampInfo? studentInfo = null,
        IReadOnlyList<GradingResult>? summaryResults = null,
        bool answerCardMode = false)
    {
        ArgumentNullException.ThrowIfNull(marks);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var scale = Math.Min(1d, MaxEdge / (double)Math.Max(width, height));
        var bitmapWidth = Math.Max(1, (int)Math.Round(width * scale));
        var bitmapHeight = Math.Max(1, (int)Math.Round(height * scale));

        var bitmap = new SKBitmap(bitmapWidth, bitmapHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (marks.Count == 0 && summaryResults is not { Count: > 0 }) return bitmap;

        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        if (style is null)
        {
            foreach (var mark in marks)
                GradingMarkRenderer.DrawResult(canvas, mark, bitmapWidth, bitmapHeight);
        }
        else
        {
            var dict = new Dictionary<string, GradingResult>(marks.Count, StringComparer.Ordinal);
            for (var i = 0; i < marks.Count; i++)
                dict[$"{i + 1}"] = marks[i];
            GradingMarkRenderer.DrawPage(canvas, dict, bitmapWidth, bitmapHeight, style, gradedAt, showSummaryBadge, studentInfo, summaryResults, answerCardMode: answerCardMode);
        }
        return bitmap;
    }

    public static GradingMarkRenderer.StudentInfoBadgeLayout? MeasureStudentInfoBadgeForRender(
        int width,
        int height,
        GradingStudentStampInfo? studentInfo,
        GradingMarkStyle? style,
        DateTimeOffset? gradedAt = null,
        bool showSummaryBadge = true)
    {
        if (!showSummaryBadge || style is null) return null;
        var (bitmapWidth, bitmapHeight) = GetRenderSize(width, height);
        return GradingMarkRenderer.MeasureStudentInfoBadge(studentInfo, bitmapWidth, bitmapHeight, style, gradedAt);
    }

    /// <summary>按与 <see cref="Render"/> 完全一致的缩放尺寸计算汇总角标的归一化外框（0–1）。</summary>
    public static GradingMarkRenderer.SummaryBadgeLayout? MeasureSummaryBadgeForRender(
        int width,
        int height,
        IReadOnlyList<GradingResult> marks,
        GradingMarkStyle? style,
        DateTimeOffset? gradedAt = null,
        bool showSummaryBadge = true)
    {
        if (!showSummaryBadge || style is null || marks.Count == 0) return null;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var scale = Math.Min(1d, MaxEdge / (double)Math.Max(width, height));
        var bitmapWidth = Math.Max(1, (int)Math.Round(width * scale));
        var bitmapHeight = Math.Max(1, (int)Math.Round(height * scale));
        return GradingMarkRenderer.MeasurePageSummaryBadge(marks, bitmapWidth, bitmapHeight, style, gradedAt);
    }

    public static (int Width, int Height) GetRenderSize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var scale = Math.Min(1d, MaxEdge / (double)Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}

/// <summary>
/// 留痕设置窗口的合成演示卷渲染器：绘制一张带模拟印刷题干与手写作答的干净考卷，
/// 再实时叠加真实 <see cref="GradingMarkRenderer.DrawPage"/>，让老师所见即导出所得。
/// </summary>
public static class GradingMarkDemoRenderer
{
    public static readonly GradingStudentStampInfo DemoStudent = new("林知微", "20240101");

    /// <summary>演示卷的合成题目结果，供渲染与交互拖动测量共用同一口径。</summary>
    public static IReadOnlyDictionary<string, GradingResult> BuildDemoMarks(DateTimeOffset? gradedAt = null)
    {
        var sampleDate = gradedAt ?? DateTimeOffset.Now;
        return new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", "A", 0.98, null, "demo", sampleDate,
                new(0.05, 0.18, 0.40, 0.07), Score: 5, ShowScore: true, AnswerRect: new(0.28, 0.182, 0.11, 0.036),
                MaxScore: 5, IsObjective: true),
            ["2"] = new(GradingVerdict.Correct, "B", "B", "B", 0.97, null, "demo", sampleDate,
                new(0.05, 0.27, 0.40, 0.07), Score: 5, ShowScore: true, AnswerRect: new(0.28, 0.272, 0.11, 0.036),
                MaxScore: 5, IsObjective: true),
            ["3"] = new(GradingVerdict.Correct, "B", "B", "B", 0.99, null, "demo", sampleDate,
                new(0.05, 0.36, 0.40, 0.07), Score: 5, ShowScore: true, AnswerRect: new(0.28, 0.362, 0.11, 0.036),
                MaxScore: 5, IsObjective: true),
            ["4"] = new(GradingVerdict.Incorrect, "C", "B (x=2)", "B (x=2)", 0.96, "移项符号出错", "demo", sampleDate,
                new(0.05, 0.45, 0.40, 0.07), Score: 0, ShowScore: true, AnswerRect: new(0.28, 0.452, 0.11, 0.036),
                MaxScore: 5, IsObjective: true),
            ["5"] = new(GradingVerdict.Correct, "12", "12", "12", 0.98, null, "demo", sampleDate,
                new(0.05, 0.60, 0.40, 0.07), Score: 10, ShowScore: true, AnswerRect: new(0.32, 0.612, 0.11, 0.036),
                MaxScore: 10, IsObjective: true),
            ["6"] = new(GradingVerdict.Incorrect, "曲", "直", "直", 0.95, "概念混淆", "demo", sampleDate,
                new(0.05, 0.69, 0.40, 0.07), Score: 0, ShowScore: true, AnswerRect: new(0.30, 0.692, 0.11, 0.036),
                MaxScore: 10, IsObjective: true),
            ["7"] = new(GradingVerdict.Partial, "x+2y=4", "x+4y=6", "x+4y=6", 0.92,
                "去括号时符号未变号", "demo", sampleDate,
                new(0.51, 0.25, 0.43, 0.16), Score: 20, ShowScore: true, AnswerRect: new(0.67, 0.305, 0.18, 0.04),
                MaxScore: 30, StepBreakdown: "列式+15，去括号-10，代入+5", IsObjective: false),
            ["8"] = new(GradingVerdict.Correct, "2小时", "2小时", "2小时", 0.99, null, "demo", sampleDate,
                new(0.51, 0.54, 0.43, 0.16), Score: 30, ShowScore: true, AnswerRect: new(0.64, 0.59, 0.18, 0.04),
                MaxScore: 30, StepBreakdown: "列式+15，计算+15", IsObjective: false),
        };
    }

    public static SKBitmap RenderDemoSheet(
        GradingMarkStyle style,
        DateTimeOffset? gradedAt = null,
        int width = 920,
        int height = 1180,
        bool showSummaryBadge = true,
        bool showStudentInfo = true)
    {
        ArgumentNullException.ThrowIfNull(style);
        width = Math.Max(420, width);
        height = Math.Max(540, height);

        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(255, 255, 255));

        var margin = width * 0.055f;
        var typeface = GradingMarkRenderer.ResolveCjkTypeface() ?? SKTypeface.Default;
        using var titleFont = new SKFont(typeface) { Size = width * 0.028f };
        using var bodyFont = new SKFont(typeface) { Size = width * 0.0155f };
        using var smallFont = new SKFont(typeface) { Size = width * 0.013f };
        using var handFont = new SKFont(typeface) { Size = width * 0.019f };

        using var ink = new SKPaint { Color = new SKColor(32, 32, 30), IsAntialias = true };
        using var muted = new SKPaint { Color = new SKColor(110, 108, 100), IsAntialias = true };
        using var handInk = new SKPaint { Color = new SKColor(46, 58, 78), IsAntialias = true };
        using var border = new SKPaint
        {
            Color = new SKColor(210, 198, 190),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.4f,
            IsAntialias = true,
        };
        using var line = new SKPaint
        {
            Color = new SKColor(228, 224, 214),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            IsAntialias = true,
        };

        // 标题框
        var titleBox = new SKRect(margin, height * 0.05f, width * 0.45f, height * 0.11f);
        canvas.DrawRoundRect(titleBox, 4, 4, border);
        using (var titlePaint = new SKPaint { Color = new SKColor(168, 66, 54), IsAntialias = true })
        {
            var title = "留痕设置演示卷";
            var tw = titleFont.MeasureText(title);
            canvas.DrawText(title, titleBox.MidX - tw / 2f, titleBox.MidY + titleFont.Size * 0.35f, titleFont, titlePaint);
        }

        // 左列客观题
        var col1X = margin;
        var col2X = width * 0.51f;
        canvas.DrawText("一、选择题（每题 5 分，共 20 分）", col1X, height * 0.16f, bodyFont, ink);
        canvas.DrawLine(col1X, height * 0.172f, width * 0.46f, height * 0.172f, line);

        var objItems = new (float Y, string Q, string Opt, string A)[]
        {
            (0.21f, "1. 若 a + 3 = 7，则 a 等于（   ）", "A. 4     B. 5     C. 6     D. 7", "A"),
            (0.30f, "2. 下列图形中对称轴最多的是（   ）", "A. 正方形   B. 圆   C. 等边三角形   D. 长方形", "B"),
            (0.39f, "3. 直角三角形两锐角之和为（   ）", "A. 60°   B. 90°   C. 120°   D. 180°", "B"),
            (0.48f, "4. 方程 2x - 4 = 0 的解为（   ）", "A. x=1   B. x=2   C. x=3   D. x=4", "C"),
        };

        foreach (var item in objItems)
        {
            var py = height * item.Y;
            canvas.DrawText(item.Q, col1X, py, bodyFont, ink);
            canvas.DrawText(item.Opt, col1X + 16, py + height * 0.028f, smallFont, muted);
            canvas.DrawText(item.A, col1X + width * 0.252f, py, handFont, handInk);
        }

        // 左列填空题
        canvas.DrawText("二、填空题（每题 10 分，共 20 分）", col1X, height * 0.58f, bodyFont, ink);
        canvas.DrawLine(col1X, height * 0.592f, width * 0.46f, height * 0.592f, line);
        canvas.DrawText("5. 速度 v=4m/s，时间 t=3s，s = _______ m", col1X, height * 0.64f, bodyFont, ink);
        canvas.DrawText("12", col1X + width * 0.248f, height * 0.635f, handFont, handInk);
        canvas.DrawText("6. 一元一次方程图像是一条 _______ 线", col1X, height * 0.72f, bodyFont, ink);
        canvas.DrawText("曲", col1X + width * 0.218f, height * 0.715f, handFont, handInk);

        // 右列解答题
        canvas.DrawLine(col2X - width * 0.025f, height * 0.145f, col2X - width * 0.025f, height * 0.90f, line);
        canvas.DrawText("三、解答题（共 60 分）", col2X, height * 0.16f, bodyFont, ink);
        canvas.DrawLine(col2X, height * 0.172f, width - margin, height * 0.172f, line);

        canvas.DrawText("7.（30分）先化简，再求值：", col2X, height * 0.215f, bodyFont, ink);
        canvas.DrawText("已知 A = 2x + 3y，B = x - y，当 x=2, y=1 时求 A-B。", col2X, height * 0.242f, smallFont, muted);
        canvas.DrawText("解：A - B = (2x + 3y) - x - y", col2X + 18, height * 0.295f, handFont, handInk);
        canvas.DrawText("        = x + 2y = 2 + 2 = 4", col2X + 18, height * 0.335f, handFont, handInk);

        canvas.DrawText("8.（30分）解应用题：甲乙两车相向而行，", col2X, height * 0.50f, bodyFont, ink);
        canvas.DrawText("相距 180 km，速度分别为 40 与 50 km/h，求相遇时间。", col2X, height * 0.527f, smallFont, muted);
        canvas.DrawText("解：180 ÷ (40 + 50) = 2 (h)", col2X + 18, height * 0.585f, handFont, handInk);
        canvas.DrawText("答：2 小时后相遇。", col2X + 18, height * 0.625f, handFont, handInk);

        canvas.DrawText("第 1 页 · 演示样例（非真实学生答卷）", width * 0.37f, height * 0.96f, smallFont, muted);

        // 右下留白处绘制迷你「答题卡涂卡示例」，方便实时对比色块框选与手写勾叉
        var cardLeft = col2X;
        var cardTop = height * 0.72f;
        var cardRect = new SKRect(cardLeft, cardTop, width - margin, height * 0.895f);
        canvas.DrawText("答题卡涂卡示例（选择题样式）", cardLeft, cardTop - 8f, bodyFont, ink);
        canvas.DrawRoundRect(cardRect, 4, 4, border);
        var demoChoiceRows = new (int Num, int ShadedOpt, GradingVerdict Verdict)[]
        {
            (1, 0, GradingVerdict.Correct),
            (2, 2, GradingVerdict.Incorrect),
            (3, 1, GradingVerdict.Correct),
            (4, 3, GradingVerdict.Correct),
        };
        var demoSubMarks = new List<GradingSubMark>(demoChoiceRows.Length);
        using var filledBubble = new SKPaint { Color = new SKColor(38, 42, 48), IsAntialias = true };
        using var bubbleOutline = new SKPaint { Color = new SKColor(150, 148, 140), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        var rowStep = cardRect.Height / (demoChoiceRows.Length + 0.8f);
        var bw = width * 0.044f;
        var bh = rowStep * 0.56f;
        var optGap = width * 0.016f;
        var optStartX = cardLeft + width * 0.068f;
        string[] optLetters = ["A", "B", "C", "D"];
        for (var r = 0; r < demoChoiceRows.Length; r++)
        {
            var (num, shadedOpt, verdict) = demoChoiceRows[r];
            var ry = cardRect.Top + rowStep * (0.4f + r) + (rowStep - bh) * 0.5f;
            canvas.DrawText($"{num}", cardLeft + width * 0.025f, ry + bh * 0.80f, smallFont, ink);
            for (var o = 0; o < 4; o++)
            {
                var bx = optStartX + o * (bw + optGap);
                var bRect = new SKRect(bx, ry, bx + bw, ry + bh);
                if (o == shadedOpt)
                {
                    canvas.DrawRoundRect(bRect, 2f, 2f, filledBubble);
                    demoSubMarks.Add(new GradingSubMark(
                        num.ToString(CultureInfo.InvariantCulture),
                        verdict,
                        new Homework.Core.Recognition.NormalizedRect(bx / width, ry / height, bw / width, bh / height),
                        optLetters[o]));
                }
                else
                {
                    canvas.DrawRoundRect(bRect, 2f, 2f, bubbleOutline);
                    canvas.DrawText(optLetters[o], bRect.MidX - smallFont.Size * 0.34f, bRect.MidY + smallFont.Size * 0.36f, smallFont, muted);
                }
            }
        }

        // 用真实渲染器叠加留痕（含常规试卷题 + 右下答题卡涂卡示例）
        var sampleDate = gradedAt ?? DateTimeOffset.Now;
        var sampleMarks = BuildDemoMarks(sampleDate);
        GradingMarkRenderer.DrawPage(
            canvas, sampleMarks, width, height, style, sampleDate,
            showSummaryBadge: showSummaryBadge, studentInfo: DemoStudent, showStudentInfo: showStudentInfo);

        var cardResult = new GradingResult(
            GradingVerdict.Partial, "1.A 2.C 3.B 4.D", "1.A 2.B 3.B 4.D", "1.A 2.B 3.B 4.D", 0.96,
            "第 2 题有误", "demo", sampleDate,
            new Homework.Core.Recognition.NormalizedRect(cardRect.Left / width, cardRect.Top / height, cardRect.Width / width, cardRect.Height / height),
            Score: 3, ShowScore: true, SubMarks: demoSubMarks, MaxScore: 4, IsObjective: true);
        GradingMarkRenderer.DrawResult(canvas, cardResult, width, height, style, answerCardMode: true);
        return bitmap;
    }
}
