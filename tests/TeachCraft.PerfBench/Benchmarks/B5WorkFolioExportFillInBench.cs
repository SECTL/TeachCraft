using Homework.App;
using Homework.Core.Export;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B5WorkFolioExportFillInBench
{
    private sealed record B5ExportSetup(string WorkDir, HomeworkBatch Batch, PageThumbnailCache Cache);
    private sealed record B5FillInSetup(IReadOnlyList<(SKBitmap Bitmap, int[] ExpectedDigits)> Pages, NormalizedRect Region);

    public static void Register(BenchRunner runner)
    {
        RegisterExport(runner,
            id: "B5_WorkFolio_Export_RenameArchive",
            name: "HomeworkExporter.Execute (RenameArchive: 100 split PDFs)",
            mode: HomeworkExportMode.RenameArchive,
            unit: "files",
            itemsPerIteration: 100,
            expectedFiles: 100,
            expectedPagesPerPdf: 1,
            defaultWarmup: 1,
            defaultIterations: 2);

        RegisterExport(runner,
            id: "B5_WorkFolio_Export_MergePdf",
            name: "HomeworkExporter.Execute (MergePdf: 50 x 2-page PDFs)",
            mode: HomeworkExportMode.MergePdf,
            unit: "files",
            itemsPerIteration: 50,
            expectedFiles: 50,
            expectedPagesPerPdf: 2,
            defaultWarmup: 1,
            defaultIterations: 2);

        runner.RunTimed(
            id: "B5_WorkFolio_FillInDetect",
            group: "B5-WorkFolio-ExportFillIn",
            name: "FillInDetector.Detect (30 x 1600x2200 pages, 8-col x 10-row grid)",
            unit: "pages",
            itemsPerIteration: 30,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: _ =>
            {
                var region = new NormalizedRect(0.20, 0.15, 0.60, 0.35);
                var pages = new List<(SKBitmap, int[])>(30);
                for (var p = 0; p < 30; p++)
                {
                    var digits = Enumerable.Range(0, 8).Select(c => (p * 3 + c) % 10).ToArray();
                    var bmp = HomeworkCorpus.BuildFillInBitmap(digits, region, width: 1600, height: 2200);
                    pages.Add((bmp, digits));
                }
                return new B5FillInSetup(pages, region);
            },
            prepareIter: (_, _) => new List<FillInDetectionResult>(30),
            timedAction: (setup, results) =>
            {
                foreach (var (bmp, _) in setup.Pages)
                {
                    results.Add(FillInDetector.Detect(bmp, setup.Region, columns: 8));
                }
            },
            verifyAfterStop: (setup, results) =>
            {
                BenchAssert.Equal(30, results.Count, "B5_FillInDetect: result count");
                for (var i = 0; i < 30; i++)
                {
                    var r = results[i];
                    BenchAssert.True(r.Succeeded, $"B5_FillInDetect[{i}]: {r.FailureReason}");
                    BenchAssert.True(r.Digits.SequenceEqual(setup.Pages[i].ExpectedDigits),
                        $"B5_FillInDetect[{i}]: expected {string.Concat(setup.Pages[i].ExpectedDigits)}, got {string.Concat(r.Digits)}");
                }
                return new BenchRunOutcome("30/30 pages Succeeded with exact 8-digit sequences");
            },
            cleanup: setup =>
            {
                foreach (var (bmp, _) in setup.Pages) bmp.Dispose();
            });
    }

    private static void RegisterExport(
        BenchRunner runner,
        string id,
        string name,
        HomeworkExportMode mode,
        string unit,
        int itemsPerIteration,
        int expectedFiles,
        int expectedPagesPerPdf,
        int defaultWarmup,
        int defaultIterations)
    {
        runner.RunTimed(
            id: id,
            group: "B5-WorkFolio-ExportFillIn",
            name: name,
            unit: unit,
            itemsPerIteration: itemsPerIteration,
            defaultWarmup: defaultWarmup,
            defaultIterations: defaultIterations,
            setupOnce: dir =>
            {
                var pdfPath = HomeworkCorpus.WriteSyntheticPdf(Path.Combine(dir, "batch100.pdf"), 100);
                var batch = HomeworkBatch.Create("B5-Export");
                var (classes, students) = HomeworkCorpus.BuildRoster(classCount: 2, studentsPerClass: 25); // 50 students
                batch.LoadRoster(classes, students);
                batch.SetExpectedPages(2);

                var cache = new PageThumbnailCache();
                PageImporter.ImportPdf(batch, pdfPath, cache, previewDpi: 100, progress: null, CancellationToken.None, out _);
                BenchAssert.Equal(100, batch.Pages.Count, $"{id}: setup pages");
                for (var i = 0; i < 100; i++)
                    batch.Match(batch.Pages[i].Id, students[i / 2].Id);

                BenchAssert.Equal(HomeworkBatchState.Editing, batch.State, $"{id}: must remain Editing");
                return new B5ExportSetup(dir, batch, cache);
            },
            prepareIter: (setup, iter) => Path.Combine(setup.WorkDir, $"out_{mode}_{iter}"),
            timedAction: (setup, outDir) =>
            {
                var opts = new HomeworkExportOptions(outDir, mode, OverwriteExisting: false);
                var plan = HomeworkExportPlanner.Build(setup.Batch, opts, new FileProbe());
                LastResult = HomeworkExporter.Execute(setup.Batch, opts, plan);
            },
            verifyAfterStop: (_, outDir) =>
            {
                try
                {
                    var res = LastResult!;
                    LastResult = null;
                    BenchAssert.Equal(expectedFiles, res.FilesWritten, $"{id}: FilesWritten");
                    BenchAssert.Equal(50, res.StudentsWritten, $"{id}: StudentsWritten");

                    var pdfs = Directory.GetFiles(outDir, "*.pdf", SearchOption.AllDirectories);
                    BenchAssert.Equal(expectedFiles, pdfs.Length, $"{id}: output PDF files");
                    foreach (var pdf in pdfs)
                        VerifyHelpers.VerifyPdfFile(pdf, expectedPagesPerPdf, id);

                    return new BenchRunOutcome($"{pdfs.Length} PDFs x {expectedPagesPerPdf} page(s) verified via PdfSharp",
                        new Dictionary<string, double> { ["filesWritten"] = pdfs.Length });
                }
                finally
                {
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); } catch { }
                }
            },
            cleanup: setup => setup.Cache.Dispose());
    }

    private static HomeworkExportResult? LastResult;
}
