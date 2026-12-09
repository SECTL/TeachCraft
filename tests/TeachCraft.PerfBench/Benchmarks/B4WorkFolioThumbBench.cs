using System.Globalization;
using Avalonia.Media.Imaging;
using Homework.App;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using SkiaSharp;
using System.Text.Json;
using System.Text.Json.Serialization;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B4WorkFolioThumbBench
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record B4ImportIter(HomeworkBatch Batch, PageThumbnailCache Cache);
    private sealed record B4MatchSetup(
        string PdfPath,
        PageThumbnailCache Cache,
        HomeworkBatchSnapshot Snapshot,
        IReadOnlyList<string> ThumbPaths);

    public static void Register(BenchRunner runner)
    {
        // 1. ImportPdf (100-page PDF)
        runner.RunTimed(
            id: "B4_WorkFolio_ImportPdf",
            group: "B4-WorkFolio-Thumbs",
            name: "PageImporter.ImportPdf (100-page synthetic PDF)",
            unit: "pages",
            itemsPerIteration: 100,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir => HomeworkCorpus.WriteSyntheticPdf(Path.Combine(dir, "batch100.pdf"), 100),
            prepareIter: (_, _) => new B4ImportIter(HomeworkBatch.Create("B4-Import"), new PageThumbnailCache()),
            timedAction: (pdfPath, iter) =>
            {
                var added = PageImporter.ImportPdf(
                    iter.Batch,
                    pdfPath,
                    iter.Cache,
                    previewDpi: 120,
                    progress: null,
                    CancellationToken.None,
                    out _);
                BenchAssert.Equal(100, added.Count, "B4_ImportPdf: added count");
            },
            verifyAfterStop: (_, iter) =>
            {
                try
                {
                    BenchAssert.Equal(100, iter.Batch.Pages.Count, "B4_ImportPdf: batch pages");
                    var thumbFiles = Directory.GetFiles(iter.Cache.SessionDirectory, "*.png");
                    BenchAssert.True(thumbFiles.Length >= 100, $"B4_ImportPdf: expected >=100 thumb PNGs, got {thumbFiles.Length}");
                    long totalThumbBytes = 0;
                    foreach (var f in thumbFiles)
                    {
                        var (_, _, bytes) = VerifyHelpers.VerifyPngFile(f, "B4_ImportPdf");
                        totalThumbBytes += bytes;
                    }
                    return new BenchRunOutcome(
                        $"100 pages imported, {thumbFiles.Length} PNGs ({totalThumbBytes / 1024.0:F0} KB)",
                        new Dictionary<string, double>
                        {
                            ["thumbnailFiles"] = thumbFiles.Length,
                            ["thumbnailFileBytes"] = totalThumbBytes,
                        });
                }
                finally
                {
                    iter.Cache.Dispose();
                }
            });

        // 2. UI Decode (100 thumbnails via PathToBitmapConverter -> Avalonia Bitmap)
        runner.RunTimed(
            id: "B4_WorkFolio_UiDecode",
            group: "B4-WorkFolio-Thumbs",
            name: "PathToBitmapConverter.Convert (100 thumbnails -> Avalonia Bitmap)",
            unit: "bitmaps",
            itemsPerIteration: 100,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir => SetupImportedBatch(dir),
            prepareIter: (_, _) => (Converter: new PathToBitmapConverter(), Decoded: new List<Bitmap>(100)),
            timedAction: (setup, iter) =>
            {
                foreach (var path in setup.ThumbPaths)
                {
                    var obj = iter.Converter.Convert(path, typeof(Bitmap), null, CultureInfo.InvariantCulture);
                    if (obj is Bitmap bmp) iter.Decoded.Add(bmp);
                }
            },
            verifyAfterStop: (setup, iter) =>
            {
                long totalDecodedPixels = 0;
                try
                {
                    BenchAssert.Equal(100, iter.Decoded.Count, "B4_UiDecode: non-null Avalonia Bitmaps");
                    foreach (var bmp in iter.Decoded)
                    {
                        BenchAssert.True(bmp.PixelSize.Width > 0 && bmp.PixelSize.Height > 0, "B4_UiDecode: PixelSize");
                        totalDecodedPixels += (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4;
                    }
                }
                finally
                {
                    foreach (var bmp in iter.Decoded) bmp.Dispose();
                    iter.Decoded.Clear();
                }

                long thumbFileBytes = setup.ThumbPaths.Sum(p => new FileInfo(p).Length);
                return new BenchRunOutcome(
                    $"100 Avalonia Bitmaps decoded, {totalDecodedPixels / (1024.0 * 1024.0):F1} MB pixels",
                    new Dictionary<string, double>
                    {
                        ["thumbnailFileBytes"] = thumbFileBytes,
                        ["decodedPixelBytes"] = totalDecodedPixels,
                    });
            },
            cleanup: setup => setup.Cache.Dispose());

        // 3. BatchWorkspaceViewModel Refresh & 40 Sequential MatchStudent Cycles + Snapshot Roundtrip
        runner.RunTimed(
            id: "B4_WorkFolio_RefreshAndMatch",
            group: "B4-WorkFolio-Thumbs",
            name: "BatchWorkspaceViewModel (AttachThumbnailCache + 40 MatchStudent cycles)",
            unit: "matches",
            itemsPerIteration: 40,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir => SetupImportedBatch(dir),
            prepareIter: (setup, _) => HomeworkBatch.Restore(setup.Snapshot),
            timedAction: (setup, batch) =>
            {
                var vm = new BatchWorkspaceViewModel(batch);
                vm.AttachThumbnailCache(setup.Cache);
                vm.SelectPage(vm.VisiblePages[0]);
                for (var i = 0; i < 40; i++)
                {
                    vm.MatchStudent(vm.Students[0]);
                }
                LastMatchVm = vm;
            },
            verifyAfterStop: (_, batch) =>
            {
                var vm = LastMatchVm!;
                LastMatchVm = null;
                try
                {
                    BenchAssert.Equal(40, vm.MatchedCount, "B4_RefreshAndMatch: MatchedCount");
                    BenchAssert.Equal(60, vm.PendingCount, "B4_RefreshAndMatch: PendingCount");
                    BenchAssert.Equal(60, vm.VisiblePages.Count, "B4_RefreshAndMatch: VisiblePages.Count");

                    // Opaque-box HomeworkBatchSnapshot JSON roundtrip verification
                    var snap = batch.Snapshot(DateTimeOffset.UtcNow);
                    var json = JsonSerializer.Serialize(snap, SnapshotJsonOptions);
                    var restoredSnap = JsonSerializer.Deserialize<HomeworkBatchSnapshot>(json, SnapshotJsonOptions);
                    BenchAssert.True(restoredSnap is not null, "B4_RefreshAndMatch: JSON deserialized null");
                    var restoredBatch = HomeworkBatch.Restore(restoredSnap!);
                    BenchAssert.Equal(100, restoredBatch.Pages.Count, "B4_RefreshAndMatch: snapshot pages");
                    BenchAssert.Equal(60, restoredBatch.UnmatchedCount, "B4_RefreshAndMatch: snapshot unmatched");

                    return new BenchRunOutcome("40 matched, 60 pending, Snapshot JSON roundtrip valid");
                }
                finally
                {
                    vm.CancelBackgroundWork();
                }
            },
            cleanup: setup =>
            {
                Thread.Sleep(50);
                setup.Cache.Dispose();
            });
    }

    private static BatchWorkspaceViewModel? LastMatchVm;

    private static B4MatchSetup SetupImportedBatch(string dir)
    {
        var pdfPath = HomeworkCorpus.WriteSyntheticPdf(Path.Combine(dir, "batch100.pdf"), 100);
        var batch = HomeworkBatch.Create("B4-Shared");
        var (classes, students) = HomeworkCorpus.BuildRoster(classCount: 2, studentsPerClass: 30);
        batch.LoadRoster(classes, students);
        var cache = new PageThumbnailCache();
        PageImporter.ImportPdf(batch, pdfPath, cache, previewDpi: 120, progress: null, CancellationToken.None, out _);
        var thumbPaths = Directory.GetFiles(cache.SessionDirectory, "*.png")
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        BenchAssert.Equal(100, thumbPaths.Length, "B4 setup thumb count");
        return new B4MatchSetup(pdfPath, cache, batch.Snapshot(DateTimeOffset.UtcNow), thumbPaths);
    }
}
