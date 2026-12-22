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
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using PaperCraft.Core;
using SkiaSharp;
using TeachCraft.Core.Cloud;
using TeachCraft.Mcp;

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
        public GradingQuestion? LastQuestion { get; private set; }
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
            LastQuestion = items.LastOrDefault()?.Question;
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
        Assert.Contains("OnDismissReferenceQuestion", xaml, StringComparison.Ordinal);
        Assert.Contains("OnQuestionIdLostFocus", xaml, StringComparison.Ordinal);
        Assert.Contains("Grid ColumnDefinitions=\"Auto,*\" ColumnSpacing=\"6\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void AnswerCardFixes_MultiPageFiltering_Defaults_ReimportMerge_RemoveRestore_AndSkippedCounts()
    {
        // 1. 多页答题卡：QuestionsForPage 按页码筛选，防止第 2 页坐标错裁第 1 页；非法页码 < 1 被拒绝
        var multiTpl = new GradingTemplate(
            Guid.NewGuid(), "两页答题卡", 900, 1260,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "第1页题", new NormalizedRect(0.1, 0.1, 0.8, 0.2), "A", 3, PageNumber: 1),
                new GradingQuestion("2", "第2页题", new NormalizedRect(0.1, 0.2, 0.8, 0.3), "B", 5, PageNumber: 2),
                new GradingQuestion("3", "通用题", new NormalizedRect(0.1, 0.5, 0.8, 0.2), "C", 2, PageNumber: null),
            ],
            GradingWorkMode.AnswerCard);
        Assert.True(multiTpl.HasMultiPageQuestions);
        Assert.Equal(["1", "3"], multiTpl.QuestionsForPage(1).Select(q => q.Id).ToArray());
        Assert.Equal(["2", "3"], multiTpl.QuestionsForPage(2).Select(q => q.Id).ToArray());
        var restoredMulti = GradingTemplate.FromJson(GradingTemplate.ToJson(multiTpl));
        Assert.Equal(2, restoredMulti.Questions[1].PageNumber);
        Assert.Throws<HomeworkException>(() =>
            (multiTpl with { Questions = [multiTpl.Questions[0] with { PageNumber = 0 }] }).Normalize());

        // 2. ParseExtraction 统计非标准/重复跳过题号
        var parsed = GradingReferencePaperPrompt.ParseExtraction("""
            {"paper_summary":"原卷","questions":[
                {"id":"1","label":"q1","answer":"A","score":3},
                {"id":"bad","label":"x","answer":"B","score":3},
                {"id":"1","label":"dup","answer":"C","score":3}
            ]}
            """);
        Assert.Single(parsed.Questions);
        Assert.Equal(2, parsed.SkippedQuestionCount);

        // 3. 模式切换默认重置（Essay -> AnswerCard 不会残留 AiSolved，且默认 SeparateDocument）
        using var store = new TempTemplateStore();
        var vm = new GradingTemplateViewModel(store.Store, new GradingSamplePage("c.png", 900, 1260, "卡"));
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.Essay);
        Assert.Equal(GradingAnswerSource.AiSolved, vm.AnswerSource);
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, vm.AnswerSource);
        Assert.Equal(GradingAnswerSheetForm.SeparateDocument, vm.AnswerSheetForm);

        // 4. 识读合并：不覆盖已手工修改的题干与背景，多批补导不清空未框选题芯片；删题后芯片自动恢复且可手动移除
        vm.PaperContext = "老师备注";
        vm.AddRegion(new NormalizedRect(0.1, 0.1, 0.7, 0.15), "1", label: "手工修改题干", score: 3);
        vm.ApplyReferenceExtraction(new ReferencePaperExtraction(
            "第1批原卷摘要",
            [
                new ExtractedReferenceQuestion("1", "自动识别题干1", "A", 3, "细则1"),
                new ExtractedReferenceQuestion("2", "自动识别题干2", "B", 4, null),
            ],
            SkippedPageCount: 2,
            SkippedQuestionCount: 1));
        Assert.Equal("手工修改题干", vm.Questions[0].Label);
        Assert.Contains("老师备注", vm.PaperContext, StringComparison.Ordinal);
        Assert.Contains("第1批原卷摘要", vm.PaperContext, StringComparison.Ordinal);
        Assert.Contains("已跳过 2 页", vm.StatusText, StringComparison.Ordinal);
        Assert.Contains("1 个非标准或重复题号", vm.StatusText, StringComparison.Ordinal);
        Assert.Single(vm.UnboxedReferenceQuestions);

        // 第二批补导只含题 3：题 2 芯片仍保留
        vm.ApplyReferenceExtraction(new ReferencePaperExtraction(
            "第2批原卷摘要",
            [new ExtractedReferenceQuestion("3", "自动识别题干3", "C", 5, null)]));
        Assert.Equal(["2", "3"], vm.UnboxedReferenceQuestions.Select(q => q.Id).ToArray());

        // 删题 1 → 芯片恢复；手动移除题 3 → 从列表清理
        vm.RemoveRegion(vm.Questions[0]);
        Assert.Equal(["1", "2", "3"], vm.UnboxedReferenceQuestions.Select(q => q.Id).ToArray());
        vm.DismissUnboxedReferenceQuestion(vm.UnboxedReferenceQuestions.Last());
        Assert.Equal(["1", "2"], vm.UnboxedReferenceQuestions.Select(q => q.Id).ToArray());

        // 5. 校验文案独立于「答案卷」
        var badExt = Path.Combine(store.Root, "notes.txt");
        File.WriteAllText(badExt, "hello");
        var ex = Assert.Throws<HomeworkException>(() => GradingReferencePaperImporter.ValidateReferenceFiles([badExt]));
        Assert.Contains("原卷 / 参考卷", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("答案卷", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiPageAnswerCard_EndToEnd_Progress_Manual_QuestionMajor_AndGrading()
    {
        using var store = new TempTemplateStore();
        var p1Path = Path.Combine(store.Root, "card_p1.png");
        var p2Path = Path.Combine(store.Root, "card_p2.png");
        foreach (var path in new[] { p1Path, p2Path })
        {
            using var bmp = new SKBitmap(200, 300);
            using var canvas = new SKCanvas(bmp);
            using var fs = File.Create(path);
            canvas.Clear(SKColors.White);
            Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        }

        var batch = HomeworkBatch.Create("两页答题卡端到端");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var stu = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "林墨");
        batch.LoadRoster([cls], [stu]);
        batch.SetExpectedPages(2);
        Assert.True(batch.TryAddPage(p1Path, HomeworkPageKind.Image, 1, "卡p1", 200, 300, out var page1, out _));
        Assert.True(batch.TryAddPage(p2Path, HomeworkPageKind.Image, 1, "卡p2", 200, 300, out var page2, out _));
        batch.Match(page1!.Id, stu.Id);
        batch.Match(page2!.Id, stu.Id);

        var tpl = new GradingTemplate(
            Guid.NewGuid(), "期中两页答题卡", 200, 300,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "第1页选择", new NormalizedRect(0.1, 0.1, 0.8, 0.2), "A", 3, PageNumber: 1),
                new GradingQuestion("2", "第2页解答", new NormalizedRect(0.1, 0.4, 0.8, 0.3), "5", 7, PageNumber: 2),
            ],
            GradingWorkMode.AnswerCard,
            "期中数学原卷");
        store.Store.Save(tpl);

        var ws = new BatchWorkspaceViewModel(batch);
        var settings = new HomeworkGradingSettings(Enabled: true, MaxParallelism: 1, BatchUnit: GradingBatchUnit.Page);
        ws.ConfigureGrading(settings, [tpl]);

        // 人工批改：总题数应为 2（而非 2页×2题=4）；切页时叠加框与命中只显示本页题目
        Assert.Equal(2, ws.ManualTotalCount);
        ws.IsManualGrading = true;
        ws.SelectPage(ws.MatchedPages.Single(p => p.Id == page1.Id));
        Assert.Equal(["1"], ws.ManualQuestionRegions.Select(r => r.QuestionId).ToArray());
        Assert.Equal("1", ws.HitTestManualQuestion(0.3, 0.2));
        Assert.Null(ws.HitTestManualQuestion(0.3, 0.5)); // 第 2 页区域在第 1 页不得命中

        ws.SelectPage(ws.MatchedPages.Single(p => p.Id == page2.Id));
        Assert.Equal(["2"], ws.ManualQuestionRegions.Select(r => r.QuestionId).ToArray());
        Assert.Null(ws.HitTestManualQuestion(0.3, 0.2));
        Assert.Equal("2", ws.HitTestManualQuestion(0.3, 0.5));

        // AI 批改：每页只批该页题，进 live / 完成统计均按真实 2 题计
        var spy = new ContextSpyEngine();
        await ws.RunGradingAsync(tpl, spy, settings, null, CancellationToken.None);
        Assert.Equal(["1"], batch.GradingsOf(page1.Id)!.Keys.ToArray());
        Assert.Equal(["2"], batch.GradingsOf(page2.Id)!.Keys.ToArray());
        Assert.Equal(2, ws.ManualGradedCount);
        Assert.Equal(2, ws.ManualTotalCount);

        // 按题批索引：第 1 题只包含第 1 页卡片，第 2 题只包含第 2 页卡片
        Assert.Equal([page1.Id], QuestionMajorIndex.Build(batch, tpl, "1").Select(c => c.PageId).ToArray());
        Assert.Equal([page2.Id], QuestionMajorIndex.Build(batch, tpl, "2").Select(c => c.PageId).ToArray());
        Assert.Equal((1, 1), QuestionMajorIndex.Progress(batch, tpl, "1"));
        Assert.Equal((1, 1), QuestionMajorIndex.Progress(batch, tpl, "2"));

        // 班级进度表：该生应显示 2/2 满进度（而非 2/4）
        var progressRow = Assert.Single(ClassProgressIndex.Build(batch, tpl));
        Assert.Equal(2, progressRow.GradedCount);
        Assert.Equal(2, progressRow.TotalCount);
        Assert.True(progressRow.IsFullProgress());
    }

    private static byte[] MakeTestJpeg(SKColor color, int width = 32, int height = 32)
    {
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp))
            canvas.Clear(color);
        using var data = bmp.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }

    private sealed class RawHttpHandler(string responseBody) : HttpMessageHandler
    {
        public List<string> CapturedBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                CapturedBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public void ReferencePaperPages_StoreResolveGuardTraversalAndCascadeDelete()
    {
        using var store = new TempTemplateStore();
        var id = Guid.NewGuid();
        var saved = store.Store.SaveReferencePages(id, [MakeTestJpeg(SKColors.Red), MakeTestJpeg(SKColors.Blue)]);
        Assert.Equal(["page-01.jpg", "page-02.jpg"], saved);

        var tpl = new GradingTemplate(
            id,
            "带原卷图测试",
            1240,
            1754,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            [new GradingQuestion("1", "如图求角度", new NormalizedRect(0.1, 0.1, 0.4, 0.2), "60", 4, ReferencePageNumber: 1)],
            GradingWorkMode.AnswerCard,
            "几何测试",
            "geometry.pdf",
            ReferencePaperPages: saved);
        store.Store.Save(tpl);

        var loadedImages = store.Store.LoadReferencePageImages(tpl);
        Assert.Equal([1, 2], loadedImages.Select(p => p.PageNumber).ToArray());
        Assert.All(loadedImages, p => Assert.NotEmpty(p.JpegBytes));

        // 路径穿越条目必须被忽略
        var evil = tpl with { ReferencePaperPages = ["../secret.jpg", @"sub\page-01.jpg", "page-01.jpg"] };
        var resolved = store.Store.ResolveReferencePagePaths(evil);
        Assert.Single(resolved);
        Assert.EndsWith("page-01.jpg", resolved[0], StringComparison.OrdinalIgnoreCase);

        // 旧模板缺字段仍可反序列化且 ReferencePageNumber < 1 被拦截
        var legacyJson = GradingTemplate.ToJson(tpl);
        Assert.Contains("ReferencePaperPages", legacyJson, StringComparison.Ordinal);
        var invalidPage = tpl with { Questions = [tpl.Questions[0] with { ReferencePageNumber = 0 }] };
        Assert.Throws<HomeworkException>(() => invalidPage.Normalize());

        // 删除模板时级联清理原卷参考图目录
        var refDir = Path.Combine(store.Root, "reference-pages", id.ToString("N"));
        Assert.True(Directory.Exists(refDir));
        store.Store.Delete(id);
        Assert.False(Directory.Exists(refDir));
    }

    [Fact]
    public void ReferencePaperSelector_AndParser_MapPagesOrFallbackToAll()
    {
        var extracted = GradingReferencePaperPrompt.ParseExtraction("""
            {"paper_summary":"几何卷","questions":[
              {"id":"1","page_number":1,"label":"如图1","answer":"A","score":3},
              {"id":"2","reference_page":2,"label":"如图2","answer":"5","score":5},
              {"id":"3","page":"0","label":"无效页码应为空","answer":"B","score":2}
            ]}
            """);
        Assert.Equal(1, extracted.Questions[0].ReferencePageNumber);
        Assert.Equal(2, extracted.Questions[1].ReferencePageNumber);
        Assert.Null(extracted.Questions[2].ReferencePageNumber);

        var pages = new ReferencePageImage[]
        {
            new(1, MakeTestJpeg(SKColors.Red)),
            new(2, MakeTestJpeg(SKColors.Green)),
            new(3, MakeTestJpeg(SKColors.Blue)),
        };
        var q1 = new GradingQuestion("1", "t1", new NormalizedRect(0.1, 0.1, 0.2, 0.2), "A", 3, ReferencePageNumber: 1);
        var q3 = new GradingQuestion("3", "t3", new NormalizedRect(0.1, 0.4, 0.2, 0.2), "C", 3, ReferencePageNumber: 3);
        var qUnmapped = new GradingQuestion("4", "t4", new NormalizedRect(0.1, 0.7, 0.2, 0.2), "D", 3);

        // 全部已映射 -> 仅附去重升序对应页
        Assert.Equal([1, 3], GradingReferencePaperImporter.SelectPagesForQuestions(pages, [q3, q1, q1]).Select(p => p.PageNumber).ToArray());
        // 任一题未映射 -> 回退全部页，避免漏看跨题共用图形
        Assert.Equal([1, 2, 3], GradingReferencePaperImporter.SelectPagesForQuestions(pages, [q1, qUnmapped]).Select(p => p.PageNumber).ToArray());

        // 12 页上限 + 跨页题区间（page_end / page_numbers）+ 作图题等效连接与人工复核提示词
        Assert.Equal(12, GradingReferencePaperImporter.MaxPagesPerImport);
        var spanned = GradingReferencePaperPrompt.ParseExtraction("""
            {"paper_summary":"九年级物理","questions":[
              {"id":"15","page_number":3,"page_end":4,"label":"作图题","answer":"等效连线均可","score":7},
              {"id":"21","page_numbers":[6,7],"label":"保温瓶综合题","answer":"略","score":6},
              {"id":"22","page_number":5,"page_end":3,"label":"逆序结束页应忽略","answer":"1","score":1}
            ]}
            """);
        Assert.Equal((3, 4), (spanned.Questions[0].ReferencePageNumber, spanned.Questions[0].ReferencePageEnd));
        Assert.Equal((6, 7), (spanned.Questions[1].ReferencePageNumber, spanned.Questions[1].ReferencePageEnd));
        Assert.Equal((5, (int?)null), (spanned.Questions[2].ReferencePageNumber, spanned.Questions[2].ReferencePageEnd));

        var eightPages = Enumerable.Range(1, 8).Select(n => new ReferencePageImage(n, MakeTestJpeg(SKColors.Gray))).ToArray();
        var q15 = new GradingQuestion("15", "作图题", new NormalizedRect(0.1, 0.1, 0.3, 0.2), "等效连线", 7, ReferencePageNumber: 3, ReferencePageEnd: 4);
        var q21 = new GradingQuestion("21", "保温瓶", new NormalizedRect(0.1, 0.4, 0.3, 0.2), "略", 6, ReferencePageNumber: 6, ReferencePageEnd: 7);
        Assert.Equal([3, 4], GradingReferencePaperImporter.SelectPagesForQuestions(eightPages, [q15]).Select(p => p.PageNumber).ToArray());
        Assert.Equal([3, 4, 6, 7], GradingReferencePaperImporter.SelectPagesForQuestions(eightPages, [q21, q15]).Select(p => p.PageNumber).ToArray());
        Assert.Equal(8, GradingReferencePaperImporter.SelectPagesForQuestions(eightPages, [qUnmapped]).Count);

        var badSpanTpl = new GradingTemplate(
            Guid.NewGuid(), "非法跨页", 100, 100,
            GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SeparateDocument, GradingScoreMode.Points,
            [q15 with { ReferencePageEnd = 2 }], GradingWorkMode.AnswerCard);
        Assert.Throws<HomeworkException>(() => badSpanTpl.Normalize());

        Assert.Contains("等效连接", GradingPrompt.AnswerCardSystem, StringComparison.Ordinal);
        Assert.Contains("needs_manual_review", GradingPrompt.AnswerCardSystem, StringComparison.Ordinal);
        Assert.Contains("等效连接", GradingBatchPrompt.AnswerCardSystem, StringComparison.Ordinal);
        Assert.Contains("needs_manual_review", GradingBatchPrompt.AnswerCardSystem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpGradingEngine_AttachesOriginalPaperImagesForAnswerCardOnly()
    {
        const string okSingle = """{"choices":[{"message":{"content":"{\"student_answer\":\"B\",\"correct_answer\":\"B\",\"model_solved_answer\":\"B\",\"verdict\":\"correct\",\"confidence\":0.95,\"reason\":\"ok\"}"}}]}""";
        const string okBatch = """{"choices":[{"message":{"content":"{\"results\":[{\"page\":1,\"question_id\":\"1\",\"student_answer\":\"B\",\"correct_answer\":\"B\",\"model_solved_answer\":\"B\",\"verdict\":\"correct\",\"confidence\":0.95,\"reason\":\"ok\"}]}"}}]}""";

        var refPages = new ReferencePageImage[]
        {
            new(1, MakeTestJpeg(SKColors.Red)),
            new(2, MakeTestJpeg(SKColors.Green)),
        };
        var q = new GradingQuestion("1", "见图1", new NormalizedRect(0.1, 0.1, 0.3, 0.2), "B", 3, ReferencePageNumber: 2);
        using var crop = new SKBitmap(24, 24);
        using (var c = new SKCanvas(crop)) c.Clear(SKColors.White);

        // 单题：答题卡模式带第 2 页原卷图 + 学生裁图标记
        var singleHandler = new RawHttpHandler(okSingle);
        var singleEngine = new HttpGradingEngine(
            new GradingEngineOptions("http://127.0.0.1:9/v1", "vision-test", "sk-test", 1200, 30, 0.1),
            singleHandler);
        await singleEngine.GradeWithContextAsync(
            crop, q, GradingAnswerSource.TeacherAnswerSheet,
            new GradingRunContext(GradingWorkMode.AnswerCard, "物理电路卷", ReferencePaperImages: refPages),
            CancellationToken.None);
        var singleBody = Assert.Single(singleHandler.CapturedBodies);
        Assert.Contains("【原卷参考图 · 第 2 页】", singleBody, StringComparison.Ordinal);
        Assert.DoesNotContain("【原卷参考图 · 第 1 页】", singleBody, StringComparison.Ordinal);
        Assert.Contains("【学生答题卡作答区 · 题 1】", singleBody, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(singleBody))
        {
            var userContent = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
            Assert.Equal(2, userContent.EnumerateArray().Count(e => e.GetProperty("type").GetString() == "image_url"));
        }

        // 批量：答题卡模式同样带原卷图与学生裁图标记
        var batchHandler = new RawHttpHandler(okBatch);
        var batchEngine = new HttpGradingEngine(
            new GradingEngineOptions("http://127.0.0.1:9/v1", "vision-test", "sk-test", 1200, 30, 0.1),
            batchHandler);
        await batchEngine.GradeBatchWithContextAsync(
            [new GradingBatchItem(Guid.NewGuid(), 1, q, crop)],
            GradingAnswerSource.TeacherAnswerSheet,
            new GradingRunContext(GradingWorkMode.AnswerCard, "物理电路卷", ReferencePaperImages: refPages),
            CancellationToken.None);
        var batchBody = Assert.Single(batchHandler.CapturedBodies);
        Assert.Contains("【原卷参考图 · 第 2 页】", batchBody, StringComparison.Ordinal);
        Assert.Contains("【学生答题卡作答区 · 第 1 项（页号 1，题号 1）】", batchBody, StringComparison.Ordinal);

        // 原卷作答模式：不重复附带原卷参考图
        var paperHandler = new RawHttpHandler(okSingle);
        var paperEngine = new HttpGradingEngine(
            new GradingEngineOptions("http://127.0.0.1:9/v1", "vision-test", "sk-test", 1200, 30, 0.1),
            paperHandler);
        await paperEngine.GradeWithContextAsync(
            crop, q, GradingAnswerSource.TeacherAnswerSheet,
            new GradingRunContext(GradingWorkMode.Paper, "原卷模式", ReferencePaperImages: refPages),
            CancellationToken.None);
        var paperBody = Assert.Single(paperHandler.CapturedBodies);
        Assert.DoesNotContain("【原卷参考图", paperBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TemplateViewModel_SavesAndClonesReferencePaperImages()
    {
        using var store = new TempTemplateStore();
        var vm = new GradingTemplateViewModel(store.Store, new GradingSamplePage("card.png", 900, 1260, "卡"));
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        vm.Name = "物理周测";
        vm.ApplyReferenceExtraction(new ReferencePaperExtraction(
            "初三物理电路测试",
            [new ExtractedReferenceQuestion("1", "如图电路，R1=10Ω", "0.5A", 4, "写对单位", ReferencePageNumber: 2)],
            ReferencePageJpegs: [MakeTestJpeg(SKColors.Gray), MakeTestJpeg(SKColors.DarkGray)]),
            "physics.pdf");
        Assert.Equal(2, vm.ReferencePaperPageCount);
        Assert.Contains("保存后持久化", vm.ReferencePaperStatusText, StringComparison.Ordinal);

        vm.StartRegionSelection();
        vm.PendingRegionId = "1";
        vm.DraftRect = new NormalizedRect(0.1, 0.1, 0.3, 0.2);
        vm.ApplyDraftRegion();
        Assert.Equal(2, Assert.Single(vm.Questions).ReferencePageNumber);
        Assert.True(vm.SaveTemplate());
        var originalId = vm.Id;
        var saved = store.Store.Load(originalId)!;
        Assert.Equal(["page-01.jpg", "page-02.jpg"], saved.ReferencePaperPages);
        Assert.Equal(2, Assert.Single(saved.Questions).ReferencePageNumber);
        Assert.Contains("已保存原卷图（2 页）", vm.ReferencePaperStatusText, StringComparison.Ordinal);

        // 另存为会独立拷贝原卷图到新模板目录
        Assert.True(vm.SaveAsTemplate("物理周测-副本"));
        var copy = store.Store.Load(vm.Id)!;
        Assert.NotEqual(originalId, copy.Id);
        Assert.Equal(["page-01.jpg", "page-02.jpg"], copy.ReferencePaperPages);
        Assert.Equal(2, store.Store.LoadReferencePageImages(copy).Count);
    }

    [Fact]
    public void PaperCraftSync_AnswerCardMode_PersistsRenderedReferencePaperImages()
    {
        using var store = new TempTemplateStore();
        var paper = ZxxkPaperParser.CreateDemoPaper();
        var settings = new ExamTypesetSettings();

        var saved = PaperCraftExportService.SyncToHomeworkAssignment(paper, settings, store.Store, useAnswerCardMode: true);
        Assert.NotNull(saved.ReferencePaperPages);
        Assert.NotEmpty(saved.ReferencePaperPages!);
        Assert.NotEmpty(store.Store.LoadReferencePageImages(saved));
    }

    [Fact]
    public async Task MasterAgent_AndMcp_ExposeOriginalPaperImagesAndContext()
    {
        using var store = new TempTemplateStore();
        var imgPath = Path.Combine(store.Root, "student.png");
        using (var bmp = new SKBitmap(200, 200))
        {
            using (var c = new SKCanvas(bmp)) c.Clear(SKColors.White);
            using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(imgPath, data.ToArray());
        }

        var batch = HomeworkBatch.Create("带图答题卡批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "1班");
        var st = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "张三");
        batch.LoadRoster([cls], [st]);
        Assert.True(batch.TryAddPage(imgPath, HomeworkPageKind.Image, 1, "第1页", 200, 200, out var page, out _));
        batch.Match(page!.Id, st.Id);
        batch.SetGrading(page.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = new GradingResult(
                GradingVerdict.Correct, "B", "10Ω", "10Ω", 0.9, "ok", "spy",
                DateTimeOffset.UtcNow, new NormalizedRect(0.1, 0.1, 0.5, 0.3), 5),
        });

        var tplId = Guid.NewGuid();
        var refPages = store.Store.SaveReferencePages(tplId, [MakeTestJpeg(SKColors.LightGray)]);
        var tpl = new GradingTemplate(
            tplId,
            "带图答题卡",
            200,
            200,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points,
            [new GradingQuestion("1", "如图求电阻", new NormalizedRect(0.1, 0.1, 0.5, 0.3), "10Ω", 5, "写单位", ReferencePageNumber: 1)],
            GradingWorkMode.AnswerCard,
            "欧姆定律测试",
            "ohm.pdf",
            ReferencePaperPages: refPages);
        store.Store.Save(tpl);

        var ws = new BatchWorkspaceViewModel(batch);
        var settingsStore = new InMemorySettingsStore(new HomeworkGradingSettings(Enabled: true, MaxParallelism: 1));
        ws.ConfigureGrading(settingsStore.Load(), [tpl]);

        var spy = new ContextSpyEngine();
        var exec = new MasterAgentToolExecutor(
            ws,
            settingsStore,
            store.Store,
            _ => spy,
            _ => new NoopGradingEngine(),
            () => { });

        var overview = await exec.ExecuteAsync(new MasterAgentToolCall("1", "get_workspace_overview", "{}"), CancellationToken.None);
        Assert.Contains("AnswerCard", overview.JsonPayload, StringComparison.Ordinal);
        Assert.Contains("欧姆定律测试", overview.JsonPayload, StringComparison.Ordinal);
        Assert.Contains("\"referencePaperPageCount\":1", overview.JsonPayload, StringComparison.Ordinal);
        Assert.Contains("\"rubric\":\"写单位\"", overview.JsonPayload, StringComparison.Ordinal);

        var details = await exec.ExecuteAsync(
            new MasterAgentToolCall("2", "get_page_details", JsonSerializer.Serialize(new { pageId = page.Id })),
            CancellationToken.None);
        Assert.Contains("如图求电阻", details.JsonPayload, StringComparison.Ordinal);
        Assert.Contains("欧姆定律测试", details.JsonPayload, StringComparison.Ordinal);
        Assert.Contains("\"rubric\":\"写单位\"", details.JsonPayload, StringComparison.Ordinal);

        await exec.ExecuteAsync(
            new MasterAgentToolCall("3", "regrade_targets", """{"questionIds":["1"],"verdictFilter":"all","customGuidance":"小数亦可"}"""),
            CancellationToken.None);
        Assert.NotNull(spy.LastContext);
        Assert.Single(spy.LastContext!.ReferencePaperImages!);
        Assert.Equal("10Ω", spy.LastQuestion!.Answer);
        Assert.Contains("小数亦可", spy.LastQuestion.Rubric, StringComparison.Ordinal);

        // MCP homework_inspect_live_page 在 AnswerCard 模式下应返回原卷参考图
        var batchDir = Path.Combine(store.Root, "batches");
        var batchStore = new FileHomeworkBatchStore(batchDir);
        Assert.True(batchStore.Save(batch.Snapshot(DateTimeOffset.UtcNow)));
        var env = new TeachCraftMcpEnvironment(BatchesDirectory: batchDir, TemplatesDirectory: store.Root);
        var mcpResult = await TeachCraftMcpHomeworkSync.RunInspectLivePageAsync(
            env,
            JsonNode.Parse($$"""{"batchId":"{{batch.Id}}","templateId":"{{tpl.Id}}","mode":"templateQuestions","pageIds":["{{page.Id}}"]}""")!.AsObject(),
            CancellationToken.None);
        Assert.False(mcpResult.IsError);
        var mcpJson = JsonNode.Parse(mcpResult.Text)!.AsObject();
        Assert.True(mcpJson["hasReferencePaperImages"]!.GetValue<bool>());
        Assert.Equal("original_exam_paper", mcpJson["referencePaperImages"]![0]!["role"]!.GetValue<string>());
        Assert.NotNull(mcpResult.Images);
        Assert.Equal(2, mcpResult.Images!.Count); // 1 张学生答题卡裁图 + 1 张原卷参考图
        Assert.Equal("image/jpeg", mcpResult.Images[1].MimeType);
    }

    private sealed class FakeRegionDetector(IReadOnlyList<DetectedQuestionRegion> regions) : IQuestionRegionDetector
    {
        public int CallCount { get; private set; }
        public IReadOnlyList<GradingQuestionHint>? LastHints { get; private set; }

        public Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
            SKBitmap samplePage,
            IReadOnlyList<GradingQuestionHint> hints,
            GradingWorkMode workMode,
            CancellationToken token)
        {
            CallCount++;
            LastHints = hints;
            return Task.FromResult(regions);
        }
    }

    private sealed class FakeAnswerSheetEngine(string replyText) : IGradingEngine
    {
        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(new GradingResult(
                GradingVerdict.Correct, replyText, null, null, 0.99,
                "transcribed", "fake", DateTimeOffset.UtcNow, question.Rect, question.Score));
        }
    }

    [Fact]
    public void RegionDetectionPrompt_AndAnswerScoreParser_WorkCorrectly()
    {
        var regions = GradingRegionDetectionPrompt.ParseRegions("""
            {"regions":[
              {"id":"1","label":"选择第1题","score":3,"rect":[0.06,0.12,0.40,0.08]},
              {"id":"2","label":"填空第2题","score":"4.5","bbox":{"x":0.06,"y":0.25,"width":0.80,"height":0.10}},
              {"id":"1","label":"重复题号忽略","rect":[0.1,0.5,0.2,0.2]},
              {"id":"bad","label":"非法题号忽略","rect":[0.1,0.5,0.2,0.2]},
              {"id":"3","label":"过小区域忽略","rect":[0.1,0.5,0.001,0.001]}
            ]}
            """);
        Assert.Equal(2, regions.Count);
        Assert.Equal("1", regions[0].Id);
        Assert.Equal(3d, regions[0].Score);
        Assert.Equal("2", regions[1].Id);
        Assert.Equal(4.5d, regions[1].Score);

        var questions = new GradingQuestion[]
        {
            new("1", "q1", new NormalizedRect(0.1, 0.1, 0.3, 0.1), null, 0),
            new("2", "q2", new NormalizedRect(0.1, 0.2, 0.3, 0.1), null, 0),
            new("3", "q3", new NormalizedRect(0.1, 0.3, 0.3, 0.1), null, 2),
        };
        var (answers, scores) = GradingAnswerSheetImporter.ParseNumberedAnswersAndScores(
            "1. B（3分）\n2. 需要 3 分钟 [5分]\n3. 100", questions);
        Assert.Equal("B", answers["1"]);
        Assert.Equal(3d, scores["1"]);
        Assert.Equal("需要 3 分钟", answers["2"]);
        Assert.Equal(5d, scores["2"]);
        Assert.Equal("100", answers["3"]);
        Assert.False(scores.ContainsKey("3"));
    }

    [Fact]
    public async Task ReferenceAndAnswerSheetFlows_AutoBox_Preview_AndSaveScores()
    {
        using var store = new TempTemplateStore();
        var samplePath = Path.Combine(store.Root, "sample_card.png");
        var refPath = Path.Combine(store.Root, "orig_paper.png");
        var ansPath = Path.Combine(store.Root, "answer_sheet.png");
        foreach (var path in new[] { samplePath, refPath, ansPath })
        {
            using var bmp = new SKBitmap(200, 300);
            using var canvas = new SKCanvas(bmp);
            using var fs = File.Create(path);
            canvas.Clear(SKColors.White);
            Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        }

        var settingsDir = Path.Combine(store.Root, "settings");
        var settingsStore = new FileHomeworkGradingSettingsStore(settingsDir, new NoopTokenProtector());
        var sample = new GradingSamplePage(samplePath, 200, 300, "答题卡样张");

        // 1. 识读原卷：有样例页且未框题时自动框选 + 生成原卷预览图 + 带出分值
        var vm = new GradingTemplateViewModel(store.Store, sample);
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        vm.Name = "物理测试";
        var reader = new FakeReferenceReader(new ReferencePaperExtraction(
            "九年级物理测验",
            [
                new ExtractedReferenceQuestion("1", "原卷第1题", "B", 3d, "选B得3分", ReferencePageNumber: 1),
                new ExtractedReferenceQuestion("2", "原卷第2题", null, 5d, "写步骤", ReferencePageNumber: 1),
            ],
            ReferencePageJpegs: [MakeTestJpeg(SKColors.WhiteSmoke)]));
        var detector = new FakeRegionDetector([
            new DetectedQuestionRegion("1", "第1题", new NormalizedRect(0.08, 0.10, 0.80, 0.15)),
            new DetectedQuestionRegion("2", "第2题", new NormalizedRect(0.08, 0.30, 0.80, 0.25)),
        ]);
        var refFlow = new GradingReferencePaperImportFlow(
            settingsStore, isWalkthrough: true,
            () => Task.FromResult<IReadOnlyList<string>>([refPath]),
            reader, detector);

        var refOutcome = await refFlow.RunAsync(vm);
        Assert.Equal(GradingReferencePaperImportFlow.ReferenceImportOutcome.Imported, refOutcome);
        Assert.Equal(1, detector.CallCount);
        Assert.Equal(2, vm.Questions.Count);
        Assert.Equal(3d, vm.Questions[0].Score);
        Assert.Equal(5d, vm.Questions[1].Score);
        Assert.Equal("原卷第1题", vm.Questions[0].Label);
        Assert.Empty(vm.UnboxedReferenceQuestions);
        Assert.Single(vm.ReferencePaperPreviews);
        Assert.Contains("自动框选了 2 道", vm.ReferencePaperFeedbackText, StringComparison.Ordinal);

        // 预览切换：切到原卷预览隐藏样例画布框选层，返回样例画布恢复
        vm.ShowReferencePreview(vm.ReferencePaperPreviews[0]);
        Assert.True(vm.IsViewingReferencePreview);
        Assert.False(vm.IsViewingSampleCanvas);
        vm.ShowSampleCanvas();
        Assert.True(vm.IsViewingSampleCanvas);

        // 2. 答案卷导入：无需事先手动框题，AI 先自动框选，再读出答案 + 分值 + 生成并保存答案卷预览图
        var vm2 = new GradingTemplateViewModel(store.Store, sample);
        vm2.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        vm2.AnswerSheetForm = GradingAnswerSheetForm.SeparateDocument;
        vm2.Name = "物理测试2";
        var detector2 = new FakeRegionDetector([
            new DetectedQuestionRegion("1", "第1题", new NormalizedRect(0.08, 0.10, 0.80, 0.15)),
            new DetectedQuestionRegion("2", "第2题", new NormalizedRect(0.08, 0.30, 0.80, 0.25)),
        ]);
        var ansEngine = new FakeAnswerSheetEngine("1. C（3分）\n2. 10Ω（7分）");
        var ansFlow = new GradingAnswerSheetImportFlow(
            settingsStore, isWalkthrough: true,
            () => Task.FromResult<string?>(ansPath),
            ansEngine, detector2);

        var runTask = ansFlow.RunAsync(vm2);
        for (var i = 0; i < 40 && vm2.ImportRows.Count < 2; i++)
            await Task.Delay(25);
        Assert.Equal(1, detector2.CallCount);
        Assert.Equal(2, vm2.ImportRows.Count);
        Assert.Equal("3", vm2.ImportRows[0].ScoreText);
        Assert.Equal("7", vm2.ImportRows[1].ScoreText);
        Assert.Single(vm2.AnswerSheetPreviews);
        vm2.ConfirmImport();
        var ansOutcome = await runTask;

        Assert.Equal(GradingAnswerSheetImportFlow.ImportOutcome.Saved, ansOutcome);
        var saved = store.Store.Load(vm2.Id)!;
        Assert.Equal("C", saved.Questions[0].Answer);
        Assert.Equal(3d, saved.Questions[0].Score);
        Assert.Equal("10Ω", saved.Questions[1].Answer);
        Assert.Equal(7d, saved.Questions[1].Score);
        Assert.Single(saved.AnswerSheetPages!);
        Assert.Single(store.Store.ResolveAnswerSheetPagePaths(saved));

        // 删除模板时级联清理答案卷预览目录
        var ansDir = Path.Combine(store.Root, "answer-sheet-pages", vm2.Id.ToString("N"));
        Assert.True(Directory.Exists(ansDir));
        store.Store.Delete(vm2.Id);
        Assert.False(Directory.Exists(ansDir));
    }

    [Fact]
    public async Task BlankCardImport_AndExpectedPages_DriveMultiPageCanvasAndAutoBoxing()
    {
        using var store = new TempTemplateStore();
        var p1Path = Path.Combine(store.Root, "single_sample.png");
        var refPath = Path.Combine(store.Root, "orig_multi.png");
        foreach (var path in new[] { p1Path, refPath })
        {
            using var bmp = new SKBitmap(200, 300);
            using var canvas = new SKCanvas(bmp);
            using var fs = File.Create(path);
            canvas.Clear(SKColors.White);
            Assert.True(bmp.Encode(fs, SKEncodedImageFormat.Png, 100));
        }

        // 1. 跟随「每人应交页数」= 2 显示 2 个分页槽位
        var vm = new GradingTemplateViewModel(
            store.Store,
            samplePage: new GradingSamplePage(p1Path, 200, 300, "第1页"),
            expectedPagesPerStudent: 2);
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        Assert.Equal(2, vm.TotalSamplePageCount);
        Assert.True(vm.ShowSamplePageSwitcher);
        Assert.Equal(2, vm.SamplePageSlots.Count);
        Assert.True(vm.SamplePageSlots[0].HasImage);
        Assert.False(vm.SamplePageSlots[1].HasImage);

        vm.CurrentSamplePageNumber = 2;
        Assert.False(vm.HasSamplePage);
        Assert.Contains("第 2 页暂无样例", vm.EmptySampleTitleText, StringComparison.Ordinal);

        // 2. 直接导入 2 页空白答题卡 → 立即填满两页并支持多页 AI 自动框选
        vm.Name = "两页空白答题卡";
        vm.ApplyBlankCardPages(
            [
                new BlankCardPageData(1, MakeTestJpeg(SKColors.White, 220, 300), 220, 300),
                new BlankCardPageData(2, MakeTestJpeg(SKColors.Ivory, 220, 300), 220, 300),
            ],
            "phys-blank.pdf");
        Assert.Equal(1, vm.CurrentSamplePageNumber);
        Assert.True(vm.SamplePageSlots[0].HasImage);
        Assert.True(vm.SamplePageSlots[1].HasImage);
        Assert.True(vm.HasBlankCardPages);

        var settingsStore = new FileHomeworkGradingSettingsStore(Path.Combine(store.Root, "settings"), new NoopTokenProtector());
        var reader = new FakeReferenceReader(new ReferencePaperExtraction(
            "九年级两页测验",
            [
                new ExtractedReferenceQuestion("1", "正面第1题", "A", 3d, "选A", ReferencePageNumber: 1),
                new ExtractedReferenceQuestion("2", "背面第2题", "10", 7d, "算对10", ReferencePageNumber: 2),
            ]));
        var call = 0;
        var multiDetector = new CallbackRegionDetector(_ =>
        {
            call++;
            return call == 1
                ? [new DetectedQuestionRegion("1", "第1题", new NormalizedRect(0.1, 0.1, 0.7, 0.2))]
                : [new DetectedQuestionRegion("2", "第2题", new NormalizedRect(0.1, 0.4, 0.7, 0.25))];
        });
        var refFlow = new GradingReferencePaperImportFlow(
            settingsStore, isWalkthrough: true,
            () => Task.FromResult<IReadOnlyList<string>>([refPath]),
            reader, multiDetector);

        var outcome = await refFlow.RunAsync(vm);
        Assert.Equal(GradingReferencePaperImportFlow.ReferenceImportOutcome.Imported, outcome);
        Assert.Equal(2, call);
        Assert.Equal(2, vm.Questions.Count);
        Assert.Equal(1, vm.Questions.Single(q => q.Id == "1").PageNumber);
        Assert.Equal(2, vm.Questions.Single(q => q.Id == "2").PageNumber);

        // 切页只显示当前页框，选中第 2 页题会自动切画布到第 2 页
        vm.CurrentSamplePageNumber = 1;
        Assert.Equal(["1"], vm.CurrentPageQuestions.Select(q => q.Id).ToArray());
        vm.SelectRegion(vm.Questions.Single(q => q.Id == "2"));
        Assert.Equal(2, vm.CurrentSamplePageNumber);
        Assert.Equal(["2"], vm.CurrentPageQuestions.Select(q => q.Id).ToArray());

        // 保存、另存为、重开与删除级联
        Assert.True(vm.SaveTemplate());
        var originalId = vm.Id;
        var reloaded = store.Store.Load(originalId)!;
        Assert.Equal(2, reloaded.BlankCardPages!.Count);

        var vmReopen = new GradingTemplateViewModel(store.Store);
        Assert.True(vmReopen.OpenTemplate(originalId));
        Assert.Equal(2, vmReopen.SamplePages.Count);
        Assert.Equal(2, vmReopen.TotalSamplePageCount);

        Assert.True(vmReopen.SaveAsTemplate("两页空白答题卡-副本"));
        Assert.Equal(2, store.Store.LoadBlankCardPageImages(store.Store.Load(vmReopen.Id)!).Count);

        var blankDir = Path.Combine(store.Root, "blank-card-pages", originalId.ToString("N"));
        Assert.True(Directory.Exists(blankDir));
        store.Store.Delete(originalId);
        Assert.False(Directory.Exists(blankDir));
    }

    [Fact]
    public void RegionGridAnnotator_PromptGranularity_AndBoxParsing_WorkCorrectly()
    {
        using var source = new SKBitmap(400, 300);
        using (var canvas = new SKCanvas(source))
            canvas.Clear(SKColors.White);

        using var gridded = GradingRegionGridAnnotator.DrawCoordinateGrid(source);
        Assert.Equal(source.Width, gridded.Width);
        Assert.Equal(source.Height, gridded.Height);
        // 源图未被修改，网格副本确实画出了刻度线。
        Assert.Equal(SKColors.White, source.GetPixel(200, 150));
        Assert.NotEqual(SKColors.White, gridded.GetPixel(200, 150));

        var parsed = GradingRegionDetectionPrompt.ParseRegions("""
            {"regions":[
              {"id":"1","label":"第1题","score":3,"box":[60,200,260,320]},
              {"id":"15.1","label":"作图(1)","box_2d":[520,100,660,260]},
              {"id":"16.1","label":"实验(1)","xyxy":[0.52,0.40,0.90,0.55]},
              {"id":"17","label":"大题","rect":[520,600,380,120]}
            ]}
            """);
        Assert.Equal(4, parsed.Count);
        Assert.Equal(0.06d, parsed[0].Rect.X, 6);
        Assert.Equal(0.20d, parsed[0].Rect.Y, 6);
        Assert.Equal(0.20d, parsed[0].Rect.Width, 6);
        Assert.Equal(0.12d, parsed[0].Rect.Height, 6);
        Assert.Equal(0.14d, parsed[1].Rect.Width, 6);
        Assert.Equal(0.38d, parsed[2].Rect.Width, 6);
        Assert.Equal(0.52d, parsed[3].Rect.X, 6);
        Assert.Equal(0.38d, parsed[3].Rect.Width, 6);

        using var annotated = GradingRegionGridAnnotator.DrawCandidateBoxes(source, parsed);
        Assert.Equal(source.Width, annotated.Width);
        Assert.Equal(source.Height, annotated.Height);

        var splitPrompt = GradingRegionDetectionPrompt.BuildUser([], GradingWorkMode.AnswerCard, GradingRegionGranularity.SplitSubQuestions);
        var wholePrompt = GradingRegionDetectionPrompt.BuildUser([], GradingWorkMode.AnswerCard, GradingRegionGranularity.WholeQuestions);
        var verifyPrompt = GradingRegionDetectionPrompt.BuildVerifyUser(parsed, [], GradingWorkMode.AnswerCard, GradingRegionGranularity.WholeQuestions);
        Assert.Contains("选择题", wholePrompt);
        Assert.Contains("严禁使用小数点题号", wholePrompt);
        Assert.Contains("计算题", splitPrompt);
        Assert.Contains("二次精准核对", verifyPrompt);
        Assert.Contains("15.1", verifyPrompt);

        var refSplit = GradingReferencePaperPrompt.BuildUser([], GradingWorkMode.AnswerCard, null, GradingRegionGranularity.SplitSubQuestions);
        var refWhole = GradingReferencePaperPrompt.BuildUser([], GradingWorkMode.AnswerCard, null, GradingRegionGranularity.WholeQuestions);
        var refHints = GradingReferencePaperPrompt.BuildUser(["15.1", "16"], GradingWorkMode.AnswerCard, null, GradingRegionGranularity.WholeQuestions);
        Assert.Contains("选择题", refWhole);
        Assert.Contains("严禁使用小数点题号", refWhole);
        Assert.Contains("计算题", refSplit);
        Assert.Contains("不要擅自拆分或合并", refHints);
    }

    [Fact]
    public void LayoutSplitter_BorderSnapper_AndGranularityRollup_WorkAccurately()
    {
        // 1. 横版双栏 A3 合成卡：左右各画一个印刷黑框，中间留干净白缝，外围留扫描白边。
        using var a3 = new SKBitmap(1000, 700);
        using (var canvas = new SKCanvas(a3))
        using (var stroke = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 3 })
        using (var fill = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill })
        {
            canvas.Clear(SKColors.White);
            // 左栏内容（x: 90..440, y: 100..600）
            canvas.DrawRect(90, 100, 350, 500, stroke);
            for (var y = 140; y <= 560; y += 30)
                canvas.DrawRect(110, y, 280, 4, fill);
            // 右栏内容（x: 560..910, y: 100..600）
            canvas.DrawRect(560, 100, 350, 500, stroke);
            for (var y = 140; y <= 560; y += 30)
                canvas.DrawRect(580, y, 280, 4, fill);
        }

        var panels = GradingRegionLayoutSplitter.SplitIntoPanels(a3);
        try
        {
            Assert.Equal(2, panels.Count);
            Assert.Contains("左半栏", panels[0].ColumnHint);
            Assert.Contains("右半栏", panels[1].ColumnHint);
            Assert.True(panels[0].PageBounds.Width < 0.50d);
            Assert.True(panels[1].PageBounds.X > 0.48d);

            // 把左栏内框反算回整页坐标应与原黑框高度一致。
            var mapped = GradingRegionLayoutSplitter.MapPanelRectToPage(
                panels[0].PageBounds,
                new NormalizedRect(0.05d, 0.05d, 0.90d, 0.90d));
            Assert.InRange(mapped.X, 0.05d, 0.14d);
            Assert.InRange(mapped.X + mapped.Width, 0.40d, 0.48d);
        }
        finally
        {
            foreach (var p in panels) p.Dispose();
        }

        // 2. 确定性印刷边框贴合：故意把预测框往内缩偏 12px，应吸合到真实印刷黑框（90..440, 100..600）。
        var drifted = new DetectedQuestionRegion("19", "计算题", new NormalizedRect(0.104d, 0.160d, 0.324d, 0.680d));
        var snapped = GradingRegionBoxSnapper.SnapToPrintedBorders(a3, [drifted]);
        Assert.Single(snapped);
        Assert.InRange(snapped[0].Rect.X * 1000d, 85d, 93d);
        Assert.InRange((snapped[0].Rect.X + snapped[0].Rect.Width) * 1000d, 437d, 445d);
        Assert.InRange(snapped[0].Rect.Y * 700d, 95d, 103d);
        Assert.InRange((snapped[0].Rect.Y + snapped[0].Rect.Height) * 700d, 597d, 605d);

        // 3. 提示清单折叠与重框向上汇总：19.1 + 19.2 → 19；选择题 1..3 → 1（1-3题）
        var folded = GradingQuestionHintHelper.NormalizeForGranularity(
            [
                new GradingQuestionHint("19.1", "求电压", 2d, "1.5 V"),
                new GradingQuestionHint("19.2", "求电流", 4d, "0.015 A"),
            ],
            GradingRegionGranularity.WholeQuestions);
        Assert.Single(folded);
        Assert.Equal("19", folded[0].Id);
        Assert.Equal(6d, folded[0].Score);

        using var store = new TempTemplateStore();
        var vm = new GradingTemplateViewModel(store.Store);
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        vm.ApplyAutoDetectedRegions(
        [
            new DetectedQuestionRegion("1", "第1题", new NormalizedRect(0.08, 0.20, 0.06, 0.06), 3d, "A"),
            new DetectedQuestionRegion("2", "第2题", new NormalizedRect(0.15, 0.20, 0.06, 0.06), 3d, "B"),
            new DetectedQuestionRegion("3", "第3题", new NormalizedRect(0.22, 0.20, 0.06, 0.06), 3d, "C"),
            new DetectedQuestionRegion("19.1", "计算(1)", new NormalizedRect(0.55, 0.20, 0.35, 0.15), 2d, "1.5 V"),
            new DetectedQuestionRegion("19.2", "计算(2)", new NormalizedRect(0.55, 0.40, 0.35, 0.15), 4d, "0.015 A"),
        ]);
        Assert.Equal(5, vm.Questions.Count);

        vm.ApplyAutoDetectedRegions(
        [
            new DetectedQuestionRegion("1", "一、选择题（1-3题）", new NormalizedRect(0.08, 0.20, 0.35, 0.08)),
            new DetectedQuestionRegion("19", "五、计算题第19题", new NormalizedRect(0.55, 0.20, 0.35, 0.40)),
        ]);
        Assert.Equal(["1", "19"], vm.Questions.Select(q => q.Id).ToArray());
        Assert.Equal(9d, vm.Questions.Single(q => q.Id == "1").Score);
        Assert.Contains("1.A", vm.Questions.Single(q => q.Id == "1").Answer);
        Assert.Equal(6d, vm.Questions.Single(q => q.Id == "19").Score);
        Assert.Contains("19.1", vm.Questions.Single(q => q.Id == "19").Answer);
    }

    [Fact]
    public async Task HttpGradingEngine_DetectRegions_RunsTwoPassVerify_AndFallsBackSafely()
    {
        using var bmp = new SKBitmap(200, 150);
        using (var c = new SKCanvas(bmp)) c.Clear(SKColors.White);

        var calls = 0;
        var handler = new DelegateHttpHandler(_ =>
        {
            calls++;
            var json = calls == 1
                ? """{"choices":[{"message":{"content":"{\"regions\":[{\"id\":\"9\",\"label\":\"填空第9题\",\"score\":3,\"box\":[60,300,300,380]}]}"}}]}"""
                : """{"choices":[{"message":{"content":"{\"regions\":[{\"id\":\"9\",\"label\":\"题9\",\"box\":[60,360,300,440]}]}"}}]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
        });
        var opts = new GradingEngineOptions("http://localhost:1234/v1", "mock-vlm", "test-key", 2000, 30, 0.2);
        using var engine = new HttpGradingEngine(opts, handler, TimeSpan.Zero);

        var detected = await engine.DetectRegionsAsync(bmp, [], GradingWorkMode.AnswerCard, GradingRegionGranularity.SplitSubQuestions, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Single(detected);
        // 二次核对修正了 Y 坐标，同时保留了首轮识别到的题面与分值。
        Assert.Equal(0.36d, detected[0].Rect.Y, 6);
        Assert.Equal("填空第9题", detected[0].Label);
        Assert.Equal(3d, detected[0].Score);

        var fallbackCalls = 0;
        var fallbackHandler = new DelegateHttpHandler(_ =>
        {
            fallbackCalls++;
            if (fallbackCalls == 2)
                return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
            const string okJson = """{"choices":[{"message":{"content":"{\"regions\":[{\"id\":\"1\",\"label\":\"选择1\",\"box\":[100,200,200,280]}]}"}}]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(okJson, System.Text.Encoding.UTF8, "application/json"),
            };
        });
        using var fallbackEngine = new HttpGradingEngine(opts, fallbackHandler, TimeSpan.Zero);
        var fallbackRegions = await fallbackEngine.DetectRegionsAsync(bmp, [], GradingWorkMode.AnswerCard, CancellationToken.None);
        Assert.Single(fallbackRegions);
        Assert.Equal("1", fallbackRegions[0].Id);
        Assert.Equal(0.20d, fallbackRegions[0].Rect.Y, 6);
    }

    [Fact]
    public void TemplateEditor_ScoreValueAndInlineScoreText_UpdateSummaryAfterAutoBoxAndReopen()
    {
        using var store = new TempTemplateStore();
        var vm = new GradingTemplateViewModel(store.Store);
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        vm.Name = "分值编辑验证";
        vm.AnswerSource = GradingAnswerSource.AiSolved;

        Assert.True(vm.IsWholeQuestions);
        vm.RegionGranularity = GradingRegionGranularity.SplitSubQuestions;
        Assert.True(vm.IsSplitSubQuestions);
        vm.RegionGranularity = GradingRegionGranularity.WholeQuestions;
        Assert.True(vm.IsWholeQuestions);

        vm.ApplyAutoDetectedRegions(
        [
            new DetectedQuestionRegion("1", "第1题", new NormalizedRect(0.1, 0.1, 0.2, 0.1)),
            new DetectedQuestionRegion("2", "第2题", new NormalizedRect(0.1, 0.25, 0.2, 0.1)),
        ]);
        Assert.Contains("共 0 分", vm.QuestionSummaryText);

        var q1 = vm.Questions.Single(q => q.Id == "1");
        var q2 = vm.Questions.Single(q => q.Id == "2");
        q1.ScoreValue = 3.5m;
        q2.ScoreText = "4分";
        Assert.Equal(3.5d, q1.Score);
        Assert.Equal("3.5", q1.ScoreText);
        Assert.Equal(4d, q2.Score);
        Assert.Equal(4m, q2.ScoreValue);
        Assert.Contains("共 7.5 分", vm.QuestionSummaryText);

        // 非法输入不破坏已有分值；清空归零。
        q2.ScoreText = "abc";
        Assert.Equal(4d, q2.Score);
        q2.PageNumberValue = 2m;
        Assert.Equal(2, q2.PageNumber);

        Assert.True(vm.SaveTemplate());
        var reopened = new GradingTemplateViewModel(store.Store);
        Assert.True(reopened.OpenTemplate(vm.Id));
        var rq1 = reopened.Questions.Single(q => q.Id == "1");
        rq1.ScoreText = "6";
        Assert.Contains("共 10 分", reopened.QuestionSummaryText);
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }

    private sealed class CallbackRegionDetector(Func<int, IReadOnlyList<DetectedQuestionRegion>> fn) : IQuestionRegionDetector
    {
        private int _idx;
        public Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
            SKBitmap samplePage, IReadOnlyList<GradingQuestionHint> hints, GradingWorkMode workMode, CancellationToken token) =>
            Task.FromResult(fn(++_idx));
    }

    private sealed class InMemorySettingsStore(HomeworkGradingSettings settings) : IHomeworkGradingSettingsStore
    {
        public HomeworkGradingSettings Load() => settings;
        public void Save(HomeworkGradingSettings s) => settings = s;
        public string Path => string.Empty;
        public string? LastError => null;
    }
}
