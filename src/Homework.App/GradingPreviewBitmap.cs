using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Homework.App;

/// <summary>
/// 把 Core 渲染出的透明标记层 <see cref="SKBitmap"/> 转成 Avalonia 位图：经 PNG 内存流编解码。
/// 不直接共享 Skia 位图的原生内存——Avalonia 位图与 SkiaSharp 位图不同源，只交换编码后的像素。
/// </summary>
public static class GradingPreviewBitmap
{
    public static Bitmap? ToBitmap(SKBitmap bitmap)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0) return null;

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream();
        data.SaveTo(stream);
        stream.Position = 0;
        return new Bitmap(stream);
    }
}
