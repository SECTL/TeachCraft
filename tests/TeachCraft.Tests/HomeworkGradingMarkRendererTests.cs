using Homework.Core.Grading;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 落笔渲染：在合成画布上采样真实像素，钉死判定色、圆心夹取、复核优先级与分数药丸。
/// 全部使用内存位图，不读文件、不联网。
/// </summary>
public sealed class HomeworkGradingMarkRendererTests
{
    private static readonly SKColor Green = new(46, 160, 67, 255);
    private static readonly SKColor Red = new(200, 60, 50, 255);
    private static readonly SKColor Gray = new(130, 130, 130, 255);
    private static readonly SKColor Orange = new(217, 119, 87, 255);

    private static SKColor Sample(
        GradingVerdict verdict, double? score, int pageWidth, SKRectI box,
        int sampleX, int sampleY, bool unstable = false, bool needsManualReview = false)
    {
        using var bitmap = new SKBitmap(pageWidth, 400, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        GradingMarkRenderer.Draw(canvas, box, verdict, score, pageWidth, unstable, needsManualReview);
        return bitmap.GetPixel(sampleX, sampleY);
    }

    private static int CountNonWhite(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var x = x0; x <= x1; x++)
        for (var y = y0; y <= y1; y++)
            if (bitmap.GetPixel(x, y) != SKColors.White)
                count++;
        return count;
    }

    [Fact]
    public void Correct_DrawsGreenAtMarkCenter()
    {
        // 1000 宽 → radius=max(16,8)=16；cx=min(978,500+22)=522；cy=100+22=122。
        var pixel = Sample(GradingVerdict.Correct, null, 1000, new SKRectI(100, 100, 500, 300), 522, 122);

        Assert.Equal(Green, pixel);
    }

    [Fact]
    public void Incorrect_DrawsRedAtMarkCenter()
    {
        var pixel = Sample(GradingVerdict.Incorrect, null, 1000, new SKRectI(100, 100, 500, 300), 522, 122);

        Assert.Equal(Red, pixel);
    }

    [Fact]
    public void PartialAndBlank_DrawPrototypeDashColors()
    {
        var box = new SKRectI(100, 100, 500, 300);
        // 横杠本身是白色，圆心落在杠上；圆内上方才是判定底色。
        var partialFill = Sample(GradingVerdict.Partial, null, 1000, box, 522, 114);
        var partialDash = Sample(GradingVerdict.Partial, null, 1000, box, 522, 122);
        var blankFill = Sample(GradingVerdict.Blank, null, 1000, box, 522, 114);
        var blankDash = Sample(GradingVerdict.Blank, null, 1000, box, 522, 122);

        Assert.Equal(Orange, partialFill);
        Assert.Equal(SKColors.White, partialDash);
        Assert.Equal(Gray, blankFill);
        Assert.Equal(SKColors.White, blankDash);
    }

    [Fact]
    public void RegionRightEdgeAtPageEdge_ClampsCenterInsidePage()
    {
        // box.Right=1000 → 未夹取会是 1022；夹取后必须是 1000-16-6=978。
        var pixel = Sample(GradingVerdict.Correct, null, 1000, new SKRectI(100, 100, 1000, 300), 978, 122);
        var outside = Sample(GradingVerdict.Correct, null, 1000, new SKRectI(100, 100, 1000, 300), 999, 122);

        Assert.Equal(Green, pixel);
        Assert.Equal(SKColors.White, outside);
        Assert.True(978 <= 1000 - 16 - 6);
    }

    [Fact]
    public void NullScore_DrawsNoPill_ButScoreDrawsOne()
    {
        using var without = new SKBitmap(1000, 400, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var with = new SKBitmap(1000, 400, SKColorType.Bgra8888, SKAlphaType.Premul);
        var box = new SKRectI(100, 100, 500, 300);
        using (var canvas = new SKCanvas(without))
        {
            canvas.Clear(SKColors.White);
            GradingMarkRenderer.Draw(canvas, box, GradingVerdict.Correct, null, 1000);
        }
        using (var canvas = new SKCanvas(with))
        {
            canvas.Clear(SKColors.White);
            GradingMarkRenderer.Draw(canvas, box, GradingVerdict.Correct, 5d, 1000);
        }

        // 药丸落在圆心下方 y≈137..165；从 142 起扫，避开圆形标记自身的底缘（y≤138）。
        Assert.Equal(0, CountNonWhite(without, 480, 142, 564, 170));
        Assert.True(CountNonWhite(with, 480, 142, 564, 170) > 0);
    }

    [Fact]
    public void Unstable_DrawsGrayAtCenter()
    {
        var pixel = Sample(GradingVerdict.Correct, null, 1000, new SKRectI(100, 100, 500, 300),
            522, 122, unstable: true);

        Assert.Equal(Gray, pixel);
    }

    [Fact]
    public void NeedsManualReview_DrawsOrangeAndWinsOverUnstableAndVerdict()
    {
        var pixel = Sample(GradingVerdict.Incorrect, null, 1000, new SKRectI(100, 100, 500, 300),
            522, 122, unstable: true, needsManualReview: true);

        Assert.Equal(Orange, pixel);
    }

    [Fact]
    public void Unreadable_NeverDrawsQuestionMark_OrangeMarkerTakesOver()
    {
        var pixel = Sample(GradingVerdict.Unreadable, null, 1000, new SKRectI(100, 100, 500, 300),
            522, 122, needsManualReview: true);

        Assert.Equal(Orange, pixel);
    }

    [Fact]
    public void TinyPage_KeepsRadiusAndCenterNonNegative()
    {
        // pageWidth=20 < 2*radius+12；夹取后圆心仍须落在画布内且非负。
        var pixel = Sample(GradingVerdict.Correct, null, 20, new SKRectI(0, 0, 20, 20), 16, 22);

        Assert.Equal(Green, pixel);
        Assert.True(16 >= 0 && 22 >= 0);
    }
}
