using GradeWeave.Core.Models;

namespace GradeWeave.Core.Scheduling;

/// <summary>检查教师冲突、班级冲突、教研/会议占用、走班同步与课时缺口。</summary>
public sealed class ConflictAnalyzer
{
    public List<WeaveConflict> Analyze(WeaveProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var conflicts = new List<WeaveConflict>();
        var index = BuildIndex(project);

        DetectTeacherClashes(index, conflicts);
        DetectClassClashes(index, conflicts);
        DetectTeacherUnavailable(index, conflicts);
        DetectLayeredClashes(index, conflicts);
        DetectMissingTeachers(project, index, conflicts);
        DetectHourMismatch(index, conflicts);
        DetectUnplaced(index, conflicts);

        conflicts.Sort(CompareConflicts);
        return conflicts;
    }

    private static AnalyzeIndex BuildIndex(WeaveProject project)
    {
        var teachingPeriods = new HashSet<int>();
        for (var i = 0; i < project.Periods.Count; i++)
        {
            var period = project.Periods[i];
            if (!period.IsExtension)
                teachingPeriods.Add(period.Index);
        }

        var classesById = new Dictionary<string, SchoolClass>(project.Classes.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Classes.Count; i++)
        {
            var item = project.Classes[i];
            classesById.TryAdd(item.Id, item);
        }

        var subjectsById = new Dictionary<string, Subject>(project.Subjects.Count, StringComparer.Ordinal);
        var subjectsByName = new Dictionary<string, List<string>>(project.Subjects.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Subjects.Count; i++)
        {
            var item = project.Subjects[i];
            subjectsById.TryAdd(item.Id, item);
            if (!subjectsByName.TryGetValue(item.Name, out var list))
            {
                list = [];
                subjectsByName[item.Name] = list;
            }
            list.Add(item.Id);
        }

        var teachersById = new Dictionary<string, Teacher>(project.Teachers.Count, StringComparer.Ordinal);
        for (var i = 0; i < project.Teachers.Count; i++)
        {
            var item = project.Teachers[i];
            teachersById.TryAdd(item.Id, item);
        }

        var teacherSubjectIds = new Dictionary<string, HashSet<string>>(project.Teachers.Count, StringComparer.Ordinal);
        var assignmentGroups = new List<AssignmentGroup>();
        var assignmentGroupMap = new Dictionary<(string ClassId, string SubjectId), AssignmentGroup>();
        for (var i = 0; i < project.Assignments.Count; i++)
        {
            var assignment = project.Assignments[i];
            var key = (assignment.ClassId, assignment.SubjectId);
            if (!assignmentGroupMap.TryGetValue(key, out var group))
            {
                group = new AssignmentGroup(assignment.ClassId, assignment.SubjectId, []);
                assignmentGroupMap[key] = group;
                assignmentGroups.Add(group);
            }
            group.Assignments.Add(assignment);

            if (assignment.TeacherId is not null)
            {
                if (!teacherSubjectIds.TryGetValue(assignment.TeacherId, out var subjectSet))
                {
                    subjectSet = new HashSet<string>(StringComparer.Ordinal);
                    teacherSubjectIds[assignment.TeacherId] = subjectSet;
                }
                subjectSet.Add(assignment.SubjectId);
            }
        }

        if (project.ResearchBlocks.Count > 0)
        {
            for (var i = 0; i < project.Teachers.Count; i++)
            {
                var teacher = project.Teachers[i];
                if (teacher.Subject is not null && subjectsByName.TryGetValue(teacher.Subject, out var byName))
                {
                    if (!teacherSubjectIds.TryGetValue(teacher.Id, out var subjectSet))
                    {
                        subjectSet = new HashSet<string>(StringComparer.Ordinal);
                        teacherSubjectIds[teacher.Id] = subjectSet;
                    }
                    for (var j = 0; j < byName.Count; j++)
                        subjectSet.Add(byName[j]);
                }
            }
        }

        var researchBlocksByDay = new Dictionary<int, List<ResearchBlock>>();
        for (var i = 0; i < project.ResearchBlocks.Count; i++)
        {
            var block = project.ResearchBlocks[i];
            if (!researchBlocksByDay.TryGetValue(block.DayIndex, out var list))
            {
                list = [];
                researchBlocksByDay[block.DayIndex] = list;
            }
            list.Add(block);
        }

        var meetingBlocksByDay = new Dictionary<int, List<MeetingBlock>>();
        for (var i = 0; i < project.MeetingBlocks.Count; i++)
        {
            var block = project.MeetingBlocks[i];
            if (!meetingBlocksByDay.TryGetValue(block.DayIndex, out var list))
            {
                list = [];
                meetingBlocksByDay[block.DayIndex] = list;
            }
            list.Add(block);
        }

        var lessonsByTeacherSlot = new Dictionary<(string TeacherId, int DayIndex, int Period), List<LessonPlacement>>(
            project.Lessons.Count);
        var lessonsByClassSlot = new Dictionary<(string ClassId, int DayIndex, int Period), List<LessonPlacement>>(
            project.Lessons.Count);
        var teachingSlotsByClassSubject = new Dictionary<(string ClassId, string SubjectId), HashSet<(int DayIndex, int Period)>>();

        for (var i = 0; i < project.Lessons.Count; i++)
        {
            var lesson = project.Lessons[i];
            if (!string.IsNullOrWhiteSpace(lesson.TeacherId))
            {
                var tKey = (lesson.TeacherId, lesson.DayIndex, lesson.Period);
                if (!lessonsByTeacherSlot.TryGetValue(tKey, out var tList))
                {
                    tList = [];
                    lessonsByTeacherSlot[tKey] = tList;
                }
                tList.Add(lesson);
            }

            var cKey = (lesson.ClassId, lesson.DayIndex, lesson.Period);
            if (!lessonsByClassSlot.TryGetValue(cKey, out var cList))
            {
                cList = [];
                lessonsByClassSlot[cKey] = cList;
            }
            cList.Add(lesson);

            if (teachingPeriods.Contains(lesson.Period))
            {
                var csKey = (lesson.ClassId, lesson.SubjectId);
                if (!teachingSlotsByClassSubject.TryGetValue(csKey, out var slotSet))
                {
                    slotSet = new HashSet<(int DayIndex, int Period)>();
                    teachingSlotsByClassSubject[csKey] = slotSet;
                }
                slotSet.Add((lesson.DayIndex, lesson.Period));
            }
        }

        return new AnalyzeIndex(
            classesById,
            subjectsById,
            teachersById,
            teacherSubjectIds,
            researchBlocksByDay,
            meetingBlocksByDay,
            assignmentGroups,
            lessonsByTeacherSlot,
            lessonsByClassSlot,
            teachingSlotsByClassSubject)
        {
            SourceProject = project,
        };
    }

    private static void DetectTeacherClashes(AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        foreach (var (key, lessons) in index.LessonsByTeacherSlot)
        {
            if (!HasMultipleBookings(lessons)) continue;

            var classes = new List<string>(lessons.Count);
            var subjects = new List<string>(lessons.Count);
            for (var i = 0; i < lessons.Count; i++)
            {
                var lesson = lessons[i];
                var cName = ClassName(index, lesson.ClassId);
                if (!classes.Contains(cName)) classes.Add(cName);
                var sName = LessonLabel(index, lesson);
                if (!subjects.Contains(sName)) subjects.Add(sName);
            }

            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.TeacherClash,
                TeacherId = key.TeacherId,
                DayIndex = key.DayIndex,
                Period = key.Period,
                Message = $"教师冲突：{TeacherName(index, key.TeacherId)} 在 {SlotText(key.DayIndex, key.Period)} " +
                          $"同时承担 {string.Join("、", classes)} 的 {string.Join("、", subjects)}。",
            });
        }
    }

    private static void DetectClassClashes(AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        foreach (var (key, lessons) in index.LessonsByClassSlot)
        {
            if (!HasMultipleBookings(lessons)) continue;

            var subjects = new List<string>(lessons.Count);
            var teachers = new List<string>(lessons.Count);
            for (var i = 0; i < lessons.Count; i++)
            {
                var lesson = lessons[i];
                var sName = LessonLabel(index, lesson);
                if (!subjects.Contains(sName)) subjects.Add(sName);
                if (!string.IsNullOrWhiteSpace(lesson.TeacherId))
                {
                    var tName = TeacherName(index, lesson.TeacherId);
                    if (!teachers.Contains(tName)) teachers.Add(tName);
                }
            }

            var teacherText = teachers.Count > 0 ? $"，任课教师 {string.Join("、", teachers)}" : string.Empty;
            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.ClassClash,
                ClassId = key.ClassId,
                DayIndex = key.DayIndex,
                Period = key.Period,
                Message = $"班级冲突：{ClassName(index, key.ClassId)} 在 {SlotText(key.DayIndex, key.Period)} " +
                          $"同时排了 {string.Join("、", subjects)}{teacherText}。",
            });
        }
    }

    private static void DetectTeacherUnavailable(AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        foreach (var (key, lessons) in index.LessonsByTeacherSlot)
        {
            var reason = UnavailableReason(index, key.TeacherId, key.DayIndex, key.Period);
            if (reason is null) continue;

            var details = new List<string>(lessons.Count);
            for (var i = 0; i < lessons.Count; i++)
            {
                var lesson = lessons[i];
                var detail = $"{ClassName(index, lesson.ClassId)} {LessonLabel(index, lesson)}";
                if (!details.Contains(detail)) details.Add(detail);
            }

            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.TeacherUnavailable,
                TeacherId = key.TeacherId,
                DayIndex = key.DayIndex,
                Period = key.Period,
                Message = $"教研/会议占用：{TeacherName(index, key.TeacherId)} 在 {SlotText(key.DayIndex, key.Period)} " +
                          $"应参加「{reason}」，却排了 {string.Join("、", details)}。",
            });
        }
    }

    private static void DetectLayeredClashes(AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        var project = index.SourceProject;
        foreach (var group in project.LayeredGroups)
        {
            var groupName = string.IsNullOrWhiteSpace(group.Name) ? group.Id : group.Name;
            var slots = GroupSlots(group);
            var (firstDay, firstPeriod) = slots.Count > 0 ? slots[0] : (0, 0);

            if (!index.SubjectsById.ContainsKey(group.SubjectId))
            {
                conflicts.Add(new WeaveConflict
                {
                    Kind = ConflictKind.LayeredClash,
                    DayIndex = firstDay,
                    Period = firstPeriod,
                    Message = $"走班组「{groupName}」引用的学科不存在，无法核对分层授课。",
                });
                continue;
            }

            if (group.ClassIds.Count == 0 || group.Layers.Count == 0)
            {
                conflicts.Add(new WeaveConflict
                {
                    Kind = ConflictKind.LayeredClash,
                    DayIndex = firstDay,
                    Period = firstPeriod,
                    Message = $"走班组「{groupName}」未指定参与班级或分层。",
                });
            }

            foreach (var classId in group.ClassIds.Distinct(StringComparer.Ordinal))
            {
                if (index.ClassesById.ContainsKey(classId)) continue;
                conflicts.Add(new WeaveConflict
                {
                    Kind = ConflictKind.LayeredClash,
                    DayIndex = firstDay,
                    Period = firstPeriod,
                    Message = $"走班组「{groupName}」引用了不存在的班级 {classId}。",
                });
            }

            var validLayers = new List<LayeredClassLayer>();
            foreach (var layer in group.Layers)
            {
                var layerName = string.IsNullOrWhiteSpace(layer.Name) ? "未命名层" : layer.Name;
                if (string.IsNullOrWhiteSpace(layer.TeacherId))
                {
                    conflicts.Add(new WeaveConflict
                    {
                        Kind = ConflictKind.LayeredClash,
                        DayIndex = firstDay,
                        Period = firstPeriod,
                        Message = $"缺少层教师：走班组「{groupName}」的 {layerName} 未指定教师。",
                    });
                    continue;
                }

                if (!index.TeachersById.ContainsKey(layer.TeacherId))
                {
                    conflicts.Add(new WeaveConflict
                    {
                        Kind = ConflictKind.LayeredClash,
                        TeacherId = layer.TeacherId,
                        DayIndex = firstDay,
                        Period = firstPeriod,
                        Message = $"缺少层教师：走班组「{groupName}」的 {layerName} 教师编号 {layer.TeacherId} 不存在。",
                    });
                    continue;
                }

                validLayers.Add(layer);
            }

            // 自动安排组尚未落位（编排时找不到共同空位）：调度器已给出说明，这里不再逐节核对。
            if (group.IsFlexible && slots.Count == 0) continue;

            // 层教师在同一时段被排了走班组之外的课。
            foreach (var layer in validLayers)
            {
                foreach (var (day, period) in slots)
                {
                    if (!index.LessonsByTeacherSlot.TryGetValue((layer.TeacherId, day, period), out var tLessons))
                        continue;

                    LessonPlacement? other = null;
                    for (var i = 0; i < tLessons.Count; i++)
                    {
                        var candidate = tLessons[i];
                        if (!(candidate.IsLayered && candidate.GroupId == group.Id))
                        {
                            other = candidate;
                            break;
                        }
                    }

                    if (other is null) continue;

                    conflicts.Add(new WeaveConflict
                    {
                        Kind = ConflictKind.LayeredClash,
                        TeacherId = layer.TeacherId,
                        DayIndex = day,
                        Period = period,
                        Message = $"层教师冲突：{layer.Name} 教师 {TeacherName(index, layer.TeacherId)} 在 " +
                                  $"{SlotText(day, period)} 同时被排了 " +
                                  $"{ClassName(index, other.ClassId)} {SubjectName(index, other.SubjectId)}。",
                    });
                }
            }

            var groupSlotLessons = new List<LessonPlacement>();
            foreach (var classId in group.ClassIds.Distinct(StringComparer.Ordinal))
            {
                if (!index.ClassesById.ContainsKey(classId)) continue;

                foreach (var (day, period) in slots)
                {
                    groupSlotLessons.Clear();
                    if (index.LessonsByClassSlot.TryGetValue((classId, day, period), out var cLessons))
                    {
                        for (var i = 0; i < cLessons.Count; i++)
                        {
                            var candidate = cLessons[i];
                            if (candidate.GroupId == group.Id)
                                groupSlotLessons.Add(candidate);
                        }
                    }

                    var slot = SlotText(day, period);

                    if (groupSlotLessons.Count == 0)
                    {
                        conflicts.Add(new WeaveConflict
                        {
                            Kind = ConflictKind.LayeredClash,
                            ClassId = classId,
                            DayIndex = day,
                            Period = period,
                            Message = $"走班缺记录：{ClassName(index, classId)} {slot} 未生成 " +
                                      $"{SubjectName(index, group.SubjectId)} 的分层授课记录。",
                        });
                        continue;
                    }

                    for (var i = 0; i < groupSlotLessons.Count; i++)
                    {
                        var lesson = groupSlotLessons[i];
                        if (lesson.SubjectId != group.SubjectId)
                        {
                            conflicts.Add(new WeaveConflict
                            {
                                Kind = ConflictKind.LayeredClash,
                                ClassId = classId,
                                TeacherId = lesson.TeacherId,
                                DayIndex = day,
                                Period = period,
                                Message = $"走班学科不符：{ClassName(index, classId)} {slot} 应上 " +
                                          $"{SubjectName(index, group.SubjectId)}，实为 {SubjectName(index, lesson.SubjectId)}。",
                            });
                            break;
                        }
                    }

                    foreach (var layer in group.Layers)
                    {
                        var layerName = string.IsNullOrWhiteSpace(layer.Name) ? "未命名层" : layer.Name;
                        LessonPlacement? named = null;
                        for (var i = 0; i < groupSlotLessons.Count; i++)
                        {
                            if (groupSlotLessons[i].LayerName == layer.Name)
                            {
                                named = groupSlotLessons[i];
                                break;
                            }
                        }

                        if (named is null)
                        {
                            conflicts.Add(new WeaveConflict
                            {
                                Kind = ConflictKind.LayeredClash,
                                ClassId = classId,
                                DayIndex = day,
                                Period = period,
                                Message = $"走班缺记录：{ClassName(index, classId)} {slot} 缺少 {layerName} 记录。",
                            });
                            continue;
                        }

                        if (!string.IsNullOrWhiteSpace(layer.TeacherId) && named.TeacherId != layer.TeacherId)
                        {
                            conflicts.Add(new WeaveConflict
                            {
                                Kind = ConflictKind.LayeredClash,
                                ClassId = classId,
                                TeacherId = named.TeacherId,
                                DayIndex = day,
                                Period = period,
                                Message = $"走班层教师不符：{ClassName(index, classId)} {slot} 的 {layerName} 应为 " +
                                          $"{TeacherName(index, layer.TeacherId)}，实为 {TeacherName(index, named.TeacherId)}。",
                            });
                        }
                    }
                }
            }
        }
    }

    /// <summary>走班组占用的槽位：固定时段用配置区间；自动安排组用编排落位结果。</summary>
    private static List<(int Day, int Period)> GroupSlots(LayeredClassGroup group) =>
        group.Slots().ToList();

    private static void DetectMissingTeachers(
        WeaveProject project, AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        for (var i = 0; i < project.Lessons.Count; i++)
        {
            var lesson = project.Lessons[i];
            // 活动可以没有任课教师（例如全年级广播的书法课），不按普通课要求教师。
            if (lesson.IsActivity) continue;

            if (string.IsNullOrWhiteSpace(lesson.TeacherId))
            {
                conflicts.Add(new WeaveConflict
                {
                    Kind = ConflictKind.MissingTeacher,
                    ClassId = lesson.ClassId,
                    DayIndex = lesson.DayIndex,
                    Period = lesson.Period,
                    Message = $"缺少教师：{ClassName(index, lesson.ClassId)} " +
                              $"{SlotText(lesson.DayIndex, lesson.Period)} 的 " +
                              $"{SubjectName(index, lesson.SubjectId)} 未指定任课教师。",
                });
                continue;
            }

            if (index.TeachersById.ContainsKey(lesson.TeacherId)) continue;

            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.MissingTeacher,
                ClassId = lesson.ClassId,
                TeacherId = lesson.TeacherId,
                DayIndex = lesson.DayIndex,
                Period = lesson.Period,
                Message = $"缺少教师：{ClassName(index, lesson.ClassId)} " +
                          $"{SlotText(lesson.DayIndex, lesson.Period)} 的 " +
                          $"{SubjectName(index, lesson.SubjectId)} 任课教师编号 {lesson.TeacherId} 不存在。",
            });
        }

        for (var i = 0; i < project.Assignments.Count; i++)
        {
            var assignment = project.Assignments[i];
            if (!string.IsNullOrWhiteSpace(assignment.TeacherId) &&
                index.TeachersById.ContainsKey(assignment.TeacherId))
                continue;

            var teacherText = string.IsNullOrWhiteSpace(assignment.TeacherId)
                ? "未指定任课教师"
                : $"任课教师编号 {assignment.TeacherId} 不存在";
            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.MissingTeacher,
                ClassId = assignment.ClassId,
                TeacherId = assignment.TeacherId,
                Message = $"缺少教师：{ClassName(index, assignment.ClassId)} " +
                          $"{SubjectName(index, assignment.SubjectId)} 的{teacherText}。",
            });
        }
    }

    private static void DetectHourMismatch(AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        for (var i = 0; i < index.AssignmentGroups.Count; i++)
        {
            var assignment = index.AssignmentGroups[i];
            var expected = SumWeeklyHours(assignment.Assignments);
            var actual = ActualHours(index, assignment.ClassId, assignment.SubjectId);
            if (expected == actual) continue;

            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.HourMismatch,
                ClassId = assignment.ClassId,
                TeacherId = assignment.Assignments[0].TeacherId,
                Message = $"课时不符：{ClassName(index, assignment.ClassId)} " +
                          $"{SubjectName(index, assignment.SubjectId)} 应有 {expected} 节，实有 {actual} 节。",
            });
        }
    }

    private static void DetectUnplaced(AnalyzeIndex index, List<WeaveConflict> conflicts)
    {
        for (var i = 0; i < index.AssignmentGroups.Count; i++)
        {
            var assignment = index.AssignmentGroups[i];
            var expected = SumWeeklyHours(assignment.Assignments);
            var actual = ActualHours(index, assignment.ClassId, assignment.SubjectId);
            var gap = expected - actual;
            if (gap <= 0) continue;

            var teacherIds = new List<string>(assignment.Assignments.Count);
            for (var j = 0; j < assignment.Assignments.Count; j++)
            {
                var tid = assignment.Assignments[j].TeacherId;
                if (!string.IsNullOrWhiteSpace(tid) && !teacherIds.Contains(tid))
                    teacherIds.Add(tid);
            }

            var teacherText = teacherIds.Count == 0
                ? "未指定任课教师"
                : "任课教师 " + string.Join("、", teacherIds.Select(id => TeacherName(index, id)));

            conflicts.Add(new WeaveConflict
            {
                Kind = ConflictKind.Unplaced,
                ClassId = assignment.ClassId,
                TeacherId = teacherIds.Count > 0 ? teacherIds[0] : null,
                Message = $"未排课时：{ClassName(index, assignment.ClassId)} " +
                          $"{SubjectName(index, assignment.SubjectId)} 还缺 {gap} 节（{teacherText}）。",
            });
        }
    }

    private static int SumWeeklyHours(List<TeachingAssignment> assignments)
    {
        var sum = 0;
        for (var i = 0; i < assignments.Count; i++)
            sum += assignments[i].WeeklyHours;
        return sum;
    }

    private static int ActualHours(AnalyzeIndex index, string classId, string subjectId) =>
        index.TeachingSlotsByClassSubject.TryGetValue((classId, subjectId), out var set) ? set.Count : 0;

    private static bool HasMultipleBookings(List<LessonPlacement> list)
    {
        if (list.Count < 2) return false;

        var first = list[0];
        if (first.IsActivity && !string.IsNullOrWhiteSpace(first.ActivityId))
        {
            var id = first.ActivityId;
            for (var i = 1; i < list.Count; i++)
            {
                var item = list[i];
                if (!(item.IsActivity && string.Equals(item.ActivityId, id, StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        if (first.IsLayered && !string.IsNullOrWhiteSpace(first.GroupId))
        {
            var id = first.GroupId;
            for (var i = 1; i < list.Count; i++)
            {
                var item = list[i];
                if (item.IsActivity && !string.IsNullOrWhiteSpace(item.ActivityId))
                    return true;
                if (!(item.IsLayered && string.Equals(item.GroupId, id, StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        for (var i = 1; i < list.Count; i++)
        {
            if (!ReferenceEquals(list[i], first))
                return true;
        }

        return false;
    }

    private static string? UnavailableReason(AnalyzeIndex index, string teacherId, int dayIndex, int period)
    {
        if (!index.TeachersById.TryGetValue(teacherId, out var teacher))
            return "教师不存在";

        if (index.ResearchBlocksByDay.TryGetValue(dayIndex, out var researchBlocks) &&
            index.TeacherSubjectIds.TryGetValue(teacher.Id, out var teacherSubjects) &&
            teacherSubjects.Count > 0)
        {
            for (var i = 0; i < researchBlocks.Count; i++)
            {
                var block = researchBlocks[i];
                if (period < block.StartPeriod || period > block.EndPeriod) continue;
                var sids = block.SubjectIds;
                for (var j = 0; j < sids.Count; j++)
                {
                    if (teacherSubjects.Contains(sids[j]))
                        return "学科教研";
                }
            }
        }

        if (index.MeetingBlocksByDay.TryGetValue(dayIndex, out var meetingBlocks))
        {
            for (var i = 0; i < meetingBlocks.Count; i++)
            {
                var block = meetingBlocks[i];
                if (period < block.StartPeriod || period > block.EndPeriod) continue;
                if (block.AppliesToAllTeachers) return block.Name;
                if (ContainsOrdinal(block.TeacherIds, teacherId)) return block.Name;
                if (TeacherRoleMatcher.Matches(teacher.Roles, block.Roles)) return block.Name;
            }
        }

        return null;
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

    private sealed record AssignmentGroup(
        string ClassId, string SubjectId, List<TeachingAssignment> Assignments);

    private sealed class AnalyzeIndex(
        Dictionary<string, SchoolClass> classesById,
        Dictionary<string, Subject> subjectsById,
        Dictionary<string, Teacher> teachersById,
        Dictionary<string, HashSet<string>> teacherSubjectIds,
        Dictionary<int, List<ResearchBlock>> researchBlocksByDay,
        Dictionary<int, List<MeetingBlock>> meetingBlocksByDay,
        List<AssignmentGroup> assignmentGroups,
        Dictionary<(string TeacherId, int DayIndex, int Period), List<LessonPlacement>> lessonsByTeacherSlot,
        Dictionary<(string ClassId, int DayIndex, int Period), List<LessonPlacement>> lessonsByClassSlot,
        Dictionary<(string ClassId, string SubjectId), HashSet<(int DayIndex, int Period)>> teachingSlotsByClassSubject)
    {
        public WeaveProject SourceProject { get; init; } = null!;
        public Dictionary<string, SchoolClass> ClassesById { get; } = classesById;
        public Dictionary<string, Subject> SubjectsById { get; } = subjectsById;
        public Dictionary<string, Teacher> TeachersById { get; } = teachersById;
        public Dictionary<string, HashSet<string>> TeacherSubjectIds { get; } = teacherSubjectIds;
        public Dictionary<int, List<ResearchBlock>> ResearchBlocksByDay { get; } = researchBlocksByDay;
        public Dictionary<int, List<MeetingBlock>> MeetingBlocksByDay { get; } = meetingBlocksByDay;
        public List<AssignmentGroup> AssignmentGroups { get; } = assignmentGroups;
        public Dictionary<(string TeacherId, int DayIndex, int Period), List<LessonPlacement>> LessonsByTeacherSlot { get; } = lessonsByTeacherSlot;
        public Dictionary<(string ClassId, int DayIndex, int Period), List<LessonPlacement>> LessonsByClassSlot { get; } = lessonsByClassSlot;
        public Dictionary<(string ClassId, string SubjectId), HashSet<(int DayIndex, int Period)>> TeachingSlotsByClassSubject { get; } = teachingSlotsByClassSubject;
    }

    private static string LessonLabel(AnalyzeIndex index, LessonPlacement lesson) =>
        lesson.IsActivity
            ? (string.IsNullOrWhiteSpace(lesson.ActivityName) ? "活动" : lesson.ActivityName)
            : SubjectName(index, lesson.SubjectId);

    private static int CompareConflicts(WeaveConflict a, WeaveConflict b)
    {
        var compared = a.Kind.CompareTo(b.Kind);
        if (compared != 0) return compared;

        compared = a.DayIndex.CompareTo(b.DayIndex);
        if (compared != 0) return compared;

        compared = a.Period.CompareTo(b.Period);
        if (compared != 0) return compared;

        compared = string.CompareOrdinal(a.ClassId ?? string.Empty, b.ClassId ?? string.Empty);
        if (compared != 0) return compared;

        return string.CompareOrdinal(a.Message, b.Message);
    }

    private static string SlotText(int dayIndex, int period) =>
        dayIndex >= 1 ? WeaveDefaults.SlotText(dayIndex, period, period) : string.Empty;

    private static string ClassName(AnalyzeIndex index, string id) =>
        index.ClassesById.TryGetValue(id, out var cls) ? cls.Name : id;

    private static string SubjectName(AnalyzeIndex index, string id) =>
        index.SubjectsById.TryGetValue(id, out var subj) ? subj.Name : id;

    private static string TeacherName(AnalyzeIndex index, string id) =>
        index.TeachersById.TryGetValue(id, out var teacher) ? teacher.Name : id;
}
