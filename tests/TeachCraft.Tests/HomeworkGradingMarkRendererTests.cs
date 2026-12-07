using Homework.Core.Grading;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 落笔渲染：在合成画布上采样真实像素，验证手写笔锋符号（✓/✕/半对/空/复核胶囊）、
/// 答案区直接落笔优先于题框边缘、边距夹取、复核优先级与分数药丸。全部使用内存位图，不读文件、不联网。
/// </summary>
public sealed class HomeworkGradingMarkRendererTests
{
    private static readonly SKColor Green = new(46, 160, 67, 255);
    private static readonly SKColor Red = new(200, 60, 50, 255);
    private static readonly SKColor Gray = new(130, 130, 130, 255);
    private static readonly SKColor Orange = new(217, 119, 87, 255);

    private static SKBitmap RenderCanvas(
        GradingVerdict verdict, double? score, int pageWidth, SKRectI box,
        bool unstable = false, bool needsManualReview = false,
        SKRectI? answerBox = null, int pageHeight = 400)
    {
        var bitmap = new SKBitmap(pageWidth, pageHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        GradingMarkRenderer.Draw(canvas, box, verdict, score, pageWidth, unstable, needsManualReview, answerBox, pageHeight);
        return bitmap;
    }

    private static bool HasColorNear(SKBitmap bitmap, int cx, int cy, int span, SKColor expected)
    {
        var x0 = Math.Max(0, cx - span);
        var y0 = Math.Max(0, cy - span);
        var x1 = Math.Min(bitmap.Width - 1, cx + span);
        var y1 = Math.Min(bitmap.Height - 1, cy + span);
        for (var x = x0; x <= x1; x++)
        for (var y = y0; y <= y1; y++)
            if (bitmap.GetPixel(x, y) == expected)
                return true;
        return false;
    }

    private static int CountNonWhite(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var x = Math.Max(0, x0); x <= Math.Min(bitmap.Width - 1, x1); x++)
        for (var y = Math.Max(0, y0); y <= Math.Min(bitmap.Height - 1, y1); y++)
            if (bitmap.GetPixel(x, y) != SKColors.White)
                count++;
        return count;
    }

    [Fact]
    public void Correct_DrawsCalligraphicGreenStrokeWithoutSolidCircleBlob()
    {
        var box = new SKRectI(100, 100, 500, 300);
        using var bitmap = RenderCanvas(GradingVerdict.Correct, null, 1000, box);
        var (cx, cy, radius) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);

        Assert.True(HasColorNear(bitmap, cx, cy, radius + 6, Green));
        // 新版采用轻量手写笔锋，角落外侧不画整坨实心圆形色块。
        Assert.Equal(SKColors.White, bitmap.GetPixel(cx - radius, cy - radius));
        Assert.Equal(SKColors.White, bitmap.GetPixel(cx + radius, cy + radius));
    }

    [Fact]
    public void Incorrect_DrawsRedCrossIntersectingAtAnchor()
    {
        var box = new SKRectI(100, 100, 500, 300);
        using var bitmap = RenderCanvas(GradingVerdict.Incorrect, null, 1000, box);
        var (cx, cy, _) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);

        Assert.Equal(Red, bitmap.GetPixel(cx, cy));
    }

    [Fact]
    public void PartialAndBlank_DrawExpectedColors()
    {
        var box = new SKRectI(100, 100, 500, 300);
        var (cx, cy, radius) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);

        using var partial = RenderCanvas(GradingVerdict.Partial, null, 1000, box);
        using var blank = RenderCanvas(GradingVerdict.Blank, null, 1000, box);

        Assert.True(HasColorNear(partial, cx, cy, radius + 6, Orange));
        Assert.True(HasColorNear(blank, cx, cy, radius + 6, Gray));
    }

    [Fact]
    public void WithAnswerBox_PlacesPenMarkDirectlyOverAnswerInsteadOfFarMargin()
    {
        var questionBox = new SKRectI(80, 60, 820, 340);
        var answerBox = new SKRectI(140, 210, 260, 260);
        using var bitmap = RenderCanvas(GradingVerdict.Correct, null, 1000, questionBox, answerBox: answerBox);

        var (cx, cy, radius) = GradingMarkRenderer.ResolveAnchor(questionBox, answerBox, 1000, 400);
        Assert.InRange(cx, answerBox.Left, answerBox.Right + 8);
        Assert.InRange(cy, answerBox.Top, answerBox.Bottom);
        Assert.True(HasColorNear(bitmap, cx, cy, radius + 6, Green));

        // 题框右上外缘保持干净空白，留痕真正落在答案区。
        Assert.Equal(0, CountNonWhite(bitmap, 760, 60, 840, 140));
    }

    [Fact]
    public void RegionRightEdgeAtPageEdge_ClampsAnchorInsidePage()
    {
        var box = new SKRectI(100, 100, 1000, 300);
        var (cx, cy, radius) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);
        using var bitmap = RenderCanvas(GradingVerdict.Incorrect, null, 1000, box);

        Assert.True(cx <= 1000 - radius - 8);
        Assert.Equal(Red, bitmap.GetPixel(cx, cy));
        Assert.Equal(SKColors.White, bitmap.GetPixel(999, cy));
    }

    [Fact]
    public void NullScore_DrawsNoPill_ButScoreDrawsOne()
    {
        var box = new SKRectI(100, 100, 500, 300);
        var (cx, cy, radius) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);
        using var without = RenderCanvas(GradingVerdict.Correct, null, 1000, box);
        using var with = RenderCanvas(GradingVerdict.Correct, 5d, 1000, box);

        Assert.Equal(0, CountNonWhite(without, cx + radius / 2, cy + radius, cx + radius * 3, cy + radius * 3));
        Assert.True(CountNonWhite(with, cx + radius / 2, cy + radius, cx + radius * 3, cy + radius * 3) > 0);
    }

    [Fact]
    public void Unstable_DrawsGrayAtCenter()
    {
        var box = new SKRectI(100, 100, 500, 300);
        var (cx, cy, _) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);
        using var bitmap = RenderCanvas(GradingVerdict.Correct, null, 1000, box, unstable: true);

        Assert.Equal(Gray, bitmap.GetPixel(cx, cy));
    }

    [Fact]
    public void NeedsManualReview_DrawsOrangeAndWinsOverUnstableAndVerdict()
    {
        var box = new SKRectI(100, 100, 500, 300);
        var (cx, cy, radius) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);
        using var bitmap = RenderCanvas(
            GradingVerdict.Incorrect, null, 1000, box, unstable: true, needsManualReview: true);

        Assert.True(HasColorNear(bitmap, cx, cy, radius + 6, Orange));
        Assert.False(HasColorNear(bitmap, cx, cy, radius + 6, Red));
    }

    [Fact]
    public void Unreadable_NeverDrawsQuestionMark_OrangeMarkerTakesOver()
    {
        var box = new SKRectI(100, 100, 500, 300);
        var (cx, cy, _) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);
        using var bitmap = RenderCanvas(GradingVerdict.Unreadable, null, 1000, box, needsManualReview: true);

        Assert.Equal(Orange, bitmap.GetPixel(cx, cy));
    }

    [Fact]
    public void TinyPage_KeepsAnchorNonNegative()
    {
        var box = new SKRectI(0, 0, 20, 20);
        var (cx, cy, _) = GradingMarkRenderer.ResolveAnchor(box, null, 20, 400);
        using var bitmap = RenderCanvas(GradingVerdict.Incorrect, null, 20, box);

        Assert.True(cx >= 0 && cx < 20);
        Assert.True(cy >= 0 && cy < 400);
        Assert.Equal(Red, bitmap.GetPixel(cx, cy));
    }

    [Fact]
    public void DrawResult_WithMultipleSubMarks_DrawsSeparateMarksAtEachSubAnswer()
    {
        var qRect = new Homework.Core.Recognition.NormalizedRect(0.08, 0.40, 0.80, 0.30);
        var sub1 = new GradingSubMark("(1)", GradingVerdict.Correct, new Homework.Core.Recognition.NormalizedRect(0.12, 0.48, 0.14, 0.10));
        var sub2 = new GradingSubMark("(2)", GradingVerdict.Correct, new Homework.Core.Recognition.NormalizedRect(0.38, 0.48, 0.14, 0.10));
        var sub3 = new GradingSubMark("(3)", GradingVerdict.Incorrect, new Homework.Core.Recognition.NormalizedRect(0.64, 0.48, 0.14, 0.10));
        var result = new GradingResult(
            GradingVerdict.Partial,
            "(1) 3x (2) a² (3) 9",
            "(1) 3x (2) a² (3) 9",
            "(1) 3x (2) a² (3) 8",
            0.9,
            "第 (3) 小题有误",
            "test",
            DateTimeOffset.UtcNow,
            qRect,
            4d,
            AnswerRect: new Homework.Core.Recognition.NormalizedRect(0.12, 0.48, 0.66, 0.10),
            SubMarks: [sub1, sub2, sub3]);

        using var bitmap = new SKBitmap(900, 1260);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        GradingMarkRenderer.DrawResult(canvas, result, 900, 1260);

        var box = qRect.ToPixelRect(900, 1260);
        var (_, _, radius) = GradingMarkRenderer.ResolveAnchor(box, result.AnswerRect?.ToPixelRect(900, 1260), 900, 1260);
        var a1 = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub1, 0, 3, radius, 900, 1260);
        var a2 = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub2, 1, 3, radius, 900, 1260);
        var a3 = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub3, 2, 3, radius, 900, 1260);

        Assert.True(a1.X < a2.X && a2.X < a3.X);
        Assert.True(HasPixelMatching(bitmap, a1.X, a1.Y, radius + 8, p => p.Green > 110 && p.Green > p.Red + 25));
        Assert.True(HasPixelMatching(bitmap, a2.X, a2.Y, radius + 8, p => p.Green > 110 && p.Green > p.Red + 25));
        Assert.True(HasPixelMatching(bitmap, a3.X, a3.Y, radius + 8, p => p.Red > 150 && p.Red > p.Green + 40));
    }

    [Fact]
    public void DrawResult_WithMultipleSubMarksWithoutRects_DistributesMarksAcrossTallAndWideBoxes()
    {
        var tallRect = new Homework.Core.Recognition.NormalizedRect(0.10, 0.30, 0.70, 0.25);
        var sub1 = new GradingSubMark("1", GradingVerdict.Correct);
        var sub2 = new GradingSubMark("2", GradingVerdict.Incorrect);
        var sub3 = new GradingSubMark("3", GradingVerdict.Partial);
        var tallResult = new GradingResult(
            GradingVerdict.Partial,
            "1, 2, 3",
            "1, 2, 3",
            "1, 4, 3",
            0.8,
            null,
            "test",
            DateTimeOffset.UtcNow,
            tallRect,
            3d,
            SubMarks: [sub1, sub2, sub3]);

        using (var bitmap = new SKBitmap(900, 1260))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            GradingMarkRenderer.DrawResult(canvas, tallResult, 900, 1260);

            var box = tallRect.ToPixelRect(900, 1260);
            var (_, _, radius) = GradingMarkRenderer.ResolveAnchor(box, null, 900, 1260);
            var a1 = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub1, 0, 3, radius, 900, 1260);
            var a2 = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub2, 1, 3, radius, 900, 1260);
            var a3 = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub3, 2, 3, radius, 900, 1260);

            // 高题框（高 >= 宽×0.45）在右侧竖排分布，间距不小于笔锋半径
            Assert.True(a2.Y - a1.Y >= radius);
            Assert.True(a3.Y - a2.Y >= radius);
            Assert.True(HasPixelMatching(bitmap, a1.X, a1.Y, radius + 8, p => p.Green > 110 && p.Green > p.Red + 25));
            Assert.True(HasPixelMatching(bitmap, a2.X, a2.Y, radius + 8, p => p.Red > 150 && p.Red > p.Green + 40));
            Assert.True(HasPixelMatching(bitmap, a3.X, a3.Y, radius + 8, p => p.Red > 130 && p.Green >= 45 && p.Blue < p.Red - 40));
        }

        // 扁题框（高 < 宽×0.45）在框内横排分布
        var wideRect = new Homework.Core.Recognition.NormalizedRect(0.10, 0.30, 0.70, 0.12);
        var wideResult = tallResult with { Rect = wideRect };
        using (var wideBitmap = new SKBitmap(900, 1260))
        using (var wideCanvas = new SKCanvas(wideBitmap))
        {
            wideCanvas.Clear(SKColors.White);
            GradingMarkRenderer.DrawResult(wideCanvas, wideResult, 900, 1260);

            var wideBox = wideRect.ToPixelRect(900, 1260);
            var (_, _, radius) = GradingMarkRenderer.ResolveAnchor(wideBox, null, 900, 1260);
            var w1 = GradingMarkRenderer.ResolveSubMarkAnchor(wideBox, sub1, 0, 3, radius, 900, 1260);
            var w2 = GradingMarkRenderer.ResolveSubMarkAnchor(wideBox, sub2, 1, 3, radius, 900, 1260);
            var w3 = GradingMarkRenderer.ResolveSubMarkAnchor(wideBox, sub3, 2, 3, radius, 900, 1260);

            Assert.True(w2.X - w1.X >= radius);
            Assert.True(w3.X - w2.X >= radius);
            Assert.True(HasPixelMatching(wideBitmap, w1.X, w1.Y, radius + 8, p => p.Green > 110 && p.Green > p.Red + 25));
            Assert.True(HasPixelMatching(wideBitmap, w2.X, w2.Y, radius + 8, p => p.Red > 150 && p.Red > p.Green + 40));
            Assert.True(HasPixelMatching(wideBitmap, w3.X, w3.Y, radius + 8, p => p.Red > 130 && p.Green >= 45 && p.Blue < p.Red - 40));
        }
    }

    private static bool HasPixelMatching(SKBitmap bitmap, int cx, int cy, int halfSpan, Func<SKColor, bool> predicate)
    {
        for (var y = Math.Max(0, cy - halfSpan); y <= Math.Min(bitmap.Height - 1, cy + halfSpan); y++)
        {
            for (var x = Math.Max(0, cx - halfSpan); x <= Math.Min(bitmap.Width - 1, cx + halfSpan); x++)
            {
                if (predicate(bitmap.GetPixel(x, y)))
                    return true;
            }
        }
        return false;
    }
}
