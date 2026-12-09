using System.Globalization;
using ClosedXML.Excel;
using GradeWeave.Core.Models;
using GradeWeave.Core.Timetable;

namespace TeachCraft.PerfBench.Corpus;

public static class GradeWeaveCorpus
{
    public const string FileName = "WeavePerfWorkbook.xlsx";
    public const string SchoolName = "示例中学";
    public const string GradeName = "九年级";
    public const string TermName = "2026年秋季学期";

    private static readonly (string Name, int Hours, int BaselineTeachers)[] SubjectSpecs =
    [
        ("语文", 6, 10),
        ("数学", 6, 10),
        ("英语", 6, 10),
        ("物理", 4, 8),
        ("化学", 3, 6),
        ("道法", 3, 5),
        ("历史", 3, 5),
        ("体育", 3, 6),
        ("劳动", 1, 2),
    ];

    private static readonly int[] ChemistryGapClasses = [6, 14];
    private static readonly string[] DayNames = ["星期一", "星期二", "星期三", "星期四", "星期五"];

    private static readonly string[] Surnames =
    [
        "郑", "冯", "曹", "袁", "潘", "范", "彭", "韦",
        "方", "孟", "姚", "贺", "卢", "严", "黎", "童",
    ];

    private static readonly string[] GivenNames =
    [
        "承宇", "泽川", "书言", "观棋", "立诚", "和光", "怀瑾", "抱朴",
        "含章", "慎行", "静姝", "婉清", "望之", "亦舟", "沐言", "疏朗",
    ];

    private static readonly int[][] WeekTemplate =
    [
        [0, 1, 2, 3, 0, 4, 6],
        [0, 1, 2, 3, 1, 5, 7],
        [0, 1, 2, 2, 4, 6, 7],
        [0, 1, 2, 3, 5, 6, 8],
        [0, 1, 2, 3, 4, 5, 7],
    ];

    private const string MeetingNoteText =
        "会议活动备注：每周科组活动安排（集备或公开课）：周二上午语文科组，下午数学科组；" +
        "周三上午英语科组，周三下午物理科组；周四上午化学科组、道法科组，下午历史科组；" +
        "周五上午体育科组、劳动科组。科组长、备课组长会议，周二6、7节。" +
        "班主任会议，周一6、7节。周五上午校办会、行政会、年级管委会。";

    public static WeaveProject BuildScaleProject(int classes = 20)
    {
        int[] teacherCounts = classes <= 20
            ? [10, 10, 10, 8, 6, 5, 5, 6, 2]   // 62 teachers
            : [19, 19, 19, 15, 12, 10, 10, 12, 4]; // 120 teachers

        var project = new WeaveProject { SchoolName = SchoolName, GradeName = GradeName, TermName = "示例学期" };

        for (var i = 0; i < SubjectSpecs.Length; i++)
        {
            project.Subjects.Add(new Subject
            {
                Id = "s" + (i + 1),
                Name = SubjectSpecs[i].Name,
                WeeklyHours = SubjectSpecs[i].Hours,
                IsMain = i < 3,
            });
        }

        var teacherIndex = 1;
        for (var s = 0; s < SubjectSpecs.Length; s++)
        {
            for (var t = 0; t < teacherCounts[s]; t++)
            {
                project.Teachers.Add(new Teacher
                {
                    Id = "t" + teacherIndex,
                    Name = $"教师{teacherIndex:000}",
                    Subject = SubjectSpecs[s].Name,
                    Roles = t == 0 && s == 0 ? ["班主任"] : s < 3 && t == 0 ? ["科组长"] : [],
                });
                teacherIndex++;
            }
        }

        var pools = SubjectSpecs
            .Select(spec => project.Teachers.Where(t => t.Subject == spec.Name).ToList())
            .ToArray();

        for (var c = 1; c <= classes; c++)
        {
            var classId = "c" + c;
            project.Classes.Add(new SchoolClass { Id = classId, Name = $"九（{c}）班", HeadTeacher = "教师001" });

            var teacherCursor = 0;
            for (var s = 0; s < SubjectSpecs.Length; s++)
            {
                if (s == 4 && (c == 6 || c == 14)) continue;

                var pool = pools[s];
                var teacher = pool[(c - 1 + teacherCursor) % pool.Count];
                project.Assignments.Add(new TeachingAssignment
                {
                    ClassId = classId,
                    SubjectId = "s" + (s + 1),
                    TeacherId = teacher.Id,
                    WeeklyHours = SubjectSpecs[s].Hours,
                });
                teacherCursor++;
            }
        }

        project.ResearchBlocks.AddRange(
        [
            new ResearchBlock { SubjectIds = ["s4", "s5"], DayIndex = 2, StartPeriod = 1, EndPeriod = 4 },
            new ResearchBlock { SubjectIds = ["s3"], DayIndex = 2, StartPeriod = 5, EndPeriod = 7 },
            new ResearchBlock { SubjectIds = ["s6", "s7"], DayIndex = 3, StartPeriod = 1, EndPeriod = 4 },
            new ResearchBlock { SubjectIds = ["s2"], DayIndex = 3, StartPeriod = 5, EndPeriod = 7 },
            new ResearchBlock { SubjectIds = ["s1"], DayIndex = 4, StartPeriod = 3, EndPeriod = 4 },
        ]);

        project.Timetable = WeaveTimetables.CreateDefault();
        TimetableService.Confirm(project);

        return project;
    }

    public static string WriteWeaveWorkbook(string directory, int classes = 20, int teachers = 62)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);

        var namePool = BuildNamePool();
        var teacherCounts = SubjectSpecs.Select(s => s.BaselineTeachers).ToArray();
        var teacherList = new List<(string Name, string Subject, int SubjectIndex)>(teachers);
        var teacherStart = new int[SubjectSpecs.Length];
        for (var s = 0; s < SubjectSpecs.Length; s++)
        {
            teacherStart[s] = teacherList.Count;
            for (var i = 0; i < teacherCounts[s]; i++)
            {
                var name = namePool[teacherList.Count * 37 % namePool.Count];
                teacherList.Add((name, SubjectSpecs[s].Name, s));
            }
        }

        var assigned = new (string Name, string Subject, int SubjectIndex)?[classes + 1][];
        for (var c = 0; c <= classes; c++)
            assigned[c] = new (string, string, int)?[SubjectSpecs.Length];

        for (var s = 0; s < SubjectSpecs.Length; s++)
        {
            var participants = Enumerable.Range(1, classes)
                .Where(c => !(s == 4 && ChemistryGapClasses.Contains(c)))
                .ToArray();
            var count = teacherCounts[s];
            for (var pos = 0; pos < participants.Length; pos++)
                assigned[participants[pos]][s] = teacherList[teacherStart[s] + pos * count / participants.Length];
        }

        var classRows = new List<(int Number, string Name, string Head, (string Name, string Subject, int SubjectIndex)?[] Teachers)>(classes);
        for (var c = 1; c <= classes; c++)
        {
            var ts = assigned[c];
            var head = ts[c % 2 == 1 ? 0 : 1]!.Value.Name;
            classRows.Add((c, $"九（{c}）班", head, ts));
        }

        using var workbook = new XLWorkbook();

        // 分工表
        var staffing = workbook.AddWorksheet("分工表");
        var cols = 2 + SubjectSpecs.Length;
        staffing.Range(1, 1, 1, cols).Merge().FirstCell().Value =
            $"{SchoolName} {GradeName} {TermName} 年级课表教师分工表";
        staffing.Cell(2, 1).Value = "班级";
        staffing.Cell(2, 2).Value = "班主任";
        for (var s = 0; s < SubjectSpecs.Length; s++)
            staffing.Cell(2, 3 + s).Value = SubjectSpecs[s].Name;
        var row = 3;
        foreach (var item in classRows)
        {
            staffing.Cell(row, 1).Value = item.Name;
            staffing.Cell(row, 2).Value = item.Head;
            for (var s = 0; s < SubjectSpecs.Length; s++)
            {
                if (item.Teachers[s] is { } t)
                    staffing.Cell(row, 3 + s).Value = t.Name;
            }
            row++;
        }
        staffing.Cell(row, 1).Value = "课时";
        for (var s = 0; s < SubjectSpecs.Length; s++)
            staffing.Cell(row, 3 + s).Value = SubjectSpecs[s].Hours;

        // 确认表
        var confirm = workbook.AddWorksheet("确认表");
        string[] headers = ["序号", "姓名", "学科", "兼职岗位", "任教班级", "学科周课时", "联系电话"];
        for (var i = 0; i < headers.Length; i++)
            confirm.Cell(1, i + 1).Value = headers[i];
        row = 2;
        foreach (var t in teacherList)
        {
            var ordinal = row - 1;
            var roles = new List<string>();
            if (classRows.Any(c => c.Head == t.Name)) roles.Add("班主任");
            if (teacherList.First(x => x.SubjectIndex == t.SubjectIndex).Name == t.Name) roles.Add("科组长");
            if (teacherList[0].Name == t.Name) roles.Add("年级长");
            var classNames = string.Join("、", classRows
                .Where(c => c.Teachers[t.SubjectIndex]?.Name == t.Name)
                .Select(c => c.Name));

            confirm.Cell(row, 1).Value = ordinal;
            confirm.Cell(row, 2).Value = t.Name;
            confirm.Cell(row, 3).Value = t.Subject;
            confirm.Cell(row, 4).Value = string.Join('/', roles);
            confirm.Cell(row, 5).Value = classNames;
            confirm.Cell(row, 6).Value = SubjectSpecs[t.SubjectIndex].Hours;
            confirm.Cell(row, 7).Value = "000-0000-" + ordinal.ToString("0000", CultureInfo.InvariantCulture);
            row++;
        }

        // 课程表
        var sched = workbook.AddWorksheet("课程表");
        var lastCol = 1 + 5 * 10;
        sched.Range(1, 1, 1, lastCol).Merge().FirstCell().Value =
            $"{SchoolName} {GradeName} {TermName} 课程表";
        sched.Cell(2, 1).Value = "班级";
        for (var day = 0; day < 5; day++)
        {
            var start = 2 + day * 10;
            var hdr = sched.Range(2, start, 2, start + 9);
            hdr.Merge();
            hdr.FirstCell().Value = DayNames[day];
            for (var p = 1; p <= 7; p++) sched.Cell(3, start + p - 1).Value = p;
            sched.Cell(3, start + 7).Value = "课后服务1";
            sched.Cell(3, start + 8).Value = "课后服务2";
            sched.Cell(3, start + 9).Value = "晚修";
        }
        row = 4;
        foreach (var item in classRows)
        {
            sched.Cell(row, 1).Value = item.Name;
            for (var day = 0; day < 5; day++)
            {
                var start = 2 + day * 10;
                for (var p = 1; p <= 7; p++)
                {
                    var t = item.Teachers[WeekTemplate[day][p - 1]];
                    if (t is null) continue;
                    sched.Cell(row, start + p - 1).Value = t.Value.Subject + t.Value.Name;
                }
            }
            row++;
        }
        sched.Cell(row + 1, 1).Value = MeetingNoteText;

        workbook.SaveAs(path);
        return path;
    }

    private static List<string> BuildNamePool()
    {
        var names = new List<string>(Surnames.Length * GivenNames.Length);
        foreach (var s in Surnames)
            foreach (var g in GivenNames)
                names.Add(s + g);
        return names;
    }
}
