using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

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
/// 只读导入来源，绝不改动 / 重命名 / 删除任何源文件；取消时只回收本次新建的文件。
/// </summary>
public static class HomeworkExporter
{
    public static HomeworkExportResult Execute(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteCore(batch, options, plan, writeOverride: null, progress, cancellationToken);

    internal static HomeworkExportResult ExecuteWithOverrideForTest(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        Action<HomeworkExportEntry, string> writeOverride,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteCore(batch, options, plan, writeOverride, progress, cancellationToken);

    private static HomeworkExportResult ExecuteCore(
        HomeworkBatch batch,
        HomeworkExportOptions options,
        HomeworkExportPlan plan,
        Action<HomeworkExportEntry, string>? writeOverride,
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
            throw new HomeworkException($"{sample}{Environment.NewLine}请先处理冲突后再导出。");
        }

        var warnings = new List<string>(plan.Warnings);
        var created = new List<string>();
        var sources = batch.Pages.Select(p => p.SourcePath).ToList();
        var hasIndex = options.Mode == HomeworkExportMode.ArchiveWithIndex;
        var total = plan.Entries.Count + (hasIndex ? 1 : 0);
        var completed = 0;
        var written = 0;

        try
        {
            Directory.CreateDirectory(options.OutputDirectory);

            // 同一份源 PDF 常被连续抽出多页：逐条重新打开会把整份文档解析上百次。
            // 只缓存最近一份，导出是单线程顺序写，单槽就够，也不会长期占用文件句柄。
            using var pdfSources = new PdfSourceCache();
            foreach (var entry in plan.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteEntry(entry, batch, options, sources, created, writeOverride, pdfSources);
                written++;
                completed++;
                if (total > 0) progress?.Report(completed * 100 / total);
            }

            string? indexPath = null;
            if (hasIndex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(plan.IndexPath))
                    throw new HomeworkException("索引文件路径为空，无法写出索引工作簿。");

                var indexTarget = plan.IndexPath!;
                if (HomeworkPathGuard.IsBlockedTarget(indexTarget, sources))
                    throw new HomeworkException($"索引文件「{indexTarget}」是导入来源，禁止覆盖。");

                var indexExisted = File.Exists(indexTarget);
                if (indexExisted && !options.OverwriteExisting)
                    throw new HomeworkException($"索引文件「{indexTarget}」已存在，未开启覆盖时不能写出。");

                var indexDir = Path.GetDirectoryName(indexTarget);
                if (!string.IsNullOrEmpty(indexDir)) Directory.CreateDirectory(indexDir);
                WriteAtomically(indexTarget, options.OverwriteExisting,
                    temp => HomeworkIndexWorkbook.Write(temp, batch, plan));
                if (!indexExisted) created.Add(indexTarget);
                written++;
                indexPath = indexTarget;
                completed++;
                if (total > 0) progress?.Report(completed * 100 / total);
            }

            progress?.Report(100);

            var students = plan.Entries
                .Where(e => e.StudentId.HasValue)
                .Select(e => e.StudentId!.Value)
                .Distinct()
                .Count();

            return new HomeworkExportResult(written, students, indexPath, warnings);
        }
        catch (OperationCanceledException)
        {
            // 只回收本次新建的文件；已存在的目标即使被覆盖也不删。
            foreach (var file in created)
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch (Exception)
                {
                    warnings.Add("取消后未能删除临时文件，请手动清理。");
                }
            }
            throw;
        }
    }

    private static void WriteEntry(
        HomeworkExportEntry entry,
        HomeworkBatch batch,
        HomeworkExportOptions options,
        IReadOnlyList<string> sources,
        List<string> created,
        Action<HomeworkExportEntry, string>? writeOverride,
        PdfSourceCache pdfSources)
    {
        var target = entry.TargetPath;

        if (HomeworkPathGuard.IsBlockedTarget(target, sources))
            throw new HomeworkException($"目标「{target}」是导入来源，禁止覆盖。");

        var existed = File.Exists(target);
        if (existed && !options.OverwriteExisting)
            throw new HomeworkException($"目标「{target}」已存在，未开启覆盖时不能写出。");

        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        WriteAtomically(target, options.OverwriteExisting, temp =>
        {
            if (writeOverride is not null)
            {
                writeOverride(entry, temp);
                return;
            }

            switch (entry.Kind)
            {
                case HomeworkExportEntryKind.ImageCopy:
                case HomeworkExportEntryKind.FolderCopy:
                    // 图片字节原样复制，绝不重新编码。
                    File.Copy(entry.SourcePath, temp, overwrite: true);
                    break;

                case HomeworkExportEntryKind.PdfPageExtract:
                    ExtractPdfPage(pdfSources, entry.SourcePath, entry.SourcePageNumber, temp);
                    break;

                case HomeworkExportEntryKind.MergedPdf:
                    WriteMergedPdf(entry, batch, temp, pdfSources);
                    break;

                case HomeworkExportEntryKind.GradedPage:
                    WriteGradedPage(entry, batch, temp, pdfSources);
                    break;

                case HomeworkExportEntryKind.MarksOverlay:
                    WriteMarksOverlay(entry, batch, temp);
                    break;

                default:
                    throw new HomeworkException($"未知的导出类型：{entry.Kind}。");
            }
        });

        if (!existed) created.Add(target);
    }

    /// <summary>
    /// 批改版导出：未批改的页与 RenameArchive 完全一致地原样输出（图片复制 / PDF 抽页），
    /// 已批改的页用与识别相同的解码上限取整页位图，再逐题画标记后编码为 PNG。
    /// </summary>
    private static void WriteGradedPage(
        HomeworkExportEntry entry, HomeworkBatch batch, string target, PdfSourceCache pdfSources)
    {
        var page = entry.PageId.HasValue
            ? batch.Pages.FirstOrDefault(p => p.Id == entry.PageId.Value)
            : null;
        if (page is null)
            throw new HomeworkException("批改版导出缺少页信息，无法生成。");

        var grading = page.Grading;
        if (grading is null || grading.Count == 0)
        {
            if (page.Kind == HomeworkPageKind.PdfPage)
                ExtractPdfPage(pdfSources, entry.SourcePath, entry.SourcePageNumber, target);
            else
                File.Copy(entry.SourcePath, target, overwrite: true);
            return;
        }

        using var decoded = PageImageDecoder.DecodePage(page, 4000, GradingOptions.PdfDpi);
        using (var canvas = new SKCanvas(decoded.Bitmap))
            DrawPageMarks(canvas, grading, decoded.Width, decoded.Height);

        using var image = SKImage.FromBitmap(decoded.Bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(target);
        data.SaveTo(stream);
    }

    /// <summary>
    /// 透明批改层：与 <see cref="WriteGradedPage"/> 共用同一次解码调用与同一套落笔坐标，
    /// 但只把标记画到透明底上，绝不画页面、题目或背景。
    /// </summary>
    private static void WriteMarksOverlay(HomeworkExportEntry entry, HomeworkBatch batch, string target)
    {
        var page = entry.PageId.HasValue
            ? batch.Pages.FirstOrDefault(p => p.Id == entry.PageId.Value)
            : null;
        if (page is null)
            throw new HomeworkException("批改层导出缺少页信息，无法生成。");

        var grading = page.Grading;
        if (grading is null || grading.Count == 0)
            throw new HomeworkException("批改层导出缺少批改结果，无法生成。");

        using var decoded = PageImageDecoder.DecodePage(page, 4000, GradingOptions.PdfDpi);
        using var overlay = new SKBitmap(
            new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(overlay))
        {
            canvas.Clear(SKColors.Transparent);
            DrawPageMarks(canvas, grading, decoded.Width, decoded.Height);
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
        int height)
    {
        foreach (var result in grading
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                     .Select(pair => pair.Value))
        {
            GradingMarkRenderer.DrawResult(canvas, result, width, height);
        }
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

    private static void WriteAtomically(string target, bool overwriteExisting, Action<string> writeTemp)
    {
        var dir = Path.GetDirectoryName(target);
        var stem = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        var temp = string.IsNullOrEmpty(dir)
            ? $"{stem}.tmp-{Guid.NewGuid():N}{ext}"
            : Path.Combine(dir, $"{stem}.tmp-{Guid.NewGuid():N}{ext}");
        try
        {
            writeTemp(temp);
            File.Move(temp, target, overwriteExisting);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // 临时文件清理失败不掩盖原始异常。
            }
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
        HomeworkExportEntry entry, HomeworkBatch batch, string target, PdfSourceCache pdfSources)
    {
        if (!entry.StudentId.HasValue)
            throw new HomeworkException("合并条目缺少学生信息，无法导出。");

        var pages = batch.PagesOf(entry.StudentId.Value).OrderBy(p => p.Index).ToList();
        using var doc = new PdfDocument();
        // PdfSharp 可能把图片数据的读取推迟到 Save；图片流必须活到保存结束，提前 Dispose 会抛 ObjectDisposedException。
        var keepAlive = new List<IDisposable>();

        try
        {
            foreach (var page in pages)
            {
                if (page.Kind == HomeworkPageKind.Image)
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
