namespace Homework.Core.Grading;

/// <summary>
/// AI 匹配共用的版面常量。裁切区域完全由调用方传入（老师框选并保存的 NormalizedRect），
/// 这里不写死任何位置——Core 不自行猜姓名 / 学号在哪，也绝不发送整页。
/// </summary>
public static class RosterMatchOptions
{
    /// <summary>裁切图长边上限，与批改引擎同一做法。</summary>
    public const int MaxEdge = 1600;

    /// <summary>裁切时四边外扩的边距比例（相对页宽 / 页高）。</summary>
    public const double MarginRatio = 0.006;

    /// <summary>PDF 页渲染 DPI，与填涂识别 / 批改保持一致。</summary>
    public const int PdfDpi = GradingOptions.PdfDpi;
}
