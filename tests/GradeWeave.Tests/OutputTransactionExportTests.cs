using System.IO.Compression;
using GradeWeave.Core;
using GradeWeave.Core.Export;
using GradeWeave.Core.Models;
using GradeWeave.Core.Scheduling;
using GradeWeave.Core.Timetable;

namespace GradeWeave.Tests;

/// <summary>
/// 导出落盘回归：成品先写同目录暂存区、完整成功后才发布；
/// 失败不留半截文件、不动原有文件，导出结束后目录里也不留暂存区与临时文件。
/// 只用 WeaveSamples 的合成演示数据。
/// </summary>
public sealed class OutputTransactionExportTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "GradeWeave.Tests", Guid.NewGuid().ToString("N"));

    public OutputTransactionExportTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void EveryExport_LeavesNoStagingDirectoryOrTemporaryFile()
    {
        var project = CreateProject();

        var paths = new[]
        {
            Path.Combine(_directory, "all.xlsx"),
            Path.Combine(_directory, "conflicts.xlsx"),
            Path.Combine(_directory, "class.png"),
            Path.Combine(_directory, "teacher.png"),
            Path.Combine(_directory, "class.pdf"),
            Path.Combine(_directory, "seewo.xlsx"),
        };

        new WeaveExcelExporter().Export(project, [], paths[0]);
        new WeaveConflictReportExporter().Export(project, [], paths[1]);
        new WeavePngExporter().ExportClassPng(project, "c1", paths[2]);
        new WeavePngExporter().ExportTeacherPng(project, "t1", paths[3]);
        new WeavePdfExporter().ExportClassPdf(project, "c1", paths[4]);
        WeaveSeewoExporter.Export(project, paths[5]);

        foreach (var path in paths)
            Assert.True(File.Exists(path), $"缺少成品：{Path.GetFileName(path)}");

        Assert.Empty(StagingLeftovers());
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void PngExport_RefusesToOverwriteImportedSource()
    {
        var project = CreateProject();
        var source = Path.Combine(_directory, "source.xlsx");
        File.WriteAllText(source, "placeholder");
        project.SourceFile = source;

        // 以前图片导出是界面层直接写文件，Core 层没有任何路径守卫；现在与其它导出同构。
        var error = Assert.Throws<GradeWeaveException>(
            () => new WeavePngExporter().ExportClassPng(project, "c1", source));

        Assert.Contains("覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal("placeholder", File.ReadAllText(source));
    }

    [Fact]
    public void PngExport_WhenTargetLocked_LeavesOriginalFileIntact()
    {
        var project = CreateProject();
        var target = Path.Combine(_directory, "locked.png");
        File.WriteAllText(target, "原有内容");

        using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<Exception>(() => new WeavePngExporter().ExportClassPng(project, "c1", target));
        }

        Assert.Equal("原有内容", File.ReadAllText(target));
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void SeewoExport_ReplacesExistingFileWithoutLeavingTemporaryFiles()
    {
        var project = CreateProject();
        var path = Path.Combine(_directory, "seewo.xlsx");
        File.WriteAllText(path, "旧内容");

        WeaveSeewoExporter.Export(project, path);

        using var archive = ZipFile.OpenRead(path);
        Assert.NotNull(archive.GetEntry("xl/workbook.xml"));
        Assert.Empty(StagingLeftovers());
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    private string[] StagingLeftovers() =>
        Directory.Exists(_directory) ? Directory.GetDirectories(_directory, ".tc-txn-*") : [];

    private static WeaveProject CreateProject()
    {
        var project = WeaveSamples.CreateDemo(2);
        TimetableService.Confirm(project, WeaveTimetables.FromPreset("lesson-only"));
        new WeaveScheduler().Generate(project);
        return project;
    }
}
