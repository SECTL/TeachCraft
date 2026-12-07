using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Homework.App;

/// <summary>
/// 把 Core 渲染出的透明标记层 <see cref="SKBitmap"/> 转成 Avalonia 位图：
/// 直接拷贝 Bgra8888 预乘像素到 <see cref="WriteableBitmap"/>，避免缩放/刷标时重复 PNG 编解码开销；
/// 与原 SkiaSharp 位图各持独立内存。
/// </summary>
public static class GradingPreviewBitmap
{
    public static Bitmap? ToBitmap(SKBitmap bitmap)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0) return null;

        SKBitmap? converted = null;
        var src = bitmap;
        if (bitmap.ColorType != SKColorType.Bgra8888 || bitmap.AlphaType != SKAlphaType.Premul)
        {
            converted = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (!bitmap.CopyTo(converted, SKColorType.Bgra8888))
            {
                converted.Dispose();
                return null;
            }
            src = converted;
        }

        try
        {
            var writeable = new WriteableBitmap(
                new PixelSize(src.Width, src.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);
            using var fb = writeable.Lock();
            var srcPtr = src.GetPixels();
            var dstPtr = fb.Address;
            var srcStride = src.RowBytes;
            var dstStride = fb.RowBytes;
            var copyBytes = Math.Min(srcStride, dstStride);
            if (copyBytes <= 0 || srcPtr == IntPtr.Zero || dstPtr == IntPtr.Zero)
                return writeable;

            var rowBuffer = new byte[copyBytes];
            for (var y = 0; y < src.Height; y++)
            {
                Marshal.Copy(srcPtr + y * srcStride, rowBuffer, 0, copyBytes);
                Marshal.Copy(rowBuffer, 0, dstPtr + y * dstStride, copyBytes);
            }
            return writeable;
        }
        finally
        {
            converted?.Dispose();
        }
    }
}
