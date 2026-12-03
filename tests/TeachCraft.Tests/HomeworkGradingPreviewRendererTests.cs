using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改过程的透明预览层：只画判定标记（复用导出端 <see cref="GradingMarkRenderer"/>），
/// 绝不画页面内容。全部用内存位图采样真实像素钉死：空白处必须全透明、圆心必须是判定色。
/// </summary>
public sealed class HomeworkGradingPreviewRendererTests
{
    private static readonly SKColor Green = new(46, 160, 67, 255);

    private static GradingResult Mark(
        GradingVerdict verdict = GradingVerdict.Correct,
        bool showScore = false,
        bool unstable = false,
        bool needsManualReview = false) =>
        new(verdict, null, null, null, null, null, "fake", DateTimeOffset.UtcNow,
            // 1000×400 页上落在 (100,100,500,300)，与 MarkRendererTests 的采样几何一致。
            new NormalizedRect(0.1d, 0.25d, 0.4d, 0.5d), 5d,
            Unstable: unstable, NeedsManualReview: needsManualReview, ShowScore: showScore);

    [Fact]
    public void Render_WithMarks_CenterIsOpaqueMarkColor_BlankAreaIsTransparent()
    {
        // 1000×400 → 不缩放；rect(0.1,0.1,0.4,0.5) → (100,100,500,300)；
        // 圆心与既有 MarkRenderer 同一夹取公式：cx=522、cy=122。
        using var bitmap = GradingMarkPreviewRenderer.Render(1000, 400, [Mark()]);

        var center = bitmap.GetPixel(522, 122);
        Assert.Equal(Green, center);
        Assert.Equal(255, center.Alpha);
        Assert.Equal(0, bitmap.GetPixel(60, 380).Alpha);
        Assert.Equal(0, bitmap.GetPixel(900, 20).Alpha);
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

        // 待复核 = 灰、待人工审查 = 橙（与 MarkRendererTests 的判定色一致）。
        Assert.Equal(new SKColor(130, 130, 130, 255), unstable.GetPixel(522, 122));
        Assert.Equal(new SKColor(217, 119, 87, 255), review.GetPixel(522, 122));
    }

    [Fact]
    public void Render_DrawsScorePillOnlyWhenShowScoreIsTrue()
    {
        // 药丸落在圆心下方 y≈142..170（与 MarkRendererTests 同一采样窗口）。
        using var withScore = GradingMarkPreviewRenderer.Render(1000, 400, [Mark(showScore: true)]);
        using var withoutScore = GradingMarkPreviewRenderer.Render(1000, 400, [Mark(showScore: false)]);

        Assert.True(HasOpaquePixel(withScore, 480, 142, 564, 170));
        Assert.False(HasOpaquePixel(withoutScore, 480, 142, 564, 170));
    }

    private static bool HasOpaquePixel(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        for (var x = x0; x <= x1; x++)
            for (var y = y0; y <= y1; y++)
                if (bitmap.GetPixel(x, y).Alpha > 0)
                    return true;
        return false;
    }

    [Fact]
    public void Render_CapsLongEdgeAt1600_AndScalesMarksWithThePage()
    {
        // 4000×2000 → 等比缩到 1600×800；rect → (160,200,800,600)；radius=max(16,13)=16 → cx=822、cy=222。
        using var bitmap = GradingMarkPreviewRenderer.Render(4000, 2000, [Mark()]);

        Assert.Equal(1600, bitmap.Width);
        Assert.Equal(800, bitmap.Height);
        Assert.Equal(Green, bitmap.GetPixel(822, 222));
        Assert.Equal(0, bitmap.GetPixel(10, 790).Alpha);
    }

    [Fact]
    public void Render_SmallPage_IsNotUpscaled()
    {
        // 120×160 未超上限 → 按原尺寸渲染；rect → (12,40,60,120)；radius=max(16,1)=16 → cx=82、cy=62。
        using var bitmap = GradingMarkPreviewRenderer.Render(120, 160, [Mark()]);

        Assert.Equal(120, bitmap.Width);
        Assert.Equal(160, bitmap.Height);
        Assert.Equal(Green, bitmap.GetPixel(82, 62));
    }
}
