using Homework.Core;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>按归一化区域裁切页面，供批改预览与落笔共用。</summary>
public static class GradingRegionCropper
{
    /// <summary>计算题目框按 marginRatio 四边外扩并夹在页面 [0,1] 内的归一化区域，与 <see cref="Crop"/> 同源。</summary>
    public static NormalizedRect ExpandedRect(NormalizedRect rect, double marginRatio)
    {
        var clamped = rect.Clamp();
        var margin = double.IsFinite(marginRatio) && marginRatio >= 0d ? marginRatio : 0d;
        var left = Math.Max(0d, clamped.X - margin);
        var top = Math.Max(0d, clamped.Y - margin);
        var right = Math.Min(1d, clamped.X + clamped.Width + margin);
        var bottom = Math.Min(1d, clamped.Y + clamped.Height + margin);
        return new NormalizedRect(left, top, Math.Max(0d, right - left), Math.Max(0d, bottom - top));
    }

    /// <summary>
    /// 把裁图内部（0..1）定位到的答案矩形映射回整页（0..1）归一化坐标；输入无效时返回 null。
    /// </summary>
    public static NormalizedRect? MapCropRectToPage(
        NormalizedRect questionRect, double marginRatio, NormalizedRect? cropLocalRect) =>
        MapCropRectToPageCore(questionRect, marginRatio, cropLocalRect, requireStandardSize: true);

    /// <summary>
    /// 把裁图内部（0..1）定位到的小题/涂卡选项框映射回整页（0..1）归一化坐标。
    /// 使用 <see cref="NormalizedRect.MinSubMarkSize"/>，避免答题卡单颗填涂气泡在整页坐标系下被 0.02 阈值丢弃。
    /// </summary>
    public static NormalizedRect? MapSubMarkCropRectToPage(
        NormalizedRect questionRect, double marginRatio, NormalizedRect? cropLocalRect) =>
        MapCropRectToPageCore(questionRect, marginRatio, cropLocalRect, requireStandardSize: false);

    private static NormalizedRect? MapCropRectToPageCore(
        NormalizedRect questionRect, double marginRatio, NormalizedRect? cropLocalRect, bool requireStandardSize)
    {
        if (cropLocalRect is not { } local) return null;
        var clampedLocal = local.Clamp();
        if (requireStandardSize ? !clampedLocal.IsUsable : !clampedLocal.IsUsableSubMark) return null;

        var exp = ExpandedRect(questionRect, marginRatio);
        if (!exp.IsUsable) return null;

        var mapped = new NormalizedRect(
            exp.X + clampedLocal.X * exp.Width,
            exp.Y + clampedLocal.Y * exp.Height,
            clampedLocal.Width * exp.Width,
            clampedLocal.Height * exp.Height).Clamp();
        return (requireStandardSize ? mapped.IsUsable : mapped.IsUsableSubMark) ? mapped : null;
    }

    /// <summary>
    /// 先夹取区域，再按 marginRatio（相对页宽 / 页高的比例）四边外扩并夹在页内；
    /// 裁完若长边超过 maxEdge 则等比缩小，绝不放大。返回的位图由调用方 Dispose。
    /// </summary>
    public static SKBitmap Crop(SKBitmap page, NormalizedRect rect, double marginRatio, int maxEdge)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!double.IsFinite(marginRatio) || marginRatio < 0d)
            throw new HomeworkException("裁切边距无效，请检查设置。");
        if (maxEdge < 1) maxEdge = 1;

        var clamped = rect.Clamp();
        if (!clamped.IsUsable)
            throw new HomeworkException("区域太小，请重新框选。");

        // 外扩在归一化空间做，再夹回 0..1，保证裁切框不越出页面。
        var expanded = ExpandedRect(clamped, marginRatio);

        var pixel = expanded.ToPixelRect(page.Width, page.Height);
        var x = Math.Clamp(pixel.Left, 0, page.Width);
        var y = Math.Clamp(pixel.Top, 0, page.Height);
        var cropRight = Math.Clamp(pixel.Right, x, page.Width);
        var cropBottom = Math.Clamp(pixel.Bottom, y, page.Height);
        var width = cropRight - x;
        var height = cropBottom - y;
        if (width < 1 || height < 1)
            throw new HomeworkException("区域太小，请重新框选。");

        var scale = Math.Min(1d, (double)maxEdge / Math.Max(width, height));
        var outWidth = Math.Max(1, (int)Math.Round(width * scale));
        var outHeight = Math.Max(1, (int)Math.Round(height * scale));

        var result = new SKBitmap(new SKImageInfo(outWidth, outHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            using var canvas = new SKCanvas(result);
            using var image = SKImage.FromBitmap(page);
            var sampling = scale >= 1d
                ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
            canvas.DrawImage(
                image,
                new SKRect(x, y, cropRight, cropBottom),
                new SKRect(0, 0, outWidth, outHeight),
                sampling);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
