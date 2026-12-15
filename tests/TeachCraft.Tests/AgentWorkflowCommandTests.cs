using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// /流程 的语法：列表、新建、预览、运行、撤销、删除。
/// 自然语言里的「运行流程」只会被解释成一句说明，绝不自动执行。
/// </summary>
public sealed class AgentWorkflowCommandTests
{
    [Theory]
    [InlineData("/流程")]
    [InlineData("/流程 列表")]
    [InlineData("/流程 清单")]
    [InlineData("/workflow list")]
    public void Parse_BareCommandListsWorkflows(string input)
    {
        Assert.Equal(AgentCommandKind.WorkflowList, AgentCommandEngine.Parse(input).Kind);
    }

    [Fact]
    public void Parse_RunCarriesTheWorkflowName()
    {
        var intent = AgentCommandEngine.Parse("/流程 运行 备课收尾");

        Assert.Equal(AgentCommandKind.WorkflowRun, intent.Kind);
        Assert.Equal("备课收尾", intent.Argument);

        Assert.Equal(AgentCommandKind.WorkflowRun, AgentCommandEngine.Parse("/workflow run 备课收尾").Kind);
    }

    [Fact]
    public void Parse_RunWithoutName_IsStillARunIntentWithAnEmptyArgument()
    {
        var intent = AgentCommandEngine.Parse("/流程 运行");

        Assert.Equal(AgentCommandKind.WorkflowRun, intent.Kind);
        Assert.Equal(string.Empty, intent.Argument);
    }

    [Fact]
    public void Parse_CreateReadsNameAndEveryStep()
    {
        var intent = AgentCommandEngine.Parse(
            "/流程 新建 备课收尾：记住 期末归档要求 → 新建任务 打印座位表 → 打开 归位 → 完成 座位表");

        Assert.Equal(AgentCommandKind.WorkflowCreate, intent.Kind);
        Assert.Equal("备课收尾", intent.Argument);

        var steps = intent.Steps!;
        Assert.Equal(4, steps.Count);
        Assert.Equal(
            [
                AgentWorkflowStepKind.Remember,
                AgentWorkflowStepKind.TaskAdd,
                AgentWorkflowStepKind.OpenApp,
                AgentWorkflowStepKind.TaskDone,
            ],
            steps.Select(step => step.Kind).ToArray());
        Assert.Equal("期末归档要求", steps[0].Argument);
        Assert.Equal("打印座位表", steps[1].Argument);
        Assert.Equal("归位", steps[2].Argument);
        Assert.Equal("座位表", steps[3].Argument);
    }

    [Theory]
    [InlineData(";")]
    [InlineData("；")]
    [InlineData("->")]
    [InlineData("|")]
    public void Parse_CreateAcceptsEveryStepSeparator(string separator)
    {
        var intent = AgentCommandEngine.Parse(
            $"/流程 新建 归档：记住 期末归档要求 {separator} 忘掉 旧安排");

        Assert.Equal(AgentCommandKind.WorkflowCreate, intent.Kind);
        Assert.Equal(2, intent.Steps!.Count);
        Assert.Equal(AgentWorkflowStepKind.Forget, intent.Steps[1].Kind);
    }

    [Fact]
    public void Parse_CreateKeepsInlineTagsOnTheRememberStep()
    {
        var intent = AgentCommandEngine.Parse("/流程 新建 归档：记住 期末归档要求 #归档 #期末");

        var step = Assert.Single(intent.Steps!);
        Assert.Equal(AgentWorkflowStepKind.Remember, step.Kind);
        Assert.Equal("期末归档要求", step.Argument);
        Assert.Equal(["归档", "期末"], step.Tags);
    }

    [Fact]
    public void Parse_CreateWithoutSteps_ExplainsTheSyntaxInsteadOfCreating()
    {
        var intent = AgentCommandEngine.Parse("/流程 新建 备课收尾");

        Assert.Equal(AgentCommandKind.WorkflowUsage, intent.Kind);
        Assert.Contains("还缺步骤", intent.Argument);
        Assert.Null(intent.Steps);
    }

    [Fact]
    public void Parse_CreateWithUnknownStep_CreatesNothing()
    {
        var intent = AgentCommandEngine.Parse("/流程 新建 备课收尾：记住 期末归档要求 → 随便写点啥");

        Assert.Equal(AgentCommandKind.WorkflowUsage, intent.Kind);
        Assert.Contains("第 2 步", intent.Argument);
        Assert.Null(intent.Steps);
    }

    [Theory]
    [InlineData("/流程 预览 备课收尾", AgentCommandKind.WorkflowPreview)]
    [InlineData("/流程 查看 备课收尾", AgentCommandKind.WorkflowPreview)]
    [InlineData("/流程 删除 备课收尾", AgentCommandKind.WorkflowDelete)]
    [InlineData("/流程 撤销", AgentCommandKind.WorkflowUndo)]
    public void Parse_OtherWorkflowVerbs(string input, AgentCommandKind expected)
    {
        Assert.Equal(expected, AgentCommandEngine.Parse(input).Kind);
    }

    [Fact]
    public void Parse_UnknownWorkflowVerb_SaysSoInsteadOfGuessing()
    {
        var intent = AgentCommandEngine.Parse("/流程 跑一下 备课收尾");

        Assert.Equal(AgentCommandKind.WorkflowUsage, intent.Kind);
        Assert.Contains("跑一下", intent.Argument);
        Assert.Contains("/流程 运行 名称", AgentCommandEngine.WorkflowUsage(intent.Argument));
    }

    [Theory]
    [InlineData("运行流程 备课收尾")]
    [InlineData("执行流程 备课收尾")]
    public void Parse_NaturalLanguageRun_IsNeverAnExecution(string input)
    {
        var intent = AgentCommandEngine.Parse(input);

        Assert.Equal(AgentCommandKind.WorkflowUsage, intent.Kind);
        Assert.Contains("不会自动运行", intent.Argument);
        Assert.Contains("/流程 运行", intent.Argument);
    }

    [Fact]
    public void TryParseWorkflowStep_AcceptsSlashCommandsAndNaturalPhrases()
    {
        Assert.True(AgentCommandEngine.TryParseWorkflowStep("/记住 期末归档要求", out var remember));
        Assert.Equal(AgentWorkflowStepKind.Remember, remember.Kind);
        Assert.Equal("期末归档要求", remember.Argument);

        Assert.True(AgentCommandEngine.TryParseWorkflowStep("完成：座位表", out var done));
        Assert.Equal(AgentWorkflowStepKind.TaskDone, done.Kind);
        Assert.Equal("座位表", done.Argument);

        Assert.True(AgentCommandEngine.TryParseWorkflowStep("打开归位", out var open));
        Assert.Equal(AgentWorkflowStepKind.OpenApp, open.Kind);
        Assert.Equal("归位", open.Argument);

        Assert.False(AgentCommandEngine.TryParseWorkflowStep("总结一下", out _));
        Assert.False(AgentCommandEngine.TryParseWorkflowStep("   ", out _));
    }

    [Fact]
    public void ParseWorkflowSteps_ReportsTheFirstUnrecognizedStep()
    {
        var steps = AgentCommandEngine.ParseWorkflowSteps("记住 A → 总结 → 新建任务 B", out var problem);

        Assert.NotNull(problem);
        Assert.Contains("第 2 步", problem);
        Assert.Single(steps);
    }

    [Fact]
    public void HelpText_ListsTheWorkflowCommands()
    {
        var text = AgentCommandEngine.HelpText;

        Assert.Contains("/流程 列表", text);
        Assert.Contains("/流程 新建 名称：步骤 → 步骤", text);
        Assert.Contains("/流程 运行 名称", text);
        Assert.Contains("/流程 撤销", text);
    }

    [Fact]
    public void SharedFinders_AreTheSameOnesSingleCommandsUse()
    {
        var memories = new[]
        {
            AgentMemoryEntry.Create("普通的记忆", now: DateTimeOffset.Now),
            AgentMemoryEntry.Create("常驻的公开课安排", pinned: true, now: DateTimeOffset.Now),
        };
        var tasks = new[]
        {
            AgentTaskItem.Create("打印座位表", DateTimeOffset.Now),
            AgentTaskItem.Create("打印座位表", DateTimeOffset.Now) with { Done = true },
        };

        // 常驻在前：单步命令与流程执行器都按这一条规则挑第一条。
        Assert.Equal("常驻的公开课安排", AgentCommandEngine.FindMemory(memories, "公开课")!.Content);
        Assert.Null(AgentCommandEngine.FindMemory(memories, "不存在"));
        Assert.False(AgentCommandEngine.FindOpenTask(tasks, "座位表")!.Done);
        Assert.Null(AgentCommandEngine.FindOpenTask(tasks, "不存在"));
    }
}
