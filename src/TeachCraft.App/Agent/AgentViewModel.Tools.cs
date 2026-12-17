using System.Text.Json;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

public sealed partial class AgentViewModel
{
    private sealed record AgentToolUndoEntry(
        string Description,
        AgentMemoryEntry? AddedMemory = null,
        AgentMemoryEntry? RemovedMemory = null,
        int RemovedMemoryIndex = -1,
        IReadOnlyList<AgentTaskItem>? AddedTasks = null,
        AgentTaskItem? CompletedTask = null,
        AgentWorkflow? AddedWorkflow = null,
        AgentWorkflow? OverwrittenWorkflow = null);

    private sealed record AgentToolUndoBatch(
        string Description,
        IReadOnlyList<AgentToolUndoEntry> Entries);

    private readonly Stack<AgentToolUndoBatch> _toolUndoStack = new();

    public bool CanUndoLastToolAction => _toolUndoStack.Count > 0;

    public string UndoToolLabel => _toolUndoStack.TryPeek(out var top)
        ? $"撤回「{top.Description}」"
        : "撤回上次 AI 改动";

    // ----------------------------- AI 只读查询与安全预览 -----------------------------

    /// <summary>
    /// 读取各应用只读摘要（只含计数与布尔状态，不含姓名 / 学号 / 成绩 / 路径）。
    /// 未注入宿主回调时全部返回 IsOpen=false；不打开任何窗口、不读盘。
    /// appKey 为空返回全部 9 个，非空只返回该 key（认不出返回空）。
    /// </summary>
    internal IReadOnlyList<AgentAppSummary> ReadAppSummaries(string? appKey = null) =>
        AgentAppSummaryReader.ReadAll(_readAppSummary, appKey);

    internal object GetWorkspaceOverviewSnapshot(int recentTurnLimit, bool includePrivateContext = true)
    {
        var active = _workspace.ActiveSession;
        var workflows = _workspace.Workflows.Select(w => new
        {
            w.Name,
            description = AgentContextBudget.TruncateText(w.Description, 120),
            stepCount = w.Steps.Count,
        }).ToArray();
        var availableApps = AgentAppCatalog.All.Select(a => new { a.Key, a.Name }).ToArray();

        if (!includePrivateContext)
        {
            return new
            {
                contextShared = false,
                activeSessionTitle = active?.Title ?? string.Empty,
                turnCount = active?.TurnCount ?? 0,
                memoryCount = _workspace.Memories.Count,
                pinnedCount = _workspace.PinnedMemories.Count,
                openTaskCount = _workspace.OpenTaskCount,
                workflows,
                availableApps,
            };
        }

        var recent = active is null
            ? Array.Empty<object>()
            : active.Turns.TakeLast(recentTurnLimit).Select(t => new
            {
                role = t.Role == AgentTurnRole.User ? "user" : "assistant",
                time = t.TimeLabel,
                text = AgentContextBudget.TruncateText(t.Text, 300),
            }).ToArray();

        return new
        {
            contextShared = true,
            activeSessionTitle = active?.Title ?? string.Empty,
            turnCount = active?.TurnCount ?? 0,
            recentTurns = recent,
            memories = _workspace.Memories.Take(40).Select(m => new
            {
                content = AgentContextBudget.TruncateText(m.Content, 200),
                m.Tags,
                m.Pinned,
            }).ToArray(),
            tasks = _workspace.Tasks.Take(40).Select(t => new
            {
                title = AgentContextBudget.TruncateText(t.Title, 160),
                t.Done,
            }).ToArray(),
            workflows,
            availableApps,
        };
    }

    internal IReadOnlyList<object> QueryMemoriesForTool(string? query) =>
        SearchMemories(query)
            .Take(50)
            .Select(m => (object)new
            {
                m.Id,
                content = AgentContextBudget.TruncateText(m.Content, 220),
                m.Tags,
                m.Pinned,
                created = m.CreatedAt.ToString("yyyy-MM-dd HH:mm"),
            })
            .ToArray();

    internal IReadOnlyList<object> ListTasksForTool(bool includeDone) =>
        _workspace.Tasks
            .Where(t => includeDone || !t.Done)
            .Take(60)
            .Select(t => (object)new
            {
                t.Id,
                title = AgentContextBudget.TruncateText(t.Title, 180),
                t.Done,
                created = t.CreatedAt.ToString("yyyy-MM-dd HH:mm"),
            })
            .ToArray();

    internal IReadOnlyList<object> ListWorkflowsForTool() =>
        _workspace.Workflows
            .OrderBy(w => w.Name, StringComparer.CurrentCulture)
            .Select(w => (object)new
            {
                w.Name,
                description = AgentContextBudget.TruncateText(w.Description, 160),
                steps = w.Steps.Select(s => new { kind = s.KindLabel, s.Argument, s.Enabled }).ToArray(),
            })
            .ToArray();

    // ----------------------------- 阶段一：仅校验并生成待确认建议（零落盘） -----------------------------

    internal AgentPendingToolAction? PrepareRememberActionFromTool(
        string callId,
        string content,
        IReadOnlyList<string> tags,
        bool pinned,
        out object? preview,
        out string? error)
    {
        preview = null;
        error = null;
        var trimmed = (content ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "记忆内容不能为空。";
            return null;
        }

        var normalizedTags = AgentMemoryEntry.NormalizeTags(tags);
        preview = new { content = trimmed, tags = normalizedTags, pinned };
        var argsJson = JsonSerializer.Serialize(new { content = trimmed, tags = normalizedTags, pinned });
        var tagText = normalizedTags.Count > 0 ? $"（{string.Join(' ', normalizedTags.Select(t => "#" + t))}）" : string.Empty;
        return new AgentPendingToolAction(
            Guid.NewGuid(),
            callId,
            "remember",
            argsJson,
            pinned ? "写入常驻记忆" : "写入长期记忆",
            $"{trimmed}{tagText}",
            RequestsPin: pinned);
    }

    internal AgentPendingToolAction? PrepareForgetMemoryActionFromTool(
        string callId,
        string keyword,
        out object? preview,
        out string? error)
    {
        preview = null;
        error = null;
        var trimmed = (keyword ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "请提供要删除的记忆关键词。";
            return null;
        }

        var hit = SearchMemories(trimmed).FirstOrDefault();
        if (hit is null)
        {
            error = $"没有找到包含「{trimmed}」的记忆。";
            return null;
        }

        preview = new { targetId = hit.Id, matchedContent = hit.Content, hit.Pinned };
        var argsJson = JsonSerializer.Serialize(new { targetId = hit.Id, keyword = trimmed });
        return new AgentPendingToolAction(
            Guid.NewGuid(),
            callId,
            "forget_memory",
            argsJson,
            "删除记忆",
            hit.Content);
    }

    internal AgentPendingToolAction? PrepareAddTasksActionFromTool(
        string callId,
        IReadOnlyList<string> titles,
        out object? preview,
        out string? error)
    {
        preview = null;
        error = null;
        var valid = titles.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
        if (valid.Length == 0)
        {
            error = "任务标题不能为空。";
            return null;
        }

        preview = new { titles = valid };
        var argsJson = JsonSerializer.Serialize(new { titles = valid });
        var detail = valid.Length == 1 ? valid[0] : string.Join("；", valid);
        return new AgentPendingToolAction(
            Guid.NewGuid(),
            callId,
            "add_task",
            argsJson,
            valid.Length == 1 ? "新建待办任务" : $"新建 {valid.Length} 项待办",
            detail);
    }

    internal AgentPendingToolAction? PrepareCompleteTaskActionFromTool(
        string callId,
        string keyword,
        out object? preview,
        out string? error)
    {
        preview = null;
        error = null;
        var trimmed = (keyword ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "请提供任务关键词。";
            return null;
        }

        var hit = _workspace.Tasks.FirstOrDefault(t =>
            !t.Done && t.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
        if (hit is null)
        {
            error = $"没有找到包含「{trimmed}」的未完成任务。";
            return null;
        }

        preview = new { targetId = hit.Id, matchedTitle = hit.Title };
        var argsJson = JsonSerializer.Serialize(new { targetId = hit.Id, keyword = trimmed });
        return new AgentPendingToolAction(
            Guid.NewGuid(),
            callId,
            "complete_task",
            argsJson,
            "标为已完成",
            hit.Title);
    }

    internal AgentPendingToolAction? PrepareCreateWorkflowActionFromTool(
        string callId,
        string name,
        string description,
        IReadOnlyList<string> stepLines,
        out object? preview,
        out string? error)
    {
        preview = null;
        error = null;
        var cleanName = (name ?? string.Empty).Trim();
        if (cleanName.Length == 0)
        {
            error = "流程名称不能为空。";
            return null;
        }

        var joined = string.Join('\n', stepLines ?? Array.Empty<string>());
        var drafts = AgentCommandEngine.ParseWorkflowSteps(joined, out var problem);
        if (problem is not null || drafts.Count == 0)
        {
            error = problem ?? "未能解析有效流程步骤（步骤需以 记住 / 忘掉 / 新建任务 / 完成 / 打开 开头）。";
            return null;
        }

        var existing = _workspace.Workflows.FirstOrDefault(w =>
            string.Equals(w.Name, cleanName, StringComparison.OrdinalIgnoreCase));
        var willOverwrite = existing is not null;
        var cleanSteps = drafts.Select(d => d.Text).ToArray();

        preview = new { name = cleanName, description, steps = cleanSteps, willOverwrite };
        var argsJson = JsonSerializer.Serialize(new { name = cleanName, description, steps = cleanSteps, allowOverwrite = willOverwrite });
        return new AgentPendingToolAction(
            Guid.NewGuid(),
            callId,
            "create_workflow_draft",
            argsJson,
            willOverwrite ? $"覆盖流程「{cleanName}」" : $"保存流程「{cleanName}」",
            $"{cleanSteps.Length} 步：" + string.Join(" → ", cleanSteps),
            WillOverwrite: willOverwrite);
    }

    internal AgentPendingToolAction? PrepareOpenAppActionFromTool(
        string callId,
        string appNameOrKey,
        out AgentAppTarget? target,
        out string? error)
    {
        error = null;
        target = AgentAppCatalog.Match(appNameOrKey)
            ?? AgentAppCatalog.All.FirstOrDefault(a => string.Equals(a.Key, appNameOrKey, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            error = $"没有找到应用「{appNameOrKey}」。可用：{string.Join(" / ", AgentAppCatalog.All.Select(a => a.Name))}。";
            return null;
        }

        var argsJson = JsonSerializer.Serialize(new { appKey = target.Key, appName = target.Name });
        return new AgentPendingToolAction(
            Guid.NewGuid(),
            callId,
            "open_app",
            argsJson,
            $"打开「{target.Name}」",
            "确认后将切换到该本机应用窗口。",
            IsIrreversible: true,
            AppKey: target.Key);
    }

    // ----------------------------- 阶段二：老师点击「确认 / 取消」后才事务性落盘 -----------------------------

    public bool ConfirmPendingAction(AgentPendingActionRowViewModel actionRow)
    {
        ArgumentNullException.ThrowIfNull(actionRow);
        if (!actionRow.IsPending) return false;

        var parentTurn = Turns.FirstOrDefault(t => t.PendingActions.Contains(actionRow));
        return ExecutePendingBatch(parentTurn, [actionRow]);
    }

    public bool ConfirmAllPendingActions(AgentTurnRowViewModel turnRow)
    {
        ArgumentNullException.ThrowIfNull(turnRow);
        var pending = turnRow.PendingActions.Where(p => p.IsPending).ToArray();
        if (pending.Length == 0) return false;

        return ExecutePendingBatch(turnRow, pending);
    }

    public bool RejectPendingAction(AgentPendingActionRowViewModel actionRow)
    {
        ArgumentNullException.ThrowIfNull(actionRow);
        if (!actionRow.IsPending) return false;

        var original = _workspace;
        actionRow.Status = AgentPendingToolActionStatus.Rejected;
        var updatedWorkspace = UpdateTurnPendingState(_workspace, actionRow.Id, AgentPendingToolActionStatus.Rejected, chip: null, _now());

        if (!TryCommitWorkspace(updatedWorkspace, "更新取消状态失败"))
        {
            actionRow.Status = AgentPendingToolActionStatus.Pending;
            _workspace = original;
            return false;
        }

        SetStatus($"已取消：{actionRow.Title}");
        return true;
    }

    private bool ExecutePendingBatch(AgentTurnRowViewModel? turnRow, IReadOnlyList<AgentPendingActionRowViewModel> rows)
    {
        var original = _workspace;
        var working = _workspace;
        var now = _now();
        var undoEntries = new List<AgentToolUndoEntry>();
        var openAppTargets = new List<(AgentPendingActionRowViewModel Row, string AppKey)>();
        var appliedStatuses = new List<(AgentPendingActionRowViewModel Row, AgentActionChip Chip)>();
        string? firstError = null;

        foreach (var row in rows)
        {
            if (!TryApplyPendingActionToWorkspace(working, row, now, out working, out var chip, out var undoEntry, out var openKey, out var error))
            {
                firstError = error ?? "执行确认操作失败。";
                break;
            }

            if (undoEntry is not null)
                undoEntries.Add(undoEntry);
            if (!string.IsNullOrWhiteSpace(openKey))
                openAppTargets.Add((row, openKey));

            working = UpdateTurnPendingState(working, row.Id, AgentPendingToolActionStatus.Confirmed, chip, now);
            appliedStatuses.Add((row, chip));
        }

        if (firstError is not null)
        {
            SetStatus(firstError, error: true);
            return false;
        }

        if (!TryCommitWorkspace(working, "确认写入失败，已整次回滚"))
        {
            _workspace = original;
            return false;
        }

        if (undoEntries.Count > 0)
        {
            var batchLabel = undoEntries.Count == 1
                ? undoEntries[0].Description
                : $"批量 {undoEntries.Count} 项改动";
            _toolUndoStack.Push(new AgentToolUndoBatch(batchLabel, undoEntries));
        }

        foreach (var (row, chip) in appliedStatuses)
        {
            row.Status = AgentPendingToolActionStatus.Confirmed;
            turnRow?.AddConfirmedChip(chip);
        }

        NotifyStats();

        var openErrors = new List<string>();
        foreach (var (_, appKey) in openAppTargets)
        {
            if (_openApp is null)
            {
                openErrors.Add("当前窗口未接通应用宿主，无法打开。");
                continue;
            }

            var err = _openApp(appKey);
            if (!string.IsNullOrWhiteSpace(err))
                openErrors.Add(err);
        }

        if (openErrors.Count > 0)
        {
            SetStatus(openErrors[0], error: true);
            return false;
        }

        SetStatus(rows.Count == 1
            ? $"已确认并执行：{rows[0].Title}"
            : $"已确认并执行 {rows.Count} 项操作");
        return true;
    }

    public bool UndoLastToolAction()
    {
        if (_toolUndoStack.Count == 0)
        {
            SetStatus("没有可撤回的 AI 操作。", error: true);
            return false;
        }

        var batch = _toolUndoStack.Peek();
        var now = _now();
        var next = _workspace;

        // 按执行逆序逐项回滚同一批确认的所有改动，保证「全部确认执行」对应一次原子撤回。
        for (var i = batch.Entries.Count - 1; i >= 0; i--)
        {
            var entry = batch.Entries[i];
            if (entry.AddedMemory is { } addedMem)
            {
                next = next with
                {
                    Memories = next.Memories.Where(m => m.Id != addedMem.Id).ToArray(),
                    UpdatedAt = now,
                };
            }

            if (entry.RemovedMemory is { } removedMem && next.Memories.All(m => m.Id != removedMem.Id))
            {
                var list = next.Memories.ToList();
                var idx = entry.RemovedMemoryIndex >= 0 && entry.RemovedMemoryIndex <= list.Count
                    ? entry.RemovedMemoryIndex
                    : 0;
                list.Insert(idx, removedMem);
                next = next with { Memories = list, UpdatedAt = now };
            }

            if (entry.AddedTasks is { Count: > 0 } addedTasks)
            {
                var addedIds = addedTasks.Select(t => t.Id).ToHashSet();
                next = next with
                {
                    Tasks = next.Tasks.Where(t => !addedIds.Contains(t.Id)).ToArray(),
                    UpdatedAt = now,
                };
            }

            if (entry.CompletedTask is { } prevTask)
            {
                next = next with
                {
                    Tasks = next.Tasks.Select(t => t.Id == prevTask.Id ? prevTask : t).ToArray(),
                    UpdatedAt = now,
                };
            }

            if (entry.OverwrittenWorkflow is { } oldWf)
            {
                next = next with
                {
                    Workflows = next.Workflows.Select(w => w.Id == oldWf.Id ? oldWf : w).ToArray(),
                    UpdatedAt = now,
                };
            }
            else if (entry.AddedWorkflow is { } newWf)
            {
                next = next with
                {
                    Workflows = next.Workflows.Where(w => w.Id != newWf.Id).ToArray(),
                    UpdatedAt = now,
                };
            }
        }

        if (!TryCommitWorkspace(next, "撤回 AI 改动失败"))
            return false;

        _toolUndoStack.Pop();
        NotifyStats();
        SetStatus($"已撤回：{batch.Description}");
        return true;
    }

    private static AgentWorkspace UpdateTurnPendingState(
        AgentWorkspace workspace,
        Guid actionId,
        AgentPendingToolActionStatus nextStatus,
        AgentActionChip? chip,
        DateTimeOffset now)
    {
        var sessionsChanged = false;
        var updatedSessions = workspace.Sessions.Select(session =>
        {
            var turnsChanged = false;
            var updatedTurns = session.Turns.Select(turn =>
            {
                if (turn.PendingActions is null || !turn.PendingActions.Any(p => p.Id == actionId))
                    return turn;

                turnsChanged = true;
                var nextPending = turn.PendingActions
                    .Select(p => p.Id == actionId ? p with { Status = nextStatus } : p)
                    .ToArray();
                var nextActions = chip is null
                    ? turn.Actions
                    : [.. (turn.Actions ?? Array.Empty<AgentActionChip>()), chip];
                return turn with { PendingActions = nextPending, Actions = nextActions };
            }).ToArray();

            if (!turnsChanged) return session;
            sessionsChanged = true;
            return session with { Turns = updatedTurns, UpdatedAt = now };
        }).ToArray();

        return sessionsChanged
            ? workspace with { Sessions = updatedSessions, UpdatedAt = now }
            : workspace;
    }

    private bool TryApplyPendingActionToWorkspace(
        AgentWorkspace working,
        AgentPendingActionRowViewModel row,
        DateTimeOffset now,
        out AgentWorkspace next,
        out AgentActionChip chip,
        out AgentToolUndoEntry? undoEntry,
        out string? openAppKey,
        out string? error)
    {
        next = working;
        chip = null!;
        undoEntry = null;
        openAppKey = null;
        error = null;

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.ArgumentsJson) ? "{}" : row.ArgumentsJson);
            var root = doc.RootElement;

            switch (row.ToolName)
            {
                case "remember":
                {
                    var content = root.TryGetProperty("content", out var cEl) ? cEl.GetString()?.Trim() ?? string.Empty : string.Empty;
                    if (content.Length == 0) { error = "记忆内容为空。"; return false; }
                    var pinned = root.TryGetProperty("pinned", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                    var tags = ReadJsonStringList(root, "tags");
                    var entry = AgentMemoryEntry.Create(content, tags, pinned, now);
                    next = working with { Memories = [entry, .. working.Memories], UpdatedAt = now };
                    chip = new AgentActionChip("remember", "已写入记忆", entry.Pinned ? $"[常驻] {entry.Content}" : entry.Content, "success");
                    undoEntry = new AgentToolUndoEntry($"写入记忆「{TrimForStatus(entry.Content)}」", AddedMemory: entry);
                    return true;
                }
                case "forget_memory":
                {
                    AgentMemoryEntry? hit = null;
                    if (root.TryGetProperty("targetId", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var id))
                        hit = working.Memories.FirstOrDefault(m => m.Id == id);
                    if (hit is null && root.TryGetProperty("keyword", out var kwEl))
                        hit = AgentCommandEngine.SearchMemories(working.Memories, kwEl.GetString()).FirstOrDefault();
                    if (hit is null) { error = "目标记忆已不存在。"; return false; }

                    var idx = working.Memories.ToList().FindIndex(m => m.Id == hit.Id);
                    next = working with { Memories = working.Memories.Where(m => m.Id != hit.Id).ToArray(), UpdatedAt = now };
                    chip = new AgentActionChip("forget_memory", "已删除记忆", hit.Content, "warning");
                    undoEntry = new AgentToolUndoEntry($"删除记忆「{TrimForStatus(hit.Content)}」", RemovedMemory: hit, RemovedMemoryIndex: idx);
                    return true;
                }
                case "add_task":
                {
                    var titles = ReadJsonStringList(root, "titles");
                    if (titles.Count == 0) { error = "任务列表为空。"; return false; }
                    var created = titles.Select(t => AgentTaskItem.Create(t, now)).ToArray();
                    next = working with { Tasks = [.. created.Reverse(), .. working.Tasks], UpdatedAt = now };
                    var summary = created.Length == 1 ? created[0].Title : $"新增 {created.Length} 项待办";
                    chip = new AgentActionChip("add_task", "已建待办", summary, "success");
                    undoEntry = new AgentToolUndoEntry($"新建待办「{TrimForStatus(summary)}」", AddedTasks: created);
                    return true;
                }
                case "complete_task":
                {
                    AgentTaskItem? hit = null;
                    if (root.TryGetProperty("targetId", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var id))
                        hit = working.Tasks.FirstOrDefault(t => t.Id == id && !t.Done);
                    if (hit is null && root.TryGetProperty("keyword", out var kwEl))
                    {
                        var kw = kwEl.GetString() ?? string.Empty;
                        hit = working.Tasks.FirstOrDefault(t => !t.Done && t.Title.Contains(kw, StringComparison.OrdinalIgnoreCase));
                    }
                    if (hit is null) { error = "该未完成任务已不存在或已完成。"; return false; }

                    var updated = hit with { Done = true, CompletedAt = now };
                    next = working with
                    {
                        Tasks = working.Tasks.Select(t => t.Id == updated.Id ? updated : t).ToArray(),
                        UpdatedAt = now,
                    };
                    chip = new AgentActionChip("complete_task", "完成待办", updated.Title, "success");
                    undoEntry = new AgentToolUndoEntry($"完成任务「{TrimForStatus(updated.Title)}」", CompletedTask: hit);
                    return true;
                }
                case "create_workflow_draft":
                {
                    var name = root.TryGetProperty("name", out var nEl) ? nEl.GetString()?.Trim() ?? string.Empty : string.Empty;
                    var desc = root.TryGetProperty("description", out var dEl) ? dEl.GetString()?.Trim() ?? string.Empty : string.Empty;
                    var lines = ReadJsonStringList(root, "steps");
                    var drafts = AgentCommandEngine.ParseWorkflowSteps(string.Join('\n', lines), out var problem);
                    if (name.Length == 0 || problem is not null || drafts.Count == 0)
                    {
                        error = problem ?? "流程内容无效。";
                        return false;
                    }

                    var steps = drafts.Select(d => AgentWorkflowStep.Create(d.Kind, d.Argument, d.Tags)).ToArray();
                    var workflow = AgentWorkflow.Create(name, steps, desc, now);
                    var existing = working.Workflows.FirstOrDefault(w => string.Equals(w.Name, workflow.Name, StringComparison.OrdinalIgnoreCase));
                    var nextList = existing is null
                        ? (IReadOnlyList<AgentWorkflow>)[.. working.Workflows, workflow]
                        : working.Workflows.Select(w => w.Id == existing.Id ? (workflow with { Id = existing.Id, CreatedAt = existing.CreatedAt }) : w).ToArray();

                    next = working with { Workflows = nextList, UpdatedAt = now };
                    chip = new AgentActionChip("create_workflow_draft", existing is null ? "已建流程" : "已覆盖流程", $"{workflow.Name}（{workflow.Steps.Count} 步）", "success");
                    undoEntry = existing is null
                        ? new AgentToolUndoEntry($"保存流程「{workflow.Name}」", AddedWorkflow: workflow)
                        : new AgentToolUndoEntry($"覆盖流程「{workflow.Name}」", OverwrittenWorkflow: existing);
                    return true;
                }
                case "open_app":
                {
                    var appKey = root.TryGetProperty("appKey", out var kEl) ? kEl.GetString() : null;
                    var appName = root.TryGetProperty("appName", out var nEl) ? nEl.GetString() : null;
                    var target = !string.IsNullOrWhiteSpace(appKey)
                        ? AgentAppCatalog.All.FirstOrDefault(a => string.Equals(a.Key, appKey, StringComparison.OrdinalIgnoreCase))
                        : AgentAppCatalog.Match(appName);
                    if (target is null) { error = "未识别目标应用。"; return false; }

                    openAppKey = target.Key;
                    chip = new AgentActionChip("open_app", "已打开", target.Name, "success", target.Key);
                    return true;
                }
                default:
                    error = $"不支持确认动作：{row.ToolName}";
                    return false;
            }
        }
        catch (JsonException)
        {
            error = "动作参数已损坏，无法执行。";
            return false;
        }
    }

    private static IReadOnlyList<string> ReadJsonStringList(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return el.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
            .Select(e => e.GetString()!.Trim())
            .ToArray();
    }

    private static string TrimForStatus(string text) =>
        text.Length <= 18 ? text : text[..18] + "…";

    // ----------------------------- 显式工具执行方法（供单元测试与确认后内部路径调用） -----------------------------

    internal AgentMemoryEntry? AddMemoryFromTool(string content, IReadOnlyList<string> tags, bool pinned, out string? error)
    {
        error = null;
        var trimmed = (content ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "记忆内容不能为空。";
            return null;
        }

        var now = _now();
        var entry = AgentMemoryEntry.Create(trimmed, tags, pinned, now);
        var next = _workspace with { Memories = [entry, .. _workspace.Memories], UpdatedAt = now };
        if (!TryCommitWorkspace(next, "写入记忆失败"))
        {
            error = SaveError ?? "写入记忆失败。";
            return null;
        }
        return entry;
    }

    internal AgentMemoryEntry? ForgetMemoryFromTool(string keyword, out string? error)
    {
        error = null;
        var trimmed = (keyword ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "请提供要删除的记忆关键词。";
            return null;
        }

        var hit = SearchMemories(trimmed).FirstOrDefault();
        if (hit is null)
        {
            error = $"没有找到包含「{trimmed}」的记忆。";
            return null;
        }

        var next = _workspace with
        {
            Memories = _workspace.Memories.Where(m => m.Id != hit.Id).ToArray(),
            UpdatedAt = _now(),
        };
        if (!TryCommitWorkspace(next, "删除记忆失败"))
        {
            error = SaveError ?? "删除记忆失败。";
            return null;
        }
        return hit;
    }

    internal IReadOnlyList<AgentTaskItem> AddTasksFromTool(IReadOnlyList<string> titles, out string? error)
    {
        error = null;
        var valid = titles.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
        if (valid.Length == 0)
        {
            error = "任务标题不能为空。";
            return Array.Empty<AgentTaskItem>();
        }

        var stamp = _now();
        var created = valid.Select(t => AgentTaskItem.Create(t, stamp)).ToArray();
        var next = _workspace with
        {
            Tasks = [.. created.Reverse(), .. _workspace.Tasks],
            UpdatedAt = stamp,
        };
        if (!TryCommitWorkspace(next, "新建任务失败"))
        {
            error = SaveError ?? "新建任务失败。";
            return Array.Empty<AgentTaskItem>();
        }
        return created;
    }

    internal AgentTaskItem? CompleteTaskFromTool(string keyword, out string? error)
    {
        error = null;
        var trimmed = (keyword ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "请提供任务关键词。";
            return null;
        }

        var hit = _workspace.Tasks.FirstOrDefault(t =>
            !t.Done && t.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
        if (hit is null)
        {
            error = $"没有找到包含「{trimmed}」的未完成任务。";
            return null;
        }

        var stamp = _now();
        var updated = hit with { Done = true, CompletedAt = stamp };
        var next = _workspace with
        {
            Tasks = _workspace.Tasks.Select(t => t.Id == updated.Id ? updated : t).ToArray(),
            UpdatedAt = stamp,
        };
        if (!TryCommitWorkspace(next, "完成任务失败"))
        {
            error = SaveError ?? "完成任务失败。";
            return null;
        }
        return updated;
    }

    internal AgentWorkflow? CreateWorkflowFromTool(
        string name,
        string description,
        IReadOnlyList<string> stepLines,
        out int previewCount,
        out string? error)
    {
        previewCount = 0;
        error = null;
        var cleanName = (name ?? string.Empty).Trim();
        if (cleanName.Length == 0)
        {
            error = "流程名称不能为空。";
            return null;
        }

        var joined = string.Join('\n', stepLines ?? Array.Empty<string>());
        var drafts = AgentCommandEngine.ParseWorkflowSteps(joined, out var problem);
        if (problem is not null || drafts.Count == 0)
        {
            error = problem ?? "未能解析有效流程步骤（步骤需以 记住 / 忘掉 / 新建任务 / 完成 / 打开 开头）。";
            return null;
        }

        var steps = drafts.Select(d => AgentWorkflowStep.Create(d.Kind, d.Argument, d.Tags)).ToArray();
        var now = _now();
        var workflow = AgentWorkflow.Create(cleanName, steps, description, now);
        var preview = AgentWorkflowPlanner.Preview(_workspace, workflow, now);
        previewCount = preview.Lines.Count;

        var existing = _workspace.Workflows.FirstOrDefault(w =>
            string.Equals(w.Name, workflow.Name, StringComparison.OrdinalIgnoreCase));

        var nextList = existing is null
            ? (IReadOnlyList<AgentWorkflow>)[.. _workspace.Workflows, workflow]
            : _workspace.Workflows.Select(w => w.Id == existing.Id
                ? (workflow with { Id = existing.Id, CreatedAt = existing.CreatedAt })
                : w).ToArray();

        var next = _workspace with { Workflows = nextList, UpdatedAt = now };
        if (!TryCommitWorkspace(next, "保存流程失败"))
        {
            error = SaveError ?? "保存流程失败。";
            return null;
        }
        return _workspace.Workflows.First(w => string.Equals(w.Name, workflow.Name, StringComparison.OrdinalIgnoreCase));
    }

    internal bool OpenAppFromTool(string appNameOrKey, out AgentAppTarget? target, out string? error)
    {
        error = null;
        target = AgentAppCatalog.Match(appNameOrKey)
            ?? AgentAppCatalog.All.FirstOrDefault(a => string.Equals(a.Key, appNameOrKey, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            error = $"没有找到应用「{appNameOrKey}」。可用：{string.Join(" / ", AgentAppCatalog.All.Select(a => a.Name))}。";
            return false;
        }

        if (_openApp is null)
        {
            error = "当前窗口未接通应用宿主，无法打开。";
            return false;
        }

        var failure = _openApp(target.Key);
        if (failure is not null)
        {
            error = failure;
            return false;
        }

        SetStatus($"已打开「{target.Name}」");
        return true;
    }
}
