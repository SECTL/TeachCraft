namespace TeachCraft.Roster;

/// <summary>确认后的一对「旧条目 → 新条目」。</summary>
public sealed record RosterUpgradePair(int OldIndex, int NewIndex);

/// <summary>
/// 老师确认后的升级方案：哪些旧条目延续到哪个新条目、哪些旧条目要移除、哪些新条目要新增。
/// <para>
/// 应用只按索引套用：<see cref="Pairs"/> 里的旧条目**保留应用侧的对象身份**
/// （座位、页码匹配、约束都挂在它身上），只更新字段；<see cref="RemovedOldIndexes"/> 连同它的映射一起移除；
/// <see cref="AddedNewIndexes"/> 新建。没被确认的疑似匹配按「移除 + 新增」处理，绝不自动合并。
/// </para>
/// </summary>
public sealed record RosterUpgradePlan(
    IReadOnlyList<RosterUpgradePair> Pairs,
    IReadOnlyList<int> RemovedOldIndexes,
    IReadOnlyList<int> AddedNewIndexes)
{
    public bool IsEmpty =>
        Pairs.Count == 0 && RemovedOldIndexes.Count == 0 && AddedNewIndexes.Count == 0;

    public static RosterUpgradePlan FromDiff(
        RosterDiff diff,
        IEnumerable<RosterUpgradePair>? confirmedSuspects = null)
    {
        ArgumentNullException.ThrowIfNull(diff);

        var confirmed = (confirmedSuspects ?? Array.Empty<RosterUpgradePair>())
            .Where(pair => pair.OldIndex >= 0 && pair.NewIndex >= 0)
            .GroupBy(pair => pair.OldIndex)
            .Select(group => group.First())
            .ToDictionary(pair => pair.OldIndex, pair => pair.NewIndex);

        var pairs = new List<RosterUpgradePair>();
        var removed = new List<int>();
        var added = new List<int>();

        foreach (var change in diff.Matched)
        {
            pairs.Add(new RosterUpgradePair(change.OldIndex, change.NewIndex));
        }

        foreach (var change in diff.Suspected)
        {
            if (confirmed.TryGetValue(change.OldIndex, out var newIndex) && newIndex == change.NewIndex)
            {
                pairs.Add(new RosterUpgradePair(change.OldIndex, change.NewIndex));
            }
            else
            {
                // 没确认就是两件事：旧条目移除、新条目新增。
                removed.Add(change.OldIndex);
                added.Add(change.NewIndex);
            }
        }

        removed.AddRange(diff.Removed.Select(change => change.OldIndex));
        added.AddRange(diff.Added.Select(change => change.NewIndex));

        return new RosterUpgradePlan(
            pairs.OrderBy(pair => pair.OldIndex).ToArray(),
            removed.Distinct().OrderBy(index => index).ToArray(),
            added.Distinct().OrderBy(index => index).ToArray());
    }

    /// <summary>给界面用的一句话：这次升级会动到多少人。</summary>
    public string Describe(int confirmedSuspectCount = 0)
    {
        var parts = new List<string>();
        if (Pairs.Count > 0) parts.Add($"延续 {Pairs.Count} 人");
        if (AddedNewIndexes.Count > 0) parts.Add($"新增 {AddedNewIndexes.Count} 人");
        if (RemovedOldIndexes.Count > 0) parts.Add($"移除 {RemovedOldIndexes.Count} 人");
        if (parts.Count == 0) return "名单没有变化。";

        var text = string.Join("、", parts);
        return confirmedSuspectCount > 0 ? $"{text}（其中 {confirmedSuspectCount} 项为老师确认的疑似匹配）" : text;
    }
}
