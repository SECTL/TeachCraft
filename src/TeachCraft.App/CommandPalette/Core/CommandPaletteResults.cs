using System;
using System.Collections.Generic;
using System.Linq;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>结果列表里的一行。<see cref="Group"/> 是这一行**展示在哪个分组**，不一定等于命令自身的分组。</summary>
public sealed record CommandPaletteResultEntry(
    CommandPaletteItem Item,
    int Score,
    CommandPaletteGroup Group,
    bool IsRecent);

/// <summary>一个分组及其行。</summary>
public sealed record CommandPaletteSection(
    CommandPaletteGroup Group,
    IReadOnlyList<CommandPaletteResultEntry> Entries)
{
    public string Title => CommandPaletteGroups.DisplayName(Group);
}

/// <summary>一次检索的结果：扁平行（键盘导航用）+ 分组（界面用）。</summary>
public sealed class CommandPaletteResults
{
    public CommandPaletteResults(IReadOnlyList<CommandPaletteResultEntry> entries)
    {
        Entries = entries;
        Sections = CommandPaletteGroups.DisplayOrder
            .Select(group => new CommandPaletteSection(
                group, entries.Where(e => e.Group == group).ToArray()))
            .Where(section => section.Entries.Count > 0)
            .ToArray();
    }

    public static CommandPaletteResults Empty { get; } = new(Array.Empty<CommandPaletteResultEntry>());

    public IReadOnlyList<CommandPaletteResultEntry> Entries { get; }

    public IReadOnlyList<CommandPaletteSection> Sections { get; }

    public bool IsEmpty => Entries.Count == 0;
}
