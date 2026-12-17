using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// Agent 的本地命令解析：只认文字意图，不发网络请求。
/// 命令与自然语言两种写法都走同一套纯函数。
/// </summary>
public sealed class AgentCommandEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 9, 0, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData("/帮助", AgentCommandKind.Help)]
    [InlineData("帮助", AgentCommandKind.Help)]
    [InlineData("/总结", AgentCommandKind.Summary)]
    [InlineData("总结", AgentCommandKind.Summary)]
    [InlineData("/清空", AgentCommandKind.SessionCleared)]
    [InlineData("/任务", AgentCommandKind.TaskList)]
    [InlineData("任务", AgentCommandKind.TaskList)]
    public void Parse_RecognizesStandaloneCommands(string input, AgentCommandKind expected)
    {
        Assert.Equal(expected, AgentCommandEngine.Parse(input).Kind);
    }

    [Fact]
    public void Parse_MemoryCommand_SplitsInlineTags()
    {
        var intent = AgentCommandEngine.Parse("/记住 周三下午不排公开课 #安排 #课表");

        Assert.Equal(AgentCommandKind.MemoryAdded, intent.Kind);
        Assert.Equal("周三下午不排公开课", intent.Argument);
        Assert.Equal(["安排", "课表"], intent.Tags);
    }

    [Fact]
    public void Parse_NaturalMemorySentence_IsAlsoAccepted()
    {
        var intent = AgentCommandEngine.Parse("记住 期末前把作业归档按班级分开");

        Assert.Equal(AgentCommandKind.MemoryAdded, intent.Kind);
        Assert.Equal("期末前把作业归档按班级分开", intent.Argument);
    }

    [Fact]
    public void Parse_MemorySearch_CarriesQuery()
    {
        var intent = AgentCommandEngine.Parse("/记忆 公开课");

        Assert.Equal(AgentCommandKind.MemoryList, intent.Kind);
        Assert.Equal("公开课", intent.Argument);
    }

    [Fact]
    public void Parse_TaskCommand_DistinguishesListFromAdd()
    {
        var list = AgentCommandEngine.Parse("/任务");
        var add = AgentCommandEngine.Parse("/任务 打印座位表");
        var natural = AgentCommandEngine.Parse("新建任务 整理月考成绩");

        Assert.Equal(AgentCommandKind.TaskList, list.Kind);
        Assert.Equal(AgentCommandKind.TaskAdded, add.Kind);
        Assert.Equal("打印座位表", add.Argument);
        Assert.Equal(AgentCommandKind.TaskAdded, natural.Kind);
    }

    [Fact]
    public void Parse_OpenApp_ResolvesKnownAliasesAndKeepsUnknownText()
    {
        var known = AgentCommandEngine.Parse("/打开 归位");
        var natural = AgentCommandEngine.Parse("打开座位表");
        var unknown = AgentCommandEngine.Parse("/打开 不存在的应用");

        Assert.Equal(AgentCommandKind.OpenApp, known.Kind);
        Assert.Equal("seatgrid", known.AppKey);
        Assert.Equal("seatgrid", natural.AppKey);
        Assert.Equal(AgentCommandKind.OpenApp, unknown.Kind);
        Assert.Null(unknown.AppKey);
        Assert.Equal("不存在的应用", unknown.Argument);
    }

    [Fact]
    public void Parse_UnknownInput_FallsBackToGuidanceInsteadOfPretending()
    {
        var intent = AgentCommandEngine.Parse("今天天气怎么样");

        Assert.Equal(AgentCommandKind.Guidance, intent.Kind);
        Assert.Contains("不发起网络请求", AgentCommandEngine.Guidance);
    }

    [Fact]
    public void SplitTags_RemovesTagsAndCollapsesWhitespace()
    {
        var (content, tags) = AgentCommandEngine.SplitTags("  周三   不排公开课 #安排 ");

        Assert.Equal("周三 不排公开课", content);
        Assert.Equal(["安排"], tags);
    }

    [Fact]
    public void AppCatalog_PrefersLongestAlias()
    {
        Assert.Equal("classblock", AgentAppCatalog.Match("打开课程表")!.Key);
        Assert.Equal("gradeweave", AgentAppCatalog.Match("打开课表编排")!.Key);
        Assert.Null(AgentAppCatalog.Match("打开日历"));
    }

    [Fact]
    public void FormatMemoryList_MarksPinnedEntriesAndReportsEmptySearch()
    {
        var memory = AgentMemoryEntry.Create("周三不排公开课", ["安排"], pinned: true, now: Now);

        var text = AgentCommandEngine.FormatMemoryList([memory], null);
        Assert.Contains("★", text);
        Assert.Contains("周三不排公开课", text);
        Assert.Contains("#安排", text);

        Assert.Contains("没有找到", AgentCommandEngine.FormatMemoryList([], "不存在"));
    }

    [Fact]
    public void FormatTaskList_CountsOpenItems()
    {
        var tasks = new[]
        {
            AgentTaskItem.Create("打印座位表", Now),
            AgentTaskItem.Create("整理成绩", Now) with { Done = true },
        };

        var text = AgentCommandEngine.FormatTaskList(tasks);

        Assert.Contains("未完成 1 项", text);
        Assert.Contains("✓ 整理成绩", text);
        Assert.Contains("○ 打印座位表", text);
    }

    [Fact]
    public void Summarize_ReportsCountsAndRecentTopics()
    {
        var session = AgentSession.Create("整理成绩", now: Now) with
        {
            Turns =
            [
                new AgentTurn(AgentTurnRole.User, "记住 周三不排公开课", Now),
                new AgentTurn(AgentTurnRole.Assistant, "已记住", Now),
                new AgentTurn(AgentTurnRole.User, "新建任务 打印座位表", Now),
            ],
        };
        var memories = new[] { AgentMemoryEntry.Create("周三不排公开课", pinned: true, now: Now) };
        var tasks = new[] { AgentTaskItem.Create("打印座位表", Now) };

        var text = AgentCommandEngine.Summarize(session, memories, tasks);

        Assert.Contains("会话：整理成绩", text);
        Assert.Contains("你 2 条 / Agent 1 条", text);
        Assert.Contains("常驻记忆：1 条", text);
        Assert.Contains("未完成任务：1 项", text);
        Assert.Contains("周三不排公开课", text);
    }

    [Fact]
    public void Greeting_StatesMemoryAndTaskCounts()
    {
        var text = AgentCommandEngine.Greeting(2, 3);

        Assert.Contains("已带入 2 条常驻记忆", text);
        Assert.Contains("还有 3 项任务未完成", text);
        Assert.Contains("/帮助", text);
    }

    [Fact]
    public void HelpText_ListsEveryDocumentedCommand()
    {
        var text = AgentCommandEngine.HelpText;

        foreach (var (syntax, _) in AgentCommandEngine.Commands)
            Assert.Contains(syntax, text);
    }

    [Theory]
    [InlineData("完成任务 印发试卷", "印发试卷")]
    [InlineData("/完成任务 印发试卷", "印发试卷")]
    [InlineData("/完成 印发试卷", "印发试卷")]
    public void Parse_CompleteTask_MatchesNaturalAndSlashForms(string input, string expectedTarget)
    {
        var parsed = AgentCommandEngine.Parse(input);

        Assert.Equal(AgentCommandKind.TaskCompleted, parsed.Kind);
        Assert.Equal(expectedTarget, parsed.Argument);
    }

    [Fact]
    public void Parse_WorkflowCreate_WithColonInName_SplitsAtWorkflowBodyBoundary()
    {
        var parsed = AgentCommandEngine.Parse("/流程 新建 10:30汇总：记住 周三不排课 -> 新建任务 发通知");

        Assert.Equal(AgentCommandKind.WorkflowCreate, parsed.Kind);
        Assert.Equal("10:30汇总", parsed.Argument);
        Assert.NotNull(parsed.Steps);
        Assert.Equal(2, parsed.Steps!.Count);
        Assert.Equal(AgentWorkflowStepKind.Remember, parsed.Steps[0].Kind);
        Assert.Equal("周三不排课", parsed.Steps[0].Argument);
        Assert.Equal(AgentWorkflowStepKind.TaskAdd, parsed.Steps[1].Kind);
        Assert.Equal("发通知", parsed.Steps[1].Argument);
    }

    [Fact]
    public void Parse_OpenApp_SupportsRosterAlias()
    {
        var parsed = AgentCommandEngine.Parse("/打开 名单库");

        Assert.Equal(AgentCommandKind.OpenApp, parsed.Kind);
        Assert.Equal("rosters", parsed.AppKey);
    }

    // ----------------------------- /概况（1.55.0） -----------------------------

    [Theory]
    [InlineData("/概况")]
    [InlineData("概况")]
    [InlineData("应用概况")]
    [InlineData("各应用状态")]
    [InlineData("应用状态")]
    [InlineData("/overview")]
    [InlineData("/appsummary")]
    public void Parse_AppSummary_StandaloneFormsHaveNoFilter(string input)
    {
        var parsed = AgentCommandEngine.Parse(input);

        Assert.Equal(AgentCommandKind.AppSummary, parsed.Kind);
        Assert.Null(parsed.AppKey);
        Assert.Null(parsed.Argument);
    }

    [Theory]
    [InlineData("/概况 织序", "gradeweave", "织序 · 课表编排")]
    [InlineData("/概况 归位", "seatgrid", "归位 · 座位表")]
    [InlineData("/概况 gradeweave", "gradeweave", "织序 · 课表编排")]
    [InlineData("概况 辑册", "homework", "辑册 · 作业归档")]
    [InlineData("应用概况 名单库", "rosters", "本机班级名单库")]
    public void Parse_AppSummary_WithAppNameResolvesAppKey(string input, string expectedKey, string expectedName)
    {
        var parsed = AgentCommandEngine.Parse(input);

        Assert.Equal(AgentCommandKind.AppSummary, parsed.Kind);
        Assert.Equal(expectedKey, parsed.AppKey);
        Assert.Equal(expectedName, parsed.Argument);
    }

    [Fact]
    public void Parse_AppSummary_UnknownAppNameKeepsRawText()
    {
        var parsed = AgentCommandEngine.Parse("/概况 不存在的应用");

        Assert.Equal(AgentCommandKind.AppSummary, parsed.Kind);
        Assert.Null(parsed.AppKey);
        Assert.Equal("不存在的应用", parsed.Argument);
    }

    [Theory]
    [InlineData("织序现在怎么样", "gradeweave")]
    [InlineData("归位状态", "seatgrid")]
    [InlineData("辑册怎么样了", "homework")]
    [InlineData("分晓现在什么状态", "gradestrip")]
    public void Parse_AppSummary_NaturalLanguageStatusQuestion(string input, string expectedKey)
    {
        var parsed = AgentCommandEngine.Parse(input);

        Assert.Equal(AgentCommandKind.AppSummary, parsed.Kind);
        Assert.Equal(expectedKey, parsed.AppKey);
    }

    [Theory]
    [InlineData("今天天气怎么样")]
    [InlineData("帮我看看这个")]
    [InlineData("状态")]
    public void Parse_AppSummary_DoesNotSwallowUnrelatedInput(string input)
    {
        Assert.NotEqual(AgentCommandKind.AppSummary, AgentCommandEngine.Parse(input).Kind);
    }

    [Fact]
    public void Commands_ListDocumentsTheAppSummaryCommand()
    {
        Assert.Contains(AgentCommandEngine.Commands, c => c.Syntax == "/概况 [应用名]");
        Assert.Contains("/概况 [应用名]", AgentCommandEngine.HelpText);
    }
}
