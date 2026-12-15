using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

/// <summary>从 App.axaml 纸墨资源解析语义画刷；无窗口宿主（单测）时安全回落到纸墨标准色值。</summary>
internal static class AgentRowBrushes
{
    private static readonly IBrush NeutralBgFallback = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush NeutralBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#E2DDD0"));
    private static readonly IBrush NeutralFgFallback = new ImmutableSolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush SuccessBgFallback = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush SuccessBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#C6D7BD"));
    private static readonly IBrush SuccessFgFallback = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    private static readonly IBrush WarningBgFallback = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush WarningBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#E5AF97"));
    private static readonly IBrush WarningFgFallback = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush ErrorBgFallback = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush ErrorBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#E1B2A8"));
    private static readonly IBrush ErrorFgFallback = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));
    private static readonly IBrush RunningBgFallback = new ImmutableSolidColorBrush(Color.Parse("#FBF3E6"));
    private static readonly IBrush RunningFgFallback = new ImmutableSolidColorBrush(Color.Parse("#9A6118"));
    private static readonly IBrush RunningBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush RunningCardBgFallback = new ImmutableSolidColorBrush(Color.Parse("#FFFDF9"));
    private static readonly IBrush SuccessCardBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#D4E2CB"));
    private static readonly IBrush ErrorCardBgFallback = new ImmutableSolidColorBrush(Color.Parse("#FFF8F7"));
    private static readonly IBrush CardBgFallback = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush CardBorderFallback = new ImmutableSolidColorBrush(Color.Parse("#E5E0D5"));
    private static readonly IBrush DoneRailFallback = new ImmutableSolidColorBrush(Color.Parse("#D5CEBF"));

    public static IBrush NeutralBg => Get("NeutralPillBgBrush", NeutralBgFallback);
    public static IBrush NeutralBorder => Get("NeutralPillBorderBrush", NeutralBorderFallback);
    public static IBrush NeutralFg => Get("InkSoftBrush", NeutralFgFallback);
    public static IBrush SuccessBg => Get("SuccessPillBgBrush", SuccessBgFallback);
    public static IBrush SuccessBorder => Get("SuccessPillBorderBrush", SuccessBorderFallback);
    public static IBrush SuccessFg => Get("SuccessInkBrush", SuccessFgFallback);
    public static IBrush WarningBg => Get("WarningPillBgBrush", WarningBgFallback);
    public static IBrush WarningBorder => Get("WarningPillBorderBrush", WarningBorderFallback);
    public static IBrush WarningFg => Get("WarningInkBrush", WarningFgFallback);
    public static IBrush ErrorBg => Get("ErrorPillBgBrush", ErrorBgFallback);
    public static IBrush ErrorBorder => Get("ErrorPillBorderBrush", ErrorBorderFallback);
    public static IBrush ErrorFg => Get("SealBrush", ErrorFgFallback);
    public static IBrush RunningBg => Get("RunningPillBgBrush", RunningBgFallback);
    public static IBrush RunningFg => Get("RunningInkBrush", RunningFgFallback);
    public static IBrush RunningBorder => Get("AccentBrush", RunningBorderFallback);
    public static IBrush RunningCardBg => Get("RunningCardBgBrush", RunningCardBgFallback);
    public static IBrush SuccessCardBorder => Get("SuccessCardBorderBrush", SuccessCardBorderFallback);
    public static IBrush ErrorCardBg => Get("ErrorCardBgBrush", ErrorCardBgFallback);
    public static IBrush CardBg => Get("CardBrush", CardBgFallback);
    public static IBrush CardBorder => Get("CardBorderMutedBrush", CardBorderFallback);
    public static IBrush ActiveRail => Get("AccentBrush", RunningBorderFallback);
    public static IBrush DoneRail => Get("DoneRailBrush", DoneRailFallback);

    private static IBrush Get(string resourceKey, IBrush fallback)
    {
        if (Application.Current is { } app && app.TryGetResource(resourceKey, app.ActualThemeVariant, out var value) && value is IBrush brush)
            return brush;
        return fallback;
    }
}

/// <summary>会话列表里的一行（支持活跃态与归档态，均支持完整右键/行内交互）。</summary>
public sealed partial class AgentSessionRowViewModel : ObservableObject
{
    public AgentSessionRowViewModel(AgentSession session, bool isActive, bool canDelete)
    {
        Id = session.Id;
        _title = session.Title;
        _preview = session.LastLine;
        TurnCount = session.TurnCount;
        TimeLabel = session.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
        IsArchived = session.IsArchived;
        _isActive = isActive;
        CanDelete = canDelete;
    }

    public Guid Id { get; }

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _preview;
    [ObservableProperty] private bool _isActive;

    public bool IsArchived { get; }

    public bool CanDelete { get; }

    public int TurnCount { get; }

    public string TimeLabel { get; }

    public string MetaLine => $"{TurnCount} 条 · {TimeLabel}";

    public string ArchiveActionLabel => IsArchived ? "恢复会话" : "归档会话";

    public string ArchiveTooltip => IsArchived ? "取消归档并恢复到会话列表" : "归档到已归档列表，随时可恢复";

    public string DeleteTooltip => CanDelete ? "删除这条会话" : "请至少保留一条会话（可先点「归档」）";

    public string AccessibleName => $"{Title}，{TurnCount} 条对话{(IsArchived ? "，已归档" : IsActive ? "，当前会话" : "")}";
}

/// <summary>记忆库的一行；正文可就地修改，由窗口在失焦时提交。</summary>
public sealed partial class AgentMemoryRowViewModel : ObservableObject
{
    public AgentMemoryRowViewModel(AgentMemoryEntry memory)
    {
        Id = memory.Id;
        _content = memory.Content;
        Tags = memory.Tags;
        TagLine = memory.TagLine;
        HasTags = memory.HasTags;
        _isPinned = memory.Pinned;
        CreatedLabel = memory.CreatedAt.ToLocalTime().ToString("MM-dd");
    }

    public Guid Id { get; }

    [ObservableProperty] private string _content;
    [ObservableProperty] private bool _isPinned;

    public IReadOnlyList<string> Tags { get; }

    public string TagLine { get; }

    public bool HasTags { get; }

    public string CreatedLabel { get; }

    public string PinLabel => IsPinned ? "取消常驻" : "设为常驻";

    public string AccessibleName => $"{(IsPinned ? "常驻记忆：" : "记忆：")}{Content}";

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinLabel));
        OnPropertyChanged(nameof(AccessibleName));
    }

    partial void OnContentChanged(string value) => OnPropertyChanged(nameof(AccessibleName));
}

/// <summary>任务清单的一行。</summary>
public sealed partial class AgentTaskRowViewModel : ObservableObject
{
    public AgentTaskRowViewModel(AgentTaskItem task)
    {
        Id = task.Id;
        _title = task.Title;
        _isDone = task.Done;
    }

    public Guid Id { get; }

    [ObservableProperty] private string _title;
    [ObservableProperty] private bool _isDone;

    public string AccessibleName => $"{(IsDone ? "已完成任务：" : "待办任务：")}{Title}";

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(AccessibleName));
    partial void OnIsDoneChanged(bool value) => OnPropertyChanged(nameof(AccessibleName));
}

/// <summary>工具操作完成后展示在消息下方的快捷徽章。</summary>
public sealed record AgentActionChipRowViewModel(
    string ToolName,
    string Title,
    string Detail,
    IBrush BgBrush,
    IBrush BorderBrush,
    IBrush FgBrush,
    string? AppKey = null)
{
    public bool HasAppKey => !string.IsNullOrWhiteSpace(AppKey);

    public string JumpHint => HasAppKey ? "再次打开 ›" : string.Empty;

    public string AccessibleName => HasAppKey ? $"{Title}：{Detail}，点击再次打开" : $"{Title}：{Detail}";

    public static AgentActionChipRowViewModel FromChip(AgentActionChip chip)
    {
        var (bg, border, fg) = chip.Tone switch
        {
            "success" => (AgentRowBrushes.SuccessBg, AgentRowBrushes.SuccessBorder, AgentRowBrushes.SuccessFg),
            "warning" => (AgentRowBrushes.WarningBg, AgentRowBrushes.WarningBorder, AgentRowBrushes.WarningFg),
            "error" => (AgentRowBrushes.ErrorBg, AgentRowBrushes.ErrorBorder, AgentRowBrushes.ErrorFg),
            _ => (AgentRowBrushes.NeutralBg, AgentRowBrushes.NeutralBorder, AgentRowBrushes.NeutralFg),
        };
        return new AgentActionChipRowViewModel(chip.ToolName, chip.Title, chip.Detail, bg, border, fg, chip.AppKey);
    }
}

/// <summary>模型提议的待确认动作卡片行：必须由老师明确点击确认后才会写入工作区或打开应用。</summary>
public sealed partial class AgentPendingActionRowViewModel : ObservableObject
{
    public AgentPendingActionRowViewModel(AgentPendingToolAction action)
    {
        Id = action.Id;
        ToolCallId = action.ToolCallId;
        ToolName = action.ToolName;
        ArgumentsJson = action.ArgumentsJson;
        Title = action.Title;
        Detail = action.Detail;
        IsIrreversible = action.IsIrreversible;
        WillOverwrite = action.WillOverwrite;
        RequestsPin = action.RequestsPin;
        AppKey = action.AppKey;
        _status = action.Status;
    }

    public Guid Id { get; }
    public string ToolCallId { get; }
    public string ToolName { get; }
    public string ArgumentsJson { get; }
    public string Title { get; }
    public string Detail { get; }
    public bool IsIrreversible { get; }
    public bool WillOverwrite { get; }
    public bool RequestsPin { get; }
    public string? AppKey { get; }

    [ObservableProperty] private AgentPendingToolActionStatus _status;

    public bool IsPending => Status == AgentPendingToolActionStatus.Pending;
    public bool IsConfirmed => Status == AgentPendingToolActionStatus.Confirmed;
    public bool IsRejected => Status == AgentPendingToolActionStatus.Rejected;

    public string StatusBadgeText => Status switch
    {
        AgentPendingToolActionStatus.Confirmed => "已确认执行",
        AgentPendingToolActionStatus.Rejected => "已取消",
        _ => "待你确认",
    };

    public string RiskNote => WillOverwrite
        ? "注意：当前存在同名流程，确认后将覆盖旧内容。"
        : IsIrreversible
            ? "注意：打开本机应用窗口属于外部跳转动作，无法撤销。"
            : RequestsPin
                ? "注意：设为常驻后，后续新会话在开启共享上下文时会携带该记忆。"
                : string.Empty;

    public bool HasRiskNote => IsPending && !string.IsNullOrEmpty(RiskNote);

    public IBrush CardBgBrush => Status switch
    {
        AgentPendingToolActionStatus.Confirmed => AgentRowBrushes.SuccessBg,
        AgentPendingToolActionStatus.Rejected => AgentRowBrushes.NeutralBg,
        _ => AgentRowBrushes.RunningCardBg,
    };

    public IBrush CardBorderBrush => Status switch
    {
        AgentPendingToolActionStatus.Confirmed => AgentRowBrushes.SuccessBorder,
        AgentPendingToolActionStatus.Rejected => AgentRowBrushes.NeutralBorder,
        _ when WillOverwrite || IsIrreversible || RequestsPin => AgentRowBrushes.WarningBorder,
        _ => AgentRowBrushes.RunningBorder,
    };

    public IBrush BadgeBgBrush => Status switch
    {
        AgentPendingToolActionStatus.Confirmed => AgentRowBrushes.SuccessBg,
        AgentPendingToolActionStatus.Rejected => AgentRowBrushes.NeutralBg,
        _ => AgentRowBrushes.WarningBg,
    };

    public IBrush BadgeFgBrush => Status switch
    {
        AgentPendingToolActionStatus.Confirmed => AgentRowBrushes.SuccessFg,
        AgentPendingToolActionStatus.Rejected => AgentRowBrushes.NeutralFg,
        _ => AgentRowBrushes.WarningFg,
    };

    public string AccessibleName => $"{Title}，{StatusBadgeText}：{Detail}";

    partial void OnStatusChanged(AgentPendingToolActionStatus value)
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsConfirmed));
        OnPropertyChanged(nameof(IsRejected));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(HasRiskNote));
        OnPropertyChanged(nameof(CardBgBrush));
        OnPropertyChanged(nameof(CardBorderBrush));
        OnPropertyChanged(nameof(BadgeBgBrush));
        OnPropertyChanged(nameof(BadgeFgBrush));
        OnPropertyChanged(nameof(AccessibleName));
    }

    public AgentPendingToolAction ToModel() => new(
        Id,
        ToolCallId,
        ToolName,
        ArgumentsJson,
        Title,
        Detail,
        IsIrreversible,
        WillOverwrite,
        RequestsPin,
        AppKey,
        Status);
}

/// <summary>单步思考或工具调用详情行：流式思考渐变揭示，工具入参/回执可折叠查看。</summary>
public sealed partial class AgentStepRowViewModel : ObservableObject
{
    public AgentStepRowViewModel(AgentStepRecord record)
    {
        StepId = string.IsNullOrWhiteSpace(record.StepId)
            ? $"step-{record.Round}-{record.Kind}"
            : record.StepId;
        Apply(record);
    }

    public string StepId { get; }
    public int Round { get; private set; }
    public string Kind { get; private set; } = "tool";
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
    [ObservableProperty] private bool _isBodyExpanded;
    [ObservableProperty] private bool _isIoExpanded;

    public bool IsReasoning => string.Equals(Kind, "reasoning", StringComparison.Ordinal);
    public bool IsModelPass => string.Equals(Kind, "model", StringComparison.Ordinal);
    public bool IsProcessTextStep => IsReasoning || IsModelPass;
    public bool IsTool => !IsReasoning && !IsModelPass;
    public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);
    public bool IsError => string.Equals(Status, "error", StringComparison.Ordinal);
    public bool IsCompletedNonRunning => !IsRunning;

    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool HasDuration => DurationMs > 0 || IsRunning;
    public string DurationText => DurationMs > 0
        ? FormatDuration(DurationMs)
        : (IsRunning ? "执行中" : string.Empty);

    public bool HasToolName => !string.IsNullOrWhiteSpace(ToolName);
    public bool HasArguments => !string.IsNullOrWhiteSpace(ToolArgumentsJson);
    public bool HasResult => !string.IsNullOrWhiteSpace(ToolResultJson);
    public bool HasIoDetails => HasArguments || HasResult;

    public bool HasProcessDetails => IsProcessTextStep && (HasContent || HasIoDetails);
    public bool ShowReasoningStream => IsProcessTextStep && IsRunning && HasContent;
    public bool ShowReasoningStatic => IsProcessTextStep && !IsRunning && HasContent;
    public bool ShowProcessCollapsedSummary => IsProcessTextStep && !IsBodyExpanded && !IsRunning && HasContent;
    public bool HasToolDetails => IsTool && (HasContent || HasIoDetails);
    public bool IsToolDetailOpen => IsTool && IsBodyExpanded && HasToolDetails;
    public bool ShowCollapsedSummary => IsTool && !IsToolDetailOpen && !IsRunning && HasContent;
    public bool IsStepExpanded => IsProcessTextStep ? IsBodyExpanded : IsToolDetailOpen;
    public bool HasExpandableDetails => IsProcessTextStep ? HasProcessDetails : HasToolDetails;
    public string StepExpandText => IsStepExpanded ? "收起" : "展开详情";

    public string CollapsedSummary => HasContent ? Content.ReplaceLineEndings(" ") : string.Empty;
    public string StatusGlyph => IsError ? "✕" : IsRunning ? "…" : "✓";
    public string ReasoningGlyph => IsRunning ? "◎" : (IsModelPass ? "●" : "✓");
    public IBrush ReasoningRailBrush => IsRunning ? AgentRowBrushes.ActiveRail : AgentRowBrushes.DoneRail;

    public IBrush BadgeBg => IsProcessTextStep
        ? AgentRowBrushes.WarningBg
        : IsRunning ? AgentRowBrushes.RunningBg : IsError ? AgentRowBrushes.ErrorBg : Tone switch
        {
            "success" => AgentRowBrushes.SuccessBg,
            "warning" => AgentRowBrushes.WarningBg,
            _ => AgentRowBrushes.NeutralBg,
        };

    public IBrush BadgeFg => IsProcessTextStep
        ? AgentRowBrushes.WarningFg
        : IsRunning ? AgentRowBrushes.RunningFg : IsError ? AgentRowBrushes.ErrorFg : Tone switch
        {
            "success" => AgentRowBrushes.SuccessFg,
            "warning" => AgentRowBrushes.WarningFg,
            _ => AgentRowBrushes.NeutralFg,
        };

    public IBrush ToolCardBg => IsRunning
        ? AgentRowBrushes.RunningCardBg
        : IsError ? AgentRowBrushes.ErrorCardBg : AgentRowBrushes.CardBg;

    public IBrush ToolCardBorder => IsRunning
        ? AgentRowBrushes.RunningBorder
        : IsError ? AgentRowBrushes.ErrorBorder : Tone == "success" ? AgentRowBrushes.SuccessCardBorder : AgentRowBrushes.CardBorder;

    public event Action? ExpandedChanged;

    partial void OnIsBodyExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsToolDetailOpen));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
        OnPropertyChanged(nameof(ShowProcessCollapsedSummary));
        OnPropertyChanged(nameof(IsStepExpanded));
        OnPropertyChanged(nameof(StepExpandText));
        ExpandedChanged?.Invoke();
    }

    partial void OnIsIoExpandedChanged(bool value) => ExpandedChanged?.Invoke();

    public void SetExpanded(bool expanded)
    {
        if (IsProcessTextStep)
        {
            IsBodyExpanded = expanded && HasProcessDetails;
            IsIoExpanded = expanded && HasIoDetails;
        }
        else
        {
            IsBodyExpanded = expanded && HasToolDetails;
            IsIoExpanded = expanded && HasIoDetails;
        }

        OnPropertyChanged(nameof(IsStepExpanded));
        OnPropertyChanged(nameof(StepExpandText));
        OnPropertyChanged(nameof(ShowProcessCollapsedSummary));
        ExpandedChanged?.Invoke();
    }

    public void ToggleDetails() => SetExpanded(!IsStepExpanded);

    public void Apply(AgentStepRecord step)
    {
        var prevStatus = Status;
        var hadContent = HasContent;

        Round = step.Round;
        Kind = step.Kind;
        Status = string.IsNullOrWhiteSpace(step.Status) ? "done" : step.Status;
        Title = step.Title;
        Content = step.Content;
        TimeLabel = step.TimeLabel;
        DurationMs = step.DurationMs;
        ToolName = step.ToolName;
        ToolArgumentsJson = step.ToolArgumentsJson;
        ToolResultJson = step.ToolResultJson;
        Success = step.Success;
        Tone = string.IsNullOrWhiteSpace(step.Tone) ? "neutral" : step.Tone;

        var statusChanged = !string.Equals(prevStatus, Status, StringComparison.Ordinal);
        var gainedContent = !hadContent && HasContent;

        if (IsRunning)
        {
            if (IsProcessTextStep)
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
            IsBodyExpanded = HasContent || HasIoDetails;
            IsIoExpanded = HasIoDetails;
        }
        else
        {
            IsBodyExpanded = false;
            IsIoExpanded = false;
        }

        OnPropertyChanged(nameof(RoundLabel));
        OnPropertyChanged(nameof(IsReasoning));
        OnPropertyChanged(nameof(IsModelPass));
        OnPropertyChanged(nameof(IsProcessTextStep));
        OnPropertyChanged(nameof(IsTool));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsCompletedNonRunning));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(HasToolName));
        OnPropertyChanged(nameof(HasArguments));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasIoDetails));
        OnPropertyChanged(nameof(HasProcessDetails));
        OnPropertyChanged(nameof(ShowReasoningStream));
        OnPropertyChanged(nameof(ShowReasoningStatic));
        OnPropertyChanged(nameof(ShowProcessCollapsedSummary));
        OnPropertyChanged(nameof(HasToolDetails));
        OnPropertyChanged(nameof(IsToolDetailOpen));
        OnPropertyChanged(nameof(ShowCollapsedSummary));
        OnPropertyChanged(nameof(CollapsedSummary));
        OnPropertyChanged(nameof(IsStepExpanded));
        OnPropertyChanged(nameof(HasExpandableDetails));
        OnPropertyChanged(nameof(StepExpandText));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(ReasoningGlyph));
        OnPropertyChanged(nameof(ReasoningRailBrush));
        OnPropertyChanged(nameof(BadgeBg));
        OnPropertyChanged(nameof(BadgeFg));
        OnPropertyChanged(nameof(ToolCardBg));
        OnPropertyChanged(nameof(ToolCardBorder));
        ExpandedChanged?.Invoke();
    }

    public AgentStepRecord ToRecord() => new(
        Round,
        Kind,
        Title,
        Content,
        TimeLabel,
        StepId,
        Status,
        DurationMs,
        ToolName,
        ToolArgumentsJson,
        ToolResultJson,
        Success,
        Tone);

    internal static string FormatDuration(long durationMs)
    {
        if (durationMs <= 0) return string.Empty;
        if (durationMs < 1000) return $"{durationMs} ms";
        if (durationMs < 60_000) return $"{durationMs / 1000.0:0.0}s";
        var mins = durationMs / 60_000;
        var secs = (durationMs % 60_000) / 1000.0;
        return $"{mins}m {secs:0.0}s";
    }
}

/// <summary>会话中的一条对话：支持普通文本、AI 流式渐变输出、工具调用详情抽屉、待确认操作卡与操作徽章。</summary>
public sealed partial class AgentTurnRowViewModel : ObservableObject
{
    public AgentTurnRowViewModel(AgentTurn turn)
    {
        IsUser = turn.Role == AgentTurnRole.User;
        TimeLabel = turn.TimeLabel;
        _text = turn.Text;
        _isError = turn.IsError;
        _modelName = string.IsNullOrWhiteSpace(turn.ModelName) ? null : turn.ModelName.Trim();
        _totalDurationMs = turn.DurationMs;

        if (turn.Steps is { Count: > 0 } steps)
        {
            foreach (var step in steps)
                AddStepRow(new AgentStepRowViewModel(step));
        }

        if (turn.Actions is { Count: > 0 } actions)
        {
            foreach (var action in actions)
                Actions.Add(AgentActionChipRowViewModel.FromChip(action));
        }

        if (turn.PendingActions is { Count: > 0 } pendingActions)
        {
            foreach (var pending in pendingActions)
                AddPendingActionRow(new AgentPendingActionRowViewModel(pending));
        }
    }

    private void AddStepRow(AgentStepRowViewModel row)
    {
        row.ExpandedChanged += NotifyExpandAllProps;
        ThinkingSteps.Add(row);
    }

    private void AddPendingActionRow(AgentPendingActionRowViewModel row)
    {
        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AgentPendingActionRowViewModel.Status))
                NotifyPendingProps();
        };
        PendingActions.Add(row);
    }

    private AgentTurnRowViewModel(string timeLabel, string? modelName)
    {
        IsUser = false;
        TimeLabel = timeLabel;
        _isRunning = true;
        _modelName = string.IsNullOrWhiteSpace(modelName) ? null : modelName.Trim();
        _activePhaseText = "正在连接模型…";
        _liveElapsedText = "0.0s";
    }

    public static AgentTurnRowViewModel CreateStreaming(DateTimeOffset at, string? modelName) =>
        new(at.ToLocalTime().ToString("HH:mm"), modelName);

    public bool IsUser { get; }

    public bool IsAssistant => !IsUser;

    public string TimeLabel { get; }

    public string RoleLabel => IsUser ? "你" : (IsError ? "提示" : "Agent");

    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private string _streamingAnswerText = string.Empty;
    [ObservableProperty] private string _activePhaseText = string.Empty;
    [ObservableProperty] private string _liveElapsedText = "0.0s";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private string? _modelName;
    [ObservableProperty] private long _totalDurationMs;
    [ObservableProperty] private bool _isThinkingExpanded;

    public ObservableCollection<AgentStepRowViewModel> ThinkingSteps { get; } = [];

    public ObservableCollection<AgentActionChipRowViewModel> Actions { get; } = [];

    public ObservableCollection<AgentPendingActionRowViewModel> PendingActions { get; } = [];

    public bool HasModelName => IsAssistant && !string.IsNullOrWhiteSpace(ModelName);
    public bool HasThinkingSteps => ThinkingSteps.Count > 0;
    public bool HasThinking => IsAssistant && (ThinkingSteps.Count > 0 || IsRunning);
    public bool HasActions => Actions.Count > 0;
    public bool HasPendingActions => PendingActions.Count > 0;
    public bool HasUnresolvedPendingActions => PendingActions.Any(p => p.IsPending);
    public int UnresolvedPendingCount => PendingActions.Count(p => p.IsPending);
    public bool CanConfirmAllPending => UnresolvedPendingCount > 1;
    public string PendingActionSummary => HasUnresolvedPendingActions
        ? $"以下 {UnresolvedPendingCount} 项改动尚未写入本机，确认后才执行："
        : "全部建议已处理完毕。";
    public string DisplayText => IsRunning ? StreamingAnswerText : Text;
    public bool HasDisplayText => IsAssistant && !string.IsNullOrEmpty(DisplayText);
    public bool ShowStreamingAnswer => IsAssistant && IsRunning && !string.IsNullOrEmpty(StreamingAnswerText);
    public bool ShowFinalMarkdown => IsAssistant && !IsRunning && !string.IsNullOrWhiteSpace(Text);
    public bool ShowRunningPlaceholder => IsAssistant && IsRunning && string.IsNullOrEmpty(StreamingAnswerText) && ThinkingSteps.Count == 0;
    public bool CanExpandAllSteps => !IsRunning && HasThinkingSteps && ThinkingSteps.Any(s => s.HasExpandableDetails);
    public bool AreAllStepsExpanded =>
        IsThinkingExpanded
        && ThinkingSteps.Any(s => s.HasExpandableDetails)
        && ThinkingSteps.Where(s => s.HasExpandableDetails).All(s => s.IsStepExpanded);
    public string ExpandAllStepsLabel => AreAllStepsExpanded ? "全部收起" : "全部展开";

    public string StepCountBadge => IsRunning
        ? LiveElapsedText
        : (TotalDurationMs > 0 ? AgentStepRowViewModel.FormatDuration(TotalDurationMs) : string.Empty);

    public bool HasStepCountBadge => !string.IsNullOrEmpty(StepCountBadge);

    public string AccessibleName => $"{RoleLabel} 于 {TimeLabel}：{DisplayText}";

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
            var modelCount = ThinkingSteps.Count(s => s.IsModelPass);
            var toolCount = ThinkingSteps.Count(s => s.IsTool);
            var errorCount = ThinkingSteps.Count(s => s.IsError);
            var parts = new List<string>(4);
            if (thinkCount > 0) parts.Add($"{thinkCount} 次思考");
            if (modelCount > 0) parts.Add($"{modelCount} 次模型生成");
            if (toolCount > 0) parts.Add($"{toolCount} 个工具");
            if (errorCount > 0) parts.Add($"{errorCount} 异常");
            var detail = parts.Count > 0 ? string.Join(" · ", parts) : $"{ThinkingSteps.Count} 步";
            return IsError ? $"工作过程异常（{detail}）" : $"工作过程（{detail}）";
        }
    }

    public void ToggleThinkingExpanded() => IsThinkingExpanded = !IsThinkingExpanded;

    public void ToggleAllStepsExpanded()
    {
        if (!HasThinkingSteps) return;

        var expandAll = !AreAllStepsExpanded;
        if (expandAll)
            IsThinkingExpanded = true;

        foreach (var step in ThinkingSteps)
            step.SetExpanded(expandAll);

        NotifyExpandAllProps();
    }

    public void UpsertStep(AgentStepRecord step)
    {
        if (string.Equals(step.Status, "superseded", StringComparison.Ordinal))
        {
            for (var i = ThinkingSteps.Count - 1; i >= 0; i--)
            {
                if (string.Equals(ThinkingSteps[i].StepId, step.StepId, StringComparison.Ordinal))
                {
                    ThinkingSteps[i].ExpandedChanged -= NotifyExpandAllProps;
                    ThinkingSteps.RemoveAt(i);
                }
            }
            NotifyHeaderProps();
            return;
        }

        if (!string.IsNullOrWhiteSpace(step.StepId))
        {
            var existing = ThinkingSteps.FirstOrDefault(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.Apply(step);
                NotifyHeaderProps();
                return;
            }
        }

        AddStepRow(new AgentStepRowViewModel(step));
        if (IsRunning && !IsThinkingExpanded && (step.IsToolCardCandidate() || !string.IsNullOrWhiteSpace(step.Content)))
            IsThinkingExpanded = true;

        NotifyHeaderProps();
    }

    public void Finish(
        string finalText,
        long totalDurationMs,
        IReadOnlyList<AgentActionChip>? actions = null,
        bool isError = false,
        IReadOnlyList<AgentPendingToolAction>? pendingActions = null)
    {
        foreach (var step in ThinkingSteps)
        {
            if (step.IsRunning)
            {
                step.Apply(step.ToRecord() with
                {
                    Status = isError ? "error" : "done",
                    Success = !isError,
                });
            }
        }

        Actions.Clear();
        if (actions is not null)
        {
            foreach (var action in actions)
                Actions.Add(AgentActionChipRowViewModel.FromChip(action));
        }

        PendingActions.Clear();
        if (pendingActions is not null)
        {
            foreach (var pending in pendingActions)
                AddPendingActionRow(new AgentPendingActionRowViewModel(pending));
        }

        TotalDurationMs = Math.Max(0, totalDurationMs);
        IsError = isError;
        Text = finalText;
        IsRunning = false;
        StreamingAnswerText = string.Empty;
        ActivePhaseText = string.Empty;
        // 完成后收起过程抽屉，正片直接呈现干净的 Markdown 回复；有错误时默认展开排障。
        IsThinkingExpanded = isError && ThinkingSteps.Count > 0;
        NotifyHeaderProps();
        NotifyPendingProps();
    }

    public void AddConfirmedChip(AgentActionChip chip)
    {
        Actions.Add(AgentActionChipRowViewModel.FromChip(chip));
        OnPropertyChanged(nameof(HasActions));
    }

    public IReadOnlyList<AgentStepRecord> SnapshotSteps() =>
        ThinkingSteps.Select(s => s.ToRecord()).ToArray();

    public IReadOnlyList<AgentPendingToolAction> SnapshotPendingActions() =>
        PendingActions.Select(p => p.ToModel()).ToArray();

    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(HasDisplayText));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(AccessibleName));
    }

    partial void OnStreamingAnswerTextChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(HasDisplayText));
        OnPropertyChanged(nameof(ShowStreamingAnswer));
        OnPropertyChanged(nameof(ShowRunningPlaceholder));
        OnPropertyChanged(nameof(AccessibleName));
    }

    partial void OnIsThinkingExpandedChanged(bool value) => NotifyExpandAllProps();

    partial void OnIsRunningChanged(bool value) => NotifyHeaderProps();
    partial void OnIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(RoleLabel));
        NotifyHeaderProps();
    }
    partial void OnActivePhaseTextChanged(string value) => OnPropertyChanged(nameof(ThinkingToggleLabel));
    partial void OnLiveElapsedTextChanged(string value)
    {
        OnPropertyChanged(nameof(StepCountBadge));
        OnPropertyChanged(nameof(HasStepCountBadge));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
    }

    private void NotifyExpandAllProps()
    {
        OnPropertyChanged(nameof(CanExpandAllSteps));
        OnPropertyChanged(nameof(AreAllStepsExpanded));
        OnPropertyChanged(nameof(ExpandAllStepsLabel));
    }

    private void NotifyPendingProps()
    {
        OnPropertyChanged(nameof(HasPendingActions));
        OnPropertyChanged(nameof(HasUnresolvedPendingActions));
        OnPropertyChanged(nameof(UnresolvedPendingCount));
        OnPropertyChanged(nameof(CanConfirmAllPending));
        OnPropertyChanged(nameof(PendingActionSummary));
    }

    private void NotifyHeaderProps()
    {
        OnPropertyChanged(nameof(HasThinkingSteps));
        OnPropertyChanged(nameof(HasThinking));
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(HasPendingActions));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(HasDisplayText));
        OnPropertyChanged(nameof(ShowStreamingAnswer));
        OnPropertyChanged(nameof(ShowFinalMarkdown));
        OnPropertyChanged(nameof(ShowRunningPlaceholder));
        OnPropertyChanged(nameof(StepCountBadge));
        OnPropertyChanged(nameof(HasStepCountBadge));
        OnPropertyChanged(nameof(ThinkingToggleLabel));
        NotifyExpandAllProps();
    }
}

internal static class AgentStepRecordExtensions
{
    public static bool IsToolCardCandidate(this AgentStepRecord step) =>
        !string.Equals(step.Kind, "reasoning", StringComparison.Ordinal);
}

/// <summary>流程预览里的单行结果：正常步骤用文字描述，第 N 步出错标红。</summary>
public sealed class AgentWorkflowPreviewLineViewModel
{
    public AgentWorkflowPreviewLineViewModel(AgentWorkflowPreviewLine line)
    {
        Index = line.Index;
        Text = line.Text;
        Irreversible = line.Irreversible;
        HasError = line.HasError;
    }

    public int Index { get; }
    public string Text { get; }
    public bool Irreversible { get; }
    public bool HasError { get; }

    public string Display => $"{Index}. {Text}";

    public string AccessibleName => $"第 {Index} 步：{Text}{(HasError ? "，需先修改" : "")}";
}

/// <summary>流程列表里的一行：点一下展开运行预览，右侧直接运行。</summary>
public sealed partial class AgentWorkflowRowViewModel : ObservableObject
{
    public AgentWorkflowRowViewModel(AgentWorkflow workflow, AgentWorkflowPreview preview, bool isSelected)
    {
        Id = workflow.Id;
        Name = workflow.Name;
        Description = workflow.Description;
        EnabledStepCount = workflow.EnabledStepCount;
        HasIrreversibleSteps = workflow.HasIrreversibleSteps;
        IsValid = preview.IsValid;
        Error = preview.Error;
        _isSelected = isSelected;

        PreviewLines = new ObservableCollection<AgentWorkflowPreviewLineViewModel>(
            preview.Lines.Select(line => new AgentWorkflowPreviewLineViewModel(line)));
    }

    public Guid Id { get; }

    public string Name { get; }

    public string Description { get; }

    public int EnabledStepCount { get; }

    public bool HasIrreversibleSteps { get; }

    public bool IsValid { get; }

    public string? Error { get; }

    public bool HasError => Error is not null;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public string MetaLine => HasIrreversibleSteps
        ? $"{EnabledStepCount} 步 · 含打开应用"
        : $"{EnabledStepCount} 步";

    public string AccessibleName => $"流程「{Name}」，{MetaLine}{(HasError ? "，需先修复错误" : "")}";

    public ObservableCollection<AgentWorkflowPreviewLineViewModel> PreviewLines { get; }

    [ObservableProperty] private bool _isSelected;

    /// <summary>选中即展开预览；列表里同一时间只展开一条。</summary>
    public bool IsExpanded => IsSelected;

    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(IsExpanded));
}

/// <summary>
/// 流程编辑器里的一步：可改参数、可停用、可调顺序。
/// 任何改动都会触发 <see cref="Changed"/>，让编辑器的运行预览跟着重算。
/// </summary>
public sealed partial class AgentWorkflowStepRowViewModel : ObservableObject
{
    public AgentWorkflowStepRowViewModel(AgentWorkflowStep step)
    {
        Id = step.Id;
        Kind = step.Kind;
        Tags = step.Tags;
        _argument = step.Argument;
        _isEnabled = step.Enabled;
    }

    public Guid Id { get; }

    public AgentWorkflowStepKind Kind { get; }

    public IReadOnlyList<string> Tags { get; }

    public string KindLabel => AgentWorkflowStep.GetKindLabel(Kind);

    public bool IsIrreversible => Kind == AgentWorkflowStepKind.OpenApp;

    [ObservableProperty] private string _argument;
    [ObservableProperty] private bool _isEnabled;

    /// <summary>参数或启用状态变了。</summary>
    public event Action? Changed;

    public AgentWorkflowStep ToStep() => new(Id, Kind, (Argument ?? string.Empty).Trim(), Tags, IsEnabled);

    partial void OnArgumentChanged(string value) => Changed?.Invoke();

    partial void OnIsEnabledChanged(bool value) => Changed?.Invoke();
}
