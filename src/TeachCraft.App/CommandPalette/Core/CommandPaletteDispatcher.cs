using System;
using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 命令分发的唯一实现：一条命令要么走自定义执行器，要么按声明式目标交给宿主。
///
/// 应用内嵌面板与全局唤起框共用这一份——两层入口因此不可能长出两套执行逻辑。
/// 这里不联网、不起进程、不调用模型；执行结果由宿主给出。
/// </summary>
public static class CommandPaletteDispatcher
{
    public static Task<CommandPaletteOutcome> ExecuteAsync(
        ICommandPaletteHost host,
        CommandPaletteItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(item);

        if (item.Execute is { } execute)
            return execute(host, cancellationToken);

        var target = item.Target
                     ?? throw new InvalidOperationException($"命令 {item.Id} 既没有目标也没有执行器。");

        return target.Kind switch
        {
            CommandPaletteTargetKind.App => host.OpenAppAsync(target.Key, cancellationToken),
            CommandPaletteTargetKind.Tool => host.OpenToolAsync(target.Key, cancellationToken),
            CommandPaletteTargetKind.Panel => host.OpenPanelAsync(target.Key, cancellationToken),
            CommandPaletteTargetKind.Action => host.RunActionAsync(target.Key, cancellationToken),
            _ => Task.FromResult(CommandPaletteOutcome.Stay("这个命令的入口类型无法识别。")),
        };
    }
}
