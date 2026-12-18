using TeachCraft.App.Agent;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 主界面「知微 Agent」工作台的视图模型：会话、记忆与任务都在本机。
/// 全部使用内存工作区与合成文字，不碰真实 %LOCALAPPDATA%，也不联网。
/// </summary>
public sealed class AgentViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 9, 0, 0, TimeSpan.FromHours(8));

    private static AgentViewModel NewVm(
        IAgentWorkspaceStore? store = null,
        Func<string, string?>? openApp = null,
        IAgentModelSettingsStore? settings = null,
        IAgentSecretStore? secrets = null,
        IAgentModelClient? client = null) =>
        new(store ?? new InMemoryAgentWorkspaceStore(), () => Now, openApp, settings, secrets, client);

    private sealed class FakeModelClient : IAgentModelClient
    {
        public List<AgentChatRequest> Requests { get; } = [];

        public AgentChatResult Result { get; set; } = AgentChatResult.Ok("模型回答");

        public bool Throw { get; set; }

        public Task<AgentChatResult> CompleteAsync(
            AgentChatRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (Throw) throw new InvalidOperationException("boom");
            return Task.FromResult(Result);
        }
    }

    private static AgentModelSettings Enabled(string sendContext = "false") =>
        new(true, "https://model.invalid/v1", "demo-model", sendContext == "true", 30);

    // ----------------------------- 初始状态 -----------------------------

    [Fact]
    public void NewWorkspace_StartsWithOneSessionAndAGreeting()
    {
        var vm = NewVm();

        Assert.Single(vm.Sessions);
        Assert.Equal("新会话", vm.ActiveSessionTitle);
        Assert.Single(vm.Turns);
        Assert.False(vm.Turns[0].IsUser);
        Assert.Contains("本机 Agent 工作台", vm.Turns[0].Text);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Equal(0, vm.OpenTaskCount);
        Assert.False(vm.HasSaveError);
    }

    [Fact]
    public void NewWorkspace_PersistsOnce()
    {
        var store = new InMemoryAgentWorkspaceStore();
        _ = NewVm(store);

        Assert.Equal(1, store.SaveCount);
        Assert.Single(store.Load().Workspace.Sessions);
    }

    // ----------------------------- 命令 -----------------------------

    [Fact]
    public void MemoryCommand_AddsMemoryAndTwoTurns()
    {
        var vm = NewVm();

        vm.Input = "/记住 周三下午不排公开课 #安排";
        vm.Send();

        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal("周三下午不排公开课", vm.Memories[0].Content);
        Assert.Equal(3, vm.TurnCount);
        Assert.Equal(string.Empty, vm.Input);
        Assert.Contains("已记住", vm.Turns[^1].Text);
        Assert.Contains("安排", vm.Memories[0].TagLine);
    }

    [Fact]
    public void FirstUserTurn_RenamesTheDefaultSession()
    {
        var vm = NewVm();

        vm.Input = "/记住 周三下午不排公开课";
        vm.Send();

        Assert.NotEqual("新会话", vm.ActiveSessionTitle);
        Assert.Contains("记住", vm.ActiveSessionTitle);
    }

    [Fact]
    public void MemorySearch_FiltersByContentAndTag()
    {
        var vm = NewVm();
        vm.Input = "/记住 周三下午不排公开课 #安排";
        vm.Send();
        vm.Input = "/记住 成绩条导出前核对考试名称 #分晓";
        vm.Send();

        vm.Input = "/记忆 公开课";
        vm.Send();
        Assert.Contains("周三下午不排公开课", vm.Turns[^1].Text);
        Assert.DoesNotContain("成绩条", vm.Turns[^1].Text);

        vm.Input = "/记忆 分晓";
        vm.Send();
        Assert.Contains("成绩条", vm.Turns[^1].Text);
    }

    [Fact]
    public void TaskCommand_AddsListsAndCompletes()
    {
        var vm = NewVm();

        vm.Input = "/任务 打印座位表";
        vm.Send();
        Assert.Equal(1, vm.OpenTaskCount);

        vm.Input = "/任务";
        vm.Send();
        Assert.Contains("打印座位表", vm.Turns[^1].Text);

        vm.Input = "/完成 座位";
        vm.Send();
        Assert.Equal(0, vm.OpenTaskCount);
        Assert.Contains("已完成任务", vm.Turns[^1].Text);
    }

    [Fact]
    public void Summary_ReportsTheActiveSession()
    {
        var vm = NewVm();
        vm.Input = "记住 周三不排公开课";
        vm.Send();

        vm.Input = "/总结";
        vm.Send();

        var text = vm.Turns[^1].Text;
        Assert.Contains("会话：", text);
        Assert.Contains("常驻记忆", text);
        Assert.Contains("未完成任务", text);
    }

    [Fact]
    public void OpenApp_UsesTheHostCallback()
    {
        string? requested = null;
        var vm = NewVm(openApp: key =>
        {
            requested = key;
            return null;
        });

        vm.Input = "/打开 归位";
        vm.Send();

        Assert.Equal("seatgrid", requested);
        Assert.Contains("已打开", vm.Turns[^1].Text);
    }

    [Fact]
    public void OpenApp_UnknownName_ExplainsInsteadOfFailingSilently()
    {
        var vm = NewVm(openApp: _ => null);

        vm.Input = "/打开 不存在的应用";
        vm.Send();

        Assert.Contains("没有找到", vm.Turns[^1].Text);
        Assert.Contains("归位", vm.Turns[^1].Text);
    }

    [Fact]
    public void OpenApp_HostFailure_IsReported()
    {
        var vm = NewVm(openApp: _ => "窗口被占用。");

        vm.Input = "/打开 制式";
        vm.Send();

        Assert.Contains("失败", vm.Turns[^1].Text);
        Assert.Contains("窗口被占用", vm.Turns[^1].Text);
    }

    // ----------------------------- /概况（1.55.0） -----------------------------

    [Fact]
    public void AppSummaryCommand_UsesHostCallback_WritesOneTurn_AndDoesNotSendToModel()
    {
        var asked = new List<string>();
        var client = new FakeModelClient();
        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            modelSettingsStore: new InMemoryAgentModelSettingsStore(),
            secretStore: new InMemoryAgentSecretStore(),
            modelClient: client,
            readAppSummary: key =>
            {
                asked.Add(key);
                return key == "homework"
                    ? new AgentAppSummary("homework", AgentAppSummaryCatalog.AppNameOf("homework"), true,
                        new Dictionary<string, object?>
                        {
                            ["hasBatch"] = true,
                            ["studentCount"] = 40,
                            ["pendingPages"] = 2,
                            ["unmatchedStudents"] = 0,
                            ["incompleteStudents"] = 1,
                            ["missingPages"] = 1,
                        })
                    : null;
            });

        // 模型开着也一样：/概况 永远本机执行。
        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));
        Assert.True(vm.IsModelActive);

        var turnsBefore = vm.Turns.Count;
        vm.Input = "/概况 辑册";
        vm.Send();

        Assert.Equal(turnsBefore + 2, vm.Turns.Count);
        Assert.Empty(client.Requests);
        Assert.Equal(["homework"], asked);
        Assert.Contains("studentCount=40", vm.Turns[^1].Text);
        Assert.Contains("missingPages=1", vm.Turns[^1].Text);
        Assert.Equal(string.Empty, vm.Input);
    }

    [Fact]
    public void AppSummaryCommand_WithoutCallback_ReportsAllNotOpen()
    {
        var vm = NewVm();

        vm.Input = "/概况";
        vm.Send();

        var text = vm.Turns[^1].Text;
        Assert.Contains("各应用当前状态", text);
        Assert.Equal(10, text.Split("未打开").Length - 1);
    }

    [Fact]
    public void AppSummaryCommand_UnknownApp_ListsAvailableApps()
    {
        var vm = NewVm();

        vm.Input = "/概况 不存在的应用";
        vm.Send();

        Assert.Contains("没有找到应用", vm.Turns[^1].Text);
        Assert.Contains("分晓", vm.Turns[^1].Text);
        Assert.Contains("名单库", vm.Turns[^1].Text);
    }

    [Fact]
    public void AppSummaryCommand_NeverLeaksSyntheticNames_EvenIfCallbackReturnsUnsafeCounts()
    {
        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            readAppSummary: _ => new AgentAppSummary("seatgrid", AgentAppSummaryCatalog.AppNameOf("seatgrid"), true,
                new Dictionary<string, object?> { ["studentName"] = "苏晚晴", ["studentCount"] = 3 }));

        vm.Input = "/概况 归位";
        vm.Send();

        Assert.DoesNotContain("苏晚晴", vm.Turns[^1].Text);
    }

    [Fact]
    public void ClearCommand_KeepsMemoriesAndTasks()
    {
        var vm = NewVm();
        vm.Input = "/记住 周三不排公开课";
        vm.Send();
        vm.Input = "/任务 打印座位表";
        vm.Send();

        vm.Input = "/清空";
        vm.Send();

        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal(1, vm.OpenTaskCount);
        Assert.Contains("已清空", vm.Turns[^1].Text);
    }

    // ----------------------------- 会话 -----------------------------

    [Fact]
    public void NewSession_TakesASnapshotOfPinnedMemories()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);

        vm.NewMemoryText = "周三不排公开课";
        vm.NewMemoryPinned = true;
        vm.AddMemory();
        vm.NewMemoryText = "普通备注";
        vm.AddMemory();

        vm.NewSession();

        var session = store.Load().Workspace.ActiveSession!;
        Assert.Single(session.MemorySnapshotIds);
        Assert.Equal(2, vm.SessionCount);
        Assert.Contains("已带入 1 条常驻记忆", vm.Turns[0].Text);
    }

    [Fact]
    public void DeleteSession_KeepsAtLeastOne()
    {
        var vm = NewVm();

        vm.DeleteSession(vm.Sessions[0]);

        Assert.Single(vm.Sessions);
        Assert.True(vm.StatusIsError);
        Assert.Contains("至少保留一个会话", vm.StatusText);
    }

    [Fact]
    public void DeleteSession_RemovesTheRowAndSwitchesActive()
    {
        var vm = NewVm();
        var first = vm.Sessions[0];
        vm.NewSession();
        Assert.Equal(2, vm.SessionCount);

        vm.DeleteSession(vm.Sessions.First(row => row.Id == first.Id));

        Assert.Single(vm.Sessions);
        Assert.Equal(vm.Sessions[0].Id, vm.SelectedSession!.Id);
    }

    [Fact]
    public void RenameActiveSession_UpdatesTitle()
    {
        var vm = NewVm();
        vm.RenameDraft = "期末整理";

        vm.RenameActiveSession();

        Assert.Equal("期末整理", vm.ActiveSessionTitle);
        Assert.Equal(string.Empty, vm.RenameDraft);
    }

    [Fact]
    public void ClearActiveSession_ResetsTurnsButKeepsData()
    {
        var vm = NewVm();
        vm.Input = "/记住 周三不排公开课";
        vm.Send();
        vm.Input = "/任务 打印座位表";
        vm.Send();

        vm.ClearActiveSession();

        Assert.Single(vm.Turns);
        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal(1, vm.OpenTaskCount);
    }

    // ----------------------------- 记忆面板 -----------------------------

    [Fact]
    public void PanelMemory_AddPinEditRemove()
    {
        var vm = NewVm();

        vm.NewMemoryText = "  周三不排公开课  ";
        vm.NewMemoryTagsText = "安排，课表";
        vm.AddMemory();

        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal("周三不排公开课", vm.Memories[0].Content);
        Assert.Equal(["安排", "课表"], vm.Memories[0].TagLine.Split(' ').Select(tag => tag.TrimStart('#')));

        var row = vm.Memories[0];
        vm.TogglePin(row);
        Assert.Equal(1, vm.PinnedCount);
        Assert.True(vm.Memories[0].IsPinned);

        vm.Memories[0].Content = "周三下午不排公开课";
        vm.CommitMemoryEdit(vm.Memories[0]);
        Assert.Equal("周三下午不排公开课", vm.Memories[0].Content);

        vm.RemoveMemory(vm.Memories[0]);
        Assert.Equal(0, vm.MemoryCount);
    }

    [Fact]
    public void PanelMemory_BlankContent_IsRejectedWithoutWriting()
    {
        var vm = NewVm();

        vm.NewMemoryText = "   ";
        vm.AddMemory();

        Assert.Equal(0, vm.MemoryCount);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public void MemorySearch_FiltersThePanel()
    {
        var vm = NewVm();
        vm.NewMemoryText = "周三不排公开课";
        vm.AddMemory();
        vm.NewMemoryText = "成绩条先核对考试名";
        vm.AddMemory();

        vm.MemorySearch = "公开课";

        Assert.Single(vm.Memories);
        Assert.Contains("公开课", vm.Memories[0].Content);

        vm.MemorySearch = string.Empty;
        Assert.Equal(2, vm.Memories.Count);
    }

    // ----------------------------- 任务面板 -----------------------------

    [Fact]
    public void PanelTask_AddToggleRemove()
    {
        var vm = NewVm();

        vm.NewTaskText = "打印座位表";
        vm.AddTask();
        Assert.Equal(1, vm.OpenTaskCount);
        Assert.Equal(string.Empty, vm.NewTaskText);

        vm.ToggleTask(vm.Tasks[0]);
        Assert.Equal(0, vm.OpenTaskCount);
        Assert.True(vm.Tasks[0].IsDone);

        vm.RemoveTask(vm.Tasks[0]);
        Assert.Empty(vm.Tasks);
    }

    [Fact]
    public void PanelTask_BlankTitle_IsRejected()
    {
        var vm = NewVm();

        vm.NewTaskText = " ";
        vm.AddTask();

        Assert.Empty(vm.Tasks);
        Assert.True(vm.StatusIsError);
    }

    // ----------------------------- 持久化 -----------------------------

    [Fact]
    public void Workspace_RoundTripsBetweenViewModels()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var first = NewVm(store);
        first.NewMemoryText = "周三不排公开课";
        first.NewMemoryPinned = true;
        first.AddMemory();
        first.NewTaskText = "打印座位表";
        first.AddTask();
        first.Input = "/记住 期末前按班级归档作业";
        first.Send();

        var second = NewVm(store);

        Assert.Equal(2, second.MemoryCount);
        Assert.Equal(1, second.PinnedCount);
        Assert.Equal(1, second.OpenTaskCount);
        Assert.Equal(3, second.TurnCount);
        Assert.Contains("期末前按班级归档作业", second.Memories.Select(memory => memory.Content));
    }

    [Fact]
    public void SaveFailure_IsReportedInsteadOfSilentlyDropped()
    {
        var store = new InMemoryAgentWorkspaceStore();
        var vm = NewVm(store);
        Assert.False(vm.HasSaveError);

        store.FailNextSave("磁盘已满。");
        vm.NewTaskText = "打印座位表";
        vm.AddTask();

        Assert.True(vm.HasSaveError);
        Assert.Equal("磁盘已满。", vm.SaveError);

        vm.NewTaskText = "再试一次";
        vm.AddTask();
        Assert.False(vm.HasSaveError);
    }

    [Fact]
    public void DescribeState_ReportsWhatTheWalkthroughNeeds()
    {
        var vm = NewVm();
        vm.NewMemoryText = "周三不排公开课";
        vm.NewMemoryPinned = true;
        vm.AddMemory();
        vm.NewTaskText = "打印座位表";
        vm.AddTask();

        var state = vm.DescribeState();

        Assert.Contains("agent-sessions=1", state);
        Assert.Contains("memories=1", state);
        Assert.Contains("pinned=1", state);
        Assert.Contains("tasks=1", state);
        Assert.Contains("open=1", state);
        Assert.Contains("saved=True", state);
    }

    [Fact]
    public void Send_WhenActiveSessionIdIsStale_StillKeepsTheTurn()
    {
        var existing = AgentSession.Create("旧会话", now: Now);
        var store = new InMemoryAgentWorkspaceStore(new AgentWorkspace(
            AgentWorkspace.CurrentSchemaVersion,
            Guid.NewGuid(),
            [existing],
            Array.Empty<AgentMemoryEntry>(),
            Array.Empty<AgentTaskItem>(),
            Now,
            Array.Empty<AgentWorkflow>(),
            null,
            Array.Empty<AgentWorkflowRunRecord>()));

        var vm = NewVm(store);
        vm.Input = "/记住 周三不排公开课";
        vm.Send();

        Assert.Equal(2, vm.SessionCount);
        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal(3, vm.TurnCount);
        Assert.Equal(3, store.Load().Workspace.ActiveSession!.TurnCount);
    }

    [Fact]
    public void QuickCommand_FillsTheInputWithoutSending()
    {
        var vm = NewVm();
        var turns = vm.TurnCount;

        vm.UseQuickCommand(vm.QuickCommands.First(command => command.Label == "记住"));

        Assert.Equal("/记住 ", vm.Input);
        Assert.Equal(turns, vm.TurnCount);
    }

    // ----------------------------- 界面状态 -----------------------------

    [Fact]
    public void MemoryComposer_StaysOpenWhenTheAddIsRejected()
    {
        var vm = NewVm();
        Assert.False(vm.IsMemoryComposerOpen);
        Assert.Equal("新增记忆", vm.MemoryComposerLabel);

        vm.ToggleMemoryComposer();
        Assert.True(vm.IsMemoryComposerOpen);
        Assert.Equal("收起", vm.MemoryComposerLabel);

        vm.NewMemoryText = "   ";
        vm.AddMemory();
        Assert.True(vm.IsMemoryComposerOpen);
        Assert.Equal("   ", vm.NewMemoryText);
        Assert.Equal(0, vm.MemoryCount);

        vm.NewMemoryText = "周三不排公开课";
        vm.AddMemory();
        Assert.False(vm.IsMemoryComposerOpen);
        Assert.Equal(1, vm.MemoryCount);
    }

    [Fact]
    public void MemorySearch_NoMatchIsNotTheSameAsAnEmptyLibrary()
    {
        var vm = NewVm();
        Assert.False(vm.HasAnyMemories);
        Assert.False(vm.ShowMemoryNoMatch);

        vm.NewMemoryText = "周三不排公开课";
        vm.AddMemory();

        vm.MemorySearch = "不存在的词";
        Assert.True(vm.HasAnyMemories);
        Assert.False(vm.HasMemories);
        Assert.True(vm.ShowMemoryNoMatch);
        Assert.True(vm.IsMemorySearchActive);

        vm.ClearMemorySearch();
        Assert.True(vm.HasMemories);
        Assert.False(vm.ShowMemoryNoMatch);
        Assert.False(vm.IsMemorySearchActive);
    }

    [Fact]
    public void Rename_BeginCancelAndBlankRejection()
    {
        var vm = NewVm();
        Assert.False(vm.IsRenamingSession);

        vm.BeginRenameSession();
        Assert.True(vm.IsRenamingSession);
        Assert.Equal(vm.ActiveSessionTitle, vm.RenameDraft);

        vm.CancelRenameSession();
        Assert.False(vm.IsRenamingSession);
        Assert.Equal(string.Empty, vm.RenameDraft);

        vm.BeginRenameSession();
        vm.RenameDraft = "   ";
        vm.RenameActiveSession();
        Assert.True(vm.IsRenamingSession);
        Assert.True(vm.StatusIsError);

        vm.RenameDraft = "期末整理";
        vm.RenameActiveSession();
        Assert.False(vm.IsRenamingSession);
        Assert.Equal("期末整理", vm.ActiveSessionTitle);
    }

    [Fact]
    public void ThreadMetaText_ReportsTurnCountAndLocalParsing()
    {
        var vm = NewVm();
        Assert.Contains("1 条对话", vm.ThreadMetaText);

        vm.Input = "/帮助";
        vm.Send();

        Assert.Contains("3 条对话", vm.ThreadMetaText);
        Assert.Contains("不发起网络请求", vm.ThreadMetaText);
    }

    // ----------------------------- 模型连接 -----------------------------

    [Fact]
    public async Task ModelOff_UnrecognizedInputStaysLocalAndCallsNoClient()
    {
        var client = new FakeModelClient();
        var vm = NewVm(client: client);

        vm.Input = "今天天气怎么样";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
        Assert.False(vm.IsModelActive);
        Assert.Contains("不发起网络请求", vm.Turns[^1].Text);
    }

    [Fact]
    public async Task ModelOn_UnrecognizedInputGoesToTheModel()
    {
        var client = new FakeModelClient { Result = AgentChatResult.Ok("周三下午空着。") };
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out var error));
        Assert.Null(error);
        Assert.True(vm.IsModelActive);
        Assert.Equal("已保存 · 末四位 1234", vm.ApiKeyHint);

        vm.Input = "周三下午有空吗";
        await vm.SendAsync();

        var request = Assert.Single(client.Requests);
        Assert.Equal("https://model.invalid/v1", request.BaseUrl);
        Assert.Equal("demo-model", request.Model);
        Assert.Equal("sk-synthetic-1234", request.ApiKey);
        Assert.Equal("system", request.Messages[0].Role);
        Assert.Equal("user", request.Messages[^1].Role);
        Assert.Equal("周三下午有空吗", request.Messages[^1].Content);
        Assert.DoesNotContain("常驻记忆：", request.Messages[0].Content);
        Assert.DoesNotContain("未完成任务：", request.Messages[0].Content);
        Assert.Equal("周三下午空着。", vm.Turns[^1].Text);
        Assert.Contains("模型", vm.ThreadMetaText);
    }

    [Fact]
    public async Task ModelOn_SendContextAddsPinnedMemoriesAndOpenTasks()
    {
        var client = new FakeModelClient();
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        vm.NewMemoryText = "周三下午不排公开课";
        vm.NewMemoryPinned = true;
        vm.AddMemory();
        vm.NewTaskText = "打印座位表";
        vm.AddTask();

        Assert.True(vm.SaveModelSettings(Enabled(sendContext: "true"), "sk-synthetic-1234", false, out _));

        vm.Input = "帮我看看";
        await vm.SendAsync();

        var system = client.Requests[0].Messages[0].Content;
        Assert.Contains("周三下午不排公开课", system);
        Assert.Contains("打印座位表", system);
    }

    [Fact]
    public async Task ModelOn_LocalCommandsStillStayLocal()
    {
        var client = new FakeModelClient();
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));

        vm.Input = "/记住 周三不排公开课";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
        Assert.Equal(1, vm.MemoryCount);
    }

    [Fact]
    public async Task ModelFailure_IsReportedAsATurnAndInTheStatusBar()
    {
        var client = new FakeModelClient { Result = AgentChatResult.Fail("连不上模型服务，请检查接口地址与网络。") };
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));

        vm.Input = "你好";
        await vm.SendAsync();

        Assert.Contains("连不上模型服务", vm.Turns[^1].Text);
        Assert.True(vm.StatusIsError);

        client.Throw = true;
        vm.Input = "再试一次";
        await vm.SendAsync();

        Assert.Contains("请求模型时出错", vm.Turns[^1].Text);
        Assert.DoesNotContain("boom", vm.Turns[^1].Text);
    }

    [Fact]
    public async Task ModelOnWithoutKey_StaysLocal()
    {
        var client = new FakeModelClient();
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        Assert.True(vm.SaveModelSettings(Enabled(), newApiKey: null, clearKey: false, out _));
        Assert.False(vm.HasApiKey);
        Assert.False(vm.IsModelActive);

        vm.Input = "你好";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
    }

    [Fact]
    public void SaveModelSettings_BlankKeyKeepsTheSavedOne_AndClearRemovesIt()
    {
        var secrets = new InMemoryAgentSecretStore();
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: secrets,
            client: new FakeModelClient());

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));
        Assert.True(vm.SaveModelSettings(Enabled(), newApiKey: null, clearKey: false, out _));
        Assert.True(vm.HasApiKey);
        Assert.Equal("sk-synthetic-1234", secrets.Load());

        Assert.True(vm.SaveModelSettings(Enabled(), newApiKey: null, clearKey: true, out _));
        Assert.False(vm.HasApiKey);
        Assert.False(vm.IsModelActive);
        Assert.Equal("尚未保存密钥", vm.ApiKeyHint);
    }

    [Fact]
    public void SaveModelSettings_FailureIsReportedInsteadOfSilentlyDropped()
    {
        var settings = new InMemoryAgentModelSettingsStore();
        var vm = NewVm(settings: settings, secrets: new InMemoryAgentSecretStore(), client: new FakeModelClient());

        settings.FailNextSave("磁盘已满。");

        Assert.False(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out var error));
        Assert.Equal("磁盘已满。", error);
        Assert.False(vm.IsModelActive);
    }

    [Fact]
    public async Task TestModelConnection_NeedsAddressModelAndKey()
    {
        var client = new FakeModelClient();
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        var missingConfiguration = await vm.TestModelConnectionAsync();
        Assert.False(missingConfiguration.Success);
        Assert.Contains("接口地址", missingConfiguration.Error);
        Assert.Empty(client.Requests);

        Assert.True(vm.SaveModelSettings(Enabled(), newApiKey: null, clearKey: false, out _));
        var missingKey = await vm.TestModelConnectionAsync();
        Assert.False(missingKey.Success);
        Assert.Contains("API Key", missingKey.Error);
        Assert.Empty(client.Requests);

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));
        var ok = await vm.TestModelConnectionAsync();
        Assert.True(ok.Success);
        Assert.Single(client.Requests);
    }

    [Fact]
    public void DescribeState_NeverContainsTheKey()
    {
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: new FakeModelClient());

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));

        var state = vm.DescribeState();
        Assert.DoesNotContain("sk-synthetic", state);
        Assert.Contains("model=True", state);
        Assert.Contains("key=True", state);
        Assert.Contains("sidebar=True", state);
        Assert.Contains("inspector=True", state);
        Assert.Contains("tab=Memories", state);
    }

    // ----------------------------- 布局与右侧工作区标签 -----------------------------

    [Fact]
    public void Panels_StartOpenOnMemories_AndToggleCleanly()
    {
        var vm = NewVm();

        Assert.True(vm.IsSidebarOpen);
        Assert.True(vm.IsInspectorOpen);
        Assert.True(vm.IsMemoryInspectorActive);
        Assert.False(vm.IsTaskInspectorActive);
        Assert.False(vm.IsWorkflowInspectorActive);

        vm.ToggleSidebar();
        Assert.False(vm.IsSidebarOpen);
        vm.ToggleSidebar();
        Assert.True(vm.IsSidebarOpen);

        vm.ToggleInspector();
        Assert.False(vm.IsInspectorOpen);

        vm.SelectInspectorTab(AgentInspectorTab.Tasks);
        Assert.True(vm.IsInspectorOpen);
        Assert.True(vm.IsTaskInspectorActive);
        Assert.False(vm.IsMemoryInspectorActive);
    }

    [Fact]
    public void ContextActions_SwitchToMatchingInspectorTabAndReopenIfCollapsed()
    {
        var vm = NewVm();
        vm.Input = "/流程 新建 备课：记住 公开课规则";
        vm.Send();

        vm.IsInspectorOpen = false;
        vm.ToggleWorkflowPreview(vm.Workflows[0]);
        Assert.True(vm.IsInspectorOpen);
        Assert.True(vm.IsWorkflowInspectorActive);

        vm.IsInspectorOpen = false;
        vm.ToggleMemoryComposer();
        Assert.True(vm.IsInspectorOpen);
        Assert.True(vm.IsMemoryInspectorActive);

        vm.SelectInspectorTab(AgentInspectorTab.Tasks);
        vm.IsInspectorOpen = false;
        vm.MemorySearch = "公开课";
        Assert.True(vm.IsInspectorOpen);
        Assert.True(vm.IsMemoryInspectorActive);
    }

    [Fact]
    public void HomeQuickCommands_AreSixSymmetricalCardsWithDedicatedHelp()
    {
        var vm = NewVm();

        Assert.Equal(6, vm.HomeQuickCommands.Count);
        Assert.Equal("帮助", vm.HelpQuickCommand.Label);
        Assert.Equal(7, vm.QuickCommands.Count);
    }

    [Fact]
    public async Task ModelOn_AllLocalCommandsStayOffline_IncludingNaturalCompleteTask()
    {
        var opened = new List<string>();
        var client = new FakeModelClient();
        var vm = NewVm(
            openApp: id => { opened.Add(id); return null; },
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));

        foreach (var cmd in new[]
        {
            "/帮助",
            "/任务 核对名册",
            "完成任务 核对名册",
            "/记住 周五大扫除",
            "/记忆",
            "/流程 列表",
            "/打开 名单库",
            "/清空",
        })
        {
            vm.Input = cmd;
            await vm.SendAsync();
        }

        Assert.Empty(client.Requests);
        Assert.Equal(["rosters"], opened);
    }

    [Fact]
    public async Task WorkspacePersistenceFailure_RollsBackAllMutationsAndSurfacesError()
    {
        var store = new ControllableWorkspaceStore();
        var vm = NewVm(store);

        // 先建立一条记忆、一条任务、一个额外会话，用于后续测试修改/删除回滚。
        vm.Input = "/记住 原始记忆";
        await vm.SendAsync();
        vm.NewTaskText = "原始任务";
        vm.AddTask();
        vm.NewSession();
        var extraSession = vm.Sessions[0];
        var originalSessionCount = vm.Sessions.Count;

        store.FailMessage = "磁盘写入被拒绝。";

        vm.NewMemoryText = "不该落盘的记忆";
        vm.AddMemory();
        Assert.Equal(1, vm.MemoryCount);
        Assert.True(vm.HasSaveError);

        var mem = vm.Memories[0];
        var pinnedBefore = mem.IsPinned;
        vm.TogglePin(mem);
        Assert.Equal(pinnedBefore, vm.Memories[0].IsPinned);

        mem.Content = "不该改掉的内容";
        vm.CommitMemoryEdit(mem);
        Assert.Equal("原始记忆", vm.Memories[0].Content);

        vm.RemoveMemory(mem);
        Assert.Equal(1, vm.MemoryCount);

        vm.NewTaskText = "不该落盘的任务";
        vm.AddTask();
        Assert.Equal(1, vm.OpenTaskCount);

        var task = vm.Tasks[0];
        vm.ToggleTask(task);
        Assert.Equal(1, vm.OpenTaskCount);

        vm.RemoveTask(task);
        Assert.Equal(1, vm.OpenTaskCount);

        var titleBefore = vm.ActiveSessionTitle;
        vm.BeginRenameSession();
        vm.RenameDraft = "不该生效的标题";
        vm.RenameActiveSession();
        Assert.Equal(titleBefore, vm.ActiveSessionTitle);

        vm.DeleteSession(extraSession);
        Assert.Equal(originalSessionCount, vm.Sessions.Count);

        vm.ArchiveSession(extraSession);
        Assert.Equal(originalSessionCount, vm.Sessions.Count);

        var turnsBefore = vm.Turns.Count;
        vm.ClearActiveSession();
        Assert.Equal(turnsBefore, vm.Turns.Count);
    }

    [Fact]
    public async Task ClearActiveSession_ClearsMemorySnapshot_AndUpdatesSnapshotSummary()
    {
        var client = new FakeModelClient { Result = AgentChatResult.Ok("已参考常驻记忆回答。") };
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: client);
        Assert.True(vm.SaveModelSettings(Enabled(sendContext: "true"), "sk-synthetic-1234", false, out _));

        vm.NewMemoryText = "周四下午班会";
        vm.NewMemoryPinned = true;
        vm.AddMemory();
        vm.NewSession();
        Assert.Contains("1 条常驻记忆", vm.ActiveSessionSnapshotSummary);

        vm.NewMemoryText = "周五教研总结";
        vm.NewMemoryPinned = true;
        vm.AddMemory();

        vm.Input = "周四有什么安排";
        await vm.SendAsync();
        Assert.Contains("1 条常驻记忆", vm.ActiveSessionSnapshotSummary);

        vm.ClearActiveSession();
        Assert.Contains("2 条常驻记忆", vm.ActiveSessionSnapshotSummary);

        while (vm.Memories.Count > 0)
            vm.RemoveMemory(vm.Memories[0]);
        vm.ClearActiveSession();
        Assert.Equal(string.Empty, vm.ActiveSessionSnapshotSummary);
    }

    [Fact]
    public async Task ConnectionBadgeText_WorkflowButtonLabel_AndSettingsDraftDirtyState()
    {
        var opened = new List<string>();
        var vm = NewVm(
            openApp: id => { opened.Add(id); return null; },
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: new FakeModelClient());

        Assert.Contains("LOCAL ONLY", vm.ConnectionBadgeText);
        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));
        Assert.DoesNotContain("LOCAL ONLY", vm.ConnectionBadgeText);
        Assert.Contains("demo-model", vm.ConnectionBadgeText);

        vm.Input = "/流程 新建 记一条规则：记住 周一交计划";
        await vm.SendAsync();
        vm.RunWorkflow("记一条规则");
        Assert.True(vm.CanUndoWorkflow);

        vm.Input = "/流程 新建 一键开名单库：打开 名单库";
        await vm.SendAsync();
        vm.RunWorkflow("一键开名单库");
        Assert.Equal(["rosters"], opened);
        Assert.StartsWith("【按钮运行流程", vm.Turns[^1].Text);
        // 仅含「打开应用」时不应破坏先前的撤销记录
        Assert.True(vm.CanUndoWorkflow);

        var draft = new AgentSettingsDraft(vm);
        Assert.False(draft.IsDirty);
        draft.Enabled = !draft.Enabled;
        Assert.True(draft.IsDirty);
        draft.MarkClean();
        Assert.False(draft.IsDirty);
    }

    [Fact]
    public void ComposerModeHintText_MatchesCtrlEnterShortcut_AndQuickCommandExamplesFollowModelState()
    {
        var vm = NewVm(
            settings: new InMemoryAgentModelSettingsStore(),
            secrets: new InMemoryAgentSecretStore(),
            client: new FakeModelClient());

        Assert.Contains("Ctrl+Enter 发送 / Enter 换行", vm.ComposerModeHintText);
        Assert.Equal("记住 周三下午不排公开课", vm.HomeQuickCommands[0].DisplayExample);

        Assert.True(vm.SaveModelSettings(Enabled(), "sk-synthetic-1234", false, out _));

        Assert.Contains("Ctrl+Enter 发送 / Enter 换行", vm.ComposerModeHintText);
        Assert.Equal("让 AI 提取标签并生成写入建议", vm.HomeQuickCommands[0].DisplayExample);
    }

    [Fact]
    public void SessionSearch_TracksNoMatchAndFilteredArchivedVisibility()
    {
        var vm = NewVm();
        vm.Input = "/记住 物理实验分组";
        vm.Send();
        vm.ArchiveSession(vm.Sessions[0]);

        Assert.True(vm.HasArchivedSessions);
        Assert.True(vm.ShowArchivedSection);
        Assert.False(vm.ShowSessionNoMatch);

        vm.SessionSearch = "完全不存在的关键字XYZ";
        Assert.Empty(vm.Sessions);
        Assert.Empty(vm.ArchivedSessions);
        Assert.True(vm.ShowSessionNoMatch);
        Assert.False(vm.ShowArchivedSection);

        vm.ClearSessionSearch();
        Assert.False(vm.ShowSessionNoMatch);
        Assert.True(vm.ShowArchivedSection);
    }

    [Fact]
    public void SessionTransitions_CancelActiveRenameDraft()
    {
        var vm = NewVm();
        vm.Input = "/记住 一";
        vm.Send();
        var first = vm.Sessions[0];
        vm.NewSession();
        vm.Input = "/记住 二";
        vm.Send();

        vm.BeginRenameSession();
        vm.RenameDraft = "未提交标题";
        Assert.True(vm.IsRenamingSession);

        vm.SelectSession(vm.Sessions.First(s => s.Id == first.Id));
        Assert.False(vm.IsRenamingSession);
        Assert.Equal(string.Empty, vm.RenameDraft);

        vm.BeginRenameSession();
        vm.RenameDraft = "另一个草稿";
        vm.ClearActiveSession();
        Assert.False(vm.IsRenamingSession);
        Assert.Equal(string.Empty, vm.RenameDraft);

        vm.BeginRenameSession();
        vm.RenameDraft = "草稿三";
        vm.NewSession();
        Assert.False(vm.IsRenamingSession);
        Assert.Equal(string.Empty, vm.RenameDraft);
    }

    [Fact]
    public void RevertMemoryEdit_RestoresPersistedContent_AndAddMemoryDeduplicatesTags()
    {
        var vm = NewVm();
        vm.NewMemoryText = "周五收齐周记 #班务 #教研";
        vm.NewMemoryTagsText = "班务, 检查";
        vm.AddMemory();

        var row = Assert.Single(vm.Memories);
        Assert.Equal(["班务", "教研", "检查"], row.Tags);

        row.Content = "误改的内容";
        vm.RevertMemoryEdit(row);
        Assert.Equal("周五收齐周记", row.Content);
    }

    private sealed class ControllableWorkspaceStore : IAgentWorkspaceStore
    {
        private AgentWorkspace _saved = AgentWorkspace.Empty;

        public string? FailMessage { get; set; }

        public string? LastError { get; private set; }

        public string RootDirectory => Path.GetTempPath();

        public AgentWorkspaceLoadResult Load() => new(_saved, null);

        public bool Save(AgentWorkspace workspace)
        {
            if (FailMessage is not null)
            {
                LastError = FailMessage;
                return false;
            }
            LastError = null;
            _saved = workspace;
            return true;
        }
    }
}
