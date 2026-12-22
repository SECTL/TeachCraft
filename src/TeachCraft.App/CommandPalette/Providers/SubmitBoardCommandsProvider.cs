using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>交册 · SubmitBoard 的命令面板入口。</summary>
public sealed class SubmitBoardCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "submitboard";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.App(
            ToolDescriptionCatalog.SubmitBoardKey,
            "交册 · SubmitBoard",
            "作业提交情况看板与导出",
            new[] { "submitboard", "交册", "作业提交", "未交", "收齐", "教室端" },
            glyph: "交",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.SubmitBoardKey),
            unavailableProbe: host => host.GetUnavailableReason(
                CommandPaletteTarget.App(ToolDescriptionCatalog.SubmitBoardKey))),
    };
}
