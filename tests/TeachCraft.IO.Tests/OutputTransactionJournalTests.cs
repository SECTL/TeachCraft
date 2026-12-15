namespace TeachCraft.IO.Tests;

public sealed class OutputTransactionJournalTests : TransactionTestBase
{
    [Fact]
    public void Entry_RoundTrips()
    {
        var journal = new OutputTransactionJournal(JournalDirectory);
        var now = DateTimeOffset.UtcNow;
        var entry = new OutputTransactionJournalEntry(
            "0123456789abcdef0123456789abcdef",
            Path.Combine(Root, "out.xlsx"),
            Path.Combine(Root, ".tc-txn-abcdefabcdef"),
            OutputTargetKind.File,
            OutputDirectoryMode.Merge,
            OutputTransactionPhase.Staging,
            now,
            now);

        journal.WriteEntry(entry);
        var read = journal.TryReadEntry(entry.TargetPath);

        Assert.Equal(entry, read);
    }

    [Fact]
    public void RemoveEntry_DropsTheRecord()
    {
        var journal = new OutputTransactionJournal(JournalDirectory);
        var target = Path.Combine(Root, "out.xlsx");
        var now = DateTimeOffset.UtcNow;
        journal.WriteEntry(new OutputTransactionJournalEntry(
            "id", target, Path.Combine(Root, ".tc-txn-x"),
            OutputTargetKind.File, OutputDirectoryMode.Merge,
            OutputTransactionPhase.Staging, now, now));

        journal.RemoveEntry(target);

        Assert.Null(journal.TryReadEntry(target));
    }

    [Fact]
    public void Scan_SeparatesReadableAndUnreadableRecords()
    {
        var journal = new OutputTransactionJournal(JournalDirectory);
        var now = DateTimeOffset.UtcNow;
        journal.WriteEntry(new OutputTransactionJournalEntry(
            "id", Path.Combine(Root, "out.xlsx"), Path.Combine(Root, ".tc-txn-x"),
            OutputTargetKind.File, OutputDirectoryMode.Merge,
            OutputTransactionPhase.Staging, now, now));

        var active = Path.Combine(JournalDirectory, OutputTransactionPaths.ActiveFolder);
        File.WriteAllText(Path.Combine(active, "broken.json"), "not json");

        var scan = journal.Scan();

        Assert.Single(scan.Entries);
        Assert.Single(scan.UnreadableFiles);
    }

    [Fact]
    public void LogLinesCarryIdPhaseAndTarget()
    {
        var journal = new OutputTransactionJournal(JournalDirectory);
        var target = Path.Combine(Root, "out.xlsx");

        journal.TryAppendLog("abc123", target, OutputTransactionPhase.Committed, "完成");

        var log = File.ReadAllText(journal.LogPath);
        Assert.Contains("txn=abc123", log);
        Assert.Contains("phase=Committed", log);
        Assert.Contains("target=" + target, log);
    }

    [Fact]
    public void JournalFailure_StopsPublishBeforeAnythingIsReplaced()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "old");

        var fileSystem = new FaultInjectingOutputFileSystem();
        // 事务日志写不进去时绝不能开始发布：否则崩溃后没人知道该怎么恢复。
        fileSystem.FailOn("MoveFile", pathContains: "active", occurrence: 2);

        using (var transaction = OutputTransaction.BeginFile(target, Options(fileSystem)))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            Assert.Throws<IOException>(() => transaction.Commit());
        }

        Assert.Equal("old", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
    }
}
