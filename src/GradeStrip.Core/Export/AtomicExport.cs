using TeachCraft.IO;

namespace GradeStrip.Core.Export;

/// <summary>
/// 单文件导出的事务外壳：成品先写进目标同目录的暂存区，全部成功后再原子替换目标。
///
/// <para>写入中途的任何异常都不会在目标位置留下半截文件，也不会破坏原有文件：
/// 未提交的事务在 <c>Dispose</c> 时回滚并清掉暂存区；进程被杀留下的暂存区由
/// TeachCraft.IO 的启动恢复（<c>OutputRecoveryStore</c>）处理。</para>
///
/// <para>只翻译两类事务异常（路径撞上导入源、同一目标已有导出在进行），换成 App 层会原样透传的
/// <see cref="InvalidOperationException"/> 业务话术；其余事务异常原样上抛，交给 ErrorText 统一兜底。
/// 不把 <c>ex.Message</c> 抄进新异常：本仓库禁止把异常原文抛给教师（UserFacingErrorTextTests）。</para>
/// </summary>
internal static class AtomicExport
{
    public static T Write<T>(
        string outputPath,
        IReadOnlyCollection<string>? protectedSources,
        string? protectedSourceDescription,
        Func<string, T> write,
        OutputTransactionOptions? options = null)
    {
        try
        {
            // 事务层自己的来源保护：会解析符号链接，比 Export 里的字符串比对更严。
            // 放在 Begin 之前单独跑，是为了不往调用方传进来的 options 里塞来源——
            // OutputTransactionOptions 是 init-only 的，合并就得逐属性复制，事务层加字段时会漏。
            OutputPathGuard.EnsureNotOverwritingSources(
                outputPath,
                protectedSources,
                OutputTargetKind.File,
                OutputDirectoryMode.Merge,
                protectedSourceDescription);

            using var transaction = OutputTransaction.BeginFile(outputPath, options);
            var result = write(transaction.StagedPath);
            transaction.Commit();
            return result;
        }
        catch (OutputPathConflictException ex)
        {
            throw new InvalidOperationException(
                "输出路径不能覆盖已导入的成绩总表或分析报表，请换一个文件名。", ex);
        }
        catch (OutputTransactionBusyException ex)
        {
            throw new InvalidOperationException(
                "这个导出目标正在进行另一次导出，请等它结束后再试。", ex);
        }
    }
}
