using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

/// <summary>右侧工作区面板的三个分组。</summary>
public enum AgentInspectorTab
{
    Memories,
    Tasks,
    Workflows,
}

/// <summary>输入框上方的快捷命令；模型已启用时切换为 AI 工具协作提示，未启用时保持本机指令。</summary>
public sealed record AgentQuickCommand(
    string Label,
    string InsertText,
    string? ExampleSentence = null,
    string? IconPathData = null,
    string? AiInsertText = null,
    string? AiExampleSentence = null,
    string? ActiveExample = null)
{
    public string DisplayExample => !string.IsNullOrEmpty(ActiveExample)
        ? ActiveExample
        : ExampleSentence ?? string.Empty;
}

/// <summary>
/// 主界面「知微 Agent」工作台的视图模型：会话、记忆库、任务清单与流程编排。
///
/// 命令由 <see cref="AgentCommandEngine"/> 优先在本机解析，不发起网络请求。
/// 只有在设置里显式打开「启用模型连接」并保存了合法接口地址、模型与密钥之后，
/// 本地命令之外的输入才会交给模型；关闭时既不构造请求也不建立连接。
/// </summary>
public sealed partial class AgentViewModel : ObservableObject
{
    private readonly IAgentWorkspaceStore _store;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string, string?>? _openApp;
    private readonly Func<string, AgentAppSummary?>? _readAppSummary;
    private readonly IAgentModelSettingsStore _modelSettingsStore;
    private readonly IAgentSecretStore _secretStore;
    private readonly IAgentModelClient _modelClient;
    private readonly IAgentModelHubStore _modelHubStore;
    private readonly IAgentProfileSecretStore _profileSecretStore;
    private readonly AgentToolExecutor _toolExecutor;
    private readonly Func<Action, Task>? _customRunOnUiAsync;
    private readonly Action<Action>? _customRunOnUiPost;

    private readonly object _generationLock = new();
    private CancellationTokenSource? _activeGenerationCts;
    private long _activeGenerationId;
    private DispatcherTimer? _liveClockTimer;
    private Func<AgentToolConfirmationRequest, Task<bool>>? _confirmToolAsync;

    private AgentWorkspace _workspace;
    private AgentSessionRowViewModel? _selectedSession;
    private bool _syncing;

    /// <param name="store">工作区存储；注入即视为测试 / 走查，模型设置与密钥一并走内存，绝不碰本机文件。</param>
    /// <param name="modelSettingsStore">模型连接设置存储，缺省随 <paramref name="store"/> 的形态决定。</param>
    /// <param name="secretStore">API Key 存储，缺省随 <paramref name="store"/> 的形态决定。</param>
    /// <param name="modelClient">模型客户端，只有开关打开且配置齐全时才会被调用。</param>
    /// <param name="modelHubStore">多供应商与子代理配置中心存储。</param>
    /// <param name="profileSecretStore">按供应商档案隔离的加密密钥仓库。</param>
    public AgentViewModel(
        IAgentWorkspaceStore? store = null,
        Func<DateTimeOffset>? now = null,
        Func<string, string?>? openApp = null,
        IAgentModelSettingsStore? modelSettingsStore = null,
        IAgentSecretStore? secretStore = null,
        IAgentModelClient? modelClient = null,
        IAgentModelHubStore? modelHubStore = null,
        IAgentProfileSecretStore? profileSecretStore = null,
        Func<Action, Task>? runOnUiAsync = null,
        Action<Action>? runOnUiPost = null,
        Func<AgentToolConfirmationRequest, Task<bool>>? confirmToolAsync = null,
        Func<string, AgentAppSummary?>? readAppSummary = null)
    {
        _store = store ?? new FileAgentWorkspaceStore();
        _now = now ?? (() => DateTimeOffset.Now);
        _openApp = openApp;
        _readAppSummary = readAppSummary;
        _customRunOnUiAsync = runOnUiAsync;
        _customRunOnUiPost = runOnUiPost;
        _confirmToolAsync = confirmToolAsync;

        var isolated = store is not null
            || modelSettingsStore is not null
            || secretStore is not null
            || modelHubStore is not null
            || profileSecretStore is not null;
        _modelSettingsStore = modelSettingsStore
            ?? (isolated ? new InMemoryAgentModelSettingsStore() : new FileAgentModelSettingsStore());
        _secretStore = secretStore
            ?? (isolated ? new InMemoryAgentSecretStore() : new FileAgentSecretStore());
        _modelClient = modelClient ?? new OpenAiCompatibleAgentModelClient();
        _modelHubStore = modelHubStore
            ?? (isolated ? new InMemoryAgentModelHubStore() : new FileAgentModelHubStore());
        _profileSecretStore = profileSecretStore
            ?? (isolated ? new InMemoryAgentProfileSecretStore() : new FileAgentProfileSecretStore());

        _toolExecutor = new AgentToolExecutor(this);

        var loaded = _store.Load();
        _workspace = loaded.Workspace;

        var startupPersistFailed = false;
        if (_workspace.Sessions.Count == 0)
        {
            var created = CreateSession();
            _workspace = _workspace with
            {
                Sessions = [created],
                ActiveSessionId = created.Id,
                UpdatedAt = _now(),
            };
            startupPersistFailed = !Persist();
        }

        ReloadModelSettings();
        RefreshAll();
        if (loaded.Error is not null)
            SetStatus(loaded.Error, error: true);
        else if (startupPersistFailed && SaveError is not null)
            SetStatus(SaveError, error: true);
        else if (loaded.MigratedFromSchema is { } fromSchema)
            SetStatus($"工作区已从 v{fromSchema} 升级到 v{AgentWorkspace.CurrentSchemaVersion}；会话、记忆与任务原样保留。");
        else
            SetStatus("本机工作台已就绪 · 本地存储");
    }

    /// <summary>只走内存的实例：工作区、模型设置与密钥都不碰本机文件，模型开关默认关闭，供设计器与走查使用。</summary>
    public static AgentViewModel CreateIsolated() => new(
        new InMemoryAgentWorkspaceStore(),
        now: null,
        openApp: null,
        new InMemoryAgentModelSettingsStore(),
        new InMemoryAgentSecretStore(),
        new OpenAiCompatibleAgentModelClient(),
        new InMemoryAgentModelHubStore(),
        new InMemoryAgentProfileSecretStore());

    // ----------------------------- 集合 -----------------------------
    public ObservableCollection<AgentSessionRowViewModel> Sessions { get; } = [];
    public ObservableCollection<AgentSessionRowViewModel> ArchivedSessions { get; } = [];
    public ObservableCollection<AgentTurnRowViewModel> Turns { get; } = [];
    public ObservableCollection<AgentMemoryRowViewModel> Memories { get; } = [];
    public ObservableCollection<AgentTaskRowViewModel> Tasks { get; } = [];
    public ObservableCollection<AgentWorkflowRowViewModel> Workflows { get; } = [];
    public ObservableCollection<AgentQuickModelOption> SessionModelOptions { get; } = [];
    public ObservableCollection<AgentQuickProfileOption> SessionProfileOptions { get; } = [];

    public event Action? StreamingUpdated;

    private static readonly IReadOnlyList<AgentQuickCommand> QuickCommandTemplates =
    [
        new("记住", "/记住 ", "记住 周三下午不排公开课",
            "M6,3.3 H12 Q14.2,3.3 14.2,5.5 V13.9 Q14.2,15.1 13.2,14.5 L9.7,12.4 Q9,12 8.3,12.4 L4.8,14.5 Q3.8,15.1 3.8,13.9 V5.5 Q3.8,3.3 6,3.3 Z",
            AiInsertText: "帮我整理要点并记住：",
            AiExampleSentence: "让 AI 提取标签并生成写入建议"),
        new("记忆", "/记忆 ", "看看记忆库里存了什么",
            "M6.8,4.6 H14 M6.8,9 H14 M6.8,13.4 H11.6 M4,4.6 H4.1 M4,9 H4.1 M4,13.4 H4.1",
            AiInsertText: "请检索并梳理我当前的记忆库",
            AiExampleSentence: "用 AI 检索、分类和回顾长期记忆（需开启共享上下文）"),
        new("任务", "/任务 ", "新建任务 打印下周座位表",
            "M6,3 H12 Q15,3 15,6 V12 Q15,15 12,15 H6 Q3,15 3,12 V6 Q3,3 6,3 Z M6.3,8.9 L8.3,10.8 Q8.7,11.2 9.1,10.7 L11.9,7",
            AiInsertText: "帮我拆解并新建待办任务：",
            AiExampleSentence: "让 AI 拆解步骤并生成待办建议"),
        new("流程", "/流程 列表", "看看有哪些流程可以一条指令跑完",
            "M4.6,3 H7.2 Q8,3 8.5,3.6 L9.4,4.7 H13.4 Q14.6,4.7 14.6,5.9 V12.1 Q14.6,13.3 13.4,13.3 H4.6 Q3.4,13.3 3.4,12.1 V4.2 Q3.4,3 4.6,3 Z M6.2,7.3 L7.6,8.7 L6.2,10.1 M8.6,10.1 H11.4",
            AiInsertText: "查看已有流程，并结合需求帮我起草一条新流程：",
            AiExampleSentence: "让 AI 结合工作台步骤起草流程"),
        new("总结", "/总结", "总结这次会话",
            "M5.9,3 H10.3 Q11,3 11.5,3.5 L13.8,5.8 Q14.3,6.3 14.3,7 V12.8 Q14.3,15 12.1,15 H5.9 Q3.7,15 3.7,12.8 V5.2 Q3.7,3 5.9,3 Z M10.9,3.3 V6.2 Q10.9,7 11.7,7 H14.1 M6.5,10 H11.5 M6.5,12.4 H9.8",
            AiInsertText: "请总结当前会话的重点与下一步待办建议",
            AiExampleSentence: "用 AI 总结会话与待办方向"),
        new("打开归位", "/打开 归位", "打开归位排座位",
            "M4.7,3 H5.9 Q7.6,3 7.6,4.7 V5.9 Q7.6,7.6 5.9,7.6 H4.7 Q3,7.6 3,5.9 V4.7 Q3,3 4.7,3 Z M12.1,3 H13.3 Q15,3 15,4.7 V5.9 Q15,7.6 13.3,7.6 H12.1 Q10.4,7.6 10.4,5.9 V4.7 Q10.4,3 12.1,3 Z M4.7,10.4 H5.9 Q7.6,10.4 7.6,12.1 V13.3 Q7.6,15 5.9,15 H4.7 Q3,15 3,13.3 V12.1 Q3,10.4 4.7,10.4 Z M12.1,10.4 H13.3 Q15,10.4 15,12.1 V13.3 Q15,15 13.3,15 H12.1 Q10.4,15 10.4,13.3 V12.1 Q10.4,10.4 12.1,10.4 Z",
            AiInsertText: "准备打开「归位」座位表，并给出排座注意事项建议",
            AiExampleSentence: "生成打开「归位」确认卡与建议"),
        new("帮助", "/帮助", "你能帮我做什么",
            "M5.6,5.9 C5.6,2.9 12.4,2.7 12.4,6.4 C12.4,8.9 9,9 9,11.4 M9,14.3 V14.5",
            AiInsertText: "介绍你可以协同处理的本地操作（所有改动需我确认后执行），并建议先做什么",
            AiExampleSentence: "查看当前模型状态与协同能力"),
    ];

    private IReadOnlyList<AgentQuickCommand> _quickCommands = QuickCommandTemplates;
    private IReadOnlyList<AgentQuickCommand> _homeQuickCommands = QuickCommandTemplates.Take(6).ToArray();

    public IReadOnlyList<AgentQuickCommand> QuickCommands => _quickCommands;
    public IReadOnlyList<AgentQuickCommand> HomeQuickCommands => _homeQuickCommands;
    public AgentQuickCommand HelpQuickCommand => _quickCommands[^1];

    private void RefreshQuickCommands()
    {
        var aiActive = IsModelActive;
        _quickCommands = QuickCommandTemplates
            .Select(cmd => cmd with
            {
                ActiveExample = aiActive && !string.IsNullOrEmpty(cmd.AiExampleSentence)
                    ? cmd.AiExampleSentence
                    : cmd.ExampleSentence,
            })
            .ToArray();
        _homeQuickCommands = _quickCommands.Take(6).ToArray();
        OnPropertyChanged(nameof(QuickCommands));
        OnPropertyChanged(nameof(HomeQuickCommands));
        OnPropertyChanged(nameof(HelpQuickCommand));
    }

    public string ActiveSessionTitle => _workspace.ActiveSession?.Title ?? "未命名会话";
    public bool HasTurns => Turns.Count > 0;
    private const int GreetingOnlyTurnCount = 1;
    public bool IsHomeEmpty => Turns.Count <= GreetingOnlyTurnCount;
    public bool HasMemories => Memories.Count > 0;
    public bool HasAnyMemories => _workspace.Memories.Count > 0;
    public bool IsMemorySearchActive => !string.IsNullOrWhiteSpace(MemorySearch);
    public bool ShowMemoryNoMatch => HasAnyMemories && !HasMemories;
    public bool HasTasks => Tasks.Count > 0;
    public int SessionCount => _workspace.Sessions.Count(s => !s.IsArchived);
    public int ArchivedCount => _workspace.Sessions.Count(s => s.IsArchived);
    public bool HasArchivedSessions => ArchivedCount > 0;
    public int MemoryCount => _workspace.Memories.Count;
    public int PinnedCount => _workspace.PinnedMemories.Count;
    public int OpenTaskCount => _workspace.OpenTaskCount;
    public int TotalTaskCount => Tasks.Count;
    public int WorkflowCount => Workflows.Count;
    public int TurnCount => _workspace.ActiveSession?.TurnCount ?? 0;

    public string SessionCountText => ArchivedCount > 0
        ? $"{SessionCount} 个活跃 · {ArchivedCount} 归档"
        : $"{SessionCount} 个会话";

    public string ArchivedCountText => $"已归档 ({ArchivedSessions.Count})";
    public bool ShowSessionFilter => _workspace.Sessions.Count >= 3 || HasArchivedSessions || !string.IsNullOrWhiteSpace(SessionSearch);
    public bool HasSessionSearch => !string.IsNullOrWhiteSpace(SessionSearch);
    public bool ShowSessionNoMatch => HasSessionSearch && Sessions.Count == 0 && ArchivedSessions.Count == 0;
    public bool ShowArchivedSection => HasSessionSearch ? ArchivedSessions.Count > 0 : HasArchivedSessions;

    private string _sessionSearch = string.Empty;
    public string SessionSearch
    {
        get => _sessionSearch;
        set
        {
            if (!SetProperty(ref _sessionSearch, value)) return;
            OnPropertyChanged(nameof(HasSessionSearch));
            OnPropertyChanged(nameof(ShowSessionFilter));
            RebuildSessions();
        }
    }
    public void ClearSessionSearch() => SessionSearch = string.Empty;

    private bool _isArchivedListExpanded;
    public bool IsArchivedListExpanded
    {
        get => _isArchivedListExpanded;
        set
        {
            if (!SetProperty(ref _isArchivedListExpanded, value)) return;
            OnPropertyChanged(nameof(ArchivedSectionChevronText));
        }
    }
    public string ArchivedSectionChevronText => IsArchivedListExpanded ? "收起 ▴" : "展开 ▾";
    public void ToggleArchivedList() => IsArchivedListExpanded = !IsArchivedListExpanded;

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanSend));
        }
    }
    public bool CanSend => HasInput && !IsBusy;

    private AgentQuickModelOption? _hoveredQuickModel;
    public AgentQuickModelOption? HoveredQuickModel
    {
        get => _hoveredQuickModel;
        set
        {
            if (ReferenceEquals(_hoveredQuickModel, value)) return;
            _hoveredQuickModel = value;
            OnPropertyChanged(nameof(HoveredQuickModel));
            OnPropertyChanged(nameof(HasHoveredQuickModel));
        }
    }
    public bool HasHoveredQuickModel => HoveredQuickModel is not null;

    public string ComposerModeHintText => IsModelActive
        ? "本地命令优先 · 自然对话将由已配置的模型协同（改动先确认，Ctrl+Enter 发送 / Enter 换行）"
        : "本机命令模式 · 不发起网络请求（Ctrl+Enter 发送 / Enter 换行）";

    public string MemoryCountText => PinnedCount > 0
        ? $"{MemoryCount} 条记忆 · {PinnedCount} 条常驻"
        : $"{MemoryCount} 条记忆";

    public string TaskCountText => OpenTaskCount > 0 ? $"{OpenTaskCount} 项未完成" : "没有未完成任务";
    public string TaskTotalText => Tasks.Count == 0 ? "0 项" : $"共 {Tasks.Count} 项";
    public string PinnedSummaryText => PinnedCount > 0 ? $"已带入 {PinnedCount} 条常驻记忆" : "暂无常驻记忆";
    public string OpenTaskSummaryText => OpenTaskCount > 0 ? $"{OpenTaskCount} 项待办" : "无待办";
    public string WorkflowSummaryText => WorkflowCount > 0 ? $"{WorkflowCount} 个流程" : "暂无流程";
    public string InspectorToggleLabel => OpenTaskCount > 0 ? $"工作区 · {OpenTaskCount}" : "工作区";

    public string ConnectionBadgeText => IsModelActive
        ? $"模型已连 · {ModelSettings.Model}"
        : "本机模式 · LOCAL ONLY";

    public string ActiveSessionSnapshotSummary
    {
        get
        {
            var ids = _workspace.ActiveSession?.MemorySnapshotIds ?? Array.Empty<Guid>();
            if (ids.Count == 0)
            {
                return PinnedCount > 0
                    ? "当前会话建档时未记录常驻快照（/清空 可按当前常驻重拍）"
                    : string.Empty;
            }

            var alive = ids.Count(id => _workspace.Memories.Any(m => m.Id == id));
            var deleted = ids.Count - alive;
            return deleted > 0
                ? $"会话快照：{ids.Count} 条常驻记忆（{deleted} 条已从右侧删去）"
                : $"会话快照：已定格 {ids.Count} 条常驻记忆";
        }
    }
    public bool HasActiveSessionSnapshot => !string.IsNullOrEmpty(ActiveSessionSnapshotSummary);

    private bool _isSidebarOpen = true;
    public bool IsSidebarOpen
    {
        get => _isSidebarOpen;
        set => SetProperty(ref _isSidebarOpen, value);
    }

    private bool _isInspectorOpen = true;
    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        set => SetProperty(ref _isInspectorOpen, value);
    }

    private AgentInspectorTab _activeInspectorTab = AgentInspectorTab.Memories;
    public AgentInspectorTab ActiveInspectorTab
    {
        get => _activeInspectorTab;
        set
        {
            if (!SetProperty(ref _activeInspectorTab, value)) return;
            OnPropertyChanged(nameof(IsMemoryInspectorActive));
            OnPropertyChanged(nameof(IsTaskInspectorActive));
            OnPropertyChanged(nameof(IsWorkflowInspectorActive));
        }
    }

    public bool IsMemoryInspectorActive => ActiveInspectorTab == AgentInspectorTab.Memories;
    public bool IsTaskInspectorActive => ActiveInspectorTab == AgentInspectorTab.Tasks;
    public bool IsWorkflowInspectorActive => ActiveInspectorTab == AgentInspectorTab.Workflows;
    public void ToggleSidebar() => IsSidebarOpen = !IsSidebarOpen;
    public void ToggleInspector() => IsInspectorOpen = !IsInspectorOpen;
    public void SelectInspectorTab(AgentInspectorTab tab)
    {
        ActiveInspectorTab = tab;
        IsInspectorOpen = true;
    }

    public string ThreadMetaText => IsModelActive
        ? $"{TurnCount} 条对话 · 本地命令之外的输入会发给模型「{ModelSettings.Model}」"
        : $"{TurnCount} 条对话 · 命令在本机解析，不发起网络请求";

    public string StoragePath => _store.RootDirectory;

    private string _input = string.Empty;
    public string Input
    {
        get => _input;
        set
        {
            if (!SetProperty(ref _input, value)) return;
            OnPropertyChanged(nameof(HasInput));
            OnPropertyChanged(nameof(CanSend));
        }
    }
    public bool HasInput => !string.IsNullOrWhiteSpace(Input);

    private string _newMemoryText = string.Empty;
    public string NewMemoryText { get => _newMemoryText; set => SetProperty(ref _newMemoryText, value); }

    private string _newMemoryTagsText = string.Empty;
    public string NewMemoryTagsText { get => _newMemoryTagsText; set => SetProperty(ref _newMemoryTagsText, value); }

    private bool _newMemoryPinned;
    public bool NewMemoryPinned { get => _newMemoryPinned; set => SetProperty(ref _newMemoryPinned, value); }

    private string _newTaskText = string.Empty;
    public string NewTaskText { get => _newTaskText; set => SetProperty(ref _newTaskText, value); }

    private string _memorySearch = string.Empty;
    public string MemorySearch
    {
        get => _memorySearch;
        set
        {
            if (!SetProperty(ref _memorySearch, value)) return;
            RefreshMemories();
            OnPropertyChanged(nameof(HasMemories));
            if (!string.IsNullOrWhiteSpace(value))
                SelectInspectorTab(AgentInspectorTab.Memories);
        }
    }

    private string _renameDraft = string.Empty;
    public string RenameDraft { get => _renameDraft; set => SetProperty(ref _renameDraft, value); }

    private bool _isMemoryComposerOpen;
    public bool IsMemoryComposerOpen
    {
        get => _isMemoryComposerOpen;
        set
        {
            if (!SetProperty(ref _isMemoryComposerOpen, value)) return;
            OnPropertyChanged(nameof(MemoryComposerLabel));
        }
    }
    public string MemoryComposerLabel => IsMemoryComposerOpen ? "收起" : "新增记忆";
    public void ToggleMemoryComposer()
    {
        IsMemoryComposerOpen = !IsMemoryComposerOpen;
        if (IsMemoryComposerOpen)
            SelectInspectorTab(AgentInspectorTab.Memories);
    }

    private bool _isRenamingSession;
    public bool IsRenamingSession { get => _isRenamingSession; set => SetProperty(ref _isRenamingSession, value); }

    public void BeginRenameSession()
    {
        RenameDraft = ActiveSessionTitle;
        IsRenamingSession = true;
    }

    public void CancelRenameSession()
    {
        RenameDraft = string.Empty;
        IsRenamingSession = false;
    }

    public void ClearMemorySearch() => MemorySearch = string.Empty;

    public void UseQuickCommand(AgentQuickCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Input = IsModelActive && !string.IsNullOrEmpty(command.AiInsertText)
            ? command.AiInsertText
            : command.InsertText;
    }

    public void SetConfirmToolHandler(Func<AgentToolConfirmationRequest, Task<bool>>? handler)
        => _confirmToolAsync = handler;

    internal Task RunOnUiAsync(Action action)
    {
        if (_customRunOnUiAsync is not null)
            return _customRunOnUiAsync(action);

        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    internal void RunOnUiPost(Action action)
    {
        if (_customRunOnUiPost is not null)
        {
            _customRunOnUiPost(action);
            return;
        }

        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    private void NotifyTurnCollectionProps()
    {
        OnPropertyChanged(nameof(HasTurns));
        OnPropertyChanged(nameof(IsHomeEmpty));
        OnPropertyChanged(nameof(TurnCount));
        OnPropertyChanged(nameof(ThreadMetaText));
        OnPropertyChanged(nameof(ActiveSessionTitle));
        OnPropertyChanged(nameof(ActiveSessionSnapshotSummary));
        OnPropertyChanged(nameof(HasActiveSessionSnapshot));
    }

    /// <summary>把一份算好的工作区落盘：成功才刷新并生效，失败整次回滚并保留草稿状态。</summary>
    private bool TryCommitWorkspace(AgentWorkspace next, string failurePrefix)
    {
        var original = _workspace;
        _workspace = next;
        if (Persist())
        {
            RefreshAll();
            return true;
        }

        var error = SaveError ?? "保存 Agent 工作区失败。";
        _workspace = original;
        RefreshAll();
        SetStatus($"{failurePrefix}：{error}", error: true);
        return false;
    }

    public void RefreshAll()
    {
        RebuildSessions();
        RefreshTurns();
        RefreshMemories();
        RefreshTasks();
        RefreshWorkflows();
        NotifyStats();
    }

    private void NotifyStats()
    {
        OnPropertyChanged(nameof(SessionCount));
        OnPropertyChanged(nameof(ArchivedCount));
        OnPropertyChanged(nameof(HasArchivedSessions));
        OnPropertyChanged(nameof(ShowArchivedSection));
        OnPropertyChanged(nameof(ShowSessionNoMatch));
        OnPropertyChanged(nameof(ShowSessionFilter));
        OnPropertyChanged(nameof(MemoryCount));
        OnPropertyChanged(nameof(PinnedCount));
        OnPropertyChanged(nameof(OpenTaskCount));
        OnPropertyChanged(nameof(TotalTaskCount));
        OnPropertyChanged(nameof(WorkflowCount));
        OnPropertyChanged(nameof(TurnCount));
        OnPropertyChanged(nameof(ThreadMetaText));
        OnPropertyChanged(nameof(ConnectionBadgeText));
        OnPropertyChanged(nameof(ActiveSessionSnapshotSummary));
        OnPropertyChanged(nameof(HasActiveSessionSnapshot));
        OnPropertyChanged(nameof(SessionCountText));
        OnPropertyChanged(nameof(ArchivedCountText));
        OnPropertyChanged(nameof(MemoryCountText));
        OnPropertyChanged(nameof(TaskCountText));
        OnPropertyChanged(nameof(TaskTotalText));
        OnPropertyChanged(nameof(PinnedSummaryText));
        OnPropertyChanged(nameof(OpenTaskSummaryText));
        OnPropertyChanged(nameof(WorkflowSummaryText));
        OnPropertyChanged(nameof(InspectorToggleLabel));
        OnPropertyChanged(nameof(ComposerModeHintText));
        OnPropertyChanged(nameof(CanUndoLastToolAction));
        OnPropertyChanged(nameof(UndoToolLabel));
    }

    /// <summary>保存当前工作区；成功返回 true，失败时 <see cref="SaveError"/> 给出原因。</summary>
    private bool Persist()
    {
        var saved = _store.Save(_workspace);
        var error = saved ? null : _store.LastError ?? "保存 Agent 工作区失败。";
        if (SaveError != error)
        {
            SaveError = error;
            OnPropertyChanged(nameof(SaveError));
            OnPropertyChanged(nameof(HasSaveError));
        }

        return saved;
    }

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private bool _statusIsError;
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public string? SaveError { get; private set; }
    public bool HasSaveError => SaveError is not null;

    public void SetStatus(string text, bool error = false)
    {
        StatusText = text;
        StatusIsError = error;
    }

    private static IEnumerable<string> SplitTagText(string? text) =>
        (text ?? string.Empty)
            .Split([' ', ',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>走查取证用的一行状态。</summary>
    public string DescribeState() =>
        $"agent-sessions={SessionCount}; memories={MemoryCount}; pinned={PinnedCount}; " +
        $"tasks={Tasks.Count}; open={OpenTaskCount}; turns={TurnCount}; " +
        $"workflows={Workflows.Count}; runs={_workspace.Runs.Count}; undo={CanUndoWorkflow}; " +
        $"selected={ActiveSessionTitle}; saved={SaveError is null}; error={StatusIsError}; " +
        $"model={ModelSettings.Enabled}; model-active={IsModelActive}; key={HasApiKey}; " +
        $"profiles={ProfileCount}; models={SessionModelCount}; subagent-model={EffectiveSubagentModel}; " +
        $"concurrency={SubagentConcurrencyLimit}; sidebar={IsSidebarOpen}; inspector={IsInspectorOpen}; tab={ActiveInspectorTab}";
}
