using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.App.CommandPalette.Commands;

/// <summary>教室端联动窗口入口（官方 SECTL 云传输 + 局域网直连兜底）。</summary>
public sealed class ClassroomLinkCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "classroom-link";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        new CommandPaletteItem
        {
            Id = CommandPaletteIds.App(CommandPaletteKeys.ClassroomLinkApp),
            Title = "教室端联动 · 官方云 / 局域网",
            Subtitle = "发布座位表与课表快照、查看作业提交并导出 · 默认不主动联网",
            Group = CommandPaletteGroup.Action,
            Keywords = new[] { "classroom", "教室端", "大屏", "作业提交", "联动", "云同步", "seatgrid", "classblock" },
            Target = CommandPaletteTarget.App(CommandPaletteKeys.ClassroomLinkApp),
            Order = 12,
        },
    };
}
