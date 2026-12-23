using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.App;
using Homework.App.Agent;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using Homework.Core.Roster;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 「辑册」软件内批改/匹配总控 Agent（Master Agent）测试：
/// 覆盖 Wiring 装配门控、HTTP/Tools 协议与秘密脱敏、高自由度多轮 ReAct 调度、
/// 裁剪边界（绝不上传整页）、热改设置立即可用、人工覆盖、写前确认与一键撤销。
/// </summary>
public sealed class MasterAgentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "master-agent-tests", Guid.NewGuid().ToString("N"));

    public MasterAgentTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响断言结论 */ }
    }

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        public List<(Uri Uri, string? AuthHeader, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return handler(request, body);
        }
    }

    private sealed class InMemorySettingsStore(HomeworkGradingSettings initial) : IHomeworkGradingSettingsStore
    {
        private HomeworkGradingSettings _current = initial;

        string IHomeworkGradingSettingsStore.Path => ":memory:";
        public HomeworkGradingSettings Load() => _current;
        public void Save(HomeworkGradingSettings settings) => _current = settings.Normalized();
        public bool TrySave(HomeworkGradingSettings settings)
        {
            _current = settings.Normalized();
            return true;
        }
        public string? LastError => null;
    }

    private sealed class FakeLlmClient(
        Queue<Func<IReadOnlyList<MasterAgentChatMessage>, MasterAgentModelTurn>> turns) : IMasterAgentLlmClient
    {
        public List<IReadOnlyList<MasterAgentChatMessage>> CapturedConversations { get; } = [];
        public IReadOnlyList<MasterAgentToolSpec> LastTools { get; private set; } = Array.Empty<MasterAgentToolSpec>();

        public Task<MasterAgentModelTurn> CompleteAsync(
            IReadOnlyList<MasterAgentChatMessage> messages,
            IReadOnlyList<MasterAgentToolSpec> tools,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CapturedConversations.Add(messages.ToList());
            LastTools = tools;
            if (turns.Count == 0)
                return Task.FromResult(new MasterAgentModelTurn("已结束。", Array.Empty<MasterAgentToolCall>()));
            var factory = turns.Dequeue();
            return Task.FromResult(factory(messages));
        }
    }

    private sealed class TrackingGradingEngine(
        Func<SKBitmap, GradingQuestion, GradingAnswerSource, int, GradingResult> handler) : IGradingEngine
    {
        private int _calls;
        public int CallCount => _calls;
        public List<(int Width, int Height, string? AnswerText, string? RubricText)> ReceivedCrops { get; } = [];

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var idx = Interlocked.Increment(ref _calls);
            lock (ReceivedCrops)
                ReceivedCrops.Add((crop.Width, crop.Height, question.Answer, question.Rubric));
            return Task.FromResult(handler(crop, question, source, idx));
        }
    }

    private sealed class TrackingRosterReader(
        Func<SKBitmap, RosterMatchReading> handler) : IRosterMatchReader
    {
        public List<(int Width, int Height)> ReceivedCrops { get; } = [];

        public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (ReceivedCrops)
                ReceivedCrops.Add((crop.Width, crop.Height));
            return Task.FromResult(handler(crop));
        }
    }

    private string CreatePagePng(string fileName, int width = 800, int height = 1100)
    {
        var path = Path.Combine(_root, fileName);
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(SKColors.White);
        using var fs = File.Create(path);
        Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private (BatchWorkspaceViewModel Workspace, HomeworkPage Page1, HomeworkPage Page2, GradingTemplate Template, HomeworkStudent Stu1, HomeworkStudent Stu2)
        CreateDemoWorkspace()
    {
        var batch = HomeworkBatch.Create("物理周测");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);

        var p1Path = CreatePagePng("p1.png");
        var p2Path = CreatePagePng("p2.png");
        Assert.True(batch.TryAddPage(p1Path, HomeworkPageKind.Image, 1, "h1", 800, 1100, out var p1, out _));
        Assert.True(batch.TryAddPage(p2Path, HomeworkPageKind.Image, 1, "h2", 800, 1100, out var p2, out _));
        batch.Match(p1!.Id, s1.Id);
        batch.Match(p2!.Id, s2.Id);

        var q1Rect = new NormalizedRect(0.10, 0.10, 0.80, 0.22);
        var q2Rect = new NormalizedRect(0.10, 0.40, 0.80, 0.22);
        var template = new GradingTemplate(
            Guid.NewGuid(), "物理周测模板", 800, 1100,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "第 1 题", q1Rect, "A", 4),
                new GradingQuestion("2", "第 2 题", q2Rect, "C", 4),
            ]);

        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", "A", 0.99, "正确", "init", DateTimeOffset.UtcNow, q1Rect, 4),
            ["2"] = new(GradingVerdict.Incorrect, "B", "C", "C", 0.94, "学生写了 B", "init", DateTimeOffset.UtcNow, q2Rect, 0),
        });
        batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = new(GradingVerdict.Correct, "A", "A", "A", 0.99, "正确", "init", DateTimeOffset.UtcNow, q1Rect, 4),
            ["2"] = new(GradingVerdict.Incorrect, "2/4", "C", "C", 0.88, "未与 C 匹配", "init", DateTimeOffset.UtcNow, q2Rect, 0, NeedsManualReview: true),
        });

        var workspace = new BatchWorkspaceViewModel(batch);
        return (workspace, p1, p2, template, s1, s2);
    }

    [Fact]
    public void CreateMasterAgent_GatingRules_AreRespected()
    {
        var enabledSettings = new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://api.example.test/v1", Model: "gpt-4o", ApiKey: "sk-secret-123");
        var matchOnlySettings = new HomeworkGradingSettings(
            Enabled: false, AiMatchingEnabled: true, BaseUrl: "https://api.example.test/v1", Model: "gpt-4o", ApiKey: "sk-secret-123");
        var allOff = new HomeworkGradingSettings(
            Enabled: false, AiMatchingEnabled: false, BaseUrl: "https://api.example.test/v1", Model: "gpt-4o", ApiKey: "sk-secret-123");
        var missingKey = enabledSettings with { ApiKey = "" };

        Assert.IsType<NoopMasterAgentLlmClient>(HomeworkGradingWiring.CreateMasterAgent(true, enabledSettings));
        Assert.IsType<NoopMasterAgentLlmClient>(HomeworkGradingWiring.CreateMasterAgent(false, allOff));
        Assert.IsType<NoopMasterAgentLlmClient>(HomeworkGradingWiring.CreateMasterAgent(false, missingKey));
        Assert.IsType<HttpMasterAgentLlmClient>(HomeworkGradingWiring.CreateMasterAgent(false, enabledSettings));
        Assert.IsType<HttpMasterAgentLlmClient>(HomeworkGradingWiring.CreateMasterAgent(false, matchOnlySettings));
    }

    [Fact]
    public async Task HttpMasterAgentLlmClient_SerializesToolsAndParsesNativeAndInlineCalls()
    {
        var callSeq = 0;
        var handler = new CapturingHttpHandler((_, _) =>
        {
            callSeq++;
            var json = callSeq == 1
                ? """
                  {
                    "choices": [{
                      "message": {
                        "content": "先检查当前设置。",
                        "tool_calls": [{
                          "id": "call_native_1",
                          "type": "function",
                          "function": { "name": "inspect_settings", "arguments": "{}" }
                        }]
                      }
                    }]
                  }
                  """
                : """
                  {
                    "choices": [{
                      "message": {
                        "content": "准备修改：\n```json\n{\"tool_calls\":[{\"id\":\"call_inline_2\",\"function\":{\"name\":\"update_grading_settings\",\"arguments\":{\"maxParallelism\":12}}}]}\n```"
                      }
                    }]
                  }
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var settings = new HomeworkGradingSettings(
            Enabled: true,
            BaseUrl: "https://api.example.test/v1/",
            Model: "vision-pro",
            ApiKey: "sk-topsecret-999",
            Effort: "medium");
        var client = HomeworkGradingWiring.CreateMasterAgent(false, settings, handler);
        var tools = new[]
        {
            new MasterAgentToolSpec("inspect_settings", "inspect", new JsonObject { ["type"] = "object" }),
        };

        var turn1 = await client.CompleteAsync([new MasterAgentChatMessage("user", "看看设置")], tools, CancellationToken.None);
        Assert.Single(turn1.ToolCalls);
        Assert.Equal("call_native_1", turn1.ToolCalls[0].CallId);
        Assert.Equal("inspect_settings", turn1.ToolCalls[0].Name);

        var (uri, auth, body) = handler.Requests[0];
        Assert.Equal("https://api.example.test/v1/chat/completions", uri.ToString());
        Assert.Equal("Bearer sk-topsecret-999", auth);
        var wire = JsonNode.Parse(body)!.AsObject();
        Assert.Equal("auto", wire["tool_choice"]?.GetValue<string>());
        Assert.Equal("medium", wire["effort"]?.GetValue<string>());
        Assert.Single(wire["tools"]!.AsArray());

        var turn2 = await client.CompleteAsync([new MasterAgentChatMessage("user", "调并发")], tools, CancellationToken.None);
        Assert.Single(turn2.ToolCalls);
        Assert.Equal("call_inline_2", turn2.ToolCalls[0].CallId);
        Assert.Equal("update_grading_settings", turn2.ToolCalls[0].Name);
        Assert.Contains("12", turn2.ToolCalls[0].ArgumentsJson);
    }

    [Fact]
    public async Task HttpMasterAgentLlmClient_UnauthorizedFailsClosedWithoutLeakingKey()
    {
        const string secretKey = "sk-must-never-leak-token-abc";
        var handler = new CapturingHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var settings = new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://api.example.test/v1", Model: "vision-pro", ApiKey: secretKey);
        var client = HomeworkGradingWiring.CreateMasterAgent(false, settings, handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(() =>
            client.CompleteAsync([new MasterAgentChatMessage("user", "hi")], [], CancellationToken.None));
        Assert.DoesNotContain(secretKey, ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task MasterAgent_MultiStepReAct_UpdatesTemplateSettingsRegradesCroppedAndUndoesCleanly()
    {
        var (workspace, p1, p2, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates"));
        templateStore.Save(template);

        const string secretKey = "sk-live-secret-should-redact";
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true,
            BaseUrl: "https://grader.example.test/v1",
            Model: "vision-v1",
            ApiKey: secretKey,
            MaxParallelism: 4,
            DoublePass: false));

        void ReloadOptions() => workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        ReloadOptions();
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        var gradingEngine = new TrackingGradingEngine((_, q, _, idx) => new GradingResult(
            GradingVerdict.Correct,
            StudentAnswer: q.Id == "2" ? "B" : "A",
            CorrectAnswer: q.Answer,
            ModelSolvedAnswer: "B",
            Confidence: 0.96,
            Reason: $"按新细则重批第{idx}次一致",
            Model: "vision-v1",
            GradedAt: DateTimeOffset.UtcNow,
            Rect: q.Rect,
            Score: q.Score));

        var rosterReader = new TrackingRosterReader(_ => RosterMatchReading.Empty("vision-v1"));

        var llmQueue = new Queue<Func<IReadOnlyList<MasterAgentChatMessage>, MasterAgentModelTurn>>();
        llmQueue.Enqueue(_ => new MasterAgentModelTurn(null, [
            new("c1", "get_workspace_overview", "{}"),
            new("c2", "inspect_settings", "{}"),
        ]));
        llmQueue.Enqueue(_ => new MasterAgentModelTurn(null, [
            new("c3", "update_grading_settings", """{"maxParallelism":16,"doublePass":true,"effort":"high"}"""),
            new("c4", "update_template_questions", """{"updates":[{"questionId":"2","answer":"B","score":4}]}"""),
        ]));
        llmQueue.Enqueue(_ => new MasterAgentModelTurn(null, [
            new("c5", "regrade_targets", """{"questionIds":["2"],"verdictFilter":"problem","customGuidance":"写等价分数或B都判对"}"""),
        ]));
        llmQueue.Enqueue(_ => new MasterAgentModelTurn(
            "已完成：并行度升至 16、开启双遍复核、模板第 2 题答案改为 B，并按新细则重批两份错题，两位同学均已改判正确。",
            []));

        var llm = new FakeLlmClient(llmQueue);
        using var vm = new MasterAgentViewModel(
            workspace,
            settingsStore,
            templateStore,
            _ => llm,
            _ => gradingEngine,
            _ => rosterReader,
            ReloadOptions);

        await vm.SendAsync("把第2题答案改成B，并行调成16并开双遍，再按等价分数判对重批第2题错题");

        // 1. 隐私边界：tool 回传消息中绝不含 API key 明文
        var toolMessages = llm.CapturedConversations.SelectMany(m => m).Where(m => m.Role == "tool").ToList();
        Assert.NotEmpty(toolMessages);
        Assert.All(toolMessages, tm => Assert.DoesNotContain(secretKey, tm.Content ?? string.Empty, StringComparison.Ordinal));

        // 2. 设置与模板已持久化并热生效
        var savedSettings = settingsStore.Load();
        Assert.Equal(16, savedSettings.MaxParallelism);
        Assert.True(savedSettings.DoublePass);
        Assert.Equal("high", savedSettings.Effort);
        var savedTemplate = templateStore.Load(template.Id)!;
        Assert.Equal("B", savedTemplate.Questions.Single(q => q.Id == "2").Answer);

        // 3. 重批时仅发送局部裁切（整页是 800x1100，第2题占高约 0.22*1100 ≈ 242px），
        //    且带上了 customGuidance 和新答案 B，且新增的双遍复核在同一轮立即生效（2 页 × 2 遍 = 4 次模型调用）
        Assert.Equal(4, gradingEngine.CallCount);
        Assert.All(gradingEngine.ReceivedCrops, c =>
        {
            Assert.True(c.Width < 800 && c.Height < 500, $"Expected question crop, got {c.Width}x{c.Height}");
            Assert.Equal("B", c.AnswerText);
            Assert.Contains("写等价分数或B都判对", c.RubricText ?? string.Empty);
        });

        // 4. 批次结果实时变为 Correct，且支持单步撤销恢复为重批前 Incorrect
        Assert.Equal(GradingVerdict.Correct, workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"].Verdict);
        Assert.Equal(GradingVerdict.Correct, workspace.Batch.Pages.Single(p => p.Id == p2.Id).Grading!["2"].Verdict);
        Assert.True(vm.CanUndoWorkspace);

        vm.UndoLastWorkspaceAction();
        Assert.Equal(GradingVerdict.Incorrect, workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"].Verdict);
        Assert.Equal(GradingVerdict.Incorrect, workspace.Batch.Pages.Single(p => p.Id == p2.Id).Grading!["2"].Verdict);
    }

    [Fact]
    public async Task MasterAgent_RequireConfirmBeforeMutation_PausesAndSupportsRejectAndApprove()
    {
        var (workspace, p1, _, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates"));
        templateStore.Save(template);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://grader.example.test/v1", Model: "vision-v1", ApiKey: "sk-123"));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        var overrideArgs = JsonSerializer.Serialize(new
        {
            overrides = new[]
            {
                new { pageId = p1.Id, questionId = "2", verdict = "Correct", score = 4.0, reason = "复查后判对" },
            },
        });

        var llmQueue = new Queue<Func<IReadOnlyList<MasterAgentChatMessage>, MasterAgentModelTurn>>();
        // 第1次发送：规划写工具，要求暂停等待确认
        llmQueue.Enqueue(_ => new MasterAgentModelTurn("准备把第1页第2题改为正确。", [
            new("mut_1", "override_grades", overrideArgs),
        ]));
        // 第2次发送：再次规划写工具，并在批准后给出最终回复
        llmQueue.Enqueue(_ => new MasterAgentModelTurn("准备把第1页第2题改为正确。", [
            new("mut_2", "override_grades", overrideArgs),
        ]));
        llmQueue.Enqueue(_ => new MasterAgentModelTurn("已按确认执行改判。", []));

        using var vm = new MasterAgentViewModel(
            workspace,
            settingsStore,
            templateStore,
            _ => new FakeLlmClient(llmQueue),
            _ => new NoopGradingEngine(),
            _ => new NoopGradingEngine(),
            () => workspace.ConfigureGrading(settingsStore.Load(), templateStore.List()))
        {
            RequireConfirmBeforeMutation = true,
        };

        await vm.SendAsync("把第1页第2题改对");
        var pendingTurn = vm.Messages.Last();
        Assert.True(pendingTurn.HasPendingApproval);
        Assert.Equal(GradingVerdict.Incorrect, workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"].Verdict);

        // 拒绝后保持原状
        vm.RejectPending(pendingTurn);
        Assert.False(pendingTurn.HasPendingApproval);
        Assert.Equal(GradingVerdict.Incorrect, workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"].Verdict);

        // 重发并确认
        await vm.SendAsync("还是执行改对吧");
        var secondPendingTurn = vm.Messages.Last();
        Assert.True(secondPendingTurn.HasPendingApproval);

        await vm.ApprovePendingAsync(secondPendingTurn);
        Assert.False(secondPendingTurn.HasPendingApproval);
        var updated = workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"];
        Assert.Equal(GradingVerdict.Correct, updated.Verdict);
        Assert.True(updated.IsManual);
        Assert.Equal(4.0, updated.Score);
    }

    [Fact]
    public async Task MasterAgent_RematchConfirmAndExpectedPages_WorkWithCroppedRegionOnly()
    {
        var batch = HomeworkBatch.Create("匹配测试批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        var stu = new HomeworkStudent(Guid.NewGuid(), cls.Id, "07", "林青雪");
        batch.LoadRoster([cls], [stu]);
        var pPath = CreatePagePng("unmatched.png");
        Assert.True(batch.TryAddPage(pPath, HomeworkPageKind.Image, 1, "u1", 800, 1100, out var unmatchedPage, out _));
        batch.SetMatchRegion(new NormalizedRect(0.05, 0.05, 0.35, 0.08));

        var workspace = new BatchWorkspaceViewModel(batch);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: false, AiMatchingEnabled: true,
            BaseUrl: "https://matcher.example.test/v1", Model: "vision-m1", ApiKey: "sk-match-1", MaxParallelism: 8));
        var templateStore = new NoopGradingTemplateStore();
        var reader = new TrackingRosterReader(_ => new RosterMatchReading(
            "林青宇", null, 0.72, Ambiguous: true, "姓名接近林青雪建议确认", "vision-m1", DateTimeOffset.UtcNow));

        var executor = new MasterAgentToolExecutor(
            workspace, settingsStore, templateStore,
            _ => new NoopGradingEngine(),
            _ => reader,
            () => { });

        var rematchOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("r1", "rematch_pages", """{"scope":"unmatched"}"""),
            CancellationToken.None);
        Assert.True(rematchOutcome.Success);
        Assert.Single(reader.ReceivedCrops);
        Assert.True(reader.ReceivedCrops[0].Width < 400 && reader.ReceivedCrops[0].Height < 200);
        Assert.Equal(stu.Id, workspace.Batch.Pages.Single().StudentId);
        Assert.True(workspace.Batch.Pages.Single().MatchSuggestion?.NeedsConfirmation);

        var confirmOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("c1", "confirm_ai_suggestions", """{"allSuggested":true}"""),
            CancellationToken.None);
        Assert.True(confirmOutcome.Success);
        Assert.False(workspace.Batch.Pages.Single().MatchSuggestion?.NeedsConfirmation ?? false);

        var expectedOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("e1", "set_expected_pages", """{"expectedPages":2}"""),
            CancellationToken.None);
        Assert.True(expectedOutcome.Success);
        Assert.Equal(2, workspace.Batch.ExpectedPagesPerStudent);
    }

    [Fact]
    public void MasterAgentToolExecutor_MutatingToolsRequireNoDuplicateNames()
    {
        var (workspace, _, _, _, _, _) = CreateDemoWorkspace();
        var executor = new MasterAgentToolExecutor(
            workspace,
            new InMemorySettingsStore(HomeworkGradingSettings.Default),
            new NoopGradingTemplateStore(),
            _ => new NoopGradingEngine(),
            _ => new NoopGradingEngine(),
            () => { });

        var specs = executor.BuildToolSpecs();
        Assert.Equal(specs.Count, specs.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(specs, s => s.Name == "regrade_targets");
        Assert.Contains(specs, s => s.Name == "update_template_questions");
        Assert.Contains(specs, s => s.Name == "update_grading_settings");
        Assert.Contains(specs, s => s.Name == "undo_last_action");
    }

    [Fact]
    public async Task HttpMasterAgentLlmClient_ExtractsReasoningContentThinkTagsAndThinkingParts()
    {
        var seq = 0;
        var handler = new CapturingHttpHandler((_, _) =>
        {
            seq++;
            var json = seq switch
            {
                1 => """
                     {
                       "choices": [{
                         "message": {
                           "reasoning_content": "先确认并行度与双遍配置。",
                           "content": null,
                           "tool_calls": [{
                             "id": "call_r1",
                             "type": "function",
                             "function": { "name": "inspect_settings", "arguments": "{}" }
                           }]
                         }
                       }]
                     }
                     """,
                2 => """
                     {
                       "choices": [{
                         "message": {
                           "content": "<think>模型先检查参数合理性，随后调用更新。</think>准备修改设置：\n```json\n{\"tool_calls\":[{\"id\":\"call_r2\",\"function\":{\"name\":\"update_grading_settings\",\"arguments\":{\"maxParallelism\":8}}}]}\n```"
                         }
                       }]
                     }
                     """,
                _ => """
                     {
                       "choices": [{
                         "message": {
                           "content": [
                             { "type": "thinking", "thinking": "汇总最终修改点。" },
                             { "type": "text", "text": "### 完成\n已更新并行度为 **8**。" }
                           ]
                         }
                       }]
                     }
                     """,
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var settings = new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://api.example.test/v1", Model: "deepseek-reasoner", ApiKey: "sk-123");
        var client = HomeworkGradingWiring.CreateMasterAgent(false, settings, handler);

        var t1 = await client.CompleteAsync([new MasterAgentChatMessage("user", "hi")], [], CancellationToken.None);
        Assert.Equal("先确认并行度与双遍配置。", t1.Reasoning);
        Assert.Single(t1.ToolCalls);

        // 下一轮透传 assistant 消息里的 ReasoningContent 字段到 wire JSON
        var t2 = await client.CompleteAsync(
        [
            new MasterAgentChatMessage("user", "hi"),
            new MasterAgentChatMessage("assistant", null, ToolCalls: t1.ToolCalls, ReasoningContent: t1.Reasoning),
            new MasterAgentChatMessage("tool", "{}", ToolCallId: "call_r1", Name: "inspect_settings"),
        ], [], CancellationToken.None);

        var wire2 = JsonNode.Parse(handler.Requests[1].Body)!;
        Assert.Equal("先确认并行度与双遍配置。", wire2["messages"]![1]!["reasoning_content"]!.GetValue<string>());
        Assert.Equal("模型先检查参数合理性，随后调用更新。", t2.Reasoning);
        Assert.Single(t2.ToolCalls);
        Assert.Equal("update_grading_settings", t2.ToolCalls[0].Name);

        var t3 = await client.CompleteAsync([new MasterAgentChatMessage("user", "summary")], [], CancellationToken.None);
        Assert.Equal("汇总最终修改点。", t3.Reasoning);
        Assert.Contains("### 完成", t3.Text);
        Assert.DoesNotContain("汇总最终修改点", t3.Text);
    }

    [Fact]
    public async Task MasterAgent_CollectsMultiRoundThinkingChainAndSupportsCollapseToggle()
    {
        var (workspace, _, _, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates-think"));
        templateStore.Save(template);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://grader.example.test/v1", Model: "reasoner-v1", ApiKey: "sk-r1"));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        var queue = new Queue<Func<IReadOnlyList<MasterAgentChatMessage>, MasterAgentModelTurn>>();
        queue.Enqueue(_ => new MasterAgentModelTurn(
            "我先核对一下批次与模板现状。",
            [new("c1", "get_workspace_overview", "{}")],
            Reasoning: "先盘点当前未匹配和错题统计，避免遗漏。"));
        queue.Enqueue(_ => new MasterAgentModelTurn(
            "### 统计结果\n已读取 **物理周测** 概览。",
            [],
            Reasoning: "数据完整，可以整理成表格向老师汇报。"));

        using var vm = new MasterAgentViewModel(
            workspace, settingsStore, templateStore,
            _ => new FakeLlmClient(queue),
            _ => new NoopGradingEngine(),
            _ => new NoopGradingEngine(),
            () => { });

        await vm.SendAsync("帮我看下当前批次现状");
        var assistantTurn = vm.Messages.Last();

        Assert.Equal("assistant", assistantTurn.Role);
        Assert.True(assistantTurn.RenderAsMarkdown);
        Assert.True(assistantTurn.HasThinking);
        // 思考与执行完成后自动收起，仅保留工作摘要胶囊
        Assert.False(assistantTurn.IsThinkingExpanded);
        Assert.False(assistantTurn.ShowThinkingPanel);
        Assert.Contains("展开详情", assistantTurn.ThinkingToggleText);
        Assert.Contains("展开详情", assistantTurn.ThinkingToggleLabel);
        Assert.True(assistantTurn.HasModelName);
        Assert.Contains("1 个工具", assistantTurn.WorkSummaryText);

        assistantTurn.ToggleThinkingExpanded();
        Assert.True(assistantTurn.IsThinkingExpanded);
        Assert.True(assistantTurn.ShowThinkingPanel);
        Assert.Contains("收起", assistantTurn.ThinkingToggleText);

        var reasoningSteps = assistantTurn.ThinkingSteps.Where(s => s.Kind == "reasoning").ToList();
        Assert.Equal(2, reasoningSteps.Count);
        var reasoningStep = reasoningSteps[0];
        Assert.Contains("未匹配和错题统计", reasoningStep.Content);
        Assert.True(reasoningStep.ShowBody);
        reasoningStep.ToggleBodyExpanded();
        Assert.False(reasoningStep.ShowBody);
        reasoningStep.ToggleBodyExpanded();
        Assert.True(reasoningStep.ShowBody);

        var toolStep = Assert.Single(assistantTurn.ThinkingSteps, s => s.Kind == "tool");
        Assert.Equal("get_workspace_overview", toolStep.ToolName);
        Assert.True(toolStep.IsDone);
        Assert.False(toolStep.IsError);
        Assert.True(toolStep.HasIoDetails);
        Assert.False(toolStep.ShowIoPanel);
        Assert.NotNull(toolStep.ToolArgumentsJson);
        Assert.NotNull(toolStep.ToolResultJson);
        toolStep.ToggleIoExpanded();
        Assert.True(toolStep.ShowIoPanel);
        Assert.Empty(vm.LiveThinkingSteps);

        assistantTurn.ToggleThinkingExpanded();
        Assert.False(assistantTurn.ShowThinkingPanel);
        Assert.Contains("展开详情", assistantTurn.ThinkingToggleText);
    }

    [Fact]
    public async Task MasterAgent_LiveThinkingDisplaysDynamicallyAndCollapsesOnCompletion()
    {
        var (workspace, _, _, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates-live-collapse"));
        templateStore.Save(template);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://grader.example.test/v1", Model: "reasoner-v2", ApiKey: "sk-r2"));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        var r1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r1Release = new TaskCompletionSource<MasterAgentModelTurn>(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Release = new TaskCompletionSource<MasterAgentModelTurn>(TaskCreationOptions.RunContinuationsAsynchronously);

        var callIdx = 0;
        var liveClient = new AsyncDelegateLlmClient(async _ =>
        {
            var idx = Interlocked.Increment(ref callIdx);
            if (idx == 1)
            {
                r1Started.TrySetResult();
                return await r1Release.Task;
            }
            r2Started.TrySetResult();
            return await r2Release.Task;
        });

        using var vm = new MasterAgentViewModel(
            workspace, settingsStore, templateStore,
            _ => liveClient,
            _ => new NoopGradingEngine(),
            _ => new NoopGradingEngine(),
            () => { });

        var runTask = vm.SendAsync("帮我统计第 1 轮后整理结果");

        // 第 1 轮推理进行中：实时思考流展开且正文默认显示
        await r1Started.Task;
        Assert.True(vm.IsBusy);
        Assert.True(vm.HasLiveThinkingSteps);
        var r1LiveThought = Assert.Single(vm.LiveThinkingSteps, s => s.Round == 1 && s.IsReasoning);
        Assert.True(r1LiveThought.IsRunning);
        Assert.True(r1LiveThought.IsBodyExpanded);

        r1Release.SetResult(new MasterAgentModelTurn(
            "我先查一下当前批次状态。",
            [new("c1", "get_workspace_overview", "{}")],
            Reasoning: "第 1 轮推理完成：先拉取工作区统计。"));

        // 进入第 2 轮推理时：第 1 轮已完成的思考正文自动折叠，第 2 轮动态保持展开
        await r2Started.Task;
        Assert.True(vm.IsBusy);
        var r2LiveThought = Assert.Single(vm.LiveThinkingSteps, s => s.Round == 2 && s.IsReasoning);
        Assert.True(r2LiveThought.IsRunning);
        Assert.True(r2LiveThought.IsBodyExpanded);
        Assert.False(r1LiveThought.IsBodyExpanded);

        r2Release.SetResult(new MasterAgentModelTurn(
            "统计已整理完毕。",
            [],
            Reasoning: "第 2 轮完成汇总。"));

        await runTask;

        // 对话完成：实时工作流关闭，且最终回答卡默认收起思考链与工作详情
        Assert.False(vm.IsBusy);
        Assert.Empty(vm.LiveThinkingSteps);
        var completed = vm.Messages.Last();
        Assert.True(completed.HasThinking);
        Assert.False(completed.IsThinkingExpanded);
        Assert.False(completed.ShowThinkingPanel);
        Assert.Contains("展开详情", completed.ThinkingToggleLabel);
    }

    [Fact]
    public void WorkDetailsReveal_SyncsExpandedStateToProgress()
    {
        var reveal = new Homework.App.Controls.WorkDetailsReveal
        {
            IsExpanded = false,
            SlideOffset = 6,
        };
        Assert.Equal(0, reveal.Progress);
        Assert.False(reveal.IsRevealRunning);

        reveal.IsExpanded = true;
        Assert.Equal(1, reveal.Progress);

        reveal.IsExpanded = false;
        Assert.Equal(0, reveal.Progress);
    }

    [Fact]
    public void MasterAgent_SeedDemoConversation_PopulatesAntigravityWorkDetailsAndParallelWorkers()
    {
        var (workspace, _, _, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates-demo-details"));
        templateStore.Save(template);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(Enabled: true));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        using var vm = new MasterAgentViewModel(
            workspace, settingsStore, templateStore,
            _ => new FakeLlmClient(new Queue<Func<IReadOnlyList<MasterAgentChatMessage>, MasterAgentModelTurn>>()),
            _ => new NoopGradingEngine(),
            _ => new NoopGradingEngine(),
            () => { });

        vm.SeedDemoConversation();
        Assert.Empty(vm.LiveWorkers);

        var demoAssistant = vm.Messages.Last();
        Assert.Equal("vision-grading", demoAssistant.ModelName);
        Assert.False(demoAssistant.IsThinkingExpanded);
        Assert.Contains("2 轮", demoAssistant.WorkSummaryText);
        Assert.Contains("4 个工具", demoAssistant.WorkSummaryText);

        var regradeTool = Assert.Single(demoAssistant.ThinkingSteps, s => s.ToolName == "regrade_targets");
        Assert.True(regradeTool.HasWorkers);
        Assert.Equal(2, regradeTool.Workers.Count);
        Assert.True(regradeTool.HasPageId);
        Assert.True(regradeTool.HasIoDetails);

        vm.SeedLiveThinkingDemo();
        Assert.True(vm.IsBusy);
        Assert.True(vm.HasLiveThinkingSteps);
        Assert.Contains(vm.LiveThinkingSteps, s => s.IsRunning && s.IsReasoning && s.IsBodyExpanded);
        Assert.Contains(vm.LiveThinkingSteps, s => s.Round == 1 && s.IsReasoning && !s.IsBodyExpanded);
        Assert.Contains(vm.LiveThinkingSteps, s => s.IsRunning && s.ToolName == "regrade_targets");
    }

    private sealed class AsyncDelegateLlmClient(
        Func<IReadOnlyList<MasterAgentChatMessage>, Task<MasterAgentModelTurn>> handler) : IMasterAgentLlmClient
    {
        public Task<MasterAgentModelTurn> CompleteAsync(
            IReadOnlyList<MasterAgentChatMessage> messages,
            IReadOnlyList<MasterAgentToolSpec> tools,
            CancellationToken cancellationToken) => handler(messages);
    }

    [Fact]
    public void MarkdownParser_HandlesHeadingsTablesListsCodeQuotesLinksAndIdentifiers()
    {
        const string sample = """
# 批改汇总

先更新 `update_template_questions` 并确认 **第 2 题** 答案为 ~~C~~ `B` 与 *等价表达*，参考 [帮助文档](https://example.test/guide)。

- [x] 并行度已改为 `16`
- [ ] 检查未交页
  1. **苏晚晴**：`0 → 4`

| 学生 | 判定 | 得分 |
| :--- | :---: | ---: |
| 苏晚晴 | **全对** | `4` |
| 陈屿 | 待确认 | `2` |

> [!TIP]
> 点击右上角 **撤销** 可整体回退。

```json
{"maxParallelism": 16}
```

---
""";

        var blocks = MarkdownParser.Parse(sample);
        Assert.IsType<MarkdownHeadingBlock>(blocks[0]);
        var para = Assert.IsType<MarkdownParagraphBlock>(blocks[1]);
        // 下划线标识符 update_template_questions（在代码跨度外也要保留）与链接正常识别
        Assert.Contains(para.Inlines, s => s.Code && s.Text == "update_template_questions");
        Assert.Contains(para.Inlines, s => s.Bold && s.Text == "第 2 题");
        Assert.Contains(para.Inlines, s => s.Strike && s.Text == "C");
        Assert.Contains(para.Inlines, s => s.Italic && s.Text == "等价表达");
        Assert.Contains(para.Inlines, s => s.LinkUrl == "https://example.test/guide" && s.Text == "帮助文档");

        var list = Assert.IsType<MarkdownListBlock>(blocks[2]);
        Assert.Equal(3, list.Items.Count);
        Assert.True(list.Items[0].IsChecked);
        Assert.False(list.Items[1].IsChecked);
        Assert.Equal(1, list.Items[2].IndentLevel);

        var table = Assert.IsType<MarkdownTableBlock>(blocks[3]);
        Assert.Equal(3, table.Headers.Count);
        Assert.Equal([MarkdownColumnAlignment.Left, MarkdownColumnAlignment.Center, MarkdownColumnAlignment.Right], table.Alignments);
        Assert.Equal(2, table.Rows.Count);
        Assert.True(table.Rows[0][1][0].Bold);

        var quote = Assert.IsType<MarkdownQuoteBlock>(blocks[4]);
        Assert.Equal("TIP", quote.CalloutKind);

        var code = Assert.IsType<MarkdownCodeBlock>(blocks[5]);
        Assert.Equal("json", code.Language);
        Assert.Equal("{\"maxParallelism\": 16}", code.Code);

        Assert.IsType<MarkdownRuleBlock>(blocks[6]);

        // 下划线标识符在普通文本中不应被误当斜体拆散
        var snake = MarkdownParser.ParseInlines("调用 get_workspace_overview 与 update_grading_settings。");
        Assert.All(snake, span => Assert.False(span.Italic));
    }

    [Fact]
    public async Task MasterAgent_OverrideGradesWithSubMarks_AndWithMappedAnswerRect_PreserveSubMarks()
    {
        var (workspace, p1, _, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates"));
        templateStore.Save(template);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://grader.example.test/v1", Model: "vision-v1", ApiKey: "sk-123"));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        var executor = new MasterAgentToolExecutor(
            workspace,
            settingsStore,
            templateStore,
            _ => new NoopGradingEngine(),
            _ => new TrackingRosterReader(_ => RosterMatchReading.Empty("vision-v1")),
            () => { });

        var args = JsonSerializer.Serialize(new
        {
            overrides = new[]
            {
                new
                {
                    pageId = p1.Id,
                    questionId = "2",
                    verdict = "Partial",
                    score = 3.0,
                    reason = "前两空正确，第三空计算偏差",
                    subMarks = new[]
                    {
                        new { label = "(1)", verdict = "Correct", answerRect = new { x = 0.14, y = 0.56, width = 0.12, height = 0.06 } },
                        new { label = "(2)", verdict = "Correct", answerRect = new { x = 0.34, y = 0.56, width = 0.12, height = 0.06 } },
                        new { label = "(3)", verdict = "Incorrect", answerRect = new { x = 0.56, y = 0.56, width = 0.12, height = 0.06 } },
                    },
                },
            },
        });

        var overrideOutcome = await executor.ExecuteAsync(new MasterAgentToolCall("s1", "override_grades", args), CancellationToken.None);
        Assert.True(overrideOutcome.Success);

        var updated = workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"];
        Assert.NotNull(updated.SubMarks);
        Assert.Equal(3, updated.SubMarks!.Count);
        Assert.Equal("(1)", updated.SubMarks[0].Label);
        Assert.Equal(GradingVerdict.Incorrect, updated.SubMarks[2].Verdict);
        Assert.Equal(0.56d, updated.SubMarks[2].AnswerRect!.X, 4);

        var detailOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("d1", "get_page_details", JsonSerializer.Serialize(new { pageId = p1.Id })),
            CancellationToken.None);
        Assert.True(detailOutcome.Success);
        Assert.Contains("\"subMarks\"", detailOutcome.JsonPayload, StringComparison.Ordinal);

        // 验证裁切局部坐标映射同时覆盖主 AnswerRect 与所有 SubMarks
        var qRect = new NormalizedRect(0.10, 0.40, 0.80, 0.30);
        var cropResult = new GradingResult(
            GradingVerdict.Partial,
            "(1) A (2) B",
            "(1) A (2) B",
            "(1) A (2) C",
            0.9,
            null,
            "model",
            DateTimeOffset.UtcNow,
            qRect,
            2d,
            AnswerRect: new NormalizedRect(0.10, 0.25, 0.60, 0.20),
            SubMarks:
            [
                new GradingSubMark("(1)", GradingVerdict.Correct, new NormalizedRect(0.15, 0.30, 0.20, 0.15)),
                new GradingSubMark("(2)", GradingVerdict.Incorrect, new NormalizedRect(0.55, 0.30, 0.20, 0.15)),
            ]);
        var mapped = BatchWorkspaceViewModel.WithMappedAnswerRect(cropResult, qRect, 0d);
        Assert.NotNull(mapped.AnswerRect);
        Assert.Equal(0.10 + 0.10 * 0.80, mapped.AnswerRect!.X, 4);
        Assert.NotNull(mapped.SubMarks);
        Assert.Equal(0.10 + 0.15 * 0.80, mapped.SubMarks![0].AnswerRect!.X, 4);
        Assert.Equal(0.10 + 0.55 * 0.80, mapped.SubMarks![1].AnswerRect!.X, 4);
    }

    [Fact]
    public async Task MasterAgent_DiagnoseUpdateTimeoutAndRegradeOnlyTimedOutItems_WorksEndToEnd()
    {
        var (workspace, p1, p2, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates-timeout"));
        templateStore.Save(template);

        // p1 Q1 已批对、Q2 请求超时；p2 Q1 服务 502、Q2 真实字迹看不清。
        workspace.Batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Correct, "3", "3", "3", 0.96, "正确", "vision-v1", DateTimeOffset.UtcNow, template.Questions[0].Rect, 5d),
            ["2"] = GradingResult.Unreadable("批改服务请求超时（等待 60.1s，上限 60s · 模型 vision-v1 · 端点 api.example.test · 本批 4 题 · 请求体 312 KB）。") with { Rect = template.Questions[1].Rect, Score = 5d },
        });
        workspace.Batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = GradingResult.Unreadable("批改服务请求失败（HTTP 502，耗时 12.3s · 模型 vision-v1 · 端点 api.example.test）：upstream timeout") with { Rect = template.Questions[0].Rect, Score = 5d },
            ["2"] = GradingResult.Unreadable("字迹过于模糊看不清") with { Rect = template.Questions[1].Rect, Score = 5d },
        });

        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true,
            BaseUrl: "https://api.example.test/v1",
            Model: "vision-v1",
            ApiKey: "sk-timeout-test",
            MaxParallelism: 16,
            TimeoutSeconds: 60));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        int capturedTimeout = 0;
        var regradedCalls = new List<(Guid PageId, string QuestionId)>();
        var fakeEngine = new CallbackBatchEngine((items, _) =>
        {
            foreach (var it in items) regradedCalls.Add((it.PageId, it.Question.Id));
            return items.Select(i => new GradingBatchResult(
                i.PageId,
                i.Question.Id,
                new GradingResult(GradingVerdict.Correct, "42", "42", "42", 0.94, "补批成功", "vision-v1", DateTimeOffset.UtcNow, i.Question.Rect, i.Question.Score))).ToList();
        });

        var executor = new MasterAgentToolExecutor(
            workspace,
            settingsStore,
            templateStore,
            s =>
            {
                capturedTimeout = s.TimeoutSeconds;
                return fakeEngine;
            },
            _ => new TrackingRosterReader(_ => RosterMatchReading.Empty("vision-v1")),
            () => { });

        // 1. diagnose_grading_errors 精确分类并给出调优建议
        var diagOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("d1", "diagnose_grading_errors", "{}"),
            CancellationToken.None);
        Assert.True(diagOutcome.Success);
        Assert.False(MasterAgentToolExecutor.IsMutationTool("diagnose_grading_errors"));
        using (var doc = JsonDocument.Parse(diagOutcome.JsonPayload))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("totalServiceErrors").GetInt32());
            var counts = doc.RootElement.GetProperty("counts");
            Assert.Equal(1, counts.GetProperty("timeout").GetInt32());
            Assert.Equal(1, counts.GetProperty("httpError").GetInt32());
            Assert.Equal(1, counts.GetProperty("illegible").GetInt32());
            Assert.Equal(60, doc.RootElement.GetProperty("settings").GetProperty("timeoutSeconds").GetInt32());
        }

        // 2. list_pages(filter="timeout") 只返回有超时题的页
        var listOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("l1", "list_pages", """{"filter":"timeout"}"""),
            CancellationToken.None);
        Assert.True(listOutcome.Success);
        using (var doc = JsonDocument.Parse(listOutcome.JsonPayload))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal(p1.Id, doc.RootElement.GetProperty("pages")[0].GetProperty("pageId").GetGuid());
        }

        // 3. update_grading_settings 调高超时、降低并发
        var updateOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("u1", "update_grading_settings", """{"timeoutSeconds":300,"maxParallelism":4}"""),
            CancellationToken.None);
        Assert.True(updateOutcome.Success);
        Assert.Equal(300, settingsStore.Load().TimeoutSeconds);
        Assert.Equal(4, settingsStore.Load().MaxParallelism);

        // 4. regrade_targets(verdictFilter="timeout") 只补批 p1 的 Q2，不动 p1 Q1 与 p2 Q1/Q2
        var regradeOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("r1", "regrade_targets", """{"verdictFilter":"timeout"}"""),
            CancellationToken.None);
        Assert.True(regradeOutcome.Success);
        Assert.Equal(300, capturedTimeout);
        Assert.Single(regradedCalls);
        Assert.Equal((p1.Id, "2"), regradedCalls[0]);
        Assert.Equal(GradingVerdict.Correct, workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"].Verdict);
        Assert.Equal(GradingVerdict.Unreadable, workspace.Batch.Pages.Single(p => p.Id == p2.Id).Grading!["1"].Verdict);

        // 5. regrade_targets 单题异常隔离：遇到超时时不崩溃整批、已成功的仍正常写回
        var flakyEngine = new CallbackBatchEngine((items, _) =>
        {
            if (items[0].PageId == p2.Id && items[0].Question.Id == "1")
                throw new HomeworkException("批改服务请求超时（等待 300.0s，上限 300s · 模型 vision-v1）");
            return items.Select(i => new GradingBatchResult(
                i.PageId, i.Question.Id,
                new GradingResult(GradingVerdict.Correct, "OK", "OK", "OK", 0.9, "ok", "vision-v1", DateTimeOffset.UtcNow, i.Question.Rect, i.Question.Score))).ToList();
        });
        var flakyExecutor = new MasterAgentToolExecutor(
            workspace, settingsStore, templateStore, _ => flakyEngine,
            _ => new TrackingRosterReader(_ => RosterMatchReading.Empty("vision-v1")), () => { });

        var partialOutcome = await flakyExecutor.ExecuteAsync(
            new MasterAgentToolCall("r2", "regrade_targets", """{"verdictFilter":"service_error"}"""),
            CancellationToken.None);
        Assert.True(partialOutcome.Success);
        using (var doc = JsonDocument.Parse(partialOutcome.JsonPayload))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());
        }
        Assert.Contains("300s", workspace.Batch.Pages.Single(p => p.Id == p2.Id).Grading!["1"].Reason);
    }

    [Fact]
    public async Task MasterAgent_RegradeUpdatesCompletionSummary_AndReopenAllowsCommittedBatchWriteBack()
    {
        var (workspace, p1, p2, template, _, _) = CreateDemoWorkspace();
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "templates-summary-sync"));
        templateStore.Save(template);

        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true,
            BaseUrl: "https://api.example.test/v1",
            Model: "vision-v1",
            ApiKey: "sk-summary-sync",
            MaxParallelism: 2,
            TimeoutSeconds: 120));
        workspace.ConfigureGrading(settingsStore.Load(), templateStore.List());
        workspace.SelectedGradingTemplate = workspace.GradingTemplates[0];

        // 1. 先让主批改引擎跑出 1 道超时题，生成真实 LastGradingSummary 横幅
        var timeoutEngine = new CallbackBatchEngine((items, _) =>
            items.Select(i =>
            {
                if (i.PageId == p1.Id && i.Question.Id == "2")
                {
                    return new GradingBatchResult(i.PageId, i.Question.Id,
                        GradingResult.Unreadable("批改服务请求超时（等待 120.1s，上限 120s）") with { Rect = i.Question.Rect, Score = i.Question.Score });
                }
                return new GradingBatchResult(i.PageId, i.Question.Id,
                    new GradingResult(GradingVerdict.Correct, "A", "A", "A", 0.96, "正确", "vision-v1", DateTimeOffset.UtcNow, i.Question.Rect, i.Question.Score));
            }).ToList());
        await workspace.RunGradingAsync(template, timeoutEngine, settingsStore.Load(), null, CancellationToken.None);

        Assert.NotNull(workspace.LastGradingSummary);
        Assert.Equal(1, workspace.LastGradingSummary!.TimeoutCount);
        Assert.True(workspace.LastGradingSummary.HasTimeoutErrors);

        // 2. 模拟导出后批次进入 Committed 锁定态：未解锁前 regrade_targets 应给出清晰的解锁提示
        workspace.MarkCommitted();
        Assert.True(workspace.CanReopenForEditing);

        var fixedEngine = new CallbackBatchEngine((items, _) =>
            items.Select(i => new GradingBatchResult(i.PageId, i.Question.Id,
                new GradingResult(GradingVerdict.Correct, "42", "42", "42", 0.97, "补批成功", "vision-v1", DateTimeOffset.UtcNow, i.Question.Rect, i.Question.Score))).ToList());
        var executor = new MasterAgentToolExecutor(
            workspace, settingsStore, templateStore, _ => fixedEngine,
            _ => new TrackingRosterReader(_ => RosterMatchReading.Empty("vision-v1")), () => { });

        var lockedOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("locked", "regrade_targets", """{"verdictFilter":"timeout"}"""),
            CancellationToken.None);
        Assert.False(lockedOutcome.Success);
        Assert.Contains("重新打开编辑", lockedOutcome.JsonPayload);

        // 3. 重新打开编辑后再补批：结果写回且顶部 LastGradingSummary 横幅实时清零超时计数
        workspace.ReopenForEditing();
        Assert.Equal(HomeworkBatchState.Editing, workspace.Batch.State);
        Assert.False(workspace.CanReopenForEditing);

        var regradeOutcome = await executor.ExecuteAsync(
            new MasterAgentToolCall("regrade", "regrade_targets", """{"verdictFilter":"timeout"}"""),
            CancellationToken.None);
        Assert.True(regradeOutcome.Success);
        Assert.Equal(GradingVerdict.Correct, workspace.Batch.Pages.Single(p => p.Id == p1.Id).Grading!["2"].Verdict);
        Assert.NotNull(workspace.LastGradingSummary);
        Assert.Equal(0, workspace.LastGradingSummary!.TimeoutCount);
        Assert.Equal(0, workspace.LastGradingSummary.TotalServiceErrorCount);
        Assert.False(workspace.LastGradingSummary.HasTimeoutErrors);
        Assert.Equal(4, workspace.LastGradingSummary.Breakdown.Correct);

        // 4. 已放弃批次仍不可重新打开编辑
        var abandoned = HomeworkBatch.Create("已放弃批次");
        abandoned.Abandon();
        Assert.Throws<HomeworkException>(() => abandoned.ReopenForEditing());
        Assert.NotNull(p2);
    }

    private sealed class CallbackBatchEngine(
        Func<IReadOnlyList<GradingBatchItem>, GradingAnswerSource, IReadOnlyList<GradingBatchResult>> handler)
        : IGradingEngine
    {
        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token) =>
            Task.FromResult(handler([new GradingBatchItem(Guid.Empty, 1, question, crop)], source)[0].Result);

        public Task<IReadOnlyList<GradingBatchResult>> GradeBatchAsync(
            IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source, CancellationToken token) =>
            Task.FromResult(handler(items, source));
    }
}
