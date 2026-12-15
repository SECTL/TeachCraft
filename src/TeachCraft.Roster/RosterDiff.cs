namespace TeachCraft.Roster;

/// <summary>一条比较结果的种类。</summary>
public enum RosterChangeKind
{
    /// <summary>学号相同，确认是同一名学生（可能改了姓名等字段）。</summary>
    Matched,

    /// <summary>看起来像同一个人但无法确认（学号变了 / 学号缺失 / 学号重复），必须由老师确认。</summary>
    Suspected,

    /// <summary>新版本里多出来的人。</summary>
    Added,

    /// <summary>旧版本里有、新版本里找不到的人。</summary>
    Removed,
}

/// <summary>
/// 一次版本比较里的一条结论。索引指向各自列表里的位置；
/// <see cref="RosterChangeKind.Added"/> 没有旧索引，<see cref="RosterChangeKind.Removed"/> 没有新索引。
/// </summary>
public sealed record RosterChange(
    RosterChangeKind Kind,
    int OldIndex,
    int NewIndex,
    RosterEntry? OldEntry,
    RosterEntry? NewEntry,
    IReadOnlyList<string> FieldChanges,
    string Reason)
{
    public static RosterChange Added(int newIndex, RosterEntry entry) =>
        new(RosterChangeKind.Added, -1, newIndex, null, entry, Array.Empty<string>(), "新版本里新增的学生。");

    public static RosterChange Removed(int oldIndex, RosterEntry entry) =>
        new(RosterChangeKind.Removed, oldIndex, -1, entry, null, Array.Empty<string>(), "新版本里没有这个人。");
}

/// <summary>
/// 两个版本之间的差异。
/// <para>
/// 身份判定只有两条规则，且**只有第一条会自动合并**：
/// ① 学号完全相同、且这个学号在两边都只出现一次 → 确认是同一名学生；
/// ② 其余「看起来像同一个人」的情况（姓名相同且两边都唯一，但学号变了或缺失；或学号在某一侧重复）
///    一律进 <see cref="Suspected"/>，交给老师确认——**不擅自合并**；
/// ③ 连疑似都排不上的（重名且无学号等）按「新增 + 移除」处理，绝不猜。
/// </para>
/// </summary>
public sealed record RosterDiff(IReadOnlyList<RosterChange> Changes)
{
    public IReadOnlyList<RosterChange> Matched { get; } =
        Changes.Where(change => change.Kind == RosterChangeKind.Matched).ToArray();

    public IReadOnlyList<RosterChange> Suspected { get; } =
        Changes.Where(change => change.Kind == RosterChangeKind.Suspected).ToArray();

    public IReadOnlyList<RosterChange> Added { get; } =
        Changes.Where(change => change.Kind == RosterChangeKind.Added).ToArray();

    public IReadOnlyList<RosterChange> Removed { get; } =
        Changes.Where(change => change.Kind == RosterChangeKind.Removed).ToArray();

    /// <summary>
    /// 有没有需要老师看的东西：新增 / 移除 / 疑似 / 字段变更任一非空，**或者只是顺序变了**。
    /// 纯重排也是一次改动：确认页必须如实说出来，不能报「完全一致」。
    /// </summary>
    public bool HasChanges =>
        Added.Count > 0 || Removed.Count > 0 || Suspected.Count > 0
        || Matched.Any(change => change.FieldChanges.Count > 0 || change.OldIndex != change.NewIndex);

    /// <summary>两份名单完全一致：同一个人、字段没变、连顺序都一样。</summary>
    public bool IsIdentical =>
        !HasChanges
        && Changes.All(change =>
            change.Kind == RosterChangeKind.Matched
            && change.OldIndex == change.NewIndex
            && change.FieldChanges.Count == 0);

    public static RosterDiff Compute(
        IReadOnlyList<RosterEntry> oldEntries,
        IReadOnlyList<RosterEntry> newEntries)
    {
        ArgumentNullException.ThrowIfNull(oldEntries);
        ArgumentNullException.ThrowIfNull(newEntries);

        var oldUsed = new bool[oldEntries.Count];
        var newUsed = new bool[newEntries.Count];
        var changes = new List<RosterChange>();

        // ① 学号优先：两边都只有一个相同学号 → 确认同一名学生。
        var oldByNumber = IndexBy(oldEntries, entry => entry.CleanNumber, entry => entry.HasNumber);
        var newByNumber = IndexBy(newEntries, entry => entry.CleanNumber, entry => entry.HasNumber);

        foreach (var pair in oldByNumber)
        {
            if (!newByNumber.TryGetValue(pair.Key, out var newIndexes)) continue;

            if (pair.Value.Count == 1 && newIndexes.Count == 1)
            {
                var oldIndex = pair.Value[0];
                var newIndex = newIndexes[0];
                oldUsed[oldIndex] = true;
                newUsed[newIndex] = true;
                changes.Add(new RosterChange(
                    RosterChangeKind.Matched,
                    oldIndex,
                    newIndex,
                    oldEntries[oldIndex],
                    newEntries[newIndex],
                    newEntries[newIndex].DescribeChangesAgainst(oldEntries[oldIndex]),
                    "学号相同，确认为同一名学生。"));
                continue;
            }

            // 学号在某一侧重复：按出现顺序两两配成疑似，剩下的留给后面的步骤。
            var pairs = Math.Min(pair.Value.Count, newIndexes.Count);
            for (var i = 0; i < pairs; i++)
            {
                var oldIndex = pair.Value[i];
                var newIndex = newIndexes[i];
                oldUsed[oldIndex] = true;
                newUsed[newIndex] = true;
                changes.Add(new RosterChange(
                    RosterChangeKind.Suspected,
                    oldIndex,
                    newIndex,
                    oldEntries[oldIndex],
                    newEntries[newIndex],
                    newEntries[newIndex].DescribeChangesAgainst(oldEntries[oldIndex]),
                    "学号重复出现，无法确认哪一个是同一个人，请核对。"));
            }
        }

        // ② 唯一姓名辅助：剩下的条目里，姓名在两边都唯一 → 疑似匹配（不自动合并）。
        var oldByName = IndexBy(oldEntries, entry => entry.CleanName, _ => true, oldUsed);
        var newByName = IndexBy(newEntries, entry => entry.CleanName, _ => true, newUsed);

        foreach (var pair in oldByName)
        {
            if (pair.Value.Count != 1) continue;
            if (!newByName.TryGetValue(pair.Key, out var newIndexes) || newIndexes.Count != 1) continue;

            var oldIndex = pair.Value[0];
            var newIndex = newIndexes[0];
            oldUsed[oldIndex] = true;
            newUsed[newIndex] = true;

            var reason = oldEntries[oldIndex].HasNumber && newEntries[newIndex].HasNumber
                ? "姓名相同但学号不同，无法确认是同一个人，请核对。"
                : "姓名相同但至少一方没有学号，无法确认是同一个人，请核对。";

            changes.Add(new RosterChange(
                RosterChangeKind.Suspected,
                oldIndex,
                newIndex,
                oldEntries[oldIndex],
                newEntries[newIndex],
                newEntries[newIndex].DescribeChangesAgainst(oldEntries[oldIndex]),
                reason));
        }

        // ③ 其余一律新增 / 移除，绝不猜。
        for (var index = 0; index < oldEntries.Count; index++)
        {
            if (!oldUsed[index]) changes.Add(RosterChange.Removed(index, oldEntries[index]));
        }

        for (var index = 0; index < newEntries.Count; index++)
        {
            if (!newUsed[index]) changes.Add(RosterChange.Added(index, newEntries[index]));
        }

        return new RosterDiff(changes);
    }

    private static Dictionary<string, List<int>> IndexBy(
        IReadOnlyList<RosterEntry> entries,
        Func<RosterEntry, string> keySelector,
        Func<RosterEntry, bool> include,
        bool[]? used = null)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            if (used is not null && used[index]) continue;

            var entry = entries[index];
            if (!include(entry)) continue;

            var key = keySelector(entry);
            if (key.Length == 0) continue;

            if (!map.TryGetValue(key, out var list))
            {
                list = new List<int>();
                map.Add(key, list);
            }

            list.Add(index);
        }

        return map;
    }
}
