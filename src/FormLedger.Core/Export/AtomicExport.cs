using TeachCraft.IO;

namespace FormLedger.Core.Export;

/// <summary>
/// 制式导出的事务外壳：成品先写进目标同目录的暂存区，全部成功后再原子替换目标。
///
/// <para>写入中途的任何异常都不会在目标位置留下半截文件，也不会破坏原有文件：
/// 未提交的事务在 <c>Dispose</c> 时回滚并清掉暂存区；进程被杀留下的暂存区由
/// TeachCraft.IO 的启动恢复（<c>OutputRecoveryStore</c>）处理。</para>
///
/// <para>事务层的异常统一翻译成制式自己的 <see cref="FormLedgerException"/>：
/// 它带 <c>UserFacingMessage</c>，界面会原样透传；直接抛 <c>OutputTransactionException</c>
/// 只会得到一句笼统的「请检查文件后重试」。其余异常（<c>IOException</c> 等）原样抛出。</para>
/// </summary>
internal static class AtomicExport
{
    /// <summary>报错时怎么称呼导入源（与 <see cref="FormPathGuard"/> 的话术一致）。</summary>
    internal const string ImportedSourceDescription = "导入的名单文件";

    /// <summary>单文件导出：<paramref name="write"/> 拿到暂存路径，写完才原子替换目标。</summary>
    public static T Write<T>(
        string outputPath,
        IEnumerable<string>? protectedSources,
        Func<string, T> write,
        OutputTransactionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(write);

        OutputTransaction transaction;
        try
        {
            // 事务层自己的来源保护：会解析符号链接，比 FormPathGuard 的字符串比对更严。
            // 放在 Begin 之前单独跑，是为了不往调用方传进来的 options 里塞来源——
            // OutputTransactionOptions 是 init-only 的，合并就得逐属性复制，事务层加字段时会漏。
            OutputPathGuard.EnsureNotOverwritingSources(
                outputPath,
                protectedSources,
                OutputTargetKind.File,
                OutputDirectoryMode.Merge,
                ImportedSourceDescription);

            transaction = OutputTransaction.BeginFile(outputPath, options);
        }
        catch (OutputTransactionException ex)
        {
            throw Translate(ex);
        }

        using (transaction)
        {
            var result = write(transaction.StagedPath);
            Commit(transaction);
            return result;
        }
    }

    private static void Commit(OutputTransaction transaction)
    {
        try
        {
            transaction.Commit();
        }
        catch (OutputTransactionException ex)
        {
            // 发布其实已经完成、只是暂存区没清干净：成品是对的，不能报成导出失败，遗留物交给启动恢复。
            if (transaction.Phase == OutputTransactionPhase.Committed) return;

            throw Translate(ex);
        }
    }

    private static FormLedgerException Translate(OutputTransactionException ex) => ex switch
    {
        _ when ex.RollbackErrors.Count > 0 => new FormLedgerException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{ex.StagingPath}」后重试。", ex),
        _ => new FormLedgerException(ex.Message, ex),
    };
}
