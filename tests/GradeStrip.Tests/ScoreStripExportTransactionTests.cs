using System.IO;
using ClosedXML.Excel;
using GradeStrip.Core.Export;
using GradeStrip.Core.Model;
using TeachCraft.IO;
using Xunit;

namespace GradeStrip.Tests;

/// <summary>
/// 成绩条导出走本机输出事务（<c>TeachCraft.IO.OutputTransaction</c>）的守护测试。
///
/// 要锁住的三条：
/// ① 正常导出后目标位置是完整工作簿，目录里不留暂存区；
/// ② 发布失败 / 校验失败时，目标位置原有的文件一个字节都不动，也没有半截成品；
/// ③ 进程在发布中途被杀时，旧文件仍在，遗留的暂存区能被启动恢复清掉。
///
/// 故障用 <see cref="FaultInjectingOutputFileSystem"/> 注入；事务日志目录指到临时目录，
/// 测试不碰真实的 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。
/// </summary>
public sealed class ScoreStripExportTransactionTests : IDisposable
{
    private readonly string _root;
    private readonly string _journal;

    public ScoreStripExportTransactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "GradeStrip", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _journal = Path.Combine(_root, "journal");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static ExamData CreateExam() => new()
    {
        ExamName = "第一次段考",
        ClassName = "九1班",
        Subjects = new[] { "数学" },
        Students = new List<StudentRecord>
        {
            new()
            {
                No = 1,
                Name = "苏晚晴",
                ClassName = "九1班",
                Total = new SubjectScore { Score = 100, ClassRank = 1 },
                Subjects = new Dictionary<string, SubjectScore>
                {
                    ["数学"] = new SubjectScore { Score = 100, ClassRank = 1 },
                },
            },
        },
    };

    private OutputTransactionOptions Options(IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = _journal };

    private void AssertNoStagingLeftovers() =>
        Assert.Empty(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

    private void AssertNoActiveJournalEntries() =>
        Assert.Empty(new OutputTransactionJournal(_journal).Scan().Entries);

    [Fact]
    public void Export_PublishesThroughTransaction_LeavesNoStagingDirectory()
    {
        var target = Path.Combine(_root, "成绩条.xlsx");

        var result = ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options());

        Assert.Equal(1, result.StudentCount);
        using (var workbook = new XLWorkbook(target))
        {
            Assert.NotEmpty(workbook.Worksheets);
        }

        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void Export_OverwritesExistingTargetAsAWhole()
    {
        var target = Path.Combine(_root, "成绩条.xlsx");
        ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options());
        var firstLength = new FileInfo(target).Length;

        // 第二次导出到同一路径：替换是原子的，不存在「旧的已删、新的还没写完」的窗口。
        var second = ScoreStripExporter.Export(
            CreateExam(), target, new StripExportOptions { IncludeLegend = false }, transactionOptions: Options());

        Assert.Equal(1, second.StudentCount);
        using var workbook = new XLWorkbook(target);
        Assert.NotEmpty(workbook.Worksheets);
        Assert.True(new FileInfo(target).Length > 0);
        Assert.True(firstLength > 0);
        AssertNoStagingLeftovers();
    }

    [Fact]
    public void Export_PublishFails_KeepsExistingTargetAndCleansStaging()
    {
        var target = Path.Combine(_root, "成绩条.xlsx");
        var original = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(target, original);

        // 备份旧文件之后、原子替换那一步失败：必须把旧文件原样放回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "成绩条.xlsx", occurrence: 1);

        Assert.Throws<IOException>(() =>
            ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void Export_VerificationFails_NewTargetNeverAppears()
    {
        var target = Path.Combine(_root, "成绩条.xlsx");

        // 提交前的独占刷新失败（磁盘只读 / 暂存文件还被人握着）：目标一个字节都不该出现。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk));

        Assert.Throws<IOException>(() =>
            ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options(fileSystem)));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void Export_CrashDuringPublish_OldTargetSurvivesAndRecoveryCleansBackup()
    {
        var target = Path.Combine(_root, "成绩条.xlsx");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        // 进程「死」在原子替换那一步：替换没发生，旧文件必须还在。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "成绩条.xlsx", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() =>
            ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Single(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

        var report = new OutputRecoveryStore(_journal, fileSystem).Recover();

        var item = Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.CleanedBackup, item.Action);
        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void Export_SameTargetAlreadyInTransaction_IsRejected()
    {
        var target = Path.Combine(_root, "成绩条.xlsx");

        using (OutputTransaction.BeginFile(target, Options()))
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options()));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // 前一个事务结束后同一目标可以正常导出。
        ScoreStripExporter.Export(CreateExam(), target, transactionOptions: Options());
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void Export_TargetIsImportedSource_IsRejectedAndSourceStaysIntact()
    {
        var source = Path.Combine(_root, "成绩总表.xlsx");
        var original = new byte[] { 7, 7, 7 };
        File.WriteAllBytes(source, original);

        // 只差大小写：两条路径指向同一个文件，导出必须被拒绝，原件一个字节都不能动。
        var target = Path.Combine(_root, "成绩总表.XLSX");

        var error = Assert.Throws<InvalidOperationException>(() =>
            ScoreStripExporter.Export(
                CreateExam(), target, importedSources: new[] { source }, transactionOptions: Options()));

        Assert.Contains("不能覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(source));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }
}
