using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace PaperCraft.App.Agent;

public sealed record PaperCraftStarterCard(string Tag, string Title, string Subtitle, string Prompt);

public sealed record PaperCraftQuickPrompt(string Title, string Prompt);

public sealed record PaperCraftActionChipViewModel(
    string ToolName,
    string Title,
    string Detail,
    IBrush BgBrush,
    IBrush BorderBrush,
    IBrush FgBrush,
    string? FocusQuestionId = null,
    PaperPreviewKind? FocusPreviewKind = null,
    int? FocusPageNumber = null)
{
    private static readonly IBrush NeutralBg = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush NeutralBorder = new ImmutableSolidColorBrush(Color.Parse("#E2DDD0"));
    private static readonly IBrush NeutralFg = new ImmutableSolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush SuccessBg = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush SuccessBorder = new ImmutableSolidColorBrush(Color.Parse("#C6D7BD"));
    private static readonly IBrush SuccessFg = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    private static readonly IBrush WarningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush WarningBorder = new ImmutableSolidColorBrush(Color.Parse("#E5AF97"));
    private static readonly IBrush WarningFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush ErrorBorder = new ImmutableSolidColorBrush(Color.Parse("#E1B2A8"));
    private static readonly IBrush ErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public bool HasFocusTarget => !string.IsNullOrWhiteSpace(FocusQuestionId) || FocusPreviewKind.HasValue;
    public string JumpHint => !string.IsNullOrWhiteSpace(FocusQuestionId)
        ? $"定位第{FocusQuestionId}题 ›"
        : (FocusPreviewKind.HasValue ? "查看预览 ›" : string.Empty);

    public static PaperCraftActionChipViewModel FromBadge(PaperCraftAgentActionBadge badge)
    {
        var (bg, border, fg) = badge.Tone switch
        {
            "success" => (SuccessBg, SuccessBorder, SuccessFg),
            "warning" => (WarningBg, WarningBorder, WarningFg),
            "error" => (ErrorBg, ErrorBorder, ErrorFg),
            _ => (NeutralBg, NeutralBorder, NeutralFg),
        };
        return new PaperCraftActionChipViewModel(
            badge.ToolName, badge.Title, badge.Detail, bg, border, fg,
            badge.FocusQuestionId, badge.FocusPreviewKind, badge.FocusPageNumber);
    }
}

public sealed partial class PaperCraftStepViewModel : ObservableObject
{
    private static readonly IBrush ReasoningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush ReasoningFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush RunningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF3E6"));
    private static readonly IBrush RunningFg = new ImmutableSolidColorBrush(Color.Parse("#9A6118"));
    private static readonly IBrush RunningBorder = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush RunningCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFDF9"));
    private static readonly IBrush SuccessBg = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush SuccessFg = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    private static readonly IBrush SuccessCardBorder = new ImmutableSolidColorBrush(Color.Parse("#D4E2CB"));
    private static readonly IBrush PendingBg = new ImmutableSolidColorBrush(Color.Parse("#F7F0DF"));
    private static readonly IBrush PendingFg = new ImmutableSolidColorBrush(Color.Parse("#8A611C"));
    private static readonly IBrush PendingBorder = new ImmutableSolidColorBrush(Color.Parse("#DFC89A"));
    private static readonly IBrush PendingCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFDF6"));
    private static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush ErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));
    private static readonly IBrush ErrorBorder = new ImmutableSolidColorBrush(Color.Parse("#E1B2A8"));
    private static readonly IBrush ErrorCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFF8F7"));
    private static readonly IBrush NeutralBg = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush NeutralFg = new ImmutableSolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush NeutralCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush NeutralCardBorder = new ImmutableSolidColorBrush(Color.Parse("#E5E0D5"));
    private static readonly IBrush ActiveRailBrush = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush DoneRailBrush = new ImmutableSolidColorBrush(Color.Parse("#D5CEBF"));

    public PaperCraftStepViewModel(PaperCraftAgentStep step)
    {
        StepId = string.IsNullOrWhiteSpace(step.StepId) ? $"step-{step.Round}-{step.Kind}" : step.StepId;
        Apply(step);
    }

    public string StepId { get; }
    public int Round { get; private set; }
    public string Kind { get; private set; } = "tool";
    public string RoundLabel => $"R{Round}";

    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _content = string.Empty;
    [ObservableProperty] private string _timeLabel = string.Empty;
    [ObservableProperty] private long _durationMs;
    [ObservableProperty] private string? _toolName;
    [ObservableProperty] private string? _toolArgumentsJson;
    [ObservableProperty] private string? _toolResultJson;
    [ObservableProperty] private string _tone = "neutral";
    [ObservableProperty] private bool _isBodyExpanded;
    [ObservableProperty] private bool _isIoExpanded;

    public bool IsReasoning => string.Equals(Kind, "reasoning", StringComparison.Ordinal);
    public bool IsTool => !IsReasoning;
    public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);
    public bool IsError => string.Equals(Status, "error", StringComparison.Ordinal);
    public bool IsPending => string.Equals(Status, "pending", StringComparison.Ordinal);
    public bool IsCompletedNonRunning => !IsRunning;

    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool HasDuration => DurationMs > 0 || IsRunning;
    public string DurationText => DurationMs > 0
        ? PaperCraftAgentViewModel.FormatDuration(DurationMs)
        : (IsRunning ? "进行中" : string.Empty);
    public bool HasToolName => !string.IsNullOrWhiteSpace(ToolName);
    public bool HasArguments => !string.IsNullOrWhiteSpace(ToolArgumentsJson);
    public bool HasResult => !string.IsNullOrWhiteSpace(ToolResultJson);
    public bool HasIoDetails => HasArguments || HasResult;
    public bool ShowReasoningStream => IsReasoning && IsRunning;
    public bool ShowReasoningStatic => IsReasoning && !IsRunning;

    /// <summary>工具步骤是否有可展开详情（状态文案或入参/回执 JSON）。</summary>
    public bool HasToolDetails => IsTool && (HasContent || HasIoDetails);

    /// <summary>工具卡片合并后的展开态（运行中自动展开，结束/切下一步自动收起，点击可自由切换）。</summary>
    public bool IsToolDetailOpen => IsTool && (IsBodyExpanded || IsIoExpanded);

    /// <summary>收起态下工具卡单行紧凑摘要。</summary>
    public string CollapsedSummary => !IsToolDetailOpen && HasContent ? Content : string.Empty;
    public bool ShowCollapsedSummary => !IsToolDetailOpen && HasContent;

    public string StatusGlyph => IsError ? "✕" : IsPending ? "⏸" : IsRunning ? "…" : "✓";
    public string ReasoningGlyph => IsError ? "✕" : "✦";
    public IBrush ReasoningRailBrush => IsError ? ErrorBorder : IsRunning ? ActiveRailBrush : DoneRailBrush;

    public string KindBadgeText => IsReasoning
        ? (IsRunning ? "思考中" : IsError ? "中断" : "已思考")
        : (IsRunning ? "执行中" : IsError ? "异常" : IsPending ? "待批准" : "已完成");

    public IBrush BadgeBg => IsReasoning ? (IsError ? ErrorBg : IsRunning ? RunningBg : ReasoningBg)
        : IsRunning ? RunningBg
        : IsError ? ErrorBg
        : IsPending ? PendingBg
        : Tone == "success" ? SuccessBg : NeutralBg;

    public IBrush BadgeFg => IsReasoning ? (IsError ? ErrorFg : IsRunning ? RunningFg : ReasoningFg)
        : IsRunning ? RunningFg
        : IsError ? ErrorFg
        : IsPending ? PendingFg
        : Tone == "success" ? SuccessFg : NeutralFg;

    public IBrush ToolCardBg => IsRunning ? RunningCardBg
        : IsError ? ErrorCardBg
        : IsPending ? PendingCardBg
        : NeutralCardBg;

    public IBrush ToolCardBorder => IsRunning ? RunningBorder
        : IsError ? ErrorBorder
        : IsPending ? PendingBorder
        : Tone == "success" ? SuccessCardBorder : NeutralCardBorder;

    partial void OnIsBodyExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsToolDetailOpen));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
    }

    partial void OnIsIoExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsToolDetailOpen));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
    }

    public void CollapseDetails()
    {
        IsBodyExpanded = false;
        IsIoExpanded = false;
    }

    public void ExpandDetails()
    {
        IsBodyExpanded = true;
        if (IsTool && HasIoDetails)
            IsIoExpanded = true;
    }

    public void ToggleDetails()
    {
        if (IsReasoning)
        {
            IsBodyExpanded = !IsBodyExpanded;
        }
        else
        {
            var next = !IsToolDetailOpen;
            IsBodyExpanded = next;
            IsIoExpanded = next && HasIoDetails;
        }
    }

    public void Apply(PaperCraftAgentStep step)
    {
        var prevStatus = Status;
        var hadContent = HasContent;

        Round = step.Round;
        Kind = step.Kind;
        Status = step.Status;
        Title = step.Title;
        Content = step.Content;
        TimeLabel = step.TimeLabel;
        DurationMs = step.DurationMs;
        ToolName = step.ToolName;
        ToolArgumentsJson = step.ToolArgumentsJson;
        ToolResultJson = step.ToolResultJson;
        Tone = string.IsNullOrWhiteSpace(step.Tone) ? "neutral" : step.Tone;

        var statusChanged = !string.Equals(prevStatus, step.Status, StringComparison.Ordinal);
        var gainedContent = !hadContent && HasContent;

        // 生命周期自动展收：
        // 思考步骤在模型尚未输出任何思考文本前保持收起，首段思考输出时自动展开；
        // 工具步骤进入运行/待批准时自动展开，结束或切入下一步时自动收起。
        if (IsRunning || IsPending)
        {
            if (IsReasoning)
            {
                if (!HasContent)
                {
                    IsBodyExpanded = false;
                    IsIoExpanded = false;
                }
                else if (statusChanged || gainedContent)
                {
                    IsBodyExpanded = true;
                    IsIoExpanded = false;
                }
            }
            else if (statusChanged || gainedContent)
            {
                IsBodyExpanded = true;
                IsIoExpanded = HasIoDetails;
            }
        }
        else if (IsError)
        {
            IsBodyExpanded = HasContent;
            IsIoExpanded = false;
        }
        else
        {
            IsBodyExpanded = false;
            IsIoExpanded = false;
        }

        OnPropertyChanged(nameof(RoundLabel));
        OnPropertyChanged(nameof(IsReasoning));
        OnPropertyChanged(nameof(IsTool));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsCompletedNonRunning));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(HasToolName));
        OnPropertyChanged(nameof(HasArguments));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasIoDetails));
        OnPropertyChanged(nameof(ShowReasoningStream));
        OnPropertyChanged(nameof(ShowReasoningStatic));
        OnPropertyChanged(nameof(HasToolDetails));
        OnPropertyChanged(nameof(IsToolDetailOpen));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(ReasoningGlyph));
        OnPropertyChanged(nameof(ReasoningRailBrush));
        OnPropertyChanged(nameof(KindBadgeText));
        OnPropertyChanged(nameof(BadgeBg));
        OnPropertyChanged(nameof(BadgeFg));
        OnPropertyChanged(nameof(ToolCardBg));
        OnPropertyChanged(nameof(ToolCardBorder));
    }
}

public sealed partial class PaperCraftTurnViewModel : ObservableObject
{
    private static readonly IBrush UserBg = new ImmutableSolidColorBrush(Color.Parse("#EFEAE0"));
    private static readonly IBrush UserBorder = new ImmutableSolidColorBrush(Color.Parse("#DFD8C8"));
    private static readonly IBrush AssistantBg = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush AssistantBorder = new ImmutableSolidColorBrush(Color.Parse("#E6E0D5"));
    private static readonly IBrush AssistantActiveBorder = new ImmutableSolidColorBrush(Color.Parse("#E3B29B"));
    private static readonly IBrush AssistantRoleFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#FFF6F4"));
    private static readonly IBrush ErrorBorder = new ImmutableSolidColorBrush(Color.Parse("#E3B4A9"));
    private static readonly IBrush ErrorRoleFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public PaperCraftTurnViewModel(
        bool isUser,
        string text,
        bool isError = false,
        bool isRunning = false,
        string? modelName = null,
        IReadOnlyList<PaperCraftAgentActionBadge>? actions = null,
        IReadOnlyList<PaperCraftAgentStep>? steps = null,
        long totalDurationMs = 0,
        int totalRounds = 0,
        PaperCraftAgentPendingApproval? pendingApproval = null)
    {
        IsUser = isUser;
        _isError = isError;
        _isRunning = isRunning;
        _text = text;
        _modelName = modelName;
        Timestamp = DateTimeOffset.Now.ToString("HH:mm:ss");
        _totalDurationMs = totalDurationMs;
        _totalRounds = totalRounds;
        _pendingApproval = pendingApproval;
        // 刚发送消息/等待模型响应时先不展开思考详情，待模型真正输出思考或进入工具操作时再展开
        _isThinkingExpanded = pendingApproval is not null;

        if (actions is not null)
        {
            foreach (var a in actions)
                Actions.Add(PaperCraftActionChipViewModel.FromBadge(a));
        }

        if (steps is not null)
        {
            foreach (var s in steps)
                UpsertStep(s);
        }
    }

    public bool IsUser { get; }
    public bool IsAssistant => !IsUser;
    public string Timestamp { get; }

    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private string _streamingAnswerText = string.Empty;
    [ObservableProperty] private string _activePhaseText = "正在等待模型响应…";
    [ObservableProperty] private string _liveElapsedText = "0.0s";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private string? _modelName;
    [ObservableProperty] private long _totalDurationMs;
    [ObservableProperty] private int _totalRounds;
    [ObservableProperty] private bool _isThinkingExpanded;
    [ObservableProperty] private PaperCraftAgentPendingApproval? _pendingApproval;

    public ObservableCollection<PaperCraftActionChipViewModel> Actions { get; } = [];
    public ObservableCollection<PaperCraftStepViewModel> ThinkingSteps { get; } = [];

    public bool HasModelName => !string.IsNullOrWhiteSpace(ModelName) && IsAssistant;
    public bool HasActions => Actions.Count > 0;
    public bool HasThinkingSteps => ThinkingSteps.Count > 0;
    public bool HasThinking => ThinkingSteps.Count > 0 || IsRunning;
    public bool HasPendingApproval => PendingApproval is not null;
    public bool ShowWorkflowSuccessIcon => !IsRunning && !IsError;
    public bool ShowWorkflowErrorIcon => !IsRunning && IsError;
    public bool ShowStreamingAnswer => IsAssistant && IsRunning && !string.IsNullOrEmpty(StreamingAnswerText);
    public bool ShowFinalMarkdown => IsAssistant && !IsRunning && !string.IsNullOrWhiteSpace(Text);
    public bool ShowCopyErrorButton => IsAssistant && !IsRunning && IsError && !string.IsNullOrWhiteSpace(Text);
    public bool ShowRunningPlaceholder => IsAssistant && IsRunning && string.IsNullOrEmpty(StreamingAnswerText) && ThinkingSteps.Count == 0;

    public string RoleLabel => IsError ? "执行异常" : "成卷 Agent";
    public IBrush CardBackground => IsUser ? UserBg : (IsError ? ErrorBg : AssistantBg);
    public IBrush CardBorder => IsUser ? UserBorder : (IsError ? ErrorBorder : (IsRunning ? AssistantActiveBorder : AssistantBorder));
    public IBrush RoleForeground => IsError ? ErrorRoleFg : AssistantRoleFg;
    public HorizontalAlignment BubbleAlignment => IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
    public CornerRadius BubbleCorner => IsUser ? new CornerRadius(14, 14, 4, 14) : new CornerRadius(12);

    public string ThinkingToggleLabel
    {
        get
        {
            if (IsRunning)
            {
                return string.IsNullOrWhiteSpace(ActivePhaseText)
                    ? $"正在思考与操作 · {LiveElapsedText}"
                    : ActivePhaseText;
            }

            var thinkCount = ThinkingSteps.Count(s => s.IsReasoning);
            var toolCount = ThinkingSteps.Count(s => s.IsTool);
            var parts = new List<string>();
            if (thinkCount > 0) parts.Add($"{thinkCount} 轮思考");
            if (toolCount > 0) parts.Add($"{toolCount} 步操作");
            if (TotalDurationMs > 0) parts.Add(PaperCraftAgentViewModel.FormatDuration(TotalDurationMs));
            var detail = parts.Count > 0 ? string.Join(" · ", parts) : $"{ThinkingSteps.Count} 步";
            if (IsError) return $"执行中断（{detail}）";
            return HasPendingApproval ? $"待确认变更（{detail}）" : $"已完成（{detail}）";
        }
    }

    public string StepCountBadge
    {
        get
        {
            if (IsRunning) return LiveElapsedText;
            return TotalDurationMs > 0 ? PaperCraftAgentViewModel.FormatDuration(TotalDurationMs) : string.Empty;
        }
    }

    public bool HasStepCountBadge => !string.IsNullOrEmpty(StepCountBadge);

    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(ShowCopyErrorButton));
    }
    partial void OnStreamingAnswerTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowStreamingAnswer));
        OnPropertyChanged(nameof(ShowRunningPlaceholder));
    }
    partial void OnActivePhaseTextChanged(string value) => OnPropertyChanged(nameof(ThinkingToggleLabel));
    partial void OnLiveElapsedTextChanged(string value)
    {
        OnPropertyChanged(nameof(ThinkingToggleLabel));
        OnPropertyChanged(nameof(StepCountBadge));
        OnPropertyChanged(nameof(HasStepCountBadge));
    }
    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(HasThinking));
        OnPropertyChanged(nameof(ShowWorkflowSuccessIcon));
        OnPropertyChanged(nameof(ShowWorkflowErrorIcon));
        OnPropertyChanged(nameof(ShowStreamingAnswer));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(ShowCopyErrorButton));
        OnPropertyChanged(nameof(ShowRunningPlaceholder));
        OnPropertyChanged(nameof(CardBorder));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
        OnPropertyChanged(nameof(StepCountBadge));
        OnPropertyChanged(nameof(HasStepCountBadge));
    }
    partial void OnIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(CardBackground));
        OnPropertyChanged(nameof(CardBorder));
        OnPropertyChanged(nameof(RoleForeground));
        OnPropertyChanged(nameof(ShowWorkflowSuccessIcon));
        OnPropertyChanged(nameof(ShowWorkflowErrorIcon));
        OnPropertyChanged(nameof(ShowCopyErrorButton));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
    }
    partial void OnModelNameChanged(string? value) => OnPropertyChanged(nameof(HasModelName));
    partial void OnTotalDurationMsChanged(long value)
    {
        OnPropertyChanged(nameof(ThinkingToggleLabel));
        OnPropertyChanged(nameof(StepCountBadge));
        OnPropertyChanged(nameof(HasStepCountBadge));
    }
    partial void OnPendingApprovalChanged(PaperCraftAgentPendingApproval? value)
    {
        OnPropertyChanged(nameof(HasPendingApproval));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
    }

    /// <summary>
    /// 单焦自动展收更新：
    /// 模型尚未输出思考前不提前展开；当真实思考文本流出或进入工具/待批准步骤时自动展开工作流并收起前一步详情；
    /// 步骤完成（done）时自动收起本步骤详情；待批准（pending）保持展开供老师核对。
    /// </summary>
    public void UpsertStep(PaperCraftAgentStep step)
    {
        if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
        {
            var rm = ThinkingSteps.FirstOrDefault(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (rm is not null) ThinkingSteps.Remove(rm);
            if (ThinkingSteps.Count == 0)
                IsThinkingExpanded = false;
            NotifyTimelineMetrics();
            return;
        }

        var isReasoning = string.Equals(step.Kind, "reasoning", StringComparison.Ordinal);
        var isRunningStep = string.Equals(step.Status, "running", StringComparison.Ordinal);
        var isPendingStep = string.Equals(step.Status, "pending", StringComparison.Ordinal);
        var hasContent = !string.IsNullOrWhiteSpace(step.Content);
        var shouldAutoExpand = isPendingStep || (isRunningStep && (!isReasoning || hasContent));

        if (isRunningStep && (!isReasoning || hasContent))
        {
            foreach (var other in ThinkingSteps)
            {
                if (!string.Equals(other.StepId, step.StepId, StringComparison.Ordinal))
                    other.CollapseDetails();
            }
        }

        var existing = ThinkingSteps.FirstOrDefault(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
        if (existing is not null)
        {
            var hadContent = existing.HasContent;
            var wasActive = existing.IsRunning || existing.IsPending;
            existing.Apply(step);
            if (shouldAutoExpand && (!wasActive || (isReasoning && !hadContent && hasContent)))
                IsThinkingExpanded = true;
        }
        else
        {
            ThinkingSteps.Add(new PaperCraftStepViewModel(step));
            if (shouldAutoExpand)
                IsThinkingExpanded = true;
        }

        NotifyTimelineMetrics();
    }

    public void AddActionBadge(PaperCraftAgentActionBadge badge)
    {
        Actions.Add(PaperCraftActionChipViewModel.FromBadge(badge));
        OnPropertyChanged(nameof(HasActions));
    }

    public void Complete(PaperCraftAgentRunResult res)
    {
        Text = res.AssistantText ?? "已完成处理。";
        StreamingAnswerText = string.Empty;
        ModelName = res.ModelName ?? ModelName;
        TotalDurationMs = res.TotalDurationMs;
        TotalRounds = res.TotalRounds;
        PendingApproval = res.PendingApproval;

        // 同步最终步骤（若仍有未收起的完成步骤，全部收起；待确认步骤保持展开）
        if (res.ThinkingSteps is { Count: > 0 } finalSteps && ThinkingSteps.Count == 0)
        {
            foreach (var s in finalSteps)
                UpsertStep(s);
        }
        foreach (var step in ThinkingSteps)
        {
            if (!step.IsPending && !step.IsError)
                step.CollapseDetails();
        }

        if (Actions.Count == 0 && res.Actions.Count > 0)
        {
            foreach (var a in res.Actions)
                Actions.Add(PaperCraftActionChipViewModel.FromBadge(a));
            OnPropertyChanged(nameof(HasActions));
        }

        IsRunning = false;
        // 整轮结束后自动收起工作过程抽屉（写前确认待批准时除外）
        IsThinkingExpanded = PendingApproval is not null;
        NotifyTimelineMetrics();
    }

    public void Fail(string errorMessage)
    {
        StreamingAnswerText = string.Empty;
        Text = errorMessage;
        IsError = true;
        IsRunning = false;
        IsThinkingExpanded = false;
        foreach (var step in ThinkingSteps)
        {
            if (step.IsRunning)
            {
                step.Apply(new PaperCraftAgentStep(
                    Round: step.Round,
                    Kind: step.Kind,
                    Title: step.Title,
                    Content: errorMessage,
                    TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                    StepId: step.StepId,
                    Status: "error",
                    DurationMs: step.DurationMs,
                    ToolName: step.ToolName,
                    ToolArgumentsJson: step.ToolArgumentsJson,
                    ToolResultJson: step.ToolResultJson,
                    Success: false,
                    Tone: "error"));
            }
            step.CollapseDetails();
        }
        NotifyTimelineMetrics();
    }

    public void Cancel(string message = "已停止本轮执行。")
    {
        StreamingAnswerText = string.Empty;
        Text = message;
        IsRunning = false;
        IsThinkingExpanded = false;
        foreach (var step in ThinkingSteps)
        {
            if (step.IsRunning)
            {
                step.Apply(new PaperCraftAgentStep(
                    Round: step.Round,
                    Kind: step.Kind,
                    Title: step.Title,
                    Content: "已由老师手动停止。",
                    TimeLabel: DateTimeOffset.Now.ToString("HH:mm:ss"),
                    StepId: step.StepId,
                    Status: "done",
                    DurationMs: step.DurationMs,
                    ToolName: step.ToolName,
                    ToolArgumentsJson: step.ToolArgumentsJson,
                    ToolResultJson: step.ToolResultJson,
                    Success: true,
                    Tone: "neutral"));
            }
            step.CollapseDetails();
        }
        NotifyTimelineMetrics();
    }

    public void ToggleThinking()
    {
        if (ThinkingSteps.Count == 0) return;
        IsThinkingExpanded = !IsThinkingExpanded;
    }

    private void NotifyTimelineMetrics()
    {
        OnPropertyChanged(nameof(HasThinkingSteps));
        OnPropertyChanged(nameof(HasThinking));
        OnPropertyChanged(nameof(ShowRunningPlaceholder));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
    }
}

/// <summary>「成卷 · PaperCraft」内置 AI Agent 对话台视图模型。</summary>
public sealed partial class PaperCraftAgentViewModel : ObservableObject, IDisposable
{
    private static readonly IBrush ReadyDotBrush = new ImmutableSolidColorBrush(Color.Parse("#5A7A4B"));
    private static readonly IBrush UnconfiguredDotBrush = new ImmutableSolidColorBrush(Color.Parse("#D97757"));

    private readonly PaperCraftViewModel _paperVm;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly PaperCraftAgentOrchestrator _orchestrator;
    private readonly Action<Action> _postToUi;
    private readonly int _minToolStepVisibleMs;
    private readonly List<MasterAgentChatMessage> _history = [];
    private CancellationTokenSource? _runCts;
    private Stopwatch? _elapsedWatch;
    private DispatcherTimer? _elapsedTimer;
    private PaperCraftTurnViewModel? _activeTurn;

    public PaperCraftAgentViewModel(
        PaperCraftViewModel paperVm,
        IHomeworkGradingSettingsStore? settingsStore = null,
        Func<HomeworkGradingSettings, IMasterAgentLlmClient>? createClient = null,
        Func<Action, Task>? runToolOnUiAsync = null,
        Action<Action>? postToUi = null,
        bool isWalkthrough = false,
        int? minToolStepVisibleMs = null)
    {
        _paperVm = paperVm ?? throw new ArgumentNullException(nameof(paperVm));
        _settingsStore = settingsStore ?? new FileHomeworkGradingSettingsStore();
        _minToolStepVisibleMs = minToolStepVisibleMs ?? (isWalkthrough || MotionPreference.ReduceMotion ? 0 : 210);
        _postToUi = postToUi ?? (action =>
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.Post(action);
        });
        var toolUi = runToolOnUiAsync ?? (action =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return Dispatcher.UIThread.InvokeAsync(action).GetTask();
        });
        var clientFactory = createClient ?? (s => HomeworkGradingWiring.CreateMasterAgent(isWalkthrough, s));
        var executor = new PaperCraftAgentToolExecutor(_paperVm, toolUi);
        _orchestrator = new PaperCraftAgentOrchestrator(_paperVm, _settingsStore, clientFactory, executor);

        _paperVm.PropertyChanged += OnPaperVmPropertyChanged;
        Messages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowWelcomeHero));
        RefreshSettingsStatus();
    }

    public PaperCraftViewModel PaperViewModel => _paperVm;
    public IHomeworkGradingSettingsStore SettingsStore => _settingsStore;

    public ObservableCollection<PaperCraftTurnViewModel> Messages { get; } = [];

    public IReadOnlyList<PaperCraftStarterCard> StarterCards { get; } =
    [
        new("体检", "全面体检当前试卷", "核对各大题分值合计、找出缺答案题号与答题卡附图判定",
            "帮我检查当前试卷的大题分组、总分合计、缺少标准答案的题号，以及哪些题目会在答题卡上印出附图。"),
        new("答题卡", "切换 1:1 智学网答题卡", "两栏 B4 · 8 位准考证号填涂格 · 启用禁答区并预览",
            "把配套答题卡切换为智学网 1:1 样式（两栏 B4、8 位准考证号填涂格、启用禁止作答区），并切到答题卡第 1 页预览。"),
        new("补答案", "批量补全缺失参考答案", "筛选当前空白答案试题，自动核对并补写标准答案",
            "列出目前缺少标准答案的题目并直接帮我补写准确简明的参考答案。"),
        new("版面", "一键紧凑双栏 600 DPI", "B4 横版双栏 · 紧凑插图 · 统一标准全角括号 · 收拢孤行",
            "把试卷版面设为 B4 横版双栏、紧凑插图、600 DPI 矢量 PDF、统一标准全角括号，并开启自动收拢末页孤行。"),
    ];

    public IReadOnlyList<PaperCraftQuickPrompt> QuickPrompts { get; } =
    [
        new("体检整卷", "帮我检查当前试卷的大题分组、总分合计、缺少标准答案的题号，以及哪些题目会在答题卡上印出附图。"),
        new("智学网卡", "把配套答题卡切换为智学网 1:1 样式（两栏 B4、8 位准考证号填涂格、启用禁止作答区），并切到答题卡第 1 页预览。"),
        new("顺排题号", "保持当前题目顺序不变，从 1 开始重新顺排全部题号。"),
    ];

    [ObservableProperty] private string _inputText = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _requireConfirmBeforeMutation;
    [ObservableProperty] private bool _isAiConfigured;
    [ObservableProperty] private string _settingsBadgeText = "未配置模型";

    public bool ShowWelcomeHero => Messages.Count == 0;
    public bool CanSend => !IsBusy && !string.IsNullOrWhiteSpace(InputText);
    public bool CanUndoPaper => _paperVm.CanUndo;
    public string UndoButtonText => _paperVm.UndoButtonText;
    public string PaperSummaryPill => $"《{_paperVm.MainTitle}》· {_paperVm.SummaryBadgeText}";
    public string ModeHintText => RequireConfirmBeforeMutation ? "写前确认" : "直写 · 可撤销";
    public IBrush ModelStatusDotBrush => IsAiConfigured ? ReadyDotBrush : UnconfiguredDotBrush;

    partial void OnInputTextChanged(string value) => OnPropertyChanged(nameof(CanSend));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSend));
    partial void OnRequireConfirmBeforeMutationChanged(bool value) => OnPropertyChanged(nameof(ModeHintText));
    partial void OnIsAiConfiguredChanged(bool value) => OnPropertyChanged(nameof(ModelStatusDotBrush));

    public event Action? MessagesChanged;

    public void RefreshSettingsStatus()
    {
        var s = _settingsStore.Load().Normalized();
        var configured = (s.Enabled || s.AiMatchingEnabled)
            && !string.IsNullOrWhiteSpace(s.BaseUrl)
            && !string.IsNullOrWhiteSpace(s.Model)
            && !string.IsNullOrWhiteSpace(s.ApiKey);
        IsAiConfigured = configured;
        SettingsBadgeText = configured ? s.Model.Trim() : "未配置模型";
    }

    public void InjectCurrentContext()
    {
        var parts = new List<string>();
        if (_paperVm.SelectedQuestion is { } q)
            parts.Add($"当前选中第 {q.Id} 题（{q.SectionTitle}，{q.KindTag}，{q.Score:0.##}分）");
        parts.Add($"预览：{_paperVm.PreviewKind} 第 {_paperVm.CurrentPreviewPageNumber}/{_paperVm.PreviewPageCount} 页（答题卡样式：{_paperVm.AnswerCardStyle}）");
        var tag = $"[{string.Join("；", parts)}] ";
        InputText = string.IsNullOrWhiteSpace(InputText) ? tag : $"{InputText.TrimEnd()} {tag}";
    }

    public async Task SendAsync(string? overridePrompt = null)
    {
        if (IsBusy) return;
        var text = (overridePrompt ?? InputText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;

        if (overridePrompt is null) InputText = string.Empty;
        RefreshSettingsStatus();

        Messages.Add(new PaperCraftTurnViewModel(isUser: true, text));
        _history.Add(new MasterAgentChatMessage("user", text));

        var liveTurn = new PaperCraftTurnViewModel(
            isUser: false,
            text: string.Empty,
            isRunning: true,
            modelName: IsAiConfigured ? SettingsBadgeText : null);
        Messages.Add(liveTurn);
        MessagesChanged?.Invoke();

        await ExecuteIntoTurnAsync(liveTurn, (ctsToken, onPhase, onBadge, onStep, onStreamText) =>
            _orchestrator.RunTurnAsync(
                _history,
                RequireConfirmBeforeMutation,
                onPhase,
                onBadge,
                ctsToken,
                onStep,
                onStreamText,
                _minToolStepVisibleMs));
    }

    public async Task ApprovePendingAsync(PaperCraftTurnViewModel turn)
    {
        if (IsBusy || turn.PendingApproval is not { } pending) return;
        turn.PendingApproval = null;
        turn.IsRunning = true;
        turn.IsThinkingExpanded = true;
        turn.ActivePhaseText = "正在执行已批准的修改…";
        MessagesChanged?.Invoke();

        await ExecuteIntoTurnAsync(turn, (ctsToken, onPhase, onBadge, onStep, onStreamText) =>
            _orchestrator.ResumeApprovedToolsAsync(
                _history,
                pending,
                RequireConfirmBeforeMutation,
                onPhase,
                onBadge,
                ctsToken,
                onStep,
                onStreamText,
                _minToolStepVisibleMs));
    }

    public void RejectPending(PaperCraftTurnViewModel turn)
    {
        if (turn.PendingApproval is not { } pending) return;
        turn.PendingApproval = null;
        turn.IsThinkingExpanded = false;
        foreach (var step in turn.ThinkingSteps)
            step.CollapseDetails();

        foreach (var call in pending.Calls)
        {
            _history.Add(new MasterAgentChatMessage(
                Role: "tool",
                Content: """{"ok":false,"cancelled":true,"error":"老师取消了该写操作。"}""",
                ToolCallId: call.CallId,
                Name: call.Name));
        }
        Messages.Add(new PaperCraftTurnViewModel(isUser: false, "已取消待确认的变更，试卷内容保持不变。"));
        MessagesChanged?.Invoke();
    }

    public void CancelRun()
    {
        try { _runCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void UndoPaper()
    {
        if (_paperVm.TryUndo(out var desc))
        {
            Messages.Add(new PaperCraftTurnViewModel(isUser: false, $"↩ 已撤销：**{desc}**（剩余可撤销 {_paperVm.UndoCount} 步）。"));
            MessagesChanged?.Invoke();
        }
    }

    public void ClearConversation()
    {
        if (IsBusy) CancelRun();
        _history.Clear();
        Messages.Clear();
        MessagesChanged?.Invoke();
    }

    public void FocusActionTarget(PaperCraftActionChipViewModel chip)
    {
        if (!string.IsNullOrWhiteSpace(chip.FocusQuestionId))
        {
            var match = _paperVm.Questions.FirstOrDefault(q =>
                string.Equals(q.Id, chip.FocusQuestionId, StringComparison.Ordinal));
            if (match is not null)
                _paperVm.SelectedQuestion = match;
        }
        if (chip.FocusPreviewKind.HasValue)
            _paperVm.PreviewKind = chip.FocusPreviewKind.Value;
        if (chip.FocusPageNumber is > 0 and var pn)
            _paperVm.SetPreviewPage(pn);
    }

    private async Task ExecuteIntoTurnAsync(
        PaperCraftTurnViewModel liveTurn,
        Func<CancellationToken, Action<string>, Action<PaperCraftAgentActionBadge>, Action<PaperCraftAgentStep>, Action<string>, Task<PaperCraftAgentRunResult>> runner)
    {
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;

        _activeTurn = liveTurn;
        IsBusy = true;
        liveTurn.LiveElapsedText = "0.0s";
        _paperVm.SetAgentActivity(true, "成卷 Agent 思考中…");
        StartElapsedTimer();

        try
        {
            var res = await Task.Run(() => runner(
                token,
                phase => _postToUi(() =>
                {
                    liveTurn.ActivePhaseText = phase;
                    _paperVm.SetAgentActivity(true, phase);
                }),
                badge => _postToUi(() =>
                {
                    liveTurn.AddActionBadge(badge);
                    MessagesChanged?.Invoke();
                }),
                step => _postToUi(() =>
                {
                    liveTurn.UpsertStep(step);
                    MessagesChanged?.Invoke();
                }),
                streamText => _postToUi(() =>
                {
                    liveTurn.StreamingAnswerText = streamText;
                    MessagesChanged?.Invoke();
                })),
                token);

            liveTurn.Complete(res);
        }
        catch (OperationCanceledException)
        {
            liveTurn.Cancel();
        }
        catch (HomeworkException ex)
        {
            liveTurn.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            var friendly = ErrorText.Describe(ex, "成卷 Agent 执行");
            var detail = $"{ex.GetType().Name}: {(ex.Message ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim()}";
            liveTurn.Fail($"**{friendly}**\n\n- **原因解释**：本地执行过程中遇到未预期异常，请根据下方原始报错排查或反馈。\n- **原始报错**：`{detail}`");
        }
        finally
        {
            StopElapsedTimer();
            _activeTurn = null;
            IsBusy = false;
            _paperVm.SetAgentActivity(false);
            MessagesChanged?.Invoke();
        }
    }

    private void StartElapsedTimer()
    {
        _elapsedWatch = Stopwatch.StartNew();
        if (!Dispatcher.UIThread.CheckAccess()) return;
        _elapsedTimer?.Stop();
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_elapsedWatch is not null && _activeTurn is not null)
                _activeTurn.LiveElapsedText = FormatDuration(_elapsedWatch.ElapsedMilliseconds);
        };
        _elapsedTimer.Start();
    }

    private void StopElapsedTimer()
    {
        _elapsedTimer?.Stop();
        _elapsedTimer = null;
        _elapsedWatch?.Stop();
        _elapsedWatch = null;
    }

    private void OnPaperVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PaperCraftViewModel.CanUndo) or nameof(PaperCraftViewModel.UndoCount) or nameof(PaperCraftViewModel.UndoButtonText))
        {
            OnPropertyChanged(nameof(CanUndoPaper));
            OnPropertyChanged(nameof(UndoButtonText));
        }
        else if (e.PropertyName is nameof(PaperCraftViewModel.MainTitle) or nameof(PaperCraftViewModel.SummaryBadgeText))
        {
            OnPropertyChanged(nameof(PaperSummaryPill));
        }
    }

    public static string FormatDuration(long ms)
    {
        if (ms < 1000) return $"{ms}ms";
        if (ms < 60_000) return $"{ms / 1000.0:0.0}s";
        var mins = ms / 60_000;
        var secs = (ms % 60_000) / 1000.0;
        return $"{mins}m{secs:0}s";
    }

    public void Dispose()
    {
        _paperVm.PropertyChanged -= OnPaperVmPropertyChanged;
        StopElapsedTimer();
        CancelRun();
        _runCts?.Dispose();
    }
}
