namespace TeachCraft.Core.Agent;

/// <summary>校验过的一步：预览时怎么说、提交后怎么说。</summary>
public sealed record AgentWorkflowResolvedStep(
    int Index,
    AgentWorkflowStep Step,
    string Preview,
    string Done,
    bool Irreversible,
    string? Error);

/// <summary>校验通过的「打开应用」请求。它排在全部可逆步骤之后，只在工作区提交成功后才执行。</summary>
public sealed record AgentWorkflowOpenRequest(int Index, AgentWorkflowStep Step, string AppKey, string AppName);

/// <summary>
/// 一次流程运行的计划：先把全部步骤在内存里走一遍，任何一步过不了就不给 <see cref="Staged"/>，
/// 调用方因此不可能「只执行一半」。<see cref="OpenRequests"/> 永远排在可逆步骤之后。
/// </summary>
public sealed record AgentWorkflowPlan(
    Guid WorkflowId,
    string WorkflowName,
    IReadOnlyList<AgentWorkflowResolvedStep> Steps,
    IReadOnlyList<AgentWorkflowOpenRequest> OpenRequests,
    AgentWorkspace? Staged,
    AgentWorkflowUndoUnit? Undo,
    string? Error)
{
    public bool IsValid => Error is null;
}

/// <summary>预览里的一行。</summary>
public sealed record AgentWorkflowPreviewLine(int Index, string Text, bool Irreversible, bool HasError);

/// <summary>运行预览：每一步会做什么、能不能跑。</summary>
public sealed record AgentWorkflowPreview(
    string WorkflowName,
    IReadOnlyList<AgentWorkflowPreviewLine> Lines,
    bool IsValid,
    string? Error)
{
    public string Text
    {
        get
        {
            var header = $"流程「{WorkflowName}」共 {Lines.Count} 步：";
            var body = string.Join('\n', Lines.Select(line => $"{line.Index}. {line.Text}"));
            var footer = IsValid
                ? (Lines.Any(line => line.Irreversible)
                    ? "全部步骤校验通过。「打开应用」不可撤销，其余步骤可以一次撤销。"
                    : "全部步骤校验通过，运行后可以一次撤销。")
                : $"未通过校验，不会执行：{Error}";
            return $"{header}\n{body}\n{footer}";
        }
    }
}

/// <summary>
/// 流程执行器：纯函数，不读磁盘、不联网、不打开应用。
///
/// 它只做三件事：①把全部步骤在内存里依次校验并算出「提交后的工作区」；
/// ②算出这次运行的撤销单元；③按 Id 精确还原撤销单元。
/// 真正的保存与打开应用由调用方在提交之后做。
/// </summary>
public static class AgentWorkflowPlanner
{
    public static AgentWorkflowPlan Plan(AgentWorkspace workspace, AgentWorkflow workflow, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(workflow);

        var name = (workflow.Name ?? string.Empty).Trim();
        var enabled = (workflow.Steps ?? Array.Empty<AgentWorkflowStep>())
            .Where(step => step is not null && step.Enabled)
            .Select(step => step.Normalized())
            .ToArray();

        var resolved = new List<AgentWorkflowResolvedStep>();
        var errors = new List<string>();
        var openRequests = new List<AgentWorkflowOpenRequest>();
        var staged = workspace;
        var sawIrreversible = false;

        if (name.Length == 0) errors.Add("流程还没有名字");
        if (enabled.Length == 0) errors.Add("流程里没有启用的步骤");

        for (var offset = 0; offset < enabled.Length; offset++)
        {
            var index = offset + 1;
            var step = enabled[offset];
            var error = ResolveStep(
                ref staged,
                step,
                index,
                now,
                sawIrreversible,
                openRequests,
                out var preview,
                out var done,
                out var openRequest);

            if (openRequest is not null) sawIrreversible = true;
            if (error is not null) errors.Add(error);
            resolved.Add(new AgentWorkflowResolvedStep(index, step, preview, done, step.IsIrreversible, error));
        }

        if (errors.Count > 0)
            return new AgentWorkflowPlan(
                workflow.Id,
                name,
                resolved,
                Array.Empty<AgentWorkflowOpenRequest>(),
                Staged: null,
                Undo: null,
                string.Join("；", errors) + "。");

        var undo = BuildUndoUnit(workflow.Id, name, now, workspace, staged);

        return new AgentWorkflowPlan(workflow.Id, name, resolved, openRequests, staged, undo, null);
    }

    /// <summary>运行预览：与真正运行走同一条校验，所以预览说能跑就一定能跑。</summary>
    public static AgentWorkflowPreview Preview(AgentWorkspace workspace, AgentWorkflow workflow, DateTimeOffset now)
    {
        var plan = Plan(workspace, workflow, now);
        var lines = plan.Steps
            .Select(step => new AgentWorkflowPreviewLine(step.Index, step.Preview, step.Irreversible, step.Error is not null))
            .ToArray();
        return new AgentWorkflowPreview(plan.WorkflowName, lines, plan.IsValid, plan.Error);
    }

    /// <summary>
    /// 撤销一次运行：只动这次运行碰过的条目（按 Id 精确匹配），不整库回滚，
    /// 所以运行之后手工改过的其他记忆与任务都原样留着。
    /// 被这次运行删掉的记忆按 <see cref="AgentWorkflowUndoUnit.MemoryOrder"/> 放回原位，
    /// 不是一律插到最前面。
    /// </summary>
    public static AgentWorkspace ApplyUndo(AgentWorkspace workspace, AgentWorkflowUndoUnit undo)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(undo);

        var addedMemoryIds = undo.AddedMemories.Select(memory => memory.Id).ToHashSet();
        var addedTaskIds = undo.AddedTasks.Select(task => task.Id).ToHashSet();

        var memories = workspace.Memories.Where(memory => !addedMemoryIds.Contains(memory.Id)).ToList();
        RestoreRemovedMemories(memories, undo.RemovedMemories, undo.MemoryOrder);

        var tasks = workspace.Tasks.Where(task => !addedTaskIds.Contains(task.Id)).ToList();
        foreach (var completed in undo.CompletedTasks)
        {
            var index = tasks.FindIndex(task => task.Id == completed.Id);
            if (index >= 0) tasks[index] = tasks[index] with { Done = false, CompletedAt = null };
        }

        return workspace with
        {
            Memories = memories,
            Tasks = tasks,
            Undo = null,
            Runs = workspace.Runs
                .Select(record => record.Id == undo.RunId ? record with { Undone = true } : record)
                .ToArray(),
        };
    }

    /// <summary>
    /// 把被删掉的记忆放回原来的位置：插到「运行前顺序里排在它后面的第一条」之前；
    /// 运行之后老师新加的记忆留在原处。已经存在同 Id 的不重复插入。
    /// 没有顺序信息（手改过的文件）时退回「插回最前面」。
    /// </summary>
    private static void RestoreRemovedMemories(
        List<AgentMemoryEntry> memories,
        IReadOnlyList<AgentMemoryEntry> removed,
        IReadOnlyList<Guid>? order)
    {
        if (removed.Count == 0) return;

        var position = new Dictionary<Guid, int>();
        if (order is not null)
        {
            for (var index = 0; index < order.Count; index++)
                if (!position.ContainsKey(order[index])) position[order[index]] = index;
        }

        var present = memories.Select(memory => memory.Id).ToHashSet();
        foreach (var memory in removed.OrderBy(item => position.TryGetValue(item.Id, out var at) ? at : -1))
        {
            if (!present.Add(memory.Id)) continue;

            var insertAt = 0;
            if (position.TryGetValue(memory.Id, out var target))
            {
                insertAt = memories.Count;
                for (var index = 0; index < memories.Count; index++)
                {
                    if (!position.TryGetValue(memories[index].Id, out var other) || other <= target) continue;
                    insertAt = index;
                    break;
                }
            }

            memories.Insert(insertAt, memory);
        }
    }

    private static string? ResolveStep(
        ref AgentWorkspace staged,
        AgentWorkflowStep step,
        int index,
        DateTimeOffset now,
        bool sawIrreversible,
        List<AgentWorkflowOpenRequest> openRequests,
        out string preview,
        out string done,
        out AgentWorkflowOpenRequest? openRequest)
    {
        openRequest = null;
        var label = $"第 {index} 步「{step.KindLabel}」";
        preview = step.KindLabel;
        done = step.KindLabel;

        if (sawIrreversible && !step.IsIrreversible)
        {
            preview = $"{step.KindLabel}（必须排在「打开应用」之前）";
            done = preview;
            return $"{label}排在「打开应用」之后；打开应用不可撤销，必须排在最后";
        }

        switch (step.Kind)
        {
            case AgentWorkflowStepKind.Remember:
            {
                var (content, inlineTags) = AgentCommandEngine.SplitTags(step.Argument);
                if (content.Length == 0) return Fail(label, step.KindLabel, "没有内容", out preview, out done);

                var entry = AgentMemoryEntry.Create(
                    content,
                    inlineTags.Concat(step.Tags),
                    pinned: false,
                    now: now);
                staged = staged with { Memories = [entry, .. staged.Memories] };
                preview = $"将写入记忆：{entry.Content}{TagSuffix(entry)}";
                done = $"已写入记忆：{entry.Content}{TagSuffix(entry)}";
                return null;
            }

            case AgentWorkflowStepKind.Forget:
            {
                if (step.Argument.Length == 0) return Fail(label, step.KindLabel, "没有关键词", out preview, out done);

                var target = AgentCommandEngine.FindMemory(staged.Memories, step.Argument);
                if (target is null)
                    return Fail(label, step.KindLabel, $"没有找到包含「{step.Argument}」的记忆", out preview, out done);

                staged = staged with { Memories = staged.Memories.Where(memory => memory.Id != target.Id).ToArray() };
                preview = $"将删除记忆：{target.Content}";
                done = $"已删除记忆：{target.Content}";
                return null;
            }

            case AgentWorkflowStepKind.TaskAdd:
            {
                if (step.Argument.Length == 0) return Fail(label, step.KindLabel, "没有标题", out preview, out done);

                var task = AgentTaskItem.Create(step.Argument, now);
                staged = staged with { Tasks = [task, .. staged.Tasks] };
                preview = $"将新建任务：{task.Title}";
                done = $"已新建任务：{task.Title}";
                return null;
            }

            case AgentWorkflowStepKind.TaskDone:
            {
                if (step.Argument.Length == 0) return Fail(label, step.KindLabel, "没有关键词", out preview, out done);

                var target = AgentCommandEngine.FindOpenTask(staged.Tasks, step.Argument);
                if (target is null)
                    return Fail(label, step.KindLabel, $"没有找到未完成且包含「{step.Argument}」的任务", out preview, out done);

                var completed = target with { Done = true, CompletedAt = now };
                staged = staged with
                {
                    Tasks = staged.Tasks.Select(task => task.Id == completed.Id ? completed : task).ToArray(),
                };
                preview = $"将完成任务：{completed.Title}";
                done = $"已完成任务：{completed.Title}";
                return null;
            }

            case AgentWorkflowStepKind.OpenApp:
            {
                var target = AgentAppCatalog.Match(step.Argument);
                if (target is null)
                {
                    var names = string.Join(" / ", AgentAppCatalog.All.Select(app => app.Name));
                    return Fail(label, step.KindLabel, $"认不出应用「{step.Argument}」。可以打开：{names}", out preview, out done);
                }

                openRequest = new AgentWorkflowOpenRequest(index, step, target.Key, target.Name);
                openRequests.Add(openRequest);
                preview = $"将打开 {target.Name}（不可逆，无法撤销）";
                done = $"已请求打开 {target.Name}（不可逆）";
                return null;
            }

            default:
                return Fail(label, step.KindLabel, "认不出这一步要做什么", out preview, out done);
        }
    }

    /// <summary>一步没通过校验：预览行只说「哪一步 + 原因」，完整句子留给 <see cref="AgentWorkflowPlan.Error"/>。</summary>
    private static string? Fail(string label, string kindLabel, string reason, out string preview, out string done)
    {
        preview = $"{kindLabel}：{reason}";
        done = preview;
        return $"{label}{reason}";
    }

    /// <summary>
    /// 撤销单元按「运行前 → 提交后」的净变化算，不按步骤顺序记账。
    /// 同一次运行里先写入又删除同一条记忆，净效果是零——撤销时既不会删掉什么，也不会把它复活。
    /// </summary>
    private static AgentWorkflowUndoUnit BuildUndoUnit(
        Guid workflowId,
        string name,
        DateTimeOffset now,
        AgentWorkspace before,
        AgentWorkspace after)
    {
        var beforeMemoryIds = before.Memories.Select(memory => memory.Id).ToHashSet();
        var afterMemoryIds = after.Memories.Select(memory => memory.Id).ToHashSet();
        var beforeTaskIds = before.Tasks.Select(task => task.Id).ToHashSet();

        var afterTasks = new Dictionary<Guid, AgentTaskItem>();
        foreach (var task in after.Tasks) afterTasks[task.Id] = task;

        var addedMemories = after.Memories.Where(memory => !beforeMemoryIds.Contains(memory.Id)).ToArray();
        var removedMemories = before.Memories.Where(memory => !afterMemoryIds.Contains(memory.Id)).ToArray();
        var addedTasks = after.Tasks.Where(task => !beforeTaskIds.Contains(task.Id)).ToArray();
        var completedTasks = before.Tasks
            .Where(task => !task.Done
                && afterTasks.TryGetValue(task.Id, out var updated)
                && updated.Done)
            .ToArray();

        return new AgentWorkflowUndoUnit(
            Guid.NewGuid(),
            workflowId,
            name,
            now,
            addedMemories,
            removedMemories,
            addedTasks,
            completedTasks,
            before.Memories.Select(memory => memory.Id).ToArray());
    }

    private static string TagSuffix(AgentMemoryEntry entry) => entry.HasTags ? $" {entry.TagLine}" : string.Empty;
}
