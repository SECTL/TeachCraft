using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;

namespace Homework.App;

/// <summary>左侧页列表的一行。只读字段来自 Core 的 <see cref="HomeworkPage"/>，
/// 只有选中态、批改进行中态与缩略图路径由界面维护。</summary>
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
    public bool IsEssayEvaluationPage => Page.Kind == HomeworkPageKind.EssayEvaluation;
    public bool IsEssayBlankPlaceholder => IsEssayEvaluationPage && EssayEvaluationMeta?.IsBlankPlaceholder == true;
    public EssayEvaluationPageMeta? EssayEvaluationMeta => Page.EssayEvaluationMeta;
    public bool HasEssayEvaluationMeta => IsEssayEvaluationPage && EssayEvaluationMeta is not null;
    public bool IsEssayOverflowPage => EssayEvaluationMeta?.IsOverflow == true;

    public string EssayPageBadgeText => !IsEssayEvaluationPage
        ? string.Empty
        : IsEssayBlankPlaceholder
            ? "背面留白"
            : EssayEvaluationMeta?.PrintMode == EssayPrintMode.OriginalPaperBack
                ? "背面评价"
                : "白纸评价";

    public string EssayOverflowTooltip => EssayEvaluationMeta is { IsOverflow: true } m
        ? $"该生作文评价共 {m.SheetPageCount} 页（超过 1 页）；可在「调整作文评价…」精简栏目或改用空白纸打印。"
        : string.Empty;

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

    public GradingVerdictBreakdown GradingBreakdown =>
        HasGrading ? GradingVerdictBreakdown.FromResults(Page.Grading!.Values) : GradingVerdictBreakdown.Empty;

    public int GradingQuestionCount => Page.Grading?.Count ?? 0;

    /// <summary>非「全对」的题数；待人工审查的题也算问题，但徽标会优先显示待审查数。</summary>
    public int GradingProblemCount =>
        Page.Grading?.Values.Count(r => r.Verdict != GradingVerdict.Correct) ?? 0;

    public int ManualReviewQuestionCount =>
        Page.Grading?.Values.Count(r => r.NeedsManualReview) ?? 0;

    public bool GradingNeedsManualReview => HasGrading && ManualReviewQuestionCount > 0;

    public bool IsGradingAllCorrect => HasGrading && !GradingNeedsManualReview && GradingProblemCount == 0;

    public bool IsGradingProblem => HasGrading && !GradingNeedsManualReview && GradingProblemCount > 0;

    public int GradingOtherCount => GradingBreakdown.Blank + GradingBreakdown.Unreadable;

    public string GradingMetricText
    {
        get
        {
            if (!HasGrading) return string.Empty;
            var b = GradingBreakdown;
            return b.HasScore
                ? $"{b.CorrectScore:0.##}/{b.TotalScore:0.##}分"
                : b.AccuracyText;
        }
    }

    /// <summary>页行批改徽标：作文评价页显示模式，原卷页显示全对 / N 处问题 / N 题待人工审查 / 未批改。</summary>
    public string GradingBadge => IsEssayEvaluationPage
        ? EssayPageBadgeText
        : !HasGrading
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
            if (IsEssayEvaluationPage)
            {
                var meta = EssayEvaluationMeta;
                if (meta is null) return "AI 生成的作文深度评价页。";
                var mode = EssayEvaluationText.PrintModeLabel(meta.PrintMode);
                return $"第 {meta.SourceQuestionId} 题作文评价（{mode} · {meta.PaperSizeLabel} · 第 {meta.SheetPageIndex}/{meta.SheetPageCount} 页）。";
            }
            if (!HasGrading) return "本页还没有批改结果。";
            if (GradingNeedsManualReview)
                return $"共 {GradingQuestionCount} 题：{GradingProblemCount} 处问题，{ManualReviewQuestionCount} 题待人工审查。";
            return GradingProblemCount > 0
                ? $"共 {GradingQuestionCount} 题：{GradingProblemCount} 处问题。"
                : $"共 {GradingQuestionCount} 题：全部正确。";
        }
    }

    public string PageNumberText => Page.Kind switch
    {
        HomeworkPageKind.EssayEvaluation => EssayEvaluationMeta is { SheetPageCount: > 1 } m
            ? $"评价 {m.SheetPageIndex}/{m.SheetPageCount}"
            : "评价",
        HomeworkPageKind.PdfPage => $"第{Page.SourcePageNumber}页",
        _ => "图片",
    };

    public bool HasMatchedConfirmed =>
        Student is not null && Page.MatchSuggestion is not { NeedsConfirmation: true };

    public string ThumbnailCaption => IsEssayEvaluationPage
        ? (Student is { } es ? $"{es.Name} · 评价" : "作文评价")
        : (Student is { } s ? s.Name : Page.UnknownLabel);

    private static readonly IBrush NeutralBadgeBg = new ImmutableSolidColorBrush(Color.Parse("#EFECE4"));
    private static readonly IBrush NeutralBadgeFg = new ImmutableSolidColorBrush(Color.Parse("#6F6A5E"));

    public string ThumbnailBadgeText => IsEssayEvaluationPage
        ? (IsEssayBlankPlaceholder ? "留白" : IsEssayOverflowPage ? "超1页" : "评价")
        : IsExternalAgentActive
            ? "Agent"
            : HasAiMatchSuggestion
                ? "待确认"
                : HasMatchedConfirmed
                    ? "✓"
                    : string.Empty;

    public bool HasThumbnailBadge => !string.IsNullOrEmpty(ThumbnailBadgeText);

    public IBrush ThumbnailBadgeBg => IsEssayBlankPlaceholder
        ? NeutralBadgeBg
        : IsEssayOverflowPage || IsExternalAgentActive || HasAiMatchSuggestion
            ? ExternalAgentWorkerBadge.WarningBg
            : ExternalAgentWorkerBadge.SuccessBg;

    public IBrush ThumbnailBadgeFg => IsEssayBlankPlaceholder
        ? NeutralBadgeFg
        : IsEssayOverflowPage || IsExternalAgentActive || HasAiMatchSuggestion
            ? ExternalAgentWorkerBadge.WarningFg
            : ExternalAgentWorkerBadge.SuccessFg;

    [ObservableProperty] private string _thumbnailPath = string.Empty;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLiveGradingTarget;
    [ObservableProperty] private bool _isExternalAgentActive;

    partial void OnIsExternalAgentActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ThumbnailBadgeText));
        OnPropertyChanged(nameof(HasThumbnailBadge));
        OnPropertyChanged(nameof(ThumbnailBadgeBg));
        OnPropertyChanged(nameof(ThumbnailBadgeFg));
    }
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

    /// <summary>
    /// 区分「真实字迹看不清」与「请求超时 / 网络失败 / 服务失败 / 返回异常」：
    /// 底层枚举仍保持 Unreadable 进人工复核，但界面胶囊明确写出真实故障原因，绝不把超时误标成「看不清」。
    /// </summary>
    public static string LabelFor(GradingVerdict verdict, string? reason, string? reviewReason = null)
    {
        if (verdict != GradingVerdict.Unreadable)
            return LabelFor(verdict);

        return ClassifyFailureKind(reason, reviewReason) switch
        {
            "timeout" => "请求超时",
            "auth" => "鉴权失败",
            "network" => "连接失败",
            "http_error" => "服务失败",
            "parse_error" => "返回异常",
            "disabled" => "未启用",
            _ => "看不清",
        };
    }

    /// <summary>
    /// 统一判定 Unreadable 结果背后的故障类型：
    /// <c>timeout</c> / <c>auth</c> / <c>network</c> / <c>http_error</c> / <c>parse_error</c> / <c>disabled</c> / <c>illegible</c> / <c>none</c>。
    /// 供界面徽标、批改完成条与总控 Agent 诊断工具共用同一标准。
    /// </summary>
    public static string ClassifyFailureKind(GradingResult? result) =>
        result is null || result.Verdict != GradingVerdict.Unreadable
            ? "none"
            : ClassifyFailureKind(result.Reason, result.ReviewReason);

    public static string ClassifyFailureKind(string? reason, string? reviewReason = null)
    {
        var detail = !string.IsNullOrWhiteSpace(reason) ? reason : reviewReason;
        if (string.IsNullOrWhiteSpace(detail))
            return "illegible";
        if (detail.Contains("超时", StringComparison.Ordinal))
            return "timeout";
        if (detail.Contains("服务拒绝", StringComparison.Ordinal))
            return "auth";
        if (detail.Contains("无法连接", StringComparison.Ordinal) || detail.Contains("网络", StringComparison.Ordinal))
            return "network";
        if (detail.Contains("HTTP", StringComparison.OrdinalIgnoreCase) || detail.Contains("请求失败", StringComparison.Ordinal))
            return "http_error";
        if (detail.Contains("未返回", StringComparison.Ordinal) || detail.Contains("解析失败", StringComparison.Ordinal))
            return "parse_error";
        if (detail.Contains("未启用", StringComparison.Ordinal))
            return "disabled";
        return "illegible";
    }

    public static bool IsTimeoutFailure(GradingResult? result) =>
        ClassifyFailureKind(result) == "timeout";

    public static bool IsServiceFailure(GradingResult? result) =>
        ClassifyFailureKind(result) is "timeout" or "auth" or "network" or "http_error" or "parse_error" or "disabled";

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
public sealed partial class GradingQuestionRowViewModel : ObservableObject
{
    private static readonly IBrush NormalCardBrush = GradingPalette.CardBrush;
    private static readonly IBrush WarningCardBrush = new SolidColorBrush(Color.Parse("#FFFDF7"));
    private static readonly IBrush ManualReviewCardBrush = new SolidColorBrush(Color.Parse("#FFF6EE"));

    private readonly Action<GradingVerdict> _overrideVerdict;
    private GradingVerdictOption _selectedVerdict;

    [ObservableProperty] private bool _isSelected;

    public GradingQuestionRowViewModel(
        string questionId, GradingResult result, Action<GradingVerdict> overrideVerdict, bool isSelected = false)
    {
        QuestionId = questionId;
        Result = result;
        _overrideVerdict = overrideVerdict;
        _selectedVerdict = GradingVerdictOption.From(result.Verdict);
        _isSelected = isSelected;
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

    public string VerdictLabel => GradingVerdictOption.LabelFor(_selectedVerdict.Value, Result.Reason, Result.ReviewReason);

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

    public bool HasStudentAnswer => !string.IsNullOrWhiteSpace(StudentAnswer);
    public bool HasCorrectAnswer => !string.IsNullOrWhiteSpace(CorrectAnswer);
    public bool HasModelSolvedAnswer => !string.IsNullOrWhiteSpace(ModelSolvedAnswer);
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
    public bool HasReviewReason => !string.IsNullOrWhiteSpace(ReviewReason);
    public bool HasTeacherNote => !string.IsNullOrWhiteSpace(TeacherNote);
    public bool HasScore => Result.ShowScore;
    public bool IsManualConfirmed => Result.IsManual;

    public bool IsCorrectVerdict => Verdict == GradingVerdict.Correct;
    public bool IsPartialVerdict => Verdict == GradingVerdict.Partial;
    public bool IsIncorrectVerdict => Verdict == GradingVerdict.Incorrect;
    public bool IsOtherVerdict => Verdict is GradingVerdict.Blank or GradingVerdict.Unreadable;
    public bool IsTimeoutFailure => GradingVerdictOption.IsTimeoutFailure(Result);
    public bool IsServiceFailure => GradingVerdictOption.IsServiceFailure(Result);
    public string AgentResolveText => IsTimeoutFailure ? "总 Agent 解决超时 ›" : "总 Agent 排查 ›";

    public bool HasConfidence => Result.Confidence.HasValue;
    public double ConfidenceRatio => Result.Confidence is double c ? Math.Clamp(c, 0d, 1d) : 0d;
    public IBrush ConfidenceFillBrush => GradingPalette.ConfidenceBrush(Result.Confidence ?? 0d);

    public string ConfidenceText => Result.Confidence is double confidence
        ? $"置信度 {confidence * 100d:0}%"
        : "置信度未知";

    public string ConfidencePercentText => Result.Confidence is double confidence
        ? $"{confidence * 100d:0}%"
        : "—";

    public string ScoreText => Result.EssayReport is { MaxScore: > 0 } er
        ? $"{er.EarnedScore:0.##}/{er.MaxScore:0.##} 分"
        : Result.ShowScore
            ? $"{Result.Score:0.##} 分"
            : string.Empty;

    public bool IsEssayQuestion => Result.IsEssay || Result.EssayReport is not null;
    public bool HasEssayReport => Result.EssayReport is not null;
    public EssayEvaluationReport? EssayReport => Result.EssayReport;

    public string EssayScoreHeadline
    {
        get
        {
            if (Result.EssayReport is not { } er) return string.Empty;
            var grade = string.IsNullOrWhiteSpace(er.GradeLabel) ? string.Empty : $" · 等级 {er.GradeLabel}";
            return er.MaxScore > 0
                ? $"作文精批 {er.EarnedScore:0.##} / {er.MaxScore:0.##} 分{grade}"
                : $"作文精批{grade}";
        }
    }

    public string EssayOverallComment => Result.EssayReport?.OverallComment?.Trim() ?? string.Empty;
    public bool HasEssayOverallComment => !string.IsNullOrWhiteSpace(EssayOverallComment);

    public string EssayHighlightsSummary
    {
        get
        {
            if (Result.EssayReport is not { } er) return string.Empty;
            var parts = new List<string>(5);
            if (er.Strengths is { Count: > 0 }) parts.Add($"优点 {er.Strengths.Count}");
            if (er.RevisionSuggestions is { Count: > 0 }) parts.Add($"建议 {er.RevisionSuggestions.Count}");
            if (er.WordCorrections is { Count: > 0 }) parts.Add($"纠错 {er.WordCorrections.Count}");
            if (er.GoodSentences is { Count: > 0 }) parts.Add($"佳句 {er.GoodSentences.Count}");
            if (er.SentenceFixes is { Count: > 0 }) parts.Add($"病句 {er.SentenceFixes.Count}");
            if (!string.IsNullOrWhiteSpace(er.PolishedEssay)) parts.Add("含全文润色");
            return string.Join(" · ", parts);
        }
    }

    public bool HasEssayHighlightsSummary => !string.IsNullOrWhiteSpace(EssayHighlightsSummary);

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
        GradingHighlightKind.ManualReview => ManualReviewCardBrush,
        GradingHighlightKind.Warning => WarningCardBrush,
        _ => NormalCardBrush,
    };

    public IBrush AccentStripeBrush =>
        GradingPalette.VerdictSolidBrush(Result.Verdict, NeedsManualReview, IsUnstable);

    public IBrush VerdictPillBackground =>
        GradingPalette.VerdictPillBackground(Result.Verdict, NeedsManualReview, IsUnstable);

    public IBrush VerdictPillForeground =>
        GradingPalette.VerdictPillForeground(Result.Verdict, NeedsManualReview, IsUnstable);

    public string StatusFlagText => NeedsManualReview
        ? "待人工审查"
        : IsUnstable
            ? "两次不一致"
            : ModelAnswerDiffers
                ? "自解有差异"
                : IsLowConfidence
                    ? "置信度偏低"
                    : IsManualConfirmed
                        ? "已人工确认"
                        : string.Empty;

    public bool HasStatusFlag => !string.IsNullOrEmpty(StatusFlagText);

    /// <summary>用于快捷改判按钮：即使判定值相同，待人工审查或未确认状态也触发确认。</summary>
    public void ApplyQuickVerdict(GradingVerdict verdict)
    {
        if (_selectedVerdict.Value != verdict)
            SelectedVerdict = GradingVerdictOption.From(verdict);
        else if (NeedsManualReview || IsUnstable || !IsManualConfirmed)
            _overrideVerdict(verdict);
    }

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

/// <summary>「只看待人工审查」队列的一行：页 + 题号，点击跳过去逐题处理。Owner / QuestionLabel 供卡片行分栏展示，Display 留给自动化名称与状态。</summary>
public sealed record ManualReviewQueueItemViewModel(
    Guid PageId, string QuestionId, string Owner, string QuestionLabel, string Display, string? Reason);

/// <summary>
/// 批改进程横幅里的一行逐题日志：第几页 / 第几题 / 判定，带「待人工审查」「待复核」标记与答案/置信度提示。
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
    bool Unstable,
    string? StudentAnswer = null,
    double? Confidence = null,
    string? Reason = null)
{
    public string Display =>
        $"第 {PageIndex} 页 · {PageLabel} · 第 {QuestionId} 题 · {VerdictLabel}" +
        (NeedsManualReview ? " · 待人工审查" : Unstable ? " · 待复核" : string.Empty);

    public string LocationTag => $"P{PageIndex} · Q{QuestionId}";

    public string VerdictLabel => GradingVerdictOption.LabelFor(Verdict, Reason);

    public IBrush VerdictDotBrush => GradingPalette.VerdictSolidBrush(Verdict, NeedsManualReview, Unstable);

    public IBrush VerdictPillBackground => GradingPalette.VerdictPillBackground(Verdict, NeedsManualReview, Unstable);

    public IBrush VerdictPillForeground => GradingPalette.VerdictPillForeground(Verdict, NeedsManualReview, Unstable);

    public string ConfidenceLabel => Confidence is double c ? $"{c * 100d:0}%" : string.Empty;

    public bool HasConfidence => Confidence.HasValue;

    public string AnswerHint
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(StudentAnswer))
            {
                var trimmed = StudentAnswer.ReplaceLineEndings(" ").Trim();
                return trimmed.Length <= 14 ? trimmed : trimmed[..14] + "…";
            }
            if (Verdict == GradingVerdict.Unreadable && !string.IsNullOrWhiteSpace(Reason))
            {
                var trimmed = Reason.ReplaceLineEndings(" ").Trim();
                return trimmed.Length <= 20 ? trimmed : trimmed[..20] + "…";
            }
            return string.Empty;
        }
    }

    public bool HasAnswerHint => !string.IsNullOrEmpty(AnswerHint);

    public string FlagLabel => NeedsManualReview ? "待人工审查" : Unstable ? "待复核" : string.Empty;

    public bool HasFlag => NeedsManualReview || Unstable;
}

/// <summary>WorkBuddy Agent 实时活动台中的单条流水胶囊：支持在辑册顶部 HUD 展示与点击定位对应页。</summary>
public sealed record ExternalAgentLogItem(
    string TimeLabel,
    string Tag,
    string TargetLabel,
    string OutcomeText,
    IBrush PillBackground,
    IBrush PillForeground,
    Guid? PageId = null)
{
    private static readonly IBrush NeutralBg = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush NeutralFg = new ImmutableSolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush SuccessBg = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush SuccessFg = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    private static readonly IBrush WarningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush WarningFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush ErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public string Display => $"{TimeLabel} · [{Tag}] {TargetLabel} · {OutcomeText}";

    public bool HasPageId => PageId.HasValue;

    public static ExternalAgentLogItem FromEntry(ExternalActivityEntry entry)
    {
        var (bg, fg) = entry.Tone switch
        {
            "success" => (SuccessBg, SuccessFg),
            "warning" => (WarningBg, WarningFg),
            "error" => (ErrorBg, ErrorFg),
            _ => (NeutralBg, NeutralFg),
        };
        return new ExternalAgentLogItem(
            entry.TimeLabel,
            entry.Tag,
            entry.TargetLabel,
            entry.OutcomeText,
            bg,
            fg,
            entry.PageId);
    }
}

/// <summary>WorkBuddy 4 步处理阶段管线胶囊。</summary>
public sealed record ExternalAgentStageItem(
    string IndexText,
    string Label,
    IBrush BadgeBackground,
    IBrush BadgeBorder,
    IBrush TextForeground);

/// <summary>WorkBuddy 并发子代理工位槽位胶囊（可点击跳转到关联页）。</summary>
public sealed record ExternalAgentWorkerBadge(
    string WorkerId,
    string TargetLabel,
    string StatusText,
    IBrush DotBrush,
    IBrush CardBackground,
    IBrush CardBorder,
    IBrush TextForeground,
    Guid? PageId = null)
{
    public static readonly IBrush NeutralBg = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    public static readonly IBrush NeutralBorder = new ImmutableSolidColorBrush(Color.Parse("#E2DCCC"));
    public static readonly IBrush NeutralFg = new ImmutableSolidColorBrush(Color.Parse("#7C766A"));
    public static readonly IBrush SuccessBg = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    public static readonly IBrush SuccessBorder = new ImmutableSolidColorBrush(Color.Parse("#B8CCA9"));
    public static readonly IBrush SuccessFg = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    public static readonly IBrush SuccessDot = new ImmutableSolidColorBrush(Color.Parse("#5A7A4B"));
    public static readonly IBrush WarningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    public static readonly IBrush WarningBorder = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    public static readonly IBrush WarningFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    public static readonly IBrush RunningBg = new ImmutableSolidColorBrush(Color.Parse("#FFF9F4"));
    public static readonly IBrush RunningBorder = new ImmutableSolidColorBrush(Color.Parse("#EAC3AF"));
    public static readonly IBrush RunningDot = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    public static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    public static readonly IBrush ErrorBorder = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));
    public static readonly IBrush ErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public bool HasPageId => PageId.HasValue;

    public static ExternalAgentWorkerBadge FromWorker(ExternalSubagentWorker worker)
    {
        var (dot, bg, border, fg) = worker.State switch
        {
            "done" => (SuccessDot, SuccessBg, SuccessBorder, SuccessFg),
            "warning" => (RunningDot, WarningBg, WarningBorder, WarningFg),
            "error" => (ErrorFg, ErrorBg, ErrorBorder, ErrorFg),
            _ => (RunningDot, RunningBg, RunningBorder, WarningFg),
        };
        return new ExternalAgentWorkerBadge(
            worker.WorkerId,
            worker.TargetLabel,
            worker.StatusText,
            dot,
            bg,
            border,
            fg,
            worker.PageId);
    }
}
