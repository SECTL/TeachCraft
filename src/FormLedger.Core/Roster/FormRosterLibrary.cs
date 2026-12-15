using FormLedger.Core.Models;
using TeachCraft.Roster;

namespace FormLedger.Core.Roster;

/// <summary>
/// 制式与本机名单库之间的桥：字段换算、引用登记用的应用标识，以及把升级方案套回制式名单。
/// 只做本机内存里的换算——不读写名单库文件、不扫描别的应用的数据、也不联网。
/// </summary>
public static class FormRosterLibrary
{
    /// <summary>登记引用时用的应用标识：名单库窗口据此显示「哪个应用引用了哪一版」。</summary>
    public const string AppKey = "formledger";

    /// <summary>存入名单库时写进备注的应用名。</summary>
    public const string AppLabel = "制式";

    /// <summary>制式的学生 → 名单库条目。制式只有学号 / 姓名 / 性别 / 小组四个字段，其余留空。</summary>
    public static RosterEntry ToEntry(FormStudent student)
    {
        ArgumentNullException.ThrowIfNull(student);

        return new RosterEntry(
            Text(student.Name),
            Text(student.Number),
            RosterEntry.NormalizeGender(student.Gender),
            OriginalGroup: Text(student.Group));
    }

    public static IReadOnlyList<RosterEntry> ToEntries(IReadOnlyList<FormStudent> students)
    {
        ArgumentNullException.ThrowIfNull(students);
        return students.Select(ToEntry).ToArray();
    }

    /// <summary>名单库条目 → 制式的学生（新建一条，身份是新的 Guid）。</summary>
    public static FormStudent ToStudent(RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return FormStudent.Create(
            Text(entry.Number),
            Text(entry.Name),
            RosterEntry.NormalizeGender(entry.Gender),
            Text(entry.OriginalGroup));
    }

    /// <summary>
    /// 名单库的某个版本 → 制式名单。班级名默认用版本自带的；传了 <paramref name="className"/> 就用传进来的。
    /// 名单库里出现没有姓名的条目时整份拒绝（不悄悄丢掉半截名单）。
    /// </summary>
    public static FormRoster ToRoster(RosterSnapshot snapshot, string? className = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var students = new List<FormStudent>(snapshot.Entries.Count);
        for (var index = 0; index < snapshot.Entries.Count; index++)
        {
            var entry = snapshot.Entries[index];
            if (entry is null || Text(entry.Name).Length == 0)
                throw new FormLedgerException($"名单库里第 {index + 1} 位学生没有姓名，没有套用这份名单。");

            students.Add(ToStudent(entry));
        }

        var name = className is null ? Text(snapshot.ClassName) : Text(className);
        return new FormRoster(name, students);
    }

    /// <summary>
    /// 用制式当前的实际名单拼出「当前引用的那一版」，交给升级确认页做差异。
    /// 顺序必须与制式里的名单一致——升级方案是按索引套用的。
    /// </summary>
    public static RosterSnapshot ToCurrentSnapshot(RosterLink link, IReadOnlyList<FormStudent> students)
    {
        ArgumentNullException.ThrowIfNull(link);
        return link.ToSnapshot(ToEntries(students));
    }

    /// <summary>
    /// 把老师确认过的升级方案套回制式名单：
    /// <see cref="RosterUpgradePlan.Pairs"/> 里的旧学生**保留原有身份（Guid）**、只更新字段；
    /// <see cref="RosterUpgradePlan.RemovedOldIndexes"/> 连同它的映射一起移除；
    /// <see cref="RosterUpgradePlan.AddedNewIndexes"/> 新建。顺序按名单库新版本走。
    /// 方案没覆盖到任何一位学生（索引越界、重复、遗漏）都整份拒绝，当前名单保持原样。
    /// </summary>
    public static FormRoster ApplyUpgrade(FormRoster current, RosterSnapshot target, RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        var oldStudents = current.Students;
        var newEntries = target.Entries;
        var oldByNew = new Dictionary<int, int>();
        var oldHandled = new bool[oldStudents.Count];

        foreach (var pair in plan.Pairs)
        {
            if (pair.OldIndex < 0 || pair.OldIndex >= oldStudents.Count
                || pair.NewIndex < 0 || pair.NewIndex >= newEntries.Count)
            {
                throw new FormLedgerException("升级方案里的序号超出名单范围，当前名单没有改动。");
            }

            if (oldHandled[pair.OldIndex] || oldByNew.ContainsKey(pair.NewIndex))
                throw new FormLedgerException("升级方案里同一名学生出现了两次，当前名单没有改动。");

            oldHandled[pair.OldIndex] = true;
            oldByNew[pair.NewIndex] = pair.OldIndex;
        }

        var added = new HashSet<int>();
        foreach (var index in plan.AddedNewIndexes)
        {
            if (index < 0 || index >= newEntries.Count)
                throw new FormLedgerException("升级方案里的序号超出名单范围，当前名单没有改动。");
            if (oldByNew.ContainsKey(index) || !added.Add(index))
                throw new FormLedgerException("升级方案里同一名学生出现了两次，当前名单没有改动。");
        }

        foreach (var index in plan.RemovedOldIndexes)
        {
            if (index < 0 || index >= oldStudents.Count)
                throw new FormLedgerException("升级方案里的序号超出名单范围，当前名单没有改动。");
            if (oldHandled[index])
                throw new FormLedgerException("升级方案里同一名学生既延续又移除，当前名单没有改动。");

            oldHandled[index] = true;
        }

        for (var index = 0; index < oldHandled.Length; index++)
        {
            if (!oldHandled[index])
                throw new FormLedgerException("升级方案没有覆盖当前名单里的每一位学生，当前名单没有改动。");
        }

        var students = new List<FormStudent>(newEntries.Count);
        for (var newIndex = 0; newIndex < newEntries.Count; newIndex++)
        {
            var entry = newEntries[newIndex];
            if (entry is null || Text(entry.Name).Length == 0)
                throw new FormLedgerException($"名单库新版本里第 {newIndex + 1} 位学生没有姓名，当前名单没有改动。");

            if (oldByNew.TryGetValue(newIndex, out var oldIndex))
            {
                students.Add(oldStudents[oldIndex] with
                {
                    Number = Text(entry.Number),
                    Name = Text(entry.Name),
                    Gender = RosterEntry.NormalizeGender(entry.Gender),
                    Group = Text(entry.OriginalGroup),
                });
            }
            else if (added.Contains(newIndex))
            {
                students.Add(ToStudent(entry));
            }
            else
            {
                throw new FormLedgerException("升级方案没有覆盖名单库新版本里的每一位学生，当前名单没有改动。");
            }
        }

        // 名单来自名单库，没有「导入的名单文件」可保护：来源路径必须清掉。
        return current with { Students = students, SourcePath = null };
    }

    /// <summary>
    /// 名单库条目里制式用不到的字段（身高 / 视力 / 成绩 / 备注）确实有值时，给老师一句提醒。
    /// 制式的表格只取学号、姓名、性别与小组；没有这些字段时返回 null。
    /// </summary>
    public static string? DroppedFieldsWarning(IReadOnlyList<RosterEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var dropped = new List<string>();
        if (entries.Any(entry => entry?.Height is not null)) dropped.Add("身高");
        if (entries.Any(entry => entry?.Vision is not null)) dropped.Add("视力");
        if (entries.Any(entry => entry?.Score is not null)) dropped.Add("成绩");
        if (entries.Any(entry => Text(entry?.Notes).Length > 0)) dropped.Add("备注");

        return dropped.Count == 0
            ? null
            : $"名单库里的{string.Join("、", dropped)}不会进入制式的表格：制式只取学号、姓名、性别与小组。";
    }

    private static string Text(string? value) => value?.Trim() ?? string.Empty;
}
