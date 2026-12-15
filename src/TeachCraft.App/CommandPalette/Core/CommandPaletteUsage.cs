using System;
using System.Collections.Generic;
using System.Linq;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>一条使用记录：只有稳定命令 ID、时间与次数。</summary>
/// <remarks>
/// 刻意没有查询文字、没有学生数据、没有文件路径——最近使用只需要知道「先排谁」，
/// 任何多余字段都是不该留在本机的信息。
/// </remarks>
public sealed record CommandPaletteUsageEntry(string CommandId, DateTimeOffset LastUsedUtc, int UseCount);

/// <summary>使用记录的不可变快照。</summary>
public sealed class CommandPaletteUsage
{
    /// <summary>最多保留的记录条数：超出后丢最久没用的。</summary>
    public const int MaxEntries = 50;

    private CommandPaletteUsage(IReadOnlyList<CommandPaletteUsageEntry> entries)
    {
        Entries = entries;
    }

    public static CommandPaletteUsage Empty { get; } = new(Array.Empty<CommandPaletteUsageEntry>());

    public IReadOnlyList<CommandPaletteUsageEntry> Entries { get; }

    public static CommandPaletteUsage FromEntries(IEnumerable<CommandPaletteUsageEntry>? entries)
    {
        if (entries is null) return Empty;

        var cleaned = entries
            .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.CommandId))
            .Select(e => e with
            {
                CommandId = e.CommandId.Trim(),
                UseCount = e.UseCount < 1 ? 1 : e.UseCount,
            })
            .GroupBy(e => e.CommandId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(e => e.LastUsedUtc).First())
            .OrderByDescending(e => e.LastUsedUtc)
            .ThenByDescending(e => e.UseCount)
            .ThenBy(e => e.CommandId, StringComparer.Ordinal)
            .Take(MaxEntries)
            .ToArray();

        return cleaned.Length == 0 ? Empty : new CommandPaletteUsage(cleaned);
    }

    public bool Contains(string commandId) =>
        Entries.Any(e => string.Equals(e.CommandId, commandId, StringComparison.OrdinalIgnoreCase));

    /// <summary>记一次使用：已存在则更新时间与次数，否则追加。</summary>
    public CommandPaletteUsage WithUse(string commandId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(commandId)) return this;

        var id = commandId.Trim();
        var existing = Entries.FirstOrDefault(e => string.Equals(e.CommandId, id, StringComparison.OrdinalIgnoreCase));
        var updated = new CommandPaletteUsageEntry(
            existing?.CommandId ?? id,
            nowUtc,
            existing is null ? 1 : existing.UseCount + 1);

        var rest = Entries.Where(e => !string.Equals(e.CommandId, id, StringComparison.OrdinalIgnoreCase));
        return FromEntries(rest.Append(updated));
    }

    /// <summary>丢掉索引里已经不存在的命令（例如某个应用被移除），避免记录无限增长。</summary>
    public CommandPaletteUsage PrunedTo(IReadOnlyCollection<string> knownCommandIds)
    {
        if (knownCommandIds is null) return this;
        var known = new HashSet<string>(knownCommandIds, StringComparer.OrdinalIgnoreCase);
        return FromEntries(Entries.Where(e => known.Contains(e.CommandId)));
    }

    /// <summary>最近使用的命令 ID（时间降序 → 次数降序 → ID 字典序），最多 <paramref name="limit"/> 条。</summary>
    public IReadOnlyList<string> RecentIds(int limit)
    {
        if (limit <= 0) return Array.Empty<string>();
        return Entries
            .OrderByDescending(e => e.LastUsedUtc)
            .ThenByDescending(e => e.UseCount)
            .ThenBy(e => e.CommandId, StringComparer.Ordinal)
            .Take(limit)
            .Select(e => e.CommandId)
            .ToArray();
    }
}
