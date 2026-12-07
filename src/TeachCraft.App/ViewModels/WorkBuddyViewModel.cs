using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Persistence;
using TeachCraft.Core.Integrations;

namespace TeachCraft.App.ViewModels;

public sealed record WorkBuddyActivityRowViewModel(
    string TimeLabel,
    string Tag,
    string TargetLabel,
    string OutcomeText,
    IBrush PillBackground,
    IBrush PillForeground,
    Guid? PageId = null)
{
    public string DisplayLine => $"{TimeLabel}  [{Tag}] {TargetLabel}：{OutcomeText}";
}

public sealed record WorkBuddyStageStepViewModel(
    string IndexText,
    string Label,
    bool IsDone,
    bool IsActive,
    IBrush BadgeBackground,
    IBrush BadgeBorder,
    IBrush TextBrush);

public sealed record WorkBuddyWorkerBadgeViewModel(
    string WorkerId,
    string TargetLabel,
    string StatusText,
    IBrush DotBrush,
    IBrush CardBackground,
    IBrush CardBorder,
    IBrush TextForeground,
    Guid? PageId = null)
{
    public string Display => $"{WorkerId} · {TargetLabel}：{StatusText}";
}

/// <summary>
/// 侧栏「WorkBuddy」抽屉与主窗口底部 Agent 实时监控状态机。
/// 只读探测、实时信号监听与用户点击写入都在本机完成；构造与打开面板不修改磁盘、不唤起外部程序、不访问网络。
/// </summary>
public sealed partial class WorkBuddyViewModel : ObservableObject, IDisposable
{
    private const string DefaultBanner = "一键把本机知微与辑册接入 Tencent WorkBuddy：自动合并 mcp.json 并释放教学助手技能，不用手动导入。";

    private static readonly IBrush DotRunningBrush = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush DotSuccessBrush = new ImmutableSolidColorBrush(Color.Parse("#5A7A4B"));
    private static readonly IBrush DotErrorBrush = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    private static readonly IBrush PillNeutralBg = new ImmutableSolidColorBrush(Color.Parse("#F3F0E8"));
    private static readonly IBrush PillNeutralFg = new ImmutableSolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush PillSuccessBg = new ImmutableSolidColorBrush(Color.Parse("#EFF4EC"));
    private static readonly IBrush PillSuccessFg = new ImmutableSolidColorBrush(Color.Parse("#446038"));
    private static readonly IBrush PillWarningBg = new ImmutableSolidColorBrush(Color.Parse("#FBF0EA"));
    private static readonly IBrush PillWarningFg = new ImmutableSolidColorBrush(Color.Parse("#8F3F2E"));
    private static readonly IBrush PillErrorBg = new ImmutableSolidColorBrush(Color.Parse("#F7E8E5"));
    private static readonly IBrush PillErrorFg = new ImmutableSolidColorBrush(Color.Parse("#A34A36"));

    private static readonly IBrush StageDoneBorder = new ImmutableSolidColorBrush(Color.Parse("#B8CCA9"));
    private static readonly IBrush StageActiveBorder = new ImmutableSolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush StagePendingBorder = new ImmutableSolidColorBrush(Color.Parse("#E2DCCC"));
    private static readonly IBrush StagePendingFg = new ImmutableSolidColorBrush(Color.Parse("#7C766A"));
    private static readonly IBrush WorkerCardBg = new ImmutableSolidColorBrush(Color.Parse("#FFF9F4"));
    private static readonly IBrush WorkerCardBorder = new ImmutableSolidColorBrush(Color.Parse("#EAC3AF"));

    private readonly WorkBuddyIntegrator _integrator;
    private readonly ExternalBatchSyncSignalStore? _activityStoreOverride;
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _debounceTimer;
    private DateTimeOffset? _lastSeenSignalAtUtc;
    private DateTimeOffset? _dismissedSignalAtUtc;

    public WorkBuddyViewModel(
        WorkBuddyIntegrator? integrator = null,
        ExternalBatchSyncSignalStore? activityStoreOverride = null)
    {
        _integrator = integrator ?? new WorkBuddyIntegrator();
        _activityStoreOverride = activityStoreOverride;
        _mcpSnippet = _integrator.BuildMcpSnippetJson();
    }

    public WorkBuddyStatus? Status { get; private set; }

    [ObservableProperty] private string _statusBanner = DefaultBanner;
    [ObservableProperty] private bool _hasWarning;
    [ObservableProperty] private string _clientDetectText = "尚未检测（打开面板后自动刷新）";
    [ObservableProperty] private string _mcpStatusText = "未配置";
    [ObservableProperty] private string _skillStatusText = "未安装";
    [ObservableProperty] private string _configRootText = string.Empty;
    [ObservableProperty] private string _teachCraftPathText = string.Empty;
    [ObservableProperty] private string _primaryActionText = "一键接入并打开 WorkBuddy";
    [ObservableProperty] private string _mcpSnippet = string.Empty;
    [ObservableProperty] private bool _canLaunchOnly;
    [ObservableProperty] private bool _canRemove;

    // ----------------------------- Agent 实时活动监控 -----------------------------

    [ObservableProperty] private bool _hasLiveActivity;
    [ObservableProperty] private bool _isAgentRunning;
    [ObservableProperty] private bool _isAgentIndeterminate;
    [ObservableProperty] private int _agentProgressPercent;
    [ObservableProperty] private string _agentProgressText = string.Empty;
    [ObservableProperty] private string _agentParallelBadge = string.Empty;
    [ObservableProperty] private bool _hasParallelBadge;
    [ObservableProperty] private string _agentStepTitle = string.Empty;
    [ObservableProperty] private string _agentFocusLabel = string.Empty;
    [ObservableProperty] private bool _hasAgentFocusLabel;
    [ObservableProperty] private string _agentSummaryText = string.Empty;
    [ObservableProperty] private string _agentUpdatedTimeText = string.Empty;
    [ObservableProperty] private bool _agentHasHomeworkBatch;
    [ObservableProperty] private IBrush _agentStatusDotBrush = DotSuccessBrush;
    [ObservableProperty] private int _agentBarCorrectCount;
    [ObservableProperty] private int _agentBarPartialCount;
    [ObservableProperty] private int _agentBarIncorrectCount;
    [ObservableProperty] private int _agentBarOtherCount;
    [ObservableProperty] private int _agentBarPendingCount;
    [ObservableProperty] private string _agentBreakdownSummary = string.Empty;

    public ObservableCollection<WorkBuddyStageStepViewModel> AgentStages { get; } = [];
    public ObservableCollection<WorkBuddyWorkerBadgeViewModel> AgentWorkers { get; } = [];
    public ObservableCollection<WorkBuddyWorkerBadgeViewModel> CompactAgentWorkers { get; } = [];
    public ObservableCollection<WorkBuddyActivityRowViewModel> AgentTimeline { get; } = [];
    public ObservableCollection<WorkBuddyActivityRowViewModel> CompactAgentTimeline { get; } = [];

    public bool HasAgentStages => AgentStages.Count > 0;
    public bool HasAgentWorkers => AgentWorkers.Count > 0;
    public bool HasAgentTimeline => AgentTimeline.Count > 0;
    public bool HasAgentBreakdownBar =>
        AgentBarCorrectCount + AgentBarPartialCount + AgentBarIncorrectCount + AgentBarOtherCount + AgentBarPendingCount > 0;
    public bool HasAgentBreakdownSummary => !string.IsNullOrEmpty(AgentBreakdownSummary);
    public string SidebarBadgeText => IsAgentRunning ? "运行中" : HasLiveActivity ? "实时" : "一键";

    partial void OnHasLiveActivityChanged(bool value) => OnPropertyChanged(nameof(SidebarBadgeText));
    partial void OnIsAgentRunningChanged(bool value) => OnPropertyChanged(nameof(SidebarBadgeText));
    partial void OnAgentBarCorrectCountChanged(int value) => OnPropertyChanged(nameof(HasAgentBreakdownBar));
    partial void OnAgentBarPartialCountChanged(int value) => OnPropertyChanged(nameof(HasAgentBreakdownBar));
    partial void OnAgentBarIncorrectCountChanged(int value) => OnPropertyChanged(nameof(HasAgentBreakdownBar));
    partial void OnAgentBarOtherCountChanged(int value) => OnPropertyChanged(nameof(HasAgentBreakdownBar));
    partial void OnAgentBarPendingCountChanged(int value) => OnPropertyChanged(nameof(HasAgentBreakdownBar));
    partial void OnAgentBreakdownSummaryChanged(string value) => OnPropertyChanged(nameof(HasAgentBreakdownSummary));

    public void Refresh()
    {
        var status = _integrator.InspectStatus();
        ApplyStatus(status);
        if (!HasWarning && string.IsNullOrWhiteSpace(StatusBanner))
            StatusBanner = DefaultBanner;
    }

    public WorkBuddyOutcome InstallAndLaunch()
    {
        var outcome = _integrator.InstallAndLaunch();
        ApplyStatus(outcome.Status, preserveWarningBanner: !outcome.Success);
        StatusBanner = outcome.Message;
        HasWarning = !outcome.Success;
        return outcome;
    }

    public WorkBuddyOutcome InstallOnly()
    {
        var outcome = _integrator.Install();
        ApplyStatus(outcome.Status, preserveWarningBanner: !outcome.Success);
        StatusBanner = outcome.Message;
        HasWarning = !outcome.Success;
        return outcome;
    }

    public WorkBuddyOutcome LaunchOnly()
    {
        var outcome = _integrator.LaunchOnly();
        ApplyStatus(outcome.Status, preserveWarningBanner: !outcome.Success);
        StatusBanner = outcome.Message;
        HasWarning = !outcome.Success;
        return outcome;
    }

    public WorkBuddyOutcome RemoveIntegration()
    {
        var outcome = _integrator.Remove();
        ApplyStatus(outcome.Status, preserveWarningBanner: !outcome.Success);
        StatusBanner = outcome.Message;
        HasWarning = !outcome.Success;
        return outcome;
    }

    public void StartActivityWatcher()
    {
        if (_watcher is not null) return;

        var store = _activityStoreOverride ?? ExternalBatchSyncSignalStore.CreateDefault();
        try
        {
            Directory.CreateDirectory(store.BatchesDirectory);
            var watcher = new FileSystemWatcher(store.BatchesDirectory)
            {
                IncludeSubdirectories = false,
                Filter = ExternalBatchSyncSignalStore.SignalFileName,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };

            void ScheduleRefresh(object? _, FileSystemEventArgs __)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_watcher is null) return;
                    _debounceTimer ??= BuildDebounceTimer();
                    _debounceTimer.Stop();
                    _debounceTimer.Start();
                });
            }

            watcher.Changed += ScheduleRefresh;
            watcher.Created += ScheduleRefresh;
            watcher.Renamed += (s, e) => ScheduleRefresh(s, e);
            _watcher = watcher;

            // 若开启窗口时已有近期活跃或刚写入的活动信号，立即同步展示一次（跳过超过 2 小时的陈旧信号）。
            TryRefreshLiveActivity(maxAgeWhenColdStart: TimeSpan.FromHours(2));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }

    public void StopActivityWatcher()
    {
        _debounceTimer?.Stop();
        _debounceTimer = null;
        if (_watcher is { } watcher)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            _watcher = null;
        }
    }

    public void Dispose() => StopActivityWatcher();

    private DispatcherTimer BuildDebounceTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            TryRefreshLiveActivity();
        };
        return timer;
    }

    public bool TryRefreshLiveActivity(TimeSpan? maxAgeWhenColdStart = null)
    {
        var store = _activityStoreOverride ?? ExternalBatchSyncSignalStore.CreateDefault();
        var signal = store.TryRead();
        if (signal is null) return false;

        if (_lastSeenSignalAtUtc is null && maxAgeWhenColdStart is { } maxAge
            && DateTimeOffset.UtcNow - signal.UpdatedAtUtc > maxAge)
        {
            return false;
        }

        if (_lastSeenSignalAtUtc is { } last && signal.UpdatedAtUtc <= last)
            return false;

        if (_dismissedSignalAtUtc is { } dismissed && signal.UpdatedAtUtc <= dismissed)
            return false;

        ApplyLiveActivity(signal);
        return true;
    }

    public void ApplyLiveActivity(ExternalBatchSyncSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        _lastSeenSignalAtUtc = signal.UpdatedAtUtc;

        var running = signal.IsRunning || signal.Action is "match-progress" or "grade-progress" or "tool-progress";
        IsAgentRunning = running;
        HasLiveActivity = true;

        if (signal.TotalCount > 0)
        {
            IsAgentIndeterminate = false;
            AgentProgressPercent = Math.Clamp((int)Math.Round(signal.CompletedCount * 100.0 / signal.TotalCount), 0, 100);
            AgentProgressText = $"{signal.CompletedCount} / {signal.TotalCount} · {AgentProgressPercent}%";
        }
        else
        {
            IsAgentIndeterminate = running;
            AgentProgressPercent = running ? 0 : 100;
            AgentProgressText = running ? "执行中…" : string.Empty;
        }

        HasParallelBadge = signal.ParallelAgentCount > 0;
        AgentParallelBadge = signal.ParallelAgentCount > 0 ? $"{signal.ParallelAgentCount} 路子代理并行" : string.Empty;

        AgentStepTitle = !string.IsNullOrWhiteSpace(signal.CurrentStepTitle)
            ? signal.CurrentStepTitle
            : signal.Action switch
            {
                "match-progress" => "WorkBuddy 正在并行识别姓名",
                "grade-progress" => "WorkBuddy 正在并行 AI 批改",
                "match" => "WorkBuddy AI 匹配已实时同步",
                "grade" => "WorkBuddy AI 批改已实时同步",
                _ => "WorkBuddy Agent 实时协同",
            };

        AgentFocusLabel = signal.CurrentFocusLabel ?? string.Empty;
        HasAgentFocusLabel = !string.IsNullOrWhiteSpace(AgentFocusLabel);
        AgentSummaryText = signal.SummaryText;
        AgentUpdatedTimeText = signal.UpdatedAtUtc.ToLocalTime().ToString("HH:mm:ss");
        AgentHasHomeworkBatch = signal.BatchId != Guid.Empty;
        AgentStatusDotBrush = signal.Phase == "error"
            ? DotErrorBrush
            : running
                ? DotRunningBrush
                : DotSuccessBrush;

        AgentTimeline.Clear();
        CompactAgentTimeline.Clear();
        if (signal.RecentEntries is { Count: > 0 } entries)
        {
            foreach (var entry in entries)
            {
                var row = ToRow(entry);
                AgentTimeline.Add(row);
                if (CompactAgentTimeline.Count < 3)
                    CompactAgentTimeline.Add(row);
            }
        }
        OnPropertyChanged(nameof(HasAgentTimeline));

        PopulateStagesAndWorkers(signal, running);
        PopulateBreakdownBar(signal);
    }

    public void DismissLiveActivity()
    {
        _dismissedSignalAtUtc = _lastSeenSignalAtUtc ?? DateTimeOffset.UtcNow;
        IsAgentRunning = false;
        HasLiveActivity = false;
        AgentStages.Clear();
        AgentWorkers.Clear();
        CompactAgentWorkers.Clear();
        AgentTimeline.Clear();
        CompactAgentTimeline.Clear();
        AgentBarCorrectCount = 0;
        AgentBarPartialCount = 0;
        AgentBarIncorrectCount = 0;
        AgentBarOtherCount = 0;
        AgentBarPendingCount = 0;
        AgentBreakdownSummary = string.Empty;
        OnPropertyChanged(nameof(HasAgentStages));
        OnPropertyChanged(nameof(HasAgentWorkers));
        OnPropertyChanged(nameof(HasAgentTimeline));
        OnPropertyChanged(nameof(HasAgentBreakdownBar));
    }

    private void PopulateStagesAndWorkers(ExternalBatchSyncSignal signal, bool running)
    {
        AgentStages.Clear();
        var activeStage = signal.Phase switch
        {
            "reading" => 0,
            "cropping" => 1,
            "matching" or "grading" or "tool" => 2,
            "done" => 3,
            "error" => 2,
            _ => running ? 2 : 3,
        };
        if (!running && signal.Phase != "error")
            activeStage = 3;

        var stepDefs = new (string Index, string Label)[]
        {
            ("1", "读批次"),
            ("2", "裁区域"),
            ("3", signal.Action is "grade" or "grade-progress" ? "并行批改" : "并行识别"),
            ("4", "实时同步"),
        };

        for (var i = 0; i < stepDefs.Length; i++)
        {
            var (idx, label) = stepDefs[i];
            var isDone = !running && signal.Phase != "error" ? true : i < activeStage;
            var isActive = running && i == activeStage;
            var isErr = signal.Phase == "error" && i == activeStage;

            var bg = isErr ? PillErrorBg : isDone ? PillSuccessBg : isActive ? PillWarningBg : PillNeutralBg;
            var border = isErr ? DotErrorBrush : isDone ? StageDoneBorder : isActive ? StageActiveBorder : StagePendingBorder;
            var fg = isErr ? PillErrorFg : isDone ? PillSuccessFg : isActive ? PillWarningFg : StagePendingFg;
            var badgeText = isDone && !isActive ? "✓" : idx;
            AgentStages.Add(new WorkBuddyStageStepViewModel(badgeText, label, isDone, isActive, bg, border, fg));
        }
        OnPropertyChanged(nameof(HasAgentStages));

        AgentWorkers.Clear();
        CompactAgentWorkers.Clear();
        if (signal.Workers is { Count: > 0 } workers)
        {
            foreach (var w in workers)
            {
                if (w is null) continue;
                var pill = ToWorkerBadge(w);
                AgentWorkers.Add(pill);
                if (CompactAgentWorkers.Count < 4)
                    CompactAgentWorkers.Add(pill);
            }
        }
        else if (running && signal.ParallelAgentCount > 0)
        {
            var lanes = Math.Min(4, signal.ParallelAgentCount);
            var status = signal.Action == "grade-progress" ? "并发批改分片" : "并发识别分片";
            var target = string.IsNullOrWhiteSpace(signal.CurrentFocusLabel) ? "分配作业页" : signal.CurrentFocusLabel;
            for (var i = 0; i < lanes; i++)
            {
                var pill = new WorkBuddyWorkerBadgeViewModel(
                    $"W{i + 1}", target, status, DotRunningBrush, WorkerCardBg, WorkerCardBorder, PillWarningFg);
                AgentWorkers.Add(pill);
                CompactAgentWorkers.Add(pill);
            }
        }
        OnPropertyChanged(nameof(HasAgentWorkers));
    }

    private void PopulateBreakdownBar(ExternalBatchSyncSignal signal)
    {
        if (signal.MatchedCount > 0 || signal.SuggestedCount > 0 || signal.UnmatchedCount > 0 ||
            signal.Action is "match" or "match-progress")
        {
            var matched = Math.Max(0, signal.MatchedCount);
            var suggested = Math.Max(0, signal.SuggestedCount);
            var unmatched = Math.Max(0, signal.UnmatchedCount);
            var handled = matched + suggested + unmatched;
            var pending = signal.TotalCount > handled ? signal.TotalCount - handled : 0;

            AgentBarCorrectCount = matched;
            AgentBarPartialCount = suggested;
            AgentBarIncorrectCount = 0;
            AgentBarOtherCount = unmatched;
            AgentBarPendingCount = pending;
            AgentBreakdownSummary = $"直接匹配 {matched} · 待确认 {suggested} · 未匹配 {unmatched}";
            return;
        }

        if (signal.GradedCount > 0 || signal.Action is "grade" or "grade-progress")
        {
            var graded = Math.Max(0, signal.GradedCount);
            var total = Math.Max(graded, signal.TotalCount);
            AgentBarCorrectCount = graded;
            AgentBarPartialCount = 0;
            AgentBarIncorrectCount = 0;
            AgentBarOtherCount = 0;
            AgentBarPendingCount = Math.Max(0, total - graded);
            AgentBreakdownSummary = total > 0 ? $"已批改 {graded} / {total} 页" : $"已批改 {graded} 页";
            return;
        }

        AgentBarCorrectCount = 0;
        AgentBarPartialCount = 0;
        AgentBarIncorrectCount = 0;
        AgentBarOtherCount = 0;
        AgentBarPendingCount = 0;
        AgentBreakdownSummary = string.Empty;
    }

    private static WorkBuddyWorkerBadgeViewModel ToWorkerBadge(ExternalSubagentWorker worker)
    {
        var (dot, bg, border, fg) = worker.State switch
        {
            "done" => (DotSuccessBrush, PillSuccessBg, StageDoneBorder, PillSuccessFg),
            "warning" => (DotRunningBrush, PillWarningBg, StageActiveBorder, PillWarningFg),
            "error" => (DotErrorBrush, PillErrorBg, DotErrorBrush, PillErrorFg),
            _ => (DotRunningBrush, WorkerCardBg, WorkerCardBorder, PillWarningFg),
        };
        return new WorkBuddyWorkerBadgeViewModel(
            worker.WorkerId,
            worker.TargetLabel,
            worker.StatusText,
            dot,
            bg,
            border,
            fg,
            worker.PageId);
    }

    public static WorkBuddyActivityRowViewModel ToRow(ExternalActivityEntry entry)
    {
        var (bg, fg) = entry.Tone switch
        {
            "success" => (PillSuccessBg, PillSuccessFg),
            "warning" => (PillWarningBg, PillWarningFg),
            "error" => (PillErrorBg, PillErrorFg),
            _ => (PillNeutralBg, PillNeutralFg),
        };
        return new WorkBuddyActivityRowViewModel(
            entry.TimeLabel,
            entry.Tag,
            entry.TargetLabel,
            entry.OutcomeText,
            bg,
            fg,
            entry.PageId);
    }

    private void ApplyStatus(WorkBuddyStatus status, bool preserveWarningBanner = false)
    {
        Status = status;
        ConfigRootText = status.ConfigRoot;
        TeachCraftPathText = status.CurrentTeachCraftCommand;
        McpSnippet = _integrator.BuildMcpSnippetJson();

        ClientDetectText = status.IsWorkBuddyDetected
            ? (!string.IsNullOrWhiteSpace(status.WorkBuddyExecutablePath)
                ? $"已检测到客户端（{status.WorkBuddyExecutablePath}）"
                : "已检测到 workbuddy:// 启动协议")
            : "未检测到已安装的 WorkBuddy（仍可先写入配置）";

        McpStatusText = !string.IsNullOrEmpty(status.ConfigReadWarning)
            ? $"存在读取警告：{status.ConfigReadWarning}"
            : status.IsMcpConfigured
                ? (status.IsConfiguredCommandStale ? "已配置 · 程序路径待更新" : "已配置 · 指向当前知微")
                : "未配置";

        SkillStatusText = status.IsSkillInstalled
            ? (status.IsSkillOutdated ? "已安装 · 有新版教学技能可更新" : "已安装 · teachcraft-assistant")
            : "未安装";

        CanLaunchOnly = status.IsWorkBuddyDetected;
        CanRemove = status.IsMcpConfigured || status.IsSkillInstalled;

        if (!status.IsWorkBuddyDetected)
        {
            PrimaryActionText = status.IsFullyConfigured
                ? "重新写入 WorkBuddy 本机配置"
                : "一键写入本机 WorkBuddy 配置";
        }
        else if (status.IsFullyConfigured)
        {
            PrimaryActionText = "更新配置并打开 WorkBuddy";
        }
        else if (status.IsConfiguredCommandStale)
        {
            PrimaryActionText = "修复路径并打开 WorkBuddy";
        }
        else if (status.IsSkillOutdated)
        {
            PrimaryActionText = "更新教学技能并打开 WorkBuddy";
        }
        else
        {
            PrimaryActionText = "一键接入并打开 WorkBuddy";
        }

        if (!preserveWarningBanner)
        {
            if (!string.IsNullOrEmpty(status.ConfigReadWarning))
            {
                StatusBanner = status.ConfigReadWarning;
                HasWarning = true;
            }
            else if (status.IsFullyConfigured)
            {
                StatusBanner = "知微 MCP 与教学助手技能均已就绪，可直接点击上方按钮打开 WorkBuddy。";
                HasWarning = false;
            }
            else
            {
                StatusBanner = DefaultBanner;
                HasWarning = false;
            }
        }
    }
}
