using ClosedXML.Excel;
using GradeWeave.App;
using GradeWeave.Core.Export;
using GradeWeave.Core.Import;
using GradeWeave.Core.Models;
using GradeWeave.Core.Scheduling;
using GradeWeave.Core.Timetable;

namespace GradeWeave.Tests;

/// <summary>
/// M1 性能优化等价性与边界回归测试：覆盖调度器（含固定课/走班/教研会议/多方冲突）、
/// 不可用判定与岗位匹配、冲突分析全类型消息与排序、Excel 导出值与样式（Software/Reference）、
/// 以及导出预览异步取消安全。
/// </summary>
public sealed class OptimizationEquivalenceTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "GradeWeave.EquivalenceTests", Guid.NewGuid().ToString("N"));

    public OptimizationEquivalenceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Scheduler_WithFixedLessonsActivitiesAndTightConstraints_IsDeterministicAndValid()
    {
        var first = BuildRichProject();
        var second = BuildRichProject();

        foreach (var seed in new[] { 1, 42, 20261026 })
        {
            var run1 = first.Snapshot();
            var run2 = second.Snapshot();
            var res1 = new WeaveScheduler().Generate(run1, new ScheduleOptions
            {
                RandomSeed = seed,
                TimeLimit = TimeSpan.FromSeconds(10),
                MaxSameSubjectPerDay = 2,
                PreferMainMorning = true,
            });
            var res2 = new WeaveScheduler().Generate(run2, new ScheduleOptions
            {
                RandomSeed = seed,
                TimeLimit = TimeSpan.FromSeconds(10),
                MaxSameSubjectPerDay = 2,
                PreferMainMorning = true,
            });

            Assert.True(res1.Success);
            Assert.Equal(res1.TotalCount, res2.TotalCount);
            Assert.Equal(res1.PlacedCount, res2.PlacedCount);
            Assert.Equal(res1.Score, res2.Score);
            Assert.Equal(SignatureOf(run1), SignatureOf(run2));
            Assert.Empty(new ConflictAnalyzer().Analyze(run1));
        }
    }

    [Fact]
    public void Scheduler_OverConstrainedTeacher_ResolvesDeterministicallyByRemoval()
    {
        var project = new WeaveProject { SchoolName = "测试中学", GradeName = "九年级" };
        project.Timetable = WeaveTimetables.CreateDefault();
        TimetableService.Confirm(project);

        project.Subjects.Add(new Subject { Id = "s1", Name = "语文", WeeklyHours = 3, IsMain = true });
        project.Teachers.Add(new Teacher { Id = "t1", Name = "张老师", Subject = "语文" });

        // 4 个班全部由同一位教师上 3 节（共 12 节），且周 1-5 第 1-6 节全部开会不可排，
        // 仅剩每周 5 个可排时段，必然产生多方教师冲突并在收尾阶段确定性剔除。
        for (var c = 1; c <= 4; c++)
        {
            project.Classes.Add(new SchoolClass { Id = "c" + c, Name = $"九（{c}）班" });
            project.Assignments.Add(new TeachingAssignment
            {
                ClassId = "c" + c,
                SubjectId = "s1",
                TeacherId = "t1",
                WeeklyHours = 3,
            });
        }

        for (var day = 1; day <= 5; day++)
        {
            project.MeetingBlocks.Add(new MeetingBlock
            {
                Name = $"全体会{day}",
                DayIndex = day,
                StartPeriod = 1,
                EndPeriod = 6,
                AppliesToAllTeachers = true,
            });
        }

        var copy = project.Snapshot();
        var res1 = new WeaveScheduler().Generate(project, new ScheduleOptions
        {
            RandomSeed = 99,
            TimeLimit = TimeSpan.Zero,
        });
        var res2 = new WeaveScheduler().Generate(copy, new ScheduleOptions
        {
            RandomSeed = 99,
            TimeLimit = TimeSpan.Zero,
        });

        Assert.Equal(12, res1.TotalCount);
        Assert.Equal(5, res1.PlacedCount);
        Assert.Equal(SignatureOf(project), SignatureOf(copy));
    }

    [Fact]
    public void UnavailableReason_And_RoleMatcher_PreserveExactStringsAndEnumerablePaths()
    {
        var project = WeaveSamples.CreateDemo(4);
        project.ResearchBlocks.Add(new ResearchBlock
        {
            SubjectIds = ["s1"],
            DayIndex = 4,
            StartPeriod = 2,
            EndPeriod = 3,
        });
        project.MeetingBlocks.Add(new MeetingBlock
        {
            Name = "全体行政会",
            DayIndex = 5,
            StartPeriod = 7,
            EndPeriod = 7,
            AppliesToAllTeachers = true,
        });
        project.MeetingBlocks.Add(new MeetingBlock
        {
            Name = "教务主任会",
            DayIndex = 5,
            StartPeriod = 6,
            EndPeriod = 6,
            Roles = ["主任"],
        });

        Assert.Equal("教师不存在", project.UnavailableReason("t_missing", 1, 1));
        Assert.Equal("学科教研", project.UnavailableReason("t1", 4, 2));
        Assert.Equal("全体行政会", project.UnavailableReason("t2", 5, 7));

        // 「班主任」不得命中「主任」规则；「教务处主任」命中「主任」规则。
        Assert.True(TeacherRoleMatcher.Matches(new[] { "教务处主任" }.Select(x => x), new[] { "主任" }.Select(x => x)));
        Assert.False(TeacherRoleMatcher.Matches(["班主任"], ["主任"]));
        Assert.True(TeacherRoleMatcher.Matches(["德育处副主任"], ["副主任"]));
    }

    [Fact]
    public void ConflictAnalyzer_AllConflictKinds_ProduceExactOrderingAndMessages()
    {
        var project = BuildRichProject();
        // 制造全类型冲突：
        // 1. 同一教师同节两班（TeacherClash）+ 同一班同节两科（ClassClash）
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c1", DayIndex = 1, Period = 1, SubjectId = "s1", TeacherId = "t1", IsFixed = true,
        });
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c2", DayIndex = 1, Period = 1, SubjectId = "s1", TeacherId = "t1", IsFixed = true,
        });
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c1", DayIndex = 1, Period = 1, SubjectId = "s2", TeacherId = "t2", IsFixed = true,
        });
        // 2. 相同活动 ID 跨两班不算教师冲突
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c1", DayIndex = 3, Period = 1, TeacherId = "t1",
            IsActivity = true, IsFixed = true, ActivityId = "act1", ActivityName = "书法课",
        });
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c2", DayIndex = 3, Period = 1, TeacherId = "t1",
            IsActivity = true, IsFixed = true, ActivityId = "act1", ActivityName = "书法课",
        });
        // 3. 缺失教师与未指定教师
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c3", DayIndex = 2, Period = 2, SubjectId = "s1", TeacherId = "t404", IsFixed = true,
        });
        project.Assignments.Add(new TeachingAssignment
        {
            ClassId = "c3", SubjectId = "s9", TeacherId = string.Empty, WeeklyHours = 1,
        });

        var conflicts = new ConflictAnalyzer().Analyze(project);

        Assert.Contains(conflicts, c => c.Kind == ConflictKind.TeacherClash && c.DayIndex == 1 && c.Period == 1);
        Assert.DoesNotContain(conflicts, c => c.Kind == ConflictKind.TeacherClash && c.DayIndex == 3 && c.Period == 1);
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.ClassClash && c.ClassId == "c1" && c.DayIndex == 1);
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.MissingTeacher && c.TeacherId == "t404");
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.HourMismatch);
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.Unplaced);

        for (var i = 1; i < conflicts.Count; i++)
        {
            var prev = conflicts[i - 1];
            var curr = conflicts[i];
            var ordered = prev.Kind < curr.Kind ||
                          (prev.Kind == curr.Kind &&
                           (prev.DayIndex < curr.DayIndex ||
                            (prev.DayIndex == curr.DayIndex &&
                             (prev.Period < curr.Period ||
                              (prev.Period == curr.Period &&
                               string.CompareOrdinal(prev.ClassId ?? string.Empty, curr.ClassId ?? string.Empty) <= 0)))));
            Assert.True(ordered);
        }
    }

    [Fact]
    public void ExcelExport_SoftwareAndReference_PreserveExactCellStylesAndValues()
    {
        var project = BuildRichProject();
        var sched = new WeaveScheduler().Generate(project, new ScheduleOptions { RandomSeed = 20261026 });
        Assert.True(sched.Success);
        var conflicts = new ConflictAnalyzer().Analyze(project);

        var softwarePath = Path.Combine(_directory, "software.xlsx");
        var referencePath = Path.Combine(_directory, "reference.xlsx");

        var exporter = new WeaveExcelExporter();
        exporter.Export(project, conflicts, softwarePath, new ExportOptions { Style = WeaveExportStyle.Software });
        exporter.Export(project, conflicts, referencePath, new ExportOptions { Style = WeaveExportStyle.Reference });

        using (var sw = new XLWorkbook(softwarePath))
        {
            var master = sw.Worksheet("总表");
            Assert.Equal("Microsoft YaHei", master.Cell("A1").Style.Font.FontName);
            Assert.True(master.Cell("A1").Style.Font.Bold);
            Assert.Equal(16, master.Cell("A1").Style.Font.FontSize);
            Assert.True(master.Cell("A5").Style.Font.Bold);
            Assert.Equal(XLAlignmentHorizontalValues.Center, master.Cell("A5").Style.Alignment.Horizontal);
            Assert.Equal(XLBorderStyleValues.Thin, master.Cell("B5").Style.Border.TopBorder);

            var assign = sw.Worksheet("分工表");
            var lastRow = assign.LastRowUsed()!.RowNumber();
            Assert.True(assign.Cell(lastRow, 1).Style.Font.Bold);
            Assert.Equal(XLColor.FromHtml("#FAF9F5"), assign.Cell(lastRow, 1).Style.Fill.BackgroundColor);
            Assert.Equal(XLColor.FromHtml("#FAF9F5"), assign.Cell(lastRow - 1, 1).Style.Fill.BackgroundColor);
        }

        using (var rw = new XLWorkbook(referencePath))
        {
            var refMaster = rw.Worksheet("2-课程表");
            Assert.Equal("楷体", refMaster.Cell("A1").Style.Font.FontName);
            Assert.Equal(20, refMaster.Cell("A1").Style.Font.FontSize);
            Assert.Equal("宋体", refMaster.Cell("A2").Style.Font.FontName);
            Assert.Equal(10, refMaster.Cell("A2").Style.Font.FontSize);
            Assert.Equal(XLAlignmentHorizontalValues.Center, refMaster.Cell("A2").Style.Alignment.Horizontal);
            Assert.Equal("楷体", refMaster.Cell("B2").Style.Font.FontName);
            Assert.Equal(11, refMaster.Cell("B2").Style.Font.FontSize);
            Assert.Equal("楷体", refMaster.Cell("B4").Style.Font.FontName);
            Assert.Equal(8, refMaster.Cell("B4").Style.Font.FontSize);
            Assert.Equal("宋体", refMaster.Cell("A5").Style.Font.FontName);
            Assert.Equal(10, refMaster.Cell("A5").Style.Font.FontSize);
            var noteRow = refMaster.LastRowUsed()!.RowNumber();
            Assert.Equal("楷体", refMaster.Cell(noteRow, 1).Style.Font.FontName);
            Assert.Equal(12, refMaster.Cell(noteRow, 1).Style.Font.FontSize);
            Assert.Equal(XLAlignmentHorizontalValues.Left, refMaster.Cell(noteRow, 1).Style.Alignment.Horizontal);
            Assert.Equal(XLAlignmentVerticalValues.Top, refMaster.Cell(noteRow, 1).Style.Alignment.Vertical);
            Assert.Equal(XLBorderStyleValues.Thin, refMaster.Cell("A1").Style.Border.TopBorder);

            var refAssign = rw.Worksheet("1-分工表");
            Assert.Equal(14, refAssign.Cell("A1").Style.Font.FontSize);
            Assert.True(refAssign.Cell("A1").Style.Font.Bold);
            Assert.Equal(14, refAssign.Cell("A2").Style.Font.FontSize);
            Assert.Equal(12, refAssign.Cell("A3").Style.Font.FontSize);

            var refPos = rw.Worksheet("3-教师职位表");
            Assert.Equal("宋体", refPos.Cell("A1").Style.Font.FontName);
            Assert.Equal(16, refPos.Cell("A1").Style.Font.FontSize);
            Assert.Equal("宋体", refPos.Cell("A2").Style.Font.FontName);
            Assert.Equal(12, refPos.Cell("A2").Style.Font.FontSize);
            Assert.Equal(11, refPos.Cell("A3").Style.Font.FontSize);
        }
    }

    [Fact]
    public async Task ExportOptionsViewModel_CancelPendingPreview_PreventsStaleWrites()
    {
        var project = WeaveSamples.CreateDemo(2);
        var vm = new ExportOptionsViewModel(project, project.Classes[0], null, teacherView: false);

        vm.RequestPreview();
        vm.SelectedFormat = vm.Formats.First(f => f.Format == WeaveExportFormat.Png);
        vm.CancelPendingPreview();

        await Task.Delay(300);

        Assert.Null(vm.PreviewImage);
        Assert.Equal(string.Empty, vm.PreviewCaption);
        Assert.False(vm.IsPreviewBusy);
    }

    [Fact]
    public void Importer_RoundTripsExportedReferenceWorkbookDeterministically()
    {
        var project = BuildRichProject();
        var sched = new WeaveScheduler().Generate(project, new ScheduleOptions { RandomSeed = 20261026 });
        Assert.True(sched.Success);
        var conflicts = new ConflictAnalyzer().Analyze(project);

        var path = Path.Combine(_directory, "roundtrip.xlsx");
        new WeaveExcelExporter().Export(project, conflicts, path, new ExportOptions
        {
            Style = WeaveExportStyle.Reference,
        });

        var imported1 = new WeaveWorkbookImporter().Import(path);
        var imported2 = new WeaveWorkbookImporter().Import(path);

        Assert.Equal(imported1.Project.Classes.Count, imported2.Project.Classes.Count);
        Assert.Equal(imported1.Project.Teachers.Count, imported2.Project.Teachers.Count);
        Assert.Equal(imported1.Project.Lessons.Count, imported2.Project.Lessons.Count);
        Assert.Equal(SignatureOf(imported1.Project), SignatureOf(imported2.Project));
    }

    private static WeaveProject BuildRichProject()
    {
        var project = WeaveSamples.CreateDemo(4);

        // 补充不影响排课约束的岗位标签，以覆盖参考样式分工表汇总行（实验员/管级校长）。
        project.Teachers[7].Roles.Add("实验员");
        project.Teachers[8].Roles.Add("管级校长");

        // 固定一节普通课到周一第 1 节（避开周四第 1 节的走班组与教研会议），
        // 覆盖 fixedCount + usableCount 的同科日分布差值路径。
        project.Lessons.Add(new LessonPlacement
        {
            ClassId = "c1",
            DayIndex = 1,
            Period = 1,
            SubjectId = "s1",
            TeacherId = "t1",
            IsFixed = true,
        });

        // 笔记
        project.Notes.Add("周四教研照常进行。");
        return project;
    }

    private static string[] SignatureOf(WeaveProject project) =>
        project.Lessons
            .OrderBy(l => l.ClassId, StringComparer.Ordinal)
            .ThenBy(l => l.DayIndex)
            .ThenBy(l => l.Period)
            .ThenBy(l => l.LayerName, StringComparer.Ordinal)
            .Select(l => $"{l.ClassId}|{l.DayIndex}|{l.Period}|{l.SubjectId}|{l.TeacherId}|{l.LayerName}")
            .ToArray();
}
