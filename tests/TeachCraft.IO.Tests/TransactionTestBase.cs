using System.Text;

namespace TeachCraft.IO.Tests;

/// <summary>每个测试一个独立临时根目录：输出、暂存区、事务日志都落在里面。</summary>
public abstract class TransactionTestBase : IDisposable
{
    protected TransactionTestBase()
    {
        Root = Path.Combine(Path.GetTempPath(), "teachcraft-io-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    protected string Root { get; }

    protected string JournalDirectory => Path.Combine(Root, "journal");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (Exception)
        {
            // 测试清理失败不影响结论。
        }
    }

    protected OutputTransactionOptions Options(
        IOutputFileSystem? fileSystem = null,
        OutputTargetKind? kind = null,
        OutputDirectoryMode mode = OutputDirectoryMode.Auto,
        bool allowOverwrite = true,
        bool allowEmptyFiles = false,
        IReadOnlyCollection<string>? sources = null) => new()
    {
        JournalDirectory = JournalDirectory,
        FileSystem = fileSystem,
        Kind = kind,
        DirectoryMode = mode,
        AllowOverwrite = allowOverwrite,
        AllowEmptyFiles = allowEmptyFiles,
        ProtectedSources = sources,
    };

    protected static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>输出目录里不能留下暂存目录或临时文件。</summary>
    protected void AssertNoStagingLeftovers(string directory)
    {
        Assert.Empty(Directory.GetDirectories(directory, OutputTransactionPaths.StagingPrefix + "*"));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp-*"));
    }
}
