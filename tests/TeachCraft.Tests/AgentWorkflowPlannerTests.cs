using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 流程执行器的纯函数部分：先把全部步骤在内存里校验一遍，再给出「提交后的工作区」与撤销单元。
/// 任何一步过不了，计划里就没有 Staged——调用方不可能只执行一半。
/// </summary>
public sealed class AgentWorkflowPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(8));

    private static AgentWorkspace Empty() => AgentWorkspace.Empty with { UpdatedAt = Now };

    private static AgentWorkspace WithData() => Empty() with
    {
        Memories = [AgentMemoryEntry.Create("旧的记忆", ["旧"], pinned: true, now: Now)],
        Tasks = [AgentTaskItem.Create("整理月考成绩", Now)],
    };

    private static AgentWorkflowStep Step(AgentWorkflowStepKind kind, string argument, bool enabled = true) =>
        AgentWorkflowStep.Create(kind, argument, enabled: enabled);

    /// <summary>完成判定里的示例流程：记住 → 新建任务 → 打开归位 → 完成任务。</summary>
    private static AgentWorkflow Sample() => AgentWorkflow.Create(
        "备课收尾",
        [
            Step(AgentWorkflowStepKind.Remember, "期末归档要求"),
            Step(AgentWorkflowStepKind.TaskAdd, "打印座位表"),
            Step(AgentWorkflowStepKind.OpenApp, "归位"),
            Step(AgentWorkflowStepKind.TaskDone, "座位表"),
        ],
        now: Now);

    [Fact]
    public void Create_MovesIrreversibleStepsToTheEndKeepingRelativeOrder()
    {
        var workflow = Sample();

        Assert.Equal(
            [
                AgentWorkflowStepKind.Remember,
                AgentWorkflowStepKind.TaskAdd,
                AgentWorkflowStepKind.TaskDone,
                AgentWorkflowStepKind.OpenApp,
            ],
            workflow.Steps.Select(step => step.Kind).ToArray());
    }

    [Fact]
    public void Plan_ExampleFlow_StagesEveryStepAndOpensLast()
    {
        var workspace = WithData();
        var workflow = Sample();

        var plan = AgentWorkflowPlanner.Plan(workspace, workflow, Now);

        Assert.True(plan.IsValid);
        Assert.Null(plan.Error);
        Assert.Equal(4, plan.Steps.Count);

        var staged = plan.Staged!;
        Assert.Equal(2, staged.Memories.Count);
        Assert.Contains(staged.Memories, memory => memory.Content == "期末归档要求");
        Assert.Equal(2, staged.Tasks.Count);
        var created = Assert.Single(staged.Tasks, task => task.Title == "打印座位表");
        Assert.True(created.Done);

        // 「完成 座位表」命中的是本次运行刚建的任务，而不是运行前就有的那项。
        Assert.False(staged.Tasks.Single(task => task.Title == "整理月考成绩").Done);

        var open = Assert.Single(plan.OpenRequests);
        Assert.Equal("seatgrid", open.AppKey);
        Assert.Equal(4, open.Index);
        Assert.True(plan.Steps[^1].Irreversible);

        // 计划不改动传进来的工作区。
        Assert.Single(workspace.Memories);
        Assert.Single(workspace.Tasks);
    }

    [Fact]
    public void Plan_BuildsAnUndoUnitThatOnlyListsWhatTheRunTouched()
    {
        var plan = AgentWorkflowPlanner.Plan(WithData(), Sample(), Now);

        var undo = plan.Undo!;
        Assert.True(undo.HasChanges);
        Assert.Equal("期末归档要求", Assert.Single(undo.AddedMemories).Content);
        Assert.Empty(undo.RemovedMemories);
        Assert.Equal("打印座位表", Assert.Single(undo.AddedTasks).Title);
        // 这项任务是本次运行新建的（哪怕随后又被本次运行标成完成）：撤销时整项移除。
        Assert.True(undo.AddedTasks[0].Done);
        Assert.Empty(undo.CompletedTasks);
        Assert.Contains("1 条记忆", undo.Describe());
    }

    [Fact]
    public void Plan_TaskKeywordDoesNotMatch_RejectsEverythingWithoutStaging()
    {
        var workflow = AgentWorkflow.Create(
            "会失败",
            [
                Step(AgentWorkflowStepKind.Remember, "期末归档要求"),
                Step(AgentWorkflowStepKind.TaskAdd, "打印座位表"),
                Step(AgentWorkflowStepKind.OpenApp, "归位"),
                Step(AgentWorkflowStepKind.TaskDone, "不存在的任务"),
            ],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(WithData(), workflow, Now);

        Assert.False(plan.IsValid);
        Assert.Null(plan.Staged);
        Assert.Null(plan.Undo);
        Assert.Empty(plan.OpenRequests);
        // 保存时「打开应用」已经挪到最后，所以失败的是第 3 步。
        Assert.Contains("第 3 步", plan.Error);
        Assert.Contains("不存在的任务", plan.Error);
        Assert.Contains("不会执行", AgentWorkflowPlanner.Preview(WithData(), workflow, Now).Text);
    }

    [Fact]
    public void Plan_MemoryKeywordDoesNotMatch_IsRejectedBeforeAnyMemoryIsWritten()
    {
        var workflow = AgentWorkflow.Create(
            "删不到",
            [
                Step(AgentWorkflowStepKind.Remember, "先写一条"),
                Step(AgentWorkflowStepKind.Forget, "不存在的关键词"),
            ],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.False(plan.IsValid);
        Assert.Null(plan.Staged);
        Assert.Contains("第 2 步", plan.Error);
        Assert.Contains("不存在的关键词", plan.Error);
    }

    [Fact]
    public void Plan_LaterStepsSeeEarlierSteps()
    {
        var workflow = AgentWorkflow.Create(
            "先写后删",
            [
                Step(AgentWorkflowStepKind.Remember, "临时备注 #安排"),
                Step(AgentWorkflowStepKind.Forget, "临时备注"),
            ],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.True(plan.IsValid);
        Assert.Empty(plan.Staged!.Memories);
        // 先写入又删除同一条：净变化是零，撤销单元里什么都不记，撤销时也不会把它复活。
        Assert.False(plan.Undo!.HasChanges);
        Assert.Empty(plan.Undo.AddedMemories);
        Assert.Empty(plan.Undo.RemovedMemories);
    }

    [Fact]
    public void ApplyUndo_AfterWriteThenDeleteOfTheSameMemory_LeavesNothingBehind()
    {
        var workflow = AgentWorkflow.Create(
            "先写后删",
            [
                Step(AgentWorkflowStepKind.Remember, "临时备注"),
                Step(AgentWorkflowStepKind.Forget, "临时备注"),
            ],
            now: Now);
        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);
        var committed = plan.Staged! with { Undo = plan.Undo };

        Assert.Empty(committed.Memories);

        var undone = AgentWorkflowPlanner.ApplyUndo(committed, plan.Undo!);

        Assert.Empty(undone.Memories);
        Assert.Null(undone.Undo);
    }

    [Fact]
    public void Plan_UndoUnitIsTheNetChangeBetweenBeforeAndAfter()
    {
        var workspace = WithData();
        var workflow = AgentWorkflow.Create(
            "混合",
            [
                Step(AgentWorkflowStepKind.Remember, "新写的"),
                Step(AgentWorkflowStepKind.Remember, "写了又删"),
                Step(AgentWorkflowStepKind.Forget, "写了又删"),
                Step(AgentWorkflowStepKind.Forget, "旧的记忆"),
                Step(AgentWorkflowStepKind.TaskAdd, "新任务"),
                Step(AgentWorkflowStepKind.TaskDone, "新任务"),
                Step(AgentWorkflowStepKind.TaskDone, "月考"),
            ],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(workspace, workflow, Now);
        Assert.True(plan.IsValid);

        var undo = plan.Undo!;
        Assert.Equal("新写的", Assert.Single(undo.AddedMemories).Content);
        Assert.Equal("旧的记忆", Assert.Single(undo.RemovedMemories).Content);
        Assert.Equal("新任务", Assert.Single(undo.AddedTasks).Title);
        Assert.Equal("整理月考成绩", Assert.Single(undo.CompletedTasks).Title);

        var undone = AgentWorkflowPlanner.ApplyUndo(plan.Staged! with { Undo = undo }, undo);
        Assert.Equal(["旧的记忆"], undone.Memories.Select(memory => memory.Content).ToArray());
        Assert.Equal(["整理月考成绩"], undone.Tasks.Select(task => task.Title).ToArray());
        Assert.False(undone.Tasks[0].Done);
    }

    [Fact]
    public void Plan_UnknownApp_IsRejectedWithTheListOfApps()
    {
        var workflow = AgentWorkflow.Create(
            "打不开",
            [Step(AgentWorkflowStepKind.TaskAdd, "打印座位表"), Step(AgentWorkflowStepKind.OpenApp, "不存在的应用")],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.False(plan.IsValid);
        Assert.Null(plan.Staged);
        Assert.Empty(plan.OpenRequests);
        Assert.Contains("不存在的应用", plan.Error);
        Assert.Contains("归位", plan.Error);
    }

    [Fact]
    public void Plan_BlankArguments_AreRejected()
    {
        var workflow = AgentWorkflow.Create(
            "空的",
            [Step(AgentWorkflowStepKind.Remember, "   "), Step(AgentWorkflowStepKind.TaskAdd, string.Empty)],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.False(plan.IsValid);
        Assert.Contains("第 1 步", plan.Error);
        Assert.Contains("第 2 步", plan.Error);
    }

    [Fact]
    public void Plan_DisabledSteps_AreSkipped()
    {
        var workflow = AgentWorkflow.Create(
            "停用一步",
            [
                Step(AgentWorkflowStepKind.Remember, "要写的"),
                Step(AgentWorkflowStepKind.TaskDone, "不存在的任务", enabled: false),
            ],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.True(plan.IsValid);
        Assert.Single(plan.Steps);
        Assert.Single(plan.Staged!.Memories);
    }

    [Fact]
    public void Plan_NoEnabledSteps_IsRejected()
    {
        var workflow = AgentWorkflow.Create(
            "全停用",
            [Step(AgentWorkflowStepKind.Remember, "要写的", enabled: false)],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.False(plan.IsValid);
        Assert.Contains("没有启用的步骤", plan.Error);
    }

    [Fact]
    public void Plan_ReversibleStepAfterOpenApp_IsRejected()
    {
        // 手改过的文件可能把「打开应用」放在中间：执行器如实拒绝，不悄悄重排。
        var workflow = new AgentWorkflow(
            Guid.NewGuid(),
            "顺序错了",
            string.Empty,
            [
                Step(AgentWorkflowStepKind.OpenApp, "归位"),
                Step(AgentWorkflowStepKind.Remember, "事后才写"),
            ],
            Now,
            Now);

        var plan = AgentWorkflowPlanner.Plan(Empty(), workflow, Now);

        Assert.False(plan.IsValid);
        Assert.Null(plan.Staged);
        Assert.Empty(plan.OpenRequests);
        Assert.Contains("必须排在最后", plan.Error);
    }

    [Fact]
    public void Preview_NamesTheAppThatWillBeOpened()
    {
        var preview = AgentWorkflowPlanner.Preview(WithData(), Sample(), Now);

        Assert.True(preview.IsValid);
        Assert.Equal(4, preview.Lines.Count);
        Assert.Contains("将打开 归位 · 座位表（不可逆", preview.Text);
        Assert.True(preview.Lines[^1].Irreversible);
        Assert.Contains("将完成任务：打印座位表", preview.Text);
    }

    [Fact]
    public void ApplyUndo_RestoresExactlyWhatTheRunTouched()
    {
        var workspace = WithData();
        var plan = AgentWorkflowPlanner.Plan(workspace, Sample(), Now);
        var committed = plan.Staged! with { Undo = plan.Undo };

        // 运行之后老师又手工加了一条记忆和一项任务：撤销不能把它们一起抹掉。
        var afterRun = committed with
        {
            Memories = [AgentMemoryEntry.Create("运行后手工加的", now: Now), .. committed.Memories],
            Tasks = [AgentTaskItem.Create("运行后手工加的任务", Now), .. committed.Tasks],
        };

        var undone = AgentWorkflowPlanner.ApplyUndo(afterRun, plan.Undo!);

        Assert.Null(undone.Undo);
        Assert.Equal(
            ["运行后手工加的", "旧的记忆"],
            undone.Memories.Select(memory => memory.Content).ToArray());
        Assert.Equal(
            ["运行后手工加的任务", "整理月考成绩"],
            undone.Tasks.Select(task => task.Title).ToArray());
    }

    [Fact]
    public void ApplyUndo_ReopensCompletedTaskAndMarksTheRunRecord()
    {
        var workspace = Empty() with
        {
            Tasks = [AgentTaskItem.Create("整理月考成绩", Now)],
        };
        var workflow = AgentWorkflow.Create(
            "完成一项",
            [Step(AgentWorkflowStepKind.TaskDone, "月考")],
            now: Now);
        var plan = AgentWorkflowPlanner.Plan(workspace, workflow, Now);
        var runId = plan.Undo!.RunId;

        var committed = plan.Staged! with
        {
            Undo = plan.Undo,
            Runs = [new AgentWorkflowRunRecord(runId, workflow.Id, workflow.Name, Now, true, false, ["已完成任务：整理月考成绩"], null)],
        };
        Assert.True(committed.Tasks[0].Done);

        var undone = AgentWorkflowPlanner.ApplyUndo(committed, plan.Undo);

        Assert.False(undone.Tasks[0].Done);
        Assert.Null(undone.Tasks[0].CompletedAt);
        Assert.True(undone.Runs[0].Undone);
    }

    [Fact]
    public void ApplyUndo_IsIdempotentWhenTheEntryIsAlreadyGone()
    {
        var workspace = WithData();
        var plan = AgentWorkflowPlanner.Plan(workspace, Sample(), Now);
        var committed = plan.Staged! with { Undo = plan.Undo };

        // 老师先把这次运行写的记忆和任务手工删了：撤销不应把它们复活成重复条目。
        var emptied = committed with
        {
            Memories = committed.Memories.Where(memory => memory.Content != "期末归档要求").ToArray(),
            Tasks = committed.Tasks.Where(task => task.Title != "打印座位表").ToArray(),
        };

        var undone = AgentWorkflowPlanner.ApplyUndo(emptied, plan.Undo!);

        Assert.Single(undone.Memories);
        Assert.Single(undone.Tasks);
        Assert.Equal("旧的记忆", undone.Memories[0].Content);
    }

    [Fact]
    public void ApplyUndo_PutsTheDeletedMemoryBackInItsOriginalPosition()
    {
        var workspace = Empty() with
        {
            Memories =
            [
                AgentMemoryEntry.Create("A", now: Now),
                AgentMemoryEntry.Create("B", now: Now),
                AgentMemoryEntry.Create("C", now: Now),
            ],
        };
        var workflow = AgentWorkflow.Create(
            "删中间一条",
            [Step(AgentWorkflowStepKind.Forget, "B")],
            now: Now);

        var plan = AgentWorkflowPlanner.Plan(workspace, workflow, Now);
        Assert.Equal(["A", "C"], plan.Staged!.Memories.Select(memory => memory.Content).ToArray());

        var undone = AgentWorkflowPlanner.ApplyUndo(plan.Staged with { Undo = plan.Undo }, plan.Undo!);

        Assert.Equal(["A", "B", "C"], undone.Memories.Select(memory => memory.Content).ToArray());
    }

    [Fact]
    public void ApplyUndo_KeepsMemoriesAddedAfterTheRunInFront()
    {
        var workspace = Empty() with
        {
            Memories =
            [
                AgentMemoryEntry.Create("A", now: Now),
                AgentMemoryEntry.Create("B", now: Now),
                AgentMemoryEntry.Create("C", now: Now),
            ],
        };
        var workflow = AgentWorkflow.Create(
            "删中间一条",
            [Step(AgentWorkflowStepKind.Forget, "B")],
            now: Now);
        var plan = AgentWorkflowPlanner.Plan(workspace, workflow, Now);
        var afterRun = plan.Staged! with
        {
            Undo = plan.Undo,
            Memories = [AgentMemoryEntry.Create("运行后手工加的", now: Now), .. plan.Staged.Memories],
        };

        var undone = AgentWorkflowPlanner.ApplyUndo(afterRun, plan.Undo!);

        Assert.Equal(
            ["运行后手工加的", "A", "B", "C"],
            undone.Memories.Select(memory => memory.Content).ToArray());
    }
}
