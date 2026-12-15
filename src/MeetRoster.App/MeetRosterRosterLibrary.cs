using MeetRoster.Core.Import;
using MeetRoster.Core.Models;
using TeachCraft.Roster;
using LibraryEntry = TeachCraft.Roster.RosterEntry;
using MeetEntry = MeetRoster.Core.Import.RosterEntry;

namespace MeetRoster.App;

/// <summary>
/// 竞名 ↔ 本机名单库的纯映射：只做字段换算，不读盘、不联网、不碰界面。
/// <para>
/// 竞名的名单只用来「添加运动员时按名单挑选」，所以两边能对上的是姓名与性别：
/// 名单库存「男 / 女」，竞名存「男子 / 女子」。号码布是运动会号码、不是学号，**不**塞进名单库的学号列。
/// </para>
/// </summary>
internal static class MeetRosterRosterLibrary
{
    /// <summary>名单库引用登记用的应用键（进程内，不落盘）。</summary>
    public const string AppKey = "meetroster";

    /// <summary>存入名单库时写进备注的应用名。</summary>
    public const string AppLabel = "竞名";

    /// <summary>名单库的一份名单（某个具体版本）→ 竞名的名单条目；整份名单按名单库的班级名归班。</summary>
    public static IReadOnlyList<MeetEntry> ToRosterEntries(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var className = snapshot.ClassName?.Trim() ?? string.Empty;
        var entries = new List<MeetEntry>(snapshot.Entries.Count);
        foreach (var entry in snapshot.Entries)
        {
            var name = entry.CleanName;
            if (name.Length == 0) continue;

            entries.Add(new MeetEntry(name, ToMeetGender(entry.Gender), className));
        }

        return entries;
    }

    /// <summary>竞名的运动员 → 名单库条目；顺序与报名表一致，姓名原样保留。</summary>
    public static IReadOnlyList<LibraryEntry> ToLibraryEntries(IEnumerable<Athlete> athletes)
    {
        ArgumentNullException.ThrowIfNull(athletes);

        var entries = new List<LibraryEntry>();
        foreach (var athlete in athletes)
        {
            var name = athlete.Name?.Trim() ?? string.Empty;
            if (name.Length == 0) continue;

            entries.Add(new LibraryEntry(
                name,
                Number: string.Empty,
                Gender: ToLibraryGender(athlete.Gender),
                Notes: string.IsNullOrWhiteSpace(athlete.Bib) ? string.Empty : $"号码布 {athlete.Bib.Trim()}"));
        }

        return entries;
    }

    /// <summary>名单库性别（男 / 女 / 空）→ 竞名性别（男子 / 女子 / 空）。认不出就留空，由竞名按默认录入并提示。</summary>
    public static string ToMeetGender(string? gender) => LibraryEntry.NormalizeGender(gender) switch
    {
        "男" => "男子",
        "女" => "女子",
        _ => string.Empty,
    };

    /// <summary>竞名性别（男子 / 女子）→ 名单库性别（男 / 女）；认不出的原样交给名单库清洗。</summary>
    public static string ToLibraryGender(string? gender) => gender?.Trim() switch
    {
        "男子" => "男",
        "女子" => "女",
        _ => LibraryEntry.NormalizeGender(gender),
    };
}
