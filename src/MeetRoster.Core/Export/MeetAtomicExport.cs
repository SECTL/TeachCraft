using MeetRoster.Core.Models;
using TeachCraft.IO;

namespace MeetRoster.Core.Export;

/// <summary>
/// 竞名单文件导出的事务外壳：成品先写进目标同目录的暂存区，完整成功后再原子替换目标。
///
/// <para>写入中途的任何异常都不会在目标位置留下半截文件，也不会破坏原有文件：
/// 未提交的事务在 <c>Dispose</c> 时回滚并清掉暂存区；进程被杀留下的暂存区由
/// TeachCraft.IO 的启动恢复（<c>OutputRecoveryStore</c>）处理。</para>
///
/// <para>事务层的异常统一翻译成 <see cref="InvalidOperationException"/>（原因原样带过去）：
/// 界面走 <c>ErrorText.Describe</c>，中文的 <c>InvalidOperationException</c> 会原样透传，
/// 直接抛 <c>OutputTransactionException</c> 只会得到一句笼统的「请检查文件后重试」。</para>
/// </summary>
internal static class MeetAtomicExport
{
    /// <summary>
    /// 把成品写进 <paramref name="outputPath"/>。<paramref name="write"/> 拿到的是暂存路径，
    /// 写入必须完整结束事务才会发布；抛异常即整体回滚，目标一个字节都不会动。
    /// </summary>
    public static void Write(
        string outputPath,
        IEnumerable<string>? protectedSources,
        string sourceDescription,
        Action<string> write,
        OutputTransactionOptions? transactionOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);

        OutputTransaction transaction;
        try
        {
            transaction = OutputTransaction.BeginFile(
                outputPath, BuildOptions(protectedSources, sourceDescription, transactionOptions));
        }
        catch (OutputTransactionException ex)
        {
            throw Translate(ex);
        }

        using (transaction)
        {
            try
            {
                write(transaction.StagedPath);
                // 取消发生在发布途中时同样整体回滚：目标要么是完整的旧文件，要么是完整的新文件。
                transaction.Commit(cancellationToken);
            }
            catch (OutputTransactionException ex)
            {
                // 发布其实已经完成、只是暂存区没清干净：成品是对的，不能报成导出失败，遗留物交给启动恢复。
                if (transaction.Phase != OutputTransactionPhase.Committed) throw Translate(ex);
            }
        }
    }

    /// <summary>工程里所有导入来源（秩序册 / 赛程工作簿 + 逐班原始报名表）。</summary>
    public static IReadOnlyList<string> ProjectSources(MeetProject project)
    {
        var sources = new List<string>();
        if (!string.IsNullOrWhiteSpace(project.SourcePath)) sources.Add(project.SourcePath);
        sources.AddRange(project.Classes
            .Select(c => c.SourcePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!));
        return sources;
    }

    /// <summary>
    /// 事务层异常 → 竞名的 <see cref="InvalidOperationException"/>（界面按中文原样透传）。
    /// 回滚没做干净时只说「去哪里看」，不把内层异常原文带给老师。
    /// </summary>
    public static InvalidOperationException Translate(OutputTransactionException ex) => ex switch
    {
        _ when ex.RollbackErrors.Count > 0 => new InvalidOperationException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{ex.StagingPath}」后再试。", ex),
        _ => new InvalidOperationException(ex.Message, ex),
    };

    private static OutputTransactionOptions BuildOptions(
        IEnumerable<string>? protectedSources,
        string sourceDescription,
        OutputTransactionOptions? options)
    {
        var sources = protectedSources?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new OutputTransactionOptions
        {
            Kind = OutputTargetKind.File,
            AllowOverwrite = options?.AllowOverwrite ?? true,
            AllowEmptyFiles = options?.AllowEmptyFiles ?? false,
            // 事务层自己的来源保护：会解析符号链接，比 MeetExportSourceGuard 的字符串比对更严。
            ProtectedSources = sources is { Length: > 0 } ? sources : null,
            ProtectedSourceDescription = sourceDescription,
            FileSystem = options?.FileSystem,
            JournalDirectory = options?.JournalDirectory,
            TimeProvider = options?.TimeProvider,
        };
    }
}
