using Homework.Core.Models;

namespace Homework.Core.Grading;

/// <summary>
/// 批改结论的汇总统计（纯计算，不改写批次状态）：用于页行、逐题复核页头、
/// 批改实时横幅、完成摘要及班级进度表的分布可视化。
/// </summary>
public sealed record GradingVerdictBreakdown(
    int Correct,
    int Partial,
    int Incorrect,
    int Blank,
    int Unreadable,
    int ManualReviewCount,
    int UnstableCount,
    int ManualConfirmedCount,
    double CorrectScore,
    double TotalScore,
    bool HasScore)
{
    public static GradingVerdictBreakdown Empty { get; } =
        new(0, 0, 0, 0, 0, 0, 0, 0, 0d, 0d, false);

    /// <summary>已批改题数。</summary>
    public int Total => Correct + Partial + Incorrect + Blank + Unreadable;

    /// <summary>非「全对」的题数（部分对 / 有错 / 空白 / 看不清）。</summary>
    public int ProblemCount => Partial + Incorrect + Blank + Unreadable;

    /// <summary>完全正确的比例（0..1）；未批改时为 0。</summary>
    public double AccuracyRatio => Total == 0 ? 0d : Correct / (double)Total;

    /// <summary>正确率百分比文本，如「85%」；未批改时为「—」。</summary>
    public string AccuracyText => Total == 0 ? "—" : $"{Math.Round(AccuracyRatio * 100d):0}%";

    /// <summary>将一条新的判定累积到当前统计上，供实时批改流逐题递增。</summary>
    public GradingVerdictBreakdown Add(GradingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var (earnedDelta, totalDelta) = result.EssayReport is { MaxScore: > 0 } er
            ? (Math.Clamp(er.EarnedScore, 0d, er.MaxScore), er.MaxScore)
            : (result.Verdict == GradingVerdict.Correct ? result.Score : 0d, result.Score);
        return new GradingVerdictBreakdown(
            Correct: Correct + (result.Verdict == GradingVerdict.Correct ? 1 : 0),
            Partial: Partial + (result.Verdict == GradingVerdict.Partial ? 1 : 0),
            Incorrect: Incorrect + (result.Verdict == GradingVerdict.Incorrect ? 1 : 0),
            Blank: Blank + (result.Verdict == GradingVerdict.Blank ? 1 : 0),
            Unreadable: Unreadable + (result.Verdict == GradingVerdict.Unreadable ? 1 : 0),
            ManualReviewCount: ManualReviewCount + (result.NeedsManualReview ? 1 : 0),
            UnstableCount: UnstableCount + (result.Unstable ? 1 : 0),
            ManualConfirmedCount: ManualConfirmedCount + (result.IsManual ? 1 : 0),
            CorrectScore: CorrectScore + earnedDelta,
            TotalScore: TotalScore + totalDelta,
            HasScore: HasScore || result.ShowScore);
    }

    public static GradingVerdictBreakdown FromResults(IEnumerable<GradingResult>? results)
    {
        if (results is null) return Empty;
        var breakdown = Empty;
        foreach (var item in results)
            if (item is not null)
                breakdown = breakdown.Add(item);
        return breakdown;
    }
}

/// <summary>全班高频错题 / 待审查题的汇总条目，用于在进度表一键跳入按题批。</summary>
public sealed record GradingQuestionHotspot(
    string QuestionId,
    string Label,
    int GradedCount,
    int IncorrectCount,
    int PartialCount,
    int ManualReviewCount)
{
    public int AttentionCount => IncorrectCount + PartialCount + ManualReviewCount;
}

/// <summary>
/// 纯统计入口：按页、按学生或按整批汇总 <see cref="GradingVerdictBreakdown"/> 与高频错题。
/// </summary>
public static class GradingStatistics
{
    /// <summary>统计全批已匹配页的整体批改分布。</summary>
    public static GradingVerdictBreakdown ForBatch(HomeworkBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var breakdown = GradingVerdictBreakdown.Empty;
        foreach (var page in batch.Pages)
        {
            if (page.StudentId is null || page.Grading is null) continue;
            foreach (var result in page.Grading.Values)
                breakdown = breakdown.Add(result);
        }
        return breakdown;
    }

    /// <summary>按模板题号筛选统计某一学生名下所有已匹配页的批改分布。</summary>
    public static GradingVerdictBreakdown ForStudent(
        HomeworkBatch batch, Guid studentId, GradingTemplate? template)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var breakdown = GradingVerdictBreakdown.Empty;
        HashSet<string>? templateIds = template is null
            ? null
            : template.Questions.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var page in batch.Pages)
        {
            if (page.StudentId != studentId || page.Grading is null) continue;
            foreach (var (questionId, result) in page.Grading)
            {
                if (templateIds is not null && !templateIds.Contains(questionId)) continue;
                breakdown = breakdown.Add(result);
            }
        }
        return breakdown;
    }

    /// <summary>列出全班错误 / 部分对 / 待审查最多的前几道题，按受关注次数降序。</summary>
    public static IReadOnlyList<GradingQuestionHotspot> TopHotspots(
        HomeworkBatch batch, GradingTemplate? template, int maxCount = 3)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (maxCount <= 0) return Array.Empty<GradingQuestionHotspot>();

        var labels = template?.Questions.ToDictionary(q => q.Id, q => q.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, (int Graded, int Incorrect, int Partial, int Review)>(
            StringComparer.Ordinal);

        foreach (var page in batch.Pages)
        {
            if (page.StudentId is null || page.Grading is null) continue;
            foreach (var (id, result) in page.Grading)
            {
                if (labels.Count > 0 && !labels.ContainsKey(id)) continue;
                var prev = counts.TryGetValue(id, out var existing) ? existing : default;
                counts[id] = (
                    prev.Graded + 1,
                    prev.Incorrect + (result.Verdict == GradingVerdict.Incorrect ? 1 : 0),
                    prev.Partial + (result.Verdict == GradingVerdict.Partial ? 1 : 0),
                    prev.Review + (result.NeedsManualReview ? 1 : 0));
            }
        }

        return counts
            .Select(kv => new GradingQuestionHotspot(
                kv.Key,
                labels.TryGetValue(kv.Key, out var label) ? label : $"第 {kv.Key} 题",
                kv.Value.Graded,
                kv.Value.Incorrect,
                kv.Value.Partial,
                kv.Value.Review))
            .Where(h => h.AttentionCount > 0)
            .OrderByDescending(h => h.AttentionCount)
            .ThenByDescending(h => h.IncorrectCount)
            .ThenBy(h => h.QuestionId, QuestionIdComparer)
            .Take(maxCount)
            .ToList();
    }

    public static readonly IComparer<string> QuestionIdComparer = Comparer<string>.Create(CompareQuestionIds);

    private static int CompareQuestionIds(string x, string y)
    {
        var left = x.Split('.');
        var right = y.Split('.');
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            if (int.TryParse(left[i], out var a) && int.TryParse(right[i], out var b))
            {
                if (a != b) return a.CompareTo(b);
            }
            else
            {
                var text = string.CompareOrdinal(left[i], right[i]);
                if (text != 0) return text;
            }
        }
        return left.Length.CompareTo(right.Length);
    }
}
