using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeachCraft.Core.Agent;

/// <summary>
/// 读取结果：工作区 + 读失败时给老师的一句话（失败时工作区为空）。
/// <paramref name="MigratedFromSchema"/> 非空表示这份文件是旧版本，读入时已无损升级到当前版本。
/// </summary>
public sealed record AgentWorkspaceLoadResult(AgentWorkspace Workspace, string? Error, int? MigratedFromSchema = null);

public interface IAgentWorkspaceStore
{
    AgentWorkspaceLoadResult Load();

    /// <summary>保存成功返回 true；失败时 <see cref="LastError"/> 给出原因。</summary>
    bool Save(AgentWorkspace workspace);

    string? LastError { get; }

    string RootDirectory { get; }
}

/// <summary>
/// 落在 %LOCALAPPDATA%\TeachCraft\Agent\workspace.json。
/// 写盘走 .tmp + File.Move：进程中途被杀不会留下半截 JSON；
/// 读到的文件损坏时先留备份再当空工作区，绝不让一次保存盖掉现场。
/// </summary>
public sealed class FileAgentWorkspaceStore : IAgentWorkspaceStore
{
    private const string FileName = "workspace.json";

    private bool _corruptNeedsBackup;

    public FileAgentWorkspaceStore(string? directory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Agent")
            : Path.GetFullPath(directory);
    }

    public string RootDirectory { get; }

    public string FilePath => Path.Combine(RootDirectory, FileName);

    public string? LastError { get; private set; }

    public AgentWorkspaceLoadResult Load()
    {
        LastError = null;
        if (!File.Exists(FilePath)) return new AgentWorkspaceLoadResult(AgentWorkspace.Empty, null);

        try
        {
            var json = File.ReadAllText(FilePath);
            var workspace = AgentWorkspaceJson.Deserialize(json, out var originalSchema);
            if (workspace is null)
            {
                _corruptNeedsBackup = true;
                return new AgentWorkspaceLoadResult(
                    AgentWorkspace.Empty, "Agent 工作区文件无法识别，已当作空白工作台；原文件会保留一份备份。");
            }

            var migratedFrom = originalSchema < AgentWorkspace.CurrentSchemaVersion ? originalSchema : (int?)null;
            return new AgentWorkspaceLoadResult(workspace, null, migratedFrom);
        }
        catch (Exception)
        {
            _corruptNeedsBackup = true;
            return new AgentWorkspaceLoadResult(
                AgentWorkspace.Empty, "Agent 工作区读取失败，已当作空白工作台；原文件会保留一份备份。");
        }
    }

    public bool Save(AgentWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        LastError = null;

        try
        {
            Directory.CreateDirectory(RootDirectory);
            BackupCorruptFileIfNeeded();

            var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, AgentWorkspaceJson.Serialize(workspace));
                File.Move(temporary, FilePath, overwrite: true);
                return true;
            }
            finally
            {
                // 写到一半失败时别把 .tmp 留在文件夹里：它不是工作区，下一次读取也不会碰它。
                if (File.Exists(temporary))
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { /* 临时文件删不掉不影响结果 */ }
                    catch (UnauthorizedAccessException) { /* 同上 */ }
                }
            }
        }
        catch (Exception ex)
        {
            LastError = ex switch
            {
                UnauthorizedAccessException => "没有权限写入 Agent 工作区文件夹。",
                IOException => "写入 Agent 工作区时出错，请确认磁盘空间充足、文件夹未被占用。",
                _ => "保存 Agent 工作区失败。",
            };
            return false;
        }
    }

    private void BackupCorruptFileIfNeeded()
    {
        if (!_corruptNeedsBackup || !File.Exists(FilePath)) return;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(RootDirectory, $"workspace.corrupt-{stamp}.json");
        var suffix = 1;
        while (File.Exists(backup))
        {
            backup = Path.Combine(RootDirectory, $"workspace.corrupt-{stamp}-{suffix}.json");
            suffix++;
        }

        File.Move(FilePath, backup);
        _corruptNeedsBackup = false;
    }
}

/// <summary>走查与测试用：只在内存里读写，绝不碰开发者本机的 Agent 工作区。</summary>
public sealed class InMemoryAgentWorkspaceStore : IAgentWorkspaceStore
{
    private AgentWorkspace? _workspace;
    private string? _nextFailure;

    public InMemoryAgentWorkspaceStore(AgentWorkspace? initial = null) => _workspace = initial;

    public string RootDirectory => "走查 · 内存工作区";

    public string? LastError { get; private set; }

    public int SaveCount { get; private set; }

    public AgentWorkspaceLoadResult Load()
    {
        if (_workspace is null) return new AgentWorkspaceLoadResult(AgentWorkspace.Empty, null);

        var normalized = AgentWorkspaceJson.Normalize(_workspace) ?? AgentWorkspace.Empty;
        var migratedFrom = _workspace.SchemaVersion < AgentWorkspace.CurrentSchemaVersion
            ? _workspace.SchemaVersion
            : (int?)null;
        return new AgentWorkspaceLoadResult(normalized, null, migratedFrom);
    }

    public bool Save(AgentWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        if (_nextFailure is not null)
        {
            LastError = _nextFailure;
            _nextFailure = null;
            return false;
        }

        _workspace = workspace;
        SaveCount++;
        LastError = null;
        return true;
    }

    /// <summary>测试用：让下一次保存失败，验证界面不会静默丢数据。</summary>
    public void FailNextSave(string message) => _nextFailure = message;
}

internal static class AgentWorkspaceJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(AgentWorkspace workspace) => JsonSerializer.Serialize(workspace, Options);

    public static AgentWorkspace? Deserialize(string json) => Deserialize(json, out _);

    /// <summary>
    /// 反序列化并做结构校验。版本比当前新、缺关键字段、会话 / 记忆 / 流程结构损坏时一律返回 null，
    /// 让上层按「文件无法识别」处理，而不是带着半截数据继续跑。
    /// <paramref name="originalSchemaVersion"/> 给出文件里写的版本号，用来判断是否发生了升级。
    /// </summary>
    public static AgentWorkspace? Deserialize(string json, out int originalSchemaVersion)
    {
        originalSchemaVersion = 0;
        if (string.IsNullOrWhiteSpace(json)) return null;

        var workspace = JsonSerializer.Deserialize<AgentWorkspace>(json, Options);
        if (workspace is null) return null;

        originalSchemaVersion = workspace.SchemaVersion;
        return Normalize(workspace);
    }

    /// <summary>
    /// 结构校验 + v1 → v2 无损升级。v1 文件缺的 Workflows / Undo / Runs 一律补成空，
    /// 会话、记忆与任务一个字段都不改；流程结构损坏（空 Id、空名字、未知步骤类型、重复 Id）时返回 null。
    /// </summary>
    public static AgentWorkspace? Normalize(AgentWorkspace? workspace)
    {
        if (workspace is null) return null;
        if (workspace.SchemaVersion <= 0 || workspace.SchemaVersion > AgentWorkspace.CurrentSchemaVersion) return null;

        var sessions = new List<AgentSession>();
        var sessionIds = new HashSet<Guid>();
        foreach (var session in workspace.Sessions ?? Array.Empty<AgentSession>())
        {
            if (session is null || session.Id == Guid.Empty) return null;
            if (!sessionIds.Add(session.Id)) return null;

            var turns = new List<AgentTurn>();
            foreach (var turn in session.Turns ?? Array.Empty<AgentTurn>())
            {
                if (turn is null || !Enum.IsDefined(turn.Role) || string.IsNullOrWhiteSpace(turn.Text)) return null;
                var cleanedPending = turn.PendingActions is { Count: > 0 } pendingActions
                    ? pendingActions
                        .Where(p => p is not null && p.Id != Guid.Empty && !string.IsNullOrWhiteSpace(p.ToolName))
                        .ToArray()
                    : null;
                turns.Add(turn with
                {
                    Steps = turn.Steps is { Count: > 0 } steps
                        ? steps.Where(s => s is not null).ToArray()
                        : null,
                    Actions = turn.Actions is { Count: > 0 } actions
                        ? actions.Where(a => a is not null).ToArray()
                        : null,
                    PendingActions = cleanedPending is { Length: > 0 } ? cleanedPending : null,
                });
            }

            sessions.Add(session with
            {
                Title = string.IsNullOrWhiteSpace(session.Title) ? "未命名会话" : session.Title.Trim(),
                Turns = turns,
                MemorySnapshotIds = (session.MemorySnapshotIds ?? Array.Empty<Guid>())
                    .Where(id => id != Guid.Empty)
                    .ToArray(),
            });
        }

        var memories = new List<AgentMemoryEntry>();
        var memoryIds = new HashSet<Guid>();
        foreach (var memory in workspace.Memories ?? Array.Empty<AgentMemoryEntry>())
        {
            if (memory is null || memory.Id == Guid.Empty || string.IsNullOrWhiteSpace(memory.Content)) return null;
            if (!memoryIds.Add(memory.Id)) return null;
            memories.Add(memory with
            {
                Content = memory.Content.Trim(),
                Tags = AgentMemoryEntry.NormalizeTags(memory.Tags),
            });
        }

        var tasks = new List<AgentTaskItem>();
        var taskIds = new HashSet<Guid>();
        foreach (var task in workspace.Tasks ?? Array.Empty<AgentTaskItem>())
        {
            if (task is null || task.Id == Guid.Empty || string.IsNullOrWhiteSpace(task.Title)) return null;
            if (!taskIds.Add(task.Id)) return null;
            tasks.Add(task with { Title = task.Title.Trim() });
        }

        var workflows = new List<AgentWorkflow>();
        var workflowIds = new HashSet<Guid>();
        foreach (var workflow in workspace.Workflows ?? Array.Empty<AgentWorkflow>())
        {
            if (workflow is null || workflow.Id == Guid.Empty || string.IsNullOrWhiteSpace(workflow.Name)) return null;
            if (!workflowIds.Add(workflow.Id)) return null;

            var steps = new List<AgentWorkflowStep>();
            var stepIds = new HashSet<Guid>();
            foreach (var step in workflow.Steps ?? Array.Empty<AgentWorkflowStep>())
            {
                if (step is null || step.Id == Guid.Empty || !Enum.IsDefined(step.Kind)) return null;
                if (!stepIds.Add(step.Id)) return null;
                steps.Add(step.Normalized());
            }

            // 顺序按文件原样保留：打开应用是否排在最后由执行器校验，不在这里悄悄重排。
            workflows.Add(workflow with
            {
                Name = workflow.Name.Trim(),
                Description = (workflow.Description ?? string.Empty).Trim(),
                Steps = steps,
            });
        }

        AgentWorkflowUndoUnit? undo = null;
        if (workspace.Undo is { } rawUndo && rawUndo.RunId != Guid.Empty)
        {
            undo = rawUndo with
            {
                WorkflowName = (rawUndo.WorkflowName ?? string.Empty).Trim(),
                AddedMemories = CleanMemories(rawUndo.AddedMemories),
                RemovedMemories = CleanMemories(rawUndo.RemovedMemories),
                AddedTasks = CleanTasks(rawUndo.AddedTasks),
                CompletedTasks = CleanTasks(rawUndo.CompletedTasks),
                MemoryOrder = (rawUndo.MemoryOrder ?? Array.Empty<Guid>())
                    .Where(id => id != Guid.Empty)
                    .ToArray(),
            };
        }

        var runs = (workspace.Runs ?? Array.Empty<AgentWorkflowRunRecord>())
            .Where(record => record is not null && record.Id != Guid.Empty)
            .Select(record => record with
            {
                WorkflowName = (record.WorkflowName ?? string.Empty).Trim(),
                Lines = (record.Lines ?? Array.Empty<string>()).Where(line => line is not null).ToArray(),
            })
            .Take(AgentWorkspace.MaxRunRecords)
            .ToArray();

        return workspace with
        {
            SchemaVersion = AgentWorkspace.CurrentSchemaVersion,
            Sessions = sessions,
            Memories = memories,
            Tasks = tasks,
            Workflows = workflows,
            Undo = undo,
            Runs = runs,
        };
    }

    private static IReadOnlyList<AgentMemoryEntry> CleanMemories(IReadOnlyList<AgentMemoryEntry>? entries) =>
        (entries ?? Array.Empty<AgentMemoryEntry>())
            .Where(entry => entry is not null && entry.Id != Guid.Empty)
            .ToArray();

    private static IReadOnlyList<AgentTaskItem> CleanTasks(IReadOnlyList<AgentTaskItem>? items) =>
        (items ?? Array.Empty<AgentTaskItem>())
            .Where(item => item is not null && item.Id != Guid.Empty)
            .ToArray();
}
