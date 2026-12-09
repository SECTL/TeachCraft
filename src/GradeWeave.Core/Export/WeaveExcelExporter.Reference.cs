using ClosedXML.Excel;
using GradeWeave.Core.Models;
using GradeWeave.Core.Scheduling;

namespace GradeWeave.Core.Export;

/// <summary>
/// 「参考校样式」版式与教师职位表。参考工作簿的结构：
/// 表一分工表、表二横向课程总表、表三教师职位表；宋体 / 楷体、黑色细框、无底纹。
/// </summary>
public sealed partial class WeaveExcelExporter
{
    // ----------------------------- 参考校：课程总表 -----------------------------

    private static void AddReferenceMasterSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<SchoolClass> classes,
        List<PeriodSlot> periods,
        SheetNameAllocator names)
    {
        var project = index.Project;
        var ws = AddReferenceSheet(workbook, names.Allocate("2-课程表", "课程表"));
        var days = WeaveDefaults.Days.Length;

        var teaching = periods.Where(p => !p.IsExtension).OrderBy(p => p.Index).ToList();
        if (teaching.Count == 0) teaching = WeaveDefaults.CreatePeriods();
        var morning = teaching.Where(p => !p.IsAfternoon).ToList();
        if (morning.Count == 0) morning = teaching.Take(Math.Min(4, teaching.Count)).ToList();
        var afternoon = teaching.Except(morning).ToList();
        var servicePeriods = periods
            .Where(p => p.IsExtension && p.Index is 8 or 9)
            .OrderBy(p => p.Index)
            .ToList();
        var latePeriods = periods
            .Where(p => p.IsExtension && p.Index >= 10)
            .OrderBy(p => p.Index)
            .ToList();

        // 参考样式：每天 7 节 + 课后服务 2 列 + 晚修 1 列；总表横向铺开。
        var perDay = teaching.Count + 3;
        var columnCount = 1 + days * perDay;

        var titleRange = ws.Range(1, 1, 1, columnCount);
        if (columnCount > 1) titleRange.Merge();
        titleRange.Cell(1, 1).Value = ReferenceHeading(project, "教师课程表", "表二");
        ws.Row(1).Height = 25.5;

        var corner = ws.Range(2, 1, 4, 1);
        corner.Merge();
        corner.Cell(1, 1).Value = "课  时\n\u3000 程 间\n班级";

        ws.Row(2).Height = 19;
        ws.Row(3).Height = 19;
        ws.Row(4).Height = 19;

        for (var day = 1; day <= days; day++)
        {
            var start = 2 + (day - 1) * perDay;

            var dayRange = ws.Range(2, start, 2, start + perDay - 1);
            dayRange.Merge();
            dayRange.Cell(1, 1).Value = WeaveDefaults.DayName(day);

            var morningRange = ws.Range(3, start, 3, start + morning.Count - 1);
            if (morning.Count > 1) morningRange.Merge();
            morningRange.Cell(1, 1).Value = "上午";

            var afternoonStart = start + morning.Count;
            var afternoonEnd = start + morning.Count + afternoon.Count + 1;
            var afternoonRange = ws.Range(3, afternoonStart, 3, afternoonEnd);
            if (afternoonEnd > afternoonStart) afternoonRange.Merge();
            afternoonRange.Cell(1, 1).Value = "下午";

            var lateColumn = start + perDay - 1;
            var lateRange = ws.Range(3, lateColumn, 4, lateColumn);
            lateRange.Merge();
            lateRange.Cell(1, 1).Value = "晚修";

            for (var pIdx = 0; pIdx < teaching.Count; pIdx++)
                ws.Cell(4, start + pIdx).Value = teaching[pIdx].Index;

            var serviceStart = start + morning.Count + afternoon.Count;
            var serviceRange = ws.Range(4, serviceStart, 4, serviceStart + 1);
            serviceRange.Merge();
            serviceRange.Cell(1, 1).Value = "课后服务";
        }

        var row = 5;
        foreach (var cls in classes)
        {
            ws.Cell(row, 1).Value = cls.Name;

            for (var day = 1; day <= days; day++)
            {
                var start = 2 + (day - 1) * perDay;

                for (var pIdx = 0; pIdx < teaching.Count; pIdx++)
                {
                    var text = ReferenceLessonCellText(index, cls.Id, day, teaching[pIdx].Index);
                    if (text.Length > 0) ws.Cell(row, start + pIdx).Value = text;
                }

                var serviceStart = start + morning.Count + afternoon.Count;
                for (var sIdx = 0; sIdx < 2; sIdx++)
                {
                    var slot = servicePeriods.Count > sIdx ? servicePeriods[sIdx] : null;
                    if (slot is null) continue;
                    var text = ReferenceLessonCellText(index, cls.Id, day, slot.Index);
                    if (text.Length > 0) ws.Cell(row, serviceStart + sIdx).Value = text;
                }

                if (latePeriods.Count > 0)
                {
                    var lateColumn = start + perDay - 1;
                    var lateText = ReferenceLateCellText(index, cls.Id, day, latePeriods);
                    if (lateText.Length > 0) ws.Cell(row, lateColumn).Value = lateText;
                }
            }

            ws.Row(row).Height = 43;
            row++;
        }

        var notesRange = ws.Range(row, 1, row, columnCount);
        notesRange.Merge();
        notesRange.Cell(1, 1).Value = BuildMeetingNotes(index);
        ws.Row(row).Height = 72;

        ApplyReferenceGrid(ws, 1, row, columnCount);
        var titleFont = ws.Range(1, 1, 1, columnCount).Style.Font;
        titleFont.FontName = "楷体";
        titleFont.FontSize = 20;
        var dayHeaderFont = ws.Range(2, 2, 3, columnCount).Style.Font;
        dayHeaderFont.FontName = "楷体";
        dayHeaderFont.FontSize = 11;
        var periodHeaderFont = ws.Range(4, 2, 4, columnCount).Style.Font;
        periodHeaderFont.FontName = "楷体";
        periodHeaderFont.FontSize = 8;
        var noteCellStyle = ws.Cell(row, 1).Style;
        noteCellStyle.Font.FontName = "楷体";
        noteCellStyle.Font.FontSize = 12;
        noteCellStyle.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        noteCellStyle.Alignment.Vertical = XLAlignmentVerticalValues.Top;

        ws.Column(1).Width = 9.2;
        for (var column = 2; column <= columnCount; column++) ws.Column(column).Width = 5.2;

        ws.SheetView.FreezeRows(4);
        ws.SheetView.FreezeColumns(1);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.Scale = 55;
        ws.PageSetup.CenterHorizontally = true;
        ws.PageSetup.PrintAreas.Add(1, 1, row, columnCount);
    }

    // ----------------------------- 参考校：分工表 -----------------------------

    private static void AddReferenceAssignmentSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<SchoolClass> classes,
        SheetNameAllocator names)
    {
        var project = index.Project;
        var ws = AddReferenceSheet(workbook, names.Allocate("1-分工表", "分工表"));
        var subjects = project.Subjects;
        var columnCount = 2 + subjects.Count;

        var titleRange = ws.Range(1, 1, 1, columnCount);
        if (columnCount > 1) titleRange.Merge();
        titleRange.Cell(1, 1).Value = ReferenceHeading(project, "教师分工安排表", "表一");
        ws.Row(1).Height = 17;

        ws.Cell(2, 1).Value = "班级";
        ws.Cell(2, 2).Value = "班主任";
        for (var sIdx = 0; sIdx < subjects.Count; sIdx++)
            ws.Cell(2, 3 + sIdx).Value = subjects[sIdx].Name;
        ws.Row(2).Height = 17;

        var row = 3;
        foreach (var cls in classes)
        {
            ws.Cell(row, 1).Value = cls.Name;
            ws.Cell(row, 2).Value = string.IsNullOrWhiteSpace(cls.HeadTeacher) ? "—" : cls.HeadTeacher;

            for (var sIdx = 0; sIdx < subjects.Count; sIdx++)
            {
                var subject = subjects[sIdx];
                ws.Cell(row, 3 + sIdx).Value = index.AssignmentCellTexts.GetValueOrDefault((cls.Id, subject.Id)) ?? "—";
            }

            ws.Row(row).Height = 18;
            row++;
        }

        row = AddReferenceAssignmentSummaries(ws, index, classes, subjects, row);

        ApplyReferenceGrid(ws, 1, row - 1, columnCount, fontSize: 12);
        var titleFont = ws.Range(1, 1, 1, columnCount).Style.Font;
        titleFont.FontSize = 14;
        titleFont.Bold = true;
        ws.Range(2, 1, 2, columnCount).Style.Font.FontSize = 14;

        ws.Column(1).Width = 17.8;
        ws.Column(2).Width = 12.7;
        for (var column = 3; column <= columnCount; column++) ws.Column(column).Width = 12.7;

        ws.SheetView.FreezeRows(2);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.CenterHorizontally = true;
        ws.PageSetup.PrintAreas.Add(1, 1, row - 1, columnCount);
    }

    private static int AddReferenceAssignmentSummaries(
        IXLWorksheet ws,
        WeaveExportIndex index,
        List<SchoolClass> classes,
        List<Subject> subjects,
        int row)
    {
        var project = index.Project;
        var experimenters = TeachersWithRole(index, "实验员")
            .Select(name => index.TeachersByNormalizedName.GetValueOrDefault(WeaveDefaults.NormalizeTeacherName(name)))
            .OfType<Teacher>()
            .ToList();
        if (experimenters.Count > 0)
        {
            ws.Cell(row, 1).Value = "实验员";
            foreach (var teacher in experimenters)
            {
                var sIdx = SubjectIndexForTeacher(index, subjects, teacher);
                if (sIdx >= 0) ws.Cell(row, 3 + sIdx).Value = teacher.Name;
            }
            row++;
        }

        var totalHours = subjects.Sum(subject => subject.WeeklyHours);
        ws.Cell(row, 1).Value = $"课时-{totalHours}节";
        for (var sIdx = 0; sIdx < subjects.Count; sIdx++)
            ws.Cell(row, 3 + sIdx).Value = subjects[sIdx].WeeklyHours;
        row++;

        ws.Cell(row, 1).Value = $"人数-{project.Teachers.Count}人";
        ws.Cell(row, 2).Value = classes.Count;
        for (var sIdx = 0; sIdx < subjects.Count; sIdx++)
        {
            var subject = subjects[sIdx];
            ws.Cell(row, 3 + sIdx).Value = index.TeacherIdsBySubject.TryGetValue(subject.Id, out var set) ? set.Count : 0;
        }
        row++;

        var hasLessonLeader = project.Teachers.Any(t => t.Roles.Contains("备课组长", StringComparer.Ordinal));
        var hasSubjectLeader = project.Teachers.Any(t => t.Roles.Contains("科组长", StringComparer.Ordinal));
        var leaders = TeachersWithRole(index, "年级长");
        var principal = TeachersWithRole(index, "校长")
            .Concat(TeachersWithRole(index, "管级校长"))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hasLessonLeader)
        {
            ws.Cell(row, 1).Value = "年级";
            ws.Cell(row, 2).Value = "备课组长";
            for (var sIdx = 0; sIdx < subjects.Count; sIdx++)
                ws.Cell(row, 3 + sIdx).Value = RoleNamesForSubject(index, "备课组长", subjects[sIdx]);
            row++;
        }

        if (hasSubjectLeader)
        {
            ws.Cell(row, 1).Value = "全校";
            ws.Cell(row, 2).Value = "科组长";
            for (var sIdx = 0; sIdx < subjects.Count; sIdx++)
                ws.Cell(row, 3 + sIdx).Value = RoleNamesForSubject(index, "科组长", subjects[sIdx]);
            row++;
        }

        if (leaders.Count > 0 || principal.Count > 0)
        {
            ws.Cell(row, 1).Value = "年级管理组";
            ws.Cell(row, 2).Value = "年级长";
            ws.Cell(row + 1, 2).Value = "管级校长";
            ws.Range(row, 1, row + 1, 1).Merge();

            var leaderRange = ws.Range(row, 3, row, 2 + subjects.Count);
            if (subjects.Count > 1) leaderRange.Merge();
            leaderRange.Cell(1, 1).Value = leaders.Count > 0 ? string.Join("   ", leaders) : "—";

            var principalRange = ws.Range(row + 1, 3, row + 1, 2 + subjects.Count);
            if (subjects.Count > 1) principalRange.Merge();
            principalRange.Cell(1, 1).Value = principal.Count > 0 ? string.Join("   ", principal) : "—";

            row += 2;
        }

        return row;
    }

    // ----------------------------- 教师职位表 -----------------------------

    private static void AddTeacherPositionSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<Teacher> teachers,
        SheetNameAllocator names,
        WeaveExportStyle style)
    {
        if (style == WeaveExportStyle.Reference)
            AddReferenceTeacherPositionSheet(workbook, index, teachers, names);
        else
            AddSoftwareTeacherPositionSheet(workbook, index, teachers, names);
    }

    private static void AddSoftwareTeacherPositionSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<Teacher> teachers,
        SheetNameAllocator names)
    {
        var project = index.Project;
        var ws = AddSheet(workbook, names.Allocate("教师职位表", "教师职位表"));
        const int columnCount = 8;

        WriteTitle(ws, columnCount, "教师职位表",
            $"共 {teachers.Count} 位教师 · 兼职岗位 / 任教班级 / 学科周课时");

        var headers = new[] { "序号", "姓名", "学科", "兼职岗位", "任教班级", "学科周课时", "联系电话", "确认签名" };
        for (var hIdx = 0; hIdx < headers.Length; hIdx++)
            ws.Cell(3, 1 + hIdx).Value = headers[hIdx];
        StyleHeader(ws.Range(3, 1, 3, columnCount));

        var row = 4;
        foreach (var teacher in OrderedTeachers(project, teachers))
        {
            ws.Cell(row, 1).Value = row - 3;
            ws.Cell(row, 2).Value = teacher.Name;
            ws.Cell(row, 2).Style.Font.Bold = true;
            ws.Cell(row, 3).Value = PrimarySubjectText(index, teacher);
            ws.Cell(row, 4).Value = RolesText(index, teacher);
            ws.Cell(row, 5).Value = ClassListText(index, teacher);
            ws.Cell(row, 6).Value = SubjectHoursOfTeacher(index, teacher);
            ws.Cell(row, 8).Value = string.Empty;
            ws.Row(row).Height = 24;
            row++;
        }

        StyleGrid(ws.Range(3, 1, Math.Max(3, row - 1), columnCount));
        ws.Column(1).Width = 7;
        ws.Column(2).Width = 12;
        ws.Column(3).Width = 20;
        ws.Column(4).Width = 34;
        ws.Column(5).Width = 30;
        ws.Column(6).Width = 14;
        ws.Column(7).Width = 16;
        ws.Column(8).Width = 16;

        ws.SheetView.FreezeRows(3);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
    }

    private static void AddReferenceTeacherPositionSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<Teacher> teachers,
        SheetNameAllocator names)
    {
        var project = index.Project;
        var ws = AddReferenceSheet(workbook, names.Allocate("3-教师职位表", "教师职位表"));
        const int columnCount = 8;

        var titleRange = ws.Range(1, 1, 1, columnCount);
        titleRange.Merge();
        titleRange.Cell(1, 1).Value = ReferenceHeading(project, "教师职位安排表", "表三");
        ws.Row(1).Height = 32;

        var headers = new[] { "序号", "姓名", "学科", "兼职岗位", "任教班级", "学科周课时", "联系电话", "确认签名" };
        for (var hIdx = 0; hIdx < headers.Length; hIdx++)
            ws.Cell(2, 1 + hIdx).Value = headers[hIdx];
        ws.Row(2).Height = 21;

        var row = 3;
        foreach (var teacher in OrderedTeachers(project, teachers))
        {
            ws.Cell(row, 1).Value = row - 2;
            ws.Cell(row, 2).Value = teacher.Name;
            ws.Cell(row, 3).Value = PrimarySubjectText(index, teacher);
            ws.Cell(row, 4).Value = RolesText(index, teacher);
            ws.Cell(row, 5).Value = ClassListText(index, teacher);
            ws.Cell(row, 6).Value = SubjectHoursOfTeacher(index, teacher);
            ws.Cell(row, 7).Value = string.Empty;
            ws.Cell(row, 8).Value = string.Empty;
            ws.Row(row).Height = 21;
            row++;
        }

        ApplyReferenceGrid(ws, 1, Math.Max(2, row - 1), columnCount, fontSize: 11);
        var titleFont = ws.Range(1, 1, 1, columnCount).Style.Font;
        titleFont.FontSize = 16;
        titleFont.FontName = "宋体";
        var headerFont = ws.Range(2, 1, 2, columnCount).Style.Font;
        headerFont.FontSize = 12;
        headerFont.FontName = "宋体";

        ws.Column(1).Width = 6;
        ws.Column(2).Width = 12;
        ws.Column(3).Width = 10;
        ws.Column(4).Width = 30;
        ws.Column(5).Width = 30;
        ws.Column(6).Width = 12;
        ws.Column(7).Width = 16;
        ws.Column(8).Width = 14;

        ws.SheetView.FreezeRows(2);
        ws.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.Scale = 80;
        ws.PageSetup.CenterHorizontally = true;
        ws.PageSetup.PrintAreas.Add(1, 1, Math.Max(2, row - 1), columnCount);
    }

    // ----------------------------- 参考校：共用工具 -----------------------------

    private static IXLWorksheet AddReferenceSheet(XLWorkbook workbook, string name)
    {
        var ws = AddSheet(workbook, name, WeaveExportStyle.Reference);
        ws.ShowGridLines = false;
        return ws;
    }

    private static void ApplyReferenceGrid(
        IXLWorksheet ws, int firstRow, int lastRow, int lastColumn, int fontSize = 10)
    {
        var range = ws.Range(firstRow, 1, lastRow, lastColumn);
        var s = range.Style;
        var font = s.Font;
        font.FontName = "宋体";
        font.FontSize = fontSize;
        font.FontColor = XLColor.Black;
        var align = s.Alignment;
        align.Horizontal = XLAlignmentHorizontalValues.Center;
        align.Vertical = XLAlignmentVerticalValues.Center;
        align.WrapText = true;
        var border = s.Border;
        border.OutsideBorder = XLBorderStyleValues.Thin;
        border.InsideBorder = XLBorderStyleValues.Thin;
        border.OutsideBorderColor = XLColor.Black;
        border.InsideBorderColor = XLColor.Black;
    }

    private static string ReferenceHeading(WeaveProject project, string suffix, string prefix)
    {
        var school = string.IsNullOrWhiteSpace(project.SchoolName) ? "本校" : project.SchoolName.Trim();
        var term = project.TermName.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        var grade = project.GradeName.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return $"{prefix}：{school}{term}{grade}{suffix}";
    }

    private static string ReferenceLessonCellText(
        WeaveExportIndex index, string classId, int day, int period)
    {
        if (!index.ClassSlotLessons.TryGetValue((classId, day, period), out var lessons) ||
            lessons.Count == 0)
            return string.Empty;

        LessonPlacement? current = null;
        var hasLayered = false;
        for (var i = 0; i < lessons.Count; i++)
        {
            var lesson = lessons[i];
            if (current is null && !lesson.IsLayered) current = lesson;
            if (WeaveExportSupport.IsLayered(lesson)) hasLayered = true;
        }
        current ??= lessons[0];

        if (current.IsActivity)
            return string.IsNullOrWhiteSpace(current.ActivityName) ? "活动" : current.ActivityName;

        var subject = index.SubjectsById.TryGetValue(current.SubjectId, out var subj) ? subj.Name : string.Empty;
        if (hasLayered)
        {
            var teachers = new List<string>(lessons.Count);
            for (var i = 0; i < lessons.Count; i++)
            {
                var lesson = lessons[i];
                if (!WeaveExportSupport.IsLayered(lesson)) continue;
                var teacherName = index.TeachersById.TryGetValue(lesson.TeacherId, out var t) ? t.Name : null;
                var shortName = ShortTeacherName(teacherName);
                if (shortName.Length > 0 && !teachers.Contains(shortName))
                    teachers.Add(shortName);
            }
            return subject + string.Join("/", teachers);
        }

        var singleTeacher = index.TeachersById.TryGetValue(current.TeacherId, out var st) ? st.Name : null;
        return subject + ShortTeacherName(singleTeacher);
    }

    private static string ReferenceLateCellText(
        WeaveExportIndex index, string classId, int day, List<PeriodSlot> latePeriods)
    {
        var parts = new List<string>(latePeriods.Count);
        for (var i = 0; i < latePeriods.Count; i++)
        {
            var text = ReferenceLessonCellText(index, classId, day, latePeriods[i].Index);
            if (!string.IsNullOrWhiteSpace(text) && !parts.Contains(text))
                parts.Add(text);
        }
        return parts.Count == 0 ? string.Empty : string.Join("/", parts);
    }

    private static string ShortTeacherName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var normalized = WeaveDefaults.NormalizeTeacherName(name);
        return normalized.Length <= 2 ? normalized : normalized[^2..];
    }

    private static string BuildMeetingNotes(WeaveExportIndex index)
    {
        var project = index.Project;
        var parts = new List<string>();
        foreach (var block in project.ResearchBlocks
                     .OrderBy(item => item.DayIndex)
                     .ThenBy(item => item.StartPeriod))
        {
            var subjects = block.SubjectIds
                .Select(id => index.SubjectsById.TryGetValue(id, out var subj) ? subj.Name : null)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (subjects.Count == 0) continue;
            parts.Add($"教研：{WeaveDefaults.SlotText(block.DayIndex, block.StartPeriod, block.EndPeriod)} {string.Join("、", subjects)}");
        }

        foreach (var block in project.MeetingBlocks
                     .OrderBy(item => item.DayIndex)
                     .ThenBy(item => item.StartPeriod))
        {
            parts.Add($"会议：{block.Name} {WeaveDefaults.SlotText(block.DayIndex, block.StartPeriod, block.EndPeriod)}");
        }

        foreach (var activity in project.Activities
                     .OrderBy(item => item.DayIndex)
                     .ThenBy(item => item.StartTime, StringComparer.Ordinal))
        {
            parts.Add($"活动：{activity.Name} {WeaveDefaults.DayName(activity.DayIndex)} {ActivityResolver.TimeText(activity)}");
        }

        foreach (var note in project.Notes.Where(note => !string.IsNullOrWhiteSpace(note)))
            parts.Add(note.Trim());

        if (parts.Count == 0) return "会议活动备注：暂无";
        var numbered = parts.Select((part, i) => $"{i + 1}、{part}");
        return "会议活动备注：" + string.Join("；", numbered);
    }

    private static List<Teacher> OrderedTeachers(WeaveProject project, List<Teacher> teachers)
    {
        var order = new Dictionary<string, int>(project.Subjects.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Subjects.Count; i++)
            order.TryAdd(project.Subjects[i].Name, i);

        return teachers
            .OrderBy(teacher => order.GetValueOrDefault(teacher.Subject, int.MaxValue))
            .ThenBy(teacher => teacher.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static string PrimarySubjectText(WeaveExportIndex index, Teacher teacher)
    {
        if (!string.IsNullOrWhiteSpace(teacher.Subject)) return teacher.Subject;
        var text = index.SubjectText(teacher);
        return text == "—" ? "—" : text;
    }

    private static string RolesText(WeaveExportIndex index, Teacher teacher)
    {
        var roles = teacher.Roles.ToList();
        if (!roles.Contains("班主任", StringComparer.Ordinal) &&
            index.HeadTeacherNames.Contains(teacher.Name))
            roles.Insert(0, "班主任");
        return roles.Count == 0 ? "—" : string.Join("/", roles);
    }

    private static string ClassListText(WeaveExportIndex index, Teacher teacher)
    {
        if (!index.TeacherClassIds.TryGetValue(teacher.Id, out var classIds) || classIds.Count == 0)
            return "—";

        var classes = new List<string>(classIds.Count);
        for (var i = 0; i < classIds.Count; i++)
        {
            if (index.ClassesById.TryGetValue(classIds[i], out var cls))
            {
                var shortNum = ShortClassNumber(cls.Name);
                if (!classes.Contains(shortNum))
                    classes.Add(shortNum);
            }
        }
        return classes.Count == 0 ? "—" : string.Join("、", classes) + "班";
    }

    private static string ShortClassNumber(string name)
    {
        var digits = new string(name.Where(char.IsDigit).ToArray());
        return digits.Length > 0 ? digits : name.Trim();
    }

    private static int SubjectHoursOfTeacher(WeaveExportIndex index, Teacher teacher)
    {
        var total = index.TeacherRequiredHours.GetValueOrDefault(teacher.Id);
        return total > 0 ? total : teacher.WeeklyHours;
    }

    private static List<string> TeachersWithRole(WeaveExportIndex index, string role)
    {
        var project = index.Project;
        var checkHead = role == "班主任";
        var result = new List<string>();
        for (var i = 0; i < project.Teachers.Count; i++)
        {
            var teacher = project.Teachers[i];
            if (teacher.Roles.Contains(role, StringComparer.Ordinal) ||
                (checkHead && index.HeadTeacherNames.Contains(teacher.Name)))
            {
                if (!result.Contains(teacher.Name))
                    result.Add(teacher.Name);
            }
        }
        return result;
    }

    private static string RoleNamesForSubject(WeaveExportIndex index, string role, Subject subject)
    {
        var project = index.Project;
        var names = new List<string>();
        for (var i = 0; i < project.Teachers.Count; i++)
        {
            var teacher = project.Teachers[i];
            if (!teacher.Roles.Contains(role, StringComparer.Ordinal)) continue;
            if (teacher.Subject == subject.Name || index.TeacherSubjectPairs.Contains((teacher.Id, subject.Id)))
            {
                if (!names.Contains(teacher.Name))
                    names.Add(teacher.Name);
            }
        }
        return names.Count == 0 ? "—" : string.Join("、", names);
    }

    private static int SubjectIndexForTeacher(
        WeaveExportIndex index, List<Subject> subjects, Teacher teacher)
    {
        var byName = subjects.FindIndex(subject => subject.Name == teacher.Subject);
        if (byName >= 0) return byName;

        var subjectId = index.TeacherFirstSubjectId.GetValueOrDefault(teacher.Id);
        return string.IsNullOrWhiteSpace(subjectId) ? -1 : subjects.FindIndex(subject => subject.Id == subjectId);
    }
}
