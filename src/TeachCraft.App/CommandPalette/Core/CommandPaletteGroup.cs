using System;
using System.Collections.Generic;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 命令面板的结果分组。枚举值即展示顺序：最近使用 → 应用 → 工具 → 设置与操作。
///
/// 分组是产品行为而不是排序细节：常备应用与即用工具里有同名项（例如「归位」与工具名），
/// 混在一条列表里老师分不清自己点开的是窗口还是抽屉，所以分组必须写死顺序，
/// 不能交给匹配分数决定。
/// </summary>
public enum CommandPaletteGroup
{
    /// <summary>最近用过的命令（只在空查询时出现，且不与原分组重复列出）。</summary>
    Recent = 0,

    /// <summary>8 件案头常备应用。</summary>
    App = 1,

    /// <summary>14 件即用小工具。</summary>
    Tool = 2,

    /// <summary>设置与操作：Agent、账号、更新、安全、集控、隐私说明与常用动作。</summary>
    Action = 3,
}

public static class CommandPaletteGroups
{
    /// <summary>分组标题。界面与测试共用同一份，避免两处各写一遍。</summary>
    public static string DisplayName(CommandPaletteGroup group) => group switch
    {
        CommandPaletteGroup.Recent => "最近使用",
        CommandPaletteGroup.App => "应用",
        CommandPaletteGroup.Tool => "工具",
        CommandPaletteGroup.Action => "设置与操作",
        _ => "其他",
    };

    /// <summary>展示顺序（写死，不随分数变化）。</summary>
    public static IReadOnlyList<CommandPaletteGroup> DisplayOrder { get; } = new[]
    {
        CommandPaletteGroup.Recent,
        CommandPaletteGroup.App,
        CommandPaletteGroup.Tool,
        CommandPaletteGroup.Action,
    };
}
