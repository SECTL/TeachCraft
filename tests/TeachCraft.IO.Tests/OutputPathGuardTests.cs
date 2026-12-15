namespace TeachCraft.IO.Tests;

public sealed class OutputPathGuardTests : TransactionTestBase
{
    [Fact]
    public void Normalize_TurnsRelativePathIntoAbsolute()
    {
        var expected = Path.Combine(Directory.GetCurrentDirectory(), "b.txt");
        Assert.Equal(expected, OutputPathGuard.Normalize("a/../b.txt"));
    }

    [Fact]
    public void Normalize_TrimsTrailingSeparators()
    {
        var directory = Path.Combine(Root, "out");
        Directory.CreateDirectory(directory);

        Assert.Equal(directory, OutputPathGuard.Normalize(directory + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Normalize_RejectsBlankPath()
    {
        Assert.Throws<ArgumentException>(() => OutputPathGuard.Normalize("   "));
    }

    [Fact]
    public void AreSamePath_IgnoresCase()
    {
        var lower = Path.Combine(Root, "out.xlsx");
        var upper = Path.Combine(Root, "OUT.XLSX");
        Assert.True(OutputPathGuard.AreSamePath(lower, upper));
    }

    [Fact]
    public void AreSamePath_ResolvesDotSegments()
    {
        var direct = Path.Combine(Root, "sub", "out.xlsx");
        var indirect = Path.Combine(Root, "sub", "..", "sub", ".", "out.xlsx");
        Assert.True(OutputPathGuard.AreSamePath(direct, indirect));
    }

    [Fact]
    public void AreSamePath_DifferentFilesAreNotSame()
    {
        Assert.False(OutputPathGuard.AreSamePath(
            Path.Combine(Root, "a.xlsx"), Path.Combine(Root, "b.xlsx")));
    }

    [Fact]
    public void AreSamePath_FollowsSymbolicLinks()
    {
        var real = Path.Combine(Root, "real.xlsx");
        var link = Path.Combine(Root, "link.xlsx");
        File.WriteAllText(real, "x");

        var resolver = new FakeLinkResolver((link, real));
        Assert.True(OutputPathGuard.AreSamePath(link, real, resolver));
        Assert.False(OutputPathGuard.AreSamePath(link, real));
    }

    [Fact]
    public void AreSamePath_ResolvesSymlinkedParentOfMissingFile()
    {
        var realDirectory = Path.Combine(Root, "real");
        var linkDirectory = Path.Combine(Root, "link");
        Directory.CreateDirectory(realDirectory);

        var resolver = new FakeLinkResolver((linkDirectory, realDirectory));
        Assert.True(OutputPathGuard.AreSamePath(
            Path.Combine(linkDirectory, "new.xlsx"),
            Path.Combine(realDirectory, "new.xlsx"),
            resolver));
    }

    [Fact]
    public void IsInside_RespectsDirectoryBoundary()
    {
        var parent = Path.Combine(Root, "out");
        Assert.True(OutputPathGuard.IsInside(Path.Combine(parent, "a.xlsx"), parent));
        Assert.False(OutputPathGuard.IsInside(Path.Combine(Root, "output", "a.xlsx"), parent));
        Assert.False(OutputPathGuard.IsInside(Path.Combine(Root, "out2", "a.xlsx"), parent));
    }

    [Fact]
    public void IsInside_SamePathIsNotInside()
    {
        var directory = Path.Combine(Root, "out");
        Assert.False(OutputPathGuard.IsInside(directory, directory));
        Assert.True(OutputPathGuard.IsSameOrInside(directory, directory));
    }

    [Fact]
    public void EnsureNotOverwritingSources_RejectsSameFileRegardlessOfCase()
    {
        var source = Path.Combine(Root, "成绩总表.xlsx");
        File.WriteAllText(source, "src");

        var ex = Assert.Throws<OutputPathConflictException>(() =>
            OutputPathGuard.EnsureNotOverwritingSources(
                Path.Combine(Root, "成绩总表.XLSX"),
                [source],
                sourceDescription: "导入的成绩总表"));

        Assert.Contains("导入的成绩总表", ex.Message);
    }

    [Fact]
    public void EnsureNotOverwritingSources_AllowsDifferentFileInSameFolder()
    {
        var source = Path.Combine(Root, "成绩总表.xlsx");
        OutputPathGuard.EnsureNotOverwritingSources(Path.Combine(Root, "成绩条.xlsx"), [source]);
    }

    [Fact]
    public void EnsureNotOverwritingSources_DirectoryReplaceRejectsSourceInside()
    {
        var outputDirectory = Path.Combine(Root, "归档");
        var source = Path.Combine(outputDirectory, "张三.pdf");

        Assert.Throws<OutputPathConflictException>(() =>
            OutputPathGuard.EnsureNotOverwritingSources(
                outputDirectory, [source], OutputTargetKind.Directory, OutputDirectoryMode.Replace));
    }

    [Fact]
    public void EnsureNotOverwritingSources_DirectoryMergeLeavesPerFileCheckToTransaction()
    {
        var outputDirectory = Path.Combine(Root, "归档");
        var source = Path.Combine(outputDirectory, "张三.pdf");

        OutputPathGuard.EnsureNotOverwritingSources(
            outputDirectory, [source], OutputTargetKind.Directory, OutputDirectoryMode.Merge);
    }

    [Fact]
    public void EnsureNotOverwritingSources_IgnoresBlankSources()
    {
        OutputPathGuard.EnsureNotOverwritingSources(Path.Combine(Root, "a.xlsx"), ["", "   "]);
        OutputPathGuard.EnsureNotOverwritingSources(Path.Combine(Root, "a.xlsx"), null);
    }

    [Fact]
    public void RealSymbolicLink_IsResolvedWhenThePlatformAllows()
    {
        var real = Path.Combine(Root, "real.xlsx");
        var link = Path.Combine(Root, "link.xlsx");
        File.WriteAllText(real, "x");

        try
        {
            File.CreateSymbolicLink(link, real);
        }
        catch (Exception)
        {
            // 没有创建符号链接的权限（未开开发者模式 / 非管理员）：这条只能跳过。
            return;
        }

        Assert.True(OutputPathGuard.AreSamePath(link, real));
    }

    private sealed class FakeLinkResolver(params (string Link, string Target)[] links) : IPathLinkResolver
    {
        private readonly Dictionary<string, string> _links = links.ToDictionary(
            l => OutputPathGuard.Normalize(l.Link),
            l => l.Target,
            StringComparer.OrdinalIgnoreCase);

        public string? ResolveLinkTarget(string path) =>
            _links.TryGetValue(OutputPathGuard.Normalize(path), out var target) ? target : null;
    }
}
