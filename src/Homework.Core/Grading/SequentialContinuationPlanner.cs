using Homework.Core.Models;

namespace Homework.Core.Grading;

/// <summary>单页顺延匹配建议：把紧跟在已匹配主页后的未匹配背面归属到同一名学生。</summary>
public sealed record SequentialPairItem(
    Guid PageId,
    Guid StudentId,
    string StudentName,
    int TargetPageNumber);

/// <summary>一次顺延匹配规划的汇总结果。</summary>
public sealed record SequentialPairResult(
    IReadOnlyList<SequentialPairItem> Assignments,
    int SkippedWithoutAnchor,
    int SkippedStudentFull);

/// <summary>
/// 正反同份顺延匹配规划器：
/// 按页面序号（<see cref="HomeworkPage.Index"/>）从前向后扫，遇到已匹配页即更新当前「锚点学生」，
/// 遇到紧跟其后的未匹配页时，只要该学生已匹配页数未达 <see cref="HomeworkBatch.ExpectedPagesPerStudent"/>，
/// 就把该未匹配页顺延归属给这位锚点学生；若锚点学生已交齐，则跳过并计入 <see cref="SequentialPairResult.SkippedStudentFull"/>，绝不溢出占用其它学生名额。
/// </summary>
public static class SequentialContinuationPlanner
{
    public static SequentialPairResult Plan(HomeworkBatch batch, int? expectedOverride = null)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var expected = expectedOverride ?? batch.ExpectedPagesPerStudent;
        if (expected < 1) expected = 1;

        var studentsById = batch.Students.ToDictionary(s => s.Id);
        var assignedCounts = new Dictionary<Guid, int>();
        foreach (var student in batch.Students)
            assignedCounts[student.Id] = 0;

        foreach (var page in batch.Pages)
        {
            if (page.Kind == HomeworkPageKind.EssayEvaluation) continue;
            if (page.StudentId is { } sid && assignedCounts.ContainsKey(sid))
                assignedCounts[sid]++;
        }

        var assignments = new List<SequentialPairItem>();
        var skippedWithoutAnchor = 0;
        var skippedStudentFull = 0;
        Guid? anchorStudentId = null;

        foreach (var page in batch.Pages.OrderBy(p => p.Index))
        {
            if (page.Kind == HomeworkPageKind.EssayEvaluation) continue;
            if (page.StudentId is { } ownerId)
            {
                anchorStudentId = studentsById.ContainsKey(ownerId) ? ownerId : null;
                continue;
            }

            if (anchorStudentId is not { } studentId || !studentsById.TryGetValue(studentId, out var student))
            {
                skippedWithoutAnchor++;
                continue;
            }

            var currentCount = assignedCounts.GetValueOrDefault(studentId);
            if (currentCount >= expected)
            {
                skippedStudentFull++;
                continue;
            }

            var nextNumber = currentCount + 1;
            assignedCounts[studentId] = nextNumber;
            assignments.Add(new SequentialPairItem(page.Id, studentId, student.Name, nextNumber));
        }

        return new SequentialPairResult(assignments, skippedWithoutAnchor, skippedStudentFull);
    }
}
