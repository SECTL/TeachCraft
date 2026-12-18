using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.App.Grading;
using Homework.Core.Grading;
using RetryBook.Core;
using TeachCraft.Shared;

namespace RetryBook.App.Agent;

public sealed record RetryBookStarterCard(string Tag, string Title, string Subtitle, string Prompt);

public sealed record RetryBookQuickPrompt(string Title, string Prompt);

public sealed record RetryBookActionChipViewModel(
    string ToolName,
    string Title,
    string Detail,
    IBrush BgBrush,
    IBrush BorderBrush,
    IBrush FgBrush,
    Guid? FocusItemId = null)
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
    private static readonly IBrush ErrorBorder = new ImmutableSolidColorBrush(Color.Parse("#E1B2A9"));
    private static readonly IBrush ErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    public bool HasFocusTarget => FocusItemId.HasValue;
    public string JumpHint => HasFocusTarget ? "定位到这条错题 ›" : string.Empty;

    public static RetryBookActionChipViewModel FromBadge(RetryBookAgentActionBadge badge)
    {
        var (bg, border, fg) = badge.Tone switch
        {
            "success" => (SuccessBg, SuccessBorder, SuccessFg),
            "warning" => (WarningBg, WarningBorder, WarningFg),
            "error" => (ErrorBg, ErrorBorder, ErrorFg),
            _ => (NeutralBg, NeutralBorder, NeutralFg),
        };
        return new RetryBookActionChipViewModel(
            badge.ToolName, badge.Title, badge.Detail, bg, border, fg, badge.ItemId);
    }
}

/// <summary>单步（思考 / 工具）卡片。运行中自动展开，结束后收起；点击可自由切换。</summary>
public sealed partial class RetryBookStepViewModel : ObservableObject
{
    private static readonly IBrush RunningBg = new ImmutableSolidColorBrush(Color.Parse("#FDF3EC"));
    private static readonly IBrush RunningFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));
    private static readonly IBrush ReasoningBg = new ImmutableSolidColorBrush(Color.Parse("#F1EEE5"));
    private static readonly IBrush ReasoningFg = new ImmutableSolidColorBrush(Color.Parse("#57554E"));
    private static readonly IBrush ErrorBg = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush ErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));
    private static readonly IBrush PendingBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush PendingFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush SuccessBg = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush SuccessFg = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    private static readonly IBrush NeutralBg = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush NeutralFg = new ImmutableSolidColorBrush(Color.Parse("#57554E"));

    [ObservableProperty] private int _round;
    [ObservableProperty] private string _kind = "tool";
    [ObservableProperty] private string _status = "done";
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _content = string.Empty;
    [ObservableProperty] private string _timeLabel = string.Empty;
    [ObservableProperty] private long _durationMs;
    [ObservableProperty] private string? _toolName;
    [ObservableProperty] private string? _toolArgumentsJson;
    [ObservableProperty] private string? _toolResultJson;
    [ObservableProperty] private string _tone = "neutral";
    [ObservableProperty] private Guid? _itemId;
    [ObservableProperty] private bool _isBodyExpanded;
    [ObservableProperty] private bool _isIoExpanded;

    public string StepId { get; set; } = string.Empty;

    public string RoundLabel => $"第 {Round} 轮";
    public bool IsReasoning => string.Equals(Kind, "reasoning", StringComparison.Ordinal);
    public bool IsTool => !IsReasoning;
    public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);
    public bool IsError => string.Equals(Status, "error", StringComparison.Ordinal);
    public bool IsPending => string.Equals(Status, "pending", StringComparison.Ordinal);
    public bool IsCompletedNonRunning => !IsRunning;
    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool HasDuration => DurationMs > 0 || IsRunning;
    public string DurationText => DurationMs > 0
        ? RetryBookAgentViewModel.FormatDuration(DurationMs)
        : (IsRunning ? "进行中" : string.Empty);
    public bool HasToolName => !string.IsNullOrWhiteSpace(ToolName);
    public bool HasArguments => !string.IsNullOrWhiteSpace(ToolArgumentsJson);
    public bool HasResult => !string.IsNullOrWhiteSpace(ToolResultJson);
    public bool HasIoDetails => HasArguments || HasResult;
    public bool HasDetails => HasContent || HasIoDetails;
    public bool IsDetailOpen => IsBodyExpanded || IsIoExpanded;
    public string CollapsedSummary => !IsDetailOpen && HasContent ? Content : string.Empty;
    public bool ShowCollapsedSummary => !IsDetailOpen && HasContent;

    public string StatusGlyph => IsError ? "✕" : IsPending ? "⏸" : IsRunning ? "…" : "✓";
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

    partial void OnIsBodyExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDetailOpen));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
    }

    partial void OnIsIoExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDetailOpen));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
    }

    public void CollapseDetails()
    {
        IsBodyExpanded = false;
        IsIoExpanded = false;
    }

    public void ToggleDetails()
    {
        if (IsReasoning)
        {
            IsBodyExpanded = !IsBodyExpanded;
            return;
        }
        var next = !IsDetailOpen;
        IsBodyExpanded = next;
        IsIoExpanded = next && HasIoDetails;
    }

    public void Apply(RetryBookAgentStep step)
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
        ItemId = step.ItemId;

        var statusChanged = !string.Equals(prevStatus, step.Status, StringComparison.Ordinal);
        var gainedContent = !hadContent && HasContent;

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
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(IsDetailOpen));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(KindBadgeText));
        OnPropertyChanged(nameof(BadgeBg));
        OnPropertyChanged(nameof(BadgeFg));
    }
}

/// <summary>一轮对话（用户或 Agent）。Agent 轮带思考步骤、操作徽标与可选的写前确认条。</summary>
public sealed partial class RetryBookTurnViewModel : ObservableObject
{
    public RetryBookTurnViewModel(bool isUser, string text, bool isError = false, bool isRunning = false, string? modelName = null)
    {
        IsUser = isUser;
        _isError = isError;
        _isRunning = isRunning;
        _text = text;
        _modelName = modelName;
        Timestamp = DateTimeOffset.Now.ToString("HH:mm:ss");
    }

    public bool IsUser { get; }
    public string Timestamp { get; }

    [ObservableProperty] private string _text;
    [ObservableProperty] private string? _modelName;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _activePhaseText = string.Empty;
    [ObservableProperty] private string _liveElapsedText = string.Empty;
    [ObservableProperty] private string _streamingAnswerText = string.Empty;
    [ObservableProperty] private bool _isThinkingExpanded;
    [ObservableProperty] private long _totalDurationMs;
    [ObservableProperty] private int _totalRounds;
    [ObservableProperty] private RetryBookAgentPendingApproval? _pendingApproval;

    public ObservableCollection<RetryBookStepViewModel> ThinkingSteps { get; } = new();
    public ObservableCollection<RetryBookActionChipViewModel> Actions { get; } = new();

    public bool IsAssistant => !IsUser;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public bool HasModelName => !string.IsNullOrWhiteSpace(ModelName);
    public bool HasThinkingSteps => ThinkingSteps.Count > 0;
    public bool HasActions => Actions.Count > 0;
    public bool HasPendingApproval => PendingApproval is not null;
    public bool ShowStreamingAnswer => IsRunning && !string.IsNullOrEmpty(StreamingAnswerText);
    public bool ShowFinalMarkdown => !IsRunning && HasText;
    public string ThinkingToggleLabel => IsThinkingExpanded ? "收起过程" : "展开过程";
    public string DurationBadge => TotalDurationMs > 0
        ? $"{RetryBookAgentViewModel.FormatDuration(TotalDurationMs)} · {TotalRounds} 轮"
        : string.Empty;
    public bool HasDurationBadge => TotalDurationMs > 0;

    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowStreamingAnswer));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
    }

    partial void OnStreamingAnswerTextChanged(string value) => OnPropertyChanged(nameof(ShowStreamingAnswer));
    partial void OnIsThinkingExpandedChanged(bool value) => OnPropertyChanged(nameof(ThinkingToggleLabel));

    partial void OnPendingApprovalChanged(RetryBookAgentPendingApproval? value) => OnPropertyChanged(nameof(HasPendingApproval));

    partial void OnTotalDurationMsChanged(long value)
    {
        OnPropertyChanged(nameof(DurationBadge));
        OnPropertyChanged(nameof(HasDurationBadge));
    }

    partial void OnTotalRoundsChanged(int value) => OnPropertyChanged(nameof(DurationBadge));

    public void ToggleThinking() => IsThinkingExpanded = !IsThinkingExpanded;

    public void UpsertStep(RetryBookAgentStep step)
    {
        if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
        {
            var old = ThinkingSteps.FirstOrDefault(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (old is not null) ThinkingSteps.Remove(old);
            return;
        }

        var existing = string.IsNullOrEmpty(step.StepId)
            ? null
            : ThinkingSteps.FirstOrDefault(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
        if (existing is null)
        {
            existing = new RetryBookStepViewModel { StepId = step.StepId };
            ThinkingSteps.Add(existing);
        }
        existing.Apply(step);
        OnPropertyChanged(nameof(HasThinkingSteps));
    }

    public void AddActionBadge(RetryBookAgentActionBadge badge) => Actions.Add(RetryBookActionChipViewModel.FromBadge(badge));

    public void Complete(RetryBookAgentRunResult result)
    {
        IsRunning = false;
        IsError = false;
        Text = result.AssistantText ?? string.Empty;
        StreamingAnswerText = string.Empty;
        ActivePhaseText = string.Empty;
        ModelName = result.ModelName ?? ModelName;
        TotalDurationMs = result.TotalDurationMs;
        TotalRounds = result.TotalRounds;
        PendingApproval = result.PendingApproval;
        IsThinkingExpanded = result.PendingApproval is not null;
        foreach (var step in ThinkingSteps) step.CollapseDetails();
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(ShowStreamingAnswer));
    }

    public void Fail(string message)
    {
        IsRunning = false;
        IsError = true;
        Text = message;
        StreamingAnswerText = string.Empty;
        ActivePhaseText = string.Empty;
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(ShowStreamingAnswer));
    }

    public void Cancel()
    {
        IsRunning = false;
        StreamingAnswerText = string.Empty;
        ActivePhaseText = string.Empty;
        if (!HasText) Text = "（已停止生成）";
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(ShowStreamingAnswer));
    }
}

/// <summary>
/// 温题 Agent 对话台视图模型：多轮工具调用、写前确认 / 直写模式、撤销与设置状态。
/// 模型客户端由 <see cref="HomeworkGradingWiring.CreateMasterAgent"/> 装配（与辑册 / 成卷共用同一份加密配置与开关），
/// 未接通时零网络请求，直接回说明文字。
/// </summary>
public sealed partial class RetryBookAgentViewModel : ObservableObject, IDisposable
{
    private static readonly IBrush ReadyDotBrush = new ImmutableSolidColorBrush(Color.Parse("#5A7A4B"));
    private static readonly IBrush UnconfiguredDotBrush = new ImmutableSolidColorBrush(Color.Parse("#D97757"));

    private readonly RetryBookViewModel _bookVm;
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly RetryBookAgentOrchestrator _orchestrator;
    private readonly Action<Action> _postToUi;
    private readonly int _minToolStepVisibleMs;
    private readonly List<MasterAgentChatMessage> _history = [];
    private CancellationTokenSource? _runCts;
    private Stopwatch? _elapsedWatch;
    private DispatcherTimer? _elapsedTimer;
    private RetryBookTurnViewModel? _activeTurn;

    public RetryBookAgentViewModel(
        RetryBookViewModel bookVm,
        IHomeworkGradingSettingsStore? settingsStore = null,
        Func<HomeworkGradingSettings, IMasterAgentLlmClient>? createClient = null,
        Func<Action, Task>? runToolOnUiAsync = null,
        Action<Action>? postToUi = null,
        bool isWalkthrough = false,
        int? minToolStepVisibleMs = null)
    {
        _bookVm = bookVm ?? throw new ArgumentNullException(nameof(bookVm));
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
        var executor = new RetryBookAgentToolExecutor(_bookVm, toolUi);
        _orchestrator = new RetryBookAgentOrchestrator(_bookVm, _settingsStore, clientFactory, executor);

        _bookVm.PropertyChanged += OnBookVmPropertyChanged;
        Messages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowWelcomeHero));
        RefreshSettingsStatus();
    }

    public RetryBookViewModel BookViewModel => _bookVm;
    public IHomeworkGradingSettingsStore SettingsStore => _settingsStore;

    public ObservableCollection<RetryBookTurnViewModel> Messages { get; } = [];

    public IReadOnlyList<RetryBookStarterCard> StarterCards { get; } =
    [
        new("概况", "看看错题本", "错题数、已掌握、知识点分布与重练卷勾选",
            "帮我看看当前错题本：多少条错题、已掌握多少、按知识点怎么分布、重练卷勾选了几题。"),
        new("归堆", "把错题按知识点整理", "按知识点分节，并补上简短的错因标签",
            "按知识点把错题整理一遍：同一知识点的放在一起，并给每条补一个简短的错因标签。"),
        new("重练卷", "挑未掌握的题组卷", "勾选未掌握的错题，生成重练卷预览",
            "把还没掌握的错题全部勾进重练卷，按知识点分节，每题 5 分。"),
        new("清理", "删除已掌握的错题", "先核对再删除，删完可撤销",
            "列出已掌握的错题，核对之后把它们从错题本里删掉。"),
    ];

    public IReadOnlyList<RetryBookQuickPrompt> QuickPrompts { get; } =
    [
        new("错题概况", "帮我看看当前错题本：多少条错题、已掌握多少、按知识点怎么分布。"),
        new("未掌握组卷", "把还没掌握的错题全部勾进重练卷，按知识点分节。"),
        new("导出清单", "把错题本导出成 xlsx 清单，路径我来给。"),
    ];

    [ObservableProperty] private string _inputText = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _requireConfirmBeforeMutation;
    [ObservableProperty] private bool _isAiConfigured;
    [ObservableProperty] private string _settingsBadgeText = "未配置模型";

    public bool ShowWelcomeHero => Messages.Count == 0;
    public bool CanSend => !IsBusy && !string.IsNullOrWhiteSpace(InputText);
    public bool CanUndoBook => _bookVm.CanUndo;
    public string ModeHintText => RequireConfirmBeforeMutation ? "写前确认" : "直写 · 可撤销";
    public string BookSummaryPill => $"《{_bookVm.BookName}》· {_bookVm.ItemCount} 题 · 已勾选 {_bookVm.SheetSelectedCount}";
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

    public async Task SendAsync(string? overridePrompt = null)
    {
        if (IsBusy) return;
        var text = (overridePrompt ?? InputText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;

        if (overridePrompt is null) InputText = string.Empty;
        RefreshSettingsStatus();

        Messages.Add(new RetryBookTurnViewModel(isUser: true, text));
        _history.Add(new MasterAgentChatMessage("user", text));

        var liveTurn = new RetryBookTurnViewModel(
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

    public async Task ApprovePendingAsync(RetryBookTurnViewModel turn)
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

    public void RejectPending(RetryBookTurnViewModel turn)
    {
        if (turn.PendingApproval is not { } pending) return;
        turn.PendingApproval = null;
        turn.IsThinkingExpanded = false;
        foreach (var step in turn.ThinkingSteps) step.CollapseDetails();

        foreach (var call in pending.Calls)
        {
            _history.Add(new MasterAgentChatMessage(
                Role: "tool",
                Content: """{"ok":false,"cancelled":true,"error":"老师取消了该写操作。"}""",
                ToolCallId: call.CallId,
                Name: call.Name));
        }
        Messages.Add(new RetryBookTurnViewModel(isUser: false, "已取消待确认的变更，错题本保持不变。"));
        MessagesChanged?.Invoke();
    }

    public void CancelRun()
    {
        try { _runCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void UndoBook()
    {
        if (_bookVm.Undo())
        {
            Messages.Add(new RetryBookTurnViewModel(isUser: false, "↩ 已撤销上一步错题本修改。"));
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

    public void FocusActionTarget(RetryBookActionChipViewModel chip)
    {
        if (chip.FocusItemId is not { } id) return;
        _bookVm.FocusItemInBook(id);
    }

    private async Task ExecuteIntoTurnAsync(
        RetryBookTurnViewModel liveTurn,
        Func<CancellationToken, Action<string>, Action<RetryBookAgentActionBadge>, Action<RetryBookAgentStep>, Action<string>, Task<RetryBookAgentRunResult>> runner)
    {
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;

        _activeTurn = liveTurn;
        IsBusy = true;
        liveTurn.LiveElapsedText = "0.0s";
        StartElapsedTimer();

        try
        {
            var res = await Task.Run(() => runner(
                token,
                phase => _postToUi(() => liveTurn.ActivePhaseText = phase),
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
        catch (RetryBookException ex)
        {
            liveTurn.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            liveTurn.Fail(ErrorText.Describe(ex, "温题 Agent 执行"));
        }
        finally
        {
            StopElapsedTimer();
            _activeTurn = null;
            IsBusy = false;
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

    private void OnBookVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RetryBookViewModel.CanUndo))
            OnPropertyChanged(nameof(CanUndoBook));
        else if (e.PropertyName is nameof(RetryBookViewModel.BookName) or nameof(RetryBookViewModel.ItemCount)
                 or nameof(RetryBookViewModel.SheetSelectedCount))
            OnPropertyChanged(nameof(BookSummaryPill));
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
        _bookVm.PropertyChanged -= OnBookVmPropertyChanged;
        StopElapsedTimer();
        CancelRun();
        _runCts?.Dispose();
    }
}
