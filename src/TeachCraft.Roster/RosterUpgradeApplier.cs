namespace TeachCraft.Roster;

/// <summary>
/// 把升级方案套用到应用自己的名单对象上。
/// <para>
/// 规则只有一条：<see cref="RosterUpgradePlan.Pairs"/> 里的旧对象**原样保留**（座位、页码匹配、约束都挂在它身上），
/// 只用新版本的字段更新它；其余新条目按新版本的顺序新建；被移除的旧对象直接不再出现在结果里。
/// 结果列表的顺序与目标版本完全一致。
/// </para>
/// </summary>
public static class RosterUpgradeApplier
{
    /// <summary>
    /// 按方案产出新版本的名单对象列表。
    /// </summary>
    /// <param name="plan">老师确认后的方案。</param>
    /// <param name="oldItems">应用当前的名单对象，顺序必须与算差异时用的条目一致。</param>
    /// <param name="targetEntries">目标版本的条目。</param>
    /// <param name="update">用新字段更新一个保留下来的旧对象（可以就地改并返回同一个实例）。</param>
    /// <param name="create">按新条目新建一个对象。</param>
    public static IReadOnlyList<T> Apply<T>(
        RosterUpgradePlan plan,
        IReadOnlyList<T> oldItems,
        IReadOnlyList<RosterEntry> targetEntries,
        Func<T, RosterEntry, T> update,
        Func<RosterEntry, T> create)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(oldItems);
        ArgumentNullException.ThrowIfNull(targetEntries);
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(create);

        var reused = new Dictionary<int, T>();
        foreach (var pair in plan.Pairs)
        {
            if (pair.OldIndex < 0 || pair.OldIndex >= oldItems.Count) continue;
            if (pair.NewIndex < 0 || pair.NewIndex >= targetEntries.Count) continue;

            reused[pair.NewIndex] = update(oldItems[pair.OldIndex], targetEntries[pair.NewIndex]);
        }

        var result = new List<T>(targetEntries.Count);
        for (var newIndex = 0; newIndex < targetEntries.Count; newIndex++)
        {
            result.Add(reused.TryGetValue(newIndex, out var item)
                ? item
                : create(targetEntries[newIndex]));
        }

        return result;
    }
}
