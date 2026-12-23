using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>AI 自动框选题目时传入的已知题目提示（来自原卷识读或既有草稿）。</summary>
public sealed record GradingQuestionHint(
    string Id,
    string Label,
    double? Score = null,
    string? Answer = null);

/// <summary>AI 在样例页上自动定位出的单题框选结果（归一化坐标 + 可选分值与题面）。</summary>
public sealed record DetectedQuestionRegion(
    string Id,
    string Label,
    NormalizedRect Rect,
    double? Score = null,
    string? Answer = null,
    string? Rubric = null,
    bool IsEssay = false,
    EssaySubject? EssaySubject = null,
    string? EssayGenre = null,
    int? EssayMinWordCount = null);

/// <summary>AI 框选与原卷识读的题块粒度：默认按大题/整块（选择题合块、计算/解答题绝不拆碎），或按印刷分格拆小题。</summary>
public enum GradingRegionGranularity
{
    /// <summary>按大题与整块（推荐默认）：选择题涂卡区合为整块，填空题一题一行，作图/实验/计算/综合题每道大题整框，不使用小数点题号。</summary>
    WholeQuestions,

    /// <summary>拆小题（按印刷分格）：选择题仍合块、空白计算/解答题仍整框，仅对带独立印刷分格/明显分行编号的小问拆成 15.1、15.2。</summary>
    SplitSubQuestions,
}

/// <summary>AI 框选切栏子图：裁剪出的子图位图、在原整页中的归一化区域及栏位说明。</summary>
public sealed record RegionDetectionPanel(
    SKBitmap Bitmap,
    NormalizedRect PageBounds,
    string? ColumnHint) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// 横版双栏 A3 / 8K 答题卡自动分栏与白边裁紧器（纯 SkiaSharp，零联网）：
/// 1. 仅在宽屏（W &gt; 1.18 H）且中缝存在真实白缝、且左右两栏均含印刷内容时拆成左/右两栏；
/// 2. 对每栏裁紧外围大片空白扫描边，让有效作答区放大 2–4 倍填满 0–1000 坐标网格；
/// 3. 将栏内检测框精确反算回整页 [0..1] 归一化坐标。
/// </summary>
public static class GradingRegionLayoutSplitter
{
    private const double LandscapeRatioThreshold = 1.18d;
    private const byte DarkLumaThreshold = 180;

    /// <summary>把整页切分为 1 个（竖版或单栏）或 2 个（横版双栏）高有效占比的检测面板。</summary>
    public static IReadOnlyList<RegionDetectionPanel> SplitIntoPanels(SKBitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var w = source.Width;
        var h = source.Height;
        if (w < 64 || h < 64)
            return [new RegionDetectionPanel(CloneBitmap(source), new NormalizedRect(0d, 0d, 1d, 1d), null)];

        var luma = ExtractLuma(source);
        if (TryFindTwoColumnGutter(luma, w, h, out var gutterX))
        {
            var overlap = Math.Max(2, (int)Math.Round(w * 0.01d));
            var leftRaw = new SKRectI(0, 0, Math.Min(w, gutterX + overlap), h);
            var rightRaw = new SKRectI(Math.Max(0, gutterX - overlap), 0, w, h);

            var leftTight = TightenWhiteMargins(luma, w, h, leftRaw);
            var rightTight = TightenWhiteMargins(luma, w, h, rightRaw);

            return
            [
                BuildPanel(source, leftTight, "左半栏（只框左半栏内真实出现的题，绝不硬凑右半栏的题）"),
                BuildPanel(source, rightTight, "右半栏（只框右半栏内真实出现的题，绝不硬凑左半栏的题）"),
            ];
        }

        var fullTight = TightenWhiteMargins(luma, w, h, new SKRectI(0, 0, w, h));
        return [BuildPanel(source, fullTight, null)];
    }

    /// <summary>将栏内归一化坐标精确反算回整页 [0..1] 归一化坐标。</summary>
    public static NormalizedRect MapPanelRectToPage(NormalizedRect panelBounds, NormalizedRect localRect)
    {
        var pb = panelBounds.Clamp();
        var lr = localRect.Clamp();
        return new NormalizedRect(
            pb.X + lr.X * pb.Width,
            pb.Y + lr.Y * pb.Height,
            lr.Width * pb.Width,
            lr.Height * pb.Height).Clamp();
    }

    /// <summary>判断双栏横版图在中缝 [42%..58%] 是否存在干净白缝，且左右两半均含足够印刷墨迹。</summary>
    internal static bool TryFindTwoColumnGutter(byte[] luma, int w, int h, out int gutterX)
    {
        gutterX = w / 2;
        if (w <= h * LandscapeRatioThreshold) return false;

        var yStart = (int)(h * 0.08d);
        var yEnd = (int)(h * 0.92d);
        var spanH = Math.Max(1, yEnd - yStart);

        // 先校验左右两半是否都有足够内容（排除纯白测试图或单侧留白图）。
        var leftDark = CountDarkInRect(luma, w, (int)(w * 0.04d), yStart, (int)(w * 0.44d), yEnd);
        var rightDark = CountDarkInRect(luma, w, (int)(w * 0.56d), yStart, (int)(w * 0.96d), yEnd);
        var halfArea = Math.Max(1d, w * 0.40d * spanH);
        if (leftDark / halfArea < 0.004d || rightDark / halfArea < 0.004d)
            return false;

        var searchLeft = (int)(w * 0.42d);
        var searchRight = (int)(w * 0.58d);
        var minGutterWidth = Math.Max(4, (int)Math.Round(w * 0.012d));

        var bestStart = -1;
        var bestLen = 0;
        var runStart = -1;
        for (var x = searchLeft; x <= searchRight; x++)
        {
            var darkCount = 0;
            for (var y = yStart; y < yEnd; y++)
            {
                if (luma[y * w + x] < DarkLumaThreshold)
                    darkCount++;
            }
            var isBlankCol = darkCount / (double)spanH < 0.015d;
            if (isBlankCol)
            {
                if (runStart < 0) runStart = x;
                var len = x - runStart + 1;
                if (len > bestLen)
                {
                    bestLen = len;
                    bestStart = runStart;
                }
            }
            else
            {
                runStart = -1;
            }
        }

        if (bestStart < 0 || bestLen < minGutterWidth)
            return false;

        gutterX = bestStart + bestLen / 2;
        return true;
    }

    private static SKRectI TightenWhiteMargins(byte[] luma, int w, int h, SKRectI region)
    {
        var rw = region.Width;
        var rh = region.Height;
        if (rw < 32 || rh < 32) return region;

        var minRowDark = Math.Max(2, (int)(rw * 0.004d));
        var minColDark = Math.Max(2, (int)(rh * 0.004d));

        var top = region.Top;
        while (top < region.Bottom - 1 && CountDarkRow(luma, w, region.Left, region.Right, top) < minRowDark) top++;
        var bottom = region.Bottom - 1;
        while (bottom > top && CountDarkRow(luma, w, region.Left, region.Right, bottom) < minRowDark) bottom--;
        var left = region.Left;
        while (left < region.Right - 1 && CountDarkCol(luma, w, top, bottom + 1, left) < minColDark) left++;
        var right = region.Right - 1;
        while (right > left && CountDarkCol(luma, w, top, bottom + 1, right) < minColDark) right--;

        var contentW = right - left + 1;
        var contentH = bottom - top + 1;
        // 内容区太小（例如纯白合成测试图或稀疏页）时不裁边，保留完整面板避免扭曲坐标。
        if (contentW < rw * 0.30d || contentH < rh * 0.30d)
            return region;

        var padX = Math.Max(8, (int)Math.Round(rw * 0.02d));
        var padY = Math.Max(8, (int)Math.Round(rh * 0.02d));
        return new SKRectI(
            Math.Max(region.Left, left - padX),
            Math.Max(region.Top, top - padY),
            Math.Min(region.Right, right + 1 + padX),
            Math.Min(region.Bottom, bottom + 1 + padY));
    }

    private static RegionDetectionPanel BuildPanel(SKBitmap source, SKRectI cropPx, string? hint)
    {
        var cw = Math.Max(1, cropPx.Width);
        var ch = Math.Max(1, cropPx.Height);
        var bmp = new SKBitmap(new SKImageInfo(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        using (var img = SKImage.FromBitmap(source))
        {
            canvas.DrawImage(img, new SKRect(cropPx.Left, cropPx.Top, cropPx.Right, cropPx.Bottom), new SKRect(0, 0, cw, ch));
        }

        var bounds = new NormalizedRect(
            cropPx.Left / (double)source.Width,
            cropPx.Top / (double)source.Height,
            cw / (double)source.Width,
            ch / (double)source.Height).Clamp();
        return new RegionDetectionPanel(bmp, bounds, hint);
    }

    internal static byte[] ExtractLuma(SKBitmap source)
    {
        var w = source.Width;
        var h = source.Height;
        using var bgra = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bgra))
        using (var img = SKImage.FromBitmap(source))
            canvas.DrawImage(img, 0, 0);

        var pixels = bgra.GetPixelSpan();
        var luma = new byte[w * h];
        for (var i = 0; i < luma.Length; i++)
        {
            var off = i * 4;
            var b = pixels[off];
            var g = pixels[off + 1];
            var r = pixels[off + 2];
            luma[i] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
        }
        return luma;
    }

    private static int CountDarkInRect(byte[] luma, int w, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * w;
            for (var x = x0; x < x1; x++)
                if (luma[row + x] < DarkLumaThreshold) count++;
        }
        return count;
    }

    private static int CountDarkRow(byte[] luma, int w, int x0, int x1, int y)
    {
        var count = 0;
        var row = y * w;
        for (var x = x0; x < x1; x++)
            if (luma[row + x] < DarkLumaThreshold) count++;
        return count;
    }

    private static int CountDarkCol(byte[] luma, int w, int y0, int y1, int x)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
            if (luma[y * w + x] < DarkLumaThreshold) count++;
        return count;
    }

    private static SKBitmap CloneBitmap(SKBitmap source)
    {
        var copy = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(copy);
        using var img = SKImage.FromBitmap(source);
        canvas.DrawImage(img, 0, 0);
        return copy;
    }
}

/// <summary>
/// 确定性印刷边框贴合器（纯 SkiaSharp）：
/// 在模型给出的框边附近小窗内搜寻真实连续印刷黑线（如答题卡选择题表格框、作图框、计算题大框及填空题左右外框），
/// 将轻微偏移的预测边精准吸合到印刷线上；无连续印刷线时原样保留预测边，绝不强行收缩或跳行。
/// </summary>
public static class GradingRegionBoxSnapper
{
    private const byte LineLumaThreshold = 175;
    private const double MinVerticalLineCoverage = 0.62d;
    private const double MinHorizontalLineCoverage = 0.60d;

    public static IReadOnlyList<DetectedQuestionRegion> SnapToPrintedBorders(
        SKBitmap samplePage,
        IReadOnlyList<DetectedQuestionRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(samplePage);
        ArgumentNullException.ThrowIfNull(regions);
        if (regions.Count == 0 || samplePage.Width < 32 || samplePage.Height < 32)
            return regions;

        var w = samplePage.Width;
        var h = samplePage.Height;
        var luma = GradingRegionLayoutSplitter.ExtractLuma(samplePage);
        var result = new List<DetectedQuestionRegion>(regions.Count);
        foreach (var region in regions)
            result.Add(region with { Rect = SnapSingle(luma, w, h, region.Rect) });
        return result;
    }

    internal static NormalizedRect SnapSingle(byte[] luma, int w, int h, NormalizedRect rect)
    {
        var clamped = rect.Clamp();
        if (!clamped.IsUsable) return clamped;

        var left = (int)Math.Round(clamped.X * w);
        var top = (int)Math.Round(clamped.Y * h);
        var right = (int)Math.Round((clamped.X + clamped.Width) * w);
        var bottom = (int)Math.Round((clamped.Y + clamped.Height) * h);
        var boxW = Math.Max(1, right - left);
        var boxH = Math.Max(1, bottom - top);

        var maxDx = Math.Min((int)Math.Round(w * 0.04d), (int)Math.Round(boxW * 0.35d));
        var maxDy = Math.Min((int)Math.Round(h * 0.035d), (int)Math.Round(boxH * 0.35d));
        var pad = Math.Max(1, (int)Math.Round(Math.Min(w, h) * 0.0018d));

        var ySpanStart = Math.Clamp(top + (int)Math.Round(boxH * 0.08d), 0, h - 1);
        var ySpanEnd = Math.Clamp(bottom - (int)Math.Round(boxH * 0.08d), ySpanStart + 1, h);
        var newLeft = FindNearestVerticalLine(luma, w, h, left, maxDx, ySpanStart, ySpanEnd) is { } sl
            ? Math.Max(0, sl - pad)
            : left;
        var newRight = FindNearestVerticalLine(luma, w, h, right, maxDx, ySpanStart, ySpanEnd) is { } sr
            ? Math.Min(w, sr + pad)
            : right;

        if (newRight - newLeft < Math.Max(2, boxW * 0.65d))
        {
            newLeft = left;
            newRight = right;
        }

        var xSpanStart = Math.Clamp(newLeft + (int)Math.Round((newRight - newLeft) * 0.06d), 0, w - 1);
        var xSpanEnd = Math.Clamp(newRight - (int)Math.Round((newRight - newLeft) * 0.06d), xSpanStart + 1, w);
        var newTop = FindNearestHorizontalLine(luma, w, h, top, maxDy, xSpanStart, xSpanEnd) is { } st
            ? Math.Max(0, st - pad)
            : top;
        var newBottom = FindNearestHorizontalLine(luma, w, h, bottom, maxDy, xSpanStart, xSpanEnd) is { } sb
            ? Math.Min(h, sb + pad)
            : bottom;

        if (newBottom - newTop < Math.Max(2, boxH * 0.65d))
        {
            newTop = top;
            newBottom = bottom;
        }

        var snapped = new NormalizedRect(
            newLeft / (double)w,
            newTop / (double)h,
            (newRight - newLeft) / (double)w,
            (newBottom - newTop) / (double)h).Clamp();

        return snapped.IsUsable
               && snapped.Width >= clamped.Width * 0.65d
               && snapped.Height >= clamped.Height * 0.65d
            ? snapped
            : clamped;
    }

    private static int? FindNearestVerticalLine(byte[] luma, int w, int h, int targetX, int maxDelta, int y0, int y1)
    {
        var span = y1 - y0;
        if (span < 8 || maxDelta < 1) return null;

        var xMin = Math.Clamp(targetX - maxDelta, 1, w - 2);
        var xMax = Math.Clamp(targetX + maxDelta, 1, w - 2);
        int? bestX = null;
        var bestDist = int.MaxValue;
        var bestCov = 0d;

        for (var x = xMin; x <= xMax; x++)
        {
            var hits = 0;
            for (var y = y0; y < y1; y++)
            {
                var row = y * w;
                if (luma[row + x] < LineLumaThreshold
                    || luma[row + x - 1] < LineLumaThreshold
                    || luma[row + x + 1] < LineLumaThreshold)
                    hits++;
            }
            var cov = hits / (double)span;
            if (cov < MinVerticalLineCoverage) continue;
            var dist = Math.Abs(x - targetX);
            if (dist < bestDist || (dist == bestDist && cov > bestCov))
            {
                bestDist = dist;
                bestCov = cov;
                bestX = x;
            }
        }
        return bestX;
    }

    private static int? FindNearestHorizontalLine(byte[] luma, int w, int h, int targetY, int maxDelta, int x0, int x1)
    {
        var span = x1 - x0;
        if (span < 8 || maxDelta < 1) return null;

        var yMin = Math.Clamp(targetY - maxDelta, 1, h - 2);
        var yMax = Math.Clamp(targetY + maxDelta, 1, h - 2);
        int? bestY = null;
        var bestDist = int.MaxValue;
        var bestCov = 0d;

        for (var y = yMin; y <= yMax; y++)
        {
            var hits = 0;
            var rPrev = (y - 1) * w;
            var rCurr = y * w;
            var rNext = (y + 1) * w;
            for (var x = x0; x < x1; x++)
            {
                if (luma[rCurr + x] < LineLumaThreshold
                    || luma[rPrev + x] < LineLumaThreshold
                    || luma[rNext + x] < LineLumaThreshold)
                    hits++;
            }
            var cov = hits / (double)span;
            if (cov < MinHorizontalLineCoverage) continue;
            var dist = Math.Abs(y - targetY);
            if (dist < bestDist || (dist == bestDist && cov > bestCov))
            {
                bestDist = dist;
                bestCov = cov;
                bestY = y;
            }
        }
        return bestY;
    }
}

/// <summary>按选定粒度归一参考题目提示清单：选择「按大题」时自动把遗留的 19.1/19.2 折叠回 19（保留题干、答案与合计分值）。</summary>
public static class GradingQuestionHintHelper
{
    public static IReadOnlyList<GradingQuestionHint> NormalizeForGranularity(
        IReadOnlyList<GradingQuestionHint> hints,
        GradingRegionGranularity granularity)
    {
        ArgumentNullException.ThrowIfNull(hints);
        if (hints.Count == 0 || granularity != GradingRegionGranularity.WholeQuestions)
            return hints;

        var result = new List<GradingQuestionHint>(hints.Count);
        var groups = new Dictionary<string, List<GradingQuestionHint>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var h in hints)
        {
            var dot = h.Id.IndexOf('.');
            var key = dot > 0 ? h.Id[..dot] : h.Id;
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
                order.Add(key);
            }
            list.Add(h);
        }

        foreach (var key in order)
        {
            var list = groups[key];
            if (list.Count == 1 && string.Equals(list[0].Id, key, StringComparison.Ordinal))
            {
                result.Add(list[0]);
                continue;
            }

            var labels = list.Select(x => $"{x.Id}：{x.Label}".Trim()).Where(s => s.Length > 0).ToArray();
            var answers = list.Where(x => !string.IsNullOrWhiteSpace(x.Answer))
                .Select(x => $"{x.Id}: {x.Answer!.Trim()}")
                .ToArray();
            var sumScore = list.Where(x => x.Score is > 0).Sum(x => x.Score!.Value);
            result.Add(new GradingQuestionHint(
                key,
                labels.Length > 0 ? string.Join("；", labels) : $"第 {key} 题",
                sumScore > 0 ? sumScore : null,
                answers.Length > 0 ? string.Join("；", answers) : null));
        }

        return result;
    }
}

/// <summary>根据样例页（原卷或答题卡）自动检测并框选各题区域的接口；默认关闭或未配置时返回空列表。</summary>
public interface IQuestionRegionDetector
{
    Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        CancellationToken token);

    Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        GradingRegionGranularity granularity,
        CancellationToken token) =>
        DetectRegionsAsync(samplePage, hints, workMode, token);
}

/// <summary>
/// 仅为 AI 框选定位生成的辅助坐标网格与候选框叠加器（绝不修改源图、不保存也不展示给老师）。
/// 保持与源图完全一致的宽高，使 0–1000 网格刻度与归一化坐标一一对应。
/// </summary>
public static class GradingRegionGridAnnotator
{
    private const int GridMax = 1000;
    private static readonly SKColor MajorLineColor = new(0x14, 0x6C, 0xA8, 0x66);
    private static readonly SKColor CenterLineColor = new(0x0E, 0x5A, 0x8A, 0x99);
    private static readonly SKColor MinorLineColor = new(0x14, 0x6C, 0xA8, 0x26);
    private static readonly SKColor LabelBgColor = new(0xFF, 0xFF, 0xFF, 0xE8);
    private static readonly SKColor LabelTextColor = new(0x0E, 0x4F, 0x7A, 0xFF);
    private static readonly SKColor BoxStrokeColor = new(0xD9, 0x38, 0x1E, 0xEB);
    private static readonly SKColor BoxFillColor = new(0xD9, 0x38, 0x1E, 0x18);
    private static readonly SKColor BoxBadgeBgColor = new(0xD9, 0x38, 0x1E, 0xF0);

    /// <summary>在源图副本上绘制 0–1000 坐标网格（每 100 主格、每 50 副格，四边及 500 中线标刻度）。</summary>
    public static SKBitmap DrawCoordinateGrid(SKBitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var copy = CloneToBgra(source);
        var w = copy.Width;
        var h = copy.Height;
        if (w < 8 || h < 8) return copy;

        var scale = Math.Clamp(Math.Min(w, h) / 1100f, 0.7f, 2.2f);
        using var canvas = new SKCanvas(copy);

        using var dash = SKPathEffect.CreateDash([4f * scale, 4f * scale], 0);
        using var minorPaint = new SKPaint
        {
            Color = MinorLineColor,
            StrokeWidth = Math.Max(1f, scale * 0.9f),
            IsAntialias = false,
            PathEffect = dash,
        };
        using var majorPaint = new SKPaint
        {
            Color = MajorLineColor,
            StrokeWidth = Math.Max(1.2f, scale * 1.2f),
            IsAntialias = false,
        };
        using var centerPaint = new SKPaint
        {
            Color = CenterLineColor,
            StrokeWidth = Math.Max(1.6f, scale * 1.7f),
            IsAntialias = false,
        };

        for (var v = 50; v < GridMax; v += 100)
        {
            var x = v * w / (float)GridMax;
            var y = v * h / (float)GridMax;
            canvas.DrawLine(x, 0, x, h, minorPaint);
            canvas.DrawLine(0, y, w, y, minorPaint);
        }

        for (var v = 100; v < GridMax; v += 100)
        {
            var x = v * w / (float)GridMax;
            var y = v * h / (float)GridMax;
            var paint = v == 500 ? centerPaint : majorPaint;
            canvas.DrawLine(x, 0, x, h, paint);
            canvas.DrawLine(0, y, w, y, paint);
        }

        using var font = new SKFont(SKTypeface.Default, Math.Clamp(13f * scale, 10f, 22f));
        using var bgPaint = new SKPaint { Color = LabelBgColor, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var textPaint = new SKPaint { Color = LabelTextColor, Style = SKPaintStyle.Fill, IsAntialias = true };

        var pad = Math.Max(2f, 2.5f * scale);
        for (var v = 100; v <= 900; v += 100)
        {
            var text = v.ToString(CultureInfo.InvariantCulture);
            var x = v * w / (float)GridMax;
            var y = v * h / (float)GridMax;
            DrawTickPill(canvas, text, x, 10f * scale, font, bgPaint, textPaint, pad, w, h);
            DrawTickPill(canvas, text, x, h - 10f * scale, font, bgPaint, textPaint, pad, w, h);
            DrawTickPill(canvas, text, x, h * 0.5f, font, bgPaint, textPaint, pad, w, h);

            DrawTickPill(canvas, text, 16f * scale, y, font, bgPaint, textPaint, pad, w, h);
            DrawTickPill(canvas, text, w - 16f * scale, y, font, bgPaint, textPaint, pad, w, h);
            DrawTickPill(canvas, text, w * 0.5f, y, font, bgPaint, textPaint, pad, w, h);
        }

        DrawTickPill(canvas, "0", 10f * scale, 10f * scale, font, bgPaint, textPaint, pad, w, h);
        DrawTickPill(canvas, "1000", w - 22f * scale, h - 10f * scale, font, bgPaint, textPaint, pad, w, h);
        return copy;
    }

    /// <summary>在坐标网格副本上再叠加初选红框与题号徽标，供二次自检修正偏移与漏框。</summary>
    public static SKBitmap DrawCandidateBoxes(SKBitmap source, IReadOnlyList<DetectedQuestionRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(regions);
        var canvasBmp = DrawCoordinateGrid(source);
        var w = canvasBmp.Width;
        var h = canvasBmp.Height;
        if (w < 8 || h < 8 || regions.Count == 0) return canvasBmp;

        var scale = Math.Clamp(Math.Min(w, h) / 1100f, 0.7f, 2.2f);
        using var canvas = new SKCanvas(canvasBmp);
        using var fillPaint = new SKPaint { Color = BoxFillColor, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint
        {
            Color = BoxStrokeColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(2f, 2.4f * scale),
            IsAntialias = true,
        };
        using var badgeBgPaint = new SKPaint { Color = BoxBadgeBgColor, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var badgeTextPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, Math.Clamp(14f * scale, 10f, 24f));

        var pad = Math.Max(2f, 3f * scale);
        foreach (var region in regions)
        {
            var r = region.Rect.Clamp();
            var px = new SKRect(
                (float)(r.X * w),
                (float)(r.Y * h),
                (float)((r.X + r.Width) * w),
                (float)((r.Y + r.Height) * h));
            canvas.DrawRect(px, fillPaint);
            canvas.DrawRect(px, strokePaint);

            var tw = font.MeasureText(region.Id);
            var metrics = font.Metrics;
            var th = metrics.Descent - metrics.Ascent;
            var bw = tw + pad * 2f;
            var bh = th + pad * 1.4f;
            var bx = Math.Clamp(px.Left, 0f, Math.Max(0f, w - bw));
            var by = px.Top - bh >= 0f ? px.Top - bh : Math.Clamp(px.Top + 1f, 0f, Math.Max(0f, h - bh));
            canvas.DrawRoundRect(new SKRect(bx, by, bx + bw, by + bh), 3f * scale, 3f * scale, badgeBgPaint);
            canvas.DrawText(region.Id, bx + pad, by + pad * 0.7f - metrics.Ascent, font, badgeTextPaint);
        }

        return canvasBmp;
    }

    private static void DrawTickPill(
        SKCanvas canvas, string text, float cx, float cy,
        SKFont font, SKPaint bgPaint, SKPaint textPaint, float pad, int w, int h)
    {
        var tw = font.MeasureText(text);
        var metrics = font.Metrics;
        var th = metrics.Descent - metrics.Ascent;
        var pw = tw + pad * 2f;
        var ph = th + pad;
        var left = Math.Clamp(cx - pw / 2f, 0f, Math.Max(0f, w - pw));
        var top = Math.Clamp(cy - ph / 2f, 0f, Math.Max(0f, h - ph));
        canvas.DrawRect(left, top, pw, ph, bgPaint);
        canvas.DrawText(text, left + pad, top + pad * 0.5f - metrics.Ascent, font, textPaint);
    }

    private static SKBitmap CloneToBgra(SKBitmap source)
    {
        var copy = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(copy);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, 0, 0);
        return copy;
    }
}

/// <summary>AI 自动框选题目区域的提示词与响应解析器（纯函数）。</summary>
public static class GradingRegionDetectionPrompt
{
    public const string System = """
        你是一位极严谨的阅卷版面定位专家，正在帮老师在【作业样例页 / 答题卡样例页】上精准框出每道题的作答区域。
        图片上叠加了蓝青色的 0–1000 辅助坐标网格（左上角 (0,0)，右下角 (1000,1000)，横轴 x 从左到右、纵轴 y 从上到下，四边与 x=500/y=500 中线标有白底数字刻度）。该网格仅是读坐标的尺子，不是卷面内容。

        要求：
        1. 对每道题直接从网格刻度读取矩形四角整数坐标 box = [x1, y1, x2, y2]（即 [左, 上, 右, 下]，均为 0 到 1000 的整数，且 x2 > x1、y2 > y1）：
           - 答题卡模式：精准紧贴印刷边框、填涂大框、填空横线行或主观题矩形边框（留 3~6 单位小边距防切笔迹）。
           - 严禁把卷头标题、条码/二维码、注意事项、缺考标记、学号填涂区或大题标题栏（「一、选择题」「二、填空题」「三、作图题」「四、实验题」「五、计算题」）框进题目！
           - 【选择题整块合框】集中排布在同一印刷框内的选择题涂卡表（如 1–7 题或 1–10 题的 [A][B][C][D] 填涂区），**务必整体合框为 1 个选择题大框**（id 填起始题号如 "1"，label 注明如 "一、选择题（1-7题）"，严禁把选择题切成一堆挤在一起的微小单题框！若答题卡明显分成两块独立涂卡框如单选+多选，才按印刷涂卡块分别框）。
           - 【计算题 / 解答题 / 综合题严禁拆小题】凡是答题卡上给出一整片空白矩形大框、无印刷小题分格线、由学生自由排版写 (1)(2)(3) 的计算题/解答题/证明题/综合能力题，**绝对不能拆成 19.1、19.2 或 22.1–22.4**，必须用 1 个完整大框包住整片空白作答边框，确保学生全部步骤完整可见！
           - 【填空题】按印刷题号逐行框选（如 8–14 每题一行一框），仔细核对行号与总行数，确保「题号 9」精准落在第 9 题横线上，严禁整体上移或下移一行！
           - 若当前图只是双栏答题卡的某一栏（左半栏或右半栏），**只框当前图内真实出现的题**，绝不硬凑另一栏的题。
           - 原卷作答模式：框住每道题的题干及作答留白区域。
        2. id 只能是数字或「大题.小问」格式（如 "1"、"8"、"15"、"15.1"），全局不得重复。务必严格遵守用户消息指定的题块粒度！
        3. 若卷面标有该题满分分值，填进 score（数字，如 3、21）；未标明填 null。
        4. 若提供了题目提示清单，label 优先沿用对应题目的完整题面；否则简要抄录卷面题干或写 "第 X 题作答区"。
        5. answer 若样例页为空白卷/空白答题卡则填 null；若样例页已印有标准答案则照录。
        6. 若该题为语文/英语作文、书面表达、看图写作或短文写作大题，请设 is_essay 为 true，并可附带 essay_subject（"Chinese"|"English"）、essay_genre 与 essay_min_words；普通题设 is_essay 为 false。

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块：
        {"regions": [{"id": "1", "label": "一、选择题（1-7题）", "score": 21, "answer": null, "box": [60, 280, 940, 380], "is_essay": false}]}
        """;

    private static readonly Regex IdPattern = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    public static string BuildUser(
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        GradingRegionGranularity granularity = GradingRegionGranularity.WholeQuestions,
        string? columnHint = null)
    {
        var modeText = workMode switch
        {
            GradingWorkMode.AnswerCard => "答题卡模式（紧贴本图真实出现的印刷大框/填空行/解答框，不含标题/条码/缺考标记/学号区）",
            GradingWorkMode.Dictation => "默写 / 听写（框出各默写空或整块听写区）",
            _ => "原卷作答模式（框出每道题的题面与作答留白区）",
        };
        var normalizedHints = GradingQuestionHintHelper.NormalizeForGranularity(hints, granularity);
        var columnLine = string.IsNullOrWhiteSpace(columnHint) ? string.Empty : $"当前裁剪栏位：{columnHint}\n";
        var granularityRule = BuildGranularityRule(granularity, normalizedHints is { Count: > 0 });
        if (normalizedHints is not { Count: > 0 })
            return $"作业模式：{modeText}\n{columnLine}{granularityRule}\n请借助图中 0–1000 蓝青色坐标网格，精准读取每道题作答区的 box=[x1,y1,x2,y2]（0–1000 整数）及卷面分值，输出 JSON。";

        var listing = string.Join("\n", normalizedHints.Select(h =>
        {
            var scoreText = h.Score is > 0 ? $"（{h.Score.Value:0.##}分）" : string.Empty;
            var shortLabel = h.Label.Length > 60 ? h.Label[..60] + "…" : h.Label;
            return $"- {h.Id}{scoreText}：{shortLabel}";
        }));
        return $"作业模式：{modeText}\n{columnLine}{granularityRule}\n已知原卷题目参考清单（只框当前图内真正出现的题号；若选择题清单仍列出了多道连续小题 1–7，请将其在选择题印刷涂卡大框内合并为一个整块题号 \"1\"，不要切出挤在一起的小格）：\n{listing}\n\n请借助图中 0–1000 网格输出 JSON。";
    }

    public static string BuildVerifyUser(
        IReadOnlyList<DetectedQuestionRegion> initialRegions,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        GradingRegionGranularity granularity = GradingRegionGranularity.WholeQuestions,
        string? columnHint = null)
    {
        var modeText = workMode switch
        {
            GradingWorkMode.AnswerCard => "答题卡模式",
            GradingWorkMode.Dictation => "默写 / 听写模式",
            _ => "原卷作答模式",
        };
        var normalizedHints = GradingQuestionHintHelper.NormalizeForGranularity(hints, granularity);
        var columnLine = string.IsNullOrWhiteSpace(columnHint) ? string.Empty : $"当前裁剪栏位：{columnHint}\n";
        var granularityRule = BuildGranularityRule(granularity, normalizedHints is { Count: > 0 });
        var prevLines = string.Join("\n", initialRegions.Select(r =>
        {
            var x1 = (int)Math.Round(r.Rect.X * 1000d);
            var y1 = (int)Math.Round(r.Rect.Y * 1000d);
            var x2 = (int)Math.Round((r.Rect.X + r.Rect.Width) * 1000d);
            var y2 = (int)Math.Round((r.Rect.Y + r.Rect.Height) * 1000d);
            return $"- {r.Id}: box=[{x1}, {y1}, {x2}, {y2}]";
        }));
        return $"""
            【二次精准核对 · {modeText}】
            {columnLine}图中红框与红底题号是你上一轮给出的初选框。请逐一对照蓝青色 0–1000 网格和卷面真实印刷边框、题号、横线与作答区，严格修正以下错误：
            1. 若有红框偏到了上一行、下一行、空白区、缺考标记、学号区或大题标题（「一、选择题」「二、填空题」等），请精准移回该题号真正对应的印刷框/横线！
            2. 若选择题被切成了多个挤在一起的小框（如 1、2、3…7），请合并为 1 个贴紧选择题印刷外框的大框（id 用起始题号如 "1"）；若空白计算题/解答题/综合题被切成了小问碎片（如 19.1、19.2），请合并为覆盖整片空白方框的整题大框（id 用 "19"）！
            3. 检查是否漏框了本图内出现的题（例如填空题最后一行），漏的请补上；切掉印刷边框或手写字迹的边，请按 0–1000 网格紧贴真实黑框边！
            4. {granularityRule}

            上一轮初选列表：
            {prevLines}

            请输出修正后的完整 JSON（仍使用 "regions" 与 "box": [x1, y1, x2, y2]，不要 Markdown 或解释文字）。
            """;
    }

    private static string BuildGranularityRule(GradingRegionGranularity granularity, bool hasHints) =>
        granularity == GradingRegionGranularity.WholeQuestions
            ? "题块粒度（按大题/整块，全页严格统一）：①集中涂卡的选择题区合并为 1 个整块（题号取首题号如 \"1\"）；②填空题每道编号题一行一框（如 8–14）；③作图题、实验题、计算题、解答题、综合题一律每道大题一个完整大框（如 15、16、17、18、19、20、21、22、23），严禁使用小数点题号，绝不在空白计算框里切小题！"
            : hasHints
                ? "题块粒度（拆小题模式）：优先对齐参考清单，但集中涂卡的选择题仍合并为一个涂卡大框，大片空白无印刷分格线的计算题/解答题/综合题一律保持大题整框（绝不在空白框里盲切小题以免看不全学生过程）；仅对答题卡上有独立印刷分格或清晰独立行位的带编号小问拆分。"
                : "题块粒度（拆小题模式，全页统一）：①集中涂卡的选择题合并为 1 个整块（不切微小选项格）；②大片空白无印刷分格线的计算题/解答题/综合题一律按大题整框（严禁拆成 19.1/19.2）；③仅对答题卡上确有独立印刷分格框或清晰分行编号的小问（如三个独立作图方框 15.1/15.2/15.3）统一拆分，避免有的大题拆了而同类大题没拆。";

    public static IReadOnlyList<DetectedQuestionRegion> ParseRegions(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        if (first < 0 || last <= first) return [];

        try
        {
            using var doc = JsonDocument.Parse(content[first..(last + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];

            JsonElement arr;
            if (!root.TryGetProperty("regions", out arr)
                && !root.TryGetProperty("questions", out arr))
                return [];
            if (arr.ValueKind != JsonValueKind.Array) return [];

            var list = new List<DetectedQuestionRegion>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = (ReadString(item, "id") ?? ReadString(item, "question_id") ?? ReadString(item, "questionId"))?.Trim();
                if (string.IsNullOrEmpty(id) || !IdPattern.IsMatch(id) || !seen.Add(id))
                    continue;

                if (!TryReadRect(item, out var rawRect) || rawRect is null)
                    continue;
                var rect = rawRect.Clamp();
                if (!rect.IsUsable)
                    continue;

                var label = (ReadString(item, "label") ?? ReadString(item, "stem") ?? $"题{id}").Trim();
                if (string.IsNullOrEmpty(label)) label = $"题{id}";

                var score = ReadScore(item);
                var answer = CleanOptional(ReadString(item, "answer") ?? ReadString(item, "standard_answer"));
                var rubric = CleanOptional(ReadString(item, "rubric"));
                var isEssay = ReadBool(item, "is_essay") ?? ReadBool(item, "isEssay") ?? false;
                var essaySubject = ParseEssaySubject(ReadString(item, "essay_subject") ?? ReadString(item, "essaySubject"));
                var essayGenre = CleanOptional(ReadString(item, "essay_genre") ?? ReadString(item, "essayGenre"));
                var essayMinWords = ReadPositiveInt(item, "essay_min_words") ?? ReadPositiveInt(item, "essayMinWords");

                list.Add(new DetectedQuestionRegion(
                    id, label, rect, score, answer, rubric,
                    isEssay, essaySubject, essayGenre, essayMinWords));
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool TryReadRect(JsonElement item, out NormalizedRect? rect)
    {
        rect = null;

        // 优先解析 [x1, y1, x2, y2] 角点格式（box / box_2d / xyxy），0–1000 自动归一化到 0–1。
        if (item.TryGetProperty("box", out var boxEl)
            || item.TryGetProperty("box_2d", out boxEl)
            || item.TryGetProperty("xyxy", out boxEl))
        {
            if (TryReadFourNumbers(boxEl, out var pts))
            {
                var scale = pts.Max() > 1.01d ? 1000d : 1d;
                var x1 = pts[0] / scale;
                var y1 = pts[1] / scale;
                var x2 = pts[2] / scale;
                var y2 = pts[3] / scale;
                if (x2 > x1 && y2 > y1)
                {
                    rect = new NormalizedRect(x1, y1, x2 - x1, y2 - y1);
                    return rect.Width > 0 && rect.Height > 0;
                }
            }
        }

        JsonElement rectEl;
        if (!item.TryGetProperty("rect", out rectEl)
            && !item.TryGetProperty("bbox", out rectEl)
            && !item.TryGetProperty("region", out rectEl))
            return false;

        if (TryReadFourNumbers(rectEl, out var vals))
        {
            var scale = vals.Max() > 1.01d ? 1000d : 1d;
            rect = new NormalizedRect(vals[0] / scale, vals[1] / scale, vals[2] / scale, vals[3] / scale);
            return rect.Width > 0 && rect.Height > 0;
        }

        if (rectEl.ValueKind == JsonValueKind.Object)
        {
            if (TryReadDouble(rectEl, "x", out var x)
                && TryReadDouble(rectEl, "y", out var y)
                && (TryReadDouble(rectEl, "width", out var w) || TryReadDouble(rectEl, "w", out w))
                && (TryReadDouble(rectEl, "height", out var h) || TryReadDouble(rectEl, "h", out h)))
            {
                var scale = Math.Max(Math.Max(x, y), Math.Max(w, h)) > 1.01d ? 1000d : 1d;
                rect = new NormalizedRect(x / scale, y / scale, w / scale, h / scale);
                return rect.Width > 0 && rect.Height > 0;
            }
        }

        return false;
    }

    private static bool TryReadFourNumbers(JsonElement arr, out double[] vals)
    {
        vals = new double[4];
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != 4)
            return false;
        for (var i = 0; i < 4; i++)
        {
            var el = arr[i];
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out vals[i]) || !double.IsFinite(vals[i]))
                return false;
        }
        return true;
    }

    private static bool TryReadDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var el)
               && el.ValueKind == JsonValueKind.Number
               && el.TryGetDouble(out value)
               && double.IsFinite(value);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? CleanOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var t = value.Trim();
        return string.Equals(t, "null", StringComparison.OrdinalIgnoreCase) ? null : t;
    }

    private static bool? ReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el)
            ? el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static EssaySubject? ParseEssaySubject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Contains("eng", StringComparison.OrdinalIgnoreCase) || raw.Contains("英", StringComparison.Ordinal))
            return EssaySubject.English;
        if (raw.Contains("chi", StringComparison.OrdinalIgnoreCase) || raw.Contains("语", StringComparison.Ordinal) || raw.Contains("中", StringComparison.Ordinal))
            return EssaySubject.Chinese;
        return null;
    }

    private static int? ReadPositiveInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) && n >= 1) return n;
        if (el.ValueKind == JsonValueKind.String &&
            int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 1)
            return parsed;
        return null;
    }

    private static double? ReadScore(JsonElement obj)
    {
        if (!obj.TryGetProperty("score", out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n) && n >= 0 && double.IsFinite(n))
            return n;
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0 && double.IsFinite(parsed))
            return parsed;
        return null;
    }
}
