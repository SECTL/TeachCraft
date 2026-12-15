namespace TeachCraft.IO.Tests;

public sealed class OutputTransactionDirectoryTests : TransactionTestBase
{
    [Fact]
    public void Commit_PublishesWholeTree_AndNothingIsVisibleBeforeCommit()
    {
        var target = Path.Combine(Root, "归档");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options()))
        {
            transaction.WriteTemp("一班/张三.pdf", Bytes("a"));
            transaction.WriteTemp("一班/李四.pdf", Bytes("b"));
            transaction.WriteTemp("索引.xlsx", Bytes("idx"));

            Assert.False(Directory.Exists(target));
            transaction.Commit();
        }

        Assert.Equal("a", File.ReadAllText(Path.Combine(target, "一班", "张三.pdf")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(target, "一班", "李四.pdf")));
        Assert.Equal("idx", File.ReadAllText(Path.Combine(target, "索引.xlsx")));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void MidPublishFailure_LeavesNoPartialOutput()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "已有.txt"), "keep");
        File.WriteAllText(Path.Combine(target, "1-张三.pdf"), "old");

        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn("MoveFile", pathContains: "2-李四", occurrence: 1);

        using (var transaction = OutputTransaction.BeginDirectory(target, Options(fileSystem)))
        {
            transaction.WriteTemp("1-张三.pdf", Bytes("new"));
            transaction.WriteTemp("2-李四.pdf", Bytes("new2"));
            Assert.Throws<IOException>(() => transaction.Commit());
        }

        // 第一个文件已经发布过，回滚必须把旧内容放回去；第二个文件不能留下任何痕迹。
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "1-张三.pdf")));
        Assert.False(File.Exists(Path.Combine(target, "2-李四.pdf")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "已有.txt")));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Merge_KeepsUnrelatedFiles()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(Path.Combine(target, "其它"));
        File.WriteAllText(Path.Combine(target, "其它", "无关.txt"), "keep");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options()))
        {
            transaction.WriteTemp("一班/张三.pdf", Bytes("a"));
            transaction.Commit();
        }

        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "其它", "无关.txt")));
        Assert.True(File.Exists(Path.Combine(target, "一班", "张三.pdf")));
    }

    [Fact]
    public void MergeIntoMissingDirectory_CreatesItAndRollsBackCleanly()
    {
        var target = Path.Combine(Root, "归档");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options()))
        {
            transaction.WriteTemp("a.txt", Bytes("a"));
            transaction.Rollback();
        }

        Assert.False(Directory.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Replace_SwapsWholeDirectory()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "旧.txt"), "old");

        using (var transaction = OutputTransaction.BeginDirectory(
                   target, Options(mode: OutputDirectoryMode.Replace)))
        {
            transaction.WriteTemp("新.txt", Bytes("new"));
            transaction.Commit();
        }

        Assert.False(File.Exists(Path.Combine(target, "旧.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "新.txt")));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void ReplaceFailure_RestoresOldTree()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "旧.txt"), "old");

        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn("MoveDirectory", pathContains: Path.GetFileName(target), occurrence: 2);

        using (var transaction = OutputTransaction.BeginDirectory(
                   target, Options(fileSystem, mode: OutputDirectoryMode.Replace)))
        {
            transaction.WriteTemp("新.txt", Bytes("new"));
            Assert.Throws<IOException>(() => transaction.Commit());
        }

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "旧.txt")));
        Assert.False(File.Exists(Path.Combine(target, "新.txt")));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Commit_FailsWhenExistingFileAndOverwriteNotAllowed()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "old");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options(allowOverwrite: false)))
        {
            transaction.WriteTemp("a.txt", Bytes("new"));
            Assert.Throws<OutputTransactionException>(() => transaction.Commit());
        }

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Commit_RejectsStagedFileCollidingWithProtectedSource()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(target);
        var source = Path.Combine(target, "张三.pdf");
        File.WriteAllText(source, "src");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options(sources: [source])))
        {
            transaction.WriteTemp("张三.pdf", Bytes("new"));
            Assert.Throws<OutputPathConflictException>(() => transaction.Commit());
        }

        Assert.Equal("src", File.ReadAllText(source));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Commit_RejectsStagedFileCollidingWithExistingFolder()
    {
        var target = Path.Combine(Root, "归档");
        Directory.CreateDirectory(Path.Combine(target, "一班"));

        using (var transaction = OutputTransaction.BeginDirectory(target, Options()))
        {
            transaction.WriteTemp("一班", Bytes("new"));
            Assert.Throws<OutputTransactionException>(() => transaction.Commit());
        }

        Assert.True(Directory.Exists(Path.Combine(target, "一班")));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void StagedPath_CannotEscapeStagingArea()
    {
        var target = Path.Combine(Root, "归档");

        using var transaction = OutputTransaction.BeginDirectory(target, Options());
        Assert.Throws<OutputTransactionException>(() => transaction.GetStagedPath("../escape.txt"));
        Assert.Throws<OutputTransactionException>(() => transaction.GetStagedPath("a/../../escape.txt"));
        Assert.Throws<OutputTransactionException>(() => transaction.GetStagedPath(Path.Combine(Root, "abs.txt")));
        Assert.Throws<OutputTransactionException>(() => transaction.GetStagedPath("   "));
    }

    [Fact]
    public void Commit_FailsWhenNothingWasStaged()
    {
        var target = Path.Combine(Root, "归档");

        using (var transaction = OutputTransaction.BeginDirectory(target, Options()))
            Assert.Throws<OutputTransactionException>(() => transaction.Commit());

        Assert.False(Directory.Exists(target));
        AssertNoStagingLeftovers(Root);
    }

    [Fact]
    public void Begin_RejectsFileTargetForDirectoryTransaction()
    {
        var target = Path.Combine(Root, "out.xlsx");
        File.WriteAllText(target, "x");

        Assert.Throws<OutputTransactionException>(() => OutputTransaction.BeginDirectory(target, Options()));
    }

    [Fact]
    public void Begin_InfersDirectoryFromTrailingSeparator()
    {
        var target = Path.Combine(Root, "归档") + Path.DirectorySeparatorChar;

        using var transaction = OutputTransaction.Begin(target, Options());
        Assert.Equal(OutputTargetKind.Directory, transaction.Kind);
    }
}
