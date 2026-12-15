namespace TeachCraft.IO.Tests;

public sealed class OutputRecoveryTests : TransactionTestBase
{
    [Fact]
    public void AbandonBeforeCommit_RecoveryClearsStaging_AndTargetStaysUntouched()
    {
        var target = Path.Combine(Root, "out.xlsx");
        var transaction = OutputTransaction.BeginFile(target, Options());
        transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
        var staging = transaction.StagingDirectory;
        transaction.Abandon();

        Assert.True(Directory.Exists(staging));

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.CleanedStaging, report.Items[0].Action);
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(target));
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void CrashDuringMergePublish_RecoveryRollsBackByPublishLog()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "1-张三.pdf"), "old");

        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn("MoveFile", pathContains: "2-李四", occurrence: 1);

        var transaction = OutputTransaction.BeginDirectory(target, Options(fileSystem));
        transaction.WriteTemp("1-张三.pdf", Bytes("new"));
        transaction.WriteTemp("2-李四.pdf", Bytes("new2"));

        Assert.Throws<SimulatedCrashException>(() => transaction.Commit());

        // 进程「死」了：暂存区与事务记录都还在。
        Assert.True(Directory.Exists(transaction.StagingDirectory));

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.RestoredOldTarget, report.Items[0].Action);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "1-张三.pdf")));
        Assert.False(File.Exists(Path.Combine(target, "2-李四.pdf")));
        Assert.False(Directory.Exists(transaction.StagingDirectory));
    }

    [Fact]
    public void CrashBeforeAnyFileIsPublished_RecoveryJustCleansStaging()
    {
        var target = Path.Combine(Root, "归档");

        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn("MoveFile", pathContains: "1-张三", occurrence: 1);

        var transaction = OutputTransaction.BeginDirectory(
            target, Options(fileSystem, mode: OutputDirectoryMode.Merge));
        transaction.WriteTemp("1-张三.pdf", Bytes("new"));
        Assert.Throws<SimulatedCrashException>(() => transaction.Commit());

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.CleanedStaging, report.Items[0].Action);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void BackupExistsButTargetMissing_RecoveryRestoresOldFile()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "old");

        var staging = OutputTransactionPaths.StagingDirectory(target);
        Directory.CreateDirectory(Path.Combine(staging, OutputTransactionPaths.StageFolder));
        Directory.CreateDirectory(Path.Combine(staging, OutputTransactionPaths.BackupFolder));
        File.WriteAllText(Path.Combine(staging, OutputTransactionPaths.BackupFolder, "out.xlsx"), "old");
        File.WriteAllText(Path.Combine(staging, OutputTransactionPaths.StageFolder, "out.xlsx"), "new");
        File.Delete(target);

        var now = DateTimeOffset.UtcNow;
        new OutputTransactionJournal(JournalDirectory).WriteEntry(new OutputTransactionJournalEntry(
            "0123456789abcdef0123456789abcdef",
            target,
            staging,
            OutputTargetKind.File,
            OutputDirectoryMode.Merge,
            OutputTransactionPhase.Publishing,
            now,
            now));

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.RestoredOldTarget, report.Items[0].Action);
        Assert.Equal("old", File.ReadAllText(target));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void BackupAndTargetBothExist_RecoveryOnlyDropsTheBackup()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "new");

        var staging = OutputTransactionPaths.StagingDirectory(target);
        Directory.CreateDirectory(Path.Combine(staging, OutputTransactionPaths.BackupFolder));
        File.WriteAllText(Path.Combine(staging, OutputTransactionPaths.BackupFolder, "out.xlsx"), "old");

        var now = DateTimeOffset.UtcNow;
        new OutputTransactionJournal(JournalDirectory).WriteEntry(new OutputTransactionJournalEntry(
            "0123456789abcdef0123456789abcdef",
            target,
            staging,
            OutputTargetKind.File,
            OutputDirectoryMode.Merge,
            OutputTransactionPhase.Publishing,
            now,
            now));

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Equal(OutputRecoveryAction.CleanedBackup, report.Items[0].Action);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void LiveTransaction_IsSkipped()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using var transaction = OutputTransaction.BeginFile(target, Options());
        transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.InProgress, report.Items[0].Action);
        Assert.True(Directory.Exists(transaction.StagingDirectory));

        transaction.Commit();
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void UnreadableJournalEntry_IsReportedAndNothingIsDeleted()
    {
        var activeDirectory = Path.Combine(JournalDirectory, OutputTransactionPaths.ActiveFolder);
        Directory.CreateDirectory(activeDirectory);
        var entryPath = Path.Combine(activeDirectory, "abc.json");
        File.WriteAllText(entryPath, "{ 这不是 JSON");

        var report = new OutputRecoveryStore(JournalDirectory).Recover();

        Assert.Contains(report.Items, i => i.Action == OutputRecoveryAction.Unreadable);
        Assert.True(report.NeedsAttention);
        Assert.True(File.Exists(entryPath));
    }

    [Fact]
    public void RecoveryWritesReadableDiagnostics()
    {
        var target = Path.Combine(Root, "out.xlsx");
        var transaction = OutputTransaction.BeginFile(target, Options());
        transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
        transaction.Abandon();

        new OutputRecoveryStore(JournalDirectory).Recover();

        var reportPath = Path.Combine(JournalDirectory, OutputTransactionPaths.RecoveryReportFileName);
        Assert.True(File.Exists(reportPath));

        var text = File.ReadAllText(reportPath);
        Assert.Contains(target, text);
        Assert.Contains("CleanedStaging", text);
    }

    [Fact]
    public void CentralJournalRecordsNoStudentNamesOrContent()
    {
        var target = Path.Combine(Root, "归档");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options()))
        {
            transaction.WriteTemp("张三-作业.pdf", Bytes("姓名 张三 成绩 98 分"));
            transaction.Commit();
        }

        var journalFiles = Directory.GetFiles(JournalDirectory, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(journalFiles);

        foreach (var file in journalFiles)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("张三", text);
            Assert.DoesNotContain("成绩", text);
            Assert.DoesNotContain("98 分", text);
        }
    }

    [Fact]
    public void StaleStagingFromCrashedTransaction_IsRecoveredOnNextBegin()
    {
        var target = Path.Combine(Root, "out.xlsx");

        var crashed = OutputTransaction.BeginFile(target, Options());
        crashed.WriteTemp(Path.GetFileName(target), Bytes("old-attempt"));
        crashed.Abandon();

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            transaction.Commit();
        }

        Assert.Equal("new", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void UnregisteredStagingDirectory_IsRefusedInsteadOfDeleted()
    {
        var target = Path.Combine(Root, "out.xlsx");
        var staging = OutputTransactionPaths.StagingDirectory(target);
        Directory.CreateDirectory(Path.Combine(staging, OutputTransactionPaths.BackupFolder));
        var backup = Path.Combine(staging, OutputTransactionPaths.BackupFolder, "out.xlsx");
        File.WriteAllText(backup, "precious");

        Assert.Throws<OutputTransactionException>(() => OutputTransaction.BeginFile(target, Options()));

        // 判断不了就一个字节都不能删。
        Assert.True(File.Exists(backup));
    }
}
