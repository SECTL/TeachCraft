using GradeWeave.Core.Models;
using GradeWeave.Core.Scheduling;

namespace GradeWeave.Core.Export;

/// <summary>导出层共用的路径保护、单元格文案与页签名工具。</summary>
internal static class WeaveExportSupport
{
    /// <summary>校验导出路径：空路径、覆盖导入源文件都拒绝，并确保目标目录存在。</summary>
    public static void Prepare(WeaveProject? project, string path)
    {
        if (project is null) throw new GradeWeaveException("工程数据为空，无法导出。");
        if (string.IsNullOrWhiteSpace(path)) throw new GradeWeaveException("未指定导出路径，请选择保存位置。");

        if (!string.IsNullOrWhiteSpace(project.SourceFile) && SamePath(project.SourceFile, path))
            throw new GradeWeaveException("导出路径与导入的原始文件相同，请另选保存位置，避免覆盖源文件。");

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
    }

    public static bool SamePath(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
        catch (NotSupportedException)
        {
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>按「教学节在前、扩展时段在后」的稳定顺序返回节次；工程未配置时回落到默认七节。</summary>
    public static List<PeriodSlot> PeriodsOf(WeaveProject project)
    {
        var periods = project.Periods
            .OrderBy(p => p.IsExtension ? 1 : 0)
            .ThenBy(p => p.Index)
            .ToList();
        return periods.Count > 0 ? periods : WeaveDefaults.CreatePeriods();
    }

    public static List<PeriodSlot> TeachingPeriodsOf(WeaveProject project)
    {
        var teaching = project.Periods.Where(p => !p.IsExtension).OrderBy(p => p.Index).ToList();
        return teaching.Count > 0 ? teaching : WeaveDefaults.CreatePeriods();
    }

    public static bool IsLayered(LessonPlacement lesson) =>
        lesson.IsLayered
        || !string.IsNullOrWhiteSpace(lesson.GroupId)
        || !string.IsNullOrWhiteSpace(lesson.LayerName);

    /// <summary>走班层级文案：Excel 用 A/B，图片用 A/B层；单个层级同理。</summary>
    public static string LayerText(WeaveProject project, LessonPlacement lesson, bool withSuffix)
    {
        if (!IsLayered(lesson)) return string.Empty;

        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(lesson.GroupId))
        {
            var group = project.LayeredGroups.FirstOrDefault(g => g.Id == lesson.GroupId);
            if (group is not null)
                names.AddRange(group.Layers.Select(l => l.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
        }

        if (names.Count == 0 && !string.IsNullOrWhiteSpace(lesson.LayerName))
            names.Add(lesson.LayerName);
        if (names.Count == 0) return string.Empty;

        var hasSuffix = names.Any(n => n.EndsWith("层", StringComparison.Ordinal));
        var bare = names.Select(n => n.EndsWith("层", StringComparison.Ordinal) ? n[..^1] : n);
        var joined = string.Join("/", bare);
        return withSuffix && hasSuffix ? joined + "层" : joined;
    }

    /// <summary>班级课表 / 总表的格内文案：主行学科（走班带层级），次行教师。</summary>
    public static string LessonCell(WeaveProject project, LessonPlacement? lesson)
    {
        if (lesson is null) return string.Empty;

        if (lesson.IsActivity)
        {
            var activityHead = string.IsNullOrWhiteSpace(lesson.ActivityName) ? "活动" : lesson.ActivityName;
            var teacher = project.FindTeacher(lesson.TeacherId)?.Name ?? string.Empty;
            var second = string.IsNullOrWhiteSpace(lesson.ActivityTime)
                ? teacher
                : teacher.Length == 0
                    ? lesson.ActivityTime
                    : $"{lesson.ActivityTime} · {teacher}";
            return second.Length == 0 ? activityHead : $"{activityHead}\n{second}";
        }

        var subject = project.FindSubject(lesson.SubjectId)?.Name ?? string.Empty;
        var layer = LayerText(project, lesson, withSuffix: false);
        var teacherName = project.FindTeacher(lesson.TeacherId)?.Name ?? string.Empty;

        var head = subject;
        if (layer.Length > 0) head = head.Length > 0 ? $"{head} {layer}" : layer;
        if (head.Length == 0) head = teacherName;

        if (teacherName.Length == 0 || teacherName == head) return head;
        return $"{head}\n{teacherName}";
    }

    /// <summary>
    /// 课堂格内文案：普通课 + 叠加式活动提醒。
    /// 叠加活动不改课程，只在同一格多一行「书法课 10:50—11:10」。
    /// </summary>
    public static string CellText(WeaveProject project, string classId, int dayIndex, int period, LessonPlacement? lesson)
    {
        var text = LessonCell(project, lesson);
        var overlays = ActivityResolver.ActivitiesAt(project, classId, dayIndex, period, ActivityMode.Overlay)
            .Select(activity => $"{activity.Name} {ActivityResolver.TimeText(activity)}")
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (overlays.Count == 0) return text;

        var overlayText = string.Join("\n", overlays);
        return text.Length == 0 ? overlayText : $"{text}\n{overlayText}";
    }

    /// <summary>教师课表格内文案：班级名；走班写「九1 A层」，活动写活动名。</summary>
    public static string TeacherCell(WeaveProject project, LessonPlacement lesson)
    {
        if (lesson.IsActivity)
            return string.IsNullOrWhiteSpace(lesson.ActivityName) ? "活动" : lesson.ActivityName;

        var className = project.FindClass(lesson.ClassId)?.Name ?? "未知班级";
        if (!IsLayered(lesson)) return className;

        var layer = TeacherLayerName(project, lesson);
        if (layer.Length == 0) layer = LayerText(project, lesson, withSuffix: true);
        var shortName = ShortClassName(className);
        return layer.Length > 0 ? $"{shortName} {layer}" : shortName;
    }

    /// <summary>该节课中属于某位教师的具体层级名（保留「层」字）。</summary>
    public static string TeacherLayerName(WeaveProject project, LessonPlacement lesson)
    {
        if (!IsLayered(lesson)) return string.Empty;

        if (!string.IsNullOrWhiteSpace(lesson.GroupId))
        {
            var group = project.LayeredGroups.FirstOrDefault(g => g.Id == lesson.GroupId);
            var layer = group?.Layers.FirstOrDefault(l => l.TeacherId == lesson.TeacherId);
            if (layer is not null && !string.IsNullOrWhiteSpace(layer.Name)) return layer.Name;
        }

        return string.IsNullOrWhiteSpace(lesson.LayerName) ? string.Empty : lesson.LayerName;
    }

    /// <summary>「九（1）班」→「九1」，用于走班时的紧凑班级名。</summary>
    public static string ShortClassName(string name)
    {
        var text = name
            .Replace("（", string.Empty, StringComparison.Ordinal)
            .Replace("）", string.Empty, StringComparison.Ordinal)
            .Replace("(", string.Empty, StringComparison.Ordinal)
            .Replace(")", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();
        if (text.EndsWith("班", StringComparison.Ordinal)) text = text[..^1];
        return text.Length > 0 ? text : name;
    }

    /// <summary>周课时统计：已排 = 实际落位节数；应排 = 分工课时，缺失时用教师周课时。</summary>
    public static (int Placed, int Required) TeacherLoad(WeaveProject project, Teacher teacher)
    {
        // 走班的 A/B 记录跨班合层上课，同一组同一节同一层只算一节；活动不计入应排课时。
        var placed = project.Lessons
            .Where(l => l.TeacherId == teacher.Id && !l.IsActivity)
            .Select(l => l.IsLayered && !string.IsNullOrWhiteSpace(l.GroupId)
                ? $"G|{l.GroupId}|{l.DayIndex}|{l.Period}|{l.LayerName}"
                : $"L|{l.ClassId}|{l.DayIndex}|{l.Period}")
            .Distinct(StringComparer.Ordinal)
            .Count();

        var required = project.Assignments.Where(a => a.TeacherId == teacher.Id).Sum(a => a.WeeklyHours);
        if (required <= 0) required = teacher.WeeklyHours;
        return (placed, required);
    }

    public static string SubjectText(WeaveProject project, Teacher teacher)
    {
        var names = project.Assignments
            .Where(a => a.TeacherId == teacher.Id)
            .Select(a => project.FindSubject(a.SubjectId)?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (names.Count == 0 && !string.IsNullOrWhiteSpace(teacher.Subject)) names.Add(teacher.Subject);
        return names.Count > 0 ? string.Join("、", names) : "—";
    }

    public static string ConflictKindText(ConflictKind kind) => kind switch
    {
        ConflictKind.TeacherClash => "教师冲突",
        ConflictKind.ClassClash => "班级冲突",
        ConflictKind.TeacherUnavailable => "教研 / 会议占用",
        ConflictKind.LayeredClash => "走班冲突",
        ConflictKind.MissingTeacher => "缺少任课教师",
        ConflictKind.HourMismatch => "课时不符",
        ConflictKind.Unplaced => "未排课",
        _ => "其他",
    };

    public static string Heading(WeaveProject project, string suffix)
    {
        var parts = new[] { project.SchoolName, project.GradeName, project.TermName }
            .Where(s => !string.IsNullOrWhiteSpace(s));
        var text = string.Join(" · ", parts);
        return text.Length == 0 ? suffix : $"{text} {suffix}";
    }
}

/// <summary>Excel 页签名：去重、合法化、超 31 字符截断。</summary>
internal sealed class SheetNameAllocator
{
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

    public string Allocate(string raw, string fallback)
    {
        var baseName = Sanitize(raw, fallback);
        if (_used.Add(baseName)) return baseName;

        for (var index = 2; ; index++)
        {
            var suffix = " " + index.ToString();
            var head = baseName[..Math.Min(baseName.Length, 31 - suffix.Length)];
            var candidate = head + suffix;
            if (_used.Add(candidate)) return candidate;
        }
    }

    private static string Sanitize(string raw, string fallback)
    {
        var text = (raw ?? string.Empty).Trim();
        foreach (var invalid in new[] { '\\', '/', '?', '*', '[', ']', ':' })
            text = text.Replace(invalid, ' ');
        text = text.Replace('\t', ' ').Replace('\n', ' ').Trim('\'', ' ');

        if (text.Length == 0) text = fallback;
        if (text.Length > 31) text = text[..31];
        return text;
    }
}

/// <summary>单次导出共享的工程索引，避免 ~88 张工作表重复线性扫描课程、分工与活动。</summary>
internal sealed class WeaveExportIndex
{
    private readonly Dictionary<string, (string Bare, string WithSuffix)> _groupLayerTexts = new(StringComparer.Ordinal);

    public WeaveProject Project { get; }
    public Dictionary<string, SchoolClass> ClassesById { get; }
    public Dictionary<string, Subject> SubjectsById { get; }
    public Dictionary<string, Teacher> TeachersById { get; }
    public Dictionary<string, Teacher> TeachersByNormalizedName { get; }
    public Dictionary<string, LayeredClassGroup> LayeredGroupsById { get; }
    public HashSet<string> HeadTeacherNames { get; }
    public Dictionary<string, string> ShortClassNames { get; }
    public Dictionary<(string ClassId, int Day, int Period), LessonPlacement> FirstClassLesson { get; }
    public Dictionary<(string ClassId, int Day, int Period), List<LessonPlacement>> ClassSlotLessons { get; }
    public Dictionary<(string TeacherId, int Day, int Period), List<LessonPlacement>> TeacherSlotLessons { get; }
    public Dictionary<string, int> ClassPlacedCounts { get; }
    public Dictionary<string, int> TeacherPlacedCounts { get; }
    public Dictionary<string, int> ClassRequiredHours { get; }
    public Dictionary<(string ClassId, string SubjectId), string> AssignmentCellTexts { get; }
    public Dictionary<string, HashSet<string>> TeacherIdsBySubject { get; }
    public Dictionary<string, int> TeacherRequiredHours { get; }
    public Dictionary<string, List<string>> TeacherSubjectNames { get; }
    public Dictionary<string, List<string>> TeacherClassIds { get; }
    public HashSet<(string TeacherId, string SubjectId)> TeacherSubjectPairs { get; }
    public Dictionary<string, string> TeacherFirstSubjectId { get; }
    public Dictionary<(string ClassId, int Day, int Period), string> OverlayTextBySlot { get; }

    public WeaveExportIndex(WeaveProject project)
    {
        Project = project;
        ClassesById = new Dictionary<string, SchoolClass>(project.Classes.Count, StringComparer.Ordinal);
        ShortClassNames = new Dictionary<string, string>(project.Classes.Count, StringComparer.Ordinal);
        HeadTeacherNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < project.Classes.Count; i++)
        {
            var cls = project.Classes[i];
            if (ClassesById.TryAdd(cls.Id, cls))
                ShortClassNames[cls.Id] = WeaveExportSupport.ShortClassName(cls.Name);
            if (!string.IsNullOrEmpty(cls.HeadTeacher))
                HeadTeacherNames.Add(cls.HeadTeacher);
        }

        SubjectsById = new Dictionary<string, Subject>(project.Subjects.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Subjects.Count; i++)
        {
            var subject = project.Subjects[i];
            SubjectsById.TryAdd(subject.Id, subject);
        }

        TeachersById = new Dictionary<string, Teacher>(project.Teachers.Count, StringComparer.Ordinal);
        TeachersByNormalizedName = new Dictionary<string, Teacher>(project.Teachers.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Teachers.Count; i++)
        {
            var teacher = project.Teachers[i];
            TeachersById.TryAdd(teacher.Id, teacher);
            var normalized = WeaveDefaults.NormalizeTeacherName(teacher.Name);
            TeachersByNormalizedName.TryAdd(normalized, teacher);
        }

        LayeredGroupsById = new Dictionary<string, LayeredClassGroup>(project.LayeredGroups.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.LayeredGroups.Count; i++)
        {
            var group = project.LayeredGroups[i];
            LayeredGroupsById.TryAdd(group.Id, group);
        }

        FirstClassLesson = new Dictionary<(string ClassId, int Day, int Period), LessonPlacement>(project.Lessons.Count);
        ClassSlotLessons = new Dictionary<(string ClassId, int Day, int Period), List<LessonPlacement>>(project.Lessons.Count);
        TeacherSlotLessons = new Dictionary<(string TeacherId, int Day, int Period), List<LessonPlacement>>(project.Lessons.Count);
        ClassPlacedCounts = new Dictionary<string, int>(project.Classes.Count, StringComparer.Ordinal);
        TeacherPlacedCounts = new Dictionary<string, int>(project.Teachers.Count, StringComparer.Ordinal);
        var seenTeacherSlots = new HashSet<(string TeacherId, bool IsGroup, string ScopeId, int Day, int Period, string LayerName)>();

        for (var i = 0; i < project.Lessons.Count; i++)
        {
            var lesson = project.Lessons[i];
            var classKey = (lesson.ClassId, lesson.DayIndex, lesson.Period);
            FirstClassLesson.TryAdd(classKey, lesson);

            if (!ClassSlotLessons.TryGetValue(classKey, out var classList))
            {
                classList = [];
                ClassSlotLessons[classKey] = classList;
            }
            classList.Add(lesson);

            if (lesson.TeacherId is not null)
            {
                var teacherKey = (lesson.TeacherId, lesson.DayIndex, lesson.Period);
                if (!TeacherSlotLessons.TryGetValue(teacherKey, out var teacherList))
                {
                    teacherList = [];
                    TeacherSlotLessons[teacherKey] = teacherList;
                }
                teacherList.Add(lesson);
            }

            if (!lesson.IsActivity)
            {
                ClassPlacedCounts[lesson.ClassId] = ClassPlacedCounts.GetValueOrDefault(lesson.ClassId) + 1;

                if (lesson.TeacherId is not null)
                {
                    var dedupKey = lesson.IsLayered && !string.IsNullOrWhiteSpace(lesson.GroupId)
                        ? (lesson.TeacherId, true, lesson.GroupId, lesson.DayIndex, lesson.Period, lesson.LayerName)
                        : (lesson.TeacherId, false, lesson.ClassId, lesson.DayIndex, lesson.Period, string.Empty);

                    if (seenTeacherSlots.Add(dedupKey))
                        TeacherPlacedCounts[lesson.TeacherId] = TeacherPlacedCounts.GetValueOrDefault(lesson.TeacherId) + 1;
                }
            }
        }

        ClassRequiredHours = new Dictionary<string, int>(project.Classes.Count, StringComparer.Ordinal);
        TeacherIdsBySubject = new Dictionary<string, HashSet<string>>(project.Subjects.Count, StringComparer.Ordinal);
        TeacherRequiredHours = new Dictionary<string, int>(project.Teachers.Count, StringComparer.Ordinal);
        TeacherSubjectNames = new Dictionary<string, List<string>>(project.Teachers.Count, StringComparer.Ordinal);
        TeacherClassIds = new Dictionary<string, List<string>>(project.Teachers.Count, StringComparer.Ordinal);
        TeacherSubjectPairs = new HashSet<(string TeacherId, string SubjectId)>();
        TeacherFirstSubjectId = new Dictionary<string, string>(project.Teachers.Count, StringComparer.Ordinal);

        var assignmentTeachers = new Dictionary<(string ClassId, string SubjectId), List<string>>();
        for (var i = 0; i < project.Assignments.Count; i++)
        {
            var a = project.Assignments[i];
            ClassRequiredHours[a.ClassId] = ClassRequiredHours.GetValueOrDefault(a.ClassId) + a.WeeklyHours;

            if (!TeacherIdsBySubject.TryGetValue(a.SubjectId, out var subjectTeacherSet))
            {
                subjectTeacherSet = new HashSet<string>(StringComparer.Ordinal);
                TeacherIdsBySubject[a.SubjectId] = subjectTeacherSet;
            }
            subjectTeacherSet.Add(a.TeacherId);

            if (TeachersById.TryGetValue(a.TeacherId, out var teacher) && !string.IsNullOrWhiteSpace(teacher.Name))
            {
                var pair = (a.ClassId, a.SubjectId);
                if (!assignmentTeachers.TryGetValue(pair, out var names))
                {
                    names = [];
                    assignmentTeachers[pair] = names;
                }
                if (!names.Contains(teacher.Name))
                    names.Add(teacher.Name);
            }

            if (a.TeacherId is not null)
            {
                TeacherRequiredHours[a.TeacherId] = TeacherRequiredHours.GetValueOrDefault(a.TeacherId) + a.WeeklyHours;
                TeacherSubjectPairs.Add((a.TeacherId, a.SubjectId));
                TeacherFirstSubjectId.TryAdd(a.TeacherId, a.SubjectId);

                if (SubjectsById.TryGetValue(a.SubjectId, out var subj) && !string.IsNullOrWhiteSpace(subj.Name))
                {
                    if (!TeacherSubjectNames.TryGetValue(a.TeacherId, out var subNames))
                    {
                        subNames = [];
                        TeacherSubjectNames[a.TeacherId] = subNames;
                    }
                    if (!subNames.Contains(subj.Name))
                        subNames.Add(subj.Name);
                }

                if (ClassesById.ContainsKey(a.ClassId))
                {
                    if (!TeacherClassIds.TryGetValue(a.TeacherId, out var classList))
                    {
                        classList = [];
                        TeacherClassIds[a.TeacherId] = classList;
                    }
                    if (!classList.Contains(a.ClassId))
                        classList.Add(a.ClassId);
                }
            }
        }

        AssignmentCellTexts = new Dictionary<(string ClassId, string SubjectId), string>(assignmentTeachers.Count);
        foreach (var (pair, names) in assignmentTeachers)
            AssignmentCellTexts[pair] = string.Join("、", names);

        OverlayTextBySlot = new Dictionary<(string ClassId, int Day, int Period), string>();
        if (project.Activities.Count > 0)
        {
            var overlayLists = new Dictionary<(string ClassId, int Day, int Period), List<string>>();
            for (var i = 0; i < project.Activities.Count; i++)
            {
                var activity = project.Activities[i];
                if (activity.Mode != ActivityMode.Overlay) continue;

                var itemText = $"{activity.Name} {ActivityResolver.TimeText(activity)}";
                if (string.IsNullOrWhiteSpace(itemText)) continue;

                var periods = ActivityResolver.ResolvePeriods(project, activity);
                if (periods.Count == 0) continue;

                if (activity.ClassIds.Count == 0)
                {
                    for (var c = 0; c < project.Classes.Count; c++)
                    {
                        var classId = project.Classes[c].Id;
                        AddOverlayPeriods(overlayLists, classId, activity.DayIndex, periods, itemText);
                    }
                }
                else
                {
                    var seenClasses = new HashSet<string>(StringComparer.Ordinal);
                    for (var c = 0; c < activity.ClassIds.Count; c++)
                    {
                        var classId = activity.ClassIds[c];
                        if (seenClasses.Add(classId))
                            AddOverlayPeriods(overlayLists, classId, activity.DayIndex, periods, itemText);
                    }
                }
            }

            foreach (var (slotKey, items) in overlayLists)
                OverlayTextBySlot[slotKey] = string.Join("\n", items);
        }
    }

    private static void AddOverlayPeriods(
        Dictionary<(string ClassId, int Day, int Period), List<string>> overlayLists,
        string classId,
        int dayIndex,
        List<int> periods,
        string itemText)
    {
        for (var p = 0; p < periods.Count; p++)
        {
            var slotKey = (classId, dayIndex, periods[p]);
            if (!overlayLists.TryGetValue(slotKey, out var items))
            {
                items = [];
                overlayLists[slotKey] = items;
            }
            if (!items.Contains(itemText))
                items.Add(itemText);
        }
    }

    public LessonPlacement? LessonAt(string classId, int dayIndex, int period) =>
        FirstClassLesson.GetValueOrDefault((classId, dayIndex, period));

    public string CellText(string classId, int dayIndex, int period, LessonPlacement? lesson)
    {
        var text = LessonCell(lesson);
        if (OverlayTextBySlot.Count == 0) return text;
        if (!OverlayTextBySlot.TryGetValue((classId, dayIndex, period), out var overlayText) ||
            overlayText.Length == 0)
            return text;

        return text.Length == 0 ? overlayText : $"{text}\n{overlayText}";
    }

    public string LessonCell(LessonPlacement? lesson)
    {
        if (lesson is null) return string.Empty;

        if (lesson.IsActivity)
        {
            var activityHead = string.IsNullOrWhiteSpace(lesson.ActivityName) ? "活动" : lesson.ActivityName;
            var teacher = TeachersById.TryGetValue(lesson.TeacherId, out var actTeacher) ? actTeacher.Name : string.Empty;
            var second = string.IsNullOrWhiteSpace(lesson.ActivityTime)
                ? teacher
                : teacher.Length == 0
                    ? lesson.ActivityTime
                    : $"{lesson.ActivityTime} · {teacher}";
            return second.Length == 0 ? activityHead : $"{activityHead}\n{second}";
        }

        var subject = SubjectsById.TryGetValue(lesson.SubjectId, out var subj) ? subj.Name : string.Empty;
        var layer = LayerText(lesson, withSuffix: false);
        var teacherName = TeachersById.TryGetValue(lesson.TeacherId, out var t) ? t.Name : string.Empty;

        var head = subject;
        if (layer.Length > 0) head = head.Length > 0 ? $"{head} {layer}" : layer;
        if (head.Length == 0) head = teacherName;

        if (teacherName.Length == 0 || teacherName == head) return head;
        return $"{head}\n{teacherName}";
    }

    public string LayerText(LessonPlacement lesson, bool withSuffix)
    {
        if (!WeaveExportSupport.IsLayered(lesson)) return string.Empty;

        if (!string.IsNullOrWhiteSpace(lesson.GroupId) &&
            LayeredGroupsById.TryGetValue(lesson.GroupId, out var group))
        {
            if (!_groupLayerTexts.TryGetValue(lesson.GroupId, out var cached))
            {
                var names = new List<string>(group.Layers.Count);
                for (var i = 0; i < group.Layers.Count; i++)
                {
                    var n = group.Layers[i].Name;
                    if (!string.IsNullOrWhiteSpace(n)) names.Add(n);
                }

                if (names.Count == 0)
                {
                    cached = (string.Empty, string.Empty);
                }
                else
                {
                    var hasSuffix = false;
                    for (var i = 0; i < names.Count; i++)
                    {
                        if (names[i].EndsWith("层", StringComparison.Ordinal))
                        {
                            hasSuffix = true;
                            names[i] = names[i][..^1];
                        }
                    }
                    var joined = string.Join("/", names);
                    cached = (joined, hasSuffix ? joined + "层" : joined);
                }
                _groupLayerTexts[lesson.GroupId] = cached;
            }

            var fromGroup = withSuffix ? cached.WithSuffix : cached.Bare;
            if (fromGroup.Length > 0) return fromGroup;
        }

        if (string.IsNullOrWhiteSpace(lesson.LayerName)) return string.Empty;
        var bare = lesson.LayerName.EndsWith("层", StringComparison.Ordinal)
            ? lesson.LayerName[..^1]
            : lesson.LayerName;
        return withSuffix && lesson.LayerName.EndsWith("层", StringComparison.Ordinal) ? bare + "层" : bare;
    }

    public string TeacherCell(LessonPlacement lesson)
    {
        if (lesson.IsActivity)
            return string.IsNullOrWhiteSpace(lesson.ActivityName) ? "活动" : lesson.ActivityName;

        var className = ClassesById.TryGetValue(lesson.ClassId, out var cls) ? cls.Name : "未知班级";
        if (!WeaveExportSupport.IsLayered(lesson)) return className;

        var layer = TeacherLayerName(lesson);
        if (layer.Length == 0) layer = LayerText(lesson, withSuffix: true);
        var shortName = ShortClassNames.GetValueOrDefault(lesson.ClassId) ?? WeaveExportSupport.ShortClassName(className);
        return layer.Length > 0 ? $"{shortName} {layer}" : shortName;
    }

    public string TeacherLayerName(LessonPlacement lesson)
    {
        if (!WeaveExportSupport.IsLayered(lesson)) return string.Empty;

        if (!string.IsNullOrWhiteSpace(lesson.GroupId) &&
            LayeredGroupsById.TryGetValue(lesson.GroupId, out var group))
        {
            for (var i = 0; i < group.Layers.Count; i++)
            {
                var layer = group.Layers[i];
                if (layer.TeacherId == lesson.TeacherId)
                {
                    if (!string.IsNullOrWhiteSpace(layer.Name)) return layer.Name;
                    break;
                }
            }
        }

        return string.IsNullOrWhiteSpace(lesson.LayerName) ? string.Empty : lesson.LayerName;
    }

    public (int Placed, int Required) TeacherLoad(Teacher teacher)
    {
        var placed = TeacherPlacedCounts.GetValueOrDefault(teacher.Id);
        var required = TeacherRequiredHours.GetValueOrDefault(teacher.Id);
        if (required <= 0) required = teacher.WeeklyHours;
        return (placed, required);
    }

    public string SubjectText(Teacher teacher)
    {
        if (TeacherSubjectNames.TryGetValue(teacher.Id, out var names) && names.Count > 0)
            return string.Join("、", names);

        if (!string.IsNullOrWhiteSpace(teacher.Subject))
            return teacher.Subject;

        return "—";
    }
}
