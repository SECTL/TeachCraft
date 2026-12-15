namespace TeachCraft.Core.Agent;

/// <summary>一句话在会话里的角色。</summary>
public enum AgentTurnRole
{
    User,
    Assistant,
}

/// <summary>待老师二次确认才落盘或触发的系统操作状态。</summary>
public enum AgentPendingToolActionStatus
{
    Pending,
    Confirmed,
    Rejected,
}

/// <summary>
/// 模型发起的待确认写操作或外部动作：在老师明确点击确认前不改写磁盘记忆/待办/流程，也不打开应用。
/// </summary>
public sealed record AgentPendingToolAction(
    Guid Id,
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    string Title,
    string Detail,
    bool IsIrreversible = false,
    bool WillOverwrite = false,
    bool RequestsPin = false,
    string? AppKey = null,
    AgentPendingToolActionStatus Status = AgentPendingToolActionStatus.Pending);

/// <summary>对话轮次中的一条工具或思考步骤记录，可持久化与回看。</summary>
public sealed record AgentStepRecord(
    int Round,
    string Kind,
    string Title,
    string Content,
    string TimeLabel,
    string StepId = "",
    string Status = "done",
    long DurationMs = 0,
    string? ToolName = null,
    string? ToolArgumentsJson = null,
    string? ToolResultJson = null,
    bool Success = true,
    string Tone = "neutral");

/// <summary>工具操作完成后展示在消息下方的结果徽章。</summary>
public sealed record AgentActionChip(
    string ToolName,
    string Title,
    string Detail,
    string Tone = "neutral",
    string? AppKey = null);

/// <summary>会话中的一条记录；向后兼容 3 参构造与旧版 workspace.json。</summary>
public sealed record AgentTurn(
    AgentTurnRole Role,
    string Text,
    DateTimeOffset At,
    IReadOnlyList<AgentStepRecord>? Steps = null,
    IReadOnlyList<AgentActionChip>? Actions = null,
    string? ModelName = null,
    long DurationMs = 0,
    bool IsError = false,
    IReadOnlyList<AgentPendingToolAction>? PendingActions = null)
{
    public string TimeLabel => At.ToLocalTime().ToString("HH:mm");
}

/// <summary>一条长期记忆。Pinned 的记忆会在每个新会话里被带入。</summary>
public sealed record AgentMemoryEntry(
    Guid Id,
    string Content,
    IReadOnlyList<string> Tags,
    bool Pinned,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static AgentMemoryEntry Create(
        string content,
        IEnumerable<string>? tags = null,
        bool pinned = false,
        DateTimeOffset? now = null)
    {
        var stamp = now ?? DateTimeOffset.Now;
        return new AgentMemoryEntry(
            Guid.NewGuid(),
            content.Trim(),
            NormalizeTags(tags),
            pinned,
            stamp,
            stamp);
    }

    public string TagLine => Tags.Count == 0 ? string.Empty : string.Join(" ", Tags.Select(tag => "#" + tag));

    public bool HasTags => Tags.Count > 0;

    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null) return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in tags)
        {
            var tag = (raw ?? string.Empty).Trim().TrimStart('#').Trim();
            if (tag.Length == 0 || !seen.Add(tag)) continue;
            result.Add(tag);
        }

        return result;
    }
}

/// <summary>任务清单的一项。本地保存，不联网、不同步。</summary>
public sealed record AgentTaskItem(
    Guid Id,
    string Title,
    bool Done,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt = null)
{
    public static AgentTaskItem Create(string title, DateTimeOffset? now = null) =>
        new(Guid.NewGuid(), title.Trim(), false, now ?? DateTimeOffset.Now);
}

/// <summary>
/// 流程里一步能做的本机操作。只有这五种，不接受任意命令——
/// 流程不会执行任何「顺手」的动作，也不会执行模型写出来的文字。
/// </summary>
public enum AgentWorkflowStepKind
{
    /// <summary>写入一条记忆。</summary>
    Remember,

    /// <summary>删除关键词命中的第一条记忆。</summary>
    Forget,

    /// <summary>新建一项任务。</summary>
    TaskAdd,

    /// <summary>把关键词命中的第一项未完成任务标记为完成。</summary>
    TaskDone,

    /// <summary>打开一个本机应用。不可逆，必须排在最后。</summary>
    OpenApp,
}

/// <summary>流程里的一步。Argument 是这一步的参数：记忆正文、关键词、任务标题或应用名。</summary>
public sealed record AgentWorkflowStep(
    Guid Id,
    AgentWorkflowStepKind Kind,
    string Argument,
    IReadOnlyList<string> Tags,
    bool Enabled)
{
    public static AgentWorkflowStep Create(
        AgentWorkflowStepKind kind,
        string argument,
        IEnumerable<string>? tags = null,
        bool enabled = true) =>
        new(Guid.NewGuid(), kind, (argument ?? string.Empty).Trim(), AgentMemoryEntry.NormalizeTags(tags), enabled);

    /// <summary>打开应用无法撤销：它只能排在全部可逆步骤之后。</summary>
    public bool IsIrreversible => Kind == AgentWorkflowStepKind.OpenApp;

    public string KindLabel => GetKindLabel(Kind);

    public static string GetKindLabel(AgentWorkflowStepKind kind) => kind switch
    {
        AgentWorkflowStepKind.Remember => "记住",
        AgentWorkflowStepKind.Forget => "忘掉",
        AgentWorkflowStepKind.TaskAdd => "新建任务",
        AgentWorkflowStepKind.TaskDone => "完成任务",
        AgentWorkflowStepKind.OpenApp => "打开应用",
        _ => "未知步骤",
    };

    /// <summary>去掉首尾空白并规整标签；手改过的文件里 Argument / Tags 可能为 null。</summary>
    public AgentWorkflowStep Normalized() => this with
    {
        Argument = (Argument ?? string.Empty).Trim(),
        Tags = AgentMemoryEntry.NormalizeTags(Tags),
    };
}

/// <summary>
/// 一个命名流程：把「记住 / 忘掉 / 新建任务 / 完成任务 / 打开应用」编排成一条指令。
/// 只保存文字与顺序，不保存任何学生名单或成绩内容。
/// </summary>
public sealed record AgentWorkflow(
    Guid Id,
    string Name,
    string Description,
    IReadOnlyList<AgentWorkflowStep> Steps,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static AgentWorkflow Create(
        string name,
        IEnumerable<AgentWorkflowStep> steps,
        string? description = null,
        DateTimeOffset? now = null)
    {
        var stamp = now ?? DateTimeOffset.Now;
        return new AgentWorkflow(
            Guid.NewGuid(),
            (name ?? string.Empty).Trim(),
            (description ?? string.Empty).Trim(),
            (steps ?? Array.Empty<AgentWorkflowStep>()).ToArray(),
            stamp,
            stamp).Normalized();
    }

    public int EnabledStepCount => Steps.Count(step => step.Enabled);

    public bool HasIrreversibleSteps => Steps.Any(step => step.Enabled && step.IsIrreversible);

    /// <summary>
    /// 保存前的规整：去掉空白，并把「打开应用」统一挪到最后（各自相对顺序不变）。
    /// 排序是稳定的，所以同一份流程每次保存后的顺序都一样。
    /// </summary>
    public AgentWorkflow Normalized() => this with
    {
        Name = (Name ?? string.Empty).Trim(),
        Description = (Description ?? string.Empty).Trim(),
        Steps = (Steps ?? Array.Empty<AgentWorkflowStep>())
            .Where(step => step is not null)
            .Select(step => step.Normalized())
            .OrderBy(step => step.IsIrreversible ? 1 : 0)
            .ToArray(),
    };
}

/// <summary>
/// 一次流程运行的撤销单元：只记录这次运行碰过的条目，撤销时按 Id 精确还原，
/// 绝不整库回滚——运行之后老师手工改过的其他记忆与任务不受影响。
/// <paramref name="MemoryOrder"/> 是运行前记忆的先后顺序（只存 Id），撤销时据此把被删的记忆放回原位。
/// </summary>
public sealed record AgentWorkflowUndoUnit(
    Guid RunId,
    Guid WorkflowId,
    string WorkflowName,
    DateTimeOffset At,
    IReadOnlyList<AgentMemoryEntry> AddedMemories,
    IReadOnlyList<AgentMemoryEntry> RemovedMemories,
    IReadOnlyList<AgentTaskItem> AddedTasks,
    IReadOnlyList<AgentTaskItem> CompletedTasks,
    IReadOnlyList<Guid> MemoryOrder)
{
    public bool HasChanges =>
        AddedMemories.Count + RemovedMemories.Count + AddedTasks.Count + CompletedTasks.Count > 0;

    /// <summary>撤销后给老师看的一句话；没有可撤销内容时返回空串。</summary>
    public string Describe()
    {
        if (!HasChanges) return string.Empty;

        var parts = new List<string>();
        if (AddedMemories.Count > 0) parts.Add($"删除这次写入的 {AddedMemories.Count} 条记忆");
        if (RemovedMemories.Count > 0) parts.Add($"恢复 {RemovedMemories.Count} 条被删除的记忆");
        if (AddedTasks.Count > 0) parts.Add($"移除这次新建的 {AddedTasks.Count} 项任务");
        if (CompletedTasks.Count > 0) parts.Add($"把 {CompletedTasks.Count} 项任务恢复为未完成");
        return string.Join("、", parts);
    }
}

/// <summary>一次流程运行的落库记录：什么时候、跑了哪个流程、每一步做了什么、是否已被撤销。</summary>
public sealed record AgentWorkflowRunRecord(
    Guid Id,
    Guid WorkflowId,
    string WorkflowName,
    DateTimeOffset At,
    bool Committed,
    bool Undone,
    IReadOnlyList<string> Lines,
    string? Error);

/// <summary>流程里一步的执行结果。不可逆步骤只在工作区提交之后才会执行。</summary>
public sealed record AgentWorkflowStepOutcome(
    int Index,
    AgentWorkflowStepKind Kind,
    string Summary,
    bool Irreversible,
    bool Success,
    string? Error);

/// <summary>
/// 一次流程运行的返回值：<see cref="Committed"/> 为真表示记忆与任务的变化已经一次保存；
/// <see cref="CanUndo"/> 为真表示这次运行可以用一次撤销整体还原。
/// </summary>
public sealed record AgentWorkflowRunResult(
    Guid RunId,
    Guid WorkflowId,
    string WorkflowName,
    bool Success,
    bool Committed,
    bool CanUndo,
    IReadOnlyList<AgentWorkflowStepOutcome> Steps,
    string? Error,
    DateTimeOffset At)
{
    public static AgentWorkflowRunResult Rejected(
        Guid workflowId,
        string workflowName,
        string error,
        DateTimeOffset at,
        IReadOnlyList<AgentWorkflowStepOutcome>? steps = null) =>
        new(Guid.Empty, workflowId, workflowName, Success: false, Committed: false, CanUndo: false,
            steps ?? Array.Empty<AgentWorkflowStepOutcome>(), error, at);
}

/// <summary>
/// 一个会话。MemorySnapshotIds 记录创建时带入了哪些常驻记忆——
/// 之后记忆被删也不影响这份快照，回看时能知道当时依据了哪些内容。
/// </summary>
public sealed record AgentSession(
    Guid Id,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AgentTurn> Turns,
    IReadOnlyList<Guid> MemorySnapshotIds,
    bool IsArchived = false)
{
    public static AgentSession Create(string title, IReadOnlyList<Guid>? memoryIds = null, DateTimeOffset? now = null)
    {
        var stamp = now ?? DateTimeOffset.Now;
        return new AgentSession(
            Guid.NewGuid(),
            string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            stamp,
            stamp,
            Array.Empty<AgentTurn>(),
            memoryIds?.ToArray() ?? Array.Empty<Guid>(),
            IsArchived: false);
    }

    public int TurnCount => Turns.Count;

    public string LastLine => Turns.Count == 0 ? "还没有对话" : Turns[^1].Text.ReplaceLineEndings(" ");
}

/// <summary>
/// Agent 工作台的全部本机状态：会话、记忆、任务、流程、撤销单元与运行记录。
/// 只保存文字与时间，不保存任何学生名单或成绩内容。
/// </summary>
public sealed record AgentWorkspace(
    int SchemaVersion,
    Guid? ActiveSessionId,
    IReadOnlyList<AgentSession> Sessions,
    IReadOnlyList<AgentMemoryEntry> Memories,
    IReadOnlyList<AgentTaskItem> Tasks,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AgentWorkflow> Workflows,
    AgentWorkflowUndoUnit? Undo,
    IReadOnlyList<AgentWorkflowRunRecord> Runs)
{
    /// <summary>Schema v2：比 v1 多出流程、撤销单元与运行记录三样。</summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>运行记录只留最近这么多条，免得工作区文件无限增长。</summary>
    public const int MaxRunRecords = 20;

    public static AgentWorkspace Empty { get; } = new(
        CurrentSchemaVersion,
        null,
        Array.Empty<AgentSession>(),
        Array.Empty<AgentMemoryEntry>(),
        Array.Empty<AgentTaskItem>(),
        DateTimeOffset.MinValue,
        Array.Empty<AgentWorkflow>(),
        null,
        Array.Empty<AgentWorkflowRunRecord>());

    public AgentSession? ActiveSession
    {
        get
        {
            if (ActiveSessionId is { } id)
                return Sessions.FirstOrDefault(session => session.Id == id && !session.IsArchived);

            return Sessions.FirstOrDefault(session => !session.IsArchived) ?? Sessions.FirstOrDefault();
        }
    }

    public IReadOnlyList<AgentMemoryEntry> PinnedMemories =>
        Memories.Where(memory => memory.Pinned).OrderByDescending(memory => memory.UpdatedAt).ToArray();

    public int OpenTaskCount => Tasks.Count(task => !task.Done);

    public AgentWorkflow? FindWorkflow(Guid id) => Workflows.FirstOrDefault(workflow => workflow.Id == id);
}
