using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using TeachCraft.App.ViewModels;
using TeachCraft.IO;

namespace TeachCraft.App.Output;

/// <summary>
/// 主窗口启动时扫描并处理上次遗留的输出事务（进程被杀、断电留下的暂存区）。
///
/// 只在正常启动时运行：走查通道（<c>--*</c>）不该碰开发者真实的本机状态。
/// 恢复本身是纯本机文件操作，不联网；失败不拦启动。
/// </summary>
public static class StartupOutputRecovery
{
    public static void Run(MainViewModel viewModel, string? journalDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        _ = Task.Run(() =>
        {
            OutputRecoveryReport report;
            try
            {
                report = new OutputRecoveryStore(journalDirectory).Recover();
            }
            catch (Exception)
            {
                // 恢复失败不该拦住启动；遗留物下次启动还会再试一次。
                return;
            }

            if (report.Items.Count == 0) return;

            var message = Describe(report);
            var isError = report.NeedsAttention;
            Dispatcher.UIThread.Post(() => viewModel.SetStatus(message, isError));
        });
    }

    /// <summary>把恢复结果压成一行状态栏文案（详情在 recovery-report.txt 里）。</summary>
    public static string Describe(OutputRecoveryReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Items.Count == 0) return string.Empty;

        var attention = report.Items
            .Where(i => i.Action is OutputRecoveryAction.NeedsAttention or OutputRecoveryAction.Unreadable)
            .ToList();

        if (attention.Count > 0)
        {
            var first = attention[0];
            return $"上次有 {attention.Count} 项导出没能完成，已原样保留在「{first.StagingPath}」，请人工核对；" +
                   $"其余 {report.HandledCount} 项已自动清理。";
        }

        var inProgress = report.Items.Count(i => i.Action == OutputRecoveryAction.InProgress);
        if (inProgress == report.Items.Count)
            return "另一个知微窗口正在导出，已跳过遗留检查。";

        return $"已清理上次未完成的导出暂存（{report.HandledCount} 项），输出文件未受影响。";
    }
}
