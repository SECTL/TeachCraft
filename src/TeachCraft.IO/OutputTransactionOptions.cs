namespace TeachCraft.IO;

/// <summary>一次输出事务的选项。</summary>
public sealed class OutputTransactionOptions
{
    /// <summary>目标形态；不填时按磁盘现状与末尾分隔符推断。</summary>
    public OutputTargetKind? Kind { get; init; }

    /// <summary>文件夹事务的发布方式。</summary>
    public OutputDirectoryMode DirectoryMode { get; init; } = OutputDirectoryMode.Auto;

    /// <summary>目标已存在时是否允许覆盖。false 时提交会在验证阶段失败，目标一个字节都不会动。</summary>
    public bool AllowOverwrite { get; init; } = true;

    /// <summary>是否允许发布空文件。默认不允许——空文件几乎总是「写了一半」的信号。</summary>
    public bool AllowEmptyFiles { get; init; }

    /// <summary>本次导出不得覆盖的导入源文件。</summary>
    public IReadOnlyCollection<string>? ProtectedSources { get; init; }

    /// <summary>报错时怎么称呼这些来源（如「导入的成绩总表」）。</summary>
    public string? ProtectedSourceDescription { get; init; }

    /// <summary>文件系统实现；默认真实磁盘。</summary>
    public IOutputFileSystem? FileSystem { get; init; }

    /// <summary>事务日志目录；默认 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。</summary>
    public string? JournalDirectory { get; init; }

    public TimeProvider? TimeProvider { get; init; }
}
