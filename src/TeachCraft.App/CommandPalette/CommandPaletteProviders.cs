using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Commands;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.CommandPalette.Providers;

namespace TeachCraft.App.CommandPalette;

/// <summary>
/// 命令来源的唯一装配点。每个常备应用 / 系统入口各一个 Provider，
/// 在这里合并；<see cref="CommandPaletteIndex"/> 负责去重与排序。
/// </summary>
public static class CommandPaletteProviders
{
    public static IReadOnlyList<ICommandPaletteProvider> CreateDefault()
    {
        // 14 件小工具 + 8 件常备应用（每两件一个 Provider）+ 核心命令（Agent / 侧栏入口 / 一次性动作）。
        // 每个来源只出现一次：重复注册不会崩，但会在索引里留下 Duplicates 诊断，
        // 而且先注册的那份会悄悄顶掉后一份的标题与可用性探针。
        var providers = new List<ICommandPaletteProvider>
        {
            new ToolCommandsProvider(),
            new GradeStripSeatGridCommandsProvider(),
            new ClassBlockGradeWeaveCommandsProvider(),
            new MeetRosterHomeworkCommandsProvider(),
            new PaperCraftFormLedgerCommandsProvider(),
            new RetryBookCommandsProvider(),
            new SubmitBoardCommandsProvider(),
            new ClassroomLinkCommandsProvider(),
        };
        providers.AddRange(CoreCommands.Create());
        return providers;
    }
}
