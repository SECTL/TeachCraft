using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;

namespace Homework.Core.Export;

/// <summary>
/// 按原始扫描顺序（<see cref="HomeworkPage.Index"/> 升序）渲染与导出留痕页。
/// 与按学生归档不同，此处绝不按名单重排、绝不跳过未匹配页或未批改页：
/// 套打模式下未批改页保留同宽高比空白页占位，确保放回原叠纸质答卷时永不错位。
/// </summary>
public static class ScanOrderPrintRenderer
{
    public const int DefaultPdfMaxEdge = 3200;
    public const int DefaultPrintMaxEdge = 3600;
    public const int DefaultPreviewMaxEdge = 1600;

    /// <summary>严格按原始扫描顺序返回批次页面（支持筛选全部 / 仅原卷 / 仅作文评价页）。</summary>
    public static IReadOnlyList<HomeworkPage> GetOrderedPages(
        HomeworkBatch batch,
        ScanOrderPageFilter pageFilter = ScanOrderPageFilter.AllPages)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var query = batch.Pages.OrderBy(p => p.Index).AsEnumerable();
        query = pageFilter switch
        {
            ScanOrderPageFilter.OriginalPagesOnly => query.Where(p => p.Kind != HomeworkPageKind.EssayEvaluation),
            ScanOrderPageFilter.EssayEvaluationOnly => query.Where(p => p.Kind == HomeworkPageKind.EssayEvaluation),
            _ => query,
        };
        return query.ToList();
    }

    public static ScanOrderJobSummary Summarize(
        HomeworkBatch batch,
        IReadOnlyList<int>? oneBasedPages = null,
        ScanOrderPageFilter pageFilter = ScanOrderPageFilter.AllPages)
    {
        var ordered = GetOrderedPages(batch, pageFilter);
        var selected = SelectPages(ordered, oneBasedPages);
        var essayPages = selected.Count(p => p.Kind == HomeworkPageKind.EssayEvaluation);
        return new ScanOrderJobSummary(
            TotalPages: ordered.Count,
            SelectedPages: selected.Count,
            MatchedPages: selected.Count(p => p.StudentId.HasValue),
            UnmatchedPages: selected.Count(p => !p.StudentId.HasValue),
            GradedPages: selected.Count(p => p.Kind != HomeworkPageKind.EssayEvaluation && p.Grading is { Count: > 0 }),
            UngradedPages: selected.Count(p => p.Kind != HomeworkPageKind.EssayEvaluation && p.Grading is not { Count: > 0 }),
            EssayEvaluationPages: essayPages);
    }

    /// <summary>
    /// 渲染单页为不透明白底 BGRA 位图（供打印机 GDI 输出、整份 PDF 导出与预览弹窗共用）。
    /// </summary>
    public static SKBitmap RenderPageToOpaqueBitmap(
        HomeworkBatch batch,
        HomeworkPage page,
        GradingMarkStyle? markStyle,
        ScanOrderContentMode contentMode,
        int maxEdge = DefaultPrintMaxEdge,
        int pdfDpi = GradingOptions.PdfDpi)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(page);
        maxEdge = Math.Max(64, maxEdge);

        var effectiveStyle = markStyle ?? GradingMarkStyle.Default;
        var isEssayEvaluationPage = page.Kind == HomeworkPageKind.EssayEvaluation;
        if (isEssayEvaluationPage)
        {
            // 生成的作文评价页本身就是白底印刷页：无论是含原卷还是仅留痕套打，均完整渲染且不叠加试卷总分角标。
            using var evalDecoded = PageImageDecoder.DecodePage(page, maxEdge, pdfDpi);
            var evalResult = new SKBitmap(new SKImageInfo(
                Math.Max(1, evalDecoded.Width),
                Math.Max(1, evalDecoded.Height),
                SKColorType.Bgra8888,
                SKAlphaType.Premul));
            using (var canvas = new SKCanvas(evalResult))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(evalDecoded.Bitmap, 0f, 0f);
            }
            return evalResult;
        }

        var hasMarks = page.Grading is { Count: > 0 };
        var showSummaryBadge = !GradingTemplate.IsBackSidePage(batch.Pages, page, batch.ExpectedPagesPerStudent);
        var student = page.StudentId is { } sid ? batch.Students.FirstOrDefault(s => s.Id == sid) : null;
        var studentInfo = student is null ? null : new GradingStudentStampInfo(student.Name, student.Number);
        var summaryResults = GradingTemplate.CollectStudentGradingResults(batch.Pages, page);

        if (contentMode == ScanOrderContentMode.MarksOnlyOverlay)
        {
            var (w, h) = ResolveOverlayPixelSize(page, maxEdge);
            var canvasBitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(canvasBitmap);
            canvas.Clear(SKColors.White);
            if (hasMarks)
            {
                GradingMarkRenderer.DrawPage(
                    canvas, page.Grading!, w, h, effectiveStyle,
                    showSummaryBadge: showSummaryBadge,
                    studentInfo: studentInfo,
                    summaryResults: summaryResults);
            }
            return canvasBitmap;
        }

        using var decoded = PageImageDecoder.DecodePage(page, maxEdge, pdfDpi);
        var result = new SKBitmap(new SKImageInfo(
            Math.Max(1, decoded.Width),
            Math.Max(1, decoded.Height),
            SKColorType.Bgra8888,
            SKAlphaType.Premul));
        using (var canvas = new SKCanvas(result))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(decoded.Bitmap, 0f, 0f);
            if (hasMarks)
            {
                GradingMarkRenderer.DrawPage(
                    canvas, page.Grading!, result.Width, result.Height, effectiveStyle,
                    showSummaryBadge: showSummaryBadge,
                    studentInfo: studentInfo,
                    summaryResults: summaryResults);
            }
        }
        return result;
    }

    /// <summary>
    /// 按原始扫描顺序生成整份留痕 PDF（未匹配与未批改页均保留页位占位）。
    /// 先写同目录临时文件，全部页完成后再原子替换目标文件。
    /// </summary>
    public static void WriteScanOrderPdf(
        HomeworkBatch batch,
        string targetPath,
        GradingMarkStyle? markStyle,
        ScanOrderContentMode contentMode,
        ScanOrderPaperMode paperMode = ScanOrderPaperMode.AutoMatchPage,
        IReadOnlyList<int>? oneBasedPages = null,
        double offsetXMm = 0d,
        double offsetYMm = 0d,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default,
        ScanOrderPageFilter pageFilter = ScanOrderPageFilter.AllPages)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new HomeworkException("PDF 输出路径不能为空。");

        var ordered = GetOrderedPages(batch, pageFilter);
        if (ordered.Count == 0)
            throw new HomeworkException("当前筛选范围内没有任何页面，无法导出扫描顺序 PDF。");

        var selected = SelectPages(ordered, oneBasedPages);
        if (selected.Count == 0)
            throw new HomeworkException("所选页码范围内没有任何页面。");

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(targetDir))
            Directory.CreateDirectory(targetDir);

        var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        var keepAlive = new List<IDisposable>();
        try
        {
            using (var doc = new PdfDocument())
            {
                doc.Info.Title = $"{batch.Name}（按扫描顺序）";
                var mmToPt = 72d / 25.4d;
                var offXPt = Math.Clamp(offsetXMm, -30d, 30d) * mmToPt;
                var offYPt = Math.Clamp(offsetYMm, -30d, 30d) * mmToPt;

                for (var i = 0; i < selected.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = selected[i];
                    var hasMarks = page.Grading is { Count: > 0 };
                    var isBlankOverlay = contentMode == ScanOrderContentMode.MarksOnlyOverlay
                                         && !hasMarks
                                         && page.Kind != HomeworkPageKind.EssayEvaluation;

                    if (isBlankOverlay)
                    {
                        var (ow, oh) = ResolveOverlayPixelSize(page, DefaultPdfMaxEdge);
                        var (ptW, ptH) = ResolvePdfPageSizePoints(ow, oh, paperMode);
                        var pdfPage = doc.AddPage();
                        pdfPage.Orientation = ptW > ptH ? PageOrientation.Landscape : PageOrientation.Portrait;
                        pdfPage.Width = XUnit.FromPoint(ptW);
                        pdfPage.Height = XUnit.FromPoint(ptH);
                    }
                    else
                    {
                        using var bmp = RenderPageToOpaqueBitmap(
                            batch, page, markStyle, contentMode, DefaultPdfMaxEdge, GradingOptions.PdfDpi);
                        var (ptW, ptH) = ResolvePdfPageSizePoints(bmp.Width, bmp.Height, paperMode);
                        var pdfPage = doc.AddPage();
                        pdfPage.Orientation = ptW > ptH ? PageOrientation.Landscape : PageOrientation.Portrait;
                        pdfPage.Width = XUnit.FromPoint(ptW);
                        pdfPage.Height = XUnit.FromPoint(ptH);

                        var png = new MemoryStream();
                        bmp.Encode(png, SKEncodedImageFormat.Png, 100);
                        png.Position = 0;
                        keepAlive.Add(png);
                        var image = XImage.FromStream(png);
                        keepAlive.Add(image);

                        var (drawX, drawY, drawW, drawH) = ComputeFitRect(bmp.Width, bmp.Height, ptW, ptH);
                        using var gfx = XGraphics.FromPdfPage(pdfPage);
                        gfx.DrawImage(image, drawX + offXPt, drawY + offYPt, drawW, drawH);
                    }

                    progress?.Report((i + 1) * 100 / selected.Count);
                }

                cancellationToken.ThrowIfCancellationRequested();
                doc.Save(tempPath);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemp(tempPath);
            throw;
        }
        finally
        {
            foreach (var d in keepAlive)
                d.Dispose();
        }
    }

    public static (double WidthPt, double HeightPt) ResolvePdfPageSizePoints(
        int pixelWidth, int pixelHeight, ScanOrderPaperMode paperMode)
    {
        var landscape = pixelWidth > pixelHeight;
        var (shortMm, longMm) = ScanOrderPaperCatalog.ResolveDimensionsMm(paperMode);

        var mmToPt = 72d / 25.4d;
        if (paperMode == ScanOrderPaperMode.AutoMatchPage && pixelWidth > 0 && pixelHeight > 0)
        {
            var longPt = longMm * mmToPt;
            var ratio = (double)Math.Min(pixelWidth, pixelHeight) / Math.Max(pixelWidth, pixelHeight);
            var matchedShortPt = Math.Max(72d, longPt * ratio);
            return landscape ? (longPt, matchedShortPt) : (matchedShortPt, longPt);
        }

        var wPt = (landscape ? longMm : shortMm) * mmToPt;
        var hPt = (landscape ? shortMm : longMm) * mmToPt;
        return (wPt, hPt);
    }

    public static (double X, double Y, double Width, double Height) ComputeFitRect(
        double srcWidth, double srcHeight, double destWidth, double destHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || destWidth <= 0 || destHeight <= 0)
            return (0, 0, Math.Max(0, destWidth), Math.Max(0, destHeight));
        var scale = Math.Min(destWidth / srcWidth, destHeight / srcHeight);
        var w = srcWidth * scale;
        var h = srcHeight * scale;
        return ((destWidth - w) / 2d, (destHeight - h) / 2d, w, h);
    }

    private static IReadOnlyList<HomeworkPage> SelectPages(
        IReadOnlyList<HomeworkPage> ordered, IReadOnlyList<int>? oneBasedPages)
    {
        if (oneBasedPages is null) return ordered;
        var list = new List<HomeworkPage>(oneBasedPages.Count);
        foreach (var pageNo in oneBasedPages)
        {
            if (pageNo >= 1 && pageNo <= ordered.Count)
                list.Add(ordered[pageNo - 1]);
        }
        return list;
    }

    private static (int Width, int Height) ResolveOverlayPixelSize(HomeworkPage page, int maxEdge)
    {
        var rawW = page.PixelWidth > 0 ? page.PixelWidth : 2480;
        var rawH = page.PixelHeight > 0 ? page.PixelHeight : 3508;
        var scale = Math.Min(1d, maxEdge / (double)Math.Max(rawW, rawH));
        return (Math.Max(1, (int)Math.Round(rawW * scale)), Math.Max(1, (int)Math.Round(rawH * scale)));
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理临时文件失败不掩盖原始异常。
        }
    }
}
