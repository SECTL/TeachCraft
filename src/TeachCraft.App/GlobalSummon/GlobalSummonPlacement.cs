using System;
using Avalonia;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 悬浮框的落位：当前活动显示器居中偏上，并且**无论如何不出屏**。
/// 纯函数：多显示器、不同缩放比例、高 DPI 与 1366×768 都靠这一处钳制，
/// 因此可以脱离窗口单测。
/// </summary>
public static class GlobalSummonPlacement
{
    /// <summary>悬浮框宽度（DIP）。需求区间是 700–760。</summary>
    public const double DefaultWidth = 720;

    public const double MinWidth = 700;

    public const double MaxWidth = 760;

    /// <summary>纵向落点：工作区高度的 20% 处（居中偏上）。</summary>
    public const double TopBias = 0.2;

    /// <summary>
    /// 算出左上角的物理像素坐标。scaling 是屏幕缩放（DIP → 物理像素），
    /// widthDip / heightDip 是窗口的 DIP 尺寸。
    /// </summary>
    public static PixelPoint Compute(PixelRect workingArea, double scaling, double widthDip, double heightDip)
    {
        var scale = scaling > 0 ? scaling : 1.0;
        var width = (int)Math.Ceiling(Math.Max(0, widthDip) * scale);
        var height = (int)Math.Ceiling(Math.Max(0, heightDip) * scale);

        var freeX = workingArea.Width - width;
        var freeY = workingArea.Height - height;

        var x = workingArea.X + (freeX > 0 ? freeX / 2 : 0);
        var y = workingArea.Y + (freeY > 0 ? (int)Math.Round(freeY * TopBias) : 0);

        // 钳制：窗口比工作区还大时贴左上角，绝不把内容推到屏幕外。
        var maxX = Math.Max(workingArea.X, workingArea.Right - width);
        var maxY = Math.Max(workingArea.Y, workingArea.Bottom - height);

        return new PixelPoint(
            Math.Clamp(x, workingArea.X, maxX),
            Math.Clamp(y, workingArea.Y, maxY));
    }

    /// <summary>把宽度收进 700–760 DIP，同时不超出工作区。</summary>
    public static double ResolveWidth(double workingAreaWidthDip)
    {
        if (workingAreaWidthDip <= 0) return DefaultWidth;
        return Math.Clamp(DefaultWidth, Math.Min(MinWidth, workingAreaWidthDip), MaxWidth);
    }

    /// <summary>结果区高度上限：既不撑满屏幕，也给输入框与底栏留出位置。</summary>
    public static double ResolveMaxHeight(double workingAreaHeightDip)
    {
        if (workingAreaHeightDip <= 0) return 460;
        return Math.Clamp(workingAreaHeightDip - 120, 180, 460);
    }
}
