using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>
/// 本机班级名单库入口。它是一个窗口而不是抽屉，所以目标是 App（宿主在
/// <c>OpenAppAsync</c> 里单独认 <c>rosters</c>），分组上与 Agent 并列归「设置与操作」。
///
/// 只声明入口：打开名单库不读学生内容、不发起任何网络请求；
/// 名单的存入、取用、升级仍然只能在名单库窗口或各应用里由老师明确点。
/// </summary>
public sealed class RosterLibraryCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "roster-library";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        new CommandPaletteItem
        {
            Id = CommandPaletteIds.App(CommandPaletteKeys.RosterLibraryApp),
            Title = "本机班级名单库",
            Subtitle = "导入一次，多个应用复用 · 只存在本机",
            Group = CommandPaletteGroup.Action,
            Keywords = new[] { "rosters", "roster", "名单库", "名单", "班级名单", "学生名单" },
            Target = CommandPaletteTarget.App(CommandPaletteKeys.RosterLibraryApp),
            Order = 11,
        },
    };
}
