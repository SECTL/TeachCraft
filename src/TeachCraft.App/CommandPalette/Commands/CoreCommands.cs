using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>
/// 核心命令的唯一装配点：Agent 工作台、8 个侧栏入口与 3 个一次性动作。
///
/// 常备应用与 14 件小工具的打开命令**不在这里**：它们由各自的 Provider 声明
/// （工具、成卷 / 制式已有），核心命令再声明一遍只会在索引里留下重复注册，
/// 而且先注册的那份会悄悄顶掉后一份的标题与可用性探针。
///
/// 全部是纯声明：不碰窗口、不读磁盘、不联网、不调用模型，
/// 执行与可用性判定都交给宿主（<see cref="ICommandPaletteHost"/>）。
/// </summary>
public static class CoreCommands
{
    public static IReadOnlyList<ICommandPaletteProvider> Create() => new ICommandPaletteProvider[]
    {
        new AgentCommandsProvider(),
        new RosterLibraryCommandsProvider(),
        new PanelCommandsProvider(),
        new ActionCommandsProvider(),
    };
}
