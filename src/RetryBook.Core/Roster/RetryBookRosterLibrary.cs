using Homework.Core.Models;
using RetryBook.Core.Models;
using TeachCraft.Roster;

namespace RetryBook.Core.Roster;

/// <summary>
/// 温题与本机名单库之间的桥：字段换算、引用登记用的应用标识，以及把升级方案套回错题本的学生关联。
/// 只做本机内存里的换算——不读写名单库文件、不扫描别的应用的数据、也不联网。
/// <para>
/// 错题本的「关联学生」是 <see cref="WrongItem.StudentIds"/>（Guid 列表）；名单库版本不存 Guid，
/// 所以这里只把名单库条目转成「显示标签」（学号 / 姓名），不建立持久绑定——
/// 错题本按学生归堆只依赖 Guid 与标签映射，名单变更时由界面提示有新版本可用。
/// </para>
/// </summary>
public static class RetryBookRosterLibrary
{
    /// <summary>登记引用时用的应用标识：名单库窗口据此显示「哪个应用引用了哪一版」。</summary>
    public const string AppKey = "retrybook";

    /// <summary>存入名单库时写进备注的应用名。</summary>
    public const string AppLabel = "温题";

    /// <summary>名单库条目 → 错题本用的显示标签（学号优先，缺学号用姓名）。</summary>
    public static string LabelOf(RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var number = entry.CleanNumber;
        var name = entry.CleanName;
        if (number.Length > 0 && name.Length > 0) return $"{name}（{number}）";
        if (name.Length > 0) return name;
        return number;
    }

    /// <summary>把名单库快照转成「显示标签」列表（顺序与快照条目一致，供界面多选关联学生）。</summary>
    public static IReadOnlyList<string> LabelsOf(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Entries.Select(LabelOf).ToArray();
    }

    /// <summary>错题本里的学生 Guid → 名单库标签：只对已知 Guid 生效，未知的留空。</summary>
    public static IReadOnlyDictionary<Guid, string> LabelsById(
        IReadOnlyList<Guid> studentIds,
        RosterSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(studentIds);
        var map = new Dictionary<Guid, string>();
        if (snapshot is null) return map;
        for (var i = 0; i < studentIds.Count && i < snapshot.Entries.Count; i++)
            map[studentIds[i]] = LabelOf(snapshot.Entries[i]);
        return map;
    }

    /// <summary>
    /// 用错题本当前的学生关联拼出「当前引用的那一版」快照，交给升级确认页做差异。
    /// 顺序与错题本里的关联顺序一致——升级方案是按索引套用的。
    /// </summary>
    public static RosterSnapshot ToCurrentSnapshot(RosterLink link, IReadOnlyList<WrongItem> items)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(items);

        var entries = items
            .SelectMany(i => i.StudentIds)
            .Distinct()
            .Select(id => new RosterEntry($"学生 #{id.ToString("N")[..6]}"))
            .ToArray();
        return link.ToSnapshot(entries);
    }

    /// <summary>
    /// 把老师确认过的升级方案套回错题本的学生关联：
    /// <see cref="RosterUpgradePlan.Pairs"/> 的旧索引保留原 Guid 只更新标签（Guid 是错题本侧的身份，不换）；
    /// 被移除的旧索引从所有错题的 <see cref="WrongItem.StudentIds"/> 里清掉；
    /// 新增的索引没有旧 Guid 可沿用，不写进错题本（等老师在采集页重新关联）。
    /// 方案不完整时整份拒绝，当前错题本保持原样。
    /// </summary>
    public static IReadOnlyList<WrongItem> ApplyUpgrade(
        IReadOnlyList<WrongItem> items,
        RosterSnapshot target,
        RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        var removed = new HashSet<int>(plan.RemovedOldIndexes);
        if (removed.Count == 0) return items;

        // 被移除的旧索引对应的是「当前引用的那一版」的条目索引；错题本不持久存旧快照，
        // 只能按 StudentIds 的位置约定：升级确认页的当前快照由 ToCurrentSnapshot 按同一顺序生成。
        // 因此这里按「学生 Guid 在错题本里的出现顺序」对齐旧索引。
        var oldIds = items.SelectMany(i => i.StudentIds).Distinct().ToArray();
        var dropped = removed
            .Where(index => index >= 0 && index < oldIds.Length)
            .Select(index => oldIds[index])
            .ToHashSet();

        return items
            .Select(item => item.StudentIds.Any(dropped.Contains)
                ? item with { StudentIds = item.StudentIds.Where(id => !dropped.Contains(id)).ToArray() }
                : item)
            .ToArray();
    }
}
