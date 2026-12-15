using ClosedXML.Excel;
using GradeWeave.Core.Models;

namespace GradeWeave.Core.Export;

/// <summary>导出工作簿：总表、分工表、教师职位表、班级课表、教师课表与冲突页。</summary>
public sealed partial class WeaveExcelExporter
{
    private static readonly XLColor Paper = XLColor.FromHtml("#FAF9F5");
    private static readonly XLColor Ink = XLColor.FromHtml("#141413");
    private static readonly XLColor Clay = XLColor.FromHtml("#D97757");
    private static readonly XLColor Muted = XLColor.FromHtml("#5F5A4E");
    private static readonly XLColor Line = XLColor.FromHtml("#D8D5CC");

    public void Export(WeaveProject project, IReadOnlyList<WeaveConflict> conflicts, string path, ExportOptions? options = null)
    {
        try
        {
            var opts = options ?? new ExportOptions();
            WeaveExportSupport.Prepare(project, path);

            // 希沃样式不是「换一套配色」而是「填进别人的模板」，走的是另一个导出器；
            // 这里必须拒绝，否则会产出一份看着像希沃、其实没有模板结构的普通工作簿。
            if (opts.Style == WeaveExportStyle.Seewo)
                throw new GradeWeaveException("希沃全校课表请用希沃预设导出，不能按普通工作簿生成。");

            var periods = WeaveExportSupport.PeriodsOf(project);
            var conflictItems = conflicts ?? Array.Empty<WeaveConflict>();
            var names = new SheetNameAllocator();
            var style = opts.Style;
            var index = new WeaveExportIndex(project);

            var allClasses = project.Classes.ToList();
            var allTeachers = project.Teachers.ToList();
            var classPageScope = ScopeClasses(index, opts, allClasses);
            var teacherPageScope = ScopeTeachers(index, opts, allTeachers);

            using var workbook = new XLWorkbook();

            if (style == WeaveExportStyle.Reference)
            {
                // 表一 → 表二 的页签顺序与参考工作簿一致。
                if (opts.IncludeAssignmentSheet)
                    AddReferenceAssignmentSheet(workbook, index, allClasses, names);
                if (opts.IncludeMasterSheet)
                    AddReferenceMasterSheet(workbook, index, allClasses, periods, names);
            }
            else
            {
                if (opts.IncludeMasterSheet)
                    AddMasterSheet(workbook, index, allClasses, periods, names);
                if (opts.IncludeAssignmentSheet)
                    AddAssignmentSheet(workbook, index, allClasses, names);
            }

            if (opts.IncludeTeacherPositionSheet)
                AddTeacherPositionSheet(workbook, index, teacherPageScope, names, style);

            if (opts.IncludeClassSheets)
            {
                var sheets = classPageScope.ToDictionary(c => c.Id, c => names.Allocate(c.Name, "班级课表"));
                AddClassIndexSheet(workbook, index, classPageScope, sheets, names, style);
                foreach (var cls in classPageScope)
                    AddClassSheet(workbook, index, cls, sheets[cls.Id], periods, style);
            }

            if (opts.IncludeTeacherSheets)
            {
                var sheets = teacherPageScope.ToDictionary(t => t.Id, t => names.Allocate(t.Name, "教师课表"));
                AddTeacherIndexSheet(workbook, index, teacherPageScope, sheets, names, style);
                foreach (var teacher in teacherPageScope)
                    AddTeacherSheet(workbook, index, teacher, sheets[teacher.Id], periods, style);
            }

            if (opts.IncludeConflictSheet)
                AddConflictSheet(workbook, index, conflictItems, names, style);

            // 先写暂存区再发布：写失败或中途断电都不会留下半截工作簿，也不会动原有文件。
            WeaveOutput.Write(path, [project.SourceFile], "导入的课表文件", staged => workbook.SaveAs(staged));
        }
        catch (GradeWeaveException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new GradeWeaveException("导出课表工作簿失败，请检查保存位置后重试。", ex);
        }
    }

    // ----------------------------- 页签范围 -----------------------------

    private static List<SchoolClass> ScopeClasses(WeaveExportIndex index, ExportOptions options, List<SchoolClass> all)
    {
        if (string.IsNullOrWhiteSpace(options.OnlyClassId)) return all;

        var target = index.ClassesById.GetValueOrDefault(options.OnlyClassId);
        if (target is null) throw new GradeWeaveException("未找到指定的班级，请重新选择后再导出。");
        return [target];
    }

    private static List<Teacher> ScopeTeachers(WeaveExportIndex index, ExportOptions options, List<Teacher> all)
    {
        if (string.IsNullOrWhiteSpace(options.OnlyTeacherId)) return all;

        var target = index.TeachersById.GetValueOrDefault(options.OnlyTeacherId);
        if (target is null) throw new GradeWeaveException("未找到指定的教师，请重新选择后再导出。");
        return [target];
    }

    // ----------------------------- 总表 -----------------------------

    private static void AddMasterSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<SchoolClass> classes,
        List<PeriodSlot> periods,
        SheetNameAllocator names)
    {
        var project = index.Project;
        var ws = AddSheet(workbook, names.Allocate("总表", "总表"));
        var days = WeaveDefaults.Days.Length;
        var columnCount = 1 + days * periods.Count;

        WriteTitle(ws, columnCount,
            WeaveExportSupport.Heading(project, "总课表"),
            $"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm} · 本机生成");

        var corner = ws.Range(3, 1, 4, 1);
        if (corner.Cells().Count() > 1) corner.Merge();
        corner.Cell(1, 1).Value = "班级";

        for (var day = 1; day <= days; day++)
        {
            var start = 2 + (day - 1) * periods.Count;
            var end = start + periods.Count - 1;
            var dayRange = ws.Range(3, start, 3, end);
            if (end > start) dayRange.Merge();
            dayRange.Cell(1, 1).Value = WeaveDefaults.DayName(day);

            for (var i = 0; i < periods.Count; i++)
                ws.Cell(4, start + i).Value = periods[i].Label;
        }

        StyleHeader(ws.Range(3, 1, 4, columnCount));

        var row = 5;
        foreach (var cls in classes)
        {
            ws.Cell(row, 1).Value = cls.Name;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;

            for (var day = 1; day <= days; day++)
            {
                var start = 2 + (day - 1) * periods.Count;
                for (var i = 0; i < periods.Count; i++)
                {
                    var periodIndex = periods[i].Index;
                    var lesson = index.LessonAt(cls.Id, day, periodIndex);
                    var text = index.CellText(cls.Id, day, periodIndex, lesson);
                    if (text.Length == 0) continue;

                    var cell = ws.Cell(row, start + i);
                    cell.Value = text;
                    if (lesson?.IsActivity == true || lesson is null || WeaveExportSupport.IsLayered(lesson))
                        cell.Style.Font.FontColor = Clay;
                }
            }

            ws.Row(row).Height = 46;
            row++;
        }

        var dataLastRow = Math.Max(4, row - 1);
        StyleGrid(ws.Range(3, 1, dataLastRow, columnCount));

        var notes = BuildMeetingNotes(index);
        if (notes.Length > 0)
        {
            var notesRange = ws.Range(row, 1, row, columnCount);
            if (columnCount > 1) notesRange.Merge();
            notesRange.Cell(1, 1).Value = notes;
            var notesStyle = notesRange.Style;
            notesStyle.Font.FontSize = 9;
            notesStyle.Font.FontColor = Muted;
            notesStyle.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            notesStyle.Alignment.Vertical = XLAlignmentVerticalValues.Top;
            notesStyle.Alignment.WrapText = true;
            notesStyle.Border.OutsideBorder = XLBorderStyleValues.Thin;
            notesStyle.Border.OutsideBorderColor = Line;
            ws.Row(row).Height = 64;
            row++;
        }

        ws.Column(1).Width = 14;
        for (var column = 2; column <= columnCount; column++) ws.Column(column).Width = 10.5;

        ws.SheetView.FreezeRows(4);
        ws.SheetView.FreezeColumns(1);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
    }

    // ----------------------------- 分工表 -----------------------------

    private static void AddAssignmentSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<SchoolClass> classes,
        SheetNameAllocator names)
    {
        var project = index.Project;
        var ws = AddSheet(workbook, names.Allocate("分工表", "分工表"));
        var subjects = project.Subjects;
        var columnCount = 2 + subjects.Count;

        WriteTitle(ws, columnCount,
            WeaveExportSupport.Heading(project, "分工表"),
            $"共 {classes.Count} 个班级 · {subjects.Count} 个学科");

        ws.Cell(3, 1).Value = "班级";
        ws.Cell(3, 2).Value = "班主任";
        for (var i = 0; i < subjects.Count; i++)
            ws.Cell(3, 3 + i).Value = subjects[i].Name;
        StyleHeader(ws.Range(3, 1, 3, columnCount));
        var row = 4;
        foreach (var cls in classes)
        {
            ws.Cell(row, 1).Value = cls.Name;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = string.IsNullOrWhiteSpace(cls.HeadTeacher) ? "—" : cls.HeadTeacher;

            for (var i = 0; i < subjects.Count; i++)
            {
                var subject = subjects[i];
                ws.Cell(row, 3 + i).Value = index.AssignmentCellTexts.GetValueOrDefault((cls.Id, subject.Id)) ?? "—";
            }

            ws.Row(row).Height = 24;
            row++;
        }

        var classIds = classes.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var subjectTeacherSets = new Dictionary<string, HashSet<string>>(subjects.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Assignments.Count; i++)
        {
            var assignment = project.Assignments[i];
            if (!classIds.Contains(assignment.ClassId)) continue;
            if (!subjectTeacherSets.TryGetValue(assignment.SubjectId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                subjectTeacherSets[assignment.SubjectId] = set;
            }
            set.Add(assignment.TeacherId);
        }

        var hoursRow = row + 1;
        ws.Cell(hoursRow, 1).Value = "课时";
        for (var i = 0; i < subjects.Count; i++)
            ws.Cell(hoursRow, 3 + i).Value = subjects[i].WeeklyHours;

        var teacherCountRow = hoursRow + 1;
        ws.Cell(teacherCountRow, 1).Value = "教师人数";
        for (var i = 0; i < subjects.Count; i++)
        {
            var count = subjectTeacherSets.TryGetValue(subjects[i].Id, out var set) ? set.Count : 0;
            ws.Cell(teacherCountRow, 3 + i).Value = count;
        }

        StyleGrid(ws.Range(3, 1, Math.Max(3, row - 1), columnCount));
        StyleGrid(ws.Range(hoursRow, 1, teacherCountRow, columnCount));
        var summaryStyle = ws.Range(hoursRow, 1, teacherCountRow, columnCount).Style;
        summaryStyle.Font.Bold = true;
        summaryStyle.Fill.BackgroundColor = Paper;
        ws.Row(hoursRow).Height = 24;
        ws.Row(teacherCountRow).Height = 24;

        ws.Column(1).Width = 14;
        ws.Column(2).Width = 12;
        for (var column = 3; column <= columnCount; column++) ws.Column(column).Width = 12;

        ws.SheetView.FreezeRows(3);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
    }

    // ----------------------------- 班级课表 -----------------------------

    private static void AddClassIndexSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<SchoolClass> classes,
        IReadOnlyDictionary<string, string> sheetNames,
        SheetNameAllocator names,
        WeaveExportStyle style)
    {
        var ws = AddSheet(workbook, names.Allocate("班级课表", "班级课表"), style);

        WriteTitle(ws, 4, "班级课表", $"共 {classes.Count} 个班级 · 点击下方页签查看各班课表", style);

        ws.Cell(3, 1).Value = "班级";
        ws.Cell(3, 2).Value = "班主任";
        ws.Cell(3, 3).Value = "已排 / 应排";
        ws.Cell(3, 4).Value = "页签";
        StyleHeader(ws.Range(3, 1, 3, 4), style);

        var row = 4;
        foreach (var cls in classes)
        {
            var required = index.ClassRequiredHours.GetValueOrDefault(cls.Id);
            var placed = index.ClassPlacedCounts.GetValueOrDefault(cls.Id);

            ws.Cell(row, 1).Value = cls.Name;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = string.IsNullOrWhiteSpace(cls.HeadTeacher) ? "—" : cls.HeadTeacher;
            ws.Cell(row, 3).Value = $"{placed} / {required}";
            ws.Cell(row, 4).Value = sheetNames[cls.Id];
            ws.Row(row).Height = 22;
            row++;
        }

        StyleGrid(ws.Range(3, 1, Math.Max(3, row - 1), 4), style);
        ws.Column(1).Width = 16;
        ws.Column(2).Width = 12;
        ws.Column(3).Width = 14;
        ws.Column(4).Width = 22;
        ws.SheetView.FreezeRows(3);
    }

    private static void AddClassSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        SchoolClass cls,
        string sheetName,
        List<PeriodSlot> periods,
        WeaveExportStyle style)
    {
        var project = index.Project;
        var ws = AddSheet(workbook, sheetName, style);
        var days = WeaveDefaults.Days.Length;
        var columnCount = 1 + days;

        var subtitleParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(project.GradeName)) subtitleParts.Add(project.GradeName);
        if (!string.IsNullOrWhiteSpace(project.TermName)) subtitleParts.Add(project.TermName);
        if (!string.IsNullOrWhiteSpace(cls.HeadTeacher)) subtitleParts.Add($"班主任：{cls.HeadTeacher}");

        WriteTitle(ws, columnCount, $"{cls.Name} 课程表", string.Join(" · ", subtitleParts), style);

        ws.Cell(3, 1).Value = "节次 / 星期";
        for (var day = 1; day <= days; day++)
            ws.Cell(3, 1 + day).Value = WeaveDefaults.DayName(day);
        StyleHeader(ws.Range(3, 1, 3, columnCount), style);

        var row = 4;
        foreach (var slot in periods)
        {
            ws.Cell(row, 1).Value = string.IsNullOrWhiteSpace(slot.TimeText)
                ? slot.Label
                : $"{slot.Label}\n{slot.TimeText}";
            ws.Cell(row, 1).Style.Font.Bold = true;

            for (var day = 1; day <= days; day++)
            {
                var lesson = index.LessonAt(cls.Id, day, slot.Index);
                var text = index.CellText(cls.Id, day, slot.Index, lesson);
                if (text.Length == 0) continue;

                var cell = ws.Cell(row, 1 + day);
                cell.Value = text;
                if (lesson?.IsActivity == true || lesson is null || WeaveExportSupport.IsLayered(lesson))
                    cell.Style.Font.FontColor = AccentColor(style);
            }

            ws.Row(row).Height = 52;
            row++;
        }

        StyleGrid(ws.Range(3, 1, Math.Max(3, row - 1), columnCount), style);
        ws.Column(1).Width = 15;
        for (var column = 2; column <= columnCount; column++) ws.Column(column).Width = 22;

        ws.SheetView.FreezeRows(3);
        ws.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
    }

    // ----------------------------- 教师课表 -----------------------------

    private static void AddTeacherIndexSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        List<Teacher> teachers,
        IReadOnlyDictionary<string, string> sheetNames,
        SheetNameAllocator names,
        WeaveExportStyle style)
    {
        var ws = AddSheet(workbook, names.Allocate("教师课表", "教师课表"), style);

        WriteTitle(ws, 5, "教师课表", $"共 {teachers.Count} 位教师 · 点击下方页签查看个人课表", style);

        ws.Cell(3, 1).Value = "教师";
        ws.Cell(3, 2).Value = "学科";
        ws.Cell(3, 3).Value = "已排";
        ws.Cell(3, 4).Value = "应排";
        ws.Cell(3, 5).Value = "页签";
        StyleHeader(ws.Range(3, 1, 3, 5), style);

        var row = 4;
        foreach (var teacher in teachers)
        {
            var (placed, required) = index.TeacherLoad(teacher);

            ws.Cell(row, 1).Value = teacher.Name;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = index.SubjectText(teacher);
            ws.Cell(row, 3).Value = placed;
            ws.Cell(row, 4).Value = required;
            ws.Cell(row, 5).Value = sheetNames[teacher.Id];
            ws.Row(row).Height = 22;
            row++;
        }

        StyleGrid(ws.Range(3, 1, Math.Max(3, row - 1), 5), style);
        ws.Column(1).Width = 14;
        ws.Column(2).Width = 18;
        ws.Column(3).Width = 9;
        ws.Column(4).Width = 9;
        ws.Column(5).Width = 22;
        ws.SheetView.FreezeRows(3);
    }

    private static void AddTeacherSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        Teacher teacher,
        string sheetName,
        List<PeriodSlot> periods,
        WeaveExportStyle style)
    {
        var ws = AddSheet(workbook, sheetName, style);
        var days = WeaveDefaults.Days.Length;
        var columnCount = 1 + days;
        var (placed, required) = index.TeacherLoad(teacher);

        WriteTitle(ws, columnCount,
            $"{teacher.Name} 老师 课表",
            $"{index.SubjectText(teacher)} · 周课时 已排 {placed} / 应排 {required}", style);

        ws.Cell(3, 1).Value = "节次 / 星期";
        for (var day = 1; day <= days; day++)
            ws.Cell(3, 1 + day).Value = WeaveDefaults.DayName(day);
        StyleHeader(ws.Range(3, 1, 3, columnCount), style);

        var row = 4;
        foreach (var slot in periods)
        {
            ws.Cell(row, 1).Value = string.IsNullOrWhiteSpace(slot.TimeText)
                ? slot.Label
                : $"{slot.Label}\n{slot.TimeText}";
            ws.Cell(row, 1).Style.Font.Bold = true;

            for (var day = 1; day <= days; day++)
            {
                if (!index.TeacherSlotLessons.TryGetValue((teacher.Id, day, slot.Index), out var lessons) ||
                    lessons.Count == 0)
                    continue;

                string text;
                var hasLayered = false;
                if (lessons.Count == 1)
                {
                    var only = lessons[0];
                    text = index.TeacherCell(only);
                    hasLayered = WeaveExportSupport.IsLayered(only);
                }
                else
                {
                    var parts = new List<string>(lessons.Count);
                    for (var i = 0; i < lessons.Count; i++)
                    {
                        var l = lessons[i];
                        if (WeaveExportSupport.IsLayered(l)) hasLayered = true;
                        var part = index.TeacherCell(l);
                        if (!parts.Contains(part)) parts.Add(part);
                    }
                    text = string.Join("/", parts);
                }

                var cell = ws.Cell(row, 1 + day);
                cell.Value = text;
                if (hasLayered)
                    cell.Style.Font.FontColor = AccentColor(style);
            }

            ws.Row(row).Height = 40;
            row++;
        }

        StyleGrid(ws.Range(3, 1, Math.Max(3, row - 1), columnCount), style);
        ws.Column(1).Width = 15;
        for (var column = 2; column <= columnCount; column++) ws.Column(column).Width = 18;

        ws.SheetView.FreezeRows(3);
        ws.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
    }

    // ----------------------------- 冲突 -----------------------------

    private static void AddConflictSheet(
        XLWorkbook workbook,
        WeaveExportIndex index,
        IReadOnlyList<WeaveConflict> conflicts,
        SheetNameAllocator names,
        WeaveExportStyle style)
    {
        var ws = AddSheet(workbook, names.Allocate("冲突", "冲突"), style);
        const int columnCount = 5;

        WriteTitle(ws, columnCount,
            "冲突",
            $"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm} · 冲突 {conflicts.Count} 条 · 未排课 {conflicts.Count(c => c.Kind == ConflictKind.Unplaced)} 条",
            style);

        ws.Cell(3, 1).Value = "类型";
        ws.Cell(3, 2).Value = "位置";
        ws.Cell(3, 3).Value = "班级";
        ws.Cell(3, 4).Value = "教师";
        ws.Cell(3, 5).Value = "说明";
        StyleHeader(ws.Range(3, 1, 3, columnCount), style);

        if (conflicts.Count == 0)
        {
            var message = ws.Range(4, 1, 4, columnCount);
            message.Merge();
            message.Cell(1, 1).Value = "未发现冲突";
            message.Cell(1, 1).Style.Font.Bold = true;
            message.Cell(1, 1).Style.Font.FontColor = AccentColor(style);
            message.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Row(4).Height = 28;
        }
        else
        {
            var row = 4;
            foreach (var conflict in conflicts)
            {
                ws.Cell(row, 1).Value = WeaveExportSupport.ConflictKindText(conflict.Kind);
                ws.Cell(row, 2).Value = string.IsNullOrWhiteSpace(conflict.Location) ? "—" : conflict.Location;
                ws.Cell(row, 3).Value = ClassName(index, conflict.ClassId);
                ws.Cell(row, 4).Value = TeacherName(index, conflict.TeacherId);
                ws.Cell(row, 5).Value = string.IsNullOrWhiteSpace(conflict.Message) ? "—" : conflict.Message;
                ws.Row(row).Height = 26;
                row++;
            }

            StyleGrid(ws.Range(3, 1, row - 1, columnCount), style);
        }

        ws.Column(1).Width = 16;
        ws.Column(2).Width = 18;
        ws.Column(3).Width = 12;
        ws.Column(4).Width = 12;
        ws.Column(5).Width = 56;
        ws.SheetView.FreezeRows(3);
    }

    private static string ClassName(WeaveExportIndex index, string? classId) =>
        string.IsNullOrWhiteSpace(classId) ? "—" : index.ClassesById.GetValueOrDefault(classId)?.Name ?? "—";

    private static string TeacherName(WeaveExportIndex index, string? teacherId) =>
        string.IsNullOrWhiteSpace(teacherId) ? "—" : index.TeachersById.GetValueOrDefault(teacherId)?.Name ?? "—";

    // ----------------------------- 样式 -----------------------------

    private static XLColor AccentColor(WeaveExportStyle style) =>
        style == WeaveExportStyle.Reference ? XLColor.Black : Clay;

    private static IXLWorksheet AddSheet(
        XLWorkbook workbook, string name, WeaveExportStyle style = WeaveExportStyle.Software)
    {
        var ws = workbook.Worksheets.Add(name);
        var wsStyle = ws.Style;
        var font = wsStyle.Font;
        if (style == WeaveExportStyle.Reference)
        {
            font.FontName = "宋体";
            font.FontSize = 10;
            font.FontColor = XLColor.Black;
            var align = wsStyle.Alignment;
            align.Horizontal = XLAlignmentHorizontalValues.Center;
            align.Vertical = XLAlignmentVerticalValues.Center;
            align.WrapText = true;
        }
        else
        {
            font.FontName = "Microsoft YaHei";
            font.FontSize = 10;
            font.FontColor = Ink;
        }

        return ws;
    }

    private static void WriteTitle(
        IXLWorksheet ws, int columnCount, string title, string subtitle,
        WeaveExportStyle style = WeaveExportStyle.Software)
    {
        var isRef = style == WeaveExportStyle.Reference;
        var fontName = isRef ? "宋体" : "Microsoft YaHei";

        var titleRange = ws.Range(1, 1, 1, columnCount);
        if (columnCount > 1) titleRange.Merge();
        titleRange.Cell(1, 1).Value = title;
        var tStyle = titleRange.Style;
        var tFont = tStyle.Font;
        tFont.Bold = true;
        tFont.FontSize = 16;
        tFont.FontName = fontName;
        tFont.FontColor = isRef ? XLColor.Black : Ink;
        var tAlign = tStyle.Alignment;
        tAlign.Horizontal = XLAlignmentHorizontalValues.Center;
        tAlign.Vertical = XLAlignmentVerticalValues.Center;
        tAlign.WrapText = true;
        if (isRef)
        {
            var tBorder = tStyle.Border;
            tBorder.OutsideBorder = XLBorderStyleValues.Thin;
            tBorder.OutsideBorderColor = XLColor.Black;
        }

        ws.Row(1).Height = 32;

        var subtitleRange = ws.Range(2, 1, 2, columnCount);
        if (columnCount > 1) subtitleRange.Merge();
        subtitleRange.Cell(1, 1).Value = subtitle;
        var sStyle = subtitleRange.Style;
        var sFont = sStyle.Font;
        sFont.FontSize = isRef ? 9 : 9.5;
        sFont.FontName = fontName;
        sFont.FontColor = isRef ? XLColor.Black : Muted;
        var sAlign = sStyle.Alignment;
        sAlign.Horizontal = XLAlignmentHorizontalValues.Center;
        sAlign.Vertical = XLAlignmentVerticalValues.Center;
        sAlign.WrapText = true;
        if (isRef)
        {
            var sBorder = sStyle.Border;
            sBorder.OutsideBorder = XLBorderStyleValues.Thin;
            sBorder.OutsideBorderColor = XLColor.Black;
        }

        ws.Row(2).Height = 20;
    }

    private static void StyleHeader(IXLRange range, WeaveExportStyle style = WeaveExportStyle.Software)
    {
        var isRef = style == WeaveExportStyle.Reference;
        var borderColor = isRef ? XLColor.Black : Line;
        var s = range.Style;
        var font = s.Font;
        font.Bold = !isRef;
        font.FontName = isRef ? "宋体" : "Microsoft YaHei";
        font.FontColor = isRef ? XLColor.Black : Ink;
        if (!isRef)
            s.Fill.BackgroundColor = Paper;
        var align = s.Alignment;
        align.Horizontal = XLAlignmentHorizontalValues.Center;
        align.Vertical = XLAlignmentVerticalValues.Center;
        align.WrapText = true;
        var border = s.Border;
        border.OutsideBorder = XLBorderStyleValues.Thin;
        border.InsideBorder = XLBorderStyleValues.Thin;
        border.OutsideBorderColor = borderColor;
        border.InsideBorderColor = borderColor;
    }

    private static void StyleGrid(IXLRange range, WeaveExportStyle style = WeaveExportStyle.Software)
    {
        var isRef = style == WeaveExportStyle.Reference;
        var borderColor = isRef ? XLColor.Black : Line;
        var s = range.Style;
        var font = s.Font;
        font.FontName = isRef ? "宋体" : "Microsoft YaHei";
        font.FontColor = isRef ? XLColor.Black : Ink;
        var align = s.Alignment;
        align.Horizontal = XLAlignmentHorizontalValues.Center;
        align.Vertical = XLAlignmentVerticalValues.Center;
        align.WrapText = true;
        var border = s.Border;
        border.OutsideBorder = XLBorderStyleValues.Thin;
        border.InsideBorder = XLBorderStyleValues.Thin;
        border.OutsideBorderColor = borderColor;
        border.InsideBorderColor = borderColor;
    }
}
