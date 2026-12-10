using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Persistence;
using PaperCraft.App;
using PaperCraft.App.Agent;
using PaperCraft.Core;
using SkiaSharp;
using TeachCraft.Core.Integrations;
using TeachCraft.Mcp;

namespace TeachCraft.Tests;

public sealed class PaperCraftAgentAndMcpTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "PaperCraftAgentTests", Guid.NewGuid().ToString("N"));

    public PaperCraftAgentAndMcpTests()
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

    private sealed class InProcessPaperCraftLiveClient(PaperCraftViewModel vm) : IHomeworkLiveClient
    {
        private readonly PaperCraftAgentToolExecutor _exec = new(vm);

        public async Task<HomeworkLiveResponse?> TrySendAsync(HomeworkLiveRequest request, CancellationToken token)
        {
            if (request.Action == HomeworkLiveActions.PaperCraftGetState)
            {
                var ov = _exec.BuildOverviewJson();
                if (request.Payload?["includeQuestions"]?.GetValue<bool>() == true)
                {
                    var lr = await _exec.ExecuteAsync("list_questions", request.Payload, token);
                    if (JsonNode.Parse(lr.JsonPayload) is JsonObject lo && lo["questions"] is JsonArray qs)
                        ov["questions"] = qs.DeepClone();
                }
                return new HomeworkLiveResponse(true, "ok", "ok", ov);
            }

            if (request.Action == HomeworkLiveActions.PaperCraftExecuteTool)
            {
                var toolName = request.Payload!["toolName"]!.GetValue<string>();
                var toolArgs = request.Payload["arguments"] as JsonObject ?? new JsonObject();
                var res = await _exec.ExecuteAsync(toolName, toolArgs, token);
                var data = JsonNode.Parse(res.JsonPayload) as JsonObject;
                return new HomeworkLiveResponse(res.Success, res.Success ? "ok" : "error", res.BadgeDetail, data);
            }

            if (request.Action == HomeworkLiveActions.PaperCraftInspectPreview)
            {
                PaperPreviewKind? kind = null;
                if (request.Payload?["previewKind"]?.GetValue<string>() is { } ks && Enum.TryParse<PaperPreviewKind>(ks, true, out var pk))
                    kind = pk;
                ExamAnswerCardStyle? style = null;
                if (request.Payload?["answerCardStyle"]?.GetValue<string>() is { } ss && Enum.TryParse<ExamAnswerCardStyle>(ss, true, out var cs))
                    style = cs;
                int? page = request.Payload?["pageNumber"]?.GetValue<int>();
                var maxEdge = request.Payload?["maxEdge"]?.GetValue<int>() ?? 1200;
                var (png, cur, total, w, h) = vm.CapturePreviewPagePng(kind, page, style, maxEdge);
                if (png is null)
                    return new HomeworkLiveResponse(false, "empty", "空试卷");
                return new HomeworkLiveResponse(true, "ok", "ok", new JsonObject
                {
                    ["previewKind"] = vm.PreviewKind.ToString(),
                    ["answerCardStyle"] = vm.AnswerCardStyle.ToString(),
                    ["pageNumber"] = cur,
                    ["totalPages"] = total,
                    ["width"] = w,
                    ["height"] = h,
                    ["imageBase64"] = Convert.ToBase64String(png),
                });
            }

            return null;
        }
    }

    private static byte[] MakePng()
    {
        using var bmp = new SKBitmap(160, 100);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.White);
            using var p = new SKPaint { Color = SKColors.Black, StrokeWidth = 3, Style = SKPaintStyle.Stroke };
            c.DrawRect(20, 20, 120, 60, p);
        }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Png, 95).ToArray();
    }

    private static ParsedExamPaper MakeSamplePaper()
    {
        var diagram = MakePng();
        var meta = new[] { new ParsedExamImage(diagram, 120, 75) };
        var blocks = new ExamContentBlock[]
        {
            new ExamTextBlock("请用力的示意图画出物块受到的重力。"),
            new ExamImageBlock(meta, "第 3 题图"),
        };
        return new ParsedExamPaper(null, "物理测试卷", "", [
            new ParsedExamQuestion("1", "一、单选题", "单选第1题（ ）", "A.1 B.2 C.3 D.4", "A", null, 3d, ParsedQuestionKind.SingleChoice),
            new ParsedExamQuestion("2", "二、填空题", "电阻为 ________ Ω。", null, null, null, 4d, ParsedQuestionKind.FillBlank),
            new ParsedExamQuestion("3", "三、作图题", "请用力的示意图画出物块受到的重力。", null, "略", null, 4d, ParsedQuestionKind.ShortAnswer, [diagram], meta, blocks),
            new ParsedExamQuestion("4", "四、计算题", "求通过电阻的电流。", null, null, null, 8d, ParsedQuestionKind.ShortAnswer),
        ], []);
    }

    private string CreateSampleDocx()
    {
        var path = Path.Combine(_root, "sample.docx");
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new Body();
        body.Append(
            P("八年级物理随堂小测"),
            P("一、单选题"),
            P("1. 声音在空气中传播的速度约为（ ）"),
            P("A. 340m/s    B. 1500m/s    C. 3000m/s    D. 0m/s"),
            P("【答案】A"),
            P("二、填空题"),
            P("2. 光在真空中的传播速度为 ________ m/s，电功率单位是 ________。"),
            P("三、计算题"),
            P("3. 已知电阻 R=10Ω，电流 I=0.5A，求电压 U。"));
        main.Document = new Document(body);
        main.Document.Save();
        return path;

        static Paragraph P(string text) => new(new Run(new Text(text)));
    }

    [Fact]
    public async Task ToolExecutor_SupportsFullEditingSettingsExportSync_AndUndoStack()
    {
        var tplStore = new FileGradingTemplateStore(Path.Combine(_root, "templates"));
        using var vm = new PaperCraftViewModel(tplStore);
        vm.ApplyParsedPaper(MakeSamplePaper());
        var exec = new PaperCraftAgentToolExecutor(vm);

        // 1) 概况诊断：2、4 缺答案，3 会在答题卡印附图
        var ovRes = await exec.ExecuteAsync("get_paper_overview", "{}", CancellationToken.None);
        Assert.True(ovRes.Success);
        var ov = JsonNode.Parse(ovRes.JsonPayload)!.AsObject();
        Assert.Equal(4, ov["questionCount"]!.GetValue<int>());
        Assert.Equal(2, ov["diagnostics"]!["missingAnswerCount"]!.GetValue<int>());
        Assert.Contains("3", ov["diagnostics"]!["answerCardDiagramIds"]!.AsArray().Select(n => n!.GetValue<string>()));

        // 2) 只改分值与答案时不破坏第 3 题的 ContentBlocks（含图注）
        var updRes = await exec.ExecuteAsync("update_questions", """
            {"updates":[
              {"questionId":"2","answer":"10"},
              {"questionId":"3","score":6}
            ],"reason":"补第2题答案并调第3题分值"}
            """, CancellationToken.None);
        Assert.True(updRes.Success);
        Assert.True(updRes.IsUndoableMutation);
        Assert.Equal("10", vm.Questions[1].Answer);
        Assert.Equal(6d, vm.Questions[2].Score);
        Assert.NotNull(vm.Questions[2].ToQuestion().ContentBlocks);
        Assert.Equal(1, vm.UndoCount);

        // 3) 批量改大题名
        var renRes = await exec.ExecuteAsync("rename_section", """
            {"questionIds":["4"],"toSection":"四、综合计算题"}
            """, CancellationToken.None);
        Assert.True(renRes.Success);
        Assert.Equal("四、综合计算题", vm.Questions[3].SectionTitle);

        // 4) 新增、移动、顺排、删除
        var addRes = await exec.ExecuteAsync("add_question", """
            {"id":"99","sectionTitle":"四、综合计算题","kind":"ShortAnswer","score":10,"stem":"新增计算题。","afterQuestionId":"3"}
            """, CancellationToken.None);
        Assert.True(addRes.Success);
        Assert.Equal(5, vm.Questions.Count);
        Assert.Equal("99", vm.Questions[3].Id);

        var renumRes = await exec.ExecuteAsync("reorder_or_renumber_questions", """
            {"renumberFrom":1}
            """, CancellationToken.None);
        Assert.True(renumRes.Success);
        Assert.Equal(["1", "2", "3", "4", "5"], vm.Questions.Select(q => q.Id).ToArray());

        var rmRes = await exec.ExecuteAsync("remove_questions", """
            {"questionIds":["4"],"renumber":true}
            """, CancellationToken.None);
        Assert.True(rmRes.Success);
        Assert.Equal(4, vm.Questions.Count);

        // 5) 批量调整设置（切换智学网 10 位考号 + 宽全角括号 + 自动切到答题卡预览）
        var setRes = await exec.ExecuteAsync("update_settings", """
            {"mainTitle":"八年级物理期中卷","choiceParenthesisStyle":"WideFullwidth","answerCardStyle":"Zhixuewang","zhixueLayout":"OneColumnA4","zhixueExamIdDigits":10,"zhixueShowTopReportBannerAndQr":false,"pdfDpi":600}
            """, CancellationToken.None);
        Assert.True(setRes.Success);
        Assert.Equal("八年级物理期中卷", vm.MainTitle);
        Assert.Equal(ChoiceParenthesisStyle.WideFullwidth, vm.ChoiceParenthesisStyle);
        Assert.Equal(ExamAnswerCardStyle.Zhixuewang, vm.AnswerCardStyle);
        Assert.Equal(ZhixueCardLayout.OneColumnA4, vm.ZhixueLayout);
        Assert.Equal(10, vm.ZhixueExamIdDigits);
        Assert.False(vm.ZhixueShowTopReportBannerAndQr);
        Assert.Equal(PaperPreviewKind.AnswerCard, vm.PreviewKind);

        // 6) 导出成品与同步到辑册
        var outDir = Path.Combine(_root, "export");
        var expRes = await exec.ExecuteAsync("export_or_sync_paper", new JsonObject
        {
            ["action"] = "export",
            ["outputDirectory"] = outDir,
        }, CancellationToken.None);
        Assert.True(expRes.Success);
        Assert.True(Directory.GetFiles(outDir, "*.pdf").Length >= 2);

        var syncRes = await exec.ExecuteAsync("export_or_sync_paper", """{"action":"sync_homework","asAnswerCardMode":true}""", CancellationToken.None);
        Assert.True(syncRes.Success);
        Assert.Single(tplStore.List());

        // 7) 撤销上一步设置修改
        var undoRes = await exec.ExecuteAsync("undo_last_change", "{}", CancellationToken.None);
        Assert.True(undoRes.Success);
        Assert.Equal("物理测试卷", vm.MainTitle);
        Assert.Equal(ExamAnswerCardStyle.ByPaperOrder, vm.AnswerCardStyle);
    }

    [Fact]
    public async Task Orchestrator_HandlesNoopGate_DirectWrite_AndConfirmBeforeMutation()
    {
        using var vm = new PaperCraftViewModel(new FileGradingTemplateStore(Path.Combine(_root, "tpl2")));
        vm.ApplyParsedPaper(MakeSamplePaper());
        var exec = new PaperCraftAgentToolExecutor(vm);

        // 1) 未配置 AI 时零联网并返回友好提示
        var disabledStore = new MemorySettingsStore(HomeworkGradingSettings.Default);
        var noopOrch = new PaperCraftAgentOrchestrator(vm, disabledStore, _ => new NoopMasterAgentLlmClient(), exec);
        var h0 = new List<MasterAgentChatMessage> { new("user", "改成智学网样式") };
        var r0 = await noopOrch.RunTurnAsync(h0, false, null, null, CancellationToken.None);
        Assert.Contains("AI 设置", r0.AssistantText);
        Assert.Contains("WorkBuddy", r0.AssistantText);
        Assert.Equal(ExamAnswerCardStyle.ByPaperOrder, vm.AnswerCardStyle);

        // 2) 写前确认模式：先暂停等待批准，批准后再写入并续跑回复
        var enabledStore = new MemorySettingsStore(new HomeworkGradingSettings(Enabled: true, BaseUrl: "https://example.invalid/v1", Model: "test-model", ApiKey: "sk-test"));
        var fakeLlm = new FakeLlmClient(
            new MasterAgentModelTurn(
                null,
                [new MasterAgentToolCall("c1", "update_settings", """{"answerCardStyle":"Zhixuewang","zhixueExamIdDigits":9}""")],
                Reasoning: "老师需要切到智学网 9 位考号。"),
            new MasterAgentModelTurn("已切换为智学网样式（9 位考号），可随时点撤销回退。", []));

        var orch = new PaperCraftAgentOrchestrator(vm, enabledStore, _ => fakeLlm, exec);
        var history = new List<MasterAgentChatMessage> { new("user", "切到智学网 9 位考号") };
        var paused = await orch.RunTurnAsync(history, requireConfirmBeforeMutation: true, null, null, CancellationToken.None);
        Assert.NotNull(paused.PendingApproval);
        Assert.Equal(ExamAnswerCardStyle.ByPaperOrder, vm.AnswerCardStyle); // 批准前绝未修改

        var resumed = await orch.ResumeApprovedToolsAsync(history, paused.PendingApproval!, true, null, null, CancellationToken.None);
        Assert.Null(resumed.PendingApproval);
        Assert.True(resumed.HasUndoableMutation);
        Assert.Equal(ExamAnswerCardStyle.Zhixuewang, vm.AnswerCardStyle);
        Assert.Equal(9, vm.ZhixueExamIdDigits);
        Assert.Contains("9 位考号", resumed.AssistantText);
        Assert.Equal(2, fakeLlm.CallCount);
    }

    [Fact]
    public async Task WorkBuddyMcp_PaperCraftTools_WorkInLiveAndOfflineModes_AndSkillIncludesThem()
    {
        // 1) 内嵌 WorkBuddy SKILL.md 包含成卷协同章节
        var skill = WorkBuddyIntegrator.ReadEmbeddedSkillMarkdown();
        Assert.Contains("papercraft_get_paper", skill, StringComparison.Ordinal);
        Assert.Contains("papercraft_inspect_preview", skill, StringComparison.Ordinal);
        Assert.Contains("papercraft_edit_questions", skill, StringComparison.Ordinal);

        // 2) Live IPC 端到端：查概况 -> 改题 -> 改智学网设置 -> 内存看图（有效 PNG）-> 撤销
        var tplDir = Path.Combine(_root, "mcp-tpl");
        using var vm = new PaperCraftViewModel(new FileGradingTemplateStore(tplDir));
        vm.ApplyParsedPaper(MakeSamplePaper());
        var liveEnv = new TeachCraftMcpEnvironment(
            Path.Combine(_root, "batches"),
            tplDir,
            Path.Combine(_root, "scan.json"),
            LiveClient: new InProcessPaperCraftLiveClient(vm));
        var tools = TeachCraftMcpTools.BuildAll(liveEnv).ToDictionary(t => t.Name, StringComparer.Ordinal);

        Assert.Contains("papercraft_get_paper", tools.Keys);
        Assert.Contains("papercraft_import_paper", tools.Keys);
        Assert.Contains("papercraft_edit_questions", tools.Keys);
        Assert.Contains("papercraft_update_settings", tools.Keys);
        Assert.Contains("papercraft_inspect_preview", tools.Keys);
        Assert.Contains("papercraft_export_or_sync", tools.Keys);

        var getRes = await tools["papercraft_get_paper"].Handler(new JsonObject { ["includeQuestions"] = true }, CancellationToken.None);
        Assert.False(getRes.IsError);
        var getJson = JsonNode.Parse(getRes.Text)!.AsObject();
        Assert.Equal(4, getJson["questionCount"]!.GetValue<int>());
        Assert.Equal(4, getJson["questions"]!.AsArray().Count);

        var editRes = await tools["papercraft_edit_questions"].Handler(
            JsonNode.Parse("""{"operation":"update","updates":[{"questionId":"4","score":12,"answer":"0.5A"}]}""")!.AsObject(),
            CancellationToken.None);
        Assert.False(editRes.IsError);
        Assert.Equal(12d, vm.Questions[3].Score);
        Assert.Equal("0.5A", vm.Questions[3].Answer);

        var setRes = await tools["papercraft_update_settings"].Handler(
            JsonNode.Parse("""{"answerCardStyle":"Zhixuewang","zhixueExamIdDigits":10}""")!.AsObject(),
            CancellationToken.None);
        Assert.False(setRes.IsError);
        Assert.Equal(ExamAnswerCardStyle.Zhixuewang, vm.AnswerCardStyle);
        Assert.Equal(10, vm.ZhixueExamIdDigits);

        var previewRes = await tools["papercraft_inspect_preview"].Handler(
            JsonNode.Parse("""{"previewKind":"AnswerCard","pageNumber":1,"maxEdge":1000}""")!.AsObject(),
            CancellationToken.None);
        Assert.False(previewRes.IsError);
        Assert.NotNull(previewRes.Images);
        Assert.Single(previewRes.Images!);
        Assert.Equal("image/png", previewRes.Images![0].MimeType);
        var pngBytes = Convert.FromBase64String(previewRes.Images![0].Base64Data);
        Assert.True(pngBytes.Length > 200);
        Assert.Equal(0x89, pngBytes[0]);
        Assert.Equal((byte)'P', pngBytes[1]);

        var undoRes = await tools["papercraft_export_or_sync"].Handler(
            new JsonObject { ["action"] = "undo" }, CancellationToken.None);
        Assert.False(undoRes.IsError);
        Assert.Equal(ExamAnswerCardStyle.ByPaperOrder, vm.AnswerCardStyle);

        // 3) 离线 filePath 回退（无桌面窗口）
        var docxPath = CreateSampleDocx();
        var offlineEnv = new TeachCraftMcpEnvironment(
            Path.Combine(_root, "batches2"),
            Path.Combine(_root, "tpl-off"),
            Path.Combine(_root, "scan2.json"),
            LiveClient: NoopHomeworkLiveClient.Instance);
        var offTools = TeachCraftMcpTools.BuildAll(offlineEnv).ToDictionary(t => t.Name, StringComparer.Ordinal);

        var offGet = await offTools["papercraft_get_paper"].Handler(new JsonObject { ["filePath"] = docxPath }, CancellationToken.None);
        Assert.False(offGet.IsError);
        Assert.Equal(3, JsonNode.Parse(offGet.Text)!["questionCount"]!.GetValue<int>());

        var offPreview = await offTools["papercraft_inspect_preview"].Handler(
            new JsonObject { ["filePath"] = docxPath, ["previewKind"] = "AnswerCard", ["maxEdge"] = 800 },
            CancellationToken.None);
        Assert.False(offPreview.IsError);
        Assert.Single(offPreview.Images!);

        var offExportDir = Path.Combine(_root, "off-export");
        var offExport = await offTools["papercraft_export_or_sync"].Handler(
            new JsonObject { ["action"] = "export", ["filePath"] = docxPath, ["outputDirectory"] = offExportDir, ["pdfDpi"] = 300 },
            CancellationToken.None);
        Assert.False(offExport.IsError);
        Assert.True(Directory.GetFiles(offExportDir, "*.pdf").Length >= 2);
    }

    [Fact]
    public void HttpMasterAgentLlmClient_ParseSsePayload_StreamsReasoningInlineThinkTextAndToolCalls()
    {
        var sse = string.Join('\n', [
            """data: {"choices":[{"delta":{"reasoning_content":"先检查"}}]}""",
            """data: {"choices":[{"delta":{"reasoning_content":"当前大题分组"}}]}""",
            """data: {"choices":[{"delta":{"content":"<think>再确认考号位数</think>好的，我来调整。"}}]}""",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"update_","arguments":"{\"answerCardStyle\":"}}]}}]}""",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"settings","arguments":"\"Zhixuewang\",\"zhixueExamIdDigits\":10}"}}]}}]}""",
            "data: [DONE]",
        ]);

        var reasoningChunks = new List<string>();
        var textChunks = new List<string>();
        var turn = HttpMasterAgentLlmClient.ParseSsePayload(sse, d =>
        {
            if (!string.IsNullOrEmpty(d.ReasoningDelta)) reasoningChunks.Add(d.ReasoningDelta);
            if (!string.IsNullOrEmpty(d.TextDelta)) textChunks.Add(d.TextDelta);
        });

        Assert.Equal("先检查当前大题分组再确认考号位数", string.Concat(reasoningChunks));
        Assert.Equal("好的，我来调整。", string.Concat(textChunks));
        Assert.Equal("先检查当前大题分组再确认考号位数", turn.Reasoning);
        Assert.Equal("好的，我来调整。", turn.Text);
        Assert.Single(turn.ToolCalls);
        Assert.Equal("call_1", turn.ToolCalls[0].CallId);
        Assert.Equal("update_settings", turn.ToolCalls[0].Name);
        Assert.Contains("Zhixuewang", turn.ToolCalls[0].ArgumentsJson);
    }

    [Fact]
    public void AgentTurnViewModel_AutoExpandsActiveStep_AndAutoCollapsesPreviousAndCompletedSteps()
    {
        var turn = new PaperCraftTurnViewModel(isUser: false, text: string.Empty, isRunning: true);
        // 刚发送消息 / 模型尚未响应前，不提前展开思考详情
        Assert.False(turn.HasThinkingSteps);
        Assert.False(turn.IsThinkingExpanded);

        // 即使先占位一条空思考步骤，未输出真实思考内容前也保持收起
        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 1, Kind: "reasoning", Title: "第 1 轮深度思考", Content: "   ",
            TimeLabel: "10:00:00", StepId: "r1-think", Status: "running"));
        Assert.False(turn.IsThinkingExpanded);
        Assert.False(turn.ThinkingSteps[0].IsBodyExpanded);

        // 1) 模型开始输出真实思考内容：工作流与思考详情自动展开
        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 1, Kind: "reasoning", Title: "第 1 轮深度思考", Content: "正在分析第 23、24 题…",
            TimeLabel: "10:00:01", StepId: "r1-think", Status: "running"));
        Assert.Single(turn.ThinkingSteps);
        Assert.True(turn.IsThinkingExpanded);
        Assert.True(turn.ThinkingSteps[0].IsBodyExpanded);

        // 2) 进入工具调用：前一步思考自动收起，当前工具详情与参数自动展开
        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 1, Kind: "reasoning", Title: "第 1 轮深度思考", Content: "需要把 23、24 归入实验探究题。",
            TimeLabel: "10:00:02", StepId: "r1-think", Status: "done", DurationMs: 420));
        Assert.False(turn.ThinkingSteps[0].IsBodyExpanded);

        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 1, Kind: "tool", Title: "重命名/归并大题", Content: "正在执行…",
            TimeLabel: "10:00:02", StepId: "r1-tool", Status: "running",
            ToolName: "rename_section", ToolArgumentsJson: """{"toSection":"五、实验探究题"}"""));
        Assert.Equal(2, turn.ThinkingSteps.Count);
        Assert.False(turn.ThinkingSteps[0].IsBodyExpanded);
        Assert.True(turn.ThinkingSteps[1].IsToolDetailOpen);
        Assert.True(turn.ThinkingSteps[1].IsIoExpanded);

        // 3) 工具结束并进入第 2 轮思考：工具卡自动收起，新思考卡展开
        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 1, Kind: "tool", Title: "重命名/归并大题", Content: "2 题 → 五、实验探究题",
            TimeLabel: "10:00:03", StepId: "r1-tool", Status: "done", DurationMs: 28,
            ToolName: "rename_section", ToolArgumentsJson: """{"toSection":"五、实验探究题"}""", ToolResultJson: """{"ok":true}"""));
        Assert.False(turn.ThinkingSteps[1].IsToolDetailOpen);

        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 2, Kind: "reasoning", Title: "第 2 轮深度思考", Content: "准备总结结果…",
            TimeLabel: "10:00:03", StepId: "r2-think", Status: "running"));
        Assert.False(turn.ThinkingSteps[1].IsToolDetailOpen);
        Assert.True(turn.ThinkingSteps[2].IsBodyExpanded);

        // 4) 整轮完成：全部步骤及外层工作流面板自动收起
        turn.Complete(new PaperCraftAgentRunResult("已完成修改。", [], TotalDurationMs: 1200, TotalRounds: 2));
        Assert.False(turn.IsRunning);
        Assert.False(turn.IsThinkingExpanded);
        Assert.All(turn.ThinkingSteps, s => Assert.False(s.IsBodyExpanded || s.IsIoExpanded));

        // 5) 老师手动点击可重新展开复看
        turn.ToggleThinking();
        Assert.True(turn.IsThinkingExpanded);
        turn.ThinkingSteps[1].ToggleDetails();
        Assert.True(turn.ThinkingSteps[1].IsToolDetailOpen);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            Calls++;
            return responder(request, Calls);
        }
    }

    [Fact]
    public async Task HttpMasterAgentLlmClient_NetworkError_IncludesChineseExplanationRawErrorAndNoSecretLeak()
    {
        const string secretKey = "custom-top-secret-token-xyz987";
        using var handler = new StubHttpHandler((_, _) =>
            throw new HttpRequestException(
                $"Connect failed with Bearer {secretKey}",
                new SocketException((int)SocketError.ConnectionRefused)));
        using var client = new HttpMasterAgentLlmClient(
            new GradingEngineOptions("http://127.0.0.1:11434/v1", "cn:hy4flash-free", secretKey, 15, 1600, 0.2, string.Empty),
            handler,
            retryBaseDelay: TimeSpan.FromMilliseconds(1));

        var ex = await Assert.ThrowsAsync<HomeworkException>(() =>
            client.StreamCompleteAsync([new MasterAgentChatMessage("user", "体检整卷")], [], null, CancellationToken.None));

        Assert.Equal(3, handler.Calls); // 明显不可达错误不重复叠加 3 次非流式重试
        Assert.Contains("原因解释", ex.UserFacingMessage);
        Assert.Contains("拒绝连接", ex.UserFacingMessage);
        Assert.Contains("Ollama", ex.UserFacingMessage);
        Assert.Contains("原始报错", ex.UserFacingMessage);
        Assert.Contains("ConnectionRefused", ex.UserFacingMessage);
        Assert.Contains("127.0.0.1:11434/v1/chat/completions", ex.UserFacingMessage);
        Assert.DoesNotContain(secretKey, ex.UserFacingMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpMasterAgentLlmClient_HttpStatusHtmlAndSseErrors_ExplainInChineseAndRedactSecrets()
    {
        const string secretKey = "sk-secret-key-9988776655";
        var opts = new GradingEngineOptions("https://relay.example.test/v1", "cn:hy4flash-free", secretKey, 15, 1600, 0.2, string.Empty);

        // 1) HTTP 401 + 服务端错误体里误带密钥 → 中文解释 + 脱敏后的服务端报错
        using (var h401 = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                "{\"error\":{\"type\":\"auth_error\",\"code\":\"invalid_key\",\"message\":\"Invalid token " + secretKey + " for user\"}}",
                Encoding.UTF8, "application/json"),
        }))
        using (var c401 = new HttpMasterAgentLlmClient(opts, h401, TimeSpan.FromMilliseconds(1)))
        {
            var ex = await Assert.ThrowsAsync<HomeworkException>(() =>
                c401.StreamCompleteAsync([new MasterAgentChatMessage("user", "hi")], [], null, CancellationToken.None));
            Assert.Equal(1, h401.Calls);
            Assert.Contains("HTTP 401", ex.UserFacingMessage);
            Assert.Contains("API Key 无效", ex.UserFacingMessage);
            Assert.Contains("invalid_key", ex.UserFacingMessage);
            Assert.DoesNotContain(secretKey, ex.UserFacingMessage, StringComparison.Ordinal);
        }

        // 2) HTTP 200 但返回 HTML 错误页 → 中文解释 + 网页摘要
        using (var hHtml = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body><h1>502 Bad Gateway</h1><p>nginx</p></body></html>", Encoding.UTF8, "text/html"),
        }))
        using (var cHtml = new HttpMasterAgentLlmClient(opts, hHtml, TimeSpan.FromMilliseconds(1)))
        {
            var ex = await Assert.ThrowsAsync<HomeworkException>(() =>
                cHtml.CompleteAsync([new MasterAgentChatMessage("user", "hi")], [], CancellationToken.None));
            Assert.Contains("无法解析为 JSON", ex.UserFacingMessage);
            Assert.Contains("502 Bad Gateway", ex.UserFacingMessage);
        }

        // 3) SSE 流中返回 error JSON → 中文解释 + 服务端报错且脱敏
        var sseErrEx = Assert.Throws<HomeworkException>(() =>
            HttpMasterAgentLlmClient.ParseSsePayload(
                "data: {\"error\":{\"type\":\"rate_limit\",\"message\":\"quota exceeded for " + secretKey + "\"}}",
                apiKeyToRedact: secretKey));
        Assert.Contains("流式输出中途报错", sseErrEx.UserFacingMessage);
        Assert.Contains("quota exceeded", sseErrEx.UserFacingMessage);
        Assert.DoesNotContain(secretKey, sseErrEx.UserFacingMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpMasterAgentLlmClient_StreamUnsupportedOrDropped_FallsBackToNonStreamingOnce()
    {
        var opts = new GradingEngineOptions("https://relay.example.test/v1", "cn:hy4flash-free", "sk-test-1234567890", 15, 1600, 0.2, string.Empty);
        using var handler = new StubHttpHandler((_, call) =>
        {
            if (call == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"stream mode is not supported for this channel"}}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"非流式回退成功。"}}]}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpMasterAgentLlmClient(opts, handler, TimeSpan.FromMilliseconds(1));
        var streamedText = new StringBuilder();
        var turn = await client.StreamCompleteAsync(
            [new MasterAgentChatMessage("user", "hi")], [], d => { if (d.TextDelta is not null) streamedText.Append(d.TextDelta); }, CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.Contains("\"stream\":true", handler.Bodies[0]);
        Assert.DoesNotContain("\"stream\":true", handler.Bodies[1]);
        Assert.Equal("非流式回退成功。", turn.Text);
        Assert.Equal("非流式回退成功。", streamedText.ToString());
    }

    [Fact]
    public void AgentTurnViewModel_Fail_TransitionsRunningStepToError_AndUpdatesWorkflowHeader()
    {
        var turn = new PaperCraftTurnViewModel(isUser: false, text: string.Empty, isRunning: true);
        turn.UpsertStep(new PaperCraftAgentStep(
            Round: 1, Kind: "reasoning", Title: "第 1 轮深度思考", Content: "正在分析…",
            TimeLabel: "16:41:53", StepId: "r1-think", Status: "running"));
        Assert.True(turn.ThinkingSteps[0].IsRunning);

        turn.Fail("**无法连接到模型服务**\n\n- **原因解释**：连接被远端重置。\n- **原始报错**：`SocketException`");

        Assert.False(turn.IsRunning);
        Assert.True(turn.IsError);
        Assert.False(turn.ShowWorkflowSuccessIcon);
        Assert.True(turn.ShowWorkflowErrorIcon);
        Assert.True(turn.ShowCopyErrorButton);
        Assert.StartsWith("执行中断", turn.ThinkingToggleLabel);
        Assert.False(turn.IsThinkingExpanded);

        var step = Assert.Single(turn.ThinkingSteps);
        Assert.False(step.IsRunning);
        Assert.True(step.IsError);
        Assert.Equal("中断", step.KindBadgeText);
        Assert.Equal("✕", step.ReasoningGlyph);
        Assert.Equal(string.Empty, step.DurationText);
    }

    private sealed class GatedStreamingLlmClient(
        Func<Action<MasterAgentStreamDelta>?, CancellationToken, Task<MasterAgentModelTurn>> streamFunc) : IMasterAgentLlmClient
    {
        public Task<MasterAgentModelTurn> CompleteAsync(
            IReadOnlyList<MasterAgentChatMessage> messages,
            IReadOnlyList<MasterAgentToolSpec> tools,
            CancellationToken token) => streamFunc(null, token);

        public Task<MasterAgentModelTurn> StreamCompleteAsync(
            IReadOnlyList<MasterAgentChatMessage> messages,
            IReadOnlyList<MasterAgentToolSpec> tools,
            Action<MasterAgentStreamDelta>? onDelta,
            CancellationToken token) => streamFunc(onDelta, token);
    }

    [Fact]
    public async Task AgentViewModel_StaysCollapsedWhileWaitingForModel_AndExpandsOnlyWhenReasoningArrives()
    {
        using var paperVm = new PaperCraftViewModel(new FileGradingTemplateStore(Path.Combine(_root, "tpl-wait")));
        paperVm.ApplyParsedPaper(MakeSamplePaper());
        var settingsStore = new MemorySettingsStore(new HomeworkGradingSettings(
            Enabled: true, BaseUrl: "https://example.invalid/v1", Model: "test-reasoner", ApiKey: "sk-test-1234567890"));

        var requestSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReasoning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reasoningEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var gatedClient = new GatedStreamingLlmClient(async (onDelta, ct) =>
        {
            requestSent.TrySetResult();
            await allowReasoning.Task.WaitAsync(ct);
            onDelta?.Invoke(new MasterAgentStreamDelta(ReasoningDelta: "先核对 4 道题的大题分组与总分。"));
            reasoningEmitted.TrySetResult();
            await allowFinish.Task.WaitAsync(ct);
            onDelta?.Invoke(new MasterAgentStreamDelta(TextDelta: "整卷共 4 题，总分 19 分。"));
            return new MasterAgentModelTurn("整卷共 4 题，总分 19 分。", [], Reasoning: "先核对 4 道题的大题分组与总分。");
        });

        using var agentVm = new PaperCraftAgentViewModel(
            paperVm,
            settingsStore,
            _ => gatedClient,
            runToolOnUiAsync: action => { action(); return Task.CompletedTask; },
            postToUi: action => action(),
            minToolStepVisibleMs: 0);

        var sendTask = agentVm.SendAsync("帮我体检整卷");
        await requestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var liveTurn = Assert.IsType<PaperCraftTurnViewModel>(agentVm.Messages.Last());
        // 刚发消息、模型尚未响应：不插入占位思考步骤，也不展开思考详情
        Assert.True(liveTurn.IsRunning);
        Assert.False(liveTurn.HasThinkingSteps);
        Assert.False(liveTurn.IsThinkingExpanded);

        // 模型输出首段思考后：立即出现思考步骤并自动展开详情
        allowReasoning.TrySetResult();
        await reasoningEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(liveTurn.HasThinkingSteps);
        Assert.True(liveTurn.IsThinkingExpanded);
        var thinkStep = Assert.Single(liveTurn.ThinkingSteps);
        Assert.True(thinkStep.IsRunning);
        Assert.True(thinkStep.IsBodyExpanded);
        Assert.Contains("先核对", thinkStep.Content);

        // 完成后全部自动收起
        allowFinish.TrySetResult();
        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(liveTurn.IsRunning);
        Assert.False(liveTurn.IsThinkingExpanded);
        Assert.False(thinkStep.IsBodyExpanded);

        // 若模型尚未输出任何思考就报错：不残留空工作流抽屉，只呈现干净的报错卡片
        var failClient = new GatedStreamingLlmClient((_, _) =>
            throw new HomeworkException("**无法连接到模型服务**\n\n- **原因解释**：连接失败。"));
        using var failAgentVm = new PaperCraftAgentViewModel(
            paperVm,
            settingsStore,
            _ => failClient,
            runToolOnUiAsync: action => { action(); return Task.CompletedTask; },
            postToUi: action => action(),
            minToolStepVisibleMs: 0);
        await failAgentVm.SendAsync("测试连接异常");
        var errTurn = failAgentVm.Messages.Last();
        Assert.True(errTurn.IsError);
        Assert.False(errTurn.HasThinking);
        Assert.False(errTurn.IsThinkingExpanded);
        Assert.True(errTurn.ShowCopyErrorButton);
    }
}
