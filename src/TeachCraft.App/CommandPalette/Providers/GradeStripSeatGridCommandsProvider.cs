using System;
using System.Collections.Generic;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>
/// 分晓 · GradeStrip 与归位 · SeatGrid 两条打开命令。
///
/// 已核查两件应用的窗口公开入口：公开方法只服务于截图走查（<c>CaptureTo</c> 等），
/// 归位的 <c>SetRemote*</c> 会改远端展示状态、不是幂等的导航入口，
/// 所以这里只提供「打开应用」，不提供快捷动作。
///
/// 「分晓项目详情」抽屉由核心命令的侧栏入口提供（<c>open-project</c>），
/// 这里不再声明一遍：同一条命令注册两次只会在索引里留下重复。
/// </summary>
public sealed class GradeStripSeatGridCommandsProvider : ICommandPaletteProvider
{
    public string ProviderId => "gradestrip-seatgrid";

    public IReadOnlyList<CommandPaletteItem> GetItems() => new[]
    {
        CommandPaletteItems.App(
            ToolDescriptionCatalog.GradeStripKey,
            "分晓 · GradeStrip",
            "成绩条生成器",
            new[] { "gradestrip", "成绩条", "成绩", "排名", "报表", "考试", "分析报表", "智学网" },
            glyph: "分",
            order: OrderOf(ToolDescriptionCatalog.GradeStripKey)),

        CommandPaletteItems.App(
            ToolDescriptionCatalog.SeatGridKey,
            "归位 · SeatGrid",
            "座位表生成器",
            new[] { "seatgrid", "座位表", "排座", "座位", "考场", "桌贴" },
            glyph: "归",
            order: OrderOf(ToolDescriptionCatalog.SeatGridKey)),
    };

    /// <summary>
    /// 次序跟案头常备的目录走（分晓 / 归位 / 时序 / 织序 / 竞名 / 辑册 / 成卷 / 制式）：
    /// 各 Lane 的 Provider 只声明自己的两件应用，空查询下的先后由目录统一决定，
    /// 否则同一组里会按「先注册谁的 10 号」排成另一套顺序。
    /// </summary>
    internal static int OrderOf(string appKey)
    {
        var index = 0;
        foreach (var key in ToolDescriptionCatalog.AppKeys)
        {
            if (string.Equals(key, appKey, StringComparison.Ordinal)) break;
            index++;
        }

        return (index + 1) * 10;
    }
}
