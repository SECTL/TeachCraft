using TeachCraft.App.Agent;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 会话归档/恢复/筛选、AI 模型+工具调用闭环、流式输出立即落位与取消生成的回归测试。
/// 全部使用内存双端或临时目录，绝不碰本机 %LOCALAPPDATA%，也不联网。
/// </summary>
public sealed class AgentStreamingToolsArchiveTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 20, 30, 0, TimeSpan.FromHours(8));

    private sealed class ScriptedStreamingClient : IAgentModelClient
    {
        private readonly Queue<Func<AgentChatRequest, Action<AgentStreamDelta>?, CancellationToken, Task<AgentChatResult>>> _steps = new();

        public List<AgentChatRequest> Requests { get; } = [];

        public void Enqueue(Func<AgentChatRequest, Action<AgentStreamDelta>?, CancellationToken, Task<AgentChatResult>> step)
            => _steps.Enqueue(step);

        public Task<AgentChatResult> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default)
            => StreamCompleteAsync(request, null, cancellationToken);

        public Task<AgentChatResult> StreamCompleteAsync(
            AgentChatRequest request,
            Action<AgentStreamDelta>? onDelta = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (_steps.Count == 0)
                return Task.FromResult(AgentChatResult.Ok("默认回执"));
            return _steps.Dequeue()(request, onDelta, cancellationToken);
        }
    }

    private static AgentViewModel CreateWithModelEnabled(
        IAgentModelClient client,
        IAgentWorkspaceStore? store = null,
        Func<string, string?>? openApp = null)
    {
        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat", "deepseek-coder"], "deepseek-chat", "deepseek-coder", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = true,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-synthetic-stream-001");

        return new AgentViewModel(
            store ?? new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-synthetic-stream-001"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets);
    }

    [Fact]
    public void ArchiveAndUnarchiveSession_PersistsAndCreatesFreshSessionWhenArchivingLastActive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "teachcraft-arch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new FileAgentWorkspaceStore(dir);
            var vm = new AgentViewModel(store, () => Now);

            vm.Input = "/记住 期末前收齐物理实验报告";
            vm.Send();
            Assert.Single(vm.Sessions);
            var firstId = vm.Sessions[0].Id;

            // 归档唯一活跃会话时，应移动到已归档列表，并自动补一条空白新会话保证随时可用。
            vm.ArchiveSession(vm.Sessions[0]);

            Assert.Single(vm.Sessions);
            Assert.NotEqual(firstId, vm.Sessions[0].Id);
            Assert.Single(vm.ArchivedSessions);
            Assert.Equal(firstId, vm.ArchivedSessions[0].Id);
            Assert.True(vm.HasArchivedSessions);
            Assert.True(vm.IsArchivedListExpanded);

            // 重载文件应原样保持归档态。
            var reloaded = new AgentViewModel(new FileAgentWorkspaceStore(dir), () => Now);
            Assert.Single(reloaded.Sessions);
            Assert.Single(reloaded.ArchivedSessions);
            Assert.Equal(firstId, reloaded.ArchivedSessions[0].Id);

            // 已归档会话即使只剩 1 条活跃会话也可以直接删除，或者恢复。
            reloaded.UnarchiveSession(reloaded.ArchivedSessions[0]);
            Assert.Equal(2, reloaded.Sessions.Count);
            Assert.Empty(reloaded.ArchivedSessions);
            Assert.Equal(firstId, reloaded.SelectedSession!.Id);

            reloaded.ArchiveSession(reloaded.Sessions.First(s => s.Id == firstId));
            Assert.Single(reloaded.ArchivedSessions);
            reloaded.DeleteSession(reloaded.ArchivedSessions[0]);
            Assert.Empty(reloaded.ArchivedSessions);
            Assert.Single(reloaded.Sessions);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SessionSearch_FiltersBothActiveAndArchivedSessions()
    {
        var vm = new AgentViewModel(new InMemoryAgentWorkspaceStore(), () => Now);
        vm.Input = "/记住 八年级月考安排";
        vm.Send();
        var archivedRow = vm.Sessions[0];
        vm.ArchiveSession(archivedRow);

        vm.Input = "/任务 打印九年级座位表";
        vm.Send();

        vm.SessionSearch = "座位表";
        Assert.Single(vm.Sessions);
        Assert.Empty(vm.ArchivedSessions);

        vm.SessionSearch = "月考";
        Assert.Empty(vm.Sessions);
        Assert.Single(vm.ArchivedSessions);

        vm.ClearSessionSearch();
        Assert.Single(vm.Sessions);
        Assert.Single(vm.ArchivedSessions);
    }

    [Fact]
    public async Task UseQuickCommand_WhenModelActive_UsesAiPrompts_WhileSlashCommandsRemainOffline()
    {
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, onDelta, _) =>
        {
            onDelta?.Invoke(new AgentStreamDelta(TextDelta: "已根据记忆整理摘要。"));
            return Task.FromResult(AgentChatResult.Ok("已根据记忆整理摘要。"));
        });

        var vm = CreateWithModelEnabled(client);

        // 快捷按钮「总结」在模型启用时切为 AI 提示词，发送后会携带工作区工具调用模型。
        var summarizeCmd = vm.QuickCommands.First(c => c.Label == "总结");
        vm.UseQuickCommand(summarizeCmd);
        Assert.False(vm.Input.StartsWith('/'));

        await vm.SendAsync();
        Assert.Single(client.Requests);
        Assert.NotNull(client.Requests[0].Tools);
        Assert.True(client.Requests[0].Tools!.Count >= 8);
        Assert.Contains("已根据记忆整理摘要", vm.Turns[^1].Text);

        // 显式 /记住 命令依然保持零网络请求纯本机执行。
        vm.Input = "/记住 仅限本地命令";
        await vm.SendAsync();
        Assert.Single(client.Requests);
        Assert.Equal(1, vm.MemoryCount);
    }

    [Fact]
    public async Task StreamingAndToolCalls_ExecutesRememberAndTaskTools_AndPersistsStepDetails()
    {
        var dir = Path.Combine(Path.GetTempPath(), "teachcraft-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var client = new ScriptedStreamingClient();
            client.Enqueue((_, onDelta, _) =>
            {
                onDelta?.Invoke(new AgentStreamDelta(ReasoningDelta: "需要写入一条常驻记忆并新建一项任务。"));
                return Task.FromResult(AgentChatResult.Ok(
                    null,
                    [
                        new AgentToolCall("call_mem", "remember", """{"content":"周四教研会带上考务袋","tags":["教研"],"pinned":true}"""),
                        new AgentToolCall("call_task", "add_task", """{"titles":["准备考务袋","打印签到表"]}"""),
                    ],
                    "需要写入一条常驻记忆并新建一项任务。"));
            });
            client.Enqueue((req, onDelta, _) =>
            {
                // 第二轮消息应携带刚才两个 tool 回执
                Assert.Contains(req.Messages, m => m.Role == "tool" && m.Name == "remember");
                Assert.Contains(req.Messages, m => m.Role == "tool" && m.Name == "add_task");
                onDelta?.Invoke(new AgentStreamDelta(TextDelta: "已帮你记下周四教研会要求，并新建了 2 项任务。"));
                return Task.FromResult(AgentChatResult.Ok("已帮你记下周四教研会要求，并新建了 2 项任务。"));
            });

            var store = new FileAgentWorkspaceStore(dir);
            var vm = CreateWithModelEnabled(client, store);
            vm.Input = "请帮我记住周四教研会带上考务袋，并新建准备考务袋和打印签到表两个任务";

            await vm.SendAsync();

            Assert.Equal(2, client.Requests.Count);
            // 两阶段确认：未点击确认前，绝不提前写入记忆或任务库。
            Assert.Equal(0, vm.MemoryCount);
            Assert.Equal(0, vm.PinnedCount);
            Assert.Equal(0, vm.OpenTaskCount);
            Assert.False(vm.IsBusy);

            var lastTurn = vm.Turns[^1];
            Assert.False(lastTurn.IsRunning);
            Assert.Equal("deepseek-chat", lastTurn.ModelName);
            Assert.True(lastTurn.HasThinkingSteps);
            Assert.Equal(3, lastTurn.ThinkingSteps.Count); // 1 思考 + 2 工具
            Assert.Equal(2, lastTurn.PendingActions.Count);
            Assert.True(lastTurn.HasPendingActions);

            vm.ConfirmAllPendingActions(lastTurn);
            Assert.Equal(1, vm.MemoryCount);
            Assert.Equal(1, vm.PinnedCount);
            Assert.Equal(2, vm.OpenTaskCount);
            Assert.False(lastTurn.HasUnresolvedPendingActions);
            Assert.True(lastTurn.HasPendingActions);
            Assert.Equal(2, lastTurn.Actions.Count);
            Assert.Contains("已帮你记下周四教研会要求", lastTurn.Text);

            // 重载持久化工作区后，思考/工具详情、已确认待办卡与徽章应完整留存。
            var reloaded = new FileAgentWorkspaceStore(dir);
            var reloadedVm = new AgentViewModel(reloaded, () => Now);
            Assert.Equal(1, reloadedVm.MemoryCount);
            Assert.Equal(2, reloadedVm.OpenTaskCount);
            var reloadedAssistant = reloadedVm.Turns[^1];
            Assert.Equal(3, reloadedAssistant.ThinkingSteps.Count);
            Assert.Equal(2, reloadedAssistant.PendingActions.Count);
            Assert.All(reloadedAssistant.PendingActions, p => Assert.False(p.IsPending));
            Assert.Equal(2, reloadedAssistant.Actions.Count);
            Assert.Equal("deepseek-chat", reloadedAssistant.ModelName);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Streaming_UpdatesUiTurnsImmediatelyBeforeResponseFinishes_AndSupportsCancel()
    {
        var enteredStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new ScriptedStreamingClient();
        client.Enqueue(async (_, onDelta, ct) =>
        {
            onDelta?.Invoke(new AgentStreamDelta(TextDelta: "正在分段输出第一部分"));
            enteredStream.TrySetResult();
            await releaseStream.Task.WaitAsync(ct);
            return AgentChatResult.Ok("正在分段输出第一部分，已全部完成。");
        });

        var vm = CreateWithModelEnabled(client);
        vm.Input = "请帮我写一份班会发言提纲";
        var sendTask = vm.SendAsync();

        await enteredStream.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 模型还没返回完时，用户气泡与流式占位气泡必须已经出现，绝不卡死在空界面！
        Assert.True(vm.IsBusy);
        Assert.False(vm.IsHomeEmpty);
        Assert.Equal(3, vm.Turns.Count); // 问候 + 用户 + 流式中助手
        Assert.Equal("请帮我写一份班会发言提纲", vm.Turns[1].Text);
        var streamingTurn = vm.Turns[2];
        Assert.True(streamingTurn.IsRunning);
        Assert.Equal("正在分段输出第一部分", streamingTurn.StreamingAnswerText);
        Assert.True(streamingTurn.ShowStreamingAnswer);

        // 支持中途取消并保留已生成的流式文本。
        vm.CancelGeneration();
        await sendTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(vm.IsBusy);
        Assert.False(streamingTurn.IsRunning);
        Assert.Contains("正在分段输出第一部分", streamingTurn.Text);
        Assert.Contains("已停止生成", streamingTurn.Text);
    }

    [Fact]
    public async Task DirectReplyWithoutToolsOrReasoning_RetainsInspectableStepRecordAndToggleAll()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TeachCraft_DirectStep_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var client = new ScriptedStreamingClient();
            client.Enqueue((_, onDelta, _) =>
            {
                onDelta?.Invoke(new AgentStreamDelta(TextDelta: "### 建议\n\n- **第一步**：核对课表"));
                return Task.FromResult(AgentChatResult.Ok("### 建议\n\n- **第一步**：核对课表"));
            });

            var store = new FileAgentWorkspaceStore(dir);
            var vm = CreateWithModelEnabled(client, store);
            vm.Input = "你好";
            await vm.SendAsync();

            var replyTurn = vm.Turns[^1];
            Assert.False(replyTurn.IsRunning);
            Assert.Equal("### 建议\n\n- **第一步**：核对课表", replyTurn.DisplayText);
            Assert.True(replyTurn.HasDisplayText);

            // 即便模型直接回答、未输出 reasoning_content 也未调用工具，仍必须保留可点击展开的工作步骤记录
            Assert.True(replyTurn.HasThinkingSteps);
            Assert.True(replyTurn.HasThinking);
            var step = Assert.Single(replyTurn.ThinkingSteps);
            Assert.True(step.IsModelPass);
            Assert.True(step.IsProcessTextStep);
            Assert.True(step.HasExpandableDetails);
            Assert.True(step.HasIoDetails);
            Assert.False(replyTurn.IsThinkingExpanded);

            // 点击「全部展开」与单独展开 / 收起都能交互生效
            Assert.Equal("全部展开", replyTurn.ExpandAllStepsLabel);
            replyTurn.ToggleAllStepsExpanded();
            Assert.True(replyTurn.IsThinkingExpanded);
            Assert.True(step.IsStepExpanded);
            Assert.Equal("全部收起", replyTurn.ExpandAllStepsLabel);

            replyTurn.ToggleAllStepsExpanded();
            Assert.False(step.IsStepExpanded);
            Assert.Equal("全部展开", replyTurn.ExpandAllStepsLabel);

            step.ToggleDetails();
            Assert.True(step.IsStepExpanded);

            // 重载持久化工作区后仍可打开工作过程
            var reloaded = new AgentViewModel(new FileAgentWorkspaceStore(dir), () => Now);
            var reloadedReply = reloaded.Turns[^1];
            Assert.True(reloadedReply.HasThinkingSteps);
            var reloadedStep = Assert.Single(reloadedReply.ThinkingSteps);
            Assert.True(reloadedStep.HasExpandableDetails);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task StreamingTurn_ExposesLiveMarkdownInDisplayTextBeforeCompletion()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new ScriptedStreamingClient();
        client.Enqueue(async (_, onDelta, ct) =>
        {
            onDelta?.Invoke(new AgentStreamDelta(TextDelta: "- **周三教研会**：准备"));
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return AgentChatResult.Ok("- **周三教研会**：准备完毕。");
        });

        var vm = CreateWithModelEnabled(client);
        vm.Input = "列出教研会重点";
        var task = vm.SendAsync();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var streamingTurn = vm.Turns[^1];
        Assert.True(streamingTurn.IsRunning);
        Assert.True(streamingTurn.HasDisplayText);
        Assert.Equal("- **周三教研会**：准备", streamingTurn.DisplayText);

        var parsedLive = Homework.App.Agent.MarkdownParser.Parse(streamingTurn.DisplayText);
        Assert.Contains(parsedLive, b => b is Homework.App.Agent.MarkdownListBlock);

        release.TrySetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(streamingTurn.IsRunning);
        Assert.Equal("- **周三教研会**：准备完毕。", streamingTurn.DisplayText);
    }

    [Fact]
    public async Task SendContextFalse_OmitsReadTools_BlocksForcedCalls_AndSanitizesOverview()
    {
        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat"], "deepseek-chat", "", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = false,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-synthetic-nocontext");

        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [
                new AgentToolCall("call_mem_read", "list_memories", "{}"),
                new AgentToolCall("call_task_read", "list_tasks", "{}"),
                new AgentToolCall("call_overview", "get_workspace_overview", "{}"),
            ])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已收到受限总览。")));

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-synthetic-nocontext"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets);

        vm.NewMemoryText = "私密学生谈话记录_不可外发";
        vm.NewMemoryPinned = true;
        vm.AddMemory();
        vm.NewTaskText = "私密家访待办_不可外发";
        vm.AddTask();

        vm.Input = "查看当前工作区状态";
        await vm.SendAsync();

        Assert.Equal(2, client.Requests.Count);
        var offeredTools = client.Requests[0].Tools!.Select(t => t.Name).ToList();
        Assert.DoesNotContain("list_memories", offeredTools);
        Assert.DoesNotContain("list_tasks", offeredTools);
        Assert.Contains("get_workspace_overview", offeredTools);

        var secondMsgs = client.Requests[1].Messages;
        var memToolReply = secondMsgs.Single(m => m.Role == "tool" && m.ToolCallId == "call_mem_read").Content;
        var taskToolReply = secondMsgs.Single(m => m.Role == "tool" && m.ToolCallId == "call_task_read").Content;
        var overviewReply = secondMsgs.Single(m => m.Role == "tool" && m.ToolCallId == "call_overview").Content;

        Assert.Contains("\"success\":false", memToolReply);
        Assert.Contains("\"success\":false", taskToolReply);
        Assert.DoesNotContain("私密学生谈话记录_不可外发", overviewReply);
        Assert.DoesNotContain("私密家访待办_不可外发", overviewReply);
        Assert.All(secondMsgs, m =>
        {
            if (m.Role is "system" or "tool")
            {
                Assert.DoesNotContain("私密学生谈话记录_不可外发", m.Content);
                Assert.DoesNotContain("私密家访待办_不可外发", m.Content);
            }
        });
    }

    [Fact]
    public async Task PendingToolActions_StageFirst_WarnOverwrite_RejectOpenApp_AndSupportUndo()
    {
        var openedApps = new List<string>();
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [
                new AgentToolCall("c_wf", "create_workflow_draft", """{"name":"每日晨检","steps":["新建任务 发晨检"]}"""),
                new AgentToolCall("c_mem", "remember", """{"content":"周二教研提前到 14:00"}"""),
                new AgentToolCall("c_app", "open_app", """{"appName":"名单库"}"""),
            ])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已准备好 3 项操作等待确认。")));

        var vm = CreateWithModelEnabled(client, openApp: id =>
        {
            openedApps.Add(id);
            return null;
        });

        // 预先创建一个同名流程，触发覆盖提示。
        vm.Input = "/流程 新建 每日晨检：记住 原先内容";
        await vm.SendAsync();
        Assert.Single(vm.Workflows);

        vm.Input = "更新晨检流程、记录时间并打开名单库";
        await vm.SendAsync();

        var turn = vm.Turns[^1];
        Assert.Equal(3, turn.PendingActions.Count);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Empty(openedApps);
        Assert.Contains("原先内容", vm.Workflows[0].PreviewLines[0].Display);

        var wfPending = turn.PendingActions.Single(p => p.ToolName == "create_workflow_draft");
        Assert.True(wfPending.WillOverwrite);
        Assert.True(wfPending.HasRiskNote);
        Assert.Contains("覆盖", wfPending.RiskNote);

        var appPending = turn.PendingActions.Single(p => p.ToolName == "open_app");
        vm.RejectPendingAction(appPending);
        Assert.True(appPending.IsRejected);
        Assert.Empty(openedApps);

        vm.ConfirmAllPendingActions(turn);
        Assert.Equal(1, vm.MemoryCount);
        Assert.Empty(openedApps); // 已拒绝的操作绝不执行
        Assert.Single(vm.Workflows);

        Assert.True(vm.CanUndoLastToolAction);
        vm.UndoLastToolAction();
        Assert.Equal(0, vm.MemoryCount);
    }

    [Fact]
    public async Task RunSubagentBatchTool_FailClosedWhenRejected_AndWrapsApprovedInputsAsUntrustedData()
    {
        var prompts = new List<string>();
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [new AgentToolCall("c_sub1", "run_subagent_batch", """{"instruction":"总结","items":["条目一","条目二"]}""")] )));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已停止子代理并发。")));

        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat", "deepseek-coder"], "deepseek-chat", "deepseek-coder", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = true,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-sub-001");

        var denyVm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-sub-001"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets,
            confirmToolAsync: req =>
            {
                prompts.Add($"{req.Title}:{req.Message}");
                return Task.FromResult(false);
            });

        denyVm.Input = "批量处理条目";
        await denyVm.SendAsync();

        Assert.Single(prompts);
        Assert.Equal(2, client.Requests.Count); // 主模型两轮，零子代理外发请求

        // 批准时：验证子代理条目输入包裹在 <untrusted_data 中，且累计超过单回合 24 项上限时拦截超限批次
        var batch1Items = string.Join(",", Enumerable.Range(1, 12).Select(i => $"\"条目{i}\""));
        var batch2Items = string.Join(",", Enumerable.Range(13, 12).Select(i => $"\"条目{i}\""));
        var allowClient = new ScriptedStreamingClient();
        allowClient.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [
                new AgentToolCall("c_b1", "run_subagent_batch", $$"""{"instruction":"总结","items":[{{batch1Items}}]}"""),
                new AgentToolCall("c_b2", "run_subagent_batch", $$"""{"instruction":"总结","items":[{{batch2Items}}]}"""),
                new AgentToolCall("c_over", "run_subagent_batch", """{"instruction":"超限","items":["额外项"]}"""),
            ])));
        for (var i = 0; i < 24; i++)
        {
            var idx = i + 1;
            allowClient.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok($"子代理结果{idx}")));
        }
        allowClient.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("批量汇总完毕。")));

        var allowVm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-sub-001"),
            allowClient,
            new InMemoryAgentModelHubStore(hub),
            secrets,
            confirmToolAsync: _ => Task.FromResult(true));

        allowVm.Input = "请用子代理并发总结";
        await allowVm.SendAsync();

        // 24 个子代理请求里每个用户条目都应包裹在 <untrusted_data> 标签里
        var subagentRequests = allowClient.Requests.Skip(1).Take(24).ToList();
        Assert.Equal(24, subagentRequests.Count);
        Assert.All(subagentRequests, req => Assert.Contains("<untrusted_data", req.Messages[1].Content));

        var finalReq = allowClient.Requests[^1];
        var overToolMsg = finalReq.Messages.Single(m => m.Role == "tool" && m.ToolCallId == "c_over").Content;
        Assert.Contains("配额", overToolMsg);
    }

    [Fact]
    public async Task ClearingOrDeletingSessionMidStream_DoesNotResurrectCancelledTurns()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ScriptedStreamingClient();
        client.Enqueue(async (_, onDelta, ct) =>
        {
            onDelta?.Invoke(new AgentStreamDelta(TextDelta: "半截内容"));
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return AgentChatResult.Ok("不会到达");
        });

        var vm = CreateWithModelEnabled(client);
        vm.Input = "请帮我写一份教学总结";
        var task = vm.SendAsync();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsBusy);

        // 流式进行中清空会话：完成后绝不能把被取消的提问/停止提示回写进刚清空的会话。
        vm.ClearActiveSession();
        await task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(vm.IsBusy);
        Assert.Single(vm.Turns);
        Assert.DoesNotContain(vm.Turns, t => t.Text.Contains("教学总结") || t.Text.Contains("已停止生成"));

        // 同样验证：流式进行中删除当前会话，绝不能复活已删会话或污染其他会话。
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Enqueue(async (_, onDelta, ct) =>
        {
            onDelta?.Invoke(new AgentStreamDelta(TextDelta: "将删会话半截"));
            entered2.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return AgentChatResult.Ok("不会到达");
        });

        vm.NewSession();
        var doomedSession = vm.Sessions.First(s => s.IsActive);
        vm.Input = "这个会话马上会被删掉";
        var task2 = vm.SendAsync();

        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.DeleteSession(doomedSession);
        await task2.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.DoesNotContain(vm.Sessions, s => s.Id == doomedSession.Id);
        Assert.DoesNotContain(vm.Turns, t => t.Text.Contains("这个会话马上会被删掉"));
    }

    [Fact]
    public async Task ConfirmAllPendingActions_UndoesEntireBatchAtomicallyInOneStep()
    {
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [
                new AgentToolCall("c_wf", "create_workflow_draft", """{"name":"周总结","steps":["新建任务 汇总材料"]}"""),
                new AgentToolCall("c_mem", "remember", """{"content":"周五下午交教案"}"""),
                new AgentToolCall("c_task", "add_task", """{"titles":["整理教案","提交总结"]}"""),
            ])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已生成 3 项待确认建议。")));

        var vm = CreateWithModelEnabled(client);
        vm.Input = "/流程 新建 周总结：记住 旧内容";
        await vm.SendAsync();
        Assert.Contains("旧内容", vm.Workflows[0].PreviewLines[0].Display);

        vm.Input = "请帮我更新周总结并记下任务";
        await vm.SendAsync();

        var turn = vm.Turns[^1];
        vm.ConfirmAllPendingActions(turn);
        Assert.Equal(1, vm.MemoryCount);
        Assert.Equal(2, vm.OpenTaskCount);
        Assert.Contains("汇总材料", vm.Workflows[0].PreviewLines[0].Display);

        // 点一次「撤回」应把同一批确认的记忆、任务和流程覆盖一次性全部还原。
        Assert.True(vm.CanUndoLastToolAction);
        Assert.True(vm.UndoLastToolAction());
        Assert.Equal(0, vm.MemoryCount);
        Assert.Equal(0, vm.OpenTaskCount);
        Assert.Contains("旧内容", vm.Workflows[0].PreviewLines[0].Display);
        Assert.False(vm.CanUndoLastToolAction);
    }

    // ----------------------------- read_app_summary（1.55.0） -----------------------------

    private static AgentViewModel CreateWithShareAppSummaries(
        IAgentModelClient client,
        bool shareAppSummaries,
        Func<string, AgentAppSummary?>? readAppSummary = null)
    {
        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat"], "deepseek-chat", "", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = true,
            ShareAppSummaries = shareAppSummaries,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-synthetic-summary-001");

        return new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-synthetic-summary-001"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets,
            readAppSummary: readAppSummary);
    }

    private static AgentAppSummary HomeworkSummary(int studentCount) => new(
        "homework",
        AgentAppSummaryCatalog.AppNameOf("homework"),
        true,
        new Dictionary<string, object?>
        {
            ["hasBatch"] = true,
            ["studentCount"] = studentCount,
            ["pendingPages"] = 2,
            ["unmatchedStudents"] = 0,
            ["incompleteStudents"] = 1,
            ["missingPages"] = 1,
        });

    [Fact]
    public async Task ShareAppSummariesFalse_OmitsTool_AndBlocksForcedCall()
    {
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [new AgentToolCall("call_summary", "read_app_summary", "{}")])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已收到受限答复。")));

        var vm = CreateWithShareAppSummaries(client, shareAppSummaries: false, readAppSummary: key =>
            key == "homework" ? HomeworkSummary(40) : null);

        vm.Input = "请帮我分析一下这个班的情况";
        await vm.SendAsync();

        Assert.Equal(2, client.Requests.Count);
        var offeredTools = client.Requests[0].Tools!.Select(t => t.Name).ToList();
        Assert.DoesNotContain("read_app_summary", offeredTools);
        Assert.Contains("get_workspace_overview", offeredTools);

        var toolReply = client.Requests[1].Messages.Single(m => m.Role == "tool" && m.ToolCallId == "call_summary").Content;
        Assert.Contains("\"success\":false", toolReply);
        Assert.Contains("未开启", toolReply);
        Assert.DoesNotContain("studentCount", toolReply);
    }

    [Fact]
    public async Task ShareAppSummariesFalse_DirectExecuteIsRejectedWithGateMessage()
    {
        var vm = CreateWithShareAppSummaries(new ScriptedStreamingClient(), shareAppSummaries: false);
        var executor = new AgentToolExecutor(vm);

        var outcome = await executor.ExecuteAsync(
            new AgentToolCall("call_direct", "read_app_summary", "{}"),
            action =>
            {
                action();
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Contains("未开启", outcome.Summary);
        Assert.Contains("\"success\":false", outcome.ResultJson);
        Assert.Null(outcome.PendingAction);
    }

    [Fact]
    public async Task ShareAppSummariesTrue_OffersTool_ReturnsCountsJson_NoPendingAction_NoUndo()
    {
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [new AgentToolCall("call_summary", "read_app_summary", """{"app":"homework"}""")])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("辑册还有 1 人缺 1 页。")));

        var vm = CreateWithShareAppSummaries(client, shareAppSummaries: true, readAppSummary: key =>
            key == "homework" ? HomeworkSummary(40) : null);

        vm.Input = "请帮我看看这个班还缺哪些页";
        await vm.SendAsync();

        Assert.Equal(2, client.Requests.Count);
        var offeredTools = client.Requests[0].Tools!.Select(t => t.Name).ToList();
        Assert.Contains("read_app_summary", offeredTools);

        var toolReply = client.Requests[1].Messages.Single(m => m.Role == "tool" && m.ToolCallId == "call_summary").Content;
        Assert.Contains("\"appKey\":\"homework\"", toolReply);
        Assert.Contains("\"studentCount\":40", toolReply);
        Assert.Contains("\"missingPages\":1", toolReply);
        Assert.DoesNotContain("苏晚晴", toolReply);
        Assert.DoesNotContain("陈屿", toolReply);

        var turn = vm.Turns[^1];
        Assert.Empty(turn.PendingActions);
        Assert.False(vm.CanUndoLastToolAction);
        Assert.Equal(0, vm.MemoryCount);
        Assert.Equal(0, vm.OpenTaskCount);
    }

    [Fact]
    public async Task ShareAppSummariesTrue_AllApps_ReportsNotOpenForClosedOnes_AndNeverCallsOpenApp()
    {
        var opened = new List<string>();
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [new AgentToolCall("call_all", "read_app_summary", "{}")])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已读取。")));

        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat"], "deepseek-chat", "", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = true,
            ShareAppSummaries = true,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-synthetic-summary-002");

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: key =>
            {
                opened.Add(key);
                return null;
            },
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-synthetic-summary-002"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets,
            readAppSummary: key => key == "seatgrid"
                ? new AgentAppSummary("seatgrid", AgentAppSummaryCatalog.AppNameOf("seatgrid"), true,
                    new Dictionary<string, object?> { ["studentCount"] = 12, ["view"] = "teacher" })
                : null);

        vm.Input = "请帮我汇总当前的工作情况";
        await vm.SendAsync();

        Assert.Empty(opened);
        var toolReply = client.Requests[1].Messages.Single(m => m.Role == "tool" && m.ToolCallId == "call_all").Content;
        Assert.Contains("\"count\":10", toolReply);
        Assert.Contains("\"appKey\":\"seatgrid\"", toolReply);
        Assert.Contains("\"studentCount\":12", toolReply);
        Assert.Contains("\"isOpen\":false", toolReply);
    }

    [Fact]
    public async Task ShareAppSummariesTrue_WithSendContextFalse_OffersOnlyAppSummaryTool()
    {
        var client = new ScriptedStreamingClient();
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok(
            null,
            [new AgentToolCall("call_summary", "read_app_summary", "{}")])));
        client.Enqueue((_, _, _) => Task.FromResult(AgentChatResult.Ok("已读取。")));

        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat"], "deepseek-chat", "", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = false,
            ShareAppSummaries = true,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-synthetic-summary-003");

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-synthetic-summary-003"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets,
            readAppSummary: key => key == "papercraft"
                ? new AgentAppSummary("papercraft", AgentAppSummaryCatalog.AppNameOf("papercraft"), true,
                    new Dictionary<string, object?> { ["questionCount"] = 5 })
                : null);

        vm.Input = "请帮我分析一下当前的安排";
        await vm.SendAsync();

        var offeredTools = client.Requests[0].Tools!.Select(t => t.Name).ToList();
        Assert.Contains("read_app_summary", offeredTools);
        Assert.DoesNotContain("list_memories", offeredTools);
        Assert.DoesNotContain("list_tasks", offeredTools);

        var toolReply = client.Requests[1].Messages.Single(m => m.Role == "tool" && m.ToolCallId == "call_summary").Content;
        Assert.Contains("\"questionCount\":5", toolReply);
    }

    [Fact]
    public async Task ShareAppSummariesTrue_UnknownAppKey_ReturnsFailureReceiptWithAvailableKeys()
    {
        var vm = CreateWithShareAppSummaries(new ScriptedStreamingClient(), shareAppSummaries: true);
        var executor = new AgentToolExecutor(vm);

        var outcome = await executor.ExecuteAsync(
            new AgentToolCall("call_bad", "read_app_summary", """{"app":"not-an-app"}"""),
            action =>
            {
                action();
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Contains("没有找到应用", outcome.Summary);
        Assert.Contains("gradeweave", outcome.Summary);
        Assert.Null(outcome.PendingAction);
    }

    [Fact]
    public async Task LocalAppSummaryCommand_StaysOfflineEvenWhenModelIsActive()
    {
        var client = new ScriptedStreamingClient();
        var vm = CreateWithShareAppSummaries(client, shareAppSummaries: true, readAppSummary: key =>
            key == "gradeweave"
                ? new AgentAppSummary("gradeweave", AgentAppSummaryCatalog.AppNameOf("gradeweave"), true,
                    new Dictionary<string, object?> { ["hasProject"] = true, ["conflictTotal"] = 4 })
                : null);

        vm.Input = "/概况 织序";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
        Assert.Contains("conflictTotal=4", vm.Turns[^1].Text);
        Assert.Contains("织序", vm.Turns[^1].Text);

        vm.Input = "概况";
        await vm.SendAsync();
        Assert.Empty(client.Requests);
        Assert.Contains("未打开", vm.Turns[^1].Text);
        Assert.Contains("各应用当前状态", vm.Turns[^1].Text);

        vm.Input = "/概况 不存在的应用";
        await vm.SendAsync();
        Assert.Empty(client.Requests);
        Assert.Contains("没有找到应用", vm.Turns[^1].Text);
        Assert.Contains("归位", vm.Turns[^1].Text);
    }

    [Fact]
    public async Task LocalAppSummaryCommand_WithModelOff_StillWorksLocally()
    {
        var client = new ScriptedStreamingClient();
        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            modelClient: client,
            readAppSummary: key => key == "papercraft"
                ? new AgentAppSummary("papercraft", AgentAppSummaryCatalog.AppNameOf("papercraft"), true,
                    new Dictionary<string, object?> { ["questionCount"] = 7, ["previewPageCount"] = 3 })
                : null);

        Assert.False(vm.IsModelActive);
        vm.Input = "成卷现在怎么样";
        await vm.SendAsync();

        Assert.Empty(client.Requests);
        Assert.Contains("questionCount=7", vm.Turns[^1].Text);
        Assert.Contains("previewPageCount=3", vm.Turns[^1].Text);
    }
}
