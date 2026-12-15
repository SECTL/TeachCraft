using System.Collections.ObjectModel;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

public sealed partial class AgentViewModel
{
    private Guid? _selectedWorkflowId;

    public bool HasWorkflows => Workflows.Count > 0;

    public string WorkflowCountText => Workflows.Count == 0 ? "还没有流程" : $"{Workflows.Count} 个流程";

    /// <summary>上一次流程运行留下了可撤销的记忆 / 任务变化。</summary>
    public bool CanUndoWorkflow => _workspace.Undo is { HasChanges: true };

    public string UndoWorkflowLabel => _workspace.Undo is { HasChanges: true } undo
        ? $"撤销上次运行（{undo.WorkflowName}）"
        : "撤销上次运行";

    public bool HasRunHistory => _workspace.Runs.Count > 0;

    /// <summary>运行状态：最近一次流程运行做了什么、还能不能撤销。</summary>
    public string LastRunText
    {
        get
        {
            if (_workspace.Runs.Count == 0) return string.Empty;

            var record = _workspace.Runs[0];
            if (record.Undone) return $"上次运行：{record.WorkflowName} · 已撤销";
            if (!record.Committed) return $"上次运行：{record.WorkflowName} · 未执行";

            var undoable = _workspace.Undo is { } undo && undo.RunId == record.Id && undo.HasChanges;
            return $"上次运行：{record.WorkflowName} · 已保存 {record.Lines.Count} 步" + (undoable ? " · 可撤销" : string.Empty);
        }
    }

    /// <summary>点一下展开运行预览，再点一下收起；同一时间只展开一条。</summary>
    public void ToggleWorkflowPreview(AgentWorkflowRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var nextId = _selectedWorkflowId == row.Id ? (Guid?)null : row.Id;
        SelectWorkflowRow(nextId);
        if (nextId is not null)
            SelectInspectorTab(AgentInspectorTab.Workflows);
    }

    /// <summary>界面上的「运行」：只在这一刻、这一次点击里执行。</summary>
    public AgentWorkflowRunResult RunWorkflow(AgentWorkflowRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return RunWorkflowCore(row.Id.ToString(), userText: null, recordUserTurn: false);
    }

    public AgentWorkflowRunResult RunWorkflow(string name) =>
        RunWorkflowCore(name, userText: null, recordUserTurn: false);

    /// <summary>
    /// 运行一个流程。顺序是固定的：①在内存里把全部步骤校验一遍，任何一步不过就零修改返回；
    /// ②把记忆、任务、撤销单元、运行记录与这一轮对话合成一份工作区，只保存一次；
    /// ③保存失败就整次回滚；④保存成功之后才执行「打开应用」。
    /// 全程不碰模型客户端，也不发起网络请求。
    /// </summary>
    private AgentWorkflowRunResult RunWorkflowCore(string? nameOrId, string? userText, bool recordUserTurn)
    {
        var now = _now();
        var session = EnsureActiveSession();
        var original = _workspace;
        var workflow = ResolveWorkflow(nameOrId, out var resolveError);

        if (workflow is null)
        {
            CommitTurns(session, userText, recordUserTurn, resolveError, now);
            SetStatus(resolveError, error: true);
            return AgentWorkflowRunResult.Rejected(Guid.Empty, (nameOrId ?? string.Empty).Trim(), resolveError, now);
        }

        var plan = AgentWorkflowPlanner.Plan(original, workflow, now);
        if (!plan.IsValid)
        {
            var planError = plan.Error ?? "流程没有通过校验。";
            var rejected = $"流程「{plan.WorkflowName}」没有执行：{planError}\n工作区没有做任何修改。";
            CommitTurns(session, userText, recordUserTurn, rejected, now);
            SetStatus($"流程「{plan.WorkflowName}」未通过校验，没有做任何修改", error: true);
            return AgentWorkflowRunResult.Rejected(
                workflow.Id, plan.WorkflowName, planError, now, ToOutcomes(plan));
        }

        var record = new AgentWorkflowRunRecord(
            plan.Undo!.RunId,
            workflow.Id,
            plan.WorkflowName,
            now,
            Committed: true,
            Undone: false,
            plan.Steps.Select(step => step.Done).ToArray(),
            null);

        // 若本次运行没有改动记忆或任务（例如只有「打开应用」），保留先前仍可撤销的 Undo 单元不被覆盖销毁。
        var next = plan.Staged! with
        {
            Undo = plan.Undo.HasChanges ? plan.Undo : original.Undo,
            Runs = PrependRun(original.Runs, record),
        };
        var reply = BuildRunReply(plan, fromButton: !recordUserTurn);
        next = WithTurns(next, session, userText, recordUserTurn, reply, now);

        _workspace = next;
        if (!Persist())
        {
            var error = SaveError ?? "保存 Agent 工作区失败。";
            _workspace = original;
            RefreshAll();
            SetStatus($"流程「{plan.WorkflowName}」没有保存，已整次回滚：{error}", error: true);
            return new AgentWorkflowRunResult(
                plan.Undo.RunId,
                workflow.Id,
                plan.WorkflowName,
                Success: false,
                Committed: false,
                CanUndo: false,
                ToOutcomes(plan),
                error,
                now);
        }

        Input = string.Empty;

        var outcomes = new List<AgentWorkflowStepOutcome>();
        var opened = new List<string>();
        string? openError = null;
        foreach (var step in plan.Steps)
        {
            var request = plan.OpenRequests.FirstOrDefault(item => item.Index == step.Index);
            if (request is null)
            {
                outcomes.Add(new AgentWorkflowStepOutcome(step.Index, step.Step.Kind, step.Done, false, true, null));
                continue;
            }

            var failure = _openApp?.Invoke(request.AppKey);
            if (failure is null)
            {
                opened.Add(request.AppName);
                outcomes.Add(new AgentWorkflowStepOutcome(
                    step.Index, step.Step.Kind, $"已打开 {request.AppName}", true, true, null));
            }
            else
            {
                openError ??= $"打开 {request.AppName} 失败：{failure}";
                outcomes.Add(new AgentWorkflowStepOutcome(
                    step.Index, step.Step.Kind, $"打开 {request.AppName} 失败", true, false, failure));
            }
        }

        RefreshAll();
        var undoHint = plan.Undo.HasChanges ? " · 可撤销" : string.Empty;
        if (openError is null)
            SetStatus($"流程「{plan.WorkflowName}」已执行并保存一次"
                + (opened.Count > 0 ? $" · 已打开 {string.Join("、", opened)}" : string.Empty) + undoHint);
        else
            SetStatus($"流程「{plan.WorkflowName}」已保存，但{openError}", error: true);

        return new AgentWorkflowRunResult(
            plan.Undo.RunId,
            workflow.Id,
            plan.WorkflowName,
            Success: openError is null,
            Committed: true,
            CanUndo: plan.Undo.HasChanges,
            outcomes,
            openError,
            now);
    }

    /// <summary>撤销上一次流程运行：整组记忆与任务变化一次还原，同样只保存一次。</summary>
    public bool UndoLastWorkflowRun(string? userText = null, bool recordUserTurn = false)
    {
        var undo = _workspace.Undo;
        if (undo is null || !undo.HasChanges)
        {
            SetStatus("没有可以撤销的流程运行。", error: true);
            return false;
        }

        var session = EnsureActiveSession();
        var original = _workspace;
        var now = _now();
        var reply = $"已撤销流程「{undo.WorkflowName}」：{undo.Describe()}。";

        _workspace = WithTurns(
            AgentWorkflowPlanner.ApplyUndo(original, undo),
            session,
            userText,
            recordUserTurn,
            reply,
            now);

        if (!Persist())
        {
            var error = SaveError ?? "保存 Agent 工作区失败。";
            _workspace = original;
            RefreshAll();
            SetStatus($"撤销没有保存，已整次回滚：{error}", error: true);
            return false;
        }

        RefreshAll();
        SetStatus(reply);
        return true;
    }

    private AgentWorkflow? ResolveWorkflow(string? nameOrId, out string error)
    {
        var text = (nameOrId ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "要运行哪一个流程？例如 /流程 运行 备课收尾。";
            return null;
        }

        if (Guid.TryParse(text, out var id) && _workspace.FindWorkflow(id) is { } byId)
        {
            error = string.Empty;
            return byId;
        }

        var matches = _workspace.Workflows
            .Where(workflow => string.Equals(workflow.Name, text, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (matches.Length == 1)
        {
            error = string.Empty;
            return matches[0];
        }

        error = matches.Length == 0
            ? $"没有找到名为「{text}」的流程。输入 /流程 列表 查看已保存的流程。"
            : $"有 {matches.Length} 个流程都叫「{text}」，请先改名或删除其中一个。";
        return null;
    }

    private static IReadOnlyList<AgentWorkflowStepOutcome> ToOutcomes(AgentWorkflowPlan plan) =>
        plan.Steps
            .Select(step => new AgentWorkflowStepOutcome(
                step.Index,
                step.Step.Kind,
                step.Preview,
                step.Irreversible,
                Success: false,
                step.Error ?? plan.Error))
            .ToArray();

    private static IReadOnlyList<AgentWorkflowRunRecord> PrependRun(
        IReadOnlyList<AgentWorkflowRunRecord> runs,
        AgentWorkflowRunRecord record) =>
        new[] { record }.Concat(runs).Take(AgentWorkspace.MaxRunRecords).ToArray();

    private static string BuildRunReply(AgentWorkflowPlan plan, bool fromButton)
    {
        var prefix = fromButton ? $"【按钮运行流程「{plan.WorkflowName}」】\n" : string.Empty;
        var lines = plan.Steps.Select(step => $"{step.Index}. {step.Done}");
        var tail = plan.Undo!.HasChanges
            ? "记忆与任务的变化可以用 /流程 撤销 一次还原。"
            : "这次运行没有改动记忆或任务。";
        return prefix
            + $"流程「{plan.WorkflowName}」已执行，{plan.Steps.Count} 步已一次保存到本机：\n"
            + string.Join('\n', lines) + "\n" + tail;
    }

    private static string DescribeStep(AgentWorkflowStep step)
    {
        var tags = step.Tags.Count > 0
            ? " " + string.Join(' ', step.Tags.Select(tag => "#" + tag))
            : string.Empty;
        return $"{step.KindLabel}：{step.Argument}{tags}";
    }

    private string FormatWorkflowList()
    {
        if (_workspace.Workflows.Count == 0)
            return "还没有保存任何流程。可以用 /流程 新建 名称：步骤 → 步骤 存一个。";

        var ordered = _workspace.Workflows
            .OrderBy(workflow => workflow.Name, StringComparer.CurrentCulture)
            .ToArray();
        var lines = ordered.Select((workflow, index) =>
        {
            var suffix = workflow.HasIrreversibleSteps ? " · 含打开应用" : string.Empty;
            return $"{index + 1}. {workflow.Name}（{workflow.EnabledStepCount} 步{suffix}）";
        });

        return $"已保存 {ordered.Length} 个流程：\n" + string.Join('\n', lines)
            + "\n输入 /流程 预览 名称 看每一步，/流程 运行 名称 执行。";
    }

    private string FormatWorkflowPreview(string? nameOrId)
    {
        var workflow = ResolveWorkflow(nameOrId, out var error);
        if (workflow is null) return error;

        return AgentWorkflowPlanner.Preview(_workspace, workflow, _now()).Text;
    }

    private (AgentWorkspace Next, AgentWorkflow? Workflow, string Reply) BuildWorkflowCreate(
        AgentWorkspace workspace,
        AgentIntent intent,
        DateTimeOffset now)
    {
        var name = (intent.Argument ?? string.Empty).Trim();
        if (name.Length == 0)
            return (workspace, null, "流程叫什么名字？写法：/流程 新建 名称：步骤 → 步骤。");

        var drafts = intent.Steps ?? Array.Empty<AgentWorkflowStepDraft>();
        if (drafts.Count == 0)
            return (workspace, null, "流程里还没有步骤。写法：/流程 新建 名称：步骤 → 步骤。");

        if (workspace.Workflows.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return (workspace, null, $"已经有一个叫「{name}」的流程了；换个名字，或先 /流程 删除 {name}。");

        var steps = drafts.Select(draft => AgentWorkflowStep.Create(draft.Kind, draft.Argument, draft.Tags)).ToArray();
        var workflow = AgentWorkflow.Create(name, steps, now: now);
        var next = workspace with { Workflows = [.. workspace.Workflows, workflow], UpdatedAt = now };

        var reordered = !workflow.Steps.Select(step => step.Id).SequenceEqual(steps.Select(step => step.Id));
        var lines = workflow.Steps.Select((step, index) => $"{index + 1}. {DescribeStep(step)}");
        var reply = $"已新建流程「{workflow.Name}」（{workflow.Steps.Count} 步）"
            + (reordered ? "，「打开应用」已挪到最后" : string.Empty) + "：\n"
            + string.Join('\n', lines)
            + $"\n输入 /流程 运行 {workflow.Name} 执行。";
        return (next, workflow, reply);
    }

    private (AgentWorkspace Next, AgentWorkflow? Workflow, string Reply) BuildWorkflowDelete(
        AgentWorkspace workspace,
        AgentIntent intent,
        DateTimeOffset now)
    {
        var workflow = ResolveWorkflow(intent.Argument, out var error);
        if (workflow is null) return (workspace, null, error);

        var next = workspace with
        {
            Workflows = workspace.Workflows.Where(item => item.Id != workflow.Id).ToArray(),
            UpdatedAt = now,
        };
        return (next, workflow, $"已删除流程「{workflow.Name}」。");
    }

    private void ApplyWorkflowEditCommand(AgentIntent intent, AgentSession session, string userText)
    {
        var now = _now();
        var original = _workspace;
        var isDelete = intent.Kind == AgentCommandKind.WorkflowDelete;
        var (next, workflow, reply) = isDelete
            ? BuildWorkflowDelete(original, intent, now)
            : BuildWorkflowCreate(original, intent, now);

        if (workflow is null)
        {
            CommitTurns(session, userText, recordUserTurn: true, reply, now);
            return;
        }

        _workspace = WithTurns(next, session, userText, recordUserTurn: true, reply, now);
        if (!Persist())
        {
            var error = SaveError ?? "保存 Agent 工作区失败。";
            _workspace = original;
            RefreshAll();
            SetStatus($"流程没有保存，已整次回滚：{error}", error: true);
            return;
        }

        if (isDelete) AfterWorkflowRemoved(workflow);
        Input = string.Empty;
        RefreshAll();
        SetStatus($"已记录 · {_workspace.Sessions.FirstOrDefault(item => item.Id == session.Id)?.TurnCount ?? 0} 条对话");
    }

    private void AfterWorkflowRemoved(AgentWorkflow workflow)
    {
        if (_selectedWorkflowId == workflow.Id) SelectWorkflowRow(null);
        if (EditingWorkflowId == workflow.Id) CancelWorkflowEdit();
    }

    /// <summary>界面上的「删除」：从本机工作区删掉这个流程；保存失败整次回滚。</summary>
    public bool DeleteWorkflow(AgentWorkflowRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var workflow = _workspace.FindWorkflow(row.Id);
        if (workflow is null) return false;

        var next = _workspace with
        {
            Workflows = _workspace.Workflows.Where(item => item.Id != workflow.Id).ToArray(),
            UpdatedAt = _now(),
        };
        if (!TryCommitWorkspace(next, $"流程「{workflow.Name}」没有删除，已整次回滚")) return false;

        AfterWorkflowRemoved(workflow);
        SetStatus($"已删除流程「{workflow.Name}」");
        return true;
    }

    /// <summary>设置页里的「删除」：删掉正在编辑的那个流程；保存失败整次回滚。</summary>
    public bool DeleteEditedWorkflow()
    {
        if (EditingWorkflowId is not { } id) return false;

        var workflow = _workspace.FindWorkflow(id);
        if (workflow is null) return false;

        var next = _workspace with
        {
            Workflows = _workspace.Workflows.Where(item => item.Id != workflow.Id).ToArray(),
            UpdatedAt = _now(),
        };
        if (!TryCommitWorkspace(next, $"流程「{workflow.Name}」没有删除，已整次回滚")) return false;

        AfterWorkflowRemoved(workflow);
        SetStatus($"已删除流程「{workflow.Name}」");
        return true;
    }

    /// <summary>设置页里的「运行」：跑的是已保存的那一份，与预览一致。</summary>
    public AgentWorkflowRunResult RunEditedWorkflow()
    {
        if (EditingWorkflowId is not { } id)
        {
            const string message = "先保存这个流程，再运行。";
            SetStatus(message, error: true);
            return AgentWorkflowRunResult.Rejected(Guid.Empty, string.Empty, message, _now());
        }

        if (IsWorkflowDraftDirty)
        {
            const string message = "有还没保存的改动；先点「保存流程」再运行。";
            SetStatus(message, error: true);
            return AgentWorkflowRunResult.Rejected(id, string.Empty, message, _now());
        }

        return RunWorkflowCore(id.ToString(), userText: null, recordUserTurn: false);
    }

    // ----------------------------- 流程编辑（设置页） -----------------------------

    public ObservableCollection<AgentWorkflowStepRowViewModel> WorkflowDraftSteps { get; } = [];
    public ObservableCollection<AgentWorkflowPreviewLineViewModel> WorkflowDraftPreview { get; } = [];

    private string _workflowDraftName = string.Empty;
    public string WorkflowDraftName
    {
        get => _workflowDraftName;
        set
        {
            if (!SetProperty(ref _workflowDraftName, value)) return;
            _workflowDraftDirty = true;
            RefreshWorkflowDraftPreview();
            NotifyWorkflowEditor();
        }
    }

    private string _workflowDraftDescription = string.Empty;
    public string WorkflowDraftDescription
    {
        get => _workflowDraftDescription;
        set
        {
            if (!SetProperty(ref _workflowDraftDescription, value)) return;
            _workflowDraftDirty = true;
            NotifyWorkflowEditor();
        }
    }

    private string _newWorkflowStepText = string.Empty;
    public string NewWorkflowStepText
    {
        get => _newWorkflowStepText;
        set => SetProperty(ref _newWorkflowStepText, value);
    }

    private bool _isWorkflowEditorOpen;
    public bool IsWorkflowEditorOpen
    {
        get => _isWorkflowEditorOpen;
        private set
        {
            if (!SetProperty(ref _isWorkflowEditorOpen, value)) return;
            OnPropertyChanged(nameof(HasWorkflowDraftSteps));
        }
    }

    public Guid? EditingWorkflowId { get; private set; }
    public bool IsEditingNewWorkflow => EditingWorkflowId is null;
    public string WorkflowEditorTitle => IsEditingNewWorkflow ? "新建流程" : "编辑流程";
    public bool HasWorkflowDraftSteps => WorkflowDraftSteps.Count > 0;

    public string WorkflowDraftSummary
    {
        get
        {
            var enabled = WorkflowDraftSteps.Count(step => step.IsEnabled);
            var irreversible = WorkflowDraftSteps.Any(step => step.IsEnabled && step.IsIrreversible);
            return $"{enabled} 步启用" + (irreversible ? " · 含打开应用（不可逆，排在最后）" : string.Empty);
        }
    }

    public bool IsWorkflowDraftValid { get; private set; }
    public string? WorkflowDraftError { get; private set; }
    public bool HasWorkflowDraftError => WorkflowDraftError is not null;

    public bool CanSaveWorkflowDraft =>
        !string.IsNullOrWhiteSpace(WorkflowDraftName) && WorkflowDraftSteps.Count > 0;

    private bool _workflowDraftDirty;
    public bool IsWorkflowDraftDirty => _workflowDraftDirty;

    public bool CanRunEditedWorkflow =>
        EditingWorkflowId is not null && !IsWorkflowDraftDirty && IsWorkflowDraftValid;

    public void BeginNewWorkflow()
    {
        EditingWorkflowId = null;
        _workflowDraftName = string.Empty;
        _workflowDraftDescription = string.Empty;
        _workflowDraftDirty = false;
        NewWorkflowStepText = string.Empty;
        ClearDraftSteps();
        SelectWorkflowRow(null);
        IsWorkflowEditorOpen = true;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
    }

    public void EditWorkflow(AgentWorkflowRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var workflow = _workspace.FindWorkflow(row.Id);
        if (workflow is null) return;

        EditingWorkflowId = workflow.Id;
        _workflowDraftName = workflow.Name;
        _workflowDraftDescription = workflow.Description;
        _workflowDraftDirty = false;
        NewWorkflowStepText = string.Empty;
        ClearDraftSteps();
        foreach (var step in workflow.Steps)
            WorkflowDraftSteps.Add(CreateDraftStepRow(step));

        SelectWorkflowRow(workflow.Id);
        IsWorkflowEditorOpen = true;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
    }

    public bool AddWorkflowDraftStep()
    {
        if (!AgentCommandEngine.TryParseWorkflowStep(NewWorkflowStepText, out var draft))
        {
            SetStatus("认不出这一步；写成 记住 …… / 忘掉 …… / 新建任务 …… / 完成 …… / 打开 ……。", error: true);
            return false;
        }

        WorkflowDraftSteps.Add(CreateDraftStepRow(
            AgentWorkflowStep.Create(draft.Kind, draft.Argument, draft.Tags)));
        NewWorkflowStepText = string.Empty;
        _workflowDraftDirty = true;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
        return true;
    }

    public void MoveWorkflowDraftStep(AgentWorkflowStepRowViewModel row, int delta)
    {
        ArgumentNullException.ThrowIfNull(row);
        var index = WorkflowDraftSteps.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= WorkflowDraftSteps.Count) return;

        WorkflowDraftSteps.Move(index, target);
        _workflowDraftDirty = true;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
    }

    public void RemoveWorkflowDraftStep(AgentWorkflowStepRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!WorkflowDraftSteps.Remove(row)) return;

        row.Changed -= OnWorkflowDraftStepChanged;
        _workflowDraftDirty = true;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
    }

    public void CancelWorkflowEdit()
    {
        EditingWorkflowId = null;
        _workflowDraftName = string.Empty;
        _workflowDraftDescription = string.Empty;
        _workflowDraftDirty = false;
        NewWorkflowStepText = string.Empty;
        ClearDraftSteps();
        SelectWorkflowRow(null);
        IsWorkflowEditorOpen = false;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
    }

    /// <summary>把编辑器里的草稿存成流程；「打开应用」统一排到最后。</summary>
    public bool SaveWorkflowDraft()
    {
        var name = (WorkflowDraftName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            SetStatus("流程名称不能为空。", error: true);
            return false;
        }

        if (WorkflowDraftSteps.Count == 0)
        {
            SetStatus("流程里还没有步骤。", error: true);
            return false;
        }

        var clash = _workspace.Workflows.FirstOrDefault(workflow =>
            workflow.Id != EditingWorkflowId
            && string.Equals(workflow.Name, name, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
        {
            SetStatus($"已经有一个叫「{name}」的流程了。", error: true);
            return false;
        }

        var now = _now();
        var steps = WorkflowDraftSteps.Select(row => row.ToStep()).ToArray();
        var existing = EditingWorkflowId is { } id ? _workspace.FindWorkflow(id) : null;
        var workflow = existing is null
            ? AgentWorkflow.Create(name, steps, WorkflowDraftDescription, now)
            : (existing with
            {
                Name = name,
                Description = (WorkflowDraftDescription ?? string.Empty).Trim(),
                Steps = steps,
                UpdatedAt = now,
            }).Normalized();

        var reordered = !workflow.Steps.Select(step => step.Id).SequenceEqual(steps.Select(step => step.Id));

        var next = _workspace with
        {
            Workflows = [.. _workspace.Workflows.Where(item => item.Id != workflow.Id), workflow],
            UpdatedAt = now,
        };
        if (!TryCommitWorkspace(next, $"流程「{workflow.Name}」没有保存，已整次回滚"))
        {
            NotifyWorkflowEditor();
            return false;
        }

        EditingWorkflowId = workflow.Id;
        _workflowDraftName = workflow.Name;
        _workflowDraftDescription = workflow.Description;
        _workflowDraftDirty = false;
        ClearDraftSteps();
        foreach (var step in workflow.Steps)
            WorkflowDraftSteps.Add(CreateDraftStepRow(step));

        SelectWorkflowRow(workflow.Id);
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
        SetStatus(reordered
            ? $"已保存流程「{workflow.Name}」；「打开应用」已挪到最后"
            : $"已保存流程「{workflow.Name}」");
        return true;
    }

    private AgentWorkflowStepRowViewModel CreateDraftStepRow(AgentWorkflowStep step)
    {
        var row = new AgentWorkflowStepRowViewModel(step);
        row.Changed += OnWorkflowDraftStepChanged;
        return row;
    }

    private void OnWorkflowDraftStepChanged()
    {
        _workflowDraftDirty = true;
        RefreshWorkflowDraftPreview();
        NotifyWorkflowEditor();
    }

    private void ClearDraftSteps()
    {
        foreach (var row in WorkflowDraftSteps) row.Changed -= OnWorkflowDraftStepChanged;
        WorkflowDraftSteps.Clear();
    }

    private void SelectWorkflowRow(Guid? workflowId)
    {
        _selectedWorkflowId = workflowId;
        foreach (var row in Workflows) row.IsSelected = row.Id == workflowId;
    }

    private AgentWorkflow? BuildDraftWorkflow()
    {
        var name = (WorkflowDraftName ?? string.Empty).Trim();
        if (name.Length == 0 && WorkflowDraftSteps.Count == 0) return null;

        var now = _now();
        var steps = WorkflowDraftSteps.Select(row => row.ToStep()).ToArray();
        return new AgentWorkflow(
            EditingWorkflowId ?? Guid.Empty,
            name.Length == 0 ? "未命名流程" : name,
            (WorkflowDraftDescription ?? string.Empty).Trim(),
            steps,
            now,
            now).Normalized();
    }

    private void RefreshWorkflowDraftPreview()
    {
        WorkflowDraftPreview.Clear();
        var draft = BuildDraftWorkflow();
        if (draft is null)
        {
            IsWorkflowDraftValid = false;
            WorkflowDraftError = null;
            return;
        }

        var preview = AgentWorkflowPlanner.Preview(_workspace, draft, _now());
        foreach (var line in preview.Lines)
            WorkflowDraftPreview.Add(new AgentWorkflowPreviewLineViewModel(line));

        IsWorkflowDraftValid = preview.IsValid;
        WorkflowDraftError = preview.Error;
    }

    private void NotifyWorkflowEditor()
    {
        OnPropertyChanged(nameof(WorkflowDraftName));
        OnPropertyChanged(nameof(WorkflowDraftDescription));
        OnPropertyChanged(nameof(EditingWorkflowId));
        OnPropertyChanged(nameof(IsEditingNewWorkflow));
        OnPropertyChanged(nameof(WorkflowEditorTitle));
        OnPropertyChanged(nameof(HasWorkflowDraftSteps));
        OnPropertyChanged(nameof(WorkflowDraftSummary));
        OnPropertyChanged(nameof(IsWorkflowDraftValid));
        OnPropertyChanged(nameof(WorkflowDraftError));
        OnPropertyChanged(nameof(HasWorkflowDraftError));
        OnPropertyChanged(nameof(CanSaveWorkflowDraft));
        OnPropertyChanged(nameof(IsWorkflowDraftDirty));
        OnPropertyChanged(nameof(CanRunEditedWorkflow));
    }

    private void RefreshWorkflows()
    {
        var now = _now();
        Workflows.Clear();
        foreach (var workflow in _workspace.Workflows.OrderBy(item => item.Name, StringComparer.CurrentCulture))
        {
            Workflows.Add(new AgentWorkflowRowViewModel(
                workflow,
                AgentWorkflowPlanner.Preview(_workspace, workflow, now),
                workflow.Id == _selectedWorkflowId));
        }

        OnPropertyChanged(nameof(HasWorkflows));
        OnPropertyChanged(nameof(WorkflowCount));
        OnPropertyChanged(nameof(WorkflowCountText));
        OnPropertyChanged(nameof(WorkflowSummaryText));
        OnPropertyChanged(nameof(CanUndoWorkflow));
        OnPropertyChanged(nameof(UndoWorkflowLabel));
        OnPropertyChanged(nameof(HasRunHistory));
        OnPropertyChanged(nameof(LastRunText));
    }
}
