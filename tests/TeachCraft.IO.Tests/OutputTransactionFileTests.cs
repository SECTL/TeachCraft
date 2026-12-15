namespace TeachCraft.IO.Tests;

public sealed class OutputTransactionFileTests : TransactionTestBase
{
    [Fact]
    public void Commit_PublishesFile_AndLeavesNoStaging()
    {
        var target = Path.Combine(Root, "成绩条.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("hello"));
            Assert.False(File.Exists(target));
            transaction.Commit();
        }

        Assert.Equal("hello", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
        var active = Path.Combine(JournalDirectory, OutputTransactionPaths.ActiveFolder);
        if (Directory.Exists(active)) Assert.Empty(Directory.GetFiles(active, "*.json"));
    }

    [Fact]
    public void Commit_OverwritesExistingFile()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "old");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            transaction.Commit();
        }

        Assert.Equal("new", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void FailedPublish_KeepsOldFileBytes()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "old-bytes");

        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn("MoveFile", pathContains: Path.GetFileName(target), occurrence: 1,
            error: new IOException("目标文件被占用。"));

        using (var transaction = OutputTransaction.BeginFile(target, Options(fileSystem)))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new-bytes"));
            Assert.Throws<IOException>(() => transaction.Commit());
        }

        Assert.Equal("old-bytes", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void TargetLockedByAnotherProgram_LeavesOldFileUntouched()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "old-bytes");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new-bytes"));

            using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => transaction.Commit());
            }
        }

        Assert.Equal("old-bytes", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Rollback_LeavesNothingBehind()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            transaction.Rollback();
        }

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void DisposeWithoutCommit_RollsBack()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Cancellation_PublishesNothing()
    {
        var target = Path.Combine(Root, "out.xlsx");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            Assert.Throws<OperationCanceledException>(() => transaction.Commit(cts.Token));
        }

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Commit_RejectsEmptyStagedFile()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), Array.Empty<byte>());
            Assert.Throws<OutputTransactionException>(() => transaction.Commit());
        }

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Commit_AllowsEmptyFileWhenExplicitlyPermitted()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options(allowEmptyFiles: true)))
        {
            transaction.WriteTemp(Path.GetFileName(target), Array.Empty<byte>());
            transaction.Commit();
        }

        Assert.True(File.Exists(target));
    }

    [Fact]
    public void Commit_RejectsWriterStreamThatIsStillOpen()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            var stream = transaction.OpenWrite(Path.GetFileName(target));
            stream.Write(Bytes("half"));

            Assert.Throws<OutputTransactionException>(() => transaction.Commit());
            stream.Dispose();
        }

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Commit_FailsWhenOverwriteIsNotAllowed()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "old");

        using (var transaction = OutputTransaction.BeginFile(target, Options(allowOverwrite: false)))
        {
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            Assert.Throws<OutputTransactionException>(() => transaction.Commit());
        }

        Assert.Equal("old", File.ReadAllText(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Begin_FailsOnReadOnlyDisk_AndLeavesNoFolderBehind()
    {
        var target = Path.Combine(Root, "sub", "deep", "out.xlsx");
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn("CreateDirectory", pathContains: "sub", occurrence: 1,
            error: new UnauthorizedAccessException("磁盘只读。"));

        Assert.Throws<UnauthorizedAccessException>(() => OutputTransaction.BeginFile(target, Options(fileSystem)));
        Assert.False(Directory.Exists(Path.Combine(Root, "sub")));
    }

    [Fact]
    public void SecondWriterOnSameTarget_IsRejected()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using var first = OutputTransaction.BeginFile(target, Options());
        first.WriteTemp(Path.GetFileName(target), Bytes("first"));

        var ex = Assert.Throws<OutputTransactionBusyException>(() =>
            OutputTransaction.BeginFile(target, Options()));
        Assert.Equal(OutputPathGuard.Normalize(target), ex.TargetPath);

        // 第二个写入者被拒后，第一个事务不受影响。
        first.Commit();
        Assert.Equal("first", File.ReadAllText(target));
    }

    [Fact]
    public void Begin_RejectsProtectedSource()
    {
        var source = Path.Combine(Root, "成绩总表.xlsx");
        File.WriteAllText(source, "src");

        Assert.Throws<OutputPathConflictException>(() =>
            OutputTransaction.BeginFile(Path.Combine(Root, "成绩总表.XLSX"), Options(sources: [source])));
    }

    [Fact]
    public void Begin_RejectsReservedStagingPrefix()
    {
        var target = Path.Combine(Root, OutputTransactionPaths.StagingPrefix + "abc", "out.xlsx");
        Assert.Throws<OutputTransactionException>(() => OutputTransaction.BeginFile(target, Options()));
    }

    [Fact]
    public void Begin_CreatesMissingParentFolders_AndRollbackRemovesThem()
    {
        var target = Path.Combine(Root, "2026", "秋季", "out.xlsx");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            Assert.True(Directory.Exists(Path.Combine(Root, "2026", "秋季")));
            transaction.WriteTemp(Path.GetFileName(target), Bytes("new"));
            transaction.Rollback();
        }

        Assert.False(Directory.Exists(Path.Combine(Root, "2026")));
    }

    [Fact]
    public void WriteTemp_SupportsTextAndStreams()
    {
        var target = Path.Combine(Root, "out.txt");

        using (var transaction = OutputTransaction.BeginFile(target, Options()))
        {
            transaction.WriteTemp(Path.GetFileName(target), "文本", System.Text.Encoding.UTF8);
            transaction.Commit();
        }

        Assert.Equal("文本", File.ReadAllText(target));

        var second = Path.Combine(Root, "out2.txt");
        using (var transaction = OutputTransaction.BeginFile(second, Options()))
        {
            using var source = new MemoryStream(Bytes("stream"));
            transaction.WriteTemp(Path.GetFileName(second), source);
            transaction.Commit();
        }

        Assert.Equal("stream", File.ReadAllText(second));
    }

    [Fact]
    public void FileTransaction_RejectsSecondRelativePath()
    {
        var target = Path.Combine(Root, "out.xlsx");

        using var transaction = OutputTransaction.BeginFile(target, Options());
        Assert.Throws<OutputTransactionException>(() => transaction.GetStagedPath("另一个.xlsx"));
    }
}
