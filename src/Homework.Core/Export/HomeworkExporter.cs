using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Reporting;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using TeachCraft.IO;

namespace Homework.Core.Export;

/// <summary>一次导出执行的结果。</summary>
/// <param name="FilesWritten">本次真正写出的文件数（含索引工作簿）。</param>
/// <param name="StudentsWritten">涉及的学生数（按 StudentId 去重）。</param>
/// <param name="IndexPath">索引工作簿路径；非索引模式为 null。</param>
/// <param name="Warnings">规划阶段提示 + 执行阶段提示。</param>
public sealed record HomeworkExportResult(
    int FilesWritten,
    int StudentsWritten,
    string? IndexPath,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 导出执行器：把 <see cref="HomeworkExportPlanner"/> 算出的条目真正写到磁盘。
/// 只读导入来源，绝不改动 / 重命名 / 删除任何源文件。
/// <para>
/// 整份归档是一次输出事务：所有条目与索引工作簿都先写进输出文件夹同级的暂存区，
/// 全部成功才一次性发布。中途失败、取消或进程被杀都不会留下「只有部分班级」的目录，
/// 也不会把已有文件换成半截成品——被覆盖的旧文件会按发布日志逆序恢复（审计 P2-3）。
/// </para>
/// </summary>
public static class HomeworkExporter
{
    public static HomeworkExportResult Execute(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteCore(batch, options, plan, writeOverride: null, transactionOptions: null, progress, cancellationToken);

    internal static HomeworkExportResult ExecuteWithOverrideForTest(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        Action<HomeworkExportEntry, string> writeOverride,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteCore(batch, options, plan, writeOverride, transactionOptions: null, progress, cancellationToken);

    /// <summary>
    /// 故障注入用：把事务层的文件系统 / 日志目录换成测试给的实现，其余与 <see cref="Execute"/> 完全一致。
    /// </summary>
    internal static HomeworkExportResult ExecuteForTest(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        Action<HomeworkExportEntry, string>? writeOverride = null,
        OutputTransactionOptions? transactionOptions = null,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteCore(batch, options, plan, writeOverride, transactionOptions, progress, cancellationToken);

    private static HomeworkExportResult ExecuteCore(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        Action<HomeworkExportEntry, string>? writeOverride,
        OutputTransactionOptions? transactionOptions,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(plan);

        // 冲突优先：一条都不写，连输出目录都不创建。
        if (plan.Conflicts.Count > 0)
        {
            var sample = string.Join(Environment.NewLine, plan.Conflicts.Take(3));
            throw new HomeworkException(
                $"{sample}{Environment.NewLine}请先处理冲突后再导出"
                + "（目标文件也可能是更早版本未完成的导出留下的，可以删除后重试）。");
        }

        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
            throw new HomeworkException("还没有选择导出文件夹，无法导出。");

        var warnings = new List<string>(plan.Warnings);
        var sources = batch.Pages.Select(p => p.SourcePath).ToList();
        var hasIndex = options.Mode == HomeworkExportMode.ArchiveWithIndex;
        var hasHandoutReport = !string.IsNullOrWhiteSpace(plan.HandoutPdfPath);
        var hasScoreSheetPdf = !string.IsNullOrWhiteSpace(plan.ScoreSheetPdfPath);
        var hasScoreSheetExcel = !string.IsNullOrWhiteSpace(plan.ScoreSheetExcelPath);
        var total = plan.Entries.Count
                    + (hasIndex ? 1 : 0)
                    + (hasHandoutReport ? 1 : 0)
                    + (hasScoreSheetPdf ? 1 : 0)
                    + (hasScoreSheetExcel ? 1 : 0);
        var completed = 0;
        var written = 0;

        // 没有任何条目（例如全部页都没有批改结果的「批改层」）：不创建空文件夹，直接如实报 0。
        if (total == 0)
        {
            progress?.Report(100);
            return new HomeworkExportResult(0, 0, null, warnings);
        }

        // 先把整份计划过一遍守卫：任何一条不过就一条都不写，连输出文件夹都不创建。
        var outputDirectory = OutputPathGuard.Normalize(options.OutputDirectory);
        var relatives = new List<string>(plan.Entries.Count);
        foreach (var entry in plan.Entries)
            relatives.Add(EnsureWritable(entry.TargetPath, sources, options.OverwriteExisting, outputDirectory, "目标"));

        string? indexRelative = null;
        if (hasIndex)
        {
            if (string.IsNullOrWhiteSpace(plan.IndexPath))
                throw new HomeworkException("索引文件路径为空，无法写出索引工作簿。");

            indexRelative = EnsureWritable(plan.IndexPath!, sources, options.OverwriteExisting, outputDirectory, "索引文件");
        }

        string? handoutRelative = hasHandoutReport
            ? EnsureWritable(plan.HandoutPdfPath!, sources, options.OverwriteExisting, outputDirectory, "讲义报告 PDF")
            : null;
        string? scoreSheetPdfRelative = hasScoreSheetPdf
            ? EnsureWritable(plan.ScoreSheetPdfPath!, sources, options.OverwriteExisting, outputDirectory, "小分表 PDF")
            : null;
        string? scoreSheetExcelRelative = hasScoreSheetExcel
            ? EnsureWritable(plan.ScoreSheetExcelPath!, sources, options.OverwriteExisting, outputDirectory, "小分表 Excel")
            : null;

        OutputTransaction transaction;
        try
        {
            transaction = OutputTransaction.BeginDirectory(options.OutputDirectory, new OutputTransactionOptions
            {
                AllowOverwrite = options.OverwriteExisting,
                // 事务层自己的来源保护：会解析符号链接，比 HomeworkPathGuard 的字符串比对更严；
                // 整体替换时还会拒绝「导入源位于输出文件夹之内」。
                ProtectedSources = sources,
                ProtectedSourceDescription = "导入来源",
                FileSystem = transactionOptions?.FileSystem,
                JournalDirectory = transactionOptions?.JournalDirectory,
                TimeProvider = transactionOptions?.TimeProvider,
            });
        }
        catch (OutputTransactionException ex)
        {
            throw Translate(ex);
        }

        string? indexPath = null;
        using (transaction)
        {
            try
            {
                // 同一份源 PDF 常被连续抽出多页：逐条重新打开会把整份文档解析上百次。
                // 只缓存最近一份，导出是单线程顺序写，单槽就够，也不会长期占用文件句柄。
                using var pdfSources = new PdfSourceCache();
                for (var i = 0; i < plan.Entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = plan.Entries[i];
                    WriteEntry(entry, batch, transaction.GetStagedPath(relatives[i]), writeOverride, pdfSources, options.MarkStyle, options.IncludeMarksInPdf, options.ScanOrderMarksOnly, cancellationToken);
                    written++;
                    completed++;
                    if (total > 0) progress?.Report(completed * 100 / total);
                }

                if (hasIndex)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    HomeworkIndexWorkbook.Write(transaction.GetStagedPath(indexRelative), batch, plan);
                    written++;
                    indexPath = plan.IndexPath;
                    completed++;
                    if (total > 0) progress?.Report(completed * 100 / total);
                }

                if (hasHandoutReport || hasScoreSheetPdf || hasScoreSheetExcel)
                {
                    var reportOptions = HomeworkReportOptions.Default;
                    var reportData = HomeworkReportBuilder.Build(batch, options.ReportTemplate, reportOptions);

                    if (hasHandoutReport)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        HomeworkReportPdfExporter.WriteHandoutToStagedPath(
                            reportData, reportOptions, transaction.GetStagedPath(handoutRelative!),
                            options.ReferencePaperPaths, cancellationToken);
                        written++;
                        completed++;
                        if (total > 0) progress?.Report(completed * 100 / total);
                    }

                    if (hasScoreSheetPdf)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        HomeworkReportPdfExporter.WriteScoreSheetToStagedPath(
                            reportData, reportOptions, transaction.GetStagedPath(scoreSheetPdfRelative!),
                            cancellationToken);
                        written++;
                        completed++;
                        if (total > 0) progress?.Report(completed * 100 / total);
                    }

                    if (hasScoreSheetExcel)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ScoreSheetExcelExporter.WriteToStagedPath(
                            reportData, reportOptions, transaction.GetStagedPath(scoreSheetExcelRelative!),
                            cancellationToken);
                        written++;
                        completed++;
                        if (total > 0) progress?.Report(completed * 100 / total);
                    }
                }

                // 取消与中途失败（磁盘满、某个源 PDF 损坏、权限不足）都在这里整体回滚：
                // 本次新建的文件一个不留，被覆盖的旧文件原样放回去（审计 P2-3）。
                transaction.Commit(cancellationToken);
            }
            catch (OutputTransactionException ex)
            {
                // 发布其实已经完成、只是暂存区没清干净：成品是对的，不能报成导出失败，遗留物交给启动恢复。
                if (transaction.Phase != OutputTransactionPhase.Committed) throw Translate(ex);
            }
        }

        progress?.Report(100);

        var students = plan.Entries
            .Where(e => e.StudentId.HasValue)
            .Select(e => e.StudentId!.Value)
            .Distinct()
            .Count();

        return new HomeworkExportResult(written, students, indexPath, warnings);
    }

    /// <summary>
    /// 单条目标的落盘前守卫：导入来源永远封锁；未开启覆盖时目标已存在就拒绝；
    /// 目标必须位于输出文件夹之内（整份归档是一次文件夹事务，越界的目标无处可放）。
    /// 返回目标相对输出文件夹的路径。
    /// </summary>
    private static string EnsureWritable(
        string target,
        IReadOnlyList<string> sources,
        bool overwriteExisting,
        string outputDirectory,
        string label)
    {
        if (HomeworkPathGuard.IsBlockedTarget(target, sources))
            throw new HomeworkException($"{label}「{target}」是导入来源，禁止覆盖。");

        if (!overwriteExisting && File.Exists(target))
            throw new HomeworkException($"{label}「{target}」已存在，未开启覆盖时不能写出。");

        if (!OutputPathGuard.IsInside(target, outputDirectory))
            throw new HomeworkException(
                $"{label}「{target}」不在导出文件夹「{outputDirectory}」内，无法整体归档。");

        return Path.GetRelativePath(outputDirectory, OutputPathGuard.Normalize(target));
    }

    private static HomeworkException Translate(OutputTransactionException ex) => ex switch
    {
        _ when ex.RollbackErrors.Count > 0 => new HomeworkException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{ex.StagingPath}」后再试。", ex),
        _ => new HomeworkException(ex.Message, ex),
    };

    /// <summary>把一条条目写进暂存区。<paramref name="stagedPath"/> 由事务层给出，写完即由事务层统一发布。</summary>
    private static void WriteEntry(
        HomeworkExportEntry entry,
        HomeworkBatch batch,
        string stagedPath,
        Action<HomeworkExportEntry, string>? writeOverride,
        PdfSourceCache pdfSources,
        GradingMarkStyle? markStyle,
        bool includeMarksInPdf,
        bool scanOrderMarksOnly,
        CancellationToken cancellationToken)
    {
        if (writeOverride is not null)
        {
            writeOverride(entry, stagedPath);
            return;
        }

        switch (entry.Kind)
        {
            case HomeworkExportEntryKind.ImageCopy:
            case HomeworkExportEntryKind.FolderCopy:
                // 图片字节原样复制，绝不重新编码。
                File.Copy(entry.SourcePath, stagedPath, overwrite: true);
                break;

            case HomeworkExportEntryKind.PdfPageExtract:
                ExtractPdfPage(pdfSources, entry.SourcePath, entry.SourcePageNumber, stagedPath);
                break;

            case HomeworkExportEntryKind.MergedPdf:
                WriteMergedPdf(entry, batch, stagedPath, pdfSources, markStyle, includeMarksInPdf);
                break;

            case HomeworkExportEntryKind.GradedPage:
                WriteGradedPage(entry, batch, stagedPath, pdfSources, markStyle);
                break;

            case HomeworkExportEntryKind.MarksOverlay:
                WriteMarksOverlay(entry, batch, stagedPath, markStyle);
                break;

            case HomeworkExportEntryKind.ScanOrderMergedPdf:
                ScanOrderPrintRenderer.WriteScanOrderPdf(
                    batch,
                    stagedPath,
                    markStyle,
                    scanOrderMarksOnly
                        ? ScanOrderContentMode.MarksOnlyOverlay
                        : ScanOrderContentMode.WithOriginalPage,
                    ScanOrderPaperMode.AutoMatchPage,
                    oneBasedPages: null,
                    cancellationToken: cancellationToken);
                break;

            default:
                throw new HomeworkException($"未知的导出类型：{entry.Kind}。");
        }
    }

    /// <summary>
    /// 批改版导出：未批改的页与 RenameArchive 完全一致地原样输出（图片复制 / PDF 抽页），
    /// 已批改的页用与识别相同的解码上限取整页位图，再逐题画标记后编码为 PNG。
    /// </summary>
    private static void WriteGradedPage(
        HomeworkExportEntry entry, HomeworkBatch batch, string target, PdfSourceCache pdfSources,
        GradingMarkStyle? markStyle)
    {
        var page = entry.PageId.HasValue
            ? batch.Pages.FirstOrDefault(p => p.Id == entry.PageId.Value)
            : null;
        if (page is null)
            throw new HomeworkException("批改版导出缺少页信息，无法生成。");

        if (page.Kind == HomeworkPageKind.EssayEvaluation)
        {
            File.Copy(entry.SourcePath, target, overwrite: true);
            return;
        }

        var grading = page.Grading;
        if (grading is null || grading.Count == 0)
        {
            if (page.Kind == HomeworkPageKind.PdfPage)
                ExtractPdfPage(pdfSources, entry.SourcePath, entry.SourcePageNumber, target);
            else
                File.Copy(entry.SourcePath, target, overwrite: true);
            return;
        }

        var showSummaryBadge = !GradingTemplate.IsBackSidePage(batch.Pages, page, batch.ExpectedPagesPerStudent);
        var student = page.StudentId is { } sid ? batch.Students.FirstOrDefault(s => s.Id == sid) : null;
        var studentInfo = student is null ? null : new GradingStudentStampInfo(student.Name, student.Number);
        var summaryResults = GradingTemplate.CollectStudentGradingResults(batch.Pages, page);
        using var decoded = PageImageDecoder.DecodePage(page, 4000, GradingOptions.PdfDpi);
        using (var canvas = new SKCanvas(decoded.Bitmap))
            DrawPageMarks(canvas, grading, decoded.Width, decoded.Height, markStyle, showSummaryBadge, studentInfo, summaryResults);

        using var image = SKImage.FromBitmap(decoded.Bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(target);
        data.SaveTo(stream);
    }

    /// <summary>
    /// 透明批改层：与 <see cref="WriteGradedPage"/> 共用同一次解码调用与同一套落笔坐标，
    /// 但只把标记画到透明底上，绝不画页面、题目或背景。
    /// </summary>
    private static void WriteMarksOverlay(
        HomeworkExportEntry entry, HomeworkBatch batch, string target, GradingMarkStyle? markStyle)
    {
        var page = entry.PageId.HasValue
            ? batch.Pages.FirstOrDefault(p => p.Id == entry.PageId.Value)
            : null;
        if (page is null)
            throw new HomeworkException("批改层导出缺少页信息，无法生成。");

        if (page.Kind == HomeworkPageKind.EssayEvaluation)
        {
            File.Copy(entry.SourcePath, target, overwrite: true);
            return;
        }

        var grading = page.Grading;
        if (grading is null || grading.Count == 0)
            throw new HomeworkException("批改层导出缺少批改结果，无法生成。");

        var showSummaryBadge = !GradingTemplate.IsBackSidePage(batch.Pages, page, batch.ExpectedPagesPerStudent);
        var student = page.StudentId is { } sid ? batch.Students.FirstOrDefault(s => s.Id == sid) : null;
        var studentInfo = student is null ? null : new GradingStudentStampInfo(student.Name, student.Number);
        var summaryResults = GradingTemplate.CollectStudentGradingResults(batch.Pages, page);
        using var decoded = PageImageDecoder.DecodePage(page, 4000, GradingOptions.PdfDpi);
        using var overlay = new SKBitmap(
            new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(overlay))
        {
            canvas.Clear(SKColors.Transparent);
            DrawPageMarks(canvas, grading, decoded.Width, decoded.Height, markStyle, showSummaryBadge, studentInfo, summaryResults);
        }

        using var image = SKImage.FromBitmap(overlay);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(target);
        data.SaveTo(stream);
    }

    private static void DrawPageMarks(
        SKCanvas canvas,
        IReadOnlyDictionary<string, GradingResult> grading,
        int width,
        int height,
        GradingMarkStyle? markStyle,
        bool showSummaryBadge,
        GradingStudentStampInfo? studentInfo,
        IReadOnlyList<GradingResult>? summaryResults = null)
    {
        // 未自定义过留痕样式时也回落到默认样式，确保批改版 / 批改层 / PDF 导出始终能画出统一总分角标与标记。
        var effectiveStyle = markStyle ?? GradingMarkStyle.Default;
        GradingMarkRenderer.DrawPage(
            canvas, grading, width, height, effectiveStyle,
            showSummaryBadge: showSummaryBadge,
            studentInfo: studentInfo,
            summaryResults: summaryResults);
    }

    /// <summary>
    /// 单槽 PDF 源文档缓存：同一份文件连续被抽页 / 合并时只解析一次。
    /// 文档在导出结束或换源时释放，避免把源文件长期锁在打开状态。
    /// </summary>
    private sealed class PdfSourceCache : IDisposable
    {
        private string? _path;
        private PdfDocument? _document;

        public PdfDocument Open(string path)
        {
            if (_document is not null && string.Equals(_path, path, StringComparison.Ordinal))
                return _document;

            DisposeDocument();
            _document = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            _path = path;
            return _document;
        }

        public void Dispose() => DisposeDocument();

        private void DisposeDocument()
        {
            _document?.Dispose();
            _document = null;
            _path = null;
        }
    }

    private static void ExtractPdfPage(
        PdfSourceCache pdfSources, string source, int pageNumber, string target)
    {
        var src = pdfSources.Open(source);
        if (pageNumber < 1 || pageNumber > src.PageCount)
            throw new HomeworkException(
                $"PDF「{Path.GetFileName(source)}」没有第 {pageNumber} 页，无法提取。");

        using var doc = new PdfDocument();
        doc.AddPage(src.Pages[pageNumber - 1]);
        doc.Save(target);
    }

    private static void WriteMergedPdf(
        HomeworkExportEntry entry,
        HomeworkBatch batch,
        string target,
        PdfSourceCache pdfSources,
        GradingMarkStyle? markStyle,
        bool includeMarksInPdf)
    {
        if (!entry.StudentId.HasValue)
            throw new HomeworkException("合并条目缺少学生信息，无法导出。");

        var pages = batch.PagesOf(entry.StudentId.Value)
            .Where(p => !(p.Kind == HomeworkPageKind.EssayEvaluation && p.EssayEvaluationMeta?.IsBlankPlaceholder == true))
            .OrderBy(p => p.Index)
            .ToList();
        var student = batch.Students.FirstOrDefault(s => s.Id == entry.StudentId.Value);
        var studentInfo = student is null ? null : new GradingStudentStampInfo(student.Name, student.Number);
        using var doc = new PdfDocument();
        // PdfSharp 可能把图片数据的读取推迟到 Save；图片流必须活到保存结束，提前 Dispose 会抛 ObjectDisposedException。
        var keepAlive = new List<IDisposable>();

        try
        {
            foreach (var page in pages)
            {
                var hasMarks = includeMarksInPdf && page.Grading is { Count: > 0 };
                if (hasMarks)
                {
                    using var decoded = PageImageDecoder.DecodePage(page, 4000, GradingOptions.PdfDpi);
                    var showSummaryBadge = !GradingTemplate.IsBackSidePage(batch.Pages, page, batch.ExpectedPagesPerStudent);
                    var summaryResults = GradingTemplate.CollectStudentGradingResults(batch.Pages, page);
                    using (var canvas = new SKCanvas(decoded.Bitmap))
                    {
                        DrawPageMarks(canvas, page.Grading!, decoded.Width, decoded.Height,
                            markStyle, showSummaryBadge, studentInfo, summaryResults);
                    }

                    var w = Math.Max(1, decoded.Width);
                    var h = Math.Max(1, decoded.Height);
                    var pdfPage = doc.AddPage();
                    pdfPage.Orientation = w > h ? PageOrientation.Landscape : PageOrientation.Portrait;
                    pdfPage.Width = XUnit.FromPoint(w);
                    pdfPage.Height = XUnit.FromPoint(h);

                    var png = new MemoryStream();
                    decoded.Bitmap.Encode(png, SKEncodedImageFormat.Png, 100);
                    png.Position = 0;
                    keepAlive.Add(png);
                    var image = XImage.FromStream(png);
                    keepAlive.Add(image);
                    using var gfx = XGraphics.FromPdfPage(pdfPage);
                    gfx.DrawImage(image, 0, 0, pdfPage.Width.Point, pdfPage.Height.Point);
                }
                else if (page.Kind is HomeworkPageKind.Image or HomeworkPageKind.EssayEvaluation)
                {
                    // 走与预览相同的 EXIF 摆正解码：XImage.FromFile 不认 EXIF，手机竖拍会横着进 PDF。
                    using var decoded = PageImageDecoder.DecodePreview(page.SourcePath, 4000);
                    var w = Math.Max(1, decoded.Width);
                    var h = Math.Max(1, decoded.Height);
                    var pdfPage = doc.AddPage();
                    // 先定方向再定尺寸：无论 Orientation 的 setter 是否交换宽高，最终尺寸都精确等于像素点数。
                    pdfPage.Orientation = w > h ? PageOrientation.Landscape : PageOrientation.Portrait;
                    pdfPage.Width = XUnit.FromPoint(w);
                    pdfPage.Height = XUnit.FromPoint(h);

                    var png = new MemoryStream();
                    decoded.Bitmap.Encode(png, SkiaSharp.SKEncodedImageFormat.Png, 100);
                    png.Position = 0;
                    keepAlive.Add(png);
                    var image = XImage.FromStream(png);
                    keepAlive.Add(image);
                    using var gfx = XGraphics.FromPdfPage(pdfPage);
                    gfx.DrawImage(image, 0, 0, pdfPage.Width.Point, pdfPage.Height.Point);
                }
                else
                {
                    var src = pdfSources.Open(page.SourcePath);
                    if (page.SourcePageNumber < 1 || page.SourcePageNumber > src.PageCount)
                        throw new HomeworkException(
                            $"PDF「{Path.GetFileName(page.SourcePath)}」没有第 {page.SourcePageNumber} 页，无法合并。");
                    doc.AddPage(src.Pages[page.SourcePageNumber - 1]);
                }
            }

            doc.Save(target);
        }
        finally
        {
            foreach (var item in keepAlive) item.Dispose();
        }
    }
}
