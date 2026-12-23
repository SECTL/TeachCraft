using Homework.Core.Models;

namespace Homework.Core.Grading;

/// <summary>
/// 按题横向批改视图里的一张答卷卡片：一页一份。
/// <para>
/// <see cref="HasResult"/> 为 false 表示本页还没有这道题的批改结果，界面按「未批改」占位；
/// 多页学生每页各一张卡，<see cref="PageHint"/> 只在该生有多页时给出「第 N 页」提示。
/// </para>
/// </summary>
public sealed record QuestionMajorCard(
    Guid PageId,
    Guid? StudentId,
    string StudentName,
    string PageHint,
    bool HasResult,
    GradingResult? Result);

/// <summary>
/// 按题批的纯索引：只读批次与模板状态，给出某道题的全班答卷卡片与批改进度，
/// 不写任何状态、不抛业务异常——同一状态两次读取必然给出相同结果。
/// </summary>
public static class QuestionMajorIndex
{
    /// <summary>
    /// 某道题在全班范围里的答卷卡片：只取 <c>StudentId != null</c> 的页（按页序排列），
    /// 每页一张卡；<c>Grading[questionId]</c> 缺失时给「未批改」占位。
    /// questionId 必须在模板里存在，未知或空白题号返回空集。
    /// </summary>
    public static IReadOnlyList<QuestionMajorCard> Build(
        HomeworkBatch batch, GradingTemplate template, string questionId)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(template);

        var question = template.Questions.FirstOrDefault(q => q.Id == questionId);
        if (string.IsNullOrWhiteSpace(questionId) || question is null)
            return Array.Empty<QuestionMajorCard>();

        var names = batch.Students.ToDictionary(s => s.Id, s => s.Name);
        var perStudent = batch.Pages
            .Where(p => p.StudentId is not null && p.Kind != HomeworkPageKind.EssayEvaluation)
            .GroupBy(p => p.StudentId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        var studentPageNumbers = template.HasMultiPageQuestions
            ? GradingTemplate.BuildStudentPageNumbers(batch.Pages)
            : null;
        var ordinal = new Dictionary<Guid, int>();
        var cards = new List<QuestionMajorCard>();

        foreach (var page in batch.Pages)
        {
            if (page.StudentId is not { } studentId || page.Kind == HomeworkPageKind.EssayEvaluation) continue;

            var seen = ordinal.TryGetValue(studentId, out var previous) ? previous + 1 : 1;
            ordinal[studentId] = seen;

            if (studentPageNumbers is not null
                && studentPageNumbers.TryGetValue(page.Id, out var pageNo)
                && !template.QuestionAppliesToPage(question, pageNo))
                continue;

            var total = perStudent[studentId];
            var hint = total > 1 ? $"第 {seen} 页" : string.Empty;
            var name = names.TryGetValue(studentId, out var studentName) ? studentName : "未知学生";

            GradingResult? result = null;
            if (page.Grading is not null && page.Grading.TryGetValue(questionId, out var found))
                result = found;

            cards.Add(new QuestionMajorCard(page.Id, studentId, name, hint, result is not null, result));
        }

        return cards;
    }

    /// <summary>
    /// 按模板（含多页答题卡页码筛选）统计某道题的批改进度「已批 N / 共 M」。
    /// </summary>
    public static (int Graded, int Total) Progress(HomeworkBatch batch, GradingTemplate template, string questionId)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(template);
        if (string.IsNullOrWhiteSpace(questionId)) return (0, 0);

        var question = template.Questions.FirstOrDefault(q => q.Id == questionId);
        if (question is null || !template.HasMultiPageQuestions)
            return Progress(batch, questionId);

        var pageNumbers = GradingTemplate.BuildStudentPageNumbers(batch.Pages);
        var total = 0;
        var graded = 0;
        foreach (var page in batch.Pages)
        {
            if (page.StudentId is null || page.Kind == HomeworkPageKind.EssayEvaluation) continue;
            var pageNo = pageNumbers.TryGetValue(page.Id, out var mapped) ? mapped : 1;
            if (!template.QuestionAppliesToPage(question, pageNo)) continue;
            total++;
            if (page.Grading is not null && page.Grading.ContainsKey(questionId)) graded++;
        }

        return (graded, total);
    }

    /// <summary>
    /// 某道题的批改进度「已批 N / 共 M」：共 M = StudentId != null 的页数，
    /// 已批 N = 其中 <c>Grading[questionId]</c> 已有条目的页数（空字典按未批计）。
    /// </summary>
    public static (int Graded, int Total) Progress(HomeworkBatch batch, string questionId)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (string.IsNullOrWhiteSpace(questionId)) return (0, 0);

        var total = 0;
        var graded = 0;
        foreach (var page in batch.Pages)
        {
            if (page.StudentId is null || page.Kind == HomeworkPageKind.EssayEvaluation) continue;
            total++;
            if (page.Grading is not null && page.Grading.ContainsKey(questionId)) graded++;
        }

        return (graded, total);
    }
}
