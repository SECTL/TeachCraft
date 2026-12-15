using GradeWeave.Core;
using GradeWeave.Core.Export;
using GradeWeave.Core.Models;
using GradeWeave.Core.Project;
using TeachCraft.IO;

namespace GradeWeave.Tests;

/// <summary>
/// 工程保存（.weave.json，含自动保存写回工程文件与本机恢复文件）的落盘回归：
/// 整份 JSON 先写进目标同目录的暂存区，完整成功后才发布；失败不留半截工程、不动原有文件，
/// 保存结束后目录里也不留暂存区与临时文件。
/// </summary>
public sealed class ProjectOutputTransactionTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "GradeWeave.ProjectIO", Guid.NewGuid().ToString("N"));

    public ProjectOutputTransactionTests() => Directory.CreateDirectory(_directory);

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
    public void SaveTwice_LeavesNoStagingDirectoryOrTemporaryFile()
    {
        var project = WeaveSamples.CreateDemo();
        var path = Path.Combine(_directory, "project.weave.json");

        project.SchoolName = "第一次";
        WeaveProjectIO.Save(project, path);
        project.SchoolName = "第二次";
        WeaveProjectIO.Save(project, path);

        Assert.Equal("第二次", WeaveProjectIO.Load(path).SchoolName);
        Assert.Empty(StagingLeftovers());
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp*"));
    }

    [Fact]
    public void Save_CreatesMissingParentDirectoryAndPublishesWholeFile()
    {
        var project = WeaveSamples.CreateDemo();
        var path = Path.Combine(_directory, "nested", "deeper", "project.weave.json");

        WeaveProjectIO.Save(project, path);

        Assert.Equal(project.Classes.Count, WeaveProjectIO.Load(path).Classes.Count);
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void Save_WhenTargetLocked_KeepsOriginalFileIntact()
    {
        var project = WeaveSamples.CreateDemo();
        var target = Path.Combine(_directory, "locked.weave.json");
        var original = "原有工程内容"u8.ToArray();
        File.WriteAllBytes(target, original);

        using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 目标被别的程序占用：发布走不到替换那一步，必须整体回滚。
            Assert.ThrowsAny<IOException>(() => WeaveProjectIO.Save(project, target));
        }

        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Empty(StagingLeftovers());
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp*"));
    }

    [Fact]
    public void Save_RefusesToOverwriteImportedSource()
    {
        var project = WeaveSamples.CreateDemo();
        var source = Path.Combine(_directory, "imported-master.xlsx");
        var original = "ORIGINAL-XLSX-BYTES"u8.ToArray();
        File.WriteAllBytes(source, original);
        project.SourceFile = source;

        var error = Assert.Throws<GradeWeaveException>(() => WeaveProjectIO.Save(project, source));

        Assert.Contains("覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void Save_RefusesToOverwriteImportedSourceRegardlessOfPathCase()
    {
        var probe = Path.Combine(_directory, "case-probe.txt");
        File.WriteAllText(probe, "x");
        if (!File.Exists(probe.ToUpperInvariant())) return; // 大小写敏感卷上没有「同一个文件」这回事。

        var project = WeaveSamples.CreateDemo();
        var source = Path.Combine(_directory, "imported-master.xlsx");
        var original = "ORIGINAL-XLSX-BYTES"u8.ToArray();
        File.WriteAllBytes(source, original);
        project.SourceFile = source;

        Assert.Throws<GradeWeaveException>(
            () => WeaveProjectIO.Save(project, source.ToUpperInvariant()));

        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void SaveJson_EmptyContent_IsRejectedWithoutTouchingTarget()
    {
        var target = Path.Combine(_directory, "empty.weave.json");
        var original = "原有工程内容"u8.ToArray();
        File.WriteAllBytes(target, original);

        Assert.Throws<GradeWeaveException>(() => WeaveProjectIO.SaveJson(string.Empty, target));

        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void Save_AfterEarlierRunDiedMidStaging_RecoversLeftoversAndPublishes()
    {
        var project = WeaveSamples.CreateDemo();
        var target = Path.Combine(_directory, "crashed.weave.json");

        // 故障演练：上一次保存写到一半进程被杀——暂存区原样留在目标旁边，目标文件还没出现。
        var crashed = OutputTransaction.BeginFile(target);
        crashed.WriteTemp(Path.GetFileName(target), "半截工程内容"u8.ToArray());
        crashed.Abandon();
        Assert.Single(StagingLeftovers());

        // 下一次保存必须先认出并清掉遗留暂存区，再照常发布；不能因为「目录里有个不认识的东西」而拒绝写入。
        WeaveProjectIO.Save(project, target);

        Assert.Equal(project.Classes.Count, WeaveProjectIO.Load(target).Classes.Count);
        Assert.Empty(StagingLeftovers());
    }

    [Fact]
    public void ExcelExport_AfterEarlierRunDiedMidStaging_RecoversLeftoversAndPublishes()
    {
        var project = WeaveSamples.CreateDemo();
        var target = Path.Combine(_directory, "crashed.xlsx");

        var crashed = OutputTransaction.BeginFile(target);
        crashed.WriteTemp(Path.GetFileName(target), "半截工作簿"u8.ToArray());
        crashed.Abandon();
        Assert.Single(StagingLeftovers());

        new WeaveExcelExporter().Export(project, [], target);

        Assert.True(new FileInfo(target).Length > 0);
        Assert.Empty(StagingLeftovers());
    }

    private string[] StagingLeftovers() =>
        Directory.Exists(_directory) ? Directory.GetDirectories(_directory, ".tc-txn-*") : [];
}
