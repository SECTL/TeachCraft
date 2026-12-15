using System;
using System.Collections.Generic;
using System.Linq;
using TeachCraft.IO;

namespace GradeWeave.Core.Export;

/// <summary>
/// 织序成品输出的统一落盘入口：先写同目录暂存区，完整成功后再一次性发布。
/// <para>
/// 任何失败都不会留下半截成品，也不会改动原有文件；进程中途被杀留下的暂存区由启动恢复处理。
/// 事务层抛出的异常在这里翻译成 <see cref="GradeWeaveException"/>（导出器外层的兜底 catch 会原样放行它），
/// 其余异常保持原样，「文件被占用」这类提示因此不变。
/// </para>
/// </summary>
internal static class WeaveOutput
{
    /// <summary>
    /// 把成品写进 <paramref name="targetPath"/>。<paramref name="write"/> 拿到的是暂存路径，
    /// 写入必须完整结束事务才会发布；抛异常即整体回滚，目标一个字节都不会动。
    /// </summary>
    public static void Write(
        string targetPath,
        IEnumerable<string?>? protectedSources,
        string? sourceDescription,
        Action<string> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        var sources = protectedSources?
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Select(source => source!)
            .ToList();
        if (sources is { Count: 0 }) sources = null;

        OutputTransaction transaction;
        try
        {
            transaction = OutputTransaction.BeginFile(targetPath, new OutputTransactionOptions
            {
                AllowOverwrite = true,
                ProtectedSources = sources,
                ProtectedSourceDescription = sourceDescription,
            });
        }
        catch (OutputTransactionException ex)
        {
            throw Translate(ex, sourceDescription);
        }

        using (transaction)
        {
            try
            {
                write(transaction.StagedPath);
                transaction.Commit();
            }
            catch (OutputTransactionException ex)
            {
                // 发布其实已经完成、只是暂存区没清干净：成品是对的，不能报成导出失败，遗留物交给启动恢复。
                if (transaction.Phase == OutputTransactionPhase.Committed) return;

                throw Translate(ex, sourceDescription);
            }
        }
    }

    private static GradeWeaveException Translate(OutputTransactionException ex, string? sourceDescription) => ex switch
    {
        OutputPathConflictException => new GradeWeaveException(
            $"导出路径不能覆盖{sourceDescription ?? "导入的文件"}，请另选保存位置。", ex),
        OutputTransactionBusyException => new GradeWeaveException(
            "这个位置正在进行另一次导出，请等它结束后再试。", ex),
        _ when ex.RollbackErrors.Count > 0 => new GradeWeaveException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{ex.StagingPath}」后再试。", ex),
        _ => new GradeWeaveException("导出没有完成，原有文件未被改动，请重试。", ex),
    };
}
