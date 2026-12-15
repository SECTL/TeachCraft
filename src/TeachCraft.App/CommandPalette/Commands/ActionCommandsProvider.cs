using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>
/// 主窗口内的一次性动作：立即锁定、清空搜索、查看全部应用。
/// 三条都只是把顶栏 / 搜索框 / 侧栏已经有的行为再走一遍，不新增任何入口。
/// </summary>
public sealed class ActionCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "actions";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.Action(
            CommandPaletteKeys.LockNowAction,
            "立即锁定",
            "进入多窗口只读锁定",
            new[] { "锁定", "只读锁定", "锁" },
            order: 100),
        CommandPaletteItems.Action(
            CommandPaletteKeys.ClearSearchAction,
            "清空搜索",
            "把工具箱搜索框恢复为空",
            new[] { "清空", "清除搜索", "重置搜索" },
            order: 110),
        CommandPaletteItems.Action(
            CommandPaletteKeys.ShowAllAppsAction,
            "查看全部应用",
            "回到案头常备，显示全部应用",
            new[] { "全部应用", "案头常备", "显示全部" },
            order: 120),
    };
}
