using System.Buffers.Binary;
using Homework.Core.Export;
using Homework.Core.Models;
using PdfSharp.Pdf.IO;

namespace Homework.Core.Grading;

/// <summary>读出的试卷/目标纸张物理与像素尺寸。</summary>
public sealed record PaperPhysicalSize(
    double WidthMm,
    double HeightMm,
    int RenderWidthPx,
    int RenderHeightPx,
    string DisplayLabel,
    bool IsLandscape,
    bool FromExactMetadata)
{
    public double AspectRatio => HeightMm > 0d ? WidthMm / HeightMm : 210d / 297d;
}

/// <summary>全班学生原卷页数奇偶性分析结果：用于智能推荐「原卷背面留痕」或「空白纸打印评价」。</summary>
public sealed record BatchEssayParitySummary(
    int EssayStudentCount,
    int OddPageStudentCount,
    int EvenPageStudentCount,
    int TypicalOriginalPageCount,
    EssayPrintMode RecommendedPrintMode,
    string GuidanceText);

/// <summary>
/// 试卷真实物理尺寸读取器与奇偶页分析器（纯本机离线）：
/// 1. PDF 页优先用 PdfSharp 读取精确毫米尺寸；
/// 2. 图片页尝试读取 PNG pHYs / JPEG JFIF DPI 元数据换算物理毫米，缺失时按宽高比就近匹配国内常见试卷规格
///    （A4 / A3 / B4 / B5 / 8K / 16K）并严格锁定原图宽高比，确保评价页与原卷 1:1 贴合、不裁切不漏字。
/// </summary>
public static class HomeworkPaperSizeReader
{
    private const double MinDpi = 72d;
    private const double MaxDpi = 1200d;
    private const double TargetPrintDpi = 250d;
    private const int MinRenderLongEdgePx = 1600;
    private const int MaxRenderLongEdgePx = 2800;

    private static readonly (ScanOrderPaperMode Mode, string ShortName)[] StandardPapers =
    [
        (ScanOrderPaperMode.A4, "A4"),
        (ScanOrderPaperMode.A3, "A3"),
        (ScanOrderPaperMode.B4, "B4"),
        (ScanOrderPaperMode.B5, "B5"),
        (ScanOrderPaperMode.K8, "8K"),
        (ScanOrderPaperMode.K16, "16K"),
        (ScanOrderPaperMode.Letter, "Letter"),
    ];

    /// <summary>读取指定作业页的真实物理尺寸与推荐输出分辨率。</summary>
    public static PaperPhysicalSize ReadFromPage(HomeworkPage? page)
    {
        if (page is null)
            return FromMillimeters(210d, 297d, "A4 竖版", fromExactMetadata: false);

        if (page.Kind == HomeworkPageKind.PdfPage &&
            !string.IsNullOrWhiteSpace(page.SourcePath) &&
            File.Exists(page.SourcePath))
        {
            if (TryReadPdfPageMillimeters(page.SourcePath, page.SourcePageNumber, out var wMm, out var hMm))
            {
                var label = DescribePaperSize(wMm, hMm);
                return FromMillimeters(wMm, hMm, label, fromExactMetadata: true);
            }
        }

        var pxW = page.PixelWidth > 0 ? page.PixelWidth : 2480;
        var pxH = page.PixelHeight > 0 ? page.PixelHeight : 3508;

        if (!string.IsNullOrWhiteSpace(page.SourcePath) && File.Exists(page.SourcePath))
        {
            if (TryReadImageDpi(page.SourcePath, out var dpiX, out var dpiY))
            {
                var wMm = pxW / dpiX * 25.4d;
                var hMm = pxH / dpiY * 25.4d;
                if (wMm is >= 80d and <= 650d && hMm is >= 80d and <= 650d)
                {
                    var label = DescribePaperSize(wMm, hMm);
                    return FromMillimeters(wMm, hMm, label, fromExactMetadata: true);
                }
            }
        }

        // 无精确物理 DPI 时：按像素宽高比就近匹配标准纸张高度基准，同时严格保持原图精确宽高比。
        return InferFromPixelDimensions(pxW, pxH);
    }

    /// <summary>解析「空白纸打印评价」模式下的目标纸张尺寸。</summary>
    public static PaperPhysicalSize ResolveBlankPaperSize(
        EssayBlankPaperSize blankPaperSize,
        PaperPhysicalSize? originalReference = null)
    {
        if (blankPaperSize == EssayBlankPaperSize.MatchOriginal)
            return originalReference ?? FromMillimeters(210d, 297d, "A4 竖版", fromExactMetadata: false);

        var (mode, name, defaultLandscape) = blankPaperSize switch
        {
            EssayBlankPaperSize.A3 => (ScanOrderPaperMode.A3, "A3", true),
            EssayBlankPaperSize.K8 => (ScanOrderPaperMode.K8, "8K", true),
            EssayBlankPaperSize.K16 => (ScanOrderPaperMode.K16, "16K", false),
            _ => (ScanOrderPaperMode.A4, "A4", false),
        };

        var (shortMm, longMm) = ScanOrderPaperCatalog.ResolveDimensionsMm(mode);
        var wMm = defaultLandscape ? longMm : shortMm;
        var hMm = defaultLandscape ? shortMm : longMm;
        var orient = defaultLandscape ? "横版" : "竖版";
        return FromMillimeters(wMm, hMm, $"{name} {orient} ({wMm:0}×{hMm:0} mm)", fromExactMetadata: true);
    }

    /// <summary>根据设置与学生原卷页解析本次渲染最终使用的物理尺寸。</summary>
    public static PaperPhysicalSize ResolveTargetPaper(
        EssayEvaluationTraceSettings settings,
        HomeworkPage? studentLastOriginalPage)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var original = ReadFromPage(studentLastOriginalPage);
        return settings.PrintMode == EssayPrintMode.OriginalPaperBack
            ? original
            : ResolveBlankPaperSize(settings.BlankPaperSize, original);
    }

    /// <summary>分析全班拥有作文评阅结果的学生的原卷页数奇偶性，决定默认推荐「原卷背面」或「空白纸」。</summary>
    public static BatchEssayParitySummary AnalyzeBatchParity(HomeworkBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var studentOriginalCounts = new List<int>();
        var essayStudentIds = batch.Pages
            .Where(p => p.Kind != HomeworkPageKind.EssayEvaluation
                        && p.StudentId.HasValue
                        && p.Grading is { Count: > 0 }
                        && p.Grading.Values.Any(r => r.EssayReport is not null))
            .Select(p => p.StudentId!.Value)
            .Distinct()
            .ToList();

        foreach (var sid in essayStudentIds)
        {
            var count = batch.OriginalPagesOf(sid).Count;
            if (count > 0) studentOriginalCounts.Add(count);
        }

        if (studentOriginalCounts.Count == 0)
        {
            var expectedOdd = batch.ExpectedPagesPerStudent % 2 == 1;
            var rec = expectedOdd ? EssayPrintMode.OriginalPaperBack : EssayPrintMode.BlankPaper;
            var text = expectedOdd
                ? $"当前每人应交 {batch.ExpectedPagesPerStudent} 页（奇数页），末页背面为空白，适合直接印在原卷背面。"
                : $"当前每人应交 {batch.ExpectedPagesPerStudent} 页（偶数页），原卷双面通常已有试题，建议使用「空白纸打印评价」。";
            return new BatchEssayParitySummary(0, 0, 0, batch.ExpectedPagesPerStudent, rec, text);
        }

        var oddCount = studentOriginalCounts.Count(c => c % 2 == 1);
        var evenCount = studentOriginalCounts.Count - oddCount;
        var typical = studentOriginalCounts
            .GroupBy(c => c)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .First().Key;

        var recommended = oddCount >= evenCount
            ? EssayPrintMode.OriginalPaperBack
            : EssayPrintMode.BlankPaper;

        string guidance;
        if (evenCount == 0)
        {
            guidance = $"已检测 {studentOriginalCounts.Count} 位学生原卷均为奇数页（常见 {typical} 页），末页背面为空白，可将作文评价直接双面套打在原卷背面。";
        }
        else if (oddCount == 0)
        {
            guidance = $"已检测 {studentOriginalCounts.Count} 位学生原卷均为偶数页（常见 {typical} 页），背面通常已有作答/试题，推荐切换「空白纸打印评价」。";
        }
        else
        {
            guidance = $"已检测 {studentOriginalCounts.Count} 位学生：奇数页 {oddCount} 人、偶数页 {evenCount} 人；若全班统一套打，请核对偶数页学生背面是否为空白，或改用「空白纸打印评价」。";
        }

        return new BatchEssayParitySummary(
            studentOriginalCounts.Count,
            oddCount,
            evenCount,
            typical,
            recommended,
            guidance);
    }

    internal static PaperPhysicalSize InferFromPixelDimensions(int pxW, int pxH)
    {
        pxW = Math.Max(1, pxW);
        pxH = Math.Max(1, pxH);
        var landscape = pxW > pxH;
        var shortPx = Math.Min(pxW, pxH);
        var longPx = Math.Max(pxW, pxH);
        var ratio = shortPx / (double)longPx;

        // 默认按 250–300 DPI 常见扫描图估算物理大小，再就近贴合国内标准试卷尺寸。
        var bestMode = ScanOrderPaperMode.A4;
        var bestName = "A4";
        var bestDelta = double.MaxValue;
        foreach (var (mode, shortName) in StandardPapers)
        {
            var (sMm, lMm) = ScanOrderPaperCatalog.ResolveDimensionsMm(mode);
            var stdRatio = sMm / lMm;
            var ratioDelta = Math.Abs(ratio - stdRatio);

            // 若像素尺度明显大于 A4 300DPI (> 3700px) 或横版大图，向大开本（A3/8K/B4）轻微倾斜。
            var sizeBias = 0d;
            if (longPx >= 3700 && mode is ScanOrderPaperMode.A3 or ScanOrderPaperMode.K8 or ScanOrderPaperMode.B4)
                sizeBias = -0.015d;
            else if (longPx <= 2600 && mode is ScanOrderPaperMode.A4 or ScanOrderPaperMode.K16 or ScanOrderPaperMode.B5)
                sizeBias = -0.01d;

            var score = ratioDelta + sizeBias;
            if (score < bestDelta)
            {
                bestDelta = score;
                bestMode = mode;
                bestName = shortName;
            }
        }

        var (refShortMm, refLongMm) = ScanOrderPaperCatalog.ResolveDimensionsMm(bestMode);
        // 锁定长边物理基准，按原图精确宽高比计算短边，确保 1:1 比例不失真。
        var inferredLongMm = refLongMm;
        var inferredShortMm = Math.Clamp(inferredLongMm * ratio, 90d, inferredLongMm);
        var wMm = landscape ? inferredLongMm : inferredShortMm;
        var hMm = landscape ? inferredShortMm : inferredLongMm;
        var orient = landscape ? "横版" : "竖版";
        var label = $"约 {bestName} {orient} ({wMm:0}×{hMm:0} mm)";
        return FromMillimeters(wMm, hMm, label, fromExactMetadata: false);
    }

    public static PaperPhysicalSize FromMillimeters(
        double widthMm,
        double heightMm,
        string displayLabel,
        bool fromExactMetadata)
    {
        widthMm = Math.Clamp(widthMm, 80d, 650d);
        heightMm = Math.Clamp(heightMm, 80d, 650d);
        var landscape = widthMm > heightMm;

        var rawW = widthMm / 25.4d * TargetPrintDpi;
        var rawH = heightMm / 25.4d * TargetPrintDpi;
        var longEdge = Math.Max(rawW, rawH);
        var scale = 1d;
        if (longEdge > MaxRenderLongEdgePx) scale = MaxRenderLongEdgePx / longEdge;
        else if (longEdge < MinRenderLongEdgePx) scale = MinRenderLongEdgePx / longEdge;

        var renderW = Math.Max(400, (int)Math.Round(rawW * scale));
        var renderH = Math.Max(400, (int)Math.Round(rawH * scale));
        return new PaperPhysicalSize(widthMm, heightMm, renderW, renderH, displayLabel, landscape, fromExactMetadata);
    }

    internal static string DescribePaperSize(double widthMm, double heightMm)
    {
        var landscape = widthMm > heightMm;
        var sMm = Math.Min(widthMm, heightMm);
        var lMm = Math.Max(widthMm, heightMm);
        var orient = landscape ? "横版" : "竖版";

        string? matched = null;
        var bestDelta = 12d;
        foreach (var (mode, name) in StandardPapers)
        {
            var (stdS, stdL) = ScanOrderPaperCatalog.ResolveDimensionsMm(mode);
            var delta = Math.Abs(sMm - stdS) + Math.Abs(lMm - stdL);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                matched = name;
            }
        }

        return matched is not null
            ? $"{matched} {orient} ({widthMm:0}×{heightMm:0} mm)"
            : $"自定义 {orient} ({widthMm:0}×{heightMm:0} mm)";
    }

    private static bool TryReadPdfPageMillimeters(string pdfPath, int oneBasedPageNumber, out double widthMm, out double heightMm)
    {
        widthMm = 0d;
        heightMm = 0d;
        try
        {
            using var doc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
            var idx = Math.Clamp(oneBasedPageNumber - 1, 0, Math.Max(0, doc.PageCount - 1));
            if (doc.PageCount <= 0) return false;
            var pdfPage = doc.Pages[idx];
            var w = pdfPage.Width.Millimeter;
            var h = pdfPage.Height.Millimeter;
            if (pdfPage.Rotate % 180 != 0)
                (w, h) = (h, w);
            if (w is >= 50d and <= 1000d && h is >= 50d and <= 1000d)
            {
                widthMm = w;
                heightMm = h;
                return true;
            }
        }
        catch
        {
            // PDF 元数据读取失败时回退到像素推断。
        }
        return false;
    }

    private static bool TryReadImageDpi(string imagePath, out double dpiX, out double dpiY)
    {
        dpiX = 0d;
        dpiY = 0d;
        try
        {
            using var fs = File.OpenRead(imagePath);
            Span<byte> header = stackalloc byte[32];
            var read = fs.Read(header);
            if (read < 16) return false;

            // PNG signature: 89 50 4E 47 0D 0A 1A 0A -> scan chunks for pHYs
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
                return TryReadPngPhysDpi(fs, out dpiX, out dpiY);

            // JPEG SOI: FF D8 -> scan APP0 JFIF
            if (header[0] == 0xFF && header[1] == 0xD8)
                return TryReadJpegJfifDpi(fs, out dpiX, out dpiY);
        }
        catch
        {
            // 忽略损坏头，安全回落像素比例推断。
        }
        return false;
    }

    private static bool TryReadPngPhysDpi(FileStream fs, out double dpiX, out double dpiY)
    {
        dpiX = 0d;
        dpiY = 0d;
        fs.Position = 8;
        Span<byte> chunkHead = stackalloc byte[8];
        Span<byte> phys = stackalloc byte[9];
        for (var i = 0; i < 16; i++)
        {
            if (fs.Read(chunkHead) < 8) break;
            var len = BinaryPrimitives.ReadUInt32BigEndian(chunkHead[..4]);
            var isPhys = chunkHead[4] == (byte)'p' && chunkHead[5] == (byte)'H'
                         && chunkHead[6] == (byte)'Y' && chunkHead[7] == (byte)'s';
            var isIdat = chunkHead[4] == (byte)'I' && chunkHead[5] == (byte)'D'
                         && chunkHead[6] == (byte)'A' && chunkHead[7] == (byte)'T';
            if (isPhys && len == 9)
            {
                if (fs.Read(phys) < 9) return false;
                if (phys[8] == 1) // unit == meter
                {
                    var ppmX = BinaryPrimitives.ReadUInt32BigEndian(phys[..4]);
                    var ppmY = BinaryPrimitives.ReadUInt32BigEndian(phys[4..8]);
                    var dx = ppmX * 0.0254d;
                    var dy = ppmY * 0.0254d;
                    if (dx is >= MinDpi and <= MaxDpi && dy is >= MinDpi and <= MaxDpi)
                    {
                        dpiX = dx;
                        dpiY = dy;
                        return true;
                    }
                }
                return false;
            }
            if (isIdat) break;
            var nextPos = fs.Position + len + 4;
            if (nextPos >= fs.Length) break;
            fs.Position = nextPos;
        }
        return false;
    }

    private static bool TryReadJpegJfifDpi(FileStream fs, out double dpiX, out double dpiY)
    {
        dpiX = 0d;
        dpiY = 0d;
        fs.Position = 2;
        Span<byte> marker = stackalloc byte[4];
        Span<byte> app0 = stackalloc byte[14];
        for (var i = 0; i < 12; i++)
        {
            if (fs.Read(marker) < 4) break;
            if (marker[0] != 0xFF) break;
            var code = marker[1];
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(marker[2..4]);
            if (segLen < 2) break;

            if (code == 0xE0 && segLen >= 16) // APP0
            {
                if (fs.Read(app0) < 14) return false;
                if (app0[0] == (byte)'J' && app0[1] == (byte)'F' && app0[2] == (byte)'I'
                    && app0[3] == (byte)'F' && app0[4] == 0)
                {
                    var units = app0[7];
                    var xDen = BinaryPrimitives.ReadUInt16BigEndian(app0[8..10]);
                    var yDen = BinaryPrimitives.ReadUInt16BigEndian(app0[10..12]);
                    if (units == 1 && xDen > 0 && yDen > 0) // pixels per inch
                    {
                        if (xDen is >= (ushort)MinDpi and <= (ushort)MaxDpi &&
                            yDen is >= (ushort)MinDpi and <= (ushort)MaxDpi)
                        {
                            dpiX = xDen;
                            dpiY = yDen;
                            return true;
                        }
                    }
                    else if (units == 2 && xDen > 0 && yDen > 0) // pixels per cm
                    {
                        var dx = xDen * 2.54d;
                        var dy = yDen * 2.54d;
                        if (dx is >= MinDpi and <= MaxDpi && dy is >= MinDpi and <= MaxDpi)
                        {
                            dpiX = dx;
                            dpiY = dy;
                            return true;
                        }
                    }
                }
                return false;
            }
            if (code == 0xDA) break; // SOS
            var nextPos = fs.Position + (segLen - 2);
            if (nextPos >= fs.Length) break;
            fs.Position = nextPos;
        }
        return false;
    }
}
