using System;
using System.Collections.Generic;
using System.Linq;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>同一 ID 被注册了多次：诊断用，不抛——重复注册不该让主界面起不来。</summary>
public sealed record CommandPaletteDuplicate(
    string CommandId,
    string KeptProviderId,
    string DroppedProviderId);

/// <summary>被丢弃的非法命令（ID 或标题为空）。</summary>
public sealed record CommandPaletteRejection(string ProviderId, string Reason);

/// <summary>两条不同 ID 的命令标题完全相同：提示人工核对，不自动合并。</summary>
public sealed record CommandPaletteTitleCollision(string Title, IReadOnlyList<string> CommandIds);

/// <summary>
/// 命令索引：合并全部 Provider、按 ID 去重、解析可用性，并负责检索排序。
///
/// 排序只有两条路：
/// - 空查询：最近使用（最多 <see cref="DefaultRecentLimit"/> 条，不与原分组重复）→ 各分组按声明次序；
/// - 有查询：先按匹配分数，再按最近使用加分，最后按声明次序。
///
/// 分组顺序永远由 <see cref="CommandPaletteGroups.DisplayOrder"/> 决定，分数只影响组内次序。
/// </summary>
public sealed class CommandPaletteIndex
{
    public const int DefaultRecentLimit = 5;

    /// <summary>单次最多返回的结果行数（键盘导航与渲染都够用）。</summary>
    public const int DefaultMaxResults = 40;

    /// <summary>最近使用加分上限：只够在同档命中之间改变次序。</summary>
    public const int MaxRecentBonus = 40;

    private readonly ICommandPaletteHost _host;
    private readonly IReadOnlyList<CommandPaletteEntry> _entries;
    private readonly Dictionary<string, CommandPaletteEntry> _byId;

    private sealed record CommandPaletteEntry(
        CommandPaletteItem Item,
        CommandPaletteSearchFields Fields,
        int Registration);

    public CommandPaletteIndex(IEnumerable<ICommandPaletteProvider> providers, ICommandPaletteHost host)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _host = host ?? throw new ArgumentNullException(nameof(host));

        var duplicates = new List<CommandPaletteDuplicate>();
        var rejections = new List<CommandPaletteRejection>();
        var seenIds = new Dictionary<string, (string CanonicalId, string ProviderId)>(StringComparer.OrdinalIgnoreCase);
        var seenProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var providerIds = new List<string>();
        var items = new List<CommandPaletteEntry>();
        var registration = 0;

        foreach (var provider in providers)
        {
            if (provider is null) continue;
            var providerId = string.IsNullOrWhiteSpace(provider.ProviderId) ? "(未命名)" : provider.ProviderId.Trim();
            providerIds.Add(providerId);
            if (!seenProviders.Add(providerId))
                duplicates.Add(new CommandPaletteDuplicate($"provider:{providerId}", providerId, providerId));

            foreach (var item in provider.GetItems() ?? Array.Empty<CommandPaletteItem>())
            {
                if (item is null) continue;

                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    rejections.Add(new CommandPaletteRejection(providerId, "命令 ID 为空"));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(item.Title))
                {
                    rejections.Add(new CommandPaletteRejection(providerId, $"命令 {item.Id} 的标题为空"));
                    continue;
                }

                if (item.Target is null && item.Execute is null)
                {
                    rejections.Add(new CommandPaletteRejection(providerId, $"命令 {item.Id} 既没有目标也没有执行器"));
                    continue;
                }

                var id = item.Id.Trim();
                if (seenIds.TryGetValue(id, out var kept))
                {
                    duplicates.Add(new CommandPaletteDuplicate(kept.CanonicalId, kept.ProviderId, providerId));
                    continue;
                }

                seenIds[id] = (id, providerId);

                // 可用性在这里一次性解析：界面上显示的禁用原因与点击时的判定是同一份。
                item.DisabledReason = ResolveDisabledReason(item);
                items.Add(new CommandPaletteEntry(item, CommandPaletteSearchFields.Build(item), registration++));
            }
        }

        _entries = items;
        _byId = items.ToDictionary(e => e.Item.Id.Trim(), StringComparer.OrdinalIgnoreCase);
        Items = items.Select(e => e.Item).ToArray();
        ProviderIds = providerIds;
        Duplicates = duplicates;
        Rejections = rejections;
        TitleCollisions = items
            .GroupBy(e => e.Item.Title.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => new CommandPaletteTitleCollision(g.Key, g.Select(e => e.Item.Id).ToArray()))
            .ToArray();
    }

    public IReadOnlyList<string> ProviderIds { get; }

    /// <summary>去重后的全部命令（按注册次序）。</summary>
    public IReadOnlyList<CommandPaletteItem> Items { get; private init; }

    public IReadOnlyList<CommandPaletteDuplicate> Duplicates { get; }

    public IReadOnlyList<CommandPaletteRejection> Rejections { get; }

    public IReadOnlyList<CommandPaletteTitleCollision> TitleCollisions { get; }

    public bool Contains(string commandId) =>
        !string.IsNullOrWhiteSpace(commandId) && _byId.ContainsKey(commandId.Trim());

    /// <summary>按 ID 取命令；没有返回 null。</summary>
    public CommandPaletteItem? Find(string commandId) =>
        !string.IsNullOrWhiteSpace(commandId) && _byId.TryGetValue(commandId.Trim(), out var entry)
            ? entry.Item
            : null;

    /// <summary>检索。<paramref name="usage"/> 为 null 时不启用最近使用。</summary>
    public CommandPaletteResults Search(
        string? query,
        CommandPaletteUsage? usage = null,
        int recentLimit = DefaultRecentLimit,
        int maxResults = DefaultMaxResults)
    {
        var tokens = CommandPaletteQuery.Tokenize(query);

        if (tokens.Length == 0)
        {
            var recentIds = usage?.RecentIds(Math.Max(0, recentLimit)) ?? Array.Empty<string>();
            var recentSet = new HashSet<string>(recentIds, StringComparer.OrdinalIgnoreCase);

            var recent = new List<CommandPaletteResultEntry>();
            foreach (var id in recentIds)
            {
                if (!_byId.TryGetValue(id, out var entry)) continue;
                recent.Add(new CommandPaletteResultEntry(entry.Item, 0, CommandPaletteGroup.Recent, true));
            }

            var rest = _entries
                .Where(e => !recentSet.Contains(e.Item.Id))
                .OrderBy(e => e.Item.Group)
                .ThenBy(e => e.Item.Order)
                .ThenBy(e => e.Registration)
                .Select(e => new CommandPaletteResultEntry(e.Item, 0, e.Item.Group, false));

            return new CommandPaletteResults(recent.Concat(rest).Take(Math.Max(0, maxResults)).ToArray());
        }

        var recentRank = BuildRecentRank(usage);
        var matches = new List<CommandPaletteResultEntry>();

        foreach (var entry in _entries)
        {
            var score = CommandPaletteMatcher.Score(entry.Fields, query);
            if (score == CommandPaletteMatcher.NoMatch) continue;

            var bonus = 0;
            if (recentRank.TryGetValue(entry.Item.Id, out var rank))
                bonus = RecentBonus(rank);

            matches.Add(new CommandPaletteResultEntry(entry.Item, score + bonus, entry.Item.Group, false));
        }

        return new CommandPaletteResults(matches
            .OrderBy(e => e.Group)
            .ThenByDescending(e => e.Score)
            .ThenBy(e => e.Item.Order)
            .ThenBy(e => RegistrationOf(e.Item))
            .Take(Math.Max(0, maxResults))
            .ToArray());
    }

    /// <summary>最近使用加分：第 0 名加满 <see cref="MaxRecentBonus"/>，每往后一名减 6 分，8 名之后不加。</summary>
    public static int RecentBonus(int rank)
    {
        if (rank < 0 || rank > 8) return 0;
        var bonus = MaxRecentBonus - rank * 6;
        return bonus < 10 ? 10 : bonus;
    }

    private Dictionary<string, int> BuildRecentRank(CommandPaletteUsage? usage)
    {
        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (usage is null) return rank;

        var index = 0;
        foreach (var id in usage.RecentIds(usage.Entries.Count))
        {
            if (!rank.ContainsKey(id)) rank[id] = index;
            index++;
        }

        return rank;
    }

    private int RegistrationOf(CommandPaletteItem item) =>
        _byId.TryGetValue(item.Id.Trim(), out var entry) && ReferenceEquals(entry.Item, item)
            ? entry.Registration
            : int.MaxValue;

    private string? ResolveDisabledReason(CommandPaletteItem item)
    {
        try
        {
            if (item.UnavailableProbe is { } probe)
            {
                var reason = probe(_host);
                return string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            }

            if (item.Target is { } target)
            {
                var reason = _host.GetUnavailableReason(target);
                return string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            }

            // 自定义执行器且没写探针：默认可用，执行失败由宿主把原因摆在界面上。
            return null;
        }
        catch (Exception)
        {
            // 探针自己抛了也不能拦住索引构建：按不可用处理并写明原因（不把异常原文给老师看）。
            return "无法确认这个命令是否可用，请稍后再试。";
        }
    }
}
