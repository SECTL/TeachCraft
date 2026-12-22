using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Persistence;
using TeachCraft.Shared;

namespace Homework.App.Agent;

public sealed record MasterAgentQuickPrompt(string Title, string Prompt);

public sealed record MasterAgentActionChipViewModel(
    string ToolName,
    string Title,
    string Detail,
    IBrush BgBrush,
    IBrush BorderBrush,
    IBrush FgBrush,
    Guid? PageId = null,
    bool IsUndoable = false)
{
    public bool HasPageId => PageId.HasValue;

    public static MasterAgentActionChipViewModel FromBadge(MasterAgentActionBadge badge)
    {
        var (bg, border, fg) = badge.Tone switch
        {
            "success" => (ExternalAgentWorkerBadge.SuccessBg, ExternalAgentWorkerBadge.SuccessBorder, ExternalAgentWorkerBadge.SuccessFg),
            "warning" => (ExternalAgentWorkerBadge.WarningBg, ExternalAgentWorkerBadge.WarningBorder, ExternalAgentWorkerBadge.WarningFg),
            "error" => (ExternalAgentWorkerBadge.ErrorBg, ExternalAgentWorkerBadge.ErrorBorder, ExternalAgentWorkerBadge.ErrorFg),
            _ => (ExternalAgentWorkerBadge.NeutralBg, ExternalAgentWorkerBadge.NeutralBorder, ExternalAgentWorkerBadge.NeutralFg),
        };
        return new MasterAgentActionChipViewModel(
            badge.ToolName,
            badge.Title,
            badge.Detail,
            bg,
            border,
            fg,
            badge.PageId,
            badge.IsUndoable);
    }
}

public sealed record MasterAgentTraceRowViewModel(
    string TimeLabel,
    string ToolName,
    string Title,
    string Detail,
    IBrush BgBrush,
    IBrush FgBrush,
    Guid? PageId = null)
{
    public bool HasPageId => PageId.HasValue;
}

public sealed partial class MasterAgentThinkingStepViewModel : ObservableObject
{
    private static readonly IBrush ReasoningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush ReasoningFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush RunningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF3E6"));
    private static readonly IBrush RunningFg = new ImmutableSolidColorBrush(Color.Parse("#9A6118"));
    private static readonly IBrush RunningBorder = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush RunningCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFDF9"));
    private static readonly IBrush SuccessCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush SuccessCardBorder = new ImmutableSolidColorBrush(Color.Parse("#C6D7BD"));
    private static readonly IBrush PendingBg = new ImmutableSolidColorBrush(Color.Parse("#F7F0DF"));
    private static readonly IBrush PendingFg = new ImmutableSolidColorBrush(Color.Parse("#8A611C"));
    private static readonly IBrush PendingBorder = new ImmutableSolidColorBrush(Color.Parse("#DFC89A"));
    private static readonly IBrush PendingCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFDF6"));
    private static readonly IBrush ErrorCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFF8F7"));
    private static readonly IBrush NeutralCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush NeutralCardBorder = new ImmutableSolidColorBrush(Color.Parse("#E2DDD0"));

    public MasterAgentThinkingStepViewModel(MasterAgentThinkingStep step)
    {
        StepId = string.IsNullOrWhiteSpace(step.StepId)
            ? $"step-{step.Round}-{step.Kind}"
            : step.StepId;
        Round = step.Round;
        Kind = step.Kind;
        ApplyStep(step);
    }

    public string StepId { get; }
    public int Round { get; private set; }
    public string Kind { get; private set; }
    public string RoundLabel => $"R{Round}";

    [ObservableProperty] private string _status = "done";
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _content = string.Empty;
    [ObservableProperty] private string _timeLabel = string.Empty;
    [ObservableProperty] private long _durationMs;
    [ObservableProperty] private string? _toolName;
    [ObservableProperty] private string? _toolArgumentsJson;
    [ObservableProperty] private string? _toolResultJson;
    [ObservableProperty] private bool _success = true;
    [ObservableProperty] private string _tone = "neutral";
    [ObservableProperty] private Guid? _pageId;
    [ObservableProperty] private bool _isBodyExpanded = true;
    [ObservableProperty] private bool _isIoExpanded;

    public ObservableCollection<ExternalAgentWorkerBadge> Workers { get; } = [];

    public bool IsReasoning => string.Equals(Kind, "reasoning", StringComparison.Ordinal);
    public bool IsTool => !IsReasoning;
    public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);
    public bool IsDone => string.Equals(Status, "done", StringComparison.Ordinal);
    public bool IsError => string.Equals(Status, "error", StringComparison.Ordinal)
                           || string.Equals(Kind, "tool-error", StringComparison.Ordinal);
    public bool IsPending => string.Equals(Status, "pending", StringComparison.Ordinal);
    public bool IsCompletedNonRunning => !IsRunning;

    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool ShowBody => HasContent && IsBodyExpanded;
    public string BodyToggleText => IsBodyExpanded ? "收起 ▴" : "展开 ▾";

    public string DurationText => DurationMs > 0
        ? MasterAgentViewModel.FormatDuration(DurationMs)
        : (IsRunning ? "执行中" : string.Empty);
    public bool HasDuration => DurationMs > 0 || IsRunning;

    public bool HasToolName => !string.IsNullOrWhiteSpace(ToolName);
    public bool HasArguments => !string.IsNullOrWhiteSpace(ToolArgumentsJson);
    public bool HasResult => !string.IsNullOrWhiteSpace(ToolResultJson);
    public bool HasIoDetails => HasArguments || HasResult;
    public bool ShowIoPanel => HasIoDetails && IsIoExpanded;
    public string IoToggleText => IsIoExpanded ? "收起入参/回执 ▴" : "入参/回执 ▾";
    public bool HasPageId => PageId.HasValue;
    public bool HasWorkers => Workers.Count > 0;

    public string KindBadgeText => Kind switch
    {
        "reasoning" => IsRunning ? "思考中" : "深度思考",
        "tool-plan" => "规划调度",
        "tool-error" => "执行异常",
        _ => IsRunning ? "调用中" : IsError ? "执行异常" : IsPending ? "待确认" : "工具调用",
    };

    public string StatusGlyph => IsError ? "✕" : IsPending ? "⏸" : IsRunning ? "…" : "✓";

    public IBrush BadgeBg
    {
        get
        {
            if (IsReasoning) return ReasoningBg;
            if (IsRunning) return RunningBg;
            if (IsError) return ExternalAgentWorkerBadge.ErrorBg;
            if (IsPending) return PendingBg;
            return Tone == "success" ? ExternalAgentWorkerBadge.SuccessBg : ExternalAgentWorkerBadge.NeutralBg;
        }
    }

    public IBrush BadgeFg
    {
        get
        {
            if (IsReasoning) return ReasoningFg;
            if (IsRunning) return RunningFg;
            if (IsError) return ExternalAgentWorkerBadge.ErrorFg;
            if (IsPending) return PendingFg;
            return Tone == "success" ? ExternalAgentWorkerBadge.SuccessFg : ExternalAgentWorkerBadge.NeutralFg;
        }
    }

    public IBrush ToolCardBg
    {
        get
        {
            if (IsRunning) return RunningCardBg;
            if (IsError) return ErrorCardBg;
            if (IsPending) return PendingCardBg;
            return Tone == "success" ? SuccessCardBg : NeutralCardBg;
        }
    }

    public IBrush ToolCardBorder
    {
        get
        {
            if (IsRunning) return RunningBorder;
            if (IsError) return ExternalAgentWorkerBadge.ErrorBorder;
            if (IsPending) return PendingBorder;
            return Tone == "success" ? SuccessCardBorder : NeutralCardBorder;
        }
    }

    public IBrush StatusBg => BadgeBg;
    public IBrush StatusFg => BadgeFg;

    partial void OnIsBodyExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowBody));
        OnPropertyChanged(nameof(BodyToggleText));
    }

    partial void OnIsIoExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowIoPanel));
        OnPropertyChanged(nameof(IoToggleText));
    }

    public void ToggleBodyExpanded() => IsBodyExpanded = !IsBodyExpanded;
    public void ToggleIoExpanded() => IsIoExpanded = !IsIoExpanded;

    public void ApplyStep(MasterAgentThinkingStep step)
    {
        Round = step.Round;
        Kind = step.Kind;
        Status = string.IsNullOrWhiteSpace(step.Status)
            ? (string.Equals(step.Kind, "tool-error", StringComparison.Ordinal) ? "error" : "done")
            : step.Status;
        Title = step.Title;
        Content = step.Content;
        TimeLabel = step.TimeLabel;
        DurationMs = step.DurationMs;
        ToolName = step.ToolName;
        ToolArgumentsJson = step.ToolArgumentsJson;
        ToolResultJson = step.ToolResultJson;
        Success = step.Success;
        Tone = string.IsNullOrWhiteSpace(step.Tone) ? "neutral" : step.Tone;
        PageId = step.PageId;
        if (IsReasoning && IsRunning)
            IsBodyExpanded = true;

        Workers.Clear();
        if (step.ParallelWorkers is { Count: > 0 } workers)
        {
            foreach (var w in workers)
                Workers.Add(ExternalAgentWorkerBadge.FromWorker(w));
        }

        OnPropertyChanged(nameof(RoundLabel));
        OnPropertyChanged(nameof(IsReasoning));
        OnPropertyChanged(nameof(IsTool));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsCompletedNonRunning));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(ShowBody));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(HasToolName));
        OnPropertyChanged(nameof(HasArguments));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasIoDetails));
        OnPropertyChanged(nameof(ShowIoPanel));
        OnPropertyChanged(nameof(HasPageId));
        OnPropertyChanged(nameof(HasWorkers));
        OnPropertyChanged(nameof(KindBadgeText));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(BadgeBg));
        OnPropertyChanged(nameof(BadgeFg));
        OnPropertyChanged(nameof(ToolCardBg));
        OnPropertyChanged(nameof(ToolCardBorder));
        OnPropertyChanged(nameof(StatusBg));
        OnPropertyChanged(nameof(StatusFg));
    }

    public static MasterAgentThinkingStepViewModel FromStep(MasterAgentThinkingStep step) => new(step);
}

public sealed partial class MasterAgentTurnViewModel : ObservableObject
{
    private static readonly IBrush UserBg = new ImmutableSolidColorBrush(Color.Parse("#FFF9F2"));
    private static readonly IBrush UserBorder = new ImmutableSolidColorBrush(Color.Parse("#E8CFC0"));
    private static readonly IBrush AssistantBg = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush AssistantBorder = new ImmutableSolidColorBrush(Color.Parse("#DFDBD0"));
    private static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#FDF1EE"));
    private static readonly IBrush ErrorBorder = new ImmutableSolidColorBrush(Color.Parse("#E7B5AE"));
    private static readonly IBrush RoleUserFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush RoleAssistantFg = new ImmutableSolidColorBrush(Color.Parse("#141413"));
    private static readonly IBrush RoleErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public MasterAgentTurnViewModel(
        string role,
        string timestamp,
        string text,
        IReadOnlyList<MasterAgentActionBadge>? actions = null,
        MasterAgentPendingApproval? pendingApproval = null,
        bool canUndoAfterTurn = false,
        IReadOnlyList<MasterAgentThinkingStep>? thinkingSteps = null,
        long totalDurationMs = 0,
        long totalReasoningMs = 0,
        int totalRounds = 0,
        string? modelName = null,
        bool isThinkingExpanded = false)
    {
        Role = role;
        Timestamp = timestamp;
        _text = text;
        _pendingApproval = pendingApproval;
        _canUndoAfterTurn = canUndoAfterTurn;
        _isThinkingExpanded = isThinkingExpanded;
        TotalDurationMs = totalDurationMs;
        TotalReasoningMs = totalReasoningMs;
        TotalRounds = totalRounds;
        ModelName = string.IsNullOrWhiteSpace(modelName) ? null : modelName.Trim();

        if (actions is not null)
        {
            foreach (var action in actions)
                Actions.Add(MasterAgentActionChipViewModel.FromBadge(action));
        }

        if (thinkingSteps is not null)
        {
            foreach (var step in thinkingSteps)
                ThinkingSteps.Add(MasterAgentThinkingStepViewModel.FromStep(step));
        }

        WorkSummaryText = BuildWorkSummaryText();
    }

    public string Role { get; }
    public string Timestamp { get; }
    public long TotalDurationMs { get; }
    public long TotalReasoningMs { get; }
    public int TotalRounds { get; }
    public string? ModelName { get; }
    public bool HasModelName => !string.IsNullOrWhiteSpace(ModelName);
    public string WorkSummaryText { get; }
    public bool RenderAsMarkdown => !string.Equals(Role, "user", StringComparison.Ordinal);

    public string RoleLabel => Role switch
    {
        "user" => "老师",
        "error" => "提示",
        _ => "总控 Agent",
    };

    public IBrush CardBackground => Role switch
    {
        "user" => UserBg,
        "error" => ErrorBg,
        _ => AssistantBg,
    };

    public IBrush CardBorder => Role switch
    {
        "user" => UserBorder,
        "error" => ErrorBorder,
        _ => AssistantBorder,
    };

    public IBrush RoleForeground => Role switch
    {
        "user" => RoleUserFg,
        "error" => RoleErrorFg,
        _ => RoleAssistantFg,
    };

    [ObservableProperty] private string _text;
    [ObservableProperty] private MasterAgentPendingApproval? _pendingApproval;
    [ObservableProperty] private bool _canUndoAfterTurn;
    [ObservableProperty] private bool _isThinkingExpanded;

    public ObservableCollection<MasterAgentActionChipViewModel> Actions { get; } = [];
    public ObservableCollection<MasterAgentThinkingStepViewModel> ThinkingSteps { get; } = [];
    public bool HasActions => Actions.Count > 0;
    public bool HasThinking => ThinkingSteps.Count > 0;
    public bool ShowThinkingPanel => HasThinking && IsThinkingExpanded;
    public string ThinkingToggleLabel => IsThinkingExpanded
        ? $"{WorkSummaryText}  收起"
        : $"{WorkSummaryText}  展开详情";
    public string ThinkingToggleText => IsThinkingExpanded
        ? $"{WorkSummaryText}  收起 ▴"
        : $"{WorkSummaryText}  展开详情 ▾";
    public bool HasPendingApproval => PendingApproval is not null;

    partial void OnPendingApprovalChanged(MasterAgentPendingApproval? value) =>
        OnPropertyChanged(nameof(HasPendingApproval));

    partial void OnIsThinkingExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowThinkingPanel));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
        OnPropertyChanged(nameof(ThinkingToggleText));
    }

    public void ToggleThinkingExpanded() => IsThinkingExpanded = !IsThinkingExpanded;

    public void ResolveApproval() => PendingApproval = null;

    private string BuildWorkSummaryText()
    {
        if (ThinkingSteps.Count == 0)
            return string.Empty;

        var parts = new List<string>(5);
        var reasoningCount = ThinkingSteps.Count(s => s.IsReasoning);
        var reasoningMs = TotalReasoningMs > 0
            ? TotalReasoningMs
            : ThinkingSteps.Where(s => s.IsReasoning).Sum(s => s.DurationMs);
        if (reasoningMs > 0)
            parts.Add($"思考 {MasterAgentViewModel.FormatDuration(reasoningMs)}");
        else if (reasoningCount > 0)
            parts.Add($"思考 {reasoningCount} 段");

        var rounds = TotalRounds > 0 ? TotalRounds : ThinkingSteps.Max(s => s.Round);
        if (rounds > 1)
            parts.Add($"{rounds} 轮");

        var toolCount = ThinkingSteps.Count(s => s.IsTool);
        if (toolCount > 0)
            parts.Add($"{toolCount} 个工具");

        var errorCount = ThinkingSteps.Count(s => s.IsTool && s.IsError);
        if (errorCount > 0)
            parts.Add($"{errorCount} 异常");

        var totalMs = TotalDurationMs > 0 ? TotalDurationMs : ThinkingSteps.Sum(s => s.DurationMs);
        if (totalMs > 0)
            parts.Add($"耗时 {MasterAgentViewModel.FormatDuration(totalMs)}");

        return parts.Count > 0 ? string.Join(" · ", parts) : $"{ThinkingSteps.Count} 步详情";
    }
}

/// <summary>
/// 「辑册」软件内批改/匹配总控 Agent 对话窗口的状态机。
/// 支持自由度极高的自然语言指令：查询现状、改答案/分值、调整并行/双遍等系统设置、
/// 附带自定义细则按批/按题并发重批、人工改判、重匹配及整步撤销。
/// </summary>
public sealed partial class MasterAgentViewModel : ObservableObject, IDisposable
{
    private readonly BatchWorkspaceViewModel _workspace;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly IGradingTemplateStore _templateStore;
    private readonly Action _reloadGradingOptions;
    private readonly Action? _onOpenAiSettings;
    private readonly MasterAgentToolExecutor _executor;
    private readonly MasterAgentOrchestrator _orchestrator;
    private readonly List<MasterAgentChatMessage> _history = [];
    private readonly Stopwatch _liveStopwatch = new();
    private DispatcherTimer? _liveClockTimer;
    private CancellationTokenSource? _activeCts;
    private int _liveCleanupVersion;

    public MasterAgentViewModel(
        BatchWorkspaceViewModel workspace,
        IHomeworkGradingSettingsStore settingsStore,
        IGradingTemplateStore templateStore,
        Func<HomeworkGradingSettings, IMasterAgentLlmClient> createAgentClient,
        Func<HomeworkGradingSettings, IGradingEngine> createGradingEngine,
        Func<HomeworkGradingSettings, IRosterMatchReader> createRosterReader,
        Action reloadGradingOptions,
        Action? onOpenAiSettings = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _templateStore = templateStore ?? throw new ArgumentNullException(nameof(templateStore));
        ArgumentNullException.ThrowIfNull(createAgentClient);
        ArgumentNullException.ThrowIfNull(createGradingEngine);
        ArgumentNullException.ThrowIfNull(createRosterReader);
        _reloadGradingOptions = reloadGradingOptions ?? throw new ArgumentNullException(nameof(reloadGradingOptions));
        _onOpenAiSettings = onOpenAiSettings;

        _executor = new MasterAgentToolExecutor(
            _workspace,
            _settingsStore,
            _templateStore,
            createGradingEngine,
            createRosterReader,
            _reloadGradingOptions);

        _orchestrator = new MasterAgentOrchestrator(
            _workspace,
            _settingsStore,
            createAgentClient,
            _executor);

        QuickPrompts =
        [
            new("统计待审与错题", "帮我统计当前批次的匹配情况、各题正确率和所有待人工审查题目，告诉我哪些地方需要优先核对。"),
            new("排查并补批超时题", "请先调用诊断工具查看本次批改里哪些题因请求超时或接口报错失败、详细原因是什么，然后帮我优化超时上限和并发/分批参数，并只补批这些超时或报错的题目。"),
            new("改答案并重批", "请先看下当前布置作业各题答案，然后把第 2 题标准答案改为「」，并按新答案只重批之前判错和待人工复核的页。"),
            new("按新要求放宽重批", "第  题允许等价写法，请补充评分要求后重新并发批改之前没给全对的作业。"),
            new("调高并行度与双遍", "请把系统设置里的最高并行度调到 16 并开启双遍一致复核，然后说明当前设置生效情况。"),
            new("重匹配与清理整理", "检查未匹配和待确认建议页；合适的话先清理空白页或顺延正反面，再对仍未匹配的页重跑一次姓名匹配。"),
        ];

        Messages.Add(new MasterAgentTurnViewModel(
            "assistant",
            DateTimeOffset.Now.ToString("HH:mm:ss"),
            "你好！我是辑册总控 Agent，可以直接帮你查看统计、修改已布置作业的答案与分值、调整并行/双遍等批改设置、按新细则并发重批或重匹配，也可以随时定位到任意一页（所有批次改动支持一键撤销）。请直接告诉我想改哪里、想怎么重批。"));

        RefreshHeaderState();
    }

    public IReadOnlyList<MasterAgentQuickPrompt> QuickPrompts { get; }
    public ObservableCollection<MasterAgentTurnViewModel> Messages { get; } = [];
    public ObservableCollection<ExternalAgentWorkerBadge> LiveWorkers { get; } = [];
    public ObservableCollection<MasterAgentTraceRowViewModel> TraceEntries { get; } = [];
    public ObservableCollection<MasterAgentThinkingStepViewModel> LiveThinkingSteps { get; } = [];

    [ObservableProperty] private string _inputText = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _phaseText = string.Empty;
    [ObservableProperty] private string _liveElapsedText = "0.0s";
    [ObservableProperty] private string _liveStatsText = string.Empty;
    [ObservableProperty] private bool _requireConfirmBeforeMutation;
    [ObservableProperty] private bool _isTraceExpanded;
    [ObservableProperty] private string _headerSubtitle = string.Empty;
    [ObservableProperty] private string _settingsBadgeText = string.Empty;
    [ObservableProperty] private bool _isAiConfigured;
    [ObservableProperty] private bool _canUndoWorkspace;
    [ObservableProperty] private string _undoButtonText = "撤销";

    public bool HasLiveWorkers => LiveWorkers.Count > 0;
    public bool HasLiveThinkingSteps => LiveThinkingSteps.Count > 0;
    public bool HasTraceEntries => TraceEntries.Count > 0;
    public bool ShowTracePanel => HasTraceEntries && IsTraceExpanded;
    public string TraceToggleText => IsTraceExpanded
        ? $"收起调用轨迹 · {TraceEntries.Count} 项 ▴"
        : $"展开调用轨迹 · {TraceEntries.Count} 项 ▾";
    public bool CanSend => !IsBusy && !string.IsNullOrWhiteSpace(InputText);
    public string ModeHintText => RequireConfirmBeforeMutation
        ? "写前确认模式\n写入前点击批准"
        : "高自由度直改\n所有变更支持撤销";

    partial void OnInputTextChanged(string value) => OnPropertyChanged(nameof(CanSend));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSend));
    partial void OnIsTraceExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTracePanel));
        OnPropertyChanged(nameof(TraceToggleText));
    }

    partial void OnRequireConfirmBeforeMutationChanged(bool value) =>
        OnPropertyChanged(nameof(ModeHintText));

    public void RefreshHeaderState()
    {
        var b = _workspace.Batch;
        var tpl = _workspace.SelectedGradingTemplate;
        var settings = _settingsStore.Load().Normalized();

        HeaderSubtitle = $"{b.Name} · {b.Pages.Count} 页 · 作业：{(tpl?.Name ?? "未布置")}";
        var modelText = string.IsNullOrWhiteSpace(settings.Model) ? "未配模型" : settings.Model;
        SettingsBadgeText = $"{modelText} · 超时 {settings.TimeoutSeconds}s · 并行 {settings.MaxParallelism} · 双遍{(settings.DoublePass ? "开" : "关")}";
        IsAiConfigured = (settings.Enabled || settings.AiMatchingEnabled)
                         && !string.IsNullOrWhiteSpace(settings.BaseUrl)
                         && !string.IsNullOrWhiteSpace(settings.Model)
                         && !string.IsNullOrWhiteSpace(settings.ApiKey);
        CanUndoWorkspace = _workspace.CanUndo;
        UndoButtonText = _workspace.CanUndo && !string.IsNullOrEmpty(_workspace.UndoLabel)
            ? $"撤销：{_workspace.UndoLabel}"
            : "撤销上步";
    }

    public void ApplyQuickPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        InputText = prompt;
    }

    public void InjectCurrentPageContext()
    {
        var sel = _workspace.SelectedPage;
        if (sel is null)
        {
            _workspace.SetStatus("当前还没有选中具体作业页。");
            return;
        }
        var q = string.IsNullOrWhiteSpace(_workspace.SelectedGradingQuestionId)
            ? string.Empty
            : $"，当前选中题号 {_workspace.SelectedGradingQuestionId}";
        var snippet = $"[定位页：{sel.Label}（{sel.StatusText}，pageId={sel.Id}{q}）] ";
        InputText = string.IsNullOrWhiteSpace(InputText) ? snippet : $"{snippet}{InputText}";
    }

    public void ToggleTraceExpanded() => IsTraceExpanded = !IsTraceExpanded;

    public void JumpToPage(Guid? pageId)
    {
        if (pageId is { } pid)
            _workspace.FocusPageAndQuestion(pid);
    }

    public void OpenAiSettings() => _onOpenAiSettings?.Invoke();

    public void UndoLastWorkspaceAction()
    {
        if (!_workspace.CanUndo) return;
        var undoneLabel = _workspace.UndoLabel ?? "上一步变更";
        _workspace.Undo();
        RefreshHeaderState();
        Messages.Add(new MasterAgentTurnViewModel(
            "assistant",
            DateTimeOffset.Now.ToString("HH:mm:ss"),
            $"已撤销「{undoneLabel}」，工作区和画布已回退到变更前状态。"));
    }

    public void ClearConversation()
    {
        if (IsBusy) CancelCurrentRun();
        _history.Clear();
        Messages.Clear();
        LiveWorkers.Clear();
        LiveThinkingSteps.Clear();
        TraceEntries.Clear();
        OnPropertyChanged(nameof(HasLiveWorkers));
        OnPropertyChanged(nameof(HasLiveThinkingSteps));
        OnPropertyChanged(nameof(HasTraceEntries));
        OnPropertyChanged(nameof(ShowTracePanel));
        OnPropertyChanged(nameof(TraceToggleText));
        Messages.Add(new MasterAgentTurnViewModel(
            "assistant",
            DateTimeOffset.Now.ToString("HH:mm:ss"),
            "对话已清空，你可以随时下达新指令。"));
        RefreshHeaderState();
    }

    public void CancelCurrentRun()
    {
        _activeCts?.Cancel();
    }

    public async Task SubmitOrPrefillAsync(string prompt)
    {
        var trimmed = (prompt ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        if (IsBusy)
        {
            InputText = trimmed;
            return;
        }
        await SendAsync(trimmed).ConfigureAwait(false);
    }

    public async Task SendAsync(string? overridePrompt = null)
    {
        var prompt = (overridePrompt ?? InputText).Trim();
        if (IsBusy || string.IsNullOrEmpty(prompt)) return;

        InputText = string.Empty;
        Messages.Add(new MasterAgentTurnViewModel(
            "user",
            DateTimeOffset.Now.ToString("HH:mm:ss"),
            prompt));
        _history.Add(new MasterAgentChatMessage("user", prompt));

        await RunOrchestratorAsync(pendingApproval: null).ConfigureAwait(false);
    }

    public async Task ApprovePendingAsync(MasterAgentTurnViewModel turn)
    {
        if (IsBusy || turn.PendingApproval is not { } pending) return;
        turn.ResolveApproval();
        await RunOrchestratorAsync(pending).ConfigureAwait(false);
    }

    public void RejectPending(MasterAgentTurnViewModel turn)
    {
        if (turn.PendingApproval is not { } pending) return;
        turn.ResolveApproval();
        foreach (var call in pending.Calls)
        {
            _history.Add(new MasterAgentChatMessage(
                Role: "tool",
                Content: "{\"cancelled\":true,\"message\":\"老师取消了该操作\"}",
                ToolCallId: call.CallId,
                Name: call.Name));
        }
        Messages.Add(new MasterAgentTurnViewModel(
            "assistant",
            DateTimeOffset.Now.ToString("HH:mm:ss"),
            "已取消待确认修改；请告诉我你要调整的方向。"));
    }

    private async Task RunOrchestratorAsync(MasterAgentPendingApproval? pendingApproval)
    {
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _activeCts = cts;

        await RunOnUiAsync(() =>
        {
            _liveCleanupVersion++;
            IsBusy = true;
            PhaseText = pendingApproval is null ? "正在规划并调取实时批次状态…" : "正在执行已确认的变更…";
            LiveWorkers.Clear();
            LiveThinkingSteps.Clear();
            StartLiveClock();
            OnPropertyChanged(nameof(HasLiveWorkers));
            OnPropertyChanged(nameof(HasLiveThinkingSteps));
        }).ConfigureAwait(false);

        try
        {
            void OnPhase(string text) => RunOnUiPost(() =>
            {
                PhaseText = text;
                RefreshLiveStats();
            });
            void OnThinking(MasterAgentThinkingStep step) => RunOnUiPost(() => UpsertLiveThinkingStep(step));
            void OnBadge(MasterAgentActionBadge badge) => RunOnUiPost(() =>
            {
                var chip = MasterAgentActionChipViewModel.FromBadge(badge);
                TraceEntries.Insert(0, new MasterAgentTraceRowViewModel(
                    DateTimeOffset.Now.ToString("HH:mm:ss"),
                    badge.ToolName,
                    badge.Title,
                    badge.Detail,
                    chip.BgBrush,
                    chip.FgBrush,
                    badge.PageId));
                if (TraceEntries.Count > 24) TraceEntries.RemoveAt(TraceEntries.Count - 1);
                OnPropertyChanged(nameof(HasTraceEntries));
                OnPropertyChanged(nameof(ShowTracePanel));
                OnPropertyChanged(nameof(TraceToggleText));
                RefreshHeaderState();
            });
            void OnWorkers(IReadOnlyList<ExternalSubagentWorker> workers) => RunOnUiPost(() =>
            {
                LiveWorkers.Clear();
                foreach (var w in workers)
                    LiveWorkers.Add(ExternalAgentWorkerBadge.FromWorker(w));
                OnPropertyChanged(nameof(HasLiveWorkers));
            });

            var result = pendingApproval is null
                ? await _orchestrator.RunTurnAsync(
                    _history, RequireConfirmBeforeMutation, OnPhase, OnBadge, OnWorkers, cts.Token, OnThinking).ConfigureAwait(false)
                : await _orchestrator.ResumeApprovedToolsAsync(
                    _history, pendingApproval, RequireConfirmBeforeMutation, OnPhase, OnBadge, OnWorkers, cts.Token, OnThinking).ConfigureAwait(false);

            await RunOnUiAsync(() =>
            {
                Messages.Add(new MasterAgentTurnViewModel(
                    "assistant",
                    DateTimeOffset.Now.ToString("HH:mm:ss"),
                    result.AssistantText ?? "已完成处理。",
                    result.Actions,
                    result.PendingApproval,
                    canUndoAfterTurn: result.HasUndoableMutation && _workspace.CanUndo,
                    thinkingSteps: result.ThinkingSteps,
                    totalDurationMs: result.TotalDurationMs,
                    totalReasoningMs: result.TotalReasoningMs,
                    totalRounds: result.TotalRounds,
                    modelName: result.ModelName));
                RefreshHeaderState();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await RunOnUiAsync(() =>
            {
                Messages.Add(new MasterAgentTurnViewModel(
                    "assistant",
                    DateTimeOffset.Now.ToString("HH:mm:ss"),
                    "已停止本轮总控 Agent 执行。"));
            }).ConfigureAwait(false);
        }
        catch (HomeworkException ex)
        {
            await RunOnUiAsync(() =>
            {
                Messages.Add(new MasterAgentTurnViewModel(
                    "error",
                    DateTimeOffset.Now.ToString("HH:mm:ss"),
                    ex.UserFacingMessage));
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                Messages.Add(new MasterAgentTurnViewModel(
                    "error",
                    DateTimeOffset.Now.ToString("HH:mm:ss"),
                    ErrorText.Describe(ex, "总控 Agent")));
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                StopLiveClock();
                IsBusy = false;
                RefreshHeaderState();

                if (Application.Current is null || !Dispatcher.UIThread.CheckAccess() || MotionPreference.ReduceMotion)
                {
                    ClearLiveBuffers();
                    return;
                }

                var clearVersion = ++_liveCleanupVersion;
                _ = DispatcherTimer.RunOnce(() =>
                {
                    if (_liveCleanupVersion == clearVersion && !IsBusy)
                        ClearLiveBuffers();
                }, TimeSpan.FromMilliseconds(290));
            }).ConfigureAwait(false);
        }
    }

    private void ClearLiveBuffers()
    {
        PhaseText = string.Empty;
        LiveElapsedText = "0.0s";
        LiveStatsText = string.Empty;
        LiveWorkers.Clear();
        LiveThinkingSteps.Clear();
        OnPropertyChanged(nameof(HasLiveWorkers));
        OnPropertyChanged(nameof(HasLiveThinkingSteps));
    }

    internal static string FormatDuration(long durationMs)
    {
        if (durationMs <= 0) return string.Empty;
        if (durationMs < 1000) return $"{durationMs} ms";
        if (durationMs < 60_000) return $"{durationMs / 1000.0:0.0}s";
        var mins = durationMs / 60_000;
        var secs = (durationMs % 60_000) / 1000.0;
        return $"{mins}m {secs:0.0}s";
    }

    private void StartLiveClock()
    {
        _liveStopwatch.Restart();
        LiveElapsedText = "0.0s";
        LiveStatsText = "准备中";
        if (Application.Current is null || !Dispatcher.UIThread.CheckAccess())
            return;

        _liveClockTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(200),
            DispatcherPriority.Background,
            (_, _) => RefreshLiveStats());
        _liveClockTimer.Start();
    }

    private void StopLiveClock()
    {
        _liveClockTimer?.Stop();
        _liveStopwatch.Stop();
    }

    private void RefreshLiveStats()
    {
        var secs = _liveStopwatch.Elapsed.TotalSeconds;
        LiveElapsedText = $"{secs:0.0}s";

        var activeSteps = LiveThinkingSteps;
        var rounds = activeSteps.Count > 0 ? activeSteps.Max(s => s.Round) : 0;
        var thoughts = activeSteps.Count(s => s.IsReasoning);
        var tools = activeSteps.Count(s => s.IsTool);
        var running = activeSteps.Count(s => s.IsRunning);

        var parts = new List<string>(4);
        if (rounds > 0) parts.Add($"R{rounds}");
        if (thoughts > 0) parts.Add($"{thoughts} 段思考");
        if (tools > 0) parts.Add(running > 0 ? $"{tools} 工具({running} 运行中)" : $"{tools} 工具");
        LiveStatsText = parts.Count > 0 ? string.Join(" · ", parts) : "等待模型响应";
    }

    private void UpsertLiveThinkingStep(MasterAgentThinkingStep step)
    {
        if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(step.StepId))
            {
                for (var i = LiveThinkingSteps.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(LiveThinkingSteps[i].StepId, step.StepId, StringComparison.Ordinal))
                        LiveThinkingSteps.RemoveAt(i);
                }
            }
            OnPropertyChanged(nameof(HasLiveThinkingSteps));
            RefreshLiveStats();
            return;
        }

        // 进入下一轮思考时，自动收起上一轮已完成的推理正文，把动态焦点留给当前轮次。
        if (step.Round > 1
            && string.Equals(step.Kind, "reasoning", StringComparison.Ordinal)
            && string.Equals(step.Status, "running", StringComparison.Ordinal))
        {
            foreach (var prev in LiveThinkingSteps)
            {
                if (prev.IsReasoning && !prev.IsRunning && prev.Round < step.Round)
                    prev.IsBodyExpanded = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(step.StepId))
        {
            var existing = LiveThinkingSteps.FirstOrDefault(
                x => string.Equals(x.StepId, step.StepId, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.ApplyStep(step);
                OnPropertyChanged(nameof(HasLiveThinkingSteps));
                RefreshLiveStats();
                return;
            }
        }

        LiveThinkingSteps.Add(MasterAgentThinkingStepViewModel.FromStep(step));
        OnPropertyChanged(nameof(HasLiveThinkingSteps));
        RefreshLiveStats();
    }

    public void SeedDemoConversation(bool expandDetails = false)
    {
        Messages.Clear();
        TraceEntries.Clear();
        LiveWorkers.Clear();
        LiveThinkingSteps.Clear();

        var firstPage = _workspace.Batch.Pages.FirstOrDefault();
        var secondPage = _workspace.Batch.Pages.Skip(1).FirstOrDefault() ?? firstPage;
        IsAiConfigured = true;
        SettingsBadgeText = "vision-grading · 并行 16 · 双遍开";

        Messages.Add(new MasterAgentTurnViewModel(
            "user",
            "15:02:11",
            "第 2 题标准答案其实应为 B，同时把第 2 题此前判错和待复核的同学按「写等价字母或小数也判对」再高并发重批一遍，并把并行度调成 16、开启双遍一致复核。"));

        var actions = new List<MasterAgentActionBadge>
        {
            new("get_workspace_overview", "读取批次概览", "批次1 · 4 页 · 作业「物理周测」", "neutral"),
            new("update_grading_settings", "更新系统设置", "并行=16 · 双遍=开", "success"),
            new("update_template_questions", "更新作业「物理周测」", "2→「B」(4分)", "success"),
            new("regrade_targets", "并发重批完成（2 题）", "全对 2 · 待审 0", "success", secondPage?.Id, IsUndoable: true),
        };

        var workerBadges = new List<ExternalSubagentWorker>
        {
            new("W1", "苏晚晴 · Q2", "已改判全对 (B)", "done", firstPage?.Id),
            new("W2", "陈屿 · Q2", "双遍复核一致 (B)", "done", secondPage?.Id),
        };

        var demoThinking = new List<MasterAgentThinkingStep>
        {
            new(
                Round: 1,
                Kind: "reasoning",
                Title: "第 1 轮思考",
                Content: "老师希望完成三个连贯动作：\n- 把本次作业第 2 题答案改为 `B`；\n- 热调整运行参数为 **16 并发 + 双遍一致复核**；\n- 只针对此前判错或待复核的第 2 题，带着补充细则并发局部重批。\n\n先查实当前作业布置与批次状态，避免误覆盖手工改判。",
                TimeLabel: "15:02:12",
                StepId: "demo-r1-think",
                Status: "done",
                DurationMs: 1120),
            new(
                Round: 1,
                Kind: "tool",
                Title: "读取批次与作业概览",
                Content: "批次1 · 4 页 · 作业「物理周测」（第 2 题原答案 C）",
                TimeLabel: "15:02:13",
                StepId: "demo-r1-overview",
                Status: "done",
                DurationMs: 14,
                ToolName: "get_workspace_overview",
                ToolArgumentsJson: "{\n  \"includeQuestions\": true\n}",
                ToolResultJson: "{\n  \"batch\": \"批次1\",\n  \"pageCount\": 4,\n  \"template\": \"物理周测\",\n  \"question2Answer\": \"C\"\n}",
                Success: true,
                Tone: "neutral"),
            new(
                Round: 2,
                Kind: "tool",
                Title: "热更新批改参数",
                Content: "并行度 16 · 双遍复核 开",
                TimeLabel: "15:02:14",
                StepId: "demo-r2-settings",
                Status: "done",
                DurationMs: 18,
                ToolName: "update_grading_settings",
                ToolArgumentsJson: "{\n  \"maxParallelism\": 16,\n  \"doublePass\": true\n}",
                ToolResultJson: "{\n  \"saved\": true,\n  \"maxParallelism\": 16,\n  \"doublePass\": true\n}",
                Success: true,
                Tone: "success"),
            new(
                Round: 2,
                Kind: "tool",
                Title: "更新第 2 题标准答案",
                Content: "作业「物理周测」第 2 题答案 C → B（4 分）",
                TimeLabel: "15:02:14",
                StepId: "demo-r2-tpl",
                Status: "done",
                DurationMs: 16,
                ToolName: "update_template_questions",
                ToolArgumentsJson: "{\n  \"templateName\": \"物理周测\",\n  \"updates\": [\n    {\n      \"questionNumber\": \"2\",\n      \"standardAnswer\": \"B\",\n      \"maxScore\": 4\n    }\n  ]\n}",
                ToolResultJson: "{\n  \"updated\": [\"2\"],\n  \"standardAnswer\": \"B\",\n  \"maxScore\": 4\n}",
                Success: true,
                Tone: "success"),
            new(
                Round: 2,
                Kind: "tool",
                Title: "并发局部重批（2 题）",
                Content: "仅裁剪第 2 题作答区域双遍重批：全对 2 · 待审 0",
                TimeLabel: "15:02:17",
                StepId: "demo-r2-regrade",
                Status: "done",
                DurationMs: 1840,
                ToolName: "regrade_targets",
                ToolArgumentsJson: "{\n  \"scope\": \"incorrect_or_review\",\n  \"questionNumbers\": [\"2\"],\n  \"extraRubric\": \"写等价字母或小数也判对\"\n}",
                ToolResultJson: "{\n  \"regradedQuestions\": 2,\n  \"correct\": 2,\n  \"needsReview\": 0,\n  \"undoRecorded\": true\n}",
                Success: true,
                Tone: "success",
                PageId: secondPage?.Id,
                ParallelWorkers: workerBadges),
        };

        foreach (var b in actions.AsEnumerable().Reverse())
        {
            var chip = MasterAgentActionChipViewModel.FromBadge(b);
            TraceEntries.Add(new MasterAgentTraceRowViewModel(
                "15:02:14", b.ToolName, b.Title, b.Detail, chip.BgBrush, chip.FgBrush, b.PageId));
        }

        const string demoMarkdown = """
### 已按新细则完成调优与重批

1. **运行参数热更新**：最高并发调至 `16`，并开启 **双遍一致复核**；
2. **标准答案更新**：作业 `物理周测` 第 2 题标准答案已由 ~~C~~ 更新为 **`B`**（满分 4 分）；
3. **局部裁剪重批结果**（仅发送第 2 题作答区域，不传整页）：

| 学生 | 重批前判定 | 重批后判定 | 得分变化 |
| :--- | :---: | :---: | ---: |
| 苏晚晴 | 错判 | **全对** (`B`) | `0 → 4` |
| 陈屿 | 待人工复核 | **全对** (`B` · 双遍一致) | `0 → 4` |

> [!TIP]
> 本轮所有批改变更已原子记入撤销栈，可随时点击右上角 **撤销** 回退。
""";

        Messages.Add(new MasterAgentTurnViewModel(
            "assistant",
            "15:02:18",
            demoMarkdown,
            actions,
            canUndoAfterTurn: true,
            thinkingSteps: demoThinking,
            totalDurationMs: 3008,
            totalReasoningMs: 1120,
            totalRounds: 2,
            modelName: "vision-grading",
            isThinkingExpanded: expandDetails));

        OnPropertyChanged(nameof(HasLiveWorkers));
        OnPropertyChanged(nameof(HasLiveThinkingSteps));
        OnPropertyChanged(nameof(HasTraceEntries));
        OnPropertyChanged(nameof(ShowTracePanel));
        OnPropertyChanged(nameof(TraceToggleText));
    }

    /// <summary>演示思考与工具执行中的动态展开状态（供截图或预览使用）。</summary>
    public void SeedLiveThinkingDemo()
    {
        SeedDemoConversation(expandDetails: false);
        var firstPage = _workspace.Batch.Pages.FirstOrDefault();
        var secondPage = _workspace.Batch.Pages.Skip(1).FirstOrDefault() ?? firstPage;

        IsBusy = true;
        PhaseText = "第 2 轮 · 正在深度推理并调取局部重批结果…";
        LiveElapsedText = "1.8s";
        LiveStatsText = "R2 · 2 段思考 · 2 工具(1 运行中)";

        LiveThinkingSteps.Add(MasterAgentThinkingStepViewModel.FromStep(new MasterAgentThinkingStep(
            Round: 1,
            Kind: "reasoning",
            Title: "第 1 轮深度思考",
            Content: "先核对作业第 2 题标准答案与待复核页范围。",
            TimeLabel: "15:03:01",
            StepId: "live-demo-r1-think",
            Status: "done",
            DurationMs: 680)));
        LiveThinkingSteps[0].IsBodyExpanded = false;

        LiveThinkingSteps.Add(MasterAgentThinkingStepViewModel.FromStep(new MasterAgentThinkingStep(
            Round: 1,
            Kind: "tool",
            Title: "读取批次与作业概览",
            Content: "批次1 · 4 页 · 作业「物理周测」（第 2 题原答案 C）",
            TimeLabel: "15:03:02",
            StepId: "live-demo-r1-tool",
            Status: "done",
            DurationMs: 16,
            ToolName: "get_workspace_overview",
            Tone: "neutral")));

        LiveThinkingSteps.Add(MasterAgentThinkingStepViewModel.FromStep(new MasterAgentThinkingStep(
            Round: 2,
            Kind: "reasoning",
            Title: "第 2 轮模型推理",
            Content: "正在结合补充细则对比第 2 题错判与待人工复核作答截图，生成并发局部重批计划…",
            TimeLabel: "15:03:02",
            StepId: "live-demo-r2-think",
            Status: "running",
            DurationMs: 0)));

        var workers = new List<ExternalSubagentWorker>
        {
            new("W1", "苏晚晴 · Q2", "重批中…", "working", firstPage?.Id),
            new("W2", "陈屿 · Q2", "双遍复核完成 (B)", "done", secondPage?.Id),
        };
        LiveThinkingSteps.Add(MasterAgentThinkingStepViewModel.FromStep(new MasterAgentThinkingStep(
            Round: 2,
            Kind: "tool",
            Title: "并发局部重批（2 题）",
            Content: "正在执行高并发双遍局部重批…",
            TimeLabel: "15:03:03",
            StepId: "live-demo-r2-tool",
            Status: "running",
            ToolName: "regrade_targets",
            Tone: "warning",
            PageId: secondPage?.Id,
            ParallelWorkers: workers)));

        foreach (var w in workers)
            LiveWorkers.Add(ExternalAgentWorkerBadge.FromWorker(w));

        OnPropertyChanged(nameof(HasLiveWorkers));
        OnPropertyChanged(nameof(HasLiveThinkingSteps));
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static void RunOnUiPost(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        _liveCleanupVersion++;
        _liveClockTimer?.Stop();
        _liveClockTimer = null;
        _liveStopwatch.Stop();
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        _activeCts = null;
    }
}
