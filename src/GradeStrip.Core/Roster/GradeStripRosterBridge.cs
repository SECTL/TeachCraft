using GradeStrip.Core.Import;
using GradeStrip.Core.Model;
using TeachCraft.Roster;

namespace GradeStrip.Core.Roster;

/// <summary>
/// 分晓成绩表与本机名单库的纯映射：只做字段换算与核对，不读盘、不联网、不碰界面。
/// 成绩表里没有性别列，不猜，性别一律留空；考号当作名单库的学号，成绩表没有考号时学号留空。
/// 总分只在存入名单库时带上，核对时不带——每次考试总分都会变，带上它会让每一行都变成「字段变了」。
/// </summary>
public static class GradeStripRosterBridge
{
    /// <summary>名单库引用登记用的应用键（进程内，不落盘）。</summary>
    public const string AppKey = "gradestrip";

    /// <summary>存入名单库时写进备注的应用名。</summary>
    public const string AppLabel = "分晓";

    /// <summary>
    /// 成绩表里的学生 → 名单库条目。<paramref name="className"/> 为空或「全年级」时取全表。
    /// 顺序与成绩表一致，姓名原样保留，没有姓名的行跳过。
    /// </summary>
    public static IReadOnlyList<RosterEntry> ToEntries(
        ExamData exam,
        string? className = null,
        bool includeScore = true)
    {
        ArgumentNullException.ThrowIfNull(exam);

        var entries = new List<RosterEntry>();
        foreach (var student in exam.FilterByClass(className).Students)
        {
            var name = student.Name?.Trim() ?? string.Empty;
            if (name.Length == 0) continue;

            entries.Add(new RosterEntry(
                name,
                Number: student.ExamNo?.Trim() ?? string.Empty,
                Gender: string.Empty,
                Score: includeScore ? student.Total.Score : null));
        }

        return entries;
    }

    /// <summary>存入名单库时预填的名称：优先班级名，其次考试名。</summary>
    public static string SuggestRosterName(ExamData exam, string? className = null)
    {
        ArgumentNullException.ThrowIfNull(exam);

        var specific = SpecificClass(className);
        if (specific.Length > 0) return specific;
        if (!string.IsNullOrWhiteSpace(exam.ClassName)) return exam.ClassName.Trim();
        if (!string.IsNullOrWhiteSpace(exam.ExamName)) return exam.ExamName.Trim();
        return "分晓名单";
    }

    /// <summary>存入名单库时预填的班级名；全年级且成绩表没有班级名时留空。</summary>
    public static string SuggestClassName(ExamData exam, string? className = null)
    {
        ArgumentNullException.ThrowIfNull(exam);

        var specific = SpecificClass(className);
        if (specific.Length > 0) return specific;
        return string.IsNullOrWhiteSpace(exam.ClassName) ? string.Empty : exam.ClassName.Trim();
    }

    /// <summary>
    /// 名单核对：名单库那份名单是「旧」，成绩表是「新」。
    /// Removed = 名单库里有、成绩表里没有；Added = 成绩表里有、名单库里没有；Suspected = 需要老师核对。
    /// 核对只读：不动成绩表，也不改名单库。
    /// </summary>
    public static RosterDiff Compare(ExamData exam, RosterSnapshot roster, string? className = null)
    {
        ArgumentNullException.ThrowIfNull(exam);
        ArgumentNullException.ThrowIfNull(roster);

        // 名单库那侧可能带着总分（分晓存入时写上了）：核对不比总分，否则每次考试都报「字段变了」。
        var previous = roster.Entries.Select(entry => entry with { Score = null }).ToArray();
        return RosterDiff.Compute(previous, ToEntries(exam, className, includeScore: false));
    }

    /// <summary>
    /// 需要老师逐条核对的行（同名且无法确认是同一个人）。**不合并、不猜**：
    /// 这些行必须原样留着，由老师确认。
    /// </summary>
    public static IReadOnlyList<string> AmbiguousNames(
        ExamData exam,
        RosterSnapshot roster,
        string? className = null) =>
        Compare(exam, roster, className).Suspected
            .Select(change => (change.NewEntry ?? change.OldEntry)?.CleanName ?? string.Empty)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>把一次核对结果写成给老师看的一句话；姓名最多列 <paramref name="maxNames"/> 个。</summary>
    public static string Describe(RosterDiff diff, int maxNames = 5)
    {
        ArgumentNullException.ThrowIfNull(diff);

        if (!diff.HasChanges) return "名单核对：成绩表与名单库完全一致。";

        var parts = new List<string>();
        if (diff.Removed.Count > 0)
            parts.Add($"名单库里有、成绩表里没有 {diff.Removed.Count} 人（{Names(diff.Removed, maxNames)}）");
        if (diff.Added.Count > 0)
            parts.Add($"成绩表里有、名单库里没有 {diff.Added.Count} 人（{Names(diff.Added, maxNames)}）");
        if (diff.Suspected.Count > 0)
        {
            var names = diff.Suspected
                .Select(change => (change.NewEntry ?? change.OldEntry)?.CleanName ?? string.Empty)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Take(Math.Max(1, maxNames))
                .ToList();
            var suffix = diff.Suspected.Count > names.Count ? " 等" : string.Empty;
            parts.Add($"另有 {diff.Suspected.Count} 项疑似同一人（{string.Join("、", names)}{suffix}），需要逐条核对");
        }

        var changed = diff.Matched.Count(change => change.FieldChanges.Count > 0);
        if (changed > 0) parts.Add($"{changed} 人的姓名或考号与名单库不同");

        return "名单核对：" + string.Join("；", parts) + "。";
    }

    private static string Names(IReadOnlyList<RosterChange> changes, int maxNames)
    {
        var names = changes
            .Select(change => (change.NewEntry ?? change.OldEntry)?.CleanName ?? string.Empty)
            .Where(name => name.Length > 0)
            .Take(Math.Max(1, maxNames))
            .ToList();

        var text = string.Join("、", names);
        return changes.Count > names.Count ? $"{text} 等" : text;
    }

    private static string SpecificClass(string? className) =>
        string.IsNullOrWhiteSpace(className) || className == OverviewReportFilter.AllClasses
            ? string.Empty
            : className.Trim();
}
