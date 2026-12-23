using Homework.Core.Export;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SkiaSharp;
using TeachCraft.IO;

namespace Homework.Core.Reporting;

/// <summary>
/// 作业 / 批次报告 PDF 导出器：
/// 将 SkiaSharp 200 DPI 印刷位图铺入 A4（纵向或横向），避免内嵌整套中文字体导致体积膨胀；
/// 全程经 <see cref="OutputTransaction"/> 原子落盘并拒绝覆盖任何导入来源。
/// </summary>
public static class HomeworkReportPdfExporter
{
    public static int ExportHandoutPdf(
        HomeworkReportData report,
        HomeworkReportOptions options,
        string targetPath,
        IReadOnlyList<string>? referencePaperPaths = null,
        IEnumerable<string>? protectedSources = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new HomeworkException("报告 PDF 导出路径为空。");

        var kind = options.HandoutKindOverride ?? report.DefaultHandoutKind;
        var bitmaps = kind == HomeworkReportHandoutKind.Essay && report.EssayHandout is not null
            ? EssayHandoutRenderer.RenderPages(report, options)
            : PaperHandoutRenderer.RenderPages(report, options, referencePaperPaths);

        try
        {
            WriteBitmapsToPdf(bitmaps, ReportOrientation.Portrait, targetPath, protectedSources, cancellationToken);
            return bitmaps.Count;
        }
        finally
        {
            foreach (var bmp in bitmaps) bmp.Dispose();
        }
    }

    public static int ExportScoreSheetPdf(
        HomeworkReportData report,
        HomeworkReportOptions options,
        string targetPath,
        IEnumerable<string>? protectedSources = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new HomeworkException("小分表 PDF 导出路径为空。");

        var bitmaps = ScoreSheetRenderer.RenderPages(report.ScoreSheet, options);
        try
        {
            WriteBitmapsToPdf(bitmaps, options.ScoreSheetOrientation, targetPath, protectedSources, cancellationToken);
            return bitmaps.Count;
        }
        finally
        {
            foreach (var bmp in bitmaps) bmp.Dispose();
        }
    }

    /// <summary>供提交导出事务内的暂存路径直接写出讲义 PDF（调用方管理事务与路径守卫）。</summary>
    internal static int WriteHandoutToStagedPath(
        HomeworkReportData report,
        HomeworkReportOptions options,
        string stagedPath,
        IReadOnlyList<string>? referencePaperPaths = null,
        CancellationToken cancellationToken = default)
    {
        var kind = options.HandoutKindOverride ?? report.DefaultHandoutKind;
        var bitmaps = kind == HomeworkReportHandoutKind.Essay && report.EssayHandout is not null
            ? EssayHandoutRenderer.RenderPages(report, options)
            : PaperHandoutRenderer.RenderPages(report, options, referencePaperPaths);
        try
        {
            GeneratePdfFromBitmaps(bitmaps, ReportOrientation.Portrait, stagedPath, cancellationToken);
            return bitmaps.Count;
        }
        finally
        {
            foreach (var bmp in bitmaps) bmp.Dispose();
        }
    }

    /// <summary>供提交导出事务内的暂存路径直接写出小分表 PDF（调用方管理事务与路径守卫）。</summary>
    internal static int WriteScoreSheetToStagedPath(
        HomeworkReportData report,
        HomeworkReportOptions options,
        string stagedPath,
        CancellationToken cancellationToken = default)
    {
        var bitmaps = ScoreSheetRenderer.RenderPages(report.ScoreSheet, options);
        try
        {
            GeneratePdfFromBitmaps(bitmaps, options.ScoreSheetOrientation, stagedPath, cancellationToken);
            return bitmaps.Count;
        }
        finally
        {
            foreach (var bmp in bitmaps) bmp.Dispose();
        }
    }

    private static void WriteBitmapsToPdf(
        IReadOnlyList<SKBitmap> bitmaps,
        ReportOrientation orientation,
        string targetPath,
        IEnumerable<string>? protectedSources,
        CancellationToken cancellationToken)
    {
        var sources = protectedSources?.ToList() ?? [];
        if (HomeworkPathGuard.IsBlockedTarget(targetPath, sources))
            throw new HomeworkException($"目标「{targetPath}」是导入来源，禁止覆盖。");

        var fullPath = OutputPathGuard.Normalize(targetPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        try
        {
            using var tx = OutputTransaction.BeginFile(fullPath, new OutputTransactionOptions
            {
                AllowOverwrite = true,
                ProtectedSources = sources,
                ProtectedSourceDescription = "导入来源",
            });
            GeneratePdfFromBitmaps(bitmaps, orientation, tx.GetStagedPath(Path.GetFileName(fullPath)), cancellationToken);
            tx.Commit(cancellationToken);
        }
        catch (OutputTransactionException ex)
        {
            throw new HomeworkException(ex.Message, ex);
        }
    }

    internal static void GeneratePdfFromBitmaps(
        IReadOnlyList<SKBitmap> bitmaps,
        ReportOrientation orientation,
        string outputPath,
        CancellationToken cancellationToken)
    {
        if (bitmaps.Count == 0)
            throw new HomeworkException("报告页面为空，无法生成 PDF。");

        var pngPages = new List<byte[]>(bitmaps.Count);
        foreach (var bmp in bitmaps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pngPages.Add(HomeworkReportCanvasHelpers.EncodePng(bmp));
        }

        QuestPDF.Settings.License = LicenseType.Community;
        var pageSize = orientation == ReportOrientation.Landscape ? PageSizes.A4.Landscape() : PageSizes.A4;

        cancellationToken.ThrowIfCancellationRequested();
        Document.Create(container =>
        {
            foreach (var png in pngPages)
            {
                container.Page(page =>
                {
                    page.Size(pageSize);
                    page.Margin(0);
                    page.PageColor(Colors.White);
                    page.Content().Image(png).FitArea();
                });
            }
        }).GeneratePdf(outputPath);
    }
}
