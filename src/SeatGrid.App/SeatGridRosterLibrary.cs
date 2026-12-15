using SeatGrid.Core.Models;
using TeachCraft.Roster;

namespace SeatGrid.App;

/// <summary>
/// 归位与本机名单库之间的桥：字段换算、引用登记用的应用标识，以及把升级方案套回学生模型。
/// 只做本机内存里的换算——不读写名单库文件、不扫描别的应用的数据、也不联网。
/// </summary>
public static class SeatGridRosterLibrary
{
    /// <summary>登记引用时用的应用标识：名单库窗口据此显示「哪个应用引用了哪一版」。</summary>
    public const string AppKey = "seatgrid";

    /// <summary>存入名单库时写进备注的应用名。</summary>
    public const string AppLabel = "归位";

    /// <summary>归位的学生 → 名单库条目。字段原样带过去，学号保留前导零。</summary>
    public static RosterEntry ToEntry(Student student)
    {
        ArgumentNullException.ThrowIfNull(student);

        return new RosterEntry(
            Text(student.Name),
            Text(student.Number),
            GenderLabel(student.Gender),
            student.Height,
            student.Vision,
            student.Score,
            Text(student.Notes),
            Text(student.OriginalGroup));
    }

    public static IReadOnlyList<RosterEntry> ToEntries(IReadOnlyList<Student> students)
    {
        ArgumentNullException.ThrowIfNull(students);
        return students.Select(ToEntry).ToArray();
    }

    /// <summary>名单库条目 → 归位的学生（新建一条，身份是新的 Guid）。</summary>
    public static Student ToStudent(RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return new Student
        {
            Name = Text(entry.Name),
            Number = Text(entry.Number),
            Gender = ParseGender(entry.Gender),
            Height = entry.Height,
            Vision = entry.Vision,
            Score = entry.Score,
            Notes = Text(entry.Notes),
            OriginalGroup = Text(entry.OriginalGroup),
        };
    }

    /// <summary>用新版本的字段更新一个保留下来的旧学生（Id 不变，座位与约束都还挂在它身上）。</summary>
    public static void UpdateModel(Student model, RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(entry);

        model.Name = Text(entry.Name);
        model.Number = Text(entry.Number);
        model.Gender = ParseGender(entry.Gender);
        model.Height = entry.Height;
        model.Vision = entry.Vision;
        model.Score = entry.Score;
        model.Notes = Text(entry.Notes);
        model.OriginalGroup = Text(entry.OriginalGroup);
    }

    private static Gender ParseGender(string? value) => RosterEntry.NormalizeGender(value) switch
    {
        "男" => Gender.Male,
        "女" => Gender.Female,
        _ => Gender.Unknown,
    };

    private static string GenderLabel(Gender gender) => gender switch
    {
        Gender.Male => "男",
        Gender.Female => "女",
        _ => string.Empty,
    };

    private static string Text(string? value) => value?.Trim() ?? string.Empty;
}
