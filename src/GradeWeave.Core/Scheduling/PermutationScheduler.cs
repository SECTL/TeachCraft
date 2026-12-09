using System.Diagnostics;
using GradeWeave.Core.Models;

namespace GradeWeave.Core.Scheduling;

/// <summary>
/// 以「每个班占满全部教学时段」为硬约束的排列式编排。
/// 每个班的 35 节课是一个排列，交换同一班的两节即可在不动班级网格的前提下
/// 消除教师冲突、教研/会议占用和同科每日超限，避免贪心留下的班级空洞。
/// </summary>
internal sealed class PermutationScheduler
{
    private const int Days = 5;
    private readonly WeaveProject _project;
    private readonly ScheduleOptions _options;
    private readonly CancellationToken _cancellation;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly List<int> _periods;
    private readonly Dictionary<int, int> _periodPosition = new();
    private readonly List<ClassPlan> _plans = [];
    private readonly List<WeaveTask> _tasks = [];
    private readonly List<UnplacedLesson> _unplaced = [];
    private readonly Dictionary<string, int> _classIndexMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _subjectIndexMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _teacherIndexMap = new(StringComparer.Ordinal);
    private readonly List<Subject> _subjectsByIndex = [];
    private readonly List<(ClassPlan Plan, int Slot)> _conflicts = [];
    private readonly List<string> _flexWarnings = [];
    private readonly int _slotCount;
    private readonly int _classCount;
    private readonly int _subjectCount;
    private readonly int _projectTeacherCount;
    private readonly int _totalTeacherCount;
    private readonly int[] _slotDay;
    private readonly int[] _slotPeriod;
    private readonly bool[] _teacherUnavailable;
    private readonly int[] _teacherSlotCount;
    private readonly int[] _fixedSubjectDayCount;
    private readonly int[] _fixedClassDayCount;
    private readonly int[] _teacherDemand;

    public PermutationScheduler(
        WeaveProject project, ScheduleOptions options, CancellationToken cancellation)
    {
        _project = project;
        _options = options;
        _cancellation = cancellation;
        _periods = project.Periods.Where(p => !p.IsExtension).Select(p => p.Index).OrderBy(p => p).ToList();
        for (var i = 0; i < _periods.Count; i++) _periodPosition[_periods[i]] = i;
        _slotCount = Days * _periods.Count;

        _slotDay = new int[_slotCount];
        _slotPeriod = new int[_slotCount];
        for (var slot = 0; slot < _slotCount; slot++)
        {
            _slotDay[slot] = slot / _periods.Count + 1;
            _slotPeriod[slot] = _periods[slot % _periods.Count];
        }

        var nextClassIdx = 0;
        for (var i = 0; i < _project.Classes.Count; i++)
        {
            if (_classIndexMap.TryAdd(_project.Classes[i].Id, nextClassIdx))
                nextClassIdx++;
        }
        _classCount = nextClassIdx;

        var nextSubjectIdx = 0;
        for (var i = 0; i < _project.Subjects.Count; i++)
        {
            var subject = _project.Subjects[i];
            if (_subjectIndexMap.TryAdd(subject.Id, nextSubjectIdx))
            {
                _subjectsByIndex.Add(subject);
                nextSubjectIdx++;
            }
        }
        _subjectCount = nextSubjectIdx;

        var projectTeachers = new List<Teacher>(_project.Teachers.Count);
        var nextTeacherIdx = 0;
        for (var i = 0; i < _project.Teachers.Count; i++)
        {
            var teacher = _project.Teachers[i];
            if (teacher.Id is not null && _teacherIndexMap.TryAdd(teacher.Id, nextTeacherIdx))
            {
                projectTeachers.Add(teacher);
                nextTeacherIdx++;
            }
        }
        _projectTeacherCount = nextTeacherIdx;

        for (var i = 0; i < _project.Lessons.Count; i++)
        {
            var tid = _project.Lessons[i].TeacherId;
            if (!string.IsNullOrEmpty(tid) && _teacherIndexMap.TryAdd(tid, nextTeacherIdx))
                nextTeacherIdx++;
        }

        for (var i = 0; i < _project.LayeredGroups.Count; i++)
        {
            var layers = _project.LayeredGroups[i].Layers;
            for (var j = 0; j < layers.Count; j++)
            {
                var tid = layers[j].TeacherId;
                if (!string.IsNullOrEmpty(tid) && _teacherIndexMap.TryAdd(tid, nextTeacherIdx))
                    nextTeacherIdx++;
            }
        }

        for (var i = 0; i < _project.Activities.Count; i++)
        {
            var tid = _project.Activities[i].TeacherId;
            if (!string.IsNullOrEmpty(tid) && _teacherIndexMap.TryAdd(tid, nextTeacherIdx))
                nextTeacherIdx++;
        }

        _totalTeacherCount = nextTeacherIdx;
        _teacherSlotCount = new int[_totalTeacherCount * _slotCount];
        _fixedSubjectDayCount = new int[_classCount * _subjectCount * Days];
        _fixedClassDayCount = new int[_classCount * Days];
        _teacherDemand = new int[_totalTeacherCount];
        _teacherUnavailable = BuildTeacherUnavailableTable(projectTeachers);
    }

    private bool[] BuildTeacherUnavailableTable(List<Teacher> projectTeachers)
    {
        var table = new bool[_totalTeacherCount * _slotCount];
        if (_slotCount == 0) return table;

        // 不在 project.Teachers 中的教师 ID（缺失教师）在所有时段均视为不可用。
        for (var tIdx = _projectTeacherCount; tIdx < _totalTeacherCount; tIdx++)
        {
            var offset = tIdx * _slotCount;
            Array.Fill(table, true, offset, _slotCount);
        }

        if (_projectTeacherCount == 0) return table;

        // 按槽位预分组教研与会议，避免内层线性扫描。
        List<ResearchBlock>?[]? researchBySlot = null;
        if (_project.ResearchBlocks.Count > 0)
        {
            researchBySlot = new List<ResearchBlock>?[_slotCount];
            for (var i = 0; i < _project.ResearchBlocks.Count; i++)
            {
                var block = _project.ResearchBlocks[i];
                if (block.DayIndex is < 1 or > Days) continue;
                for (var p = 0; p < _periods.Count; p++)
                {
                    var period = _periods[p];
                    if (period < block.StartPeriod || period > block.EndPeriod) continue;
                    var slot = (block.DayIndex - 1) * _periods.Count + p;
                    (researchBySlot[slot] ??= []).Add(block);
                }
            }
        }

        List<MeetingBlock>?[]? meetingsBySlot = null;
        if (_project.MeetingBlocks.Count > 0)
        {
            meetingsBySlot = new List<MeetingBlock>?[_slotCount];
            for (var i = 0; i < _project.MeetingBlocks.Count; i++)
            {
                var block = _project.MeetingBlocks[i];
                if (block.DayIndex is < 1 or > Days) continue;
                for (var p = 0; p < _periods.Count; p++)
                {
                    var period = _periods[p];
                    if (period < block.StartPeriod || period > block.EndPeriod) continue;
                    var slot = (block.DayIndex - 1) * _periods.Count + p;
                    (meetingsBySlot[slot] ??= []).Add(block);
                }
            }
        }

        if (researchBySlot is null && meetingsBySlot is null) return table;

        Dictionary<string, List<string>>? subjectIdsByName = null;
        Dictionary<string, HashSet<string>>? assignmentSubjectsByTeacher = null;
        if (researchBySlot is not null)
        {
            subjectIdsByName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var i = 0; i < _project.Subjects.Count; i++)
            {
                var subject = _project.Subjects[i];
                if (!subjectIdsByName.TryGetValue(subject.Name, out var list))
                {
                    list = [];
                    subjectIdsByName[subject.Name] = list;
                }

                list.Add(subject.Id);
            }

            assignmentSubjectsByTeacher = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            for (var i = 0; i < _project.Assignments.Count; i++)
            {
                var assignment = _project.Assignments[i];
                if (!assignmentSubjectsByTeacher.TryGetValue(assignment.TeacherId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    assignmentSubjectsByTeacher[assignment.TeacherId] = set;
                }

                set.Add(assignment.SubjectId);
            }
        }

        var teacherSubjects = new HashSet<string>(StringComparer.Ordinal);
        for (var tIdx = 0; tIdx < projectTeachers.Count; tIdx++)
        {
            var teacher = projectTeachers[tIdx];
            var offset = tIdx * _slotCount;

            teacherSubjects.Clear();
            if (researchBySlot is not null)
            {
                if (assignmentSubjectsByTeacher!.TryGetValue(teacher.Id, out var assigned))
                {
                    foreach (var sid in assigned)
                        teacherSubjects.Add(sid);
                }

                if (subjectIdsByName!.TryGetValue(teacher.Subject, out var byName))
                {
                    for (var i = 0; i < byName.Count; i++)
                        teacherSubjects.Add(byName[i]);
                }
            }

            for (var slot = 0; slot < _slotCount; slot++)
            {
                var unavailable = false;

                if (researchBySlot is not null && teacherSubjects.Count > 0)
                {
                    var blocks = researchBySlot[slot];
                    if (blocks is not null)
                    {
                        for (var b = 0; b < blocks.Count && !unavailable; b++)
                        {
                            var sids = blocks[b].SubjectIds;
                            for (var s = 0; s < sids.Count; s++)
                            {
                                if (teacherSubjects.Contains(sids[s]))
                                {
                                    unavailable = true;
                                    break;
                                }
                            }
                        }
                    }
                }

                if (!unavailable && meetingsBySlot is not null)
                {
                    var blocks = meetingsBySlot[slot];
                    if (blocks is not null)
                    {
                        for (var b = 0; b < blocks.Count; b++)
                        {
                            var block = blocks[b];
                            if (block.Name is null) continue;
                            if (block.AppliesToAllTeachers ||
                                ContainsOrdinal(block.TeacherIds, teacher.Id) ||
                                TeacherRoleMatcher.Matches(teacher.Roles, block.Roles))
                            {
                                unavailable = true;
                                break;
                            }
                        }
                    }
                }

                if (unavailable) table[offset + slot] = true;
            }
        }

        return table;
    }

    private static bool ContainsOrdinal(List<string> items, string value)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], value, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private bool IsTeacherUnavailableIndex(int teacherIndex, int slot) =>
        teacherIndex < 0 || _teacherUnavailable[teacherIndex * _slotCount + slot];

    private bool IsTeacherUnavailableId(string teacherId, int slot) =>
        !_teacherIndexMap.TryGetValue(teacherId, out var idx) || _teacherUnavailable[idx * _slotCount + slot];

    public ScheduleResult Run()
    {
        var result = new ScheduleResult();

        // 替换式活动先落成固定占位课；重排时这些格子会被跳过，活动不会丢。
        ActivityResolver.Apply(_project);
        PrepareFixedLessons();
        foreach (var warning in _flexWarnings)
            result.Messages.Add(warning);

        BuildTasks();
        result.TotalCount = _tasks.Count;

        if (_cancellation.IsCancellationRequested)
        {
            result.Messages.Add("编排已取消：只保留固定走班，未排新课时。");
            result.Elapsed = _clock.Elapsed;
            return result;
        }

        if (_tasks.Count == 0)
        {
            result.Messages.Add("没有需要编排的课时。");
            result.Elapsed = _clock.Elapsed;
            return result;
        }

        BuildClassPlans();

        var deadline = _options.TimeLimit <= TimeSpan.Zero
            ? TimeSpan.Zero
            : _clock.Elapsed + _options.TimeLimit;

        var conflicts = CollectConflicts();
        var iterations = 0;
        var stagnant = 0;
        var random = new Random(_options.RandomSeed);

        // 只以「硬冲突是否清零」作为结束条件；软惩罚不参与停机判断，避免代价累计误差提前退出。
        while (conflicts.Count > 0 && _clock.Elapsed < deadline && !_cancellation.IsCancellationRequested)
        {
            var (plan, slot) = conflicts[random.Next(conflicts.Count)];
            var target = FindBestSwap(plan, slot, random, out var delta);
            if (target is not null && delta < 0)
            {
                Swap(plan, slot, target.Value);
                stagnant = 0;
            }
            else
            {
                stagnant++;
                // 局部最优时做一次随机游走，避免在教师冲突之间来回卡住。
                if (stagnant > 400 || random.NextDouble() < 0.03)
                {
                    var usable = UsableSlots(plan);
                    if (usable.Count >= 2)
                    {
                        var a = usable[random.Next(usable.Count)];
                        var b = usable[random.Next(usable.Count)];
                        if (a != b)
                        {
                            Swap(plan, a, b);
                            stagnant = 0;
                        }
                    }
                }
            }

            iterations++;
            if ((iterations & 127) == 0)
                conflicts = CollectConflicts();
        }

        ResolveByRemoval();
        WriteLessons();
        result.PlacedCount = result.TotalCount - _unplaced.Sum(u => u.Count);
        result.Unplaced = _unplaced;
        result.Score = Math.Max(0, 1000 - Math.Min(1000, TotalCost()));
        result.Elapsed = _clock.Elapsed;
        result.Messages.Add(result.Unplaced.Count == 0
            ? $"自动编排完成：共 {result.TotalCount} 节，用时 {result.Elapsed.TotalSeconds:F1} 秒。"
            : $"自动编排完成：已排 {result.PlacedCount}/{result.TotalCount} 节，未排 {result.TotalCount - result.PlacedCount} 节，原因见清单。");

        return result;
    }

    // ----------------------------- 固定课与任务 -----------------------------

    private void PrepareFixedLessons()
    {
        _project.Lessons.RemoveAll(l => !l.IsFixed);

        // 先落用户固定时段的走班组（显式约束优先），再为自动安排组挑选共同空位。
        foreach (var group in _project.LayeredGroups.Where(g => !g.IsFlexible))
            BuildFixedGroupLessons(group);

        foreach (var group in _project.LayeredGroups.Where(g => g.IsFlexible))
            ResolveFlexibleGroup(group);

        // 走班的 A/B 层记录是同一班同一节的重复记录：班级占用只算一次，
        // 教师占用按「组 + 节次 + 层」只算一次（同层跨班合班上课）。
        var layeredClassSlots = new HashSet<(string ClassId, int Day, int Period)>();
        var layeredTeacherSlots = new HashSet<(string GroupId, int Slot, string Layer)>();

        foreach (var lesson in _project.Lessons.Where(l => l.IsFixed))
        {
            var slot = SlotOf(lesson.DayIndex, lesson.Period);
            if (slot < 0) continue;

            if (lesson.IsLayered)
            {
                if (!string.IsNullOrEmpty(lesson.TeacherId)
                    && layeredTeacherSlots.Add((lesson.GroupId, slot, lesson.LayerName)))
                    BumpTeacher(lesson.TeacherId, slot, 1);
            }
            else if (!string.IsNullOrEmpty(lesson.TeacherId))
            {
                BumpTeacher(lesson.TeacherId, slot, 1);
            }

            // 活动占位只锁班级格子与活动教师，不参与学科日分布。
            if (lesson.IsActivity) continue;

            // 固定课也计入班级的学科日分布，避免自动课把同一天堆到超限。
            if (lesson.DayIndex is >= 1 and <= Days)
            {
                var classSlot = (lesson.ClassId, lesson.DayIndex, lesson.Period);
                if (lesson.IsLayered && !layeredClassSlots.Add(classSlot)) continue;

                if (_classIndexMap.TryGetValue(lesson.ClassId, out var cIdx))
                {
                    var dayIdx = lesson.DayIndex - 1;
                    _fixedClassDayCount[cIdx * Days + dayIdx]++;
                    if (_subjectIndexMap.TryGetValue(lesson.SubjectId, out var sIdx))
                        _fixedSubjectDayCount[(cIdx * _subjectCount + sIdx) * Days + dayIdx]++;
                }
            }
        }
    }

    private void BuildFixedGroupLessons(LayeredClassGroup group)
    {
        if (string.IsNullOrWhiteSpace(group.Id)) group.Id = Guid.NewGuid().ToString("N");
        if (!_subjectIndexMap.ContainsKey(group.SubjectId)) return;
        if (group.ClassIds.Count == 0 || group.Layers.Count == 0) return;

        foreach (var classId in group.ClassIds.Distinct(StringComparer.Ordinal))
        {
            if (!_classIndexMap.ContainsKey(classId)) continue;
            foreach (var period in group.Periods)
            {
                foreach (var layer in group.Layers)
                {
                    if (string.IsNullOrWhiteSpace(layer.TeacherId)) continue;
                    if (_project.Lessons.Any(l => l.IsFixed && l.IsLayered && l.GroupId == group.Id
                            && l.ClassId == classId && l.DayIndex == group.DayIndex
                            && l.Period == period && l.LayerName == layer.Name))
                        continue;

                    _project.Lessons.Add(new LessonPlacement
                    {
                        ClassId = classId,
                        DayIndex = group.DayIndex,
                        Period = period,
                        SubjectId = group.SubjectId,
                        TeacherId = layer.TeacherId,
                        LayerName = layer.Name,
                        GroupId = group.Id,
                        IsLayered = true,
                        IsFixed = true,
                        Note = group.Name,
                    });
                }
            }
        }
    }

    /// <summary>
    /// 自动安排组：不占固定时段，按「参与班都空闲 + 各层教师都空闲 + 不撞教研会议 + 同科每日不超限」
    /// 挑出 WeeklyHours 个共同槽位。一个都挑不出时整组退化为普通课（课时由任课关系正常排），
    /// 并写入一条说明消息，绝不静默丢失走班安排。
    /// </summary>
    private void ResolveFlexibleGroup(LayeredClassGroup group)
    {
        group.ResolvedSlots.Clear();
        if (string.IsNullOrWhiteSpace(group.Id)) group.Id = Guid.NewGuid().ToString("N");

        if (!_subjectIndexMap.ContainsKey(group.SubjectId) ||
            group.ClassIds.Count == 0 || group.Layers.Count == 0)
            return;

        var classIds = group.ClassIds.Distinct(StringComparer.Ordinal)
            .Where(_classIndexMap.ContainsKey)
            .ToList();
        var layers = group.Layers
            .Where(l => !string.IsNullOrWhiteSpace(l.TeacherId))
            .ToList();
        if (classIds.Count == 0 || layers.Count == 0) return;

        var hours = Math.Clamp(group.WeeklyHours <= 0 ? 1 : group.WeeklyHours, 1, _slotCount);

        var classBusy = new HashSet<(string ClassId, int Day, int Period)>();
        var teacherBusy = new HashSet<(string TeacherId, int Day, int Period)>();
        var subjectDay = new Dictionary<(string ClassId, int Day), int>();
        foreach (var lesson in _project.Lessons)
        {
            if (SlotOf(lesson.DayIndex, lesson.Period) < 0) continue;
            classBusy.Add((lesson.ClassId, lesson.DayIndex, lesson.Period));
            if (!string.IsNullOrEmpty(lesson.TeacherId))
                teacherBusy.Add((lesson.TeacherId, lesson.DayIndex, lesson.Period));
            if (lesson.SubjectId == group.SubjectId)
            {
                var key = (lesson.ClassId, lesson.DayIndex);
                subjectDay[key] = subjectDay.GetValueOrDefault(key) + 1;
            }
        }

        var chosen = new List<(int Day, int Period)>();
        for (var day = 1; day <= Days; day++)
        {
            for (var p = 0; p < _periods.Count; p++)
            {
                if (chosen.Count >= hours) break;
                var period = _periods[p];
                var slot = (day - 1) * _periods.Count + p;

                if (classIds.Any(id => classBusy.Contains((id, day, period)))) continue;
                if (layers.Any(l => teacherBusy.Contains((l.TeacherId, day, period)))) continue;
                if (layers.Any(l => IsTeacherUnavailableId(l.TeacherId, slot)))
                    continue;
                if (classIds.Any(id =>
                        subjectDay.GetValueOrDefault((id, day)) >= _options.MaxSameSubjectPerDay))
                    continue;

                chosen.Add((day, period));
                foreach (var id in classIds)
                {
                    classBusy.Add((id, day, period));
                    subjectDay[(id, day)] = subjectDay.GetValueOrDefault((id, day)) + 1;
                }
                foreach (var layer in layers)
                    teacherBusy.Add((layer.TeacherId, day, period));
            }

            if (chosen.Count >= hours) break;
        }

        if (chosen.Count == 0)
        {
            _flexWarnings.Add(
                $"走班组「{group.Name}」找不到所有参与班与层教师共同空闲的时段，该组已按普通课编排。");
            return;
        }

        if (chosen.Count < hours)
            _flexWarnings.Add(
                $"走班组「{group.Name}」只自动安排了 {chosen.Count}/{hours} 节，其余课时按普通课编排。");

        foreach (var (day, period) in chosen)
        {
            foreach (var classId in classIds)
            {
                foreach (var layer in layers)
                {
                    if (_project.Lessons.Any(l => l.IsFixed && l.IsLayered && l.GroupId == group.Id
                            && l.ClassId == classId && l.DayIndex == day
                            && l.Period == period && l.LayerName == layer.Name))
                        continue;

                    _project.Lessons.Add(new LessonPlacement
                    {
                        ClassId = classId,
                        DayIndex = day,
                        Period = period,
                        SubjectId = group.SubjectId,
                        TeacherId = layer.TeacherId,
                        LayerName = layer.Name,
                        GroupId = group.Id,
                        IsLayered = true,
                        IsFixed = true,
                        Note = group.Name,
                    });
                }
            }
        }

        group.ResolvedSlots.AddRange(
            chosen.Select(slot => LayeredClassGroup.EncodeSlot(slot.Day, slot.Period)));
    }

    private void BuildTasks()
    {
        var layeredHours = new int[_classCount * _subjectCount];
        if (_project.LayeredGroups.Count > 0)
        {
            var seenClasses = new HashSet<int>();
            for (var i = 0; i < _project.LayeredGroups.Count; i++)
            {
                var group = _project.LayeredGroups[i];
                if (!_subjectIndexMap.TryGetValue(group.SubjectId, out var sIdx)) continue;
                var hours = group.IsFlexible
                    ? group.ResolvedSlots.Count
                    : Math.Max(0, group.EndPeriod - group.StartPeriod + 1);
                if (hours == 0) continue;

                seenClasses.Clear();
                for (var j = 0; j < group.ClassIds.Count; j++)
                {
                    if (_classIndexMap.TryGetValue(group.ClassIds[j], out var cIdx) && seenClasses.Add(cIdx))
                        layeredHours[cIdx * _subjectCount + sIdx] += hours;
                }
            }
        }

        var fixedNormalCounts = new int[_classCount * _subjectCount];
        for (var i = 0; i < _project.Lessons.Count; i++)
        {
            var l = _project.Lessons[i];
            if (!l.IsFixed || l.IsLayered || !IsTeachingPeriod(l.Period)) continue;
            if (_classIndexMap.TryGetValue(l.ClassId, out var cIdx) &&
                _subjectIndexMap.TryGetValue(l.SubjectId, out var sIdx))
            {
                fixedNormalCounts[cIdx * _subjectCount + sIdx]++;
            }
        }

        var index = 0;
        for (var a = 0; a < _project.Assignments.Count; a++)
        {
            var assignment = _project.Assignments[a];
            if (!_subjectIndexMap.TryGetValue(assignment.SubjectId, out var sIdx)) continue;
            var subject = _subjectsByIndex[sIdx];

            if (!_teacherIndexMap.TryGetValue(assignment.TeacherId, out var tIdx) || tIdx >= _projectTeacherCount)
            {
                AddUnplaced(assignment.ClassId, assignment.SubjectId, assignment.TeacherId,
                    Math.Max(1, assignment.WeeklyHours), "任课教师缺失");
                continue;
            }

            var cIdx = _classIndexMap.GetValueOrDefault(assignment.ClassId, -1);
            var pairIdx = cIdx >= 0 ? cIdx * _subjectCount + sIdx : -1;
            var remaining = Math.Max(0, assignment.WeeklyHours - (pairIdx >= 0 ? layeredHours[pairIdx] : 0));
            if (pairIdx >= 0) remaining -= fixedNormalCounts[pairIdx];

            var teacherCountIdx = string.IsNullOrEmpty(assignment.TeacherId) ? -1 : tIdx;
            for (var i = 0; i < remaining; i++)
            {
                _tasks.Add(new WeaveTask
                {
                    Index = index++,
                    ClassIndex = cIdx,
                    SubjectIndex = sIdx,
                    TeacherIndex = tIdx,
                    TeacherCountIndex = teacherCountIdx,
                    ClassId = assignment.ClassId,
                    SubjectId = assignment.SubjectId,
                    TeacherId = assignment.TeacherId,
                    IsMain = subject.IsMain,
                });
                _teacherDemand[tIdx]++;
            }
        }
    }

    private void BuildClassPlans()
    {
        var fixedSlotMask = new bool[_classCount * _slotCount];
        for (var i = 0; i < _project.Lessons.Count; i++)
        {
            var lesson = _project.Lessons[i];
            if (!lesson.IsFixed) continue;
            if (!_classIndexMap.TryGetValue(lesson.ClassId, out var cIdx)) continue;
            var slot = SlotOf(lesson.DayIndex, lesson.Period);
            if (slot >= 0) fixedSlotMask[cIdx * _slotCount + slot] = true;
        }

        var tasksByClass = new List<WeaveTask>?[_classCount];
        for (var i = 0; i < _tasks.Count; i++)
        {
            var task = _tasks[i];
            if (task.ClassIndex >= 0)
                (tasksByClass[task.ClassIndex] ??= []).Add(task);
        }

        for (var c = 0; c < _project.Classes.Count; c++)
        {
            var schoolClass = _project.Classes[c];
            var classIdx = _classIndexMap[schoolClass.Id];
            var fixedOffset = classIdx * _slotCount;

            var plan = new ClassPlan
            {
                ClassId = schoolClass.Id,
                ClassIndex = classIdx,
                Slots = new WeaveTask?[_slotCount],
                Usable = new bool[_slotCount],
                SubjectDayCount = new int[_subjectCount * Days],
                UsableSubjectDayCount = new int[_subjectCount * Days],
                DayCount = new int[Days],
            };
            Array.Copy(_fixedSubjectDayCount, classIdx * _subjectCount * Days, plan.SubjectDayCount, 0, _subjectCount * Days);
            Array.Copy(_fixedClassDayCount, classIdx * Days, plan.DayCount, 0, Days);

            for (var slot = 0; slot < _slotCount; slot++)
            {
                var usableSlot = !fixedSlotMask[fixedOffset + slot];
                plan.Usable[slot] = usableSlot;
                if (usableSlot) plan.UsableList.Add(slot);
            }

            var classTasks = tasksByClass[classIdx] ?? [];
            var usable = UsableSlots(plan);
            if (classTasks.Count > usable.Count)
            {
                for (var i = usable.Count; i < classTasks.Count; i++)
                    AddUnplaced(classTasks[i], "班级教学时段不足");
                classTasks = classTasks.GetRange(0, usable.Count);
            }

            AssignInitial(plan, classTasks);
            _plans.Add(plan);
        }
    }

    private void AssignInitial(ClassPlan plan, List<WeaveTask> tasks)
    {
        var free = new List<int>(UsableSlots(plan));
        var ordered = tasks
            .GroupBy(t => t.SubjectId, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .SelectMany(g => g.OrderByDescending(t => _teacherDemand[t.TeacherIndex]))
            .ToList();

        // 不用 string.GetHashCode：.NET 的字符串哈希按进程随机化，会让同一工程在不同进程里排出不同结果。
        var random = new Random(unchecked(_options.RandomSeed ^ StableHash(plan.ClassId)));
        foreach (var task in ordered)
        {
            if (free.Count == 0) break;

            var bestPos = 0;
            var bestScore = int.MaxValue;
            var subjOffset = task.SubjectIndex * Days;
            var teacherUnavailOffset = task.TeacherIndex * _slotCount;
            var teacherCountOffset = task.TeacherCountIndex >= 0 ? task.TeacherCountIndex * _slotCount : -1;

            for (var i = 0; i < free.Count; i++)
            {
                var slot = free[i];
                var dayIdx = _slotDay[slot] - 1;
                var period = _slotPeriod[slot];
                var score = 0;
                score += plan.SubjectDayCount[subjOffset + dayIdx] * 400;
                score += plan.DayCount[dayIdx] * 6;
                if (_teacherUnavailable[teacherUnavailOffset + slot])
                    score += 5000;
                if (teacherCountOffset >= 0)
                    score += _teacherSlotCount[teacherCountOffset + slot] * 9000;
                if (_options.PreferMainMorning && task.IsMain && period > 4) score += 2;
                score += random.Next(0, 3);

                if (score < bestScore)
                {
                    bestScore = score;
                    bestPos = i;
                }
            }

            var chosen = free[bestPos];
            free.RemoveAt(bestPos);
            plan.Slots[chosen] = task;
            BumpTask(plan, chosen, task, 1);
        }
    }

    // ----------------------------- 局部搜索 -----------------------------

    private List<(ClassPlan Plan, int Slot)> CollectConflicts()
    {
        _conflicts.Clear();
        var maxSame = _options.MaxSameSubjectPerDay;

        for (var p = 0; p < _plans.Count; p++)
        {
            var plan = _plans[p];
            var usable = plan.UsableList;
            var slots = plan.Slots;
            var subjectDayCount = plan.SubjectDayCount;

            for (var i = 0; i < usable.Count; i++)
            {
                var slot = usable[i];
                var task = slots[slot];
                if (task is null) continue;

                if (_teacherUnavailable[task.TeacherIndex * _slotCount + slot])
                {
                    _conflicts.Add((plan, slot));
                    continue;
                }

                var dayIdx = _slotDay[slot] - 1;
                if (subjectDayCount[task.SubjectIndex * Days + dayIdx] > maxSame)
                {
                    _conflicts.Add((plan, slot));
                    continue;
                }

                if (task.TeacherCountIndex >= 0 &&
                    _teacherSlotCount[task.TeacherCountIndex * _slotCount + slot] > 1)
                    _conflicts.Add((plan, slot));
            }
        }

        return _conflicts;
    }

    private int? FindBestSwap(ClassPlan plan, int slot, Random random, out int bestDelta)
    {
        var usable = UsableSlots(plan);
        bestDelta = int.MaxValue;
        int? best = null;
        if (usable.Count == 0) return null;

        // 冲突格只占少数，逐个评估同一班的全部可交换格，比随机抽样更容易找到最后几处改进。
        for (var i = 0; i < usable.Count; i++)
        {
            var target = usable[i];
            if (target == slot) continue;

            var delta = EvaluateSwapDelta(plan, slot, target);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                best = target;
            }
        }

        return best;
    }

    private int EvaluateSwapDelta(ClassPlan plan, int a, int b)
    {
        var taskA = plan.Slots[a];
        var taskB = plan.Slots[b];
        if (taskA is null && taskB is null) return 0;

        var delta = 0;

        // 1. 教研 / 会议不可排惩罚（1000 / 格）
        var unavailBefore = 0;
        var unavailAfter = 0;
        if (taskA is not null)
        {
            var tAOffset = taskA.TeacherIndex * _slotCount;
            if (_teacherUnavailable[tAOffset + a]) unavailBefore += 1000;
            if (_teacherUnavailable[tAOffset + b]) unavailAfter += 1000;
        }
        if (taskB is not null)
        {
            var tBOffset = taskB.TeacherIndex * _slotCount;
            if (_teacherUnavailable[tBOffset + b]) unavailBefore += 1000;
            if (_teacherUnavailable[tBOffset + a]) unavailAfter += 1000;
        }
        delta += unavailAfter - unavailBefore;

        // 2. 主科优先上午惩罚（1 / 格）
        if (_options.PreferMainMorning)
        {
            var afterA = _slotPeriod[a] > 4;
            var afterB = _slotPeriod[b] > 4;
            if (afterA != afterB)
            {
                if (taskA is { IsMain: true }) delta += afterB ? 1 : -1;
                if (taskB is { IsMain: true }) delta += afterA ? 1 : -1;
            }
        }

        // 3. 同科每日节数超限惩罚：固定课计入 SubjectDayCount (totalCount) 但不在 UsableList 内，
        //    故每对 (subject, day) 对 ClassCost 的贡献为 usableCount * max(0, totalCount - Max) * 100。
        var dayIdxA = _slotDay[a] - 1;
        var dayIdxB = _slotDay[b] - 1;
        var subjA = taskA is not null ? taskA.SubjectIndex : -1;
        var subjB = taskB is not null ? taskB.SubjectIndex : -1;
        if (dayIdxA != dayIdxB && subjA != subjB)
        {
            var maxSame = _options.MaxSameSubjectPerDay;
            if (subjA >= 0)
            {
                var offA = subjA * Days + dayIdxA;
                var tOldA = plan.SubjectDayCount[offA];
                var uOldA = plan.UsableSubjectDayCount[offA];
                delta += SubjectDayCost(tOldA - 1, uOldA - 1, maxSame) - SubjectDayCost(tOldA, uOldA, maxSame);

                var offB = subjA * Days + dayIdxB;
                var tNewA = plan.SubjectDayCount[offB];
                var uNewA = plan.UsableSubjectDayCount[offB];
                delta += SubjectDayCost(tNewA + 1, uNewA + 1, maxSame) - SubjectDayCost(tNewA, uNewA, maxSame);
            }
            if (subjB >= 0)
            {
                var offB = subjB * Days + dayIdxB;
                var tOldB = plan.SubjectDayCount[offB];
                var uOldB = plan.UsableSubjectDayCount[offB];
                delta += SubjectDayCost(tOldB - 1, uOldB - 1, maxSame) - SubjectDayCost(tOldB, uOldB, maxSame);

                var offA = subjB * Days + dayIdxA;
                var tNewB = plan.SubjectDayCount[offA];
                var uNewB = plan.UsableSubjectDayCount[offA];
                delta += SubjectDayCost(tNewB + 1, uNewB + 1, maxSame) - SubjectDayCost(tNewB, uNewB, maxSame);
            }
        }

        // 4. 教师同节冲突增量：严格保持与原 EvaluateSwap 相同的局部差值公式
        //    (TeacherCostOf_new(B, a) + TeacherCostOf_new(A, b)) - (TeacherCostOf_old(A, a) + TeacherCostOf_old(B, b))
        var tcA = taskA is not null ? taskA.TeacherCountIndex : -1;
        var tcB = taskB is not null ? taskB.TeacherCountIndex : -1;
        if (tcA != tcB)
        {
            if (tcA >= 0)
            {
                var oldCount = _teacherSlotCount[tcA * _slotCount + a];
                if (oldCount > 1) delta -= (oldCount - 1) * 500;
                delta += _teacherSlotCount[tcA * _slotCount + b] * 500;
            }
            if (tcB >= 0)
            {
                var oldCount = _teacherSlotCount[tcB * _slotCount + b];
                if (oldCount > 1) delta -= (oldCount - 1) * 500;
                delta += _teacherSlotCount[tcB * _slotCount + a] * 500;
            }
        }

        return delta;
    }

    private static int SubjectDayCost(int totalCount, int usableCount, int maxSame) =>
        totalCount > maxSame ? usableCount * (totalCount - maxSame) * 100 : 0;

    private void Swap(ClassPlan plan, int a, int b)
    {
        if (a == b) return;
        var taskA = plan.Slots[a];
        var taskB = plan.Slots[b];
        if (taskA is null && taskB is null) return;

        if (taskA is not null) BumpTask(plan, a, taskA, -1);
        if (taskB is not null) BumpTask(plan, b, taskB, -1);
        plan.Slots[a] = taskB;
        plan.Slots[b] = taskA;
        if (taskB is not null) BumpTask(plan, a, taskB, 1);
        if (taskA is not null) BumpTask(plan, b, taskA, 1);
    }

    private int ClassCost(ClassPlan plan)
    {
        var cost = 0;
        var maxSame = _options.MaxSameSubjectPerDay;
        var preferMorning = _options.PreferMainMorning;
        var usable = plan.UsableList;
        for (var i = 0; i < usable.Count; i++)
        {
            var slot = usable[i];
            var task = plan.Slots[slot];
            if (task is null) continue;

            if (_teacherUnavailable[task.TeacherIndex * _slotCount + slot])
                cost += 1000;

            var dayIdx = _slotDay[slot] - 1;
            var count = plan.SubjectDayCount[task.SubjectIndex * Days + dayIdx];
            if (count > maxSame)
                cost += (count - maxSame) * 100;

            if (preferMorning && task.IsMain && _slotPeriod[slot] > 4) cost += 1;
        }

        return cost;
    }

    private int TotalCost()
    {
        var total = 0;
        for (var i = 0; i < _plans.Count; i++)
            total += ClassCost(_plans[i]);
        for (var i = 0; i < _teacherSlotCount.Length; i++)
        {
            var count = _teacherSlotCount[i];
            if (count > 1) total += (count - 1) * 500;
        }
        return total;
    }

    // ----------------------------- 收尾 -----------------------------

    private void ResolveByRemoval()
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var p = 0; p < _plans.Count; p++)
            {
                var plan = _plans[p];
                var usable = plan.UsableList;
                for (var i = 0; i < usable.Count; i++)
                {
                    var slot = usable[i];
                    var task = plan.Slots[slot];
                    if (task is null) continue;

                    var dayIdx = _slotDay[slot] - 1;
                    var unavailable = _teacherUnavailable[task.TeacherIndex * _slotCount + slot];
                    var dayCount = plan.SubjectDayCount[task.SubjectIndex * Days + dayIdx];
                    var teacherCount = task.TeacherCountIndex >= 0
                        ? _teacherSlotCount[task.TeacherCountIndex * _slotCount + slot]
                        : 0;

                    if (!unavailable && dayCount <= _options.MaxSameSubjectPerDay && teacherCount <= 1)
                        continue;

                    BumpTask(plan, slot, task, -1);
                    plan.Slots[slot] = null;
                    AddUnplaced(task, unavailable
                        ? "教研/会议占用"
                        : dayCount > _options.MaxSameSubjectPerDay ? "同科每日节数上限" : "教师冲突");
                    changed = true;
                }
            }

            // 固定课之间的教师冲突无法通过交换解决，但可以在结果里保留并由冲突检查报告。
        }
    }

    private void WriteLessons()
    {
        _project.Lessons.RemoveAll(l => !l.IsFixed);
        foreach (var plan in _plans)
        {
            foreach (var slot in UsableSlots(plan))
            {
                var task = plan.Slots[slot];
                if (task is null) continue;
                var day = _slotDay[slot];
                var period = _slotPeriod[slot];
                _project.Lessons.Add(new LessonPlacement
                {
                    ClassId = task.ClassId,
                    DayIndex = day,
                    Period = period,
                    SubjectId = task.SubjectId,
                    TeacherId = task.TeacherId,
                });
            }
        }
    }

    // ----------------------------- 计数与工具 -----------------------------

    private void BumpTask(ClassPlan plan, int slot, WeaveTask task, int delta)
    {
        var dayIdx = _slotDay[slot] - 1;
        if (task.TeacherCountIndex >= 0)
            _teacherSlotCount[task.TeacherCountIndex * _slotCount + slot] += delta;

        var subjOffset = task.SubjectIndex * Days + dayIdx;
        plan.SubjectDayCount[subjOffset] += delta;
        plan.UsableSubjectDayCount[subjOffset] += delta;
        plan.DayCount[dayIdx] += delta;
    }

    private void BumpTeacher(string teacherId, int slot, int delta)
    {
        if (_teacherIndexMap.TryGetValue(teacherId, out var tIdx))
            _teacherSlotCount[tIdx * _slotCount + slot] += delta;
    }

    private static List<int> UsableSlots(ClassPlan plan) => plan.UsableList;

    private static int StableHash(string text)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in text)
            {
                hash ^= c;
                hash *= 16777619u;
            }

            return (int)(hash & 0x7FFFFFFF);
        }
    }

    private int SlotOf(int day, int period)
    {
        if (day < 1 || day > Days || !_periodPosition.TryGetValue(period, out var position)) return -1;
        return (day - 1) * _periods.Count + position;
    }

    private bool IsTeachingPeriod(int period) => _periodPosition.ContainsKey(period);

    private void AddUnplaced(WeaveTask task, string reason) =>
        AddUnplaced(task.ClassId, task.SubjectId, task.TeacherId, 1, reason);

    private void AddUnplaced(string classId, string subjectId, string teacherId, int count, string reason)
    {
        var existing = _unplaced.FirstOrDefault(u =>
            u.ClassId == classId && u.SubjectId == subjectId && u.TeacherId == teacherId && u.Reason == reason);
        if (existing is not null)
        {
            existing.Count += count;
            return;
        }

        _unplaced.Add(new UnplacedLesson
        {
            ClassId = classId,
            SubjectId = subjectId,
            TeacherId = teacherId,
            Count = count,
            Reason = reason,
        });
    }

    private sealed class ClassPlan
    {
        public string ClassId = string.Empty;
        public int ClassIndex;
        public WeaveTask?[] Slots = [];
        public bool[] Usable = [];
        public List<int> UsableList = [];
        public int[] SubjectDayCount = [];
        public int[] UsableSubjectDayCount = [];
        public int[] DayCount = [];
    }

    private sealed class WeaveTask
    {
        public int Index { get; init; }
        public int ClassIndex { get; init; }
        public int SubjectIndex { get; init; }
        public int TeacherIndex { get; init; }
        public int TeacherCountIndex { get; init; }
        public string ClassId { get; init; } = string.Empty;
        public string SubjectId { get; init; } = string.Empty;
        public string TeacherId { get; init; } = string.Empty;
        public bool IsMain { get; init; }
    }
}
