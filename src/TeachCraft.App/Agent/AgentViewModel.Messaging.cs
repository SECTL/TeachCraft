using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

public sealed partial class AgentViewModel
{
    /// <summary>
    /// 发送输入：所有输入都先经 <see cref="AgentCommandEngine"/> 在本机解析，绝不因为开了模型就把「记住 / 新建任务 / 打开应用」等本机命令发到外网；
    /// 只有本地无法解析为命令的对话（<see cref="AgentCommandKind.Guidance"/>）在模型连接启用且完整配置时才送往模型。
    /// </summary>
    public async Task SendAsync()
    {
        if (IsBusy) return;
        var text = (Input ?? string.Empty).Trim();
        if (text.Length == 0) return;

        var session = EnsureActiveSession();
        var intent = AgentCommandEngine.Parse(text);
        if (intent.Kind == AgentCommandKind.Guidance && IsModelActive)
        {
            await SendToModelAsync(text, session).ConfigureAwait(false);
            return;
        }

        // 流程运行与撤销各自是一次事务：校验、提交、撤销都不能拆成多次保存。
        if (intent.Kind == AgentCommandKind.WorkflowRun)
        {
            RunWorkflowCore(intent.Argument, userText: text, recordUserTurn: true);
            return;
        }

        if (intent.Kind == AgentCommandKind.WorkflowUndo)
        {
            UndoLastWorkflowRun(text, recordUserTurn: true);
            return;
        }

        if (intent.Kind is AgentCommandKind.WorkflowCreate or AgentCommandKind.WorkflowDelete)
        {
            ApplyWorkflowEditCommand(intent, session, text);
            return;
        }

        // 「清空」要在追加本条命令之前生效，并顺带按当前常驻记忆刷新该会话快照。
        if (intent.Kind == AgentCommandKind.SessionCleared)
        {
            CancelRenameSession();
            BumpSessionClearVersion(session.Id);
            var refreshedPinnedIds = _workspace.PinnedMemories.Select(m => m.Id).ToArray();
            session = session with
            {
                Turns = Array.Empty<AgentTurn>(),
                MemorySnapshotIds = refreshedPinnedIds,
            };
        }

        var original = _workspace;
        var reply = Apply(intent, session);
        var turns = Commit(session, text, reply, originalOnFailure: original);
        if (turns >= 0)
            SetStatus($"已记录 · {turns} 条对话");
    }

    /// <summary>同步入口：本地路径当场返回；模型路径会阻塞到请求结束，界面层一律用 <see cref="SendAsync"/>。</summary>
    public void Send() => SendAsync().GetAwaiter().GetResult();

    private int Commit(AgentSession session, string userText, string reply, AgentWorkspace? originalOnFailure = null)
        => CommitTurns(session, userText, recordUserTurn: true, reply, _now(), originalOnFailure);

    /// <summary>
    /// 事务性地把一轮对话连同已变更工作区写盘：成功才清输入框、刷新 UI；
    /// 失败则完整回滚工作区并保留老师输入草稿，在状态栏报错。
    /// </summary>
    private int CommitTurns(
        AgentSession session,
        string? userText,
        bool recordUserTurn,
        string reply,
        DateTimeOffset stamp,
        AgentWorkspace? originalOnFailure = null)
    {
        var original = originalOnFailure ?? _workspace;
        var next = WithTurns(_workspace, session, userText, recordUserTurn, reply, stamp);
        _workspace = next;

        if (!Persist())
        {
            var error = SaveError ?? "保存 Agent 工作区失败。";
            _workspace = original;
            RefreshAll();
            SetStatus($"未能保存到本机，已保留草稿并回滚：{error}", error: true);
            return -1;
        }

        Input = string.Empty;
        RefreshAll();
        return _workspace.Sessions.FirstOrDefault(item => item.Id == session.Id)?.TurnCount ?? 0;
    }

    /// <summary>纯函数：算出追加这一轮对话后的工作区，不保存、不刷新。</summary>
    private static AgentWorkspace WithTurns(
        AgentWorkspace workspace,
        AgentSession session,
        string? userText,
        bool recordUserTurn,
        string reply,
        DateTimeOffset stamp)
    {
        var turns = session.Turns.ToList();
        var withUserTurn = recordUserTurn && !string.IsNullOrEmpty(userText);
        if (withUserTurn) turns.Add(new AgentTurn(AgentTurnRole.User, userText!, stamp));
        turns.Add(new AgentTurn(AgentTurnRole.Assistant, reply, stamp));

        var title = session.Title;
        if (withUserTurn && IsDefaultTitle(title) && session.Turns.All(turn => turn.Role != AgentTurnRole.User))
            title = DeriveTitle(userText!);

        var updated = session with { Title = title, Turns = turns, UpdatedAt = stamp };
        return ReplaceSession(workspace, updated) with { UpdatedAt = stamp };
    }

    private string Apply(AgentIntent intent, AgentSession session) => intent.Kind switch
    {
        AgentCommandKind.Help => AgentCommandEngine.HelpText,
        AgentCommandKind.Guidance => AgentCommandEngine.Guidance,
        AgentCommandKind.MemoryAdded => ApplyMemoryAdded(intent),
        AgentCommandKind.MemoryList => AgentCommandEngine.FormatMemoryList(SearchMemories(intent.Argument), intent.Argument),
        AgentCommandKind.MemoryRemoved => ApplyMemoryRemoved(intent),
        AgentCommandKind.TaskAdded => ApplyTaskAdded(intent),
        AgentCommandKind.TaskList => AgentCommandEngine.FormatTaskList(_workspace.Tasks),
        AgentCommandKind.TaskCompleted => ApplyTaskCompleted(intent),
        AgentCommandKind.Summary => AgentCommandEngine.Summarize(session, _workspace.PinnedMemories, _workspace.Tasks),
        AgentCommandKind.AppSummary => ApplyAppSummary(intent),
        AgentCommandKind.SessionCleared => "已清空当前会话的对话记录；记忆与任务都保留，常驻快照已更新。",
        AgentCommandKind.OpenApp => ApplyOpenApp(intent),
        AgentCommandKind.WorkflowList => FormatWorkflowList(),
        AgentCommandKind.WorkflowUsage => AgentCommandEngine.WorkflowUsage(intent.Argument),
        AgentCommandKind.WorkflowPreview => FormatWorkflowPreview(intent.Argument),
        _ => AgentCommandEngine.Guidance,
    };

    private string ApplyMemoryAdded(AgentIntent intent)
    {
        var content = (intent.Argument ?? string.Empty).Trim();
        if (content.Length == 0) return "要记住什么？例如「记住 周三下午不排公开课 #安排」。";

        var entry = AgentMemoryEntry.Create(content, intent.Tags, pinned: false, now: _now());
        _workspace = _workspace with { Memories = [entry, .. _workspace.Memories], UpdatedAt = _now() };
        var tags = entry.HasTags ? $"（{entry.TagLine}）" : string.Empty;
        return $"已记住：{entry.Content}{tags}\n在右侧记忆库可以设为常驻，之后每个新会话都会带入。";
    }

    private string ApplyMemoryRemoved(AgentIntent intent)
    {
        var query = (intent.Argument ?? string.Empty).Trim();
        if (query.Length == 0) return "要忘掉哪一条？例如「/忘掉 公开课」。";

        var target = AgentCommandEngine.FindMemory(_workspace.Memories, query);
        if (target is null) return $"没有找到包含「{query}」的记忆。";

        _workspace = _workspace with
        {
            Memories = _workspace.Memories.Where(memory => memory.Id != target.Id).ToArray(),
            UpdatedAt = _now(),
        };
        return $"已删除记忆：{target.Content}";
    }

    private string ApplyTaskAdded(AgentIntent intent)
    {
        var title = (intent.Argument ?? string.Empty).Trim();
        if (title.Length == 0) return AgentCommandEngine.FormatTaskList(_workspace.Tasks);

        var task = AgentTaskItem.Create(title, _now());
        _workspace = _workspace with { Tasks = [task, .. _workspace.Tasks], UpdatedAt = _now() };
        return $"已新建任务：{task.Title}";
    }

    private string ApplyTaskCompleted(AgentIntent intent)
    {
        var query = (intent.Argument ?? string.Empty).Trim();
        if (query.Length == 0) return "要完成哪一项？例如「/完成 座位表」。";

        var target = AgentCommandEngine.FindOpenTask(_workspace.Tasks, query);
        if (target is null) return $"没有找到未完成且包含「{query}」的任务。";

        var updated = target with { Done = true, CompletedAt = _now() };
        _workspace = _workspace with
        {
            Tasks = _workspace.Tasks.Select(task => task.Id == updated.Id ? updated : task).ToArray(),
            UpdatedAt = _now(),
        };
        return $"已完成任务：{updated.Title}";
    }

    private string ApplyOpenApp(AgentIntent intent)
    {
        if (string.IsNullOrWhiteSpace(intent.AppKey))
        {
            var names = string.Join(" / ", AgentAppCatalog.All.Select(target => target.Name));
            return $"没有找到「{intent.Argument}」。可以打开：{names}。";
        }

        var error = _openApp?.Invoke(intent.AppKey);
        return error is null
            ? $"已打开 {intent.Argument}。"
            : $"打开 {intent.Argument} 失败：{error}";
    }

    /// <summary>
    /// /概况 [应用名]：永远在本机计算，只返回各应用的计数与布尔状态；不调用模型、不联网。
    /// 带应用名时只返回该应用；认不出应用名时列出可用应用名。
    /// </summary>
    private string ApplyAppSummary(AgentIntent intent)
    {
        if (!string.IsNullOrWhiteSpace(intent.AppKey))
        {
            var one = ReadAppSummaries(intent.AppKey);
            return one.Count == 0
                ? $"没有找到应用「{intent.Argument}」。可用：{string.Join(" / ", AgentAppCatalog.All.Select(target => target.Name))}。"
                : AgentAppSummaryCatalog.FormatForCommand(AgentAppSummaryCatalog.FilterPiiFree(one));
        }

        if (!string.IsNullOrWhiteSpace(intent.Argument))
        {
            return $"没有找到应用「{intent.Argument}」。可用：{string.Join(" / ", AgentAppCatalog.All.Select(target => target.Name))}。";
        }

        var all = ReadAppSummaries();
        return AgentAppSummaryCatalog.FormatForCommand(AgentAppSummaryCatalog.FilterPiiFree(all));
    }
}
