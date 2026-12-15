using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>
/// 竞名 · MeetRoster 与辑册 · WorkFolio 两条打开命令。
///
/// 已核查两件应用的窗口公开入口：公开方法只服务于截图走查与导入（<c>CaptureTo</c>、
/// <c>Load*ForCapture</c>、<c>ImportAsync</c>），会改用户当前数据或往磁盘写文件，
/// 不属于「安全可直连」的入口，所以这里只提供「打开应用」，不提供快捷动作。
///
/// 辑册的「AI 批改 / AI 匹配」刻意不出现在面板里：面板不新增任何会触发模型或联网的入口。
/// </summary>
public sealed class MeetRosterHomeworkCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "meetroster-homework";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.App(
            ToolDescriptionCatalog.MeetRosterKey,
            "竞名 · MeetRoster",
            "运动会报名与赛程",
            new[] { "meetroster", "运动会", "报名", "赛程", "秩序册", "参赛手册" },
            glyph: "竞",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.MeetRosterKey)),

        CommandPaletteItems.App(
            ToolDescriptionCatalog.HomeworkKey,
            "辑册 · WorkFolio",
            "扫描作业归档",
            new[] { "homework", "workfolio", "作业", "归档", "扫描" },
            glyph: "辑",
            order: GradeStripSeatGridCommandsProvider.OrderOf(ToolDescriptionCatalog.HomeworkKey)),
    };
}
