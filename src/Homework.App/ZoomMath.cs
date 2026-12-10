using TeachCraft.Shared;

namespace Homework.App;

/// <summary>
/// 预览缩放的纯计算：范围钳制、步进与适应窗口。所有入口都返回 10–400 的百分比，
/// 界面只负责把结果写进 ZoomPercent，不自己算边界。
/// </summary>
public static class ZoomMath
{
    public const double MinPercent = PreviewZoomMath.DefaultMinPercent;
    public const double MaxPercent = PreviewZoomMath.MaxPercent;

    public static double Clamp(double percent) =>
        PreviewZoomMath.Clamp(percent, MinPercent);

    /// <summary>按方向跳到相邻预设档位；已在端点时停在端点。</summary>
    public static double Step(double percent, int direction) =>
        PreviewZoomMath.Step(percent, direction, MinPercent);

    /// <summary>
    /// 把图片按较长边塞进视口，返回百分比并钳制。任一尺寸无效时回落到 100%。
    /// </summary>
    public static double Fit(int imageWidth, int imageHeight, double viewportWidth, double viewportHeight) =>
        PreviewZoomMath.Fit(imageWidth, imageHeight, viewportWidth, viewportHeight, MinPercent);

    /// <summary>四舍五入到整数百分比，固定不变的文化，避免某些区域设置输出「181,5%」。</summary>
    public static string Format(double percent) =>
        PreviewZoomMath.Format(percent, MinPercent);
}
