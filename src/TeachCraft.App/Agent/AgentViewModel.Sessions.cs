using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

public sealed partial class AgentViewModel
{
    public AgentSessionRowViewModel? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (value is null) return;
            SelectSession(value);
        }
    }

    private readonly Dictionary<Guid, long> _sessionClearVersions = new();

    private long GetSessionClearVersion(Guid sessionId) =>
        _sessionClearVersions.TryGetValue(sessionId, out var version) ? version : 0;

    private void BumpSessionClearVersion(Guid sessionId) =>
        _sessionClearVersions[sessionId] = GetSessionClearVersion(sessionId) + 1;

    /// <summary>切换当前会话；若流式响应尚未结束，先优雅停止当前生成避免串台。</summary>
    public void SelectSession(AgentSessionRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_syncing || row.Id == _selectedSession?.Id) return;

        CancelRenameSession();
        if (IsBusy) CancelGeneration();

        var session = _workspace.Sessions.FirstOrDefault(s => s.Id == row.Id);
        if (session is null) return;

        if (session.IsArchived)
        {
            UnarchiveSession(row);
            return;
        }

        var next = _workspace with { ActiveSessionId = row.Id, UpdatedAt = _now() };
        if (!TryCommitWorkspace(next, "切换会话没有保存，已保留原状态"))
            return;

        SetStatus($"已切换到「{row.Title}」");
    }

    public void NewSession()
    {
        CancelRenameSession();
        if (IsBusy) CancelGeneration();
        var session = CreateSession();
        var next = _workspace with
        {
            Sessions = [.. _workspace.Sessions, session],
            ActiveSessionId = session.Id,
            UpdatedAt = _now(),
        };
        if (!TryCommitWorkspace(next, "新建会话失败，已回滚"))
            return;

        SetStatus("已新建会话");
    }

    public void ArchiveSession(AgentSessionRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var target = _workspace.Sessions.FirstOrDefault(s => s.Id == row.Id);
        if (target is null) return;
        if (target.IsArchived)
        {
            UnarchiveSession(row);
            return;
        }

        if (_workspace.ActiveSessionId == row.Id)
            CancelRenameSession();
        if (IsBusy && _workspace.ActiveSessionId == row.Id)
            CancelGeneration();

        var now = _now();
        var updatedSessions = _workspace.Sessions
            .Select(s => s.Id == row.Id ? s with { IsArchived = true, UpdatedAt = now } : s)
            .ToList();

        Guid activeId;
        var nextActive = updatedSessions
            .Where(s => !s.IsArchived)
            .OrderByDescending(s => s.UpdatedAt)
            .FirstOrDefault();

        if (nextActive is not null)
        {
            activeId = _workspace.ActiveSessionId == row.Id || _workspace.ActiveSessionId is null
                ? nextActive.Id
                : _workspace.ActiveSessionId.Value;
            if (!updatedSessions.Any(s => s.Id == activeId && !s.IsArchived))
                activeId = nextActive.Id;
        }
        else
        {
            var fresh = CreateSession();
            updatedSessions.Add(fresh);
            activeId = fresh.Id;
        }

        var next = _workspace with
        {
            Sessions = updatedSessions,
            ActiveSessionId = activeId,
            UpdatedAt = now,
        };
        if (!TryCommitWorkspace(next, $"归档「{row.Title}」失败，已回滚"))
            return;

        IsArchivedListExpanded = true;
        SetStatus($"已归档「{row.Title}」");
    }

    public void UnarchiveSession(AgentSessionRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var target = _workspace.Sessions.FirstOrDefault(s => s.Id == row.Id);
        if (target is null) return;

        CancelRenameSession();
        if (IsBusy) CancelGeneration();

        var now = _now();
        var updated = target with { IsArchived = false, UpdatedAt = now };
        var next = ReplaceSession(_workspace, updated) with
        {
            ActiveSessionId = updated.Id,
            UpdatedAt = now,
        };
        if (!TryCommitWorkspace(next, $"恢复「{updated.Title}」失败，已回滚"))
            return;

        SetStatus($"已恢复并打开「{updated.Title}」");
    }

    public void DeleteSession(AgentSessionRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var target = _workspace.Sessions.FirstOrDefault(s => s.Id == row.Id);
        if (target is null) return;

        if (!target.IsArchived && _workspace.Sessions.Count <= 1)
        {
            SetStatus("至少保留一个会话。", error: true);
            return;
        }

        if (_workspace.ActiveSessionId == row.Id)
            CancelRenameSession();
        if (IsBusy && _workspace.ActiveSessionId == row.Id)
            CancelGeneration();

        var remaining = _workspace.Sessions.Where(session => session.Id != row.Id).ToList();
        var activeRemaining = remaining.Where(s => !s.IsArchived).OrderByDescending(s => s.UpdatedAt).ToList();

        Guid activeId;
        if (activeRemaining.Count == 0)
        {
            var fresh = CreateSession();
            remaining.Add(fresh);
            activeId = fresh.Id;
        }
        else
        {
            activeId = _workspace.ActiveSessionId == row.Id || !activeRemaining.Any(s => s.Id == _workspace.ActiveSessionId)
                ? activeRemaining[0].Id
                : _workspace.ActiveSessionId!.Value;
        }

        var next = _workspace with { Sessions = remaining, ActiveSessionId = activeId, UpdatedAt = _now() };
        if (!TryCommitWorkspace(next, $"删除「{row.Title}」失败，已回滚"))
            return;

        SetStatus($"已删除「{row.Title}」");
    }

    public void BeginRenameRow(AgentSessionRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.IsArchived)
            UnarchiveSession(row);
        else if (_workspace.ActiveSessionId != row.Id)
            SelectSession(row);

        BeginRenameSession();
    }

    public string BuildSessionTranscript(AgentSessionRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var session = _workspace.Sessions.FirstOrDefault(s => s.Id == row.Id);
        if (session is null || session.Turns.Count == 0) return string.Empty;

        return string.Join(
            Environment.NewLine,
            session.Turns.Select(turn => $"[{turn.TimeLabel}] {(turn.Role == AgentTurnRole.User ? "你" : "Agent")}：{turn.Text}"));
    }

    public void RenameActiveSession()
    {
        var session = _workspace.ActiveSession;
        if (session is null) return;

        var title = (RenameDraft ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            SetStatus("会话名称不能为空。", error: true);
            return;
        }

        var next = ReplaceSession(_workspace, session with { Title = title, UpdatedAt = _now() }) with { UpdatedAt = _now() };
        if (!TryCommitWorkspace(next, "会话改名失败，已回滚"))
            return;

        RenameDraft = string.Empty;
        IsRenamingSession = false;
        SetStatus($"会话已改名为「{title}」");
    }

    public void ClearActiveSession()
    {
        var session = _workspace.ActiveSession;
        if (session is null) return;

        CancelRenameSession();
        BumpSessionClearVersion(session.Id);
        if (IsBusy) CancelGeneration();

        var pinnedIds = _workspace.PinnedMemories.Select(m => m.Id).ToArray();
        var greeting = AgentCommandEngine.Greeting(pinnedIds.Length, _workspace.OpenTaskCount);
        var now = _now();
        var cleared = session with
        {
            Turns = [new AgentTurn(AgentTurnRole.Assistant, greeting, now)],
            MemorySnapshotIds = pinnedIds,
            UpdatedAt = now,
        };
        var next = ReplaceSession(_workspace, cleared) with { UpdatedAt = now };
        if (!TryCommitWorkspace(next, "清空会话失败，已回滚"))
            return;

        SetStatus("已清空当前会话，并刷新常驻记忆快照");
    }

    private AgentSession CreateSession()
    {
        var pinned = _workspace.PinnedMemories.Select(memory => memory.Id).ToArray();
        var stamp = _now();
        var session = AgentSession.Create("新会话", pinned, stamp);
        var greeting = AgentCommandEngine.Greeting(pinned.Length, _workspace.OpenTaskCount);
        return session with { Turns = [new AgentTurn(AgentTurnRole.Assistant, greeting, stamp)] };
    }

    private AgentSession EnsureActiveSession()
    {
        if (_workspace.ActiveSession is { } existing) return existing;

        var created = CreateSession();
        _workspace = _workspace with
        {
            Sessions = [.. _workspace.Sessions, created],
            ActiveSessionId = created.Id,
        };
        return created;
    }

    private static bool IsDefaultTitle(string title) =>
        string.IsNullOrWhiteSpace(title) || title is "新会话" or "未命名会话";

    private static string DeriveTitle(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        if (flat.StartsWith('/')) flat = flat.TrimStart('/');
        return flat.Length <= 16 ? flat : flat[..16] + "…";
    }

    private static AgentWorkspace ReplaceSession(AgentWorkspace workspace, AgentSession session) =>
        workspace with
        {
            Sessions = workspace.Sessions
                .Select(item => item.Id == session.Id ? session : item)
                .ToArray(),
        };

    private void RebuildSessions()
    {
        _syncing = true;
        var activeId = _workspace.ActiveSession?.Id;
        var query = (SessionSearch ?? string.Empty).Trim();
        var totalSessions = _workspace.Sessions.Count;

        bool MatchesFilter(AgentSession s) =>
            query.Length == 0
            || s.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || s.Turns.Any(t => t.Text.Contains(query, StringComparison.OrdinalIgnoreCase));

        Sessions.Clear();
        foreach (var session in _workspace.Sessions
                     .Where(s => !s.IsArchived && MatchesFilter(s))
                     .OrderByDescending(item => item.UpdatedAt))
        {
            Sessions.Add(new AgentSessionRowViewModel(session, session.Id == activeId, canDelete: totalSessions > 1));
        }

        ArchivedSessions.Clear();
        foreach (var archived in _workspace.Sessions
                     .Where(s => s.IsArchived && MatchesFilter(s))
                     .OrderByDescending(item => item.UpdatedAt))
        {
            ArchivedSessions.Add(new AgentSessionRowViewModel(archived, isActive: false, canDelete: true));
        }

        _selectedSession = Sessions.FirstOrDefault(row => row.Id == activeId);
        _syncing = false;

        OnPropertyChanged(nameof(SelectedSession));
        OnPropertyChanged(nameof(ActiveSessionTitle));
        OnPropertyChanged(nameof(SessionCount));
        OnPropertyChanged(nameof(ArchivedCount));
        OnPropertyChanged(nameof(HasArchivedSessions));
        OnPropertyChanged(nameof(ShowArchivedSection));
        OnPropertyChanged(nameof(ShowSessionNoMatch));
        OnPropertyChanged(nameof(SessionCountText));
        OnPropertyChanged(nameof(ArchivedCountText));
        OnPropertyChanged(nameof(ShowSessionFilter));
    }

    private void RefreshTurns()
    {
        Turns.Clear();
        var session = _workspace.ActiveSession;
        if (session is not null)
        {
            foreach (var turn in session.Turns)
                Turns.Add(new AgentTurnRowViewModel(turn));
        }

        OnPropertyChanged(nameof(HasTurns));
        OnPropertyChanged(nameof(IsHomeEmpty));
        OnPropertyChanged(nameof(TurnCount));
        OnPropertyChanged(nameof(ThreadMetaText));
        OnPropertyChanged(nameof(ActiveSessionTitle));
        OnPropertyChanged(nameof(ActiveSessionSnapshotSummary));
        OnPropertyChanged(nameof(HasActiveSessionSnapshot));
    }
}
