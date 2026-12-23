using Homework.Core.Models;
using SkiaSharp;

namespace Homework.Core.Pages;

/// <summary>单页空白检测的量化指标，便于测试断言与后续调优。</summary>
public sealed record BlankPageMetrics(
    bool IsBlank,
    int PaperLuma,
    double InkRatio,
    int ActiveCells,
    double MaxCellInkRatio);

/// <summary>被判定为空白的未匹配页候选。</summary>
public sealed record BlankPageCandidate(
    Guid PageId,
    int Index,
    string Label,
    BlankPageMetrics Metrics);

/// <summary>
/// 纯本机空白页检测器：用于在双面扫描单面试卷时识别空白背面。
/// 只检查中心 90% 区域（跳过扫描仪黑边阴影），依据纸张中位亮度与局部块状深色墨迹密度判断，
/// 避免把稀疏简答题误删，同时容忍普通纸张噪点与轻微透字。
/// </summary>
public static class BlankPageDetector
{
    public const int AnalysisMaxEdge = 400;
    public const int AnalysisPdfDpi = 100;

    private const double EdgeMarginRatio = 0.05;
    private const int MinPaperLuma = 140;
    private const int InkDrop = 42;
    private const int StrongInkDrop = 65;
    private const int GridColumns = 12;
    private const int GridRows = 16;
    private const int CellMinStrongInkPixels = 4;
    private const double MaxBlankInkRatio = 0.0015;
    private const double CellHotspotRatio = 0.025;
    private const int MinActiveCellsForContent = 3;

    /// <summary>对位图做像素级空白判定；调用方负责位图生命周期。</summary>
    public static BlankPageMetrics AnalyzeBitmap(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (width < 4 || height < 4)
            return new BlankPageMetrics(false, 0, 0, 0, 0);

        var left = Math.Clamp((int)Math.Floor(width * EdgeMarginRatio), 0, width - 1);
        var top = Math.Clamp((int)Math.Floor(height * EdgeMarginRatio), 0, height - 1);
        var right = Math.Clamp((int)Math.Ceiling(width * (1.0 - EdgeMarginRatio)), left + 1, width);
        var bottom = Math.Clamp((int)Math.Ceiling(height * (1.0 - EdgeMarginRatio)), top + 1, height);

        var regionW = right - left;
        var regionH = bottom - top;
        var totalPixels = regionW * regionH;
        if (totalPixels <= 0)
            return new BlankPageMetrics(false, 0, 0, 0, 0);

        Span<int> histogram = stackalloc int[256];
        var bgra = bitmap.ColorType == SKColorType.Bgra8888;
        SKBitmap? converted = null;
        var source = bitmap;
        if (!bgra)
        {
            converted = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(converted);
            canvas.DrawBitmap(bitmap, 0, 0);
            source = converted;
        }

        try
        {
            var pixels = source.GetPixelSpan();
            var rowBytes = source.RowBytes;
            if (pixels.IsEmpty)
                return new BlankPageMetrics(false, 0, 0, 0, 0);

            for (var y = top; y < bottom; y++)
            {
                var rowOffset = y * rowBytes;
                for (var x = left; x < right; x++)
                {
                    var offset = rowOffset + x * 4;
                    var luma = PixelLuma(pixels, offset);
                    histogram[luma]++;
                }
            }

            var paperLuma = MedianFromHistogram(histogram, totalPixels);
            if (paperLuma < MinPaperLuma)
                return new BlankPageMetrics(false, paperLuma, 1.0, GridColumns * GridRows, 1.0);

            var inkThreshold = Math.Clamp(paperLuma - InkDrop, 40, 195);
            var strongThreshold = Math.Clamp(paperLuma - StrongInkDrop, 25, 175);

            Span<int> cellStrongCounts = stackalloc int[GridColumns * GridRows];
            Span<int> cellTotals = stackalloc int[GridColumns * GridRows];
            var inkCount = 0;

            for (var y = top; y < bottom; y++)
            {
                var rowOffset = y * rowBytes;
                var gy = Math.Min(GridRows - 1, (y - top) * GridRows / regionH);
                var rowBaseCell = gy * GridColumns;

                for (var x = left; x < right; x++)
                {
                    var gx = Math.Min(GridColumns - 1, (x - left) * GridColumns / regionW);
                    var cellIndex = rowBaseCell + gx;
                    cellTotals[cellIndex]++;

                    var luma = PixelLuma(pixels, rowOffset + x * 4);
                    if (luma <= inkThreshold)
                    {
                        inkCount++;
                        if (luma <= strongThreshold)
                            cellStrongCounts[cellIndex]++;
                    }
                }
            }

            var activeCells = 0;
            var maxCellRatio = 0.0;
            for (var i = 0; i < cellStrongCounts.Length; i++)
            {
                var count = cellStrongCounts[i];
                var cellTotal = cellTotals[i];
                if (cellTotal <= 0) continue;

                var ratio = (double)count / cellTotal;
                if (ratio > maxCellRatio) maxCellRatio = ratio;
                if (count >= CellMinStrongInkPixels) activeCells++;
            }

            var inkRatio = (double)inkCount / totalPixels;
            var hasLocalContent = maxCellRatio >= CellHotspotRatio || activeCells >= MinActiveCellsForContent;
            var isBlank = inkRatio <= MaxBlankInkRatio && !hasLocalContent;
            return new BlankPageMetrics(isBlank, paperLuma, inkRatio, activeCells, maxCellRatio);
        }
        finally
        {
            converted?.Dispose();
        }
    }

    /// <summary>解码指定作业页并检测是否为空白页。</summary>
    public static BlankPageMetrics AnalyzePage(HomeworkPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        using var decoded = PageImageDecoder.DecodePage(page, AnalysisMaxEdge, AnalysisPdfDpi);
        return AnalyzeBitmap(decoded.Bitmap);
    }

    /// <summary>
    /// 扫描未匹配页，按页面顺序返回被判定为空白的候选集合；
    /// 已经匹配给学生或已有批改/识别结果的页面不参与清理，确保不误伤老师工作成果。
    /// </summary>
    public static IReadOnlyList<BlankPageCandidate> FindUnmatchedBlankPages(
        IReadOnlyList<HomeworkPage> pages,
        IProgress<int>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var targets = pages
            .Where(p => p.Kind != HomeworkPageKind.EssayEvaluation &&
                        p.StudentId is null &&
                        p.Recognition is null &&
                        (p.Grading is null || p.Grading.Count == 0))
            .OrderBy(p => p.Index)
            .ToList();

        if (targets.Count == 0)
        {
            progress?.Report(100);
            return Array.Empty<BlankPageCandidate>();
        }

        var found = new List<BlankPageCandidate>();
        for (var i = 0; i < targets.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = targets[i];
            var metrics = AnalyzePage(page);
            if (metrics.IsBlank)
                found.Add(new BlankPageCandidate(page.Id, page.Index, page.UnknownLabel, metrics));

            progress?.Report((i + 1) * 100 / targets.Count);
        }

        return found;
    }

    private static int PixelLuma(ReadOnlySpan<byte> bgra, int offset)
    {
        var a = bgra[offset + 3];
        if (a == 0) return 255;

        int b = bgra[offset];
        int g = bgra[offset + 1];
        int r = bgra[offset + 2];
        if (a < 255)
        {
            // Premul BGRA 合成到白底纸面，保证带透明边 PNG 不会把透明背景误算为黑色墨迹。
            var invA = 255 - a;
            b = Math.Min(255, b + invA);
            g = Math.Min(255, g + invA);
            r = Math.Min(255, r + invA);
        }
        return (299 * r + 587 * g + 114 * b) / 1000;
    }

    private static int MedianFromHistogram(ReadOnlySpan<int> histogram, int totalPixels)
    {
        var target = totalPixels / 2;
        var cumulative = 0;
        for (var luma = 0; luma < histogram.Length; luma++)
        {
            cumulative += histogram[luma];
            if (cumulative > target) return luma;
        }
        return 255;
    }
}
