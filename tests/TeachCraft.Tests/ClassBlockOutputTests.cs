using ClassBlock.Core.Import;
using ClassBlock.Core.Models;
using ClassBlock.Core.Rendering;
using ClassBlock.Core.Timetable;

namespace TeachCraft.Tests;

/// <summary>
/// 时序成品落盘回归：先写同目录暂存区、完整成功后才发布；
/// 失败不留半截文件、不动原有文件，导出结束后目录里也不留暂存区。
/// </summary>
public sealed class ClassBlockOutputTests : IDisposable
{
    private readonly string _root;

    public ClassBlockOutputTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "ClassBlock", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void RenderPngAndPdf_LeaveNoStagingDirectoryBehind()
    {
        var (timetable, masterPath) = CreateTimetable();

        var png = Path.Combine(_root, "timetable.png");
        var pdf = Path.Combine(_root, "timetable.pdf");
        TimetableRenderer.RenderPng(timetable, png, masterPath, 2.0f);
        TimetableRenderer.RenderPdf(timetable, pdf, masterPath);

        Assert.True(File.Exists(png));
        Assert.True(File.Exists(pdf));
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void RenderPng_WhenTargetLocked_LeavesOriginalFileIntact()
    {
        var (timetable, masterPath) = CreateTimetable();
        var target = Path.Combine(_root, "locked.png");
        File.WriteAllText(target, "原有内容");

        using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => TimetableRenderer.RenderPng(timetable, target, masterPath, 2.0f));
        }

        Assert.Equal("原有内容", File.ReadAllText(target));
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void RenderPng_OverwritesExistingFile()
    {
        var (timetable, masterPath) = CreateTimetable();
        var target = Path.Combine(_root, "existing.png");
        File.WriteAllText(target, "旧内容");

        TimetableRenderer.RenderPng(timetable, target, masterPath, 2.0f);

        Assert.True(new FileInfo(target).Length > 10_000);
        Assert.Empty(StagingLeftovers());
    }

    private string[] StagingLeftovers() =>
        Directory.Exists(_root) ? Directory.GetDirectories(_root, ".tc-txn-*") : [];

    private (ClassTimetable Timetable, string MasterPath) CreateTimetable()
    {
        var masterPath = ClassBlockFixtures.CreateMasterWorkbook(_root, "master.xlsx");
        var master = MasterScheduleImporter.Import(masterPath);
        var timetable = TimetableBuilder.Build(master, "九1", new TimetableSettings());
        return (timetable, masterPath);
    }
}
