using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Models;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 辑册归档走本机输出事务（<c>TeachCraft.IO.OutputTransaction</c>）的守护测试：
/// 整份归档（全部条目 + 索引工作簿）先写进输出文件夹同级的暂存区，全部成功才一次性发布。
///
/// 要锁住的四条：
/// ① 暂存阶段输出文件夹里什么都看不到，提交后整棵树一次就位，目录里不留暂存区；
/// ② 暂存中途失败 / 取消时一个字节都不发布——连输出文件夹都不留，已有的旧文件原样不动；
/// ③ 发布中途失败或进程被杀时，已发布过的文件按发布日志逆序恢复；
/// ④ 输出文件夹里与本次无关的文件、导入来源自始至终不被改动。
///
/// 故障用 <see cref="FaultInjectingOutputFileSystem"/> 注入；事务日志目录指到临时目录，
/// 测试不碰真实的 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。
/// </summary>
public sealed class HomeworkOutputTransactionTests
{
    private static OutputTransactionOptions Options(string journal, IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = journal };

    private static string Journal(HomeworkExportFixture f) => Path.Combine(f.Root, "journal");

    private static void AssertNoStagingLeftovers(HomeworkExportFixture f) =>
        Assert.Empty(Directory.GetDirectories(f.Root, OutputTransactionPaths.StagingPrefix + "*"));

    private static void AssertNoActiveJournalEntries(string journal) =>
        Assert.Empty(new OutputTransactionJournal(journal).Scan().Entries);

    private static string[] FilesUnder(string directory, string pattern = "*") =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory, pattern, SearchOption.AllDirectories)
            : [];

    [Fact]
    public void Archive_CommitsWholeTree_LeavesNoStagingDirectory()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.ArchiveWithIndex);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.ArchiveWithIndex);

        var result = HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan, transactionOptions: Options(journal));

        Assert.Equal(5, result.FilesWritten); // 4 条页条目 + 1 份索引
        foreach (var entry in plan.Entries) Assert.True(File.Exists(entry.TargetPath));
        Assert.True(File.Exists(result.IndexPath!));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void NothingIsPublishedBeforeCommit()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive);
        var visibleDuringStaging = new List<bool>();

        HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan,
            writeOverride: (entry, staged) =>
            {
                visibleDuringStaging.Add(Directory.Exists(f.OutputDir));
                File.Copy(entry.SourcePath, staged, overwrite: true);
            },
            transactionOptions: Options(journal));

        Assert.Equal(4, visibleDuringStaging.Count);
        Assert.All(visibleDuringStaging, Assert.False);
        foreach (var entry in plan.Entries) Assert.True(File.Exists(entry.TargetPath));
        AssertNoStagingLeftovers(f);
    }

    [Fact]
    public void MidStagingFailure_WithOverwrite_KeepsExistingFilesAndPublishesNothing()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive, overwrite: true);
        var first = plan.Entries[0].TargetPath;
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        var sentinel = "OLD-BYTES"u8.ToArray();
        File.WriteAllBytes(first, sentinel);
        var unrelated = Path.Combine(f.OutputDir, "无关.txt");
        File.WriteAllText(unrelated, "keep");

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive, OverwriteExisting: true);
        var calls = 0;
        Assert.Throws<IOException>(() => HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan,
            writeOverride: (_, staged) =>
            {
                calls++;
                File.WriteAllBytes(staged, [1, 2, 3]);
                if (calls == 3) throw new IOException("模拟第三个文件写入中断");
            },
            transactionOptions: Options(journal)));

        Assert.Equal(3, calls);
        Assert.Equal(sentinel, File.ReadAllBytes(first));
        Assert.False(File.Exists(plan.Entries[1].TargetPath));
        Assert.False(File.Exists(plan.Entries[2].TargetPath));
        Assert.False(File.Exists(plan.Entries[3].TargetPath));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void Cancel_WithOverwrite_KeepsExistingFilesAndPublishesNothing()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive, overwrite: true);
        var first = plan.Entries[0].TargetPath;
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        var sentinel = "OLD-BYTES"u8.ToArray();
        File.WriteAllBytes(first, sentinel);

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive, OverwriteExisting: true);
        var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p >= 50) cts.Cancel(); });

        Assert.ThrowsAny<OperationCanceledException>(() => HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan, transactionOptions: Options(journal), progress: progress, cancellationToken: cts.Token));

        Assert.Equal(sentinel, File.ReadAllBytes(first));
        Assert.False(File.Exists(plan.Entries[1].TargetPath));
        Assert.False(File.Exists(plan.Entries[2].TargetPath));
        Assert.False(File.Exists(plan.Entries[3].TargetPath));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void PublishFailure_RollsBackAlreadyPublishedFiles()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive, overwrite: true);
        var first = plan.Entries[0].TargetPath;
        var second = plan.Entries[1].TargetPath;
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        var sentinel = "OLD-BYTES"u8.ToArray();
        File.WriteAllBytes(first, sentinel);
        var unrelated = Path.Combine(f.OutputDir, "无关.txt");
        File.WriteAllText(unrelated, "keep");

        // 输出文件夹里已有东西 → 合并发布：第一个文件换成新内容之后，第二个文件的替换失败。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: Path.GetFileName(second), occurrence: 1);

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive, OverwriteExisting: true);
        Assert.Throws<IOException>(() => HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan, transactionOptions: Options(journal, fileSystem)));

        Assert.Equal(sentinel, File.ReadAllBytes(first));
        Assert.False(File.Exists(second));
        Assert.False(File.Exists(plan.Entries[2].TargetPath));
        Assert.False(File.Exists(plan.Entries[3].TargetPath));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void CrashDuringPublish_RecoveryRestoresOldFiles()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive, overwrite: true);
        var first = plan.Entries[0].TargetPath;
        var second = plan.Entries[1].TargetPath;
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        var sentinel = "OLD-BYTES"u8.ToArray();
        File.WriteAllBytes(first, sentinel);

        // 进程「死」在第二个文件就位之前：第一个文件已经换成新内容，暂存区里留着它的旧备份。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: Path.GetFileName(second), occurrence: 1);

        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive, OverwriteExisting: true);
        Assert.Throws<SimulatedCrashException>(() => HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan, transactionOptions: Options(journal, fileSystem)));

        Assert.NotEqual(sentinel, File.ReadAllBytes(first));
        Assert.Single(Directory.GetDirectories(f.Root, OutputTransactionPaths.StagingPrefix + "*"));

        fileSystem.ClearRules();
        var report = new OutputRecoveryStore(journal, fileSystem).Recover();

        var item = Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.RestoredOldTarget, item.Action);
        Assert.Equal(sentinel, File.ReadAllBytes(first));
        Assert.False(File.Exists(second));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void IndexAndPages_AreOneTransaction()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.ArchiveWithIndex);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.ArchiveWithIndex);

        // 索引工作簿的提交前校验失败：整份归档（含全部页条目）一个字节都不发布。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk), pathContains: "作业索引_", occurrence: 1);

        Assert.Throws<IOException>(() => HomeworkExporter.ExecuteForTest(
            f.Batch, options, plan, transactionOptions: Options(journal, fileSystem)));

        Assert.False(Directory.Exists(f.OutputDir));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void UnrelatedFilesInOutputDirectory_AreKept()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive);
        var unrelatedDirectory = Path.Combine(f.OutputDir, "其它");
        Directory.CreateDirectory(unrelatedDirectory);
        File.WriteAllText(Path.Combine(unrelatedDirectory, "无关.txt"), "keep");

        HomeworkExporter.ExecuteForTest(f.Batch, options, plan, transactionOptions: Options(journal));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(unrelatedDirectory, "无关.txt")));
        foreach (var entry in plan.Entries) Assert.True(File.Exists(entry.TargetPath));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void ExportIntoSourceDirectory_KeepsSourcesIntact()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var before = new[] { f.Png1, f.Png2, f.Pdf }.ToDictionary(path => path, Sha256);
        var options = new HomeworkExportOptions(f.SourceDir, HomeworkExportMode.RenameArchive, OverwriteExisting: true);
        var plan = HomeworkExportPlanner.Build(f.Batch, options, new DiskProbe());
        Assert.Empty(plan.Conflicts);

        HomeworkExporter.ExecuteForTest(f.Batch, options, plan, transactionOptions: Options(journal));

        foreach (var entry in plan.Entries) Assert.True(File.Exists(entry.TargetPath));
        Assert.All(before, pair => Assert.Equal(pair.Value, Sha256(pair.Key)));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    [Fact]
    public void TargetOutsideOutputDirectory_IsRejectedBeforeAnythingIsWritten()
    {
        using var f = new HomeworkExportFixture();
        var outside = Path.Combine(f.Root, "外部", "八年级1班_01_苏晚晴_第1页.png");
        var entry = new HomeworkExportEntry(
            HomeworkExportEntryKind.ImageCopy, f.Page1.Id, f.S1.Id, f.Png1, 1, outside);
        var plan = new HomeworkExportPlan([entry], [], [], [], null, 1, 1);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive, OverwriteExisting: true);

        var error = Assert.Throws<HomeworkException>(() => HomeworkExporter.Execute(f.Batch, options, plan));

        Assert.Contains("不在导出文件夹", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(f.Root, "外部")));
        Assert.False(Directory.Exists(f.OutputDir));
        Assert.Empty(FilesUnder(f.Root, "*.tmp-*"));
    }

    [Fact]
    public void NothingToWrite_CreatesNoOutputDirectory()
    {
        using var f = new HomeworkExportFixture();
        var plan = f.Plan(HomeworkExportMode.MarksOnly);
        Assert.Empty(plan.Entries);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.MarksOnly);

        var result = HomeworkExporter.Execute(f.Batch, options, plan);

        Assert.Equal(0, result.FilesWritten);
        Assert.False(Directory.Exists(f.OutputDir));
    }

    [Fact]
    public void SameOutputDirectoryAlreadyInTransaction_IsRejected()
    {
        using var f = new HomeworkExportFixture();
        var journal = Journal(f);
        var plan = f.Plan(HomeworkExportMode.RenameArchive);
        var options = new HomeworkExportOptions(f.OutputDir, HomeworkExportMode.RenameArchive);

        using (OutputTransaction.BeginDirectory(f.OutputDir, Options(journal)))
        {
            var error = Assert.Throws<HomeworkException>(() => HomeworkExporter.ExecuteForTest(
                f.Batch, options, plan, transactionOptions: Options(journal)));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(f.OutputDir));
        }

        // 前一个事务结束后同一目标可以正常导出。
        HomeworkExporter.ExecuteForTest(f.Batch, options, plan, transactionOptions: Options(journal));
        foreach (var entry in plan.Entries) Assert.True(File.Exists(entry.TargetPath));
        AssertNoStagingLeftovers(f);
        AssertNoActiveJournalEntries(journal);
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class DiskProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }
}
