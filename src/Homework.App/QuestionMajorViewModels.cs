using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.App.Grading;
using Homework.Core.Grading;

namespace Homework.App;

/// <summary>
/// 按题批左列的一行：一道题 + 全班进度「已批 N / 共 M」。
/// 进度由 <see cref="QuestionMajorIndex.Progress"/> 算好后传入，行本身不回查批次。
/// </summary>
public sealed partial class QuestionMajorQuestionRowViewModel : ObservableObject
{
    public QuestionMajorQuestionRowViewModel(
        string questionId, int gradedCount, int totalCount, bool isSelected)
    {
        QuestionId = questionId;
        GradedCount = gradedCount;
        TotalCount = totalCount;
        _isSelected = isSelected;
    }

    public string QuestionId { get; }
    public int GradedCount { get; }
    public int TotalCount { get; }

    public string Display => $"第 {QuestionId} 题";
    public string ProgressText => $"已批 {GradedCount} / 共 {TotalCount}";
    public bool HasProgress => TotalCount > 0;
    public double ProgressRatio => TotalCount == 0 ? 0d : (double)GradedCount / TotalCount;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// 按题批卡片流里的一张答卷卡：一页一份，显示学生、判定标记与可直接点的勾 / 叉 / 半对。
/// 判定写入由 BatchWorkspaceViewModel 走统一写路径，卡片只承载展示与选中态。
/// </summary>
public sealed partial class QuestionMajorCardViewModel : ObservableObject
{
    public QuestionMajorCardViewModel(QuestionMajorCard card)
    {
        Card = card;
        _isSelected = false;
    }

    public QuestionMajorCard Card { get; }

    public Guid PageId => Card.PageId;
    public Guid? StudentId => Card.StudentId;
    public string StudentName => Card.StudentName;
    public string PageHint => Card.PageHint;
    public bool HasResult => Card.HasResult;
    public GradingResult? Result => Card.Result;
    public GradingVerdict? Verdict => Card.Result?.Verdict;
    public bool IsManual => Card.Result?.IsManual == true;

    /// <summary>判定标记：没有结果就是「未批改」占位，其余显示判定中文标签。</summary>
    public string VerdictText => !Card.HasResult
        ? "未批改"
        : GradingVerdictOption.LabelFor(Card.Result!.Verdict);

    /// <summary>勾 / 叉 / 半对三个小按钮的高亮态：与卡片当前判定一致的那枚点亮。</summary>
    public bool IsCorrect => Verdict == GradingVerdict.Correct;
    public bool IsIncorrect => Verdict == GradingVerdict.Incorrect;
    public bool IsPartial => Verdict == GradingVerdict.Partial;

    public bool IsNeedsReview => Card.Result?.NeedsManualReview == true;
    public bool IsUnstable => Card.Result?.Unstable == true;

    public IBrush AccentStripeBrush => Card.Result is { } r
        ? GradingPalette.VerdictSolidBrush(r.Verdict, r.NeedsManualReview, r.Unstable)
        : GradingPalette.LineBrush;

    public IBrush VerdictPillBackground => Card.Result is { } r
        ? GradingPalette.VerdictPillBackground(r.Verdict, r.NeedsManualReview, r.Unstable)
        : GradingPalette.PaperDeepBrush;

    public IBrush VerdictPillForeground => Card.Result is { } r
        ? GradingPalette.VerdictPillForeground(r.Verdict, r.NeedsManualReview, r.Unstable)
        : GradingPalette.InkSoftBrush;

    public string StudentAnswerHint
    {
        get
        {
            var raw = Card.Result?.StudentAnswer;
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var singleLine = raw.ReplaceLineEndings(" ").Trim();
            return singleLine.Length <= 22 ? singleLine : singleLine[..22] + "…";
        }
    }

    public bool HasStudentAnswerHint => !string.IsNullOrEmpty(StudentAnswerHint);

    public string ConfidenceText => Card.Result?.Confidence is double c
        ? $"{c * 100d:0}%"
        : string.Empty;

    public bool HasConfidence => Card.Result?.Confidence is not null;

    [ObservableProperty] private bool _isSelected;
}
