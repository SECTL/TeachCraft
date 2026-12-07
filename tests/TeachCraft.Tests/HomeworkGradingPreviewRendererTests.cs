using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改过程的透明预览层：只画判定标记（复用导出端 <see cref="GradingMarkRenderer"/>），
/// 绝不画页面内容。全部用内存位图采样真实像素钉死：空白处必须全透明、锚点附近必须出现手写笔锋判定色。
/// </summary>
public sealed class HomeworkGradingPreviewRendererTests
{
    private static readonly SKColor Green = GradingMarkRenderer.CorrectColor;

    private static GradingResult Mark(
        GradingVerdict verdict = GradingVerdict.Correct,
        bool showScore = false,
        bool unstable = false,
        bool needsManualReview = false,
        NormalizedRect? answerRect = null) =>
        new(verdict, null, null, null, null, null, "fake", DateTimeOffset.UtcNow,
            // 1000×400 页上落在 (100,100,500,300)，与 MarkRendererTests 的采样几何一致。
            new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d), 5d,
            Unstable: unstable, NeedsManualReview: needsManualReview, ShowScore: showScore,
            AnswerRect: answerRect);

    [Fact]
    public void Render_WithMarks_StrokeIsOpaqueMarkColorNearAnchor_BlankAreaIsTransparent()
    {
        using var bitmap = GradingMarkPreviewRenderer.Render(1000, 400, [Mark()]);
        var box = new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d).ToPixelRect(1000, 400);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);

        Assert.True(HasOpaqueColorNear(bitmap, cx, cy, r + 6, Green));
        Assert.Equal(0, bitmap.GetPixel(60, 380).Alpha);
        Assert.Equal(0, bitmap.GetPixel(900, 20).Alpha);
    }

    [Fact]
    public void Render_WithAnswerRect_DrawsPenStrokeOnStudentAnswer()
    {
        var qRect = new NormalizedRect(0.1d, 0.25d, 0.8d, 0.5d);
        var ansRect = new NormalizedRect(0.2d, 0.35d, 0.14d, 0.12d);
        var result = Mark(answerRect: ansRect) with { Rect = qRect };

        using var bitmap = GradingMarkPreviewRenderer.Render(1000, 400, [result]);
        var ansBox = ansRect.ToPixelRect(1000, 400);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(qRect.ToPixelRect(1000, 400), ansBox, 1000, 400);

        Assert.InRange(cx, ansBox.Left, ansBox.Right + 4);
        Assert.True(HasOpaqueColorNear(bitmap, cx, cy, r + 6, Green));
        // 原题框右侧边缘保持透明，确认留痕没有再挂回右侧边栏。
        Assert.Equal(0, bitmap.GetPixel(880, 140).Alpha);
    }

    [Fact]
    public void Render_WithoutMarks_NothingIsDrawn()
    {
        using var bitmap = GradingMarkPreviewRenderer.Render(1000, 400, Array.Empty<GradingResult>());

        for (var x = 0; x < bitmap.Width; x += 97)
            for (var y = 0; y < bitmap.Height; y += 89)
                Assert.Equal(0, bitmap.GetPixel(x, y).Alpha);
        Assert.Equal(0, bitmap.GetPixel(999, 399).Alpha);
        Assert.Equal(0, bitmap.GetPixel(0, 0).Alpha);
    }

    [Fact]
    public void Render_UnstableAndManualReviewFlags_PassThroughToTheMark()
    {
        using var unstable = GradingMarkPreviewRenderer.Render(
            1000, 400, [Mark(unstable: true)]);
        using var review = GradingMarkPreviewRenderer.Render(
            1000, 400, [Mark(needsManualReview: true)]);

        var box = new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d).ToPixelRect(1000, 400);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);

        // 待复核 = 灰、待人工审查 = 橙（与 MarkRendererTests 的判定色一致）。
        Assert.True(HasOpaqueColorNear(unstable, cx, cy, r + 6, GradingMarkRenderer.ReviewColor));
        Assert.True(HasOpaqueColorNear(review, cx, cy, r + 6, GradingMarkRenderer.ManualReviewColor));
    }

    [Fact]
    public void Render_DrawsScorePillOnlyWhenShowScoreIsTrue()
    {
        using var withScore = GradingMarkPreviewRenderer.Render(1000, 400, [Mark(showScore: true)]);
        using var withoutScore = GradingMarkPreviewRenderer.Render(1000, 400, [Mark(showScore: false)]);
        var box = new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d).ToPixelRect(1000, 400);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(box, null, 1000, 400);

        var sx0 = cx + 10;
        var sy0 = cy + (int)Math.Ceiling(r * 0.48d) + 2;
        Assert.True(HasOpaquePixel(withScore, sx0, sy0, Math.Min(999, sx0 + 48), Math.Min(399, sy0 + 30)));
        Assert.False(HasOpaquePixel(withoutScore, sx0, sy0, Math.Min(999, sx0 + 48), Math.Min(399, sy0 + 30)));
    }

    private static bool HasOpaquePixel(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        for (var x = x0; x <= x1; x++)
            for (var y = y0; y <= y1; y++)
                if (bitmap.GetPixel(x, y).Alpha > 0)
                    return true;
        return false;
    }

    private static bool HasOpaqueColorNear(SKBitmap bitmap, int cx, int cy, int searchRadius, SKColor color)
    {
        var x0 = Math.Max(0, cx - searchRadius);
        var x1 = Math.Min(bitmap.Width - 1, cx + searchRadius);
        var y0 = Math.Max(0, cy - searchRadius);
        var y1 = Math.Min(bitmap.Height - 1, cy + searchRadius);
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                var p = bitmap.GetPixel(x, y);
                if (p.Alpha >= 245 && p.Red == color.Red && p.Green == color.Green && p.Blue == color.Blue)
                    return true;
            }
        return false;
    }

    [Fact]
    public void Render_CapsLongEdgeAt1600_AndScalesMarksWithThePage()
    {
        // 4000×2000 → 等比缩到 1600×800
        using var bitmap = GradingMarkPreviewRenderer.Render(4000, 2000, [Mark()]);

        Assert.Equal(1600, bitmap.Width);
        Assert.Equal(800, bitmap.Height);
        var box = new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d).ToPixelRect(1600, 800);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(box, null, 1600, 800);
        Assert.True(HasOpaqueColorNear(bitmap, cx, cy, r + 6, Green));
        Assert.Equal(0, bitmap.GetPixel(10, 790).Alpha);
    }

    [Fact]
    public void Render_SmallPage_IsNotUpscaled()
    {
        // 120×160 未超上限 → 按原尺寸渲染
        using var bitmap = GradingMarkPreviewRenderer.Render(120, 160, [Mark()]);

        Assert.Equal(120, bitmap.Width);
        Assert.Equal(160, bitmap.Height);
        var box = new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d).ToPixelRect(120, 160);
        var (cx, cy, r) = GradingMarkRenderer.ResolveAnchor(box, null, 120, 160);
        Assert.True(HasOpaqueColorNear(bitmap, cx, cy, r + 6, Green));
    }

    [Fact]
    public void Render_WithMultipleSubMarks_DrawsEachSubMarkOnTransparentLayer()
    {
        var qRect = new NormalizedRect(0.08d, 0.30d, 0.84d, 0.35d);
        var sub1 = new GradingSubMark("(1)", GradingVerdict.Correct, new NormalizedRect(0.14d, 0.42d, 0.14d, 0.12d));
        var sub2 = new GradingSubMark("(2)", GradingVerdict.Incorrect, new NormalizedRect(0.62d, 0.42d, 0.14d, 0.12d));
        var result = Mark(GradingVerdict.Partial, showScore: true) with
        {
            Rect = qRect,
            Score = 3d,
            SubMarks = [sub1, sub2]
        };

        using var bitmap = GradingMarkPreviewRenderer.Render(1000, 500, [result]);
        var box = qRect.ToPixelRect(1000, 500);
        var (_, _, r) = GradingMarkRenderer.ResolveAnchor(box, result.EffectiveMarkRect?.ToPixelRect(1000, 500), 1000, 500);
        var (x1, y1) = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub1, 0, 2, r, 1000, 500);
        var (x2, y2) = GradingMarkRenderer.ResolveSubMarkAnchor(box, sub2, 1, 2, r, 1000, 500);

        Assert.True(HasOpaqueColorNear(bitmap, x1, y1, r + 8, Green));
        Assert.True(HasOpaqueColorNear(bitmap, x2, y2, r + 8, GradingMarkRenderer.IncorrectColor));
        Assert.Equal(0, bitmap.GetPixel(40, 480).Alpha);
    }
}
