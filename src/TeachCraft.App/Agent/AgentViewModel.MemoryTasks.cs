using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

public sealed partial class AgentViewModel
{
    // ----------------------------- 记忆 -----------------------------

    public void AddMemory()
    {
        var (content, inlineTags) = AgentCommandEngine.SplitTags(NewMemoryText);
        if (content.Length == 0)
        {
            SetStatus("记忆内容不能为空。", error: true);
            return;
        }

        var tags = AgentMemoryEntry.NormalizeTags(inlineTags.Concat(SplitTagText(NewMemoryTagsText)));

        var now = _now();
        var entry = AgentMemoryEntry.Create(content, tags, NewMemoryPinned, now);
        var next = _workspace with { Memories = [entry, .. _workspace.Memories], UpdatedAt = now };
        if (!TryCommitWorkspace(next, "新增记忆没有保存，已保留草稿并回滚"))
            return;

        NewMemoryText = string.Empty;
        NewMemoryTagsText = string.Empty;
        NewMemoryPinned = false;
        IsMemoryComposerOpen = false;
        SetStatus($"已新增记忆：{entry.Content}");
    }

    public void TogglePin(AgentMemoryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var memory = _workspace.Memories.FirstOrDefault(item => item.Id == row.Id);
        if (memory is null) return;

        var updated = memory with { Pinned = !memory.Pinned, UpdatedAt = _now() };
        var next = ReplaceMemory(_workspace, updated, _now());
        if (!TryCommitWorkspace(next, "调整常驻状态失败，已回滚"))
            return;

        SetStatus(updated.Pinned ? $"已设为常驻：{updated.Content}" : $"已取消常驻：{updated.Content}");
    }

    public void CommitMemoryEdit(AgentMemoryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var memory = _workspace.Memories.FirstOrDefault(item => item.Id == row.Id);
        if (memory is null) return;

        var content = (row.Content ?? string.Empty).Trim();
        if (content.Length == 0)
        {
            row.Content = memory.Content;
            SetStatus("记忆内容不能为空。", error: true);
            return;
        }

        if (content == memory.Content) return;

        var updated = memory with { Content = content, UpdatedAt = _now() };
        var next = ReplaceMemory(_workspace, updated, _now());
        if (!TryCommitWorkspace(next, "保存记忆修改失败，已回滚"))
            return;

        SetStatus("记忆已更新");
    }

    /// <summary>编辑记忆时按 Esc 取消改动，还原为已落盘的原文。</summary>
    public void RevertMemoryEdit(AgentMemoryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var memory = _workspace.Memories.FirstOrDefault(item => item.Id == row.Id);
        if (memory is null) return;
        row.Content = memory.Content;
    }

    public void RemoveMemory(AgentMemoryRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var target = _workspace.Memories.FirstOrDefault(item => item.Id == row.Id);
        if (target is null) return;

        var next = _workspace with
        {
            Memories = _workspace.Memories.Where(memory => memory.Id != row.Id).ToArray(),
            UpdatedAt = _now(),
        };
        if (!TryCommitWorkspace(next, "删除记忆失败，已回滚"))
            return;

        SetStatus($"已删除记忆：{target.Content}");
    }

    private static AgentWorkspace ReplaceMemory(AgentWorkspace workspace, AgentMemoryEntry updated, DateTimeOffset now) =>
        workspace with
        {
            Memories = workspace.Memories
                .Select(memory => memory.Id == updated.Id ? updated : memory)
                .ToArray(),
            UpdatedAt = now,
        };

    private IReadOnlyList<AgentMemoryEntry> SearchMemories(string? query)
        => AgentCommandEngine.SearchMemories(_workspace.Memories, query);

    private void RefreshMemories()
    {
        Memories.Clear();
        foreach (var memory in SearchMemories(MemorySearch))
            Memories.Add(new AgentMemoryRowViewModel(memory));

        OnPropertyChanged(nameof(HasMemories));
        OnPropertyChanged(nameof(HasAnyMemories));
        OnPropertyChanged(nameof(IsMemorySearchActive));
        OnPropertyChanged(nameof(ShowMemoryNoMatch));
        OnPropertyChanged(nameof(MemoryCount));
        OnPropertyChanged(nameof(PinnedCount));
        OnPropertyChanged(nameof(MemoryCountText));
    }

    // ----------------------------- 任务 -----------------------------

    public void AddTask()
    {
        var title = (NewTaskText ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            SetStatus("任务标题不能为空。", error: true);
            return;
        }

        var now = _now();
        var task = AgentTaskItem.Create(title, now);
        var next = _workspace with { Tasks = [task, .. _workspace.Tasks], UpdatedAt = now };
        if (!TryCommitWorkspace(next, "新建任务没有保存，已保留草稿并回滚"))
            return;

        NewTaskText = string.Empty;
        SetStatus($"已新建任务：{task.Title}");
    }

    public void ToggleTask(AgentTaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var task = _workspace.Tasks.FirstOrDefault(item => item.Id == row.Id);
        if (task is null) return;

        var now = _now();
        var updated = task with
        {
            Done = !task.Done,
            CompletedAt = task.Done ? null : now,
        };
        var next = _workspace with
        {
            Tasks = _workspace.Tasks.Select(item => item.Id == updated.Id ? updated : item).ToArray(),
            UpdatedAt = now,
        };
        if (!TryCommitWorkspace(next, "更新任务状态失败，已回滚"))
            return;

        SetStatus(updated.Done ? $"已完成：{updated.Title}" : $"已恢复：{updated.Title}");
    }

    public void RemoveTask(AgentTaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var target = _workspace.Tasks.FirstOrDefault(item => item.Id == row.Id);
        if (target is null) return;

        var next = _workspace with
        {
            Tasks = _workspace.Tasks.Where(item => item.Id != row.Id).ToArray(),
            UpdatedAt = _now(),
        };
        if (!TryCommitWorkspace(next, "删除任务失败，已回滚"))
            return;

        SetStatus($"已删除任务：{target.Title}");
    }

    private void RefreshTasks()
    {
        Tasks.Clear();
        foreach (var task in _workspace.Tasks.OrderBy(task => task.Done).ThenByDescending(task => task.CreatedAt))
            Tasks.Add(new AgentTaskRowViewModel(task));

        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(OpenTaskCount));
        OnPropertyChanged(nameof(TotalTaskCount));
        OnPropertyChanged(nameof(TaskCountText));
        OnPropertyChanged(nameof(TaskTotalText));
        OnPropertyChanged(nameof(OpenTaskSummaryText));
        OnPropertyChanged(nameof(InspectorToggleLabel));
    }
}
