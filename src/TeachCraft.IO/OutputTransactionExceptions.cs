namespace TeachCraft.IO;

/// <summary>输出事务失败。导出器可以按需翻译成自己的业务异常。</summary>
public class OutputTransactionException : Exception
{
    public OutputTransactionException(string message) : base(message)
    {
    }

    public OutputTransactionException(string message, Exception? inner) : base(message, inner)
    {
    }

    /// <summary>遗留的暂存目录；需要人工处理时告诉用户去哪里看。</summary>
    public string? StagingPath { get; init; }

    /// <summary>回滚 / 清理时没能完成的步骤（每条是「路径: 原因」）。为空表示已全部回滚干净。</summary>
    public IReadOnlyList<string> RollbackErrors { get; init; } = [];
}

/// <summary>同一个目标已有输出事务在进行，第二个写入者被拒绝。</summary>
public sealed class OutputTransactionBusyException : OutputTransactionException
{
    public OutputTransactionBusyException(string targetPath, string message)
        : base(message) => TargetPath = targetPath;

    public string TargetPath { get; }
}

/// <summary>输出路径会覆盖导入源文件。</summary>
public sealed class OutputPathConflictException : OutputTransactionException
{
    public OutputPathConflictException(string message, string outputPath, string sourcePath)
        : base(message)
    {
        OutputPath = outputPath;
        SourcePath = sourcePath;
    }

    public string OutputPath { get; }

    public string SourcePath { get; }
}

/// <summary>
/// 故障演练用：模拟进程在提交中途被杀。
/// 事务收到它时不做回滚、不清理暂存区，只释放本进程持有的锁（进程退出时系统本来就会收回句柄），
/// 磁盘状态原样留给 <see cref="OutputRecoveryStore"/> 处理。
/// </summary>
public sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException(string message = "模拟进程终止。") : base(message)
    {
    }
}
