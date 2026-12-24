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
            ScanOrderPageFilter.EssayEvaluationOnly => query.Where(p =>
                p.Kind == HomeworkPageKind.EssayEvaluation
                && p.EssayEvaluationMeta?.IsBlankPlaceholder != true),
            _ => query,
        };
        return query.ToList();
    }

    /// <summary>
    /// 按原始扫描顺序构造严格对齐的输出页位序列：
    /// 当批次包含作文评价页且筛选为 <see cref="ScanOrderPageFilter.AllPages"/> 时，
    /// 对缺少评价页的奇数页原卷（空白作文 / 批改失败 / 未批改 / 未匹配）自动补齐纯白背面占位页，
    /// 并对「原卷+评价」总数为奇数的溢出学生补齐翻页留白，确保双面打印/套打逐份严丝合缝不错位。
    /// </summary>
    public static ScanOrderAlignmentPlan BuildAlignedPlan(
        HomeworkBatch batch,
        ScanOrderPageFilter pageFilter = ScanOrderPageFilter.AllPages,
        bool padMissingEssayBacks = true)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var ordered = batch.Pages.OrderBy(p => p.Index).ToList();

        if (pageFilter == ScanOrderPageFilter.OriginalPagesOnly)
        {
            var slots = ordered
                .Where(p => p.Kind != HomeworkPageKind.EssayEvaluation)
                .Select(ToRealSlot)
                .ToList();
            return new ScanOrderAlignmentPlan(slots, slots.Count, 0, 0, 0, 0, 0, 0, 0, false, 0);
        }

        if (pageFilter == ScanOrderPageFilter.EssayEvaluationOnly)
        {
            var skipped = 0;
            var slots = new List<ScanOrderPrintSlot>();
            foreach (var p in ordered)
            {
                if (p.Kind != HomeworkPageKind.EssayEvaluation) continue;
                if (p.EssayEvaluationMeta?.IsBlankPlaceholder == true)
                {
                    skipped++;
                    continue;
                }
                slots.Add(ToRealSlot(p));
            }
            return new ScanOrderAlignmentPlan(slots, slots.Count, slots.Count, 0, 0, 0, skipped, 0, 0, false, 0);
        }

        var hasAnyEval = ordered.Any(p => p.Kind == HomeworkPageKind.EssayEvaluation);
        if (!hasAnyEval)
        {
            var rawSlots = ordered.Select(ToRealSlot).ToList();
            return new ScanOrderAlignmentPlan(rawSlots, rawSlots.Count, 0, 0, 0, 0, 0, 0, 0, false, 0);
        }

        var alignedSlots = new List<ScanOrderPrintSlot>(ordered.Count + 16);
        var totalPackets = 0;
        var packetsWithEval = 0;
        var missingEvalPackets = 0;
        var autoPadded = 0;
        var explicitPlaceholders = 0;
        var overflowPackets = 0;
        var evenOriginalPackets = 0;
        var hasStrayEval = false;
        var unmatchedInMultiPage = 0;

        var idx = 0;
        while (idx < ordered.Count)
        {
            var current = ordered[idx];
            if (current.Kind == HomeworkPageKind.EssayEvaluation)
            {
                hasStrayEval = true;
                if (current.EssayEvaluationMeta?.IsBlankPlaceholder == true)
                    explicitPlaceholders++;
                alignedSlots.Add(ToRealSlot(current));
                idx++;
                continue;
            }

            var origPages = new List<HomeworkPage> { current };
            var evalPages = new List<HomeworkPage>();
            idx++;

            if (current.StudentId is { } sid)
            {
                while (idx < ordered.Count &&
                       ordered[idx].Kind != HomeworkPageKind.EssayEvaluation &&
                       ordered[idx].StudentId == sid)
                {
                    origPages.Add(ordered[idx]);
                    idx++;
                }

                while (idx < ordered.Count &&
                       ordered[idx].Kind == HomeworkPageKind.EssayEvaluation &&
                       ordered[idx].StudentId == sid)
                {
                    evalPages.Add(ordered[idx]);
                    idx++;
                }
            }

            totalPackets++;
            foreach (var orig in origPages)
                alignedSlots.Add(ToRealSlot(orig));

            var refPage = origPages[^1];
            var refW = refPage.PixelWidth > 0 ? refPage.PixelWidth : 2480;
            var refH = refPage.PixelHeight > 0 ? refPage.PixelHeight : 3508;
            var isOddOriginal = origPages.Count % 2 == 1;

            if (evalPages.Count > 0)
            {
                packetsWithEval++;
                var hasPlaceholderOnly = evalPages.All(e => e.EssayEvaluationMeta?.IsBlankPlaceholder == true);
                if (hasPlaceholderOnly) explicitPlaceholders += evalPages.Count;
                else explicitPlaceholders += evalPages.Count(e => e.EssayEvaluationMeta?.IsBlankPlaceholder == true);

                foreach (var ev in evalPages)
                    alignedSlots.Add(ToRealSlot(ev));

                if (isOddOriginal && evalPages.Count > 1)
                    overflowPackets++;
                if (!isOddOriginal)
                    evenOriginalPackets++;

                if (padMissingEssayBacks && (origPages.Count + evalPages.Count) % 2 == 1)
                {
                    alignedSlots.Add(new ScanOrderPrintSlot(
                        Page: null,
                        ReferenceWidthPx: refW,
                        ReferenceHeightPx: refH,
                        StudentId: current.StudentId,
                        IsAutoBlankBackPlaceholder: true,
                        PlaceholderReason: "双面翻页对齐留白（防止下一位学生错印到背面）"));
                    autoPadded++;
                }
            }
            else if (isOddOriginal)
            {
                missingEvalPackets++;
                var canSafelyPad = current.StudentId.HasValue || batch.ExpectedPagesPerStudent <= 1;
                if (!canSafelyPad)
                {
                    unmatchedInMultiPage++;
                }
                else if (padMissingEssayBacks)
                {
                    alignedSlots.Add(new ScanOrderPrintSlot(
                        Page: null,
                        ReferenceWidthPx: refW,
                        ReferenceHeightPx: refH,
                        StudentId: current.StudentId,
                        IsAutoBlankBackPlaceholder: true,
                        PlaceholderReason: current.StudentId.HasValue
                            ? "该生暂无作文评价（空白/未批改/失败），已自动补空白背面占位对齐双面打印"
                            : "未匹配页暂无作文评价，已自动补空白背面占位对齐双面打印"));
                    autoPadded++;
                }
            }
            else
            {
                evenOriginalPackets++;
            }
        }

        return new ScanOrderAlignmentPlan(
            alignedSlots,
            totalPackets,
            packetsWithEval,
            missingEvalPackets,
            autoPadded,
            explicitPlaceholders,
            0,
            overflowPackets,
            evenOriginalPackets,
            hasStrayEval,
            unmatchedInMultiPage);
    }

    private static ScanOrderPrintSlot ToRealSlot(HomeworkPage page) => new(
        Page: page,
        ReferenceWidthPx: page.PixelWidth > 0 ? page.PixelWidth : 2480,
        ReferenceHeightPx: page.PixelHeight > 0 ? page.PixelHeight : 3508,
        StudentId: page.StudentId,
        IsAutoBlankBackPlaceholder: false,
        PlaceholderReason: null);

    public static ScanOrderJobSummary Summarize(
        HomeworkBatch batch,
        IReadOnlyList<int>? oneBasedPages = null,
        ScanOrderPageFilter pageFilter = ScanOrderPageFilter.AllPages,
        bool padMissingEssayBacks = true)
    {
        var plan = BuildAlignedPlan(batch, pageFilter, padMissingEssayBacks);
        return SummarizePlan(plan, oneBasedPages);
    }

    public static ScanOrderJobSummary SummarizePlan(
        ScanOrderAlignmentPlan plan,
        IReadOnlyList<int>? oneBasedPages = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var selected = SelectSlots(plan.Slots, oneBasedPages);
        var essayPages = selected.Count(s => s.Page?.Kind == HomeworkPageKind.EssayEvaluation);
        var autoBlanks = selected.Count(s => s.IsAutoBlankBackPlaceholder);
        return new ScanOrderJobSummary(
            TotalPages: plan.Slots.Count,
            SelectedPages: selected.Count,
            MatchedPages: selected.Count(s => s.StudentId.HasValue),
            UnmatchedPages: selected.Count(s => !s.StudentId.HasValue),
            GradedPages: selected.Count(s => s.Page is { Kind: not HomeworkPageKind.EssayEvaluation, Grading.Count: > 0 }),
            UngradedPages: selected.Count(s => s.Page is { Kind: not HomeworkPageKind.EssayEvaluation } p && p.Grading is not { Count: > 0 }),
            EssayEvaluationPages: essayPages,
            AutoBlankBackPages: autoBlanks,
            SkippedPlaceholderPages: plan.SkippedPlaceholderCount);
    }

    /// <summary>渲染单个输出页位（含自动补齐的空白背面占位页）为不透明白底 BGRA 位图。</summary>
    public static SKBitmap RenderSlotToOpaqueBitmap(
        HomeworkBatch batch,
        ScanOrderPrintSlot slot,
        GradingMarkStyle? markStyle,
        ScanOrderContentMode contentMode,
        int maxEdge = DefaultPrintMaxEdge,
        int pdfDpi = GradingOptions.PdfDpi)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (slot.IsAutoBlankBackPlaceholder || slot.Page is null)
        {
            var (bw, bh) = ResolveOverlayPixelSize(slot.ReferenceWidthPx, slot.ReferenceHeightPx, Math.Max(64, maxEdge));
            var blank = new SKBitmap(new SKImageInfo(bw, bh, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(blank);
            canvas.Clear(SKColors.White);
            return blank;
        }

        return RenderPageToOpaqueBitmap(batch, slot.Page, markStyle, contentMode, maxEdge, pdfDpi);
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
        ScanOrderPageFilter pageFilter = ScanOrderPageFilter.AllPages,
        bool padMissingEssayBacks = true)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new HomeworkException("PDF 输出路径不能为空。");

        var plan = BuildAlignedPlan(batch, pageFilter, padMissingEssayBacks);
        if (plan.Slots.Count == 0)
            throw new HomeworkException("当前筛选范围内没有任何页面，无法导出扫描顺序 PDF。");

        var selected = SelectSlots(plan.Slots, oneBasedPages);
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
                    var slot = selected[i];
                    var page = slot.Page;
                    var hasMarks = page?.Grading is { Count: > 0 };
                    var isBlankSlot = slot.IsAutoBlankBackPlaceholder
                                      || page is null
                                      || (contentMode == ScanOrderContentMode.MarksOnlyOverlay
                                          && !hasMarks
                                          && page.Kind != HomeworkPageKind.EssayEvaluation);

                    if (isBlankSlot)
                    {
                        var (ow, oh) = ResolveOverlayPixelSize(slot.ReferenceWidthPx, slot.ReferenceHeightPx, DefaultPdfMaxEdge);
                        var (ptW, ptH) = ResolvePdfPageSizePoints(ow, oh, paperMode);
                        var pdfPage = doc.AddPage();
                        pdfPage.Orientation = ptW > ptH ? PageOrientation.Landscape : PageOrientation.Portrait;
                        pdfPage.Width = XUnit.FromPoint(ptW);
                        pdfPage.Height = XUnit.FromPoint(ptH);
                    }
                    else
                    {
                        using var bmp = RenderPageToOpaqueBitmap(
                            batch, page!, markStyle, contentMode, DefaultPdfMaxEdge, GradingOptions.PdfDpi);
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

    private static IReadOnlyList<ScanOrderPrintSlot> SelectSlots(
        IReadOnlyList<ScanOrderPrintSlot> ordered, IReadOnlyList<int>? oneBasedPages)
    {
        if (oneBasedPages is null) return ordered;
        var list = new List<ScanOrderPrintSlot>(oneBasedPages.Count);
        foreach (var pageNo in oneBasedPages)
        {
            if (pageNo >= 1 && pageNo <= ordered.Count)
                list.Add(ordered[pageNo - 1]);
        }
        return list;
    }

    private static (int Width, int Height) ResolveOverlayPixelSize(HomeworkPage page, int maxEdge) =>
        ResolveOverlayPixelSize(page.PixelWidth, page.PixelHeight, maxEdge);

    private static (int Width, int Height) ResolveOverlayPixelSize(int pixelWidth, int pixelHeight, int maxEdge)
    {
        var rawW = pixelWidth > 0 ? pixelWidth : 2480;
        var rawH = pixelHeight > 0 ? pixelHeight : 3508;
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
