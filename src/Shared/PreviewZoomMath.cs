using System;
using System.Globalization;

namespace TeachCraft.Shared;

/// <summary>
/// 预览缩放的纯计算：范围钳制、预设步进、适应窗口与格式化（供辑册与成卷共用）。
/// </summary>
internal static class PreviewZoomMath
{
    public const double DefaultMinPercent = 10;
    public const double MaxPercent = 400;

    private static readonly double[] Presets =
    [
        5, 8, 10, 15, 20, 25, 33, 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200, 250, 300, 400,
    ];

    public static double Clamp(double percent, double minPercent = DefaultMinPercent) =>
        Math.Clamp(percent, minPercent, MaxPercent);

    /// <summary>按方向跳到相邻预设档位；已在端点时停在端点。</summary>
    public static double Step(double percent, int direction, double minPercent = DefaultMinPercent)
    {
        var current = Clamp(percent, minPercent);
        if (direction == 0) return current;

        if (direction > 0)
        {
            foreach (var preset in Presets)
            {
                if (preset < minPercent - 0.01) continue;
                if (preset > current + 0.01) return Clamp(preset, minPercent);
            }
            return MaxPercent;
        }

        for (var i = Presets.Length - 1; i >= 0; i--)
        {
            if (Presets[i] < minPercent - 0.01) continue;
            if (Presets[i] < current - 0.01) return Clamp(Presets[i], minPercent);
        }
        return minPercent;
    }

    /// <summary>
    /// 把图片按较长边塞进视口，返回百分比并钳制。任一尺寸无效时回落到 100%。
    /// </summary>
    public static double Fit(
        int imageWidth,
        int imageHeight,
        double viewportWidth,
        double viewportHeight,
        double minPercent = DefaultMinPercent)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
            return Clamp(100, minPercent);

        var scale = Math.Min(viewportWidth / imageWidth, viewportHeight / imageHeight) * 100.0;
        if (!double.IsFinite(scale) || scale <= 0) return Clamp(100, minPercent);
        return Clamp(scale, minPercent);
    }

    /// <summary>四舍五入到整数百分比，固定不变的文化，避免某些区域设置输出「181,5%」。</summary>
    public static string Format(double percent, double minPercent = DefaultMinPercent)
    {
        var rounded = (int)Math.Round(Clamp(percent, minPercent), MidpointRounding.AwayFromZero);
        return rounded.ToString(CultureInfo.InvariantCulture) + "%";
    }
}
