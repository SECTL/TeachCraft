using Homework.Core.Models;
using TeachCraft.Roster;

namespace Homework.Core.Roster;

/// <summary>
/// 升级方案套用后的名单：班级、学生，以及被移除的学生 Id（批次据此清掉页匹配）。
/// </summary>
public sealed record HomeworkRosterUpgrade(
    IReadOnlyList<HomeworkClass> Classes,
    IReadOnlyList<HomeworkStudent> Students,
    IReadOnlyList<Guid> RemovedStudentIds);

/// <summary>
/// 辑册与本机名单库之间的桥：字段换算、引用登记用的应用标识，以及把升级方案套回批次名单。
/// 只做本机内存里的换算——不读写名单库文件、不扫描别的应用的数据、也不联网。
/// <para>
/// 班级名走条目的「原小组」字段：一份名单库里可以装多个班，辑册按首次出现顺序还原成班级。
/// 辑册只取姓名 / 学号 / 班级，其余字段（性别、身高、视力、成绩、备注）不进入批次。
/// </para>
/// </summary>
public static class HomeworkRosterLibrary
{
    /// <summary>登记引用时用的应用标识：名单库窗口据此显示「哪个应用引用了哪一版」。</summary>
    public const string AppKey = "homework";

    /// <summary>存入名单库时写进备注的应用名。</summary>
    public const string AppLabel = "辑册";

    private const string FallbackClassName = "未分班";

    /// <summary>批次里的一名学生 → 名单库条目。班级名写进「原小组」，其余字段留空。</summary>
    public static RosterEntry ToEntry(HomeworkStudent student, string className)
    {
        ArgumentNullException.ThrowIfNull(student);

        return new RosterEntry(
            RosterText.Clean(student.Name),
            RosterText.Clean(student.Number),
            OriginalGroup: RosterText.Clean(className));
    }

    /// <summary>
    /// 批次名单 → 名单库条目。顺序就是 <paramref name="students"/> 的顺序：
    /// 升级方案是按索引套用的，顺序必须与应用里的名单一致。
    /// </summary>
    public static IReadOnlyList<RosterEntry> ToEntries(
        IReadOnlyList<HomeworkClass> classes,
        IReadOnlyList<HomeworkStudent> students)
    {
        ArgumentNullException.ThrowIfNull(classes);
        ArgumentNullException.ThrowIfNull(students);

        var classNames = classes.ToDictionary(cls => cls.Id, cls => cls.Name);
        return students
            .Select(student => ToEntry(
                student,
                classNames.TryGetValue(student.ClassId, out var name) ? name : string.Empty))
            .ToArray();
    }

    /// <summary>
    /// 用批次当前的实际名单拼出「当前引用的那一版」，交给升级确认页做差异。
    /// 顺序必须与批次里的名单一致——升级方案是按索引套用的。
    /// </summary>
    public static RosterSnapshot ToCurrentSnapshot(
        RosterLink link,
        IReadOnlyList<HomeworkClass> classes,
        IReadOnlyList<HomeworkStudent> students)
    {
        ArgumentNullException.ThrowIfNull(link);
        return link.ToSnapshot(ToEntries(classes, students));
    }

    /// <summary>存入名单库时预填的班级名：只有一个班时用它的名字，多个班留空（各班写在条目里）。</summary>
    public static string DefaultClassName(IReadOnlyList<HomeworkClass> classes)
    {
        ArgumentNullException.ThrowIfNull(classes);
        return classes.Count == 1 ? RosterText.Clean(classes[0].Name) : string.Empty;
    }

    /// <summary>
    /// 名单库的某个版本 → 辑册既有的名单导入结果。班级按首次出现顺序，学生与班级都带新 Guid，
    /// 学生顺序与名单库里的顺序完全一致。名单库里出现没有姓名的条目时整份拒绝（不悄悄丢掉半截名单）。
    /// </summary>
    public static RosterImportResult ToRosterImportResult(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var classes = new List<HomeworkClass>();
        var classByKey = new Dictionary<string, HomeworkClass>(StringComparer.Ordinal);
        var students = new List<HomeworkStudent>(snapshot.Entries.Count);

        for (var index = 0; index < snapshot.Entries.Count; index++)
        {
            var entry = snapshot.Entries[index];
            if (entry is null || RosterText.Clean(entry.Name).Length == 0)
                throw new HomeworkException($"名单库里第 {index + 1} 位学生没有姓名，没有套用这份名单。");

            var className = ClassNameOf(entry, snapshot.ClassName);
            var key = SharedRosterImport.NormalizeClassName(className);
            if (!classByKey.TryGetValue(key, out var homeworkClass))
            {
                homeworkClass = new HomeworkClass(Guid.NewGuid(), className);
                classByKey.Add(key, homeworkClass);
                classes.Add(homeworkClass);
            }

            students.Add(new HomeworkStudent(
                Guid.NewGuid(),
                homeworkClass.Id,
                RosterText.Clean(entry.Number),
                RosterText.Clean(entry.Name)));
        }

        return new RosterImportResult(classes, students, Array.Empty<string>(), 0);
    }

    /// <summary>
    /// 把老师确认过的升级方案套回批次名单：
    /// <see cref="RosterUpgradePlan.Pairs"/> 里的旧学生**保留原有身份（Guid）**、只更新字段
    /// （页匹配与批改结果都还挂在它身上）；<see cref="RosterUpgradePlan.RemovedOldIndexes"/> 连同它的映射一起移除；
    /// <see cref="RosterUpgradePlan.AddedNewIndexes"/> 新建。顺序按名单库新版本走。
    /// 方案没覆盖到任何一位学生（索引越界、重复、遗漏）都整份拒绝，当前名单保持原样。
    /// </summary>
    public static HomeworkRosterUpgrade ApplyUpgrade(
        IReadOnlyList<HomeworkClass> classes,
        IReadOnlyList<HomeworkStudent> students,
        RosterSnapshot target,
        RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(classes);
        ArgumentNullException.ThrowIfNull(students);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        var newEntries = target.Entries;
        var oldByNew = new Dictionary<int, int>();
        var oldHandled = new bool[students.Count];

        foreach (var pair in plan.Pairs)
        {
            if (pair.OldIndex < 0 || pair.OldIndex >= students.Count
                || pair.NewIndex < 0 || pair.NewIndex >= newEntries.Count)
            {
                throw new HomeworkException("升级方案里的序号超出名单范围，当前名单没有改动。");
            }

            if (oldHandled[pair.OldIndex] || oldByNew.ContainsKey(pair.NewIndex))
                throw new HomeworkException("升级方案里同一名学生出现了两次，当前名单没有改动。");

            oldHandled[pair.OldIndex] = true;
            oldByNew[pair.NewIndex] = pair.OldIndex;
        }

        var added = new HashSet<int>();
        foreach (var index in plan.AddedNewIndexes)
        {
            if (index < 0 || index >= newEntries.Count)
                throw new HomeworkException("升级方案里的序号超出名单范围，当前名单没有改动。");
            if (oldByNew.ContainsKey(index) || !added.Add(index))
                throw new HomeworkException("升级方案里同一名学生出现了两次，当前名单没有改动。");
        }

        var removed = new List<int>();
        var removedSeen = new HashSet<int>();
        foreach (var index in plan.RemovedOldIndexes)
        {
            if (index < 0 || index >= students.Count)
                throw new HomeworkException("升级方案里的序号超出名单范围，当前名单没有改动。");
            if (oldHandled[index])
                throw new HomeworkException("升级方案里同一名学生既延续又移除，当前名单没有改动。");
            if (!removedSeen.Add(index))
                throw new HomeworkException("升级方案里同一名学生出现了两次，当前名单没有改动。");

            oldHandled[index] = true;
            removed.Add(index);
        }

        for (var index = 0; index < oldHandled.Length; index++)
        {
            if (!oldHandled[index])
                throw new HomeworkException("升级方案没有覆盖当前名单里的每一位学生，当前名单没有改动。");
        }

        // 班级：沿用同名旧班级的 Id（界面筛选还认它），新班级名新建；顺序按新版本里首次出现的顺序。
        var oldClassIdByKey = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var cls in classes)
            oldClassIdByKey.TryAdd(SharedRosterImport.NormalizeClassName(cls.Name), cls.Id);

        var newClasses = new List<HomeworkClass>();
        var classIdByKey = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var newStudents = new List<HomeworkStudent>(newEntries.Count);

        for (var newIndex = 0; newIndex < newEntries.Count; newIndex++)
        {
            var entry = newEntries[newIndex];
            if (entry is null || RosterText.Clean(entry.Name).Length == 0)
                throw new HomeworkException($"名单库新版本里第 {newIndex + 1} 位学生没有姓名，当前名单没有改动。");

            var className = ClassNameOf(entry, target.ClassName);
            var key = SharedRosterImport.NormalizeClassName(className);
            if (!classIdByKey.TryGetValue(key, out var classId))
            {
                classId = oldClassIdByKey.TryGetValue(key, out var existing) ? existing : Guid.NewGuid();
                classIdByKey.Add(key, classId);
                newClasses.Add(new HomeworkClass(classId, className));
            }

            var name = RosterText.Clean(entry.Name);
            var number = RosterText.Clean(entry.Number);

            if (oldByNew.TryGetValue(newIndex, out var oldIndex))
            {
                newStudents.Add(students[oldIndex] with
                {
                    ClassId = classId,
                    Number = number,
                    Name = name,
                });
            }
            else if (added.Contains(newIndex))
            {
                newStudents.Add(new HomeworkStudent(Guid.NewGuid(), classId, number, name));
            }
            else
            {
                throw new HomeworkException("升级方案没有覆盖名单库新版本里的每一位学生，当前名单没有改动。");
            }
        }

        return new HomeworkRosterUpgrade(
            newClasses,
            newStudents,
            removed.Select(index => students[index].Id).ToArray());
    }

    /// <summary>
    /// 名单库条目里辑册用不到的字段（性别 / 身高 / 视力 / 成绩 / 备注）确实有值时，给老师一句提醒。
    /// 辑册只取姓名、学号与班级；没有这些字段时返回 null。
    /// </summary>
    public static string? DroppedFieldsWarning(IReadOnlyList<RosterEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var dropped = new List<string>();
        if (entries.Any(entry => RosterEntry.NormalizeGender(entry?.Gender).Length > 0)) dropped.Add("性别");
        if (entries.Any(entry => entry?.Height is not null)) dropped.Add("身高");
        if (entries.Any(entry => entry?.Vision is not null)) dropped.Add("视力");
        if (entries.Any(entry => entry?.Score is not null)) dropped.Add("成绩");
        if (entries.Any(entry => RosterText.Clean(entry?.Notes).Length > 0)) dropped.Add("备注");

        return dropped.Count == 0
            ? null
            : $"名单库里的{string.Join("、", dropped)}不会进入辑册的名单：辑册只取姓名、学号与班级。";
    }

    /// <summary>条目所在的班级：优先用条目自己的「原小组」，其次用版本自带的班级名，都没有归入「未分班」。</summary>
    private static string ClassNameOf(RosterEntry entry, string? snapshotClassName)
    {
        var name = RosterText.Clean(entry.OriginalGroup);
        if (name.Length == 0) name = RosterText.Clean(snapshotClassName);
        return name.Length == 0 ? FallbackClassName : name;
    }
}
