using System;
using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>
/// 温题 · RetryBook 的打开命令。只提供「打开应用」，不提供会触发模型或联网的快捷动作；
/// 显式写 <see cref="CommandPaletteItem.UnavailableProbe"/>：宿主说不可用时命令以禁用项留在结果里并写明原因。
/// </summary>
public sealed class RetryBookCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "retrybook";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.App(
            ToolDescriptionCatalog.RetryBookKey,
            "温题 · RetryBook",
            "错题本与重练卷",
            new[] { "retrybook", "错题", "错题本", "重练卷", "错题重练", "知识点" },
            glyph: "温",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.RetryBookKey),
            unavailableProbe: host => host.GetUnavailableReason(
                CommandPaletteTarget.App(ToolDescriptionCatalog.RetryBookKey))),
    };
}
