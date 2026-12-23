using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

public sealed class HomeworkReportExportIntegrationTests : IDisposable
{
    private readonly string _root;

    public HomeworkReportExportIntegrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft", "Homework", "report-export", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class MemoryProbe(HashSet<string>? existingFiles = null) : IFileProbe
    {
        private readonly HashSet<string> _files = existingFiles ?? new(StringComparer.OrdinalIgnoreCase);
        public bool FileExists(string path) => _files.Contains(Path.GetFullPath(path));
        public bool DirectoryExists(string path) => false;
    }

    private (HomeworkBatch Batch, GradingTemplate Template, string SrcPath, string OutDir) BuildFixture()
    {
        var srcDir = Path.Combine(_root, "src");
        var outDir = Path.Combine(_root, "out");
        Directory.CreateDirectory(srcDir);
        var srcPath = Path.Combine(srcDir, "p1.png");
        using (var bmp = new SKBitmap(200, 280))
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.White);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 90);
            File.WriteAllBytes(srcPath, data.ToArray());
        }

        var batch = HomeworkBatch.Create("周测一");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var stu = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [stu]);
        Assert.True(batch.TryAddPage(srcPath, HomeworkPageKind.Image, 1, "h1", 200, 280, out var page, out _));
        batch.Match(page!.Id, stu.Id);
        batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Incorrect, "B", "A", null, 0.95, "错选", "ai", DateTimeOffset.UtcNow,
                new NormalizedRect(0.1, 0.1, 0.6, 0.2), 0, MaxScore: 5),
        });
        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "八年级数学周测一", 1000, 1400,
            [new GradingQuestion("1", "选择题1", new NormalizedRect(0.1, 0.1, 0.6, 0.2), "A", 5)]);

        return (batch, template, srcPath, outDir);
    }

    [Fact]
    public void PlannerAndExporter_WriteReportsAtomicallyInsideExportTransaction()
    {
        var (batch, template, _, outDir) = BuildFixture();
        var options = new HomeworkExportOptions(
            outDir,
            HomeworkExportMode.RenameArchive,
            OverwriteExisting: true,
            ExportHandoutPdf: true,
            ExportScoreSheet: true,
            ReportTemplate: template);

        var plan = HomeworkExportPlanner.Build(batch, options, new MemoryProbe());
        Assert.Empty(plan.Conflicts);
        Assert.NotNull(plan.HandoutPdfPath);
        Assert.NotNull(plan.ScoreSheetPdfPath);
        Assert.NotNull(plan.ScoreSheetExcelPath);

        var result = HomeworkExporter.Execute(batch, options, plan);
        // 1 张作业图 + 1 讲义 PDF + 1 小分表 PDF + 1 小分表 xlsx = 4
        Assert.Equal(4, result.FilesWritten);
        Assert.True(File.Exists(plan.HandoutPdfPath));
        Assert.True(File.Exists(plan.ScoreSheetPdfPath));
        Assert.True(File.Exists(plan.ScoreSheetExcelPath));
    }

    [Fact]
    public void Planner_ReportsConflict_WhenReportFileAlreadyExistsWithoutOverwrite()
    {
        var (batch, template, _, outDir) = BuildFixture();
        var existing = Path.GetFullPath(Path.Combine(outDir, HomeworkFileNamer.HandoutPdfFileName(template.Name, isEssay: false)));
        var options = new HomeworkExportOptions(
            outDir,
            HomeworkExportMode.RenameArchive,
            OverwriteExisting: false,
            ExportHandoutPdf: true,
            ReportTemplate: template);

        var plan = HomeworkExportPlanner.Build(batch, options, new MemoryProbe([existing]));
        Assert.Single(plan.Conflicts);
        Assert.Contains("讲义报告 PDF", plan.Conflicts[0]);
    }
}
