using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeachCraft.Core.Classroom;

/// <summary>教室端座位格（经官方 SECTL 云或本机快照传输，允许含座号与学生姓名）。</summary>
public sealed record ClassroomSeatCell(
    int Row,
    int Col,
    int SeatNumber,
    string StudentName = "",
    string StudentNumber = "",
    bool Disabled = false);

/// <summary>教室端「归位 · 座位表」展示快照（日常 / 考场通用）。</summary>
public sealed record ClassroomSeatGridSnapshot(
    string ClassName,
    string Title,
    string Mode,
    string View,
    int Rows,
    int Columns,
    int Groups,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<ClassroomSeatCell> Seats,
    bool IsDemo = false);

/// <summary>课表单元格（教师与教室名称均可选）。</summary>
public sealed record ClassroomTimetableCell(
    int DayIndex,
    string Subject = "",
    string Teacher = "",
    string Room = "");

/// <summary>课表节次行。</summary>
public sealed record ClassroomPeriodRow(
    int Index,
    string Label,
    string TimeRange,
    string Kind,
    IReadOnlyList<ClassroomTimetableCell> Cells);

/// <summary>教室端「时序 · 课程表」单班课表快照。</summary>
public sealed record ClassroomClassBlockSnapshot(
    string Grade,
    string Term,
    string ClassName,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<string> Days,
    IReadOnlyList<ClassroomPeriodRow> Periods,
    bool IsDemo = false);

/// <summary>年级总览中的单班一天课节条目。</summary>
public sealed record ClassroomGradeCell(
    int DayIndex,
    int PeriodIndex,
    string Subject = "",
    string Teacher = "");

/// <summary>年级总览中的单个班级。</summary>
public sealed record ClassroomGradeClassRow(
    string ClassName,
    IReadOnlyList<ClassroomGradeCell> Cells);

/// <summary>教室端「织序 · 课表总览」快照。</summary>
public sealed record ClassroomGradeWeaveSnapshot(
    string ProjectTitle,
    string Grade,
    string Term,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<string> Days,
    IReadOnlyList<string> PeriodLabels,
    IReadOnlyList<ClassroomGradeClassRow> Classes,
    bool IsDemo = false);

/// <summary>作业提交单名学生条目（线上 state 固定 submitted / missing / pending）。</summary>
public sealed record ClassroomHomeworkEntry(
    string StudentName,
    string StudentNumber = "",
    string State = "missing",
    DateTimeOffset? RecordedAtUtc = null);

/// <summary>作业提交单科看板。</summary>
public sealed record ClassroomHomeworkSubject(
    string Subject,
    IReadOnlyList<ClassroomHomeworkEntry> Entries,
    DateTimeOffset UpdatedAtUtc);

/// <summary>教室端「作业登记」多科快照。</summary>
public sealed record ClassroomHomeworkBoardSnapshot(
    string ClassName,
    string Date,
    string ActiveSubject,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<ClassroomHomeworkSubject> Subjects,
    bool IsDemo = false);

/// <summary>跨教师端、C# 教室端与 Tauri 教室端共用的 JSON 序列化约定（camelCase）。</summary>
public static class ClassroomSnapshotJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
