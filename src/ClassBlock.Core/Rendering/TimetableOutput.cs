using System;
using TeachCraft.IO;

namespace ClassBlock.Core.Rendering;

/// <summary>
/// 课表成品输出的统一落盘入口：先写同目录暂存区，完整成功后再一次性发布。
/// <para>
/// 任何失败都不会留下半截成品，也不会改动原有文件；进程中途被杀留下的暂存区由启动恢复处理。
/// 事务层抛出的异常在这里翻译成 <see cref="ClassBlockException"/>，其余异常（IOException 等）原样抛出，
/// 「文件被占用」这类提示因此保持原样。
/// </para>
/// </summary>
internal static class TimetableOutput
{
    private const string SourceDescription = "已导入的总表文件";

    /// <summary>
    /// 把成品写进 <paramref name="targetPath"/>。<paramref name="write"/> 拿到的是暂存路径，
    /// 写入必须完整结束事务才会发布；抛异常即整体回滚，目标一个字节都不会动。
    /// </summary>
    public static void Write(string targetPath, string? sourcePath, Action<string> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        var sources = string.IsNullOrWhiteSpace(sourcePath) ? null : new[] { sourcePath };

        OutputTransaction transaction;
        try
        {
            transaction = OutputTransaction.BeginFile(targetPath, new OutputTransactionOptions
            {
                AllowOverwrite = true,
                ProtectedSources = sources,
                ProtectedSourceDescription = SourceDescription,
            });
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
                transaction.Commit();
            }
            catch (OutputTransactionException ex)
            {
                // 发布其实已经完成、只是暂存区没清干净：成品是对的，不能报成导出失败，遗留物交给启动恢复。
                if (transaction.Phase == OutputTransactionPhase.Committed) return;

                throw Translate(ex);
            }
        }
    }

    private static ClassBlockException Translate(OutputTransactionException ex) => ex switch
    {
        OutputPathConflictException => new ClassBlockException(
            "导出路径不能覆盖已导入的总表文件，请换一个文件名。", ex),
        OutputTransactionBusyException => new ClassBlockException(
            "这个位置正在进行另一次导出，请等它结束后再试。", ex),
        _ when ex.RollbackErrors.Count > 0 => new ClassBlockException(
            $"导出没有完成，且有文件没能恢复原样，请检查「{ex.StagingPath}」后再试。", ex),
        _ => new ClassBlockException("导出没有完成，原有文件未被改动，请重试。", ex),
    };
}
