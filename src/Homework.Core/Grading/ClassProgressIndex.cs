using Homework.Core.Models;

namespace Homework.Core.Grading;

/// <summary>
/// 班级进度表的一行：一个学生。<para>
/// <see cref="GradedCount"/> / <see cref="TotalCount"/> 是「已批 ÷ 总题」的两端；
/// <see cref="ErrorCount"/> / <see cref="ManualReviewCount"/> 直接来自该生各页
/// <c>Grading</c> 字典里的条目，与 <see cref="HomeworkBatch.GradingsOf"/> 逐行一致。
/// </para>
/// </summary>
public sealed record ClassProgressRow(
    Guid StudentId,
    Guid ClassId,
    string ClassName,
    string StudentName,
    string Number,
    int PageCount,
    int ExpectedPages,
    int GradedCount,
    int TotalCount,
    int ErrorCount,
    int ManualReviewCount)
{
    /// <summary>是否已批满：总题大于 0 且每题都有结论。没有页或没有模板的学生不算满。</summary>
    public bool IsFullProgress() => TotalCount > 0 && GradedCount >= TotalCount;
}

/// <summary>
/// 班级进度表的纯索引：只读批次与模板状态，给出每个学生的进度行，
/// 不写任何状态、不抛业务异常——同一状态两次读取必然给出相同结果。
/// </summary>
public static class ClassProgressIndex
{
    /// <summary>
    /// 每个名单学生一行（按名单顺序；没有页的学生也在表里，便于看到谁没交）。
    /// <para>
    /// 已批 = 该生全部已匹配页里模板题目已有结论的数量；总题 = 页数 × 模板题数（没有模板或没有页时为 0）；
    /// 错题数 = 判定为 Incorrect 的条目数（逐页累计，与「同一模板逐页批改」的既有语义一致）；
    /// 待人工审查数 = NeedsManualReview 的条目数。
    /// </para>
    /// </summary>
    public static IReadOnlyList<ClassProgressRow> Build(HomeworkBatch batch, GradingTemplate? template)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var questionCount = template?.Questions.Count ?? 0;
        var classNames = batch.Classes.ToDictionary(c => c.Id, c => c.Name);
        var pagesByStudent = batch.Pages
            .Where(p => p.StudentId is not null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .GroupBy(p => p.StudentId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<HomeworkPage>)g.OrderBy(p => p.Index).ToList());
        var rows = new List<ClassProgressRow>();

        foreach (var student in batch.Students)
        {
            var pageCount = 0;
            var graded = 0;
            var totalForStudent = 0;
            var errors = 0;
            var review = 0;

            if (pagesByStudent.TryGetValue(student.Id, out var pages))
            {
                foreach (var page in pages)
                {
                    pageCount++;
                    var pageQuestions = template is { HasMultiPageQuestions: true }
                        ? template.QuestionsForPage(pageCount)
                        : template?.Questions;
                    totalForStudent += pageQuestions?.Count ?? questionCount;
                    if (page.Grading is not { } grading) continue;

                    foreach (var value in grading.Values)
                    {
                        if (value.Verdict == GradingVerdict.Incorrect) errors++;
                        if (value.NeedsManualReview) review++;
                    }

                    if (pageQuestions is not null)
                        foreach (var question in pageQuestions)
                            if (grading.ContainsKey(question.Id)) graded++;
                }
            }

            rows.Add(new ClassProgressRow(
                student.Id,
                student.ClassId,
                classNames.TryGetValue(student.ClassId, out var className) ? className : string.Empty,
                student.Name,
                student.Number,
                pageCount,
                batch.ExpectedPagesPerStudent,
                graded,
                totalForStudent,
                errors,
                review));
        }

        return rows;
    }

    /// <summary>
    /// 「去批」的目标题：该生还没批的第一题（按模板题号序）；全部批过则给第一道判定为
    /// Incorrect 的题；再退回首题。模板里没有题目时返回 null。
    /// </summary>
    public static string? SuggestQuestion(HomeworkBatch batch, GradingTemplate template, Guid studentId)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(template);

        var studentPages = batch.Pages
            .Where(p => p.StudentId == studentId && p.Kind != HomeworkPageKind.EssayEvaluation)
            .OrderBy(p => p.Index)
            .ToList();
        var applicableIds = new HashSet<string>(StringComparer.Ordinal);
        if (template.HasMultiPageQuestions && studentPages.Count > 0)
        {
            for (var i = 0; i < studentPages.Count; i++)
                foreach (var q in template.QuestionsForPage(i + 1))
                    applicableIds.Add(q.Id);
        }
        else
        {
            foreach (var q in template.Questions)
                applicableIds.Add(q.Id);
        }

        var ordered = template.Questions
            .Select(q => q.Id)
            .Where(applicableIds.Contains)
            .ToList();
        if (ordered.Count == 0) return null;

        var gradedIds = new HashSet<string>(StringComparer.Ordinal);
        var incorrectIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in studentPages)
        {
            if (page.Grading is not { } grading) continue;
            foreach (var (id, value) in grading)
            {
                gradedIds.Add(id);
                if (value.Verdict == GradingVerdict.Incorrect) incorrectIds.Add(id);
            }
        }

        return ordered.FirstOrDefault(id => !gradedIds.Contains(id))
               ?? ordered.FirstOrDefault(incorrectIds.Contains)
               ?? ordered[0];
    }
}
