using System;
using TeachCraft.IO;

namespace SeatGrid.Core.Export;

/// <summary>
/// 单文件导出的事务外壳：成品先写进目标同目录的暂存区，全部成功后再原子替换目标。
///
/// <para>写入中途的任何异常都不会在目标位置留下半截文件，也不会破坏原有文件：
/// 未提交的事务在 <c>Dispose</c> 时回滚并清掉暂存区；进程被杀留下的暂存区由
/// TeachCraft.IO 的启动恢复（<c>OutputRecoveryStore</c>）处理。</para>
///
/// <para>事务层异常一律翻译成带 <c>UserFacingMessage</c> 的 <see cref="SeatGridException"/>：
/// 路径撞上导入名单、同一目标已有导出在进行、回滚没做干净各给一句人话，其余给一句不带原文的固定话术。
/// 不把 <c>ex.Message</c> 抄进新异常：本仓库禁止把异常原文抛给教师（UserFacingErrorTextTests）。</para>
///
/// <para><b>发布成功、只是暂存区没清干净不算失败</b>：成品已经完整就位，报成「导出失败」会让老师
/// 以为没导出而重试、白白覆盖一遍。遗留暂存区交给启动恢复，同一目标的下一次导出会顺手清掉。</para>
/// </summary>
internal static class AtomicExport
{
    public static void Write(
        string outputPath,
        string? protectedSource,
        Action<string> write,
        OutputTransactionOptions? options = null) =>
        Write<object?>(outputPath, protectedSource, staged =>
        {
            write(staged);
            return null;
        }, options);

    public static T Write<T>(
        string outputPath,
        string? protectedSource,
        Func<string, T> write,
        OutputTransactionOptions? options = null)
    {
        var sources = string.IsNullOrWhiteSpace(protectedSource) ? null : new[] { protectedSource };

        OutputTransaction transaction;
        try
        {
            // 事务层自己的来源保护：会解析符号链接，比 SeatGridExportGuard 的字符串比对更严。
            // 放在 Begin 之前单独跑，是为了不往调用方传进来的 options 里塞来源——
            // OutputTransactionOptions 是 init-only 的，合并就得逐属性复制，事务层加字段时会漏。
            OutputPathGuard.EnsureNotOverwritingSources(
                outputPath,
                sources,
                OutputTargetKind.File,
                OutputDirectoryMode.Merge,
                "已导入的名单文件");

            transaction = OutputTransaction.BeginFile(outputPath, options);
        }
        catch (OutputTransactionException ex)
        {
            throw Translate(outputPath, ex);
        }

        using (transaction)
        {
            // 写入中途抛错：using 结束时回滚并清掉暂存区，目标一个字节都不动。
            var result = write(transaction.StagedPath);

            try
            {
                transaction.Commit();
            }
            catch (OutputTransactionException ex)
            {
                // 发布其实已经完成、只是暂存区没清干净（杀软 / 索引服务短暂占用）：
                // 成品是对的，不能报成导出失败。
                if (transaction.Phase != OutputTransactionPhase.Committed) throw Translate(outputPath, ex);
            }

            return result;
        }
    }

    /// <summary>
    /// 事务层异常 → 归位的业务异常（界面按 <c>UserFacingMessage</c> 原样透传）。
    /// 回滚没做干净时只说「哪个文件要核对」，不把内层异常原文带给老师。
    /// </summary>
    private static SeatGridException Translate(string outputPath, OutputTransactionException ex) => ex switch
    {
        OutputPathConflictException => new SeatGridException(
            "导出路径不能覆盖已导入的名单文件，请换一个文件名。", ex),
        OutputTransactionBusyException => new SeatGridException(
            "这个导出目标正在进行另一次导出，请等它结束后再试。", ex),
        _ when ex.RollbackErrors.Count > 0 => new SeatGridException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{outputPath}」后再试。", ex),
        _ => new SeatGridException(
            "导出没有完成，目标位置的文件保持原样，请重试。", ex),
    };
}
