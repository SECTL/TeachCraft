using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Homework.App;
using Homework.App.Agent;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Core.Cloud;

namespace TeachCraft.Tests;

/// <summary>
/// 「布置作业」答题卡模式验收：模型数据序列化兼容、答题卡 Prompt 与引擎上下文透传、
/// 原卷识读解析与一键对齐、Workspace / MasterAgent 全链路透传与 UI 接入。
/// 全部使用合成内存数据或本地 Fake Handler，零网络调用。
/// </summary>
public sealed class HomeworkAnswerCardTests
{
    private sealed class TempTemplateStore : IDisposable
    {
        public TempTemplateStore()
        {
            Root = Path.Combine(Path.GetTempPath(), "tc-answercard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Store = new FileGradingTemplateStore(Root);
        }

        public string Root { get; }
        public FileGradingTemplateStore Store { get; }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        private readonly string _replyJson;
        public string? LastRequestBody { get; private set; }
        public int CallCount { get; private set; }

        public CapturingHttpHandler(string replyJson) => _replyJson = replyJson;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var envelope = new JsonObject
            {
                ["choices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["message"] = new JsonObject
                        {
                            ["content"] = _replyJson,
                        },
                    },
                },
            }.ToJsonString();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class ContextSpyEngine : IGradingEngine
    {
        public GradingRunContext? LastContext { get; private set; }
        public int BatchCallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token) =>
            Task.FromResult(new GradingResult(
                GradingVerdict.Correct, "B", question.Answer, "B", 0.95,
                "符合标准答案", "spy", DateTimeOffset.UtcNow, question.Rect, question.Score));

        public Task<GradingResult> GradeWithContextAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source,
            GradingRunContext context, CancellationToken token) =>
            Task.FromResult(new GradingResult(
                GradingVerdict.Correct, "B", question.Answer, "B", 0.95,
                "符合标准答案", "spy", DateTimeOffset.UtcNow, question.Rect, question.Score));

        public Task<IReadOnlyList<GradingBatchResult>> GradeBatchWithContextAsync(
            IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source,
            GradingRunContext context, CancellationToken token)
        {
            BatchCallCount++;
            LastContext = context;
            IReadOnlyList<GradingBatchResult> list = items
                .Select(i => new GradingBatchResult(
                    i.PageId,
                    i.Question.Id,
                    new GradingResult(
                        GradingVerdict.Correct, "B", i.Question.Answer, "B", 0.96,
                        "答题卡作答与原卷标准答案一致", "spy", DateTimeOffset.UtcNow,
                        i.Question.Rect, i.Question.Score,
                        AnswerRect: new NormalizedRect(0.2, 0.3, 0.25, 0.2))))
                .ToArray();
            return Task.FromResult(list);
        }
    }

    private sealed class FakeReferenceReader : IReferencePaperReader
    {
        private readonly ReferencePaperExtraction _extraction;
        public int CallCount { get; private set; }
        public int LastPageCount { get; private set; }

        public FakeReferenceReader(ReferencePaperExtraction extraction) => _extraction = extraction;

        public Task<ReferencePaperExtraction> ReadPaperAsync(
            IReadOnlyList<SKBitmap> pages, IReadOnlyList<string> hintQuestionIds, CancellationToken token)
        {
            CallCount++;
            LastPageCount = pages.Count;
            return Task.FromResult(_extraction);
        }
    }

    [Fact]
    public void TemplateJson_OldJsonWithoutWorkModeDefaultsToPaper_AndAnswerCardRoundTrips()
    {
        var id = Guid.NewGuid();
        var legacy = new GradingTemplate(
            id, "旧版作业", 800, 1100,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [new GradingQuestion("1", "第 1 题", new NormalizedRect(0.1, 0.1, 0.8, 0.2), "A", 3)]);
        var json = GradingTemplate.ToJson(legacy);
        var restoredLegacy = GradingTemplate.FromJson(json);
        Assert.Equal(GradingWorkMode.Paper, restoredLegacy.WorkMode);
        Assert.Null(restoredLegacy.PaperContext);
        Assert.Null(restoredLegacy.ReferencePaperName);
        Assert.Null(restoredLegacy.Questions[0].Rubric);

        var card = legacy with
        {
            WorkMode = GradingWorkMode.AnswerCard,
            PaperContext = "八年级物理期中试卷，1-5选择，6-8解答",
            ReferencePaperName = "八年级物理原卷.pdf",
            Questions =
            [
                legacy.Questions[0] with
                {
                    Label = "关于惯性说法正确的是（） A. 静止物体无惯性 B. 质量决定惯性",
                    Rubric = "只涂 B 得 3 分",
                },
            ],
        };
        var restoredCard = GradingTemplate.FromJson(GradingTemplate.ToJson(card));
        Assert.Equal(GradingWorkMode.AnswerCard, restoredCard.WorkMode);
        Assert.Equal("八年级物理期中试卷，1-5选择，6-8解答", restoredCard.PaperContext);
        Assert.Equal("八年级物理原卷.pdf", restoredCard.ReferencePaperName);
        Assert.Equal("只涂 B 得 3 分", restoredCard.Questions[0].Rubric);
    }

    [Fact]
    public void Prompts_AnswerCardBuildUser_IncludesPaperContextQuestionStemAndRubric()
    {
        var q = new GradingQuestion(
            "3",
            "（单选）光在真空中的传播速度约为（）A. 340m/s B. 3×10^8m/s",
            new NormalizedRect(0.1, 0.2, 0.7, 0.15),
            "B",
            3d,
            "选对 B 得 3 分，多涂/漏涂均 0 分");

        var singleUser = GradingPrompt.BuildUser(
            q, GradingAnswerSource.TeacherAnswerSheet, GradingWorkMode.AnswerCard, "八年级物理月考原卷");
        Assert.Contains("学生答题卡", singleUser, StringComparison.Ordinal);
        Assert.Contains("八年级物理月考原卷", singleUser, StringComparison.Ordinal);
        Assert.Contains("原卷题目（题 3）", singleUser, StringComparison.Ordinal);
        Assert.Contains("3×10^8m/s", singleUser, StringComparison.Ordinal);
        Assert.Contains("选对 B 得 3 分", singleUser, StringComparison.Ordinal);

        using var crop = new SKBitmap(20, 20);
        var batchUser = GradingBatchPrompt.BuildUser(
            [new GradingBatchItem(Guid.NewGuid(), 1, q, crop)],
            GradingAnswerSource.TeacherAnswerSheet,
            GradingWorkMode.AnswerCard,
            "八年级物理月考原卷");
        Assert.Contains("学生答题卡", batchUser, StringComparison.Ordinal);
        Assert.Contains("八年级物理月考原卷", batchUser, StringComparison.Ordinal);
        Assert.Contains("原卷题目：", batchUser, StringComparison.Ordinal);
        Assert.Contains("选对 B 得 3 分", batchUser, StringComparison.Ordinal);

        Assert.Contains("学生答题卡", GradingPrompt.AnswerCardSystem, StringComparison.Ordinal);
        Assert.Contains("只输出一个 JSON 对象", GradingPrompt.AnswerCardSystem, StringComparison.Ordinal);
        Assert.Contains("批量批改**学生答题卡**", GradingBatchPrompt.AnswerCardSystem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpGradingEngine_AnswerCardContext_UsesAnswerCardSystemPrompt()
    {
        const string singleReply =
            """{"student_answer":"B","correct_answer":"B","model_solved_answer":"B","verdict":"correct","confidence":0.95,"reason":"涂对B","needs_manual_review":false,"review_reason":null,"answer_rect":[0.2,0.3,0.1,0.2]}""";
        var handler = new CapturingHttpHandler(singleReply);
        var options = new GradingEngineOptions("https://grader.example.test/v1", "vision", "sk-test", 1200, 30, 0.2);
        using var engine = new HttpGradingEngine(options, handler, TimeSpan.Zero);
        using var crop = new SKBitmap(32, 32);
        var q = new GradingQuestion("1", "第1题原卷题干", new NormalizedRect(0.1, 0.1, 0.6, 0.2), "B", 3, "涂B给分");

        var result = await engine.GradeWithContextAsync(
            crop,
            q,
            GradingAnswerSource.TeacherAnswerSheet,
            new GradingRunContext(GradingWorkMode.AnswerCard, "八年级数学月考"),
            CancellationToken.None);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Contains("正在批改**学生答题卡**", handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("八年级数学月考", handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("第1题原卷题干", handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("涂B给分", handler.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public void ReferencePaperPrompt_ParseExtraction_ExtractsSummaryAndValidQuestions()
    {
        const string raw = """
            ```json
            {
              "paper_summary": "期中数学原卷，共 2 道选择、1 道解答",
              "questions": [
                {"id": "1", "label": "计算 2+3=()", "answer": "5", "score": 3, "rubric": "涂对得3分"},
                {"id": "15.1", "label": "求正根", "answer": "2", "score": "4", "rubric": "写对得4分"},
                {"id": "bad id!", "label": "跳过非法题号", "answer": "x", "score": 1},
                {"id": "1", "label": "重复题号应忽略", "answer": "9", "score": 9}
              ]
            }
            ```
            """;

        var parsed = GradingReferencePaperPrompt.ParseExtraction(raw);

        Assert.Equal("期中数学原卷，共 2 道选择、1 道解答", parsed.PaperSummary);
        Assert.Equal(2, parsed.Questions.Count);
        Assert.Equal("1", parsed.Questions[0].Id);
        Assert.Equal("5", parsed.Questions[0].Answer);
        Assert.Equal(3d, parsed.Questions[0].Score);
        Assert.Equal("涂对得3分", parsed.Questions[0].Rubric);
        Assert.Equal("15.1", parsed.Questions[1].Id);
        Assert.Equal(4d, parsed.Questions[1].Score);
    }

    [Fact]
    public void ViewModel_ApplyReferenceExtraction_PopulatesBoxedAndQueuesUnboxedForOneClickBoxing()
    {
        using var store = new TempTemplateStore();
        var sample = new GradingSamplePage("card.png", 900, 1260, "答题卡");
        var vm = new GradingTemplateViewModel(store.Store, sample);
        vm.WorkMode = GradingWorkMode.AnswerCard;
        vm.AddRegion(new NormalizedRect(0.1, 0.1, 0.8, 0.15), "1", score: 0);

        vm.ApplyReferenceExtraction(new ReferencePaperExtraction(
            "期末测试原卷（含1道选择、1道计算）",
            [
                new ExtractedReferenceQuestion("1", "原卷第1题：1+1=?", "2", 3d, "填2得3分"),
                new ExtractedReferenceQuestion("2", "原卷第2题：化简 2a+3a", "5a", 5d, "写对5a得5分"),
            ]),
            "期末原卷.png");

        Assert.Equal("期末测试原卷（含1道选择、1道计算）", vm.PaperContext);
        Assert.Equal("原卷第1题：1+1=?", vm.Questions[0].Label);
        Assert.Equal("2", vm.Questions[0].Answer);
        Assert.Equal(3d, vm.Questions[0].Score);
        Assert.Equal("填2得3分", vm.Questions[0].Rubric);

        var unboxed = Assert.Single(vm.UnboxedReferenceQuestions);
        Assert.Equal("2", unboxed.Id);

        // 点击待框选芯片 → 拖动答题卡框 → 添加区域后自动填充原卷题干 / 答案 / 分值 / 细则
        vm.BeginBoxReferenceQuestion(unboxed);
        Assert.True(vm.IsSelectingRegion);
        Assert.Equal("2", vm.PendingRegionId);
        vm.DraftRect = new NormalizedRect(0.1, 0.35, 0.8, 0.25);
        vm.ApplyDraftRegion();

        Assert.Empty(vm.UnboxedReferenceQuestions);
        Assert.Equal(2, vm.Questions.Count);
        var q2 = vm.Questions[1];
        Assert.Equal("原卷第2题：化简 2a+3a", q2.Label);
        Assert.Equal("5a", q2.Answer);
        Assert.Equal(5d, q2.Score);
        Assert.Equal("写对5a得5分", q2.Rubric);
        Assert.Equal("2 题 · 共 8 分", vm.QuestionSummaryText);
    }

    [Fact]
    public async Task ReferenceImportFlow_UsesFakeReaderWithoutNetwork_AndNoopReportsNotConfigured()
    {
        using var store = new TempTemplateStore();
        var pngPath = Path.Combine(store.Root, "orig.png");
        using (var bmp = new SKBitmap(200, 300))
        using (var canvas = new SKCanvas(bmp))
        using (var fs = File.Create(pngPath))
        {
            canvas.Clear(SKColors.White);
            Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        }

        var vm = new GradingTemplateViewModel(store.Store);
        var settingsDir = Path.Combine(store.Root, "settings");
        var settingsStore = new FileHomeworkGradingSettingsStore(settingsDir, new NoopTokenProtector());

        var noopFlow = new GradingReferencePaperImportFlow(
            settingsStore, isWalkthrough: true, () => Task.FromResult<IReadOnlyList<string>>([pngPath]));
        var noopOutcome = await noopFlow.RunAsync(vm);
        Assert.Equal(GradingReferencePaperImportFlow.ReferenceImportOutcome.NotConfigured, noopOutcome);
        Assert.Contains("尚未在「批改设置」启用 AI 接口", vm.StatusText, StringComparison.Ordinal);

        var reader = new FakeReferenceReader(new ReferencePaperExtraction(
            "月考数学原卷",
            [new ExtractedReferenceQuestion("1", "第1题：3×4", "12", 4d, null)]));
        var flow = new GradingReferencePaperImportFlow(
            settingsStore, isWalkthrough: true, () => Task.FromResult<IReadOnlyList<string>>([pngPath]), reader);
        var importedOutcome = await flow.RunAsync(vm);
        Assert.Equal(GradingReferencePaperImportFlow.ReferenceImportOutcome.Imported, importedOutcome);
        Assert.Equal(1, reader.CallCount);
        Assert.Equal(1, reader.LastPageCount);
        Assert.Equal("月考数学原卷", vm.PaperContext);
        Assert.Equal("orig.png", vm.ReferencePaperName);
        Assert.Single(vm.UnboxedReferenceQuestions);
    }

    [Fact]
    public async Task WorkspaceAndMasterAgent_PropagateAnswerCardContextAndRubric()
    {
        using var store = new TempTemplateStore();
        var pngPath = Path.Combine(store.Root, "card_page.png");
        using (var bmp = new SKBitmap(200, 300))
        using (var canvas = new SKCanvas(bmp))
        using (var fs = File.Create(pngPath))
        {
            canvas.Clear(SKColors.White);
            Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        }

        var batch = HomeworkBatch.Create("答题卡测试批");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var stu = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [stu]);
        Assert.True(batch.TryAddPage(pngPath, HomeworkPageKind.Image, 1, "卡1", 200, 300, out var page, out _));
        batch.Match(page!.Id, stu.Id);

        var tpl = new GradingTemplate(
            Guid.NewGuid(),
            "物理答题卡",
            200, 300,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [new GradingQuestion("1", "原卷题1", new NormalizedRect(0.1, 0.1, 0.7, 0.3), "B", 3d, "只涂B得3分")],
            GradingWorkMode.AnswerCard,
            "物理月考原卷摘要");
        store.Store.Save(tpl);

        var ws = new BatchWorkspaceViewModel(batch);
        var settings = new HomeworkGradingSettings(Enabled: true, MaxParallelism: 1);
        ws.ConfigureGrading(settings, [tpl]);

        var spy = new ContextSpyEngine();
        await ws.RunGradingAsync(tpl, spy, settings, null, CancellationToken.None);

        Assert.Equal(1, spy.BatchCallCount);
        Assert.NotNull(spy.LastContext);
        Assert.Equal(GradingWorkMode.AnswerCard, spy.LastContext!.WorkMode);
        Assert.Equal("物理月考原卷摘要", spy.LastContext.PaperContext);

        // MasterAgent update_template_options / update_template_questions 支持答题卡模式与 rubric
        var settingsStore = new FileHomeworkGradingSettingsStore(Path.Combine(store.Root, "cfg"), new NoopTokenProtector());
        settingsStore.Save(settings);
        var exec = new MasterAgentToolExecutor(
            ws,
            settingsStore,
            store.Store,
            _ => spy,
            _ => new NoopGradingEngine(),
            () => ws.ConfigureGrading(settingsStore.Load(), store.Store.List()));

        var optOutcome = await exec.ExecuteAsync(
            new MasterAgentToolCall("call-1", "update_template_options",
                """{"workMode":"AnswerCard","paperContext":"新版原卷背景说明"}"""),
            CancellationToken.None);
        Assert.True(optOutcome.Success);
        Assert.Equal("新版原卷背景说明", ws.SelectedGradingTemplate!.PaperContext);

        var qOutcome = await exec.ExecuteAsync(
            new MasterAgentToolCall("call-2", "update_template_questions",
                """{"updates":[{"questionId":"1","rubric":"写出公式得1分"}]}"""),
            CancellationToken.None);
        Assert.True(qOutcome.Success);
        Assert.Equal("写出公式得1分", ws.SelectedGradingTemplate.Questions[0].Rubric);
    }

    [Fact]
    public void AssignmentWindow_ExposesAnswerCardControlsAndRubricField()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml"));

        Assert.Contains("Text=\"答题卡模式（按原卷判卡）\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnPickPaperType", xaml, StringComparison.Ordinal);
        Assert.Contains("OnPickAnswerCardType", xaml, StringComparison.Ordinal);
        Assert.Contains("OnImportReferencePaper", xaml, StringComparison.Ordinal);
        Assert.Contains("IsAnswerCardMode", xaml, StringComparison.Ordinal);
        Assert.Contains("PaperContext", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectedQuestion.Rubric", xaml, StringComparison.Ordinal);
        Assert.Contains("IsTypeStage", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEssayMode", xaml, StringComparison.Ordinal);
        Assert.Contains("IsDictationMode", xaml, StringComparison.Ordinal);
    }
}
