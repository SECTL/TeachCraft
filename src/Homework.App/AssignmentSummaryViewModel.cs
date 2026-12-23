using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;

namespace Homework.App;

/// <summary>
/// 「作业管理」首页上的单张作业卡片，聚合本份作业配置与其下属全部批次的统计指标。
/// 点击卡片进入该作业专属的「批次管理」列表。
/// </summary>
public sealed partial class AssignmentSummaryViewModel : ObservableObject
{
    public AssignmentSummaryViewModel(GradingTemplate template, IReadOnlyList<BatchSummaryViewModel> batches)
    {
        Template = template ?? throw new ArgumentNullException(nameof(template));
        BatchCount = batches.Count;
        TotalPageCount = batches.Sum(b => b.PageCount);
        MatchedConfirmedCount = batches.Sum(b => b.MatchedConfirmedCount);
        SuggestedCount = batches.Sum(b => b.SuggestedCount);
        UnmatchedCount = batches.Sum(b => b.UnmatchedCount);
        GradedPageCount = batches.Sum(b => b.GradedCount);
        CommittedBatchCount = batches.Count(b => b.IsCommitted);
        HasReportableBatches = batches.Any(b => b.CanOpenReport);
        HasActiveAgent = batches.Any(b => b.IsAgentActive);
        LatestUpdatedAt = batches.Count > 0
            ? batches.Max(b => b.Batch.UpdatedAt)
            : null;
    }

    public GradingTemplate Template { get; }
    public Guid Id => Template.Id;
    public string Title => Template.Name;
    public int BatchCount { get; }
    public int CommittedBatchCount { get; }
    public bool HasReportableBatches { get; }
    public int TotalPageCount { get; }
    public int MatchedConfirmedCount { get; }
    public int SuggestedCount { get; }
    public int UnmatchedCount { get; }
    public int GradedPageCount { get; }
    public bool HasActiveAgent { get; }
    public bool HasPages => TotalPageCount > 0;
    public bool HasPendingSuggestions => SuggestedCount > 0;
    public DateTimeOffset? LatestUpdatedAt { get; }

    public string WorkModeBadge => Template.WorkMode switch
    {
        GradingWorkMode.AnswerCard => "答题卡模式",
        GradingWorkMode.Essay => "作文批改",
        GradingWorkMode.Dictation => "默写听写",
        _ => "原卷作答",
    };

    public string AnswerSourceText => Template.AnswerSource switch
    {
        GradingAnswerSource.TeacherOnPaper => "答案写在卷上",
        GradingAnswerSource.AiSolved => "AI 解题",
        _ => "老师答案卷",
    };

    public string MetaText
    {
        get
        {
            var totalScore = Template.Questions.Sum(q => q.Score);
            var parts = new List<string>
            {
                $"{Template.Questions.Count} 题 · 共 {totalScore:0.##} 分",
                AnswerSourceText,
            };
            if (Template.ReferencePaperPages is { Count: > 0 } refs)
                parts.Add($"原卷 {refs.Count} 页");
            return string.Join(" · ", parts);
        }
    }

    public string BatchStatsText
    {
        get
        {
            if (BatchCount == 0) return "还没有批次，点击进入创建批次";
            if (TotalPageCount == 0) return $"{BatchCount} 个批次 · 尚未导入作业页";
            var matched = TotalPageCount - UnmatchedCount;
            var text = $"{BatchCount} 个批次 · 共 {TotalPageCount} 页 · 已匹配 {matched}/{TotalPageCount}";
            if (SuggestedCount > 0) text += $" · 待确认 {SuggestedCount}";
            if (GradedPageCount > 0) text += $" · 已批改 {GradedPageCount}";
            return text;
        }
    }

    public string UpdatedText => LatestUpdatedAt is { } dt
        ? $"最近更新于 {dt:MM-dd HH:mm}"
        : "尚未创建批次";
}
