using System;
using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>
/// 成卷 · PaperCraft 与制式 · FormLedger 两条打开命令。
///
/// 已核查两件应用的窗口公开入口（<c>PaperCraftWindow</c> / <c>FormLedgerWindow</c>）：
/// 公开方法只服务于截图走查（<c>CaptureTo</c> 等），<c>OpenAgentWindow</c> 会拉起 AI 改卷助手——
/// 面板不新增任何会触发模型或联网的入口，所以这里只提供「打开应用」，不提供快捷动作。
///
/// 两条命令都显式写了 <see cref="CommandPaletteItem.UnavailableProbe"/>：宿主说不可用时，
/// 命令以禁用项的形式留在结果里并写明原因，绝不静默吞掉点击。
/// </summary>
public sealed class PaperCraftFormLedgerCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "papercraft-formledger";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.App(
            ToolDescriptionCatalog.PaperCraftKey,
            "成卷 · PaperCraft",
            "组卷衔接与试卷精排",
            new[] { "papercraft", "组卷", "试卷", "答题卡", "精排", "学科网", "密封线" },
            glyph: "成",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.PaperCraftKey),
            // 索引默认就会问宿主；显式探针让「本 Provider 的每条命令都必须给出可读原因」
            // 在代码里看得见，也给将来加窗口级前置条件留位置。探针不吞异常。
            unavailableProbe: host => host.GetUnavailableReason(
                CommandPaletteTarget.App(ToolDescriptionCatalog.PaperCraftKey))),

        CommandPaletteItems.App(
            ToolDescriptionCatalog.FormLedgerKey,
            "制式 · FormLedger",
            "班级表格模板",
            new[] { "formledger", "表格", "模板", "班级表格", "花名册", "值日表", "登记表" },
            glyph: "制",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.FormLedgerKey),
            unavailableProbe: host => host.GetUnavailableReason(
                CommandPaletteTarget.App(ToolDescriptionCatalog.FormLedgerKey))),
    };
}
