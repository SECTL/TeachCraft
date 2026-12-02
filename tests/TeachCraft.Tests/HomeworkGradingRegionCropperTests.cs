using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改区域裁切：全部用合成 SKBitmap（不落盘），断言像素尺寸与边界像素，
/// 不只断言「非空」。返回的位图一律由测试释放。
/// </summary>
public sealed class HomeworkGradingRegionCropperTests
{
    private const int GenerousMaxEdge = 1000;

    /// <summary>白底页，左上角蓝角、右下角红角，用来验证裁切确实贴到页边且没越界。</summary>
    private static SKBitmap Page(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var topLeft = new SKPaint { Color = SKColors.Blue, Style = SKPaintStyle.Fill })
        using (var bottomRight = new SKPaint { Color = SKColors.Red, Style = SKPaintStyle.Fill })
        {
            canvas.Clear(SKColors.White);
            canvas.DrawRect(0, 0, 10, 10, topLeft);
            canvas.DrawRect(width - 10, height - 10, 10, 10, bottomRight);
        }
        return bitmap;
    }

    [Fact]
    public void Crop_ZeroMargin_CenterHalf_Returns50x50()
    {
        using var page = Page(100, 100);
        using var cropped = GradingRegionCropper.Crop(
            page, new NormalizedRect(0.5, 0.5, 0.5, 0.5), 0d, GenerousMaxEdge);

        Assert.Equal(50, cropped.Width);
        Assert.Equal(50, cropped.Height);
    }

    [Fact]
    public void Crop_Margin01_ClampsInsidePageAndKeepsBottomRightCorner()
    {
        using var page = Page(100, 100);
        using var cropped = GradingRegionCropper.Crop(
            page, new NormalizedRect(0.5, 0.5, 0.5, 0.5), 0.1d, GenerousMaxEdge);

        Assert.Equal(60, cropped.Width);
        Assert.Equal(60, cropped.Height);
        Assert.Equal(SKColors.Red, cropped.GetPixel(59, 59));
    }

    [Fact]
    public void Crop_UnusableRect_ThrowsRegionTooSmall()
    {
        using var page = Page(100, 100);
        var ex = Assert.Throws<HomeworkException>(() => GradingRegionCropper.Crop(
            page, new NormalizedRect(0.5, 0.5, 0.001, 0.5), 0d, GenerousMaxEdge));

        Assert.Contains("区域太小", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Crop_MaxEdgeSmaller_DownscalesProportionally()
    {
        using var page = Page(200, 100);
        using var cropped = GradingRegionCropper.Crop(
            page, new NormalizedRect(0, 0, 1, 1), 0d, 50);

        Assert.Equal(50, cropped.Width);
        Assert.Equal(25, cropped.Height);
    }

    [Fact]
    public void Crop_MaxEdgeLarger_DoesNotUpscale()
    {
        using var page = Page(100, 100);
        using var cropped = GradingRegionCropper.Crop(
            page, new NormalizedRect(0.5, 0.5, 0.5, 0.5), 0d, GenerousMaxEdge);

        Assert.Equal(50, cropped.Width);
        Assert.Equal(50, cropped.Height);
    }

    [Theory]
    [InlineData(double.NaN, 0d, 1d, 1d)]
    [InlineData(0d, double.PositiveInfinity, 1d, 1d)]
    [InlineData(0d, 0d, double.NaN, 1d)]
    [InlineData(0d, 0d, 1d, double.NegativeInfinity)]
    public void Crop_NonFiniteRect_ThrowsHomeworkException(double x, double y, double width, double height)
    {
        using var page = Page(100, 100);
        Assert.Throws<HomeworkException>(() => GradingRegionCropper.Crop(
            page, new NormalizedRect(x, y, width, height), 0d, GenerousMaxEdge));
    }

    [Fact]
    public void Crop_RectAtPageEdgeWithMargin_StaysInsidePage()
    {
        using var page = Page(100, 100);
        using var cropped = GradingRegionCropper.Crop(
            page, new NormalizedRect(0, 0, 0.1, 0.1), 0.5d, GenerousMaxEdge);

        Assert.Equal(60, cropped.Width);
        Assert.Equal(60, cropped.Height);
        Assert.Equal(SKColors.Blue, cropped.GetPixel(0, 0));
    }
}
