using TeachCraft.App.Agent;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 流程在视图模型里的完整闭环：创建、校验、一次保存、失败整次回滚、打开应用排在提交之后、
/// 一次撤销，以及「模型写出来的内容永远不会被执行」。
/// 全部使用内存工作区与合成文字，不碰真实 %LOCALAPPDATA%，也不联网。
/// </summary>
public sealed class AgentWorkflowViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(8));

    private const string CreateExample =
        "/流程 新建 备课收尾：记住 期末归档要求 → 新建任务 打印座位表 → 打开 归位 → 完成 座位表";

    private static AgentViewModel NewVm(
        InMemoryAgentWorkspaceStore? store = null,
        Func<string, string?>? openApp = null,
        IAgentModelSettingsStore? settings = null,
        IAgentSecretStore? secrets = null,
        IAgentModelClient? client = null) =>
        new(store ?? new InMemoryAgentWorkspaceStore(), () => Now, openApp, settings, secrets, client);

    private sealed class FakeModelClient : IAgentModelClient
    {
        public List<AgentChatRequest> Requests { get; } = [];

        public AgentChatResult Result { get; set; } = AgentChatResult.Ok("模型回答");

        public Task<AgentChatResult> CompleteAsync(
            AgentChatRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Result);
        }
    }

    private static AgentModelSettings Enabled() =>
        new(true, "https://model.invalid/v1", "demo-model", false, 30);

    // ----------------------------- 运行 -----------------------------

    [Fact]
    public void ExampleFlow_RunsInOneSave_OpensTheAppLast_AndUndoesInOneStep()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var opened = new List<string>();
        var savesWhenOpened = new List<int>();
        var vm = NewVm(store, openApp: key =>
        {
            opened.Add(key);
            savesWhenOpened.Add(store.SaveCount);
            return null;
        });

        vm.Input = CreateExample;
        vm.Send();
        Assert.Single(vm.Workflows);

        var savesBeforeRun = store.SaveCount;
        vm.Input = "/流程 运行 备课收尾";
        vm.Send();

        // 整次运行只保存一次。
        Assert.Equal(savesBeforeRun + 1, store.SaveCount);
        // 打开应用发生在提交之后：保存成功之前一个窗口都不会开。
        Assert.Equal(["seatgrid"], opened);
        Assert.Equal(savesBeforeRun + 1, savesWhenOpened[0]);

        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal("期末归档要求", vm.Memories[0].Content);
        Assert.True(Assert.Single(vm.Tasks).IsDone);
        Assert.Equal(0, vm.OpenTaskCount);
        Assert.True(vm.CanUndoWorkflow);
        Assert.Contains("备课收尾", vm.LastRunText);
        Assert.Contains("可撤销", vm.LastRunText);
        Assert.Contains("已执行", vm.Turns[^1].Text);

        var persisted = store.Load().Workspace;
        Assert.Single(persisted.Workflows);
        Assert.NotNull(persisted.Undo);
        Assert.Single(persisted.Runs);
        Assert.Equal(4, persisted.Runs[0].Lines.Count);

        // 一次撤销还原整组记忆与任务变化。
        var savesBeforeUndo = store.SaveCount;
        Assert.True(vm.UndoLastWorkflowRun());
        Assert.Equal(savesBeforeUndo + 1, store.SaveCount);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(vm.Tasks);
        Assert.False(vm.CanUndoWorkflow);
        Assert.Contains("已撤销", vm.LastRunText);
        Assert.True(store.Load().Workspace.Runs[0].Undone);
        Assert.Equal(["seatgrid"], opened);
    }

    [Fact]
    public void Run_WhenAStepFailsValidation_LeavesZeroSideEffects()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var opened = new List<string>();
        var vm = NewVm(store, openApp: key =>
        {
            opened.Add(key);
            return null;
        });

        vm.Input = "/流程 新建 会失败：记住 期末归档要求 → 新建任务 打印座位表 → 打开 归位 → 完成 不存在的任务";
        vm.Send();
        var savesBefore = store.SaveCount;

        vm.Input = "/流程 运行 会失败";
        vm.Send();

        Assert.Empty(opened);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(vm.Tasks);
        Assert.False(vm.CanUndoWorkflow);
        Assert.False(vm.HasRunHistory);
        Assert.True(vm.StatusIsError);
        Assert.Contains("没有执行", vm.Turns[^1].Text);
        Assert.Contains("没有做任何修改", vm.Turns[^1].Text);

        // 工作区里除了这一轮对话什么都没变：没有记忆、没有任务、没有撤销单元、没有运行记录。
        var after = store.Load().Workspace;
        Assert.Empty(after.Memories);
        Assert.Empty(after.Tasks);
        Assert.Single(after.Workflows);
        Assert.Null(after.Undo);
        Assert.Empty(after.Runs);
        Assert.Equal(savesBefore + 1, store.SaveCount);
    }

    [Fact]
    public void Run_WhenSaveFails_RollsBackEverythingAndOpensNothing()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var opened = new List<string>();
        var vm = NewVm(store, openApp: key =>
        {
            opened.Add(key);
            return null;
        });

        vm.Input = CreateExample;
        vm.Send();
        var turnsBefore = vm.TurnCount;
        var savesBefore = store.SaveCount;

        store.FailNextSave("磁盘已满。");
        vm.Input = "/流程 运行 备课收尾";
        vm.Send();

        Assert.Empty(opened);
        Assert.Equal(savesBefore, store.SaveCount);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(vm.Tasks);
        Assert.Equal(turnsBefore, vm.TurnCount);
        Assert.False(vm.CanUndoWorkflow);
        Assert.False(vm.HasRunHistory);
        Assert.True(vm.HasSaveError);
        Assert.True(vm.StatusIsError);
        Assert.Contains("整次回滚", vm.StatusText);

        var after = store.Load().Workspace;
        Assert.Empty(after.Memories);
        Assert.Empty(after.Tasks);
        Assert.Null(after.Undo);
        Assert.Empty(after.Runs);
    }

    [Fact]
    public void Run_KeepsTheWorkflowAcrossARestart()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var first = NewVm(store);
        first.Input = CreateExample;
        first.Send();

        var second = NewVm(store);

        var row = Assert.Single(second.Workflows);
        Assert.Equal("备课收尾", row.Name);
        Assert.Equal(4, row.EnabledStepCount);
        Assert.True(row.HasIrreversibleSteps);
        Assert.True(row.IsValid);
        Assert.Equal(4, row.PreviewLines.Count);
        Assert.True(row.PreviewLines[^1].Irreversible);
        Assert.Contains("将打开 归位 · 座位表", row.PreviewLines[^1].Text);
    }

    [Fact]
    public void Run_FromTheListButton_RecordsOnlyTheAgentsReply()
    {
        var vm = NewVm();
        vm.Input = CreateExample;
        vm.Send();
        var turns = vm.TurnCount;

        var result = vm.RunWorkflow(vm.Workflows[0]);

        Assert.True(result.Success);
        Assert.True(result.Committed);
        Assert.True(result.CanUndo);
        Assert.Equal(4, result.Steps.Count);
        Assert.Equal(turns + 1, vm.TurnCount);
        Assert.False(vm.Turns[^1].IsUser);
    }

    [Fact]
    public void Run_UnknownName_ReportsHonestlyAndChangesNothing()
    {
        var vm = NewVm();
        vm.Input = CreateExample;
        vm.Send();

        vm.Input = "/流程 运行 不存在的流程";
        vm.Send();

        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(vm.Tasks);
        Assert.Contains("没有找到名为", vm.Turns[^1].Text);
        Assert.True(vm.StatusIsError);

        vm.Input = "/流程 运行";
        vm.Send();
        Assert.Contains("要运行哪一个流程", vm.Turns[^1].Text);
    }

    [Fact]
    public void Run_WhenOpeningTheAppFails_KeepsTheCommittedChangesAndSaysSo()
    {
        var vm = NewVm(openApp: _ => "窗口被占用。");
        vm.Input = CreateExample;
        vm.Send();

        var result = vm.RunWorkflow("备课收尾");

        Assert.False(result.Success);
        Assert.True(result.Committed);
        Assert.True(result.CanUndo);
        Assert.Contains("窗口被占用", vm.StatusText);
        Assert.True(vm.StatusIsError);
        Assert.Equal(1, vm.MemoryCount);
    }

    [Fact]
    public void Run_WithOnlyAnOpenAppStep_HasNothingToUndo()
    {
        var vm = NewVm(openApp: _ => null);
        vm.Input = "/流程 新建 只开窗口：打开 归位";
        vm.Send();

        var result = vm.RunWorkflow("只开窗口");

        Assert.True(result.Success);
        Assert.True(result.Committed);
        Assert.False(result.CanUndo);
        Assert.False(vm.CanUndoWorkflow);
        Assert.False(vm.HasSaveError);
    }

    // ----------------------------- 撤销 -----------------------------

    [Fact]
    public void Undo_WithoutARun_SaysSoInsteadOfPretending()
    {
        var vm = NewVm();

        Assert.False(vm.UndoLastWorkflowRun());
        Assert.True(vm.StatusIsError);
        Assert.Contains("没有可以撤销", vm.StatusText);
    }

    [Fact]
    public void Undo_OnlyUndoesTheMostRecentRun()
    {
        var vm = NewVm();
        vm.Input = "/流程 新建 写一条：记住 第一条";
        vm.Send();
        vm.Input = "/流程 新建 再写一条：记住 第二条";
        vm.Send();

        vm.Input = "/流程 运行 写一条";
        vm.Send();
        vm.Input = "/流程 运行 再写一条";
        vm.Send();
        Assert.Equal(2, vm.MemoryCount);

        Assert.True(vm.UndoLastWorkflowRun());

        Assert.Equal("第一条", Assert.Single(vm.Memories).Content);
        Assert.False(vm.CanUndoWorkflow);
    }

    [Fact]
    public void Undo_LeavesWhatTheTeacherChangedByHandAlone()
    {
        var vm = NewVm();
        vm.Input = CreateExample;
        vm.Send();
        vm.Input = "/流程 运行 备课收尾";
        vm.Send();

        vm.NewMemoryText = "运行之后手工写的";
        vm.AddMemory();
        vm.NewTaskText = "运行之后手工加的任务";
        vm.AddTask();

        Assert.True(vm.UndoLastWorkflowRun());

        Assert.Equal("运行之后手工写的", Assert.Single(vm.Memories).Content);
        Assert.Equal("运行之后手工加的任务", Assert.Single(vm.Tasks).Title);
    }

    [Fact]
    public void Undo_WhenSaveFails_RollsBackAndKeepsTheUndoUnit()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        vm.Input = CreateExample;
        vm.Send();
        vm.Input = "/流程 运行 备课收尾";
        vm.Send();

        store.FailNextSave("磁盘已满。");

        Assert.False(vm.UndoLastWorkflowRun());
        Assert.Equal(1, vm.MemoryCount);
        Assert.True(vm.CanUndoWorkflow);
        Assert.True(vm.StatusIsError);
        Assert.Contains("整次回滚", vm.StatusText);
    }

    [Fact]
    public void Undo_CommandRecordsTheTurnAndWorks()
    {
        var vm = NewVm();
        vm.Input = CreateExample;
        vm.Send();
        vm.Input = "/流程 运行 备课收尾";
        vm.Send();

        vm.Input = "/流程 撤销";
        vm.Send();

        Assert.Equal(0, vm.MemoryCount);
        Assert.True(vm.Turns[^2].IsUser);
        Assert.Contains("已撤销", vm.Turns[^1].Text);
    }

    [Fact]
    public void Run_WriteThenDeleteTheSameMemory_UndoLeavesNothingBehind()
    {
        var vm = NewVm();
        vm.Input = "/流程 新建 写完就删：记住 临时备注 → 忘掉 临时备注";
        vm.Send();

        vm.Input = "/流程 运行 写完就删";
        vm.Send();
        Assert.Equal(0, vm.MemoryCount);

        // 净变化是零：没有可撤销的内容，撤销也不会把这条记忆复活。
        Assert.False(vm.CanUndoWorkflow);
        Assert.False(vm.UndoLastWorkflowRun());
        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(vm.Memories);
    }

    // ----------------------------- 命令 -----------------------------

    [Fact]
    public void Commands_ListPreviewAndDelete()
    {
        var vm = NewVm();

        vm.Input = "/流程 列表";
        vm.Send();
        Assert.Contains("还没有保存任何流程", vm.Turns[^1].Text);

        vm.Input = CreateExample;
        vm.Send();
        Assert.Contains("已新建流程", vm.Turns[^1].Text);
        Assert.Contains("「打开应用」已挪到最后", vm.Turns[^1].Text);

        vm.Input = "/流程 列表";
        vm.Send();
        Assert.Contains("备课收尾", vm.Turns[^1].Text);
        Assert.Contains("含打开应用", vm.Turns[^1].Text);

        vm.Input = "/流程 预览 备课收尾";
        vm.Send();
        Assert.Contains("将打开 归位 · 座位表（不可逆", vm.Turns[^1].Text);
        Assert.Contains("全部步骤校验通过", vm.Turns[^1].Text);
        Assert.Equal(0, vm.MemoryCount);

        vm.Input = "/流程 删除 备课收尾";
        vm.Send();
        Assert.Empty(vm.Workflows);
        Assert.Contains("已删除流程", vm.Turns[^1].Text);
    }

    [Fact]
    public void Create_WithUnknownStep_CreatesNothing()
    {
        var vm = NewVm();

        vm.Input = "/流程 新建 备课收尾：记住 期末归档要求 → 随便写点啥";
        vm.Send();

        Assert.Empty(vm.Workflows);
        Assert.Contains("第 2 步", vm.Turns[^1].Text);
    }

    [Fact]
    public void Create_DuplicateName_IsRejected()
    {
        var vm = NewVm();
        vm.Input = CreateExample;
        vm.Send();

        vm.Input = "/流程 新建 备课收尾：记住 另一条";
        vm.Send();

        Assert.Single(vm.Workflows);
        Assert.Contains("已经有一个叫", vm.Turns[^1].Text);
    }

    // ----------------------------- 流程编辑（设置页） -----------------------------

    [Fact]
    public void Editor_BuildsReordersTogglesAndSaves()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);

        vm.BeginNewWorkflow();
        Assert.True(vm.IsWorkflowEditorOpen);
        Assert.True(vm.IsEditingNewWorkflow);
        Assert.False(vm.CanSaveWorkflowDraft);

        vm.WorkflowDraftName = "备课收尾";
        vm.WorkflowDraftDescription = "期末归档";
        vm.NewWorkflowStepText = "记住 期末归档要求";
        vm.AddWorkflowDraftStep();
        vm.NewWorkflowStepText = "打开 归位";
        vm.AddWorkflowDraftStep();
        vm.NewWorkflowStepText = "新建任务 打印座位表";
        vm.AddWorkflowDraftStep();
        vm.NewWorkflowStepText = "完成 座位表";
        vm.AddWorkflowDraftStep();

        Assert.Equal(4, vm.WorkflowDraftSteps.Count);
        Assert.True(vm.IsWorkflowDraftDirty);
        Assert.True(vm.CanSaveWorkflowDraft);
        Assert.False(vm.CanRunEditedWorkflow);

        // 预览按保存后的顺序算：打开应用排在最后。
        Assert.Equal(4, vm.WorkflowDraftPreview.Count);
        Assert.True(vm.WorkflowDraftPreview[^1].Irreversible);
        Assert.True(vm.IsWorkflowDraftValid);

        // 调顺序：把「新建任务」上移一位。
        vm.MoveWorkflowDraftStep(vm.WorkflowDraftSteps[2], -1);
        Assert.Equal(AgentWorkflowStepKind.TaskAdd, vm.WorkflowDraftSteps[1].Kind);

        // 停用「新建任务」后，「完成 座位表」匹配不到任务：预览如实报错。
        vm.WorkflowDraftSteps[1].IsEnabled = false;
        Assert.False(vm.IsWorkflowDraftValid);
        Assert.Contains("座位表", vm.WorkflowDraftError);
        vm.WorkflowDraftSteps[1].IsEnabled = true;
        Assert.True(vm.IsWorkflowDraftValid);

        Assert.True(vm.SaveWorkflowDraft());
        Assert.False(vm.IsWorkflowDraftDirty);
        Assert.True(vm.CanRunEditedWorkflow);
        Assert.False(vm.IsEditingNewWorkflow);
        Assert.Equal(AgentWorkflowStepKind.OpenApp, vm.WorkflowDraftSteps[^1].Kind);

        var saved = Assert.Single(store.Load().Workspace.Workflows);
        Assert.Equal("备课收尾", saved.Name);
        Assert.Equal("期末归档", saved.Description);
        Assert.Equal(AgentWorkflowStepKind.OpenApp, saved.Steps[^1].Kind);
        Assert.Equal(4, saved.EnabledStepCount);
    }

    [Fact]
    public void Editor_RejectsBlankNameEmptyStepsAndUnknownStepText()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);

        vm.BeginNewWorkflow();
        Assert.False(vm.SaveWorkflowDraft());

        vm.WorkflowDraftName = "   ";
        Assert.False(vm.SaveWorkflowDraft());
        Assert.Contains("名称不能为空", vm.StatusText);

        vm.WorkflowDraftName = "空的";
        Assert.False(vm.SaveWorkflowDraft());
        Assert.Contains("还没有步骤", vm.StatusText);
        Assert.True(vm.StatusIsError);

        vm.NewWorkflowStepText = "总结一下";
        vm.AddWorkflowDraftStep();
        Assert.Empty(vm.WorkflowDraftSteps);
        Assert.True(vm.StatusIsError);
        Assert.Equal("总结一下", vm.NewWorkflowStepText);
        Assert.Empty(store.Load().Workspace.Workflows);
    }

    [Fact]
    public void Editor_RejectsADuplicateName()
    {
        var vm = NewVm();
        vm.Input = CreateExample;
        vm.Send();

        vm.BeginNewWorkflow();
        vm.WorkflowDraftName = "备课收尾";
        vm.NewWorkflowStepText = "记住 另一条";
        vm.AddWorkflowDraftStep();

        Assert.False(vm.SaveWorkflowDraft());
        Assert.Contains("已经有一个叫", vm.StatusText);
        Assert.Single(vm.Workflows);
    }

    [Fact]
    public void Editor_RunNeedsASavedAndCleanDraft()
    {
        var vm = NewVm();
        vm.BeginNewWorkflow();
        vm.WorkflowDraftName = "备课收尾";
        vm.NewWorkflowStepText = "记住 期末归档要求";
        vm.AddWorkflowDraftStep();

        var unsaved = vm.RunEditedWorkflow();
        Assert.False(unsaved.Success);
        Assert.Contains("先保存", vm.StatusText);

        Assert.True(vm.SaveWorkflowDraft());
        vm.WorkflowDraftName = "改个名";
        Assert.True(vm.IsWorkflowDraftDirty);
        Assert.False(vm.CanRunEditedWorkflow);

        var dirty = vm.RunEditedWorkflow();
        Assert.False(dirty.Success);
        Assert.Contains("还没保存", vm.StatusText);
        Assert.Equal(0, vm.MemoryCount);
    }

    [Fact]
    public void Editor_DeleteRemovesTheWorkflowBeingEdited()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        vm.Input = CreateExample;
        vm.Send();

        vm.EditWorkflow(vm.Workflows[0]);
        Assert.False(vm.IsEditingNewWorkflow);

        Assert.True(vm.DeleteEditedWorkflow());
        Assert.Empty(vm.Workflows);
        Assert.False(vm.IsWorkflowEditorOpen);
        Assert.Empty(store.Load().Workspace.Workflows);
    }

    [Fact]
    public void Editor_WhenSaveFails_RollsBackAndKeepsTheDraftDirty()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        vm.BeginNewWorkflow();
        vm.WorkflowDraftName = "保存失败流程";
        vm.NewWorkflowStepText = "记住 期末归档要求";
        vm.AddWorkflowDraftStep();

        store.FailNextSave("磁盘已满。");

        Assert.False(vm.SaveWorkflowDraft());
        Assert.Empty(vm.Workflows);
        Assert.Empty(store.Load().Workspace.Workflows);
        Assert.True(vm.IsWorkflowDraftDirty);
        Assert.True(vm.IsEditingNewWorkflow);
        Assert.False(vm.CanRunEditedWorkflow);
        Assert.True(vm.StatusIsError);
        Assert.Contains("整次回滚", vm.StatusText);

        // 草稿原样留着，老师改完可以再存。
        Assert.Equal("保存失败流程", vm.WorkflowDraftName);
        Assert.Single(vm.WorkflowDraftSteps);
    }

    [Fact]
    public void Editor_DeleteWhenSaveFails_KeepsTheWorkflowAndTheEditor()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        vm.Input = CreateExample;
        vm.Send();
        vm.EditWorkflow(vm.Workflows[0]);

        store.FailNextSave("磁盘已满。");

        Assert.False(vm.DeleteEditedWorkflow());
        Assert.Single(vm.Workflows);
        Assert.Single(store.Load().Workspace.Workflows);
        Assert.True(vm.IsWorkflowEditorOpen);
        Assert.True(vm.StatusIsError);
        Assert.Contains("整次回滚", vm.StatusText);
    }

    [Fact]
    public void CreateCommand_WhenSaveFails_RollsBackEverything()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        var turnsBefore = vm.TurnCount;

        store.FailNextSave("磁盘已满。");
        vm.Input = CreateExample;
        vm.Send();

        Assert.Empty(vm.Workflows);
        Assert.Empty(store.Load().Workspace.Workflows);
        Assert.Equal(turnsBefore, vm.TurnCount);
        Assert.True(vm.StatusIsError);
        Assert.Contains("整次回滚", vm.StatusText);
    }

    [Fact]
    public void DeleteCommand_WhenSaveFails_KeepsTheWorkflow()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        vm.Input = CreateExample;
        vm.Send();

        store.FailNextSave("磁盘已满。");
        vm.Input = "/流程 删除 备课收尾";
        vm.Send();

        Assert.Single(vm.Workflows);
        Assert.Single(store.Load().Workspace.Workflows);
        Assert.True(vm.StatusIsError);
        Assert.Contains("整次回滚", vm.StatusText);
    }

    // ----------------------------- 离线与模型边界 -----------------------------

    [Fact]
    public async Task ModelOff_ParseRunAndUndo_MakeNoModelRequests()
    {
        var client = new FakeModelClient();
        var vm = NewVm(client: client);
        Assert.False(vm.IsModelActive);

        vm.Input = CreateExample;
        await vm.SendAsync();
        vm.Input = "/流程 预览 备课收尾";
        await vm.SendAsync();
        vm.Input = "/流程 运行 备课收尾";
        await vm.SendAsync();
        vm.Input = "/流程 撤销";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
        Assert.Equal(0, vm.MemoryCount);
    }

    [Fact]
    public async Task ModelOn_WorkflowCommandsStillMakeNoModelRequests()
    {
        var client = new FakeModelClient();
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);
        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));
        Assert.True(vm.IsModelActive);

        vm.Input = CreateExample;
        await vm.SendAsync();
        vm.Input = "/流程 运行 备课收尾";
        await vm.SendAsync();
        vm.Input = "/流程 撤销";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ModelReply_ThatLooksLikeAWorkflowCommand_IsNeverExecuted()
    {
        var client = new FakeModelClient
        {
            Result = AgentChatResult.Ok("/流程 运行 备课收尾\n已打开 归位，已记住期末归档要求。"),
        };
        var opened = new List<string>();
        var vm = NewVm(
            openApp: key =>
            {
                opened.Add(key);
                return null;
            },
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        vm.Input = CreateExample;
        vm.Send();
        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));

        vm.Input = "帮我把备课收尾跑一下";
        await vm.SendAsync();

        Assert.Single(client.Requests);
        Assert.Empty(opened);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(vm.Tasks);
        Assert.False(vm.CanUndoWorkflow);
        // 模型写出来的命令只作为文字显示。
        Assert.Contains("/流程 运行 备课收尾", vm.Turns[^1].Text);
    }

    [Fact]
    public void NaturalLanguageRun_IsNotExecuted()
    {
        var opened = new List<string>();
        var vm = NewVm(openApp: key =>
        {
            opened.Add(key);
            return null;
        });
        vm.Input = CreateExample;
        vm.Send();

        vm.Input = "运行流程 备课收尾";
        vm.Send();

        Assert.Empty(opened);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Contains("不会自动运行", vm.Turns[^1].Text);
    }

    // ----------------------------- 走查状态 -----------------------------

    [Fact]
    public void DescribeState_ReportsWorkflowsRunsAndUndo()
    {
        var vm = NewVm(openApp: _ => null);
        vm.Input = CreateExample;
        vm.Send();
        vm.Input = "/流程 运行 备课收尾";
        vm.Send();

        var state = vm.DescribeState();

        Assert.Contains("workflows=1", state);
        Assert.Contains("runs=1", state);
        Assert.Contains("undo=True", state);
    }
}
