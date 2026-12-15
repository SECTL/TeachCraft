using TeachCraft.IO;
using TeachCraft.Shared;

namespace TeachCraft.Core.Tools;

/// <summary>
/// 工具箱落盘的事务外壳：成品先写进目标同目录的暂存区，完整成功后才一次性发布。
///
/// <para>写入中途的任何异常都不会在目标位置留下半截文件，也不会破坏原有文件：
/// 未提交的事务在 <c>Dispose</c> 时回滚并清掉暂存区；进程被杀留下的暂存区由
/// TeachCraft.IO 的启动恢复（<c>OutputRecoveryStore</c>）处理。</para>
///
/// <para>事务层的异常统一翻译成工具箱自己的 <see cref="ToolboxException"/>——App 层只对
/// 业务异常原样透传，直接把 <c>OutputTransactionException</c> 抛上去只会得到一句笼统的提示。
/// 写入器自己抛出的异常（文件损坏、格式不支持等）原样放行，由各工具自己的 catch 翻译。</para>
/// </summary>
internal static class ToolOutputTransaction
{
    /// <summary>
    /// 单文件输出：<paramref name="write"/> 拿到的是暂存路径，写入必须完整结束事务才会发布；
    /// 抛异常即整体回滚，目标位置一个字节都不会动。
    /// </summary>
    public static T WriteFile<T>(
        string outputPath,
        IReadOnlyCollection<string>? protectedSources,
        string? protectedSourceDescription,
        Func<string, T> write,
        OutputTransactionOptions? options = null,
        bool allowOverwrite = true,
        CancellationToken cancellationToken = default) =>
        WriteFile(outputPath, protectedSources, protectedSourceDescription,
            (transaction, _) => write(transaction.StagedPath), options, allowOverwrite, cancellationToken);

    /// <summary>
    /// 单文件输出，<paramref name="write"/> 同时拿到事务本身（需要暂存区里的中间文件目录时用）。
    /// </summary>
    public static T WriteFile<T>(
        string outputPath,
        IReadOnlyCollection<string>? protectedSources,
        string? protectedSourceDescription,
        Func<OutputTransaction, string, T> write,
        OutputTransactionOptions? options = null,
        bool allowOverwrite = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);

        OutputTransaction transaction;
        try
        {
            // 事务层自己的来源保护：会解析符号链接并忽略大小写，比各工具里的字符串比对更严。
            // 放在 Begin 之前单独跑，是为了不往调用方传进来的 options 里塞来源——
            // OutputTransactionOptions 是 init-only 的，合并就得逐属性复制，事务层加字段时会漏。
            OutputPathGuard.EnsureNotOverwritingSources(
                outputPath, protectedSources, OutputTargetKind.File, OutputDirectoryMode.Merge,
                protectedSourceDescription);

            transaction = OutputTransaction.BeginFile(outputPath, ApplyPolicy(options, OutputTargetKind.File, allowOverwrite));
        }
        catch (OutputTransactionException ex)
        {
            throw TranslateBegin(ex);
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            throw new ToolboxException(ErrorText.Describe(ex, "准备输出位置"), ex);
        }

        using (transaction)
        {
            var result = write(transaction, transaction.StagedPath);
            Commit(transaction, cancellationToken);
            return result;
        }
    }

    /// <summary>
    /// 文件夹 / 多文件输出：<paramref name="write"/> 用 <c>GetStagedPath</c> 往暂存区里写，
    /// 整棵树写完才发布；发布失败按发布日志逆序回滚，已有的无关文件原样保留。
    /// </summary>
    public static T WriteDirectory<T>(
        string outputDirectory,
        IReadOnlyCollection<string>? protectedSources,
        string? protectedSourceDescription,
        bool allowOverwrite,
        Func<OutputTransaction, T> write,
        OutputTransactionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);

        OutputTransaction transaction;
        try
        {
            OutputPathGuard.EnsureNotOverwritingSources(
                outputDirectory, protectedSources, OutputTargetKind.Directory, OutputDirectoryMode.Merge,
                protectedSourceDescription);

            transaction = OutputTransaction.BeginDirectory(
                outputDirectory, ApplyPolicy(options, OutputTargetKind.Directory, allowOverwrite));
        }
        catch (OutputTransactionException ex)
        {
            throw TranslateBegin(ex);
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            throw new ToolboxException(ErrorText.Describe(ex, "准备输出位置"), ex);
        }

        using (transaction)
        {
            var result = write(transaction);
            Commit(transaction, cancellationToken);
            return result;
        }
    }

    private static void Commit(OutputTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            transaction.Commit(cancellationToken);
        }
        catch (OutputTransactionException ex)
        {
            // 发布其实已经完成、只是暂存区没清干净：成品是对的，不能报成失败，遗留物交给启动恢复。
            if (transaction.Phase == OutputTransactionPhase.Committed) return;

            throw Translate(ex);
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            // 目标被占用、磁盘写满、没有权限：与「输入文件坏了」无关，不能让工具自己的
            // catch 把这句话翻译成「文件无法读取，请确认文件未损坏」。
            throw new ToolboxException(ErrorText.Describe(ex, "写出文件"), ex);
        }
    }

    /// <summary>
    /// 工具自己的落盘策略（目标形态、是否允许覆盖）优先于调用方传进来的选项。
    /// 调用方传进来的选项只用于测试与故障演练注入文件系统 / 事务日志目录。
    /// </summary>
    private static OutputTransactionOptions? ApplyPolicy(
        OutputTransactionOptions? options, OutputTargetKind kind, bool allowOverwrite)
    {
        if (options is null && allowOverwrite && kind == OutputTargetKind.File) return null;

        return new OutputTransactionOptions
        {
            Kind = kind,
            // 输出文件夹是老师选的，不归本次导出独占：只合并本次写出的文件，
            // 绝不整棵替换（那会把文件夹里其它文件一起换掉）。
            DirectoryMode = kind == OutputTargetKind.Directory ? OutputDirectoryMode.Merge : OutputDirectoryMode.Auto,
            AllowOverwrite = allowOverwrite,
            AllowEmptyFiles = options?.AllowEmptyFiles ?? false,
            FileSystem = options?.FileSystem,
            JournalDirectory = options?.JournalDirectory,
            TimeProvider = options?.TimeProvider,
        };
    }

    private static ToolboxException Translate(OutputTransactionException ex) => ex switch
    {
        _ when ex.RollbackErrors.Count > 0 => new ToolboxException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{ex.StagingPath}」后再试。", ex),
        _ => new ToolboxException(ex.Message, ex),
    };

    /// <summary>
    /// 开始阶段的翻译：事务层把底层异常原文拼进了「输出路径无效：…」，那句原文是系统提示（多半是英文），
    /// 不能给老师看，这里换成自己的一句话。开始阶段带内部异常的只有这一种。
    /// </summary>
    private static ToolboxException TranslateBegin(OutputTransactionException ex) =>
        ex.InnerException is null || ex is OutputPathConflictException or OutputTransactionBusyException
            ? Translate(ex)
            : new ToolboxException("输出路径无效，请换一个位置。", ex);

    private static bool IsDiskFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException;
}
