using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace Homework.App;

/// <summary>左侧页列表的一行。只读字段来自 Core 的 <see cref="HomeworkPage"/>，
/// 只有选中态与缩略图路径由界面维护。</summary>
public sealed partial class PageItemViewModel : ObservableObject
{
    public PageItemViewModel(HomeworkPage page, HomeworkStudent? student, string thumbnailPath = "")
    {
        Page = page;
        Student = student;
        _thumbnailPath = thumbnailPath;
    }

    public HomeworkPage Page { get; }
    public HomeworkStudent? Student { get; }

    public Guid Id => Page.Id;
    public string Label => Page.UnknownLabel;
    public string StatusText => Student?.Name ?? "未匹配";
    public string SourceFileName => Path.GetFileName(Page.SourcePath);
    public bool IsDuplicateHint => Page.IsDuplicateHint;

    /// <summary>本页是否已有识别结果——只控制徽标 / 说明的可见性，不参与匹配语义。</summary>
    public bool HasRecognition => Page.Recognition is not null;

    /// <summary>行内小徽标：填涂读取失败显示「填涂失败」，其余显示读到的数字串，未识别为空。</summary>
    public string RecognitionBadge
    {
        get
        {
            var recognition = Page.Recognition;
            if (recognition is null) return string.Empty;
            return recognition.FailureReason is not null ? "填涂失败" : $"填涂 {recognition.Digits}";
        }
    }

    /// <summary>徽标悬浮提示：匹配失败原因优先，其次填涂失败原因，最后说明读到的学号。</summary>
    public string RecognitionReason
    {
        get
        {
            var recognition = Page.Recognition;
            if (recognition is null) return string.Empty;
            if (recognition.MatchFailureReason is not null) return recognition.MatchFailureReason;
            if (recognition.FailureReason is not null) return recognition.FailureReason;
            return $"识别为 {recognition.Digits}";
        }
    }

    /// <summary>预览下方的完整说明：区分匹配失败、填涂失败与成功三种状态。</summary>
    public string RecognitionSummary
    {
        get
        {
            var recognition = Page.Recognition;
            if (recognition is null) return string.Empty;
            if (recognition.MatchFailureReason is not null)
                return $"识别：{recognition.Digits} · {recognition.MatchFailureReason}";
            if (recognition.FailureReason is not null)
                return $"识别失败：{recognition.FailureReason}";
            return $"识别：{recognition.Digits} · 已匹配 {Student?.Name ?? "（待匹配）"}";
        }
    }

    /// <summary>AI 匹配建议是否待确认：橙色徽标与右侧「确认 AI 建议」入口都由它驱动。</summary>
    public bool HasAiMatchSuggestion => Page.MatchSuggestion is { NeedsConfirmation: true };

    /// <summary>本页是否有 AI 匹配备注（待确认建议，或未命中 / 失败原因）。</summary>
    public bool HasAiMatchNote => Page.MatchSuggestion is not null;

    /// <summary>徽标文字：待确认显示「AI 建议：{姓名} · 待确认」，其余直接显示原因。</summary>
    public string AiMatchSuggestionText => Page.MatchSuggestion is not { } suggestion
        ? string.Empty
        : suggestion.NeedsConfirmation
            ? $"AI 建议：{Student?.Name ?? "?"} · 待确认"
            : string.IsNullOrWhiteSpace(suggestion.Reason) ? "AI 匹配未命中" : suggestion.Reason;

    /// <summary>徽标悬浮提示：AI 的读数与解析原因，供老师判断是否确认。</summary>
    public string AiMatchSuggestionReason => Page.MatchSuggestion?.Reason ?? string.Empty;

    /// <summary>本页是否已有批改结果——空字典与 null 都按「未批改」处理。</summary>
    public bool HasGrading => Page.Grading is { Count: > 0 };

    public int GradingQuestionCount => Page.Grading?.Count ?? 0;

    /// <summary>非「全对」的题数；待人工审查的题也算问题，但徽标会优先显示待审查数。</summary>
    public int GradingProblemCount =>
        Page.Grading?.Values.Count(r => r.Verdict != GradingVerdict.Correct) ?? 0;

    public int ManualReviewQuestionCount =>
        Page.Grading?.Values.Count(r => r.NeedsManualReview) ?? 0;

    public bool GradingNeedsManualReview => HasGrading && ManualReviewQuestionCount > 0;

    /// <summary>页行批改徽标：全对 / N 处问题 / N 题待人工审查 / 未批改。</summary>
    public string GradingBadge => !HasGrading
        ? "未批改"
        : GradingNeedsManualReview
            ? $"{ManualReviewQuestionCount} 题待人工审查"
            : GradingProblemCount > 0
                ? $"{GradingProblemCount} 处问题"
                : "全对";

    public string GradingBadgeReason
    {
        get
        {
            if (!HasGrading) return "本页还没有批改结果。";
            if (GradingNeedsManualReview)
                return $"共 {GradingQuestionCount} 题：{GradingProblemCount} 处问题，{ManualReviewQuestionCount} 题待人工审查。";
            return GradingProblemCount > 0
                ? $"共 {GradingQuestionCount} 题：{GradingProblemCount} 处问题。"
                : $"共 {GradingQuestionCount} 题：全部正确。";
        }
    }

    public string PageNumberText => Page.Kind == HomeworkPageKind.PdfPage
        ? $"第{Page.SourcePageNumber}页"
        : "图片";

    [ObservableProperty] private string _thumbnailPath = string.Empty;
    [ObservableProperty] private bool _isSelected;
}

/// <summary>改判下拉的一项；界面直接显示中文标签，值仍用 Core 的枚举。</summary>
public sealed record GradingVerdictOption(GradingVerdict Value, string Label)
{
    public static readonly IReadOnlyList<GradingVerdictOption> All =
    [
        new(GradingVerdict.Correct, "全对"),
        new(GradingVerdict.Incorrect, "有错"),
        new(GradingVerdict.Partial, "部分对"),
        new(GradingVerdict.Blank, "空白"),
        new(GradingVerdict.Unreadable, "看不清"),
    ];

    public static GradingVerdictOption From(GradingVerdict verdict) =>
        All.FirstOrDefault(o => o.Value == verdict) ?? All[0];

    public static string LabelFor(GradingVerdict verdict) => From(verdict).Label;

    public override string ToString() => Label;
}

/// <summary>逐题高亮类型：普通、需要留意（黄）、待人工审查（橙）。</summary>
public enum GradingHighlightKind
{
    None,
    Warning,
    ManualReview,
}

/// <summary>
/// 右侧逐题复核的一行。只读展示模型结果，改动判定时经回调交给批次视图模型，
/// 由它复制字典、替换该题并走 RecordChange，绝不在这里原地改 page.Grading。
/// </summary>
public sealed class GradingQuestionRowViewModel : ObservableObject
{
    private static readonly IBrush PaperBrush = new SolidColorBrush(Color.Parse("#FAF9F5"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#FFF2CC"));
    private static readonly IBrush ManualReviewBrush = new SolidColorBrush(Color.Parse("#F8CBAD"));

    private readonly Action<GradingVerdict> _overrideVerdict;
    private GradingVerdictOption _selectedVerdict;

    public GradingQuestionRowViewModel(
        string questionId, GradingResult result, Action<GradingVerdict> overrideVerdict)
    {
        QuestionId = questionId;
        Result = result;
        _overrideVerdict = overrideVerdict;
        _selectedVerdict = GradingVerdictOption.From(result.Verdict);
    }

    public string QuestionId { get; }
    public GradingResult Result { get; }
    public GradingVerdict Verdict => Result.Verdict;
    public string Label => $"第 {QuestionId} 题";

    public IReadOnlyList<GradingVerdictOption> VerdictOptions => GradingVerdictOption.All;

    /// <summary>下拉当前项；用户改选即回调，真正的写入由 BatchWorkspaceViewModel 负责。</summary>
    public GradingVerdictOption SelectedVerdict
    {
        get => _selectedVerdict;
        set
        {
            if (value is null || _selectedVerdict.Value == value.Value) return;
            _selectedVerdict = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VerdictLabel));
            _overrideVerdict(value.Value);
        }
    }

    public string VerdictLabel => _selectedVerdict.Label;

    public string? StudentAnswer => Result.StudentAnswer;
    public string? CorrectAnswer => Result.CorrectAnswer;
    public string? ModelSolvedAnswer => Result.ModelSolvedAnswer;
    public string? Reason => Result.Reason;
    public string? ReviewReason => Result.ReviewReason;
    public string? TeacherNote => Result.TeacherNote;

    public string StudentAnswerText => Display(StudentAnswer);
    public string CorrectAnswerText => Display(CorrectAnswer);
    public string ModelSolvedAnswerText => Display(ModelSolvedAnswer);
    public string ReasonText => Display(Reason);
    public string ReviewReasonText => Display(ReviewReason);
    public string TeacherNoteText => Display(TeacherNote);

    public string ConfidenceText => Result.Confidence is double confidence
        ? $"置信度 {confidence * 100d:0}%"
        : "置信度未知";

    public string ScoreText => Result.ShowScore ? $"分值 {Result.Score:0.##}" : string.Empty;

    /// <summary>低置信度：与 GradingResult.FromJson 的 0.6 阈值保持一致。</summary>
    public bool IsLowConfidence => Result.Confidence is < 0.6d;

    /// <summary>模型自解答案与老师给出的标准答案不一致；任一侧为空时不误报。</summary>
    public bool ModelAnswerDiffers => AnswersDiffer(Result.ModelSolvedAnswer, Result.CorrectAnswer);

    public bool IsUnstable => Result.Unstable;
    public bool NeedsManualReview => Result.NeedsManualReview;

    /// <summary>黄底条件：低置信度、模型自解与老师答案不一致、Unstable。</summary>
    public bool HasWarningHighlight => IsLowConfidence || ModelAnswerDiffers || IsUnstable;

    /// <summary>待人工审查用橙底覆盖黄底，便于和普通警告区分。</summary>
    public GradingHighlightKind HighlightKind => NeedsManualReview
        ? GradingHighlightKind.ManualReview
        : HasWarningHighlight
            ? GradingHighlightKind.Warning
            : GradingHighlightKind.None;

    public IBrush HighlightBrush => HighlightKind switch
    {
        GradingHighlightKind.ManualReview => ManualReviewBrush,
        GradingHighlightKind.Warning => WarningBrush,
        _ => PaperBrush,
    };

    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static bool AnswersDiffer(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return !string.Equals(left.Trim(), right.Trim(), StringComparison.Ordinal);
    }
}

/// <summary>人工批改模式下叠加在预览上的题目区域提示；只画框提示可点，不参与命中，
/// 点击命中由窗口代码后置算归一化坐标后交给 BatchWorkspaceViewModel。</summary>
public sealed record ManualQuestionRegionViewModel(string QuestionId, string Label, NormalizedRect Rect);

/// <summary>人工批改弹窗里的判定按钮；IsSelected 驱动 question-cell.selected 高亮。</summary>
public sealed record ManualVerdictChoiceViewModel(GradingVerdict Value, string Label, bool IsSelected);

/// <summary>「只看待人工审查」队列的一行：页 + 题号，点击跳过去逐题处理。</summary>
public sealed record ManualReviewQueueItemViewModel(
    Guid PageId, string QuestionId, string Display, string? Reason);

/// <summary>
/// 批改进程横幅里的一行逐题日志：第几页 / 第几题 / 判定，带「待人工审查」「待复核」标记。
/// 只在批改运行期间存在，由 <see cref="BatchWorkspaceViewModel"/> 在每题算完后追加。
/// </summary>
public sealed record GradingLiveEntry(
    int PageIndex,
    int PageCount,
    int QuestionIndex,
    int QuestionCount,
    string PageLabel,
    string QuestionId,
    GradingVerdict Verdict,
    bool NeedsManualReview,
    bool Unstable)
{
    public string Display =>
        $"第 {PageIndex} 页 · {PageLabel} · 第 {QuestionId} 题 · {GradingVerdictOption.LabelFor(Verdict)}" +
        (NeedsManualReview ? " · 待人工审查" : Unstable ? " · 待复核" : string.Empty);
}
