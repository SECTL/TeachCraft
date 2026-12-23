using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Models;
using Homework.Core.Persistence;

namespace Homework.App;

/// <summary>首页批次卡片。所有数字都从 <see cref="Batch"/> 现算，
/// 从工作区返回首页时由外壳调用 <see cref="Refresh"/> 同步，并支持展示 WorkBuddy 实时运行态。</summary>
public sealed partial class BatchSummaryViewModel : ObservableObject
{
    [ObservableProperty] private bool _isAgentActive;
    [ObservableProperty] private string _agentStatusText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnassigned))]
    [NotifyPropertyChangedFor(nameof(LinkButtonText))]
    private bool _isLinkedToAssignment;

    public BatchSummaryViewModel(HomeworkBatch batch)
    {
        Batch = batch;
    }

    public HomeworkBatch Batch { get; }

    public bool IsUnassigned => !IsLinkedToAssignment;
    public string LinkButtonText => IsLinkedToAssignment ? "更换作业…" : "关联作业…";

    public void SetTemplateLink(bool isLinked) => IsLinkedToAssignment = isLinked;

    public string Title => Batch.Name;
    public int PageCount => Batch.Pages.Count;
    public int StudentCount => Batch.Students.Count;
    public bool HasPages => PageCount > 0;

    public int MatchedConfirmedCount =>
        Batch.Pages.Count(p => p.StudentId is not null && p.MatchSuggestion is not { NeedsConfirmation: true });

    public int SuggestedCount =>
        Batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true });

    public int UnmatchedCount =>
        Batch.Pages.Count(p => p.StudentId is null);

    public int GradedCount =>
        Batch.Pages.Count(p => p.Kind != HomeworkPageKind.EssayEvaluation && p.Grading is { Count: > 0 });

    public bool IsCommitted => Batch.State == HomeworkBatchState.Committed;

    public bool CanOpenReport => IsCommitted || GradedCount > 0;

    public bool HasPendingSuggestions => SuggestedCount > 0;
    public string SuggestionBadgeText => $"AI 待确认 {SuggestedCount}";

    public string ProgressSummaryText
    {
        get
        {
            if (PageCount == 0) return "尚未导入作业页";
            var matchedTotal = PageCount - UnmatchedCount;
            var text = $"已匹配 {matchedTotal}/{PageCount}";
            if (SuggestedCount > 0) text += $" · 待确认 {SuggestedCount}";
            if (UnmatchedCount > 0) text += $" · 待处理 {UnmatchedCount}";
            if (GradedCount > 0) text += $" · 已批改 {GradedCount}";
            return text;
        }
    }

    public string StateText => Batch.State switch
    {
        HomeworkBatchState.Committed => "已提交",
        HomeworkBatchState.Abandoned => "已放弃",
        _ => "编辑中",
    };

    public string Subtitle => $"{PageCount} 张页 · {StudentCount} 名学生";

    /// <summary>最近一次本机归档时间；从未写过盘的批次显示「尚未保存」。</summary>
    public string UpdatedText => Batch.UpdatedAt == default
        ? "尚未保存"
        : $"更新于 {Batch.UpdatedAt.ToLocalTime():MM-dd HH:mm}";

    public void ApplyExternalSignal(ExternalBatchSyncSignal? signal)
    {
        var active = signal is not null &&
                     signal.BatchId == Batch.Id &&
                     (signal.IsRunning || signal.Action is "match-progress" or "grade-progress" or "tool-progress");
        IsAgentActive = active;
        AgentStatusText = active
            ? (!string.IsNullOrWhiteSpace(signal!.CurrentStepTitle) ? signal.CurrentStepTitle : "WorkBuddy 处理中")
            : string.Empty;
    }

    /// <summary>批次在工作区里被改动后，通知绑定重新读取上面的派生属性。</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(StudentCount));
        OnPropertyChanged(nameof(HasPages));
        OnPropertyChanged(nameof(MatchedConfirmedCount));
        OnPropertyChanged(nameof(SuggestedCount));
        OnPropertyChanged(nameof(UnmatchedCount));
        OnPropertyChanged(nameof(GradedCount));
        OnPropertyChanged(nameof(HasPendingSuggestions));
        OnPropertyChanged(nameof(SuggestionBadgeText));
        OnPropertyChanged(nameof(ProgressSummaryText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(IsCommitted));
        OnPropertyChanged(nameof(CanOpenReport));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(UpdatedText));
    }
}
