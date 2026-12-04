using System.Collections.Concurrent;
using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改完成后返回批次列表再点回批次（含同会话重开与重启后从本机归档恢复）：
/// 验证缩略图缓存复用、全匹配批次自动展示「全部」并选中首页、原图主预览与胶片条完整恢复、
/// 多次导入不丢前次缩略图，以及纯打开浏览不触发误脏保存。全部使用合成 PNG/PDF 与临时目录。
/// </summary>
public sealed class HomeworkReopenImageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "reopen-images", Guid.NewGuid().ToString("N"));
    private readonly List<HomeworkViewModel> _viewModels = [];

    public HomeworkReopenImageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var vm in _viewModels) vm.DisposeCaches();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private HomeworkViewModel NewViewModel()
    {
        var vm = new HomeworkViewModel();
        _viewModels.Add(vm);
        return vm;
    }

    private string NewPng(string name, int width = 400, int height = 560)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(40, 40, width - 80, 30, paint);
        }
        using var stream = File.Create(path);
        Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private string NewPdf(string name, int pages = 2)
    {
        var path = Path.Combine(_root, name + ".pdf");
        using var document = new PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = document.AddPage();
            page.Size = PageSize.A4;
            using var graphics = XGraphics.FromPdfPage(page);
            graphics.DrawRectangle(XBrushes.DimGray, 40, 40 + i * 30, 180, 60);
        }
        document.Save(path);
        return path;
    }

    private static (HomeworkStudent First, HomeworkStudent Second) LoadTwoStudents(HomeworkBatch batch)
    {
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var first = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var second = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [first, second]);
        return (first, second);
    }

    private static GradingResult CorrectResult(string questionId) => new(
        GradingVerdict.Correct, "B", "B", null, 0.96, "答案一致", "fake",
        DateTimeOffset.UtcNow, new NormalizedRect(0.1d, 0.2d, 0.4d, 0.2d), 5d);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25).ConfigureAwait(false);
    }

    [Fact]
    public async Task ReopenAfterGrading_RestoresThumbnailsMainPreviewAndShowsAllPages()
    {
        var vm = NewViewModel();
        vm.BeginNewBatch();
        var summary = vm.Batches[0];
        var ws1 = vm.Workspace!;
        var (s1, s2) = LoadTwoStudents(ws1.Batch);

        var p1Path = NewPng("page1");
        var p2Path = NewPng("page2");
        var cache = vm.GetOrCreateCache(ws1.Batch.Id);
        Assert.True(ws1.ImportImages([p1Path, p2Path], cache, null, CancellationToken.None));

        // 匹配并写入批改结论（与老师批改完全部作业后的真实态一致：待处理为 0）。
        ws1.Batch.Match(ws1.Batch.Pages[0].Id, s1.Id);
        ws1.Batch.Match(ws1.Batch.Pages[1].Id, s2.Id);
        ws1.Batch.SetGrading(ws1.Batch.Pages[0].Id, new Dictionary<string, GradingResult>
        {
            ["1"] = CorrectResult("1"),
        });
        ws1.Batch.SetGrading(ws1.Batch.Pages[1].Id, new Dictionary<string, GradingResult>
        {
            ["1"] = CorrectResult("1"),
        });

        vm.BackToHome();
        Assert.Null(vm.Workspace);
        Assert.True(vm.IsHomeVisible);

        vm.OpenBatch(summary);
        var ws2 = vm.Workspace!;

        Assert.True(ws2.ShowAllPages);
        Assert.Equal(2, ws2.VisiblePages.Count);
        Assert.NotNull(ws2.SelectedPage);
        Assert.Equal(ws1.Batch.Pages[0].Id, ws2.SelectedPage!.Id);
        Assert.True(ws2.HasSelectedPageGrading);

        Assert.All(ws2.VisiblePages, row =>
        {
            Assert.False(string.IsNullOrWhiteSpace(row.ThumbnailPath));
            Assert.True(File.Exists(row.ThumbnailPath), $"缩略图不存在：{row.ThumbnailPath}");
        });

        Assert.False(string.IsNullOrWhiteSpace(ws2.PreviewImagePath));
        Assert.True(File.Exists(ws2.PreviewImagePath));

        // 高清预览异步生成完成后主图仍指向有效文件。
        await WaitUntilAsync(() => ws2.PreviewImagePath.Contains("_hi", StringComparison.Ordinal));
        Assert.True(File.Exists(ws2.PreviewImagePath));
    }

    [Fact]
    public void MultipleImportsIntoSameBatch_ReuseSameCacheAndPreserveEarlierThumbnails()
    {
        var vm = NewViewModel();
        vm.BeginNewBatch();
        var ws = vm.Workspace!;

        var firstPath = NewPng("batch-a");
        var secondPath = NewPng("batch-b");
        Assert.True(ws.ImportImages([firstPath], vm.GetOrCreateCache(ws.Batch.Id), null, CancellationToken.None));
        Assert.True(ws.ImportImages([secondPath], vm.GetOrCreateCache(ws.Batch.Id), null, CancellationToken.None));

        Assert.Equal(2, ws.PendingPages.Count);
        Assert.All(ws.PendingPages, row =>
        {
            Assert.False(string.IsNullOrWhiteSpace(row.ThumbnailPath));
            Assert.True(File.Exists(row.ThumbnailPath));
        });
    }

    [Fact]
    public async Task ReopenRestoredImageArchiveInFreshSession_HydratesThumbnailsWithoutMarkingDirty()
    {
        var storeDir = Path.Combine(_root, "store");
        var store = new FileHomeworkBatchStore(storeDir);
        var savedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(8));

        var seed = HomeworkBatch.Create("已批改归档");
        var (s1, s2) = LoadTwoStudents(seed);
        Assert.True(seed.TryAddPage(NewPng("img-1"), HomeworkPageKind.Image, 1, "h1", 400, 560,
            out var p1, out var e1), e1);
        Assert.True(seed.TryAddPage(NewPng("img-2"), HomeworkPageKind.Image, 1, "h2", 400, 560,
            out var p2, out var e2), e2);
        seed.Match(p1!.Id, s1.Id);
        seed.Match(p2!.Id, s2.Id);
        seed.SetGrading(p1.Id, new Dictionary<string, GradingResult> { ["1"] = CorrectResult("1") });
        Assert.True(store.Save(seed.Snapshot(savedAt)));

        // 全新窗口会话加载历史归档（没有任何预先缓存的缩略图目录）。
        var vm = NewViewModel();
        vm.AttachStore(store);
        vm.OpenBatch(Assert.Single(vm.Batches));
        var ws = vm.Workspace!;

        await WaitUntilAsync(() =>
            ws.VisiblePages.Count == 2 &&
            ws.VisiblePages.All(p => !string.IsNullOrEmpty(p.ThumbnailPath) && File.Exists(p.ThumbnailPath)) &&
            !string.IsNullOrEmpty(ws.PreviewImagePath) && File.Exists(ws.PreviewImagePath));

        Assert.True(ws.ShowAllPages);
        Assert.Equal(p1.Id, ws.SelectedPage?.Id);
        Assert.False(string.IsNullOrWhiteSpace(ws.PreviewImagePath));
        Assert.True(File.Exists(ws.PreviewImagePath));
        Assert.All(ws.VisiblePages, row => Assert.True(File.Exists(row.ThumbnailPath)));

        // 仅重新打开浏览历史归档不得把批次标脏或改写更新时间。
        vm.FlushAutosave();
        var after = Assert.Single(store.List());
        Assert.Equal(savedAt, after.UpdatedAt);
    }

    [Fact]
    public async Task ReopenRestoredPdfArchiveInFreshSession_HydratesPdfPagesAndMainPreview()
    {
        var storeDir = Path.Combine(_root, "pdf-store");
        var store = new FileHomeworkBatchStore(storeDir);
        var pdfPath = NewPdf("exam", pages: 2);

        var seed = HomeworkBatch.Create("PDF已批改归档");
        var (s1, s2) = LoadTwoStudents(seed);
        Assert.True(seed.TryAddPage(pdfPath, HomeworkPageKind.PdfPage, 1, "p1", 595, 842,
            out var p1, out var e1), e1);
        Assert.True(seed.TryAddPage(pdfPath, HomeworkPageKind.PdfPage, 2, "p2", 595, 842,
            out var p2, out var e2), e2);
        seed.Match(p1!.Id, s1.Id);
        seed.Match(p2!.Id, s2.Id);
        Assert.True(store.Save(seed.Snapshot(DateTimeOffset.Now)));

        var vm = NewViewModel();
        vm.AttachStore(store);
        vm.OpenBatch(Assert.Single(vm.Batches));
        var ws = vm.Workspace!;

        await WaitUntilAsync(() =>
            ws.VisiblePages.Count == 2 &&
            ws.VisiblePages.All(p => !string.IsNullOrEmpty(p.ThumbnailPath) && File.Exists(p.ThumbnailPath)) &&
            !string.IsNullOrEmpty(ws.PreviewImagePath) && File.Exists(ws.PreviewImagePath), timeoutMs: 8000);

        Assert.True(ws.ShowAllPages);
        Assert.Equal(p1.Id, ws.SelectedPage?.Id);
        Assert.True(File.Exists(ws.PreviewImagePath));
        Assert.All(ws.VisiblePages, row => Assert.True(File.Exists(row.ThumbnailPath)));
    }

    [Fact]
    public async Task HydrateAndPreviewCallbacksPostedBeforeCancel_DoNotThrowObjectDisposedException()
    {
        var p1Path = NewPng("race1");
        var p2Path = NewPng("race2");
        var seed = HomeworkBatch.Create("并发关闭竞态");
        Assert.True(seed.TryAddPage(p1Path, HomeworkPageKind.Image, 1, "p1", 400, 560, out var p1, out var e1), e1);
        Assert.True(seed.TryAddPage(p2Path, HomeworkPageKind.Image, 1, "p2", 400, 560, out var p2, out var e2), e2);

        var ws = new BatchWorkspaceViewModel(seed);
        var queuedUiActions = new ConcurrentQueue<Action>();
        ws.DispatchToUiOverride = action => queuedUiActions.Enqueue(action);
        ws.SelectPage(ws.VisiblePages[0]);

        using var cache = new PageThumbnailCache();
        ws.AttachThumbnailCache(cache);

        // 等待后台补图（2 页）与高清预览防抖（1 次）均已投递回调到 UI 队列，再在执行前释放 CTS。
        await WaitUntilAsync(() => queuedUiActions.Count >= 3, timeoutMs: 8000);
        Assert.True(queuedUiActions.Count >= 3, $"预期至少投递 3 个 UI 回调，实际只有 {queuedUiActions.Count} 个。");

        ws.CancelBackgroundWork();

        while (queuedUiActions.TryDequeue(out var callback))
        {
            var ex = Record.Exception(callback);
            Assert.Null(ex);
        }

        Assert.All(ws.VisiblePages, row => Assert.True(string.IsNullOrEmpty(row.ThumbnailPath)));
        Assert.True(string.IsNullOrEmpty(ws.PreviewImagePath));
    }
}
