using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>
/// 时序 · ClassBlock 与织序 · GradeWeave 两条打开命令。
///
/// 已核查两件应用的窗口公开入口（<c>ClassBlockWindow</c> / <c>GradeWeaveWindow</c>）：
/// 公开方法只服务于截图走查与载入（<c>CaptureTo</c>、<c>LoadDemo*</c>、<c>LoadProject*</c>），
/// 会改用户当前工程或往磁盘写文件，不属于「安全可直连」的入口，
/// 所以这里只提供「打开应用」，不提供快捷动作。
/// </summary>
public sealed class ClassBlockGradeWeaveCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "classblock-gradeweave";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.App(
            ToolDescriptionCatalog.ClassBlockKey,
            "时序 · ClassBlock",
            "课程表生成器",
            new[] { "classblock", "课程表", "课表", "班级课表" },
            glyph: "时",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.ClassBlockKey)),

        CommandPaletteItems.App(
            ToolDescriptionCatalog.GradeWeaveKey,
            "织序 · GradeWeave",
            "全年级课表编排",
            new[] { "gradeweave", "课表编排", "全年级", "排课", "走班", "全校课表" },
            glyph: "织",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.GradeWeaveKey)),
    };
}
