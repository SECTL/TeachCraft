using System.Text.Json.Nodes;
using Homework.Core.Grading;
using RetryBook.App;
using RetryBook.App.Agent;
using RetryBook.Core.Persistence;

namespace TeachCraft.Tests;

/// <summary>
/// 温题窗口内 Agent 的契约：工具（只读 / 写走撤销栈 / 导出要路径）、编排器（多轮、写前确认、未接通模型零请求）、
/// 走查不装配联网客户端。全部合成数据、内存存储，不碰 %LOCALAPPDATA%，不联网。
/// </summary>
public sealed class RetryBookAgentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "RetryBookAgentTests", Guid.NewGuid().ToString("N"));

    public RetryBookAgentTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 清理临时目录失败不影响测试结论 */ }
    }

    private sealed class FakeLlmClient(params MasterAgentModelTurn[] turns) : IMasterAgentLlmClient
    {
        private readonly Queue<MasterAgentModelTurn> _queue = new(turns);
        public int CallCount { get; private set; }

        public Task<MasterAgentModelTurn> CompleteAsync(
            IReadOnlyList<MasterAgentChatMessage> messages,
            IReadOnlyList<MasterAgentToolSpec> tools,
            CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(_queue.Count > 0
                ? _queue.Dequeue()
                : new MasterAgentModelTurn("已完成。", []));
        }
    }

    private sealed class MemorySettingsStore(HomeworkGradingSettings value) : IHomeworkGradingSettingsStore
    {
        private HomeworkGradingSettings _value = value;
        public HomeworkGradingSettings Load() => _value;
        public void Save(HomeworkGradingSettings settings) => _value = settings;
        public string Path => string.Empty;
    }

    private static RetryBookViewModel NewVm() => new(
        new InMemoryRetryBookStore(),
        homeworkBatches: null,
        library: null,
        cropRootDirectory: Path.Combine(Path.GetTempPath(), "TeachCraft", "RetryBookAgentTests", Guid.NewGuid().ToString("N")));

    private static RetryBookViewModel DemoVm() => RetryBookViewModel.CreateDemo();

    private static MasterAgentToolCall Call(string name, string args) =>
        new($"call-{name}", name, args);

    // ----------------------------- 工具 -----------------------------

    [Fact]
    public void ToolSpecs_CoverReadWriteExportAndUndo()
    {
        var names = new RetryBookAgentToolExecutor(NewVm()).BuildToolSpecs().Select(t => t.Name).ToArray();

        Assert.Contains("get_book_overview", names);
        Assert.Contains("list_items", names);
        Assert.Contains("get_item", names);
        Assert.Contains("update_items", names);
        Assert.Contains("remove_items", names);
        Assert.Contains("set_mastered", names);
        Assert.Contains("select_for_sheet", names);
        Assert.Contains("get_sheet_settings", names);
        Assert.Contains("update_sheet_settings", names);
        Assert.Contains("export_sheet", names);
        Assert.Contains("export_workbook", names);
        Assert.Contains("undo_last_change", names);

        // 写工具必须被编排器认得（写前确认靠它判定）。
        Assert.True(RetryBookAgentToolExecutor.IsMutationTool("update_items"));
        Assert.True(RetryBookAgentToolExecutor.IsMutationTool("remove_items"));
        Assert.True(RetryBookAgentToolExecutor.IsMutationTool("set_mastered"));
        Assert.True(RetryBookAgentToolExecutor.IsMutationTool("undo_last_change"));
        Assert.False(RetryBookAgentToolExecutor.IsMutationTool("get_book_overview"));
        Assert.False(RetryBookAgentToolExecutor.IsMutationTool("export_sheet"));
    }

    [Fact]
    public async Task Overview_ListsCountsAndKnowledgeDistribution_WithoutNames()
    {
        var vm = DemoVm();
        var exec = new RetryBookAgentToolExecutor(vm);

        var result = await exec.ExecuteAsync("get_book_overview", "{}", CancellationToken.None);

        Assert.True(result.Success);
        var obj = JsonNode.Parse(result.JsonPayload)!.AsObject();
        Assert.Equal(vm.ItemCount, obj["itemCount"]!.GetValue<int>());
        Assert.Equal(vm.KnowledgePointCount, obj["knowledgePointCount"]!.GetValue<int>());
        Assert.True(obj["byKnowledgePoint"]!.AsArray().Count >= 3);
        // 概览只报计数与知识点名，不含学生姓名。
        Assert.DoesNotContain("苏晚晴", result.JsonPayload);
        Assert.DoesNotContain("陈屿", result.JsonPayload);
    }

    [Fact]
    public async Task UpdateItems_ChangesKnowledgePoint_AsOneUndoStep()
    {
        var vm = DemoVm();
        var exec = new RetryBookAgentToolExecutor(vm);
        var ids = vm.Book.Items.Take(2).Select(i => i.Id).ToArray();
        var args = new JsonObject
        {
            ["updates"] = new JsonArray
            {
                new JsonObject { ["itemId"] = ids[0].ToString(), ["knowledgePoint"] = "合并同类项" },
                new JsonObject { ["itemId"] = ids[1].ToString(), ["tags"] = new JsonArray { "符号", "乘方" } },
            },
        }.ToJsonString();

        var result = await exec.ExecuteAsync("update_items", args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(result.IsUndoableMutation);
        Assert.Equal("合并同类项", vm.Book.Items[0].KnowledgePoint);
        Assert.Equal(new[] { "符号", "乘方" }, vm.Book.Items[1].Tags);

        // 整批只占一步撤销。
        Assert.True(vm.Undo());
        Assert.NotEqual("合并同类项", vm.Book.Items[0].KnowledgePoint);
    }

    [Fact]
    public async Task UpdateItems_UnknownIdFails()
    {
        var vm = DemoVm();
        var exec = new RetryBookAgentToolExecutor(vm);
        var args = new JsonObject
        {
            ["updates"] = new JsonArray { new JsonObject { ["itemId"] = Guid.NewGuid().ToString(), ["note"] = "x" } },
        }.ToJsonString();

        var result = await exec.ExecuteAsync("update_items", args, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("没有找到", result.BadgeDetail);
    }

    [Fact]
    public async Task SetMasteredAndRemoveItems_AreUndoable()
    {
        var vm = DemoVm();
        var exec = new RetryBookAgentToolExecutor(vm);
        var first = vm.Book.Items[0].Id;

        var mastered = await exec.ExecuteAsync("set_mastered",
            new JsonObject { ["itemIds"] = new JsonArray { first.ToString() }, ["mastered"] = true }.ToJsonString(),
            CancellationToken.None);
        Assert.True(mastered.Success);
        Assert.True(vm.Book.Items[0].Mastered);
        Assert.True(vm.Undo());
        Assert.False(vm.Book.Items[0].Mastered);

        var count = vm.ItemCount;
        var removed = await exec.ExecuteAsync("remove_items",
            new JsonObject { ["itemIds"] = new JsonArray { first.ToString() } }.ToJsonString(),
            CancellationToken.None);
        Assert.True(removed.Success);
        Assert.Equal(count - 1, vm.ItemCount);
        Assert.True(vm.Undo());
        Assert.Equal(count, vm.ItemCount);
    }

    [Fact]
    public async Task SelectForSheet_ChangesSelectionOnly()
    {
        var vm = DemoVm();
        var exec = new RetryBookAgentToolExecutor(vm);
        vm.ClearSheetSelection();
        var ids = vm.Book.Items.Take(2).Select(i => i.Id).ToArray();

        var result = await exec.ExecuteAsync("select_for_sheet",
            new JsonObject { ["itemIds"] = new JsonArray(ids.Select(id => (JsonNode)id.ToString()).ToArray()), ["selected"] = true }.ToJsonString(),
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, vm.SheetSelectedCount);
        Assert.False(vm.CanUndo); // 勾选不进撤销栈。
    }

    [Fact]
    public async Task ExportSheet_RequiresTeacherProvidedPath_AndNeverOverwritesSource()
    {
        var vm = DemoVm();
        var exec = new RetryBookAgentToolExecutor(vm);

        var missingPath = await exec.ExecuteAsync("export_sheet", """{"outputPath":""}""", CancellationToken.None);
        Assert.False(missingPath.Success);
        Assert.Contains("outputPath", missingPath.BadgeDetail);

        var sourcePath = vm.Book.Items[0].SourcePath;
        var blocked = await exec.ExecuteAsync("export_sheet",
            new JsonObject { ["outputPath"] = sourcePath, ["kind"] = "paper" }.ToJsonString(),
            CancellationToken.None);
        Assert.False(blocked.Success);

        var output = Path.Combine(_root, "agent-retry.pdf");
        var ok = await exec.ExecuteAsync("export_sheet",
            new JsonObject { ["outputPath"] = output, ["kind"] = "paper" }.ToJsonString(),
            CancellationToken.None);
        Assert.True(ok.Success);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task InvalidJsonArguments_FailGracefully()
    {
        var exec = new RetryBookAgentToolExecutor(NewVm());
        var result = await exec.ExecuteAsync("list_items", "{ not json", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("JSON", result.BadgeDetail);
    }

    // ----------------------------- 编排器 -----------------------------

    [Fact]
    public async Task Orchestrator_WithoutModel_NeverCallsClient_AndExplains()
    {
        var vm = DemoVm();
        var store = new MemorySettingsStore(HomeworkGradingSettings.Default);
        var exec = new RetryBookAgentToolExecutor(vm);
        var orchestrator = new RetryBookAgentOrchestrator(vm, store, _ => new NoopMasterAgentLlmClient(), exec);

        var history = new List<MasterAgentChatMessage> { new("user", "看看错题本") };
        var result = await orchestrator.RunTurnAsync(history, false, null, null, CancellationToken.None);

        Assert.Contains("暂未接通大模型", result.AssistantText);
        Assert.Empty(result.Actions);
        Assert.Null(result.PendingApproval);
    }

    [Fact]
    public async Task Orchestrator_ReadToolThenAnswer_ExecutesToolAndContinues()
    {
        var vm = DemoVm();
        var store = new MemorySettingsStore(HomeworkGradingSettings.Default with { Enabled = true, Model = "test" });
        var client = new FakeLlmClient(
            new MasterAgentModelTurn(null, [Call("get_book_overview", "{}")]),
            new MasterAgentModelTurn("错题本里有 4 条错题。", []));
        var exec = new RetryBookAgentToolExecutor(vm);
        var orchestrator = new RetryBookAgentOrchestrator(vm, store, _ => client, exec);

        var history = new List<MasterAgentChatMessage> { new("user", "看看错题本") };
        var result = await orchestrator.RunTurnAsync(history, false, null, null, CancellationToken.None);

        Assert.Equal(2, client.CallCount);
        Assert.Equal("错题本里有 4 条错题。", result.AssistantText);
        Assert.Single(result.Actions);
        Assert.Equal("get_book_overview", result.Actions[0].ToolName);
        Assert.Contains(history, m => m.Role == "tool");
    }

    [Fact]
    public async Task Orchestrator_ConfirmMode_HoldsWritesUntilApproved()
    {
        var vm = DemoVm();
        var store = new MemorySettingsStore(HomeworkGradingSettings.Default with { Enabled = true, Model = "test" });
        var id = vm.Book.Items[0].Id;
        var writeArgs = new JsonObject
        {
            ["updates"] = new JsonArray { new JsonObject { ["itemId"] = id.ToString(), ["knowledgePoint"] = "待确认知识点" } },
        }.ToJsonString();

        var client = new FakeLlmClient(
            new MasterAgentModelTurn(null, [Call("update_items", writeArgs)]),
            new MasterAgentModelTurn("已改完。", []));
        var exec = new RetryBookAgentToolExecutor(vm);
        var orchestrator = new RetryBookAgentOrchestrator(vm, store, _ => client, exec);

        var history = new List<MasterAgentChatMessage> { new("user", "把第一条改一下") };
        var result = await orchestrator.RunTurnAsync(history, requireConfirmBeforeMutation: true, null, null, CancellationToken.None);

        // 未批准前错题本一个字都不能改。
        Assert.NotNull(result.PendingApproval);
        Assert.NotEqual("待确认知识点", vm.Book.Items[0].KnowledgePoint);
        Assert.Empty(result.Actions);

        var resumed = await orchestrator.ResumeApprovedToolsAsync(
            history, result.PendingApproval!, requireConfirmBeforeMutation: true, null, null, CancellationToken.None);

        Assert.Equal("待确认知识点", vm.Book.Items[0].KnowledgePoint);
        Assert.True(resumed.HasUndoableMutation);
        Assert.Contains(resumed.Actions, a => a.ToolName == "update_items");
    }

    [Fact]
    public async Task Orchestrator_DirectWriteMode_WritesImmediately()
    {
        var vm = DemoVm();
        var store = new MemorySettingsStore(HomeworkGradingSettings.Default with { Enabled = true, Model = "test" });
        var id = vm.Book.Items[0].Id;
        var writeArgs = new JsonObject
        {
            ["updates"] = new JsonArray { new JsonObject { ["itemId"] = id.ToString(), ["note"] = "直写" } },
        }.ToJsonString();

        var client = new FakeLlmClient(
            new MasterAgentModelTurn(null, [Call("update_items", writeArgs)]),
            new MasterAgentModelTurn("已改完。", []));
        var orchestrator = new RetryBookAgentOrchestrator(
            vm, store, _ => client, new RetryBookAgentToolExecutor(vm));

        var history = new List<MasterAgentChatMessage> { new("user", "改备注") };
        var result = await orchestrator.RunTurnAsync(history, requireConfirmBeforeMutation: false, null, null, CancellationToken.None);

        Assert.Null(result.PendingApproval);
        Assert.Equal("直写", vm.Book.Items[0].Note);
        Assert.True(result.HasUndoableMutation);
    }

    // ----------------------------- 视图模型与走查 -----------------------------

    [Fact]
    public async Task AgentViewModel_WithoutModel_ReportsGuidance_AndNoNetwork()
    {
        var vm = DemoVm();
        var agent = new RetryBookAgentViewModel(
            vm,
            new MemorySettingsStore(HomeworkGradingSettings.Default),
            createClient: _ => new NoopMasterAgentLlmClient(),
            runToolOnUiAsync: action => { action(); return Task.CompletedTask; },
            postToUi: action => action(),
            isWalkthrough: true);

        await agent.SendAsync("看看错题本");

        Assert.False(agent.IsAiConfigured);
        Assert.Equal(2, agent.Messages.Count);
        Assert.Contains("暂未接通大模型", agent.Messages[^1].Text);
        agent.Dispose();
    }

    [Fact]
    public void AgentViewModel_ReportsConfiguredStateFromSettings()
    {
        var configured = new RetryBookAgentViewModel(
            DemoVm(),
            new MemorySettingsStore(new HomeworkGradingSettings(
                Enabled: true, BaseUrl: "https://example.invalid", Model: "test-model", ApiKey: "sk-synthetic")),
            createClient: _ => new NoopMasterAgentLlmClient(),
            isWalkthrough: true);

        Assert.True(configured.IsAiConfigured);
        Assert.Equal("test-model", configured.SettingsBadgeText);

        var unconfigured = new RetryBookAgentViewModel(
            DemoVm(),
            new MemorySettingsStore(HomeworkGradingSettings.Default),
            createClient: _ => new NoopMasterAgentLlmClient(),
            isWalkthrough: true);
        Assert.False(unconfigured.IsAiConfigured);
        Assert.Equal("未配置模型", unconfigured.SettingsBadgeText);

        configured.Dispose();
        unconfigured.Dispose();
    }

    [Fact]
    public void Walkthrough_NeverBuildsNetworkClient()
    {
        // 走查通道必须注入 Noop 批改设置并置 isWalkthrough：Agent 视图模型据此装配 Noop 客户端。
        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));
        var start = app.IndexOf("CaptureRetryBookIfRequested", StringComparison.Ordinal);
        Assert.True(start >= 0, "App.axaml.cs 里找不到温题的走查通道");
        var end = app.IndexOf("设计走查：打开本机班级名单库并截图", start, StringComparison.Ordinal);
        var walkthrough = app[start..end];

        Assert.Contains("NoopHomeworkGradingSettingsStore", walkthrough);
        Assert.Contains("isWalkthrough: true", walkthrough);
    }

    [Fact]
    public void AgentSources_ContainNoNetworkPrimitives()
    {
        // Agent 目录只做编排与工具调用；模型连接的唯一装配点仍是辑册的 HomeworkGradingWiring。
        string[] forbidden = ["HttpClient", "WebRequest", "ClientWebSocket", "http://", "https://", "Socket"];
        var offenders = new List<string>();
        foreach (var (path, text) in RepoRoot.ReadAll(Path.Combine("src", "RetryBook.App", "Agent"), ".cs"))
            foreach (var token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含网络原语「{token}」");

        Assert.True(offenders.Count == 0, "温题 Agent 不得自带网络原语：" + string.Join("；", offenders));
    }
}
