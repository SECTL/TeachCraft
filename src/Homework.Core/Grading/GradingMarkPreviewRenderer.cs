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
    public static SKBitmap Render(int width, int height, IReadOnlyList<GradingResult> marks)
    {
        ArgumentNullException.ThrowIfNull(marks);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var scale = Math.Min(1d, MaxEdge / (double)Math.Max(width, height));
        var bitmapWidth = Math.Max(1, (int)Math.Round(width * scale));
        var bitmapHeight = Math.Max(1, (int)Math.Round(height * scale));

        var bitmap = new SKBitmap(bitmapWidth, bitmapHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (marks.Count == 0) return bitmap;

        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        foreach (var mark in marks)
            GradingMarkRenderer.Draw(
                canvas,
                mark.Rect.ToPixelRect(bitmapWidth, bitmapHeight),
                mark.Verdict,
                mark.ShowScore ? mark.Score : null,
                bitmapWidth,
                mark.Unstable,
                mark.NeedsManualReview);
        return bitmap;
    }
}
