using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;

namespace Homework.App;

/// <summary>
/// 班级进度表的一行（todo 27）：数字与文本都由 <see cref="ClassProgressIndex.Build"/> 算好后传入，
/// 行本身不回查批次，保证刷新是一次性的、可预测的。导出状态来自批次整体（已提交 = 已导出），
/// 不臆造每生各自的导出记录。
/// </summary>
public sealed class ClassProgressRowViewModel : ObservableObject
{
    public ClassProgressRowViewModel(
        ClassProgressRow row,
        bool exported,
        GradingVerdictBreakdown? breakdown = null)
    {
        Row = row;
        Exported = exported;
        Breakdown = breakdown ?? GradingVerdictBreakdown.Empty;
    }

    public ClassProgressRow Row { get; }
    public GradingVerdictBreakdown Breakdown { get; }

    public Guid StudentId => Row.StudentId;
    public Guid ClassId => Row.ClassId;
    public string ClassName => Row.ClassName;
    public string StudentName => Row.StudentName;
    public string Number => Row.Number;
    public int PageCount => Row.PageCount;
    public int ExpectedPages => Row.ExpectedPages;
    public int GradedCount => Row.GradedCount;
    public int TotalCount => Row.TotalCount;
    public int ErrorCount => Row.ErrorCount;
    public int ManualReviewCount => Row.ManualReviewCount;

    public int CorrectCount => Breakdown.Correct;
    public int PartialCount => Breakdown.Partial;
    public int IncorrectCount => Breakdown.Incorrect;
    public int OtherCount => Breakdown.Blank + Breakdown.Unreadable;
    public int PendingQuestionCount => Math.Max(0, TotalCount - GradedCount);
    public string AccuracyText => Breakdown.Total == 0 ? "—" : Breakdown.AccuracyText;

    /// <summary>提交情况：还没匹配页是「未匹配」，缺页给差额，交齐给「已交齐」。</summary>
    public string SubmissionText => PageCount == 0 ? "未匹配"
        : PageCount >= ExpectedPages ? "已交齐"
        : $"缺 {ExpectedPages - PageCount} 页";

    /// <summary>「已批 ÷ 总题」文案；没有可批的题（没页 / 没模板）给「—」占位。</summary>
    public string ProgressText => TotalCount == 0 ? "—" : $"已批 {GradedCount} / 共 {TotalCount}";

    public bool HasProgress => TotalCount > 0;

    public bool IsFullProgress => Row.IsFullProgress();

    public double ProgressRatio => TotalCount == 0 ? 0d : Math.Min(1d, (double)GradedCount / TotalCount);

    public bool HasErrors => ErrorCount > 0;

    public bool HasManualReview => ManualReviewCount > 0;

    public bool Exported { get; }

    public string ExportStatusText => Exported ? "已导出" : "未导出";
}
