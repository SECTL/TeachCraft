using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Homework.App;
using Homework.App.Agent;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 作文与默写/听写模式验收：
/// 1) 模板序列化、Essay/Dictation 专属配置与 Normalize 规则；
/// 2) 两阶段「布置作业」ViewModel（第1界面作业类型 -> 第2界面专项设置 / 清单解析 / AI 生成回调）；
/// 3) 单题/批量 Prompt、参考卷识读（DictationSystem）及 AI 清单生成全链路；
/// 4) MasterAgent 与本地 Wiring 零请求守护。全部使用合成数据，不联网。
/// </summary>
public sealed class HomeworkEssayDictationTests
{
    private sealed class TempTemplateStore : IDisposable
    {
        public TempTemplateStore()
        {
            Root = Path.Combine(Path.GetTempPath(), "tc-essay-dict-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Template_EssayAndDictation_RoundTripJson_AndAllowEssayWithoutFixedAnswer()
    {
        var essay = new GradingTemplate(
            Guid.NewGuid(),
            "九年级期中作文",
            900, 1260,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [new GradingQuestion("1", "以《微光》为题作文", new NormalizedRect(0.05, 0.08, 0.9, 0.85), null, 50d, "立意深刻")],
            GradingWorkMode.Essay,
            EssayConfig: new EssayGradingConfig(
                EssaySubject.Chinese, "记叙文", EssayGradingStrictness.Lenient, 50d, "结合自身经历，不少于600字", 600));

        // Essay 允许标准答案为 null 而不触发"所选答案来源没有任何答案"异常
        essay.Normalize(requireAnswers: true);
        var restoredEssay = GradingTemplate.FromJson(GradingTemplate.ToJson(essay));
        Assert.Equal(GradingWorkMode.Essay, restoredEssay.WorkMode);
        Assert.NotNull(restoredEssay.EssayConfig);
        Assert.Equal(EssayGradingStrictness.Lenient, restoredEssay.EssayConfig!.Strictness);
        Assert.Equal("记叙文", restoredEssay.EssayConfig.Genre);
        Assert.Equal(600, restoredEssay.EssayConfig.MinWordCount);

        var dict = new GradingTemplate(
            Guid.NewGuid(),
            "Unit 3 单词听写",
            900, 1260,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [new GradingQuestion("1", "默写清单", new NormalizedRect(0.05, 0.08, 0.9, 0.85), "1. ambitious", 10d)],
            GradingWorkMode.Dictation,
            DictationConfig: new DictationGradingConfig(
                DictationSubject.English,
                DictationStrictness.ExactCharacter,
                DictationCreationMethod.ManualList,
                "Unit 3 Vocabulary",
                "字母拼写与大小写均计",
                [new DictationItem("1", "有抱负的", "ambitious", 2d)]));

        var restoredDict = GradingTemplate.FromJson(GradingTemplate.ToJson(dict));
        Assert.Equal(GradingWorkMode.Dictation, restoredDict.WorkMode);
        Assert.NotNull(restoredDict.DictationConfig);
        Assert.Equal(DictationSubject.English, restoredDict.DictationConfig!.Subject);
        Assert.Single(restoredDict.DictationConfig.Items!);
        Assert.Equal("ambitious", restoredDict.DictationConfig.Items![0].Answer);
    }

    [Fact]
    public void Prompts_EssayAndDictation_BuildContextAndEndWithJsonOnly()
    {
        foreach (var sys in new[] { GradingPrompt.EssaySystem, GradingPrompt.DictationSystem, GradingBatchPrompt.EssaySystem, GradingBatchPrompt.DictationSystem })
        {
            var last = sys.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];
            Assert.Contains("只输出一个 JSON 对象", last, StringComparison.Ordinal);
            Assert.Contains("不要 Markdown 代码块", last, StringComparison.Ordinal);
        }

        var essayQuestion = new GradingQuestion("1", "《成长》", new NormalizedRect(0.05, 0.08, 0.9, 0.85), null, 50d);
        var essayCtx = new GradingRunContext(
            GradingWorkMode.Essay,
            EssayConfig: new EssayGradingConfig(EssaySubject.English, "书信 / 电子邮件", EssayGradingStrictness.Strict, 15d, "写一封建议信", 100));
        var essayUser = GradingPrompt.BuildUser(essayQuestion, GradingAnswerSource.AiSolved, essayCtx);
        Assert.Contains("英语作文", essayUser, StringComparison.Ordinal);
        Assert.Contains("严格（考试模式", essayUser, StringComparison.Ordinal);
        Assert.Contains("书信 / 电子邮件", essayUser, StringComparison.Ordinal);
        Assert.Contains("写一封建议信", essayUser, StringComparison.Ordinal);

        var dictQuestion = new GradingQuestion("1", "古诗文", new NormalizedRect(0.05, 0.08, 0.9, 0.85), "1. 疑是地上霜\n2. 直挂云帆济沧海", 4d);
        var dictCtx = new GradingRunContext(
            GradingWorkMode.Dictation,
            DictationConfig: new DictationGradingConfig(
                DictationSubject.Chinese,
                DictationStrictness.ExactCharacter,
                DictationCreationMethod.ManualList,
                "唐诗两首",
                null,
                [
                    new DictationItem("1", "床前明月光", "疑是地上霜", 2d),
                    new DictationItem("2", "长风破浪会有时", "直挂云帆济沧海", 2d),
                ]));
        var dictUser = GradingPrompt.BuildUser(dictQuestion, GradingAnswerSource.TeacherAnswerSheet, dictCtx);
        Assert.Contains("唐诗两首", dictUser, StringComparison.Ordinal);
        Assert.Contains("疑是地上霜", dictUser, StringComparison.Ordinal);
        Assert.Contains("直挂云帆济沧海", dictUser, StringComparison.Ordinal);
        Assert.Contains("sub_marks", dictUser, StringComparison.Ordinal);
    }

    [Fact]
    public void DictationListHelper_ParsesTextLinesAndAiJson()
    {
        const string input = """
            1. 床前明月光 -> 疑是地上霜
            2、长风破浪会有时 | 直挂云帆济沧海
            (3) ambitious
            """;
        var parsed = GradingDictationListHelper.ParseTextLines(input, defaultScore: 2d);
        Assert.Equal(3, parsed.Count);
        Assert.Equal("床前明月光", parsed[0].Prompt);
        Assert.Equal("疑是地上霜", parsed[0].Answer);
        Assert.Equal("长风破浪会有时", parsed[1].Prompt);
        Assert.Equal("直挂云帆济沧海", parsed[1].Answer);
        Assert.Null(parsed[2].Prompt);
        Assert.Equal("ambitious", parsed[2].Answer);
        Assert.All(parsed, item => Assert.Equal(2d, item.Score));

        const string json = """
            {"items":[{"id":"1","prompt":"有雄心的","answer":"ambitious","score":2},{"id":"2","prompt":"坚持","answer":"persist","score":2}]}
            """;
        var fromAi = GradingDictationListHelper.ParseGeneratedItems(json);
        Assert.Equal(2, fromAi.Count);
        Assert.Equal("ambitious", fromAi[0].Answer);
        Assert.Equal("persist", fromAi[1].Answer);
    }

    [Fact]
    public async Task HttpGradingEngine_SupportsEssayDictationAndDictationGenerator()
    {
        var essayReply = """{"student_answer":"全文围绕微光展开","correct_answer":"记叙完整","model_solved_answer":"建议44/50分","verdict":"correct","confidence":0.94,"reason":"建议44/50分：情感真挚，细节生动。","needs_manual_review":false,"review_reason":null,"answer_rect":[0.2,0.4,0.3,0.2],"sub_marks":[]}""";
        var handler = new CapturingHttpHandler(essayReply);
        var opts = new GradingEngineOptions("https://grader.example.test/v1", "vision", "sk-test", 1200, 30, 0.2);
        using var engine = new HttpGradingEngine(opts, handler, TimeSpan.Zero);
        using var crop = new SKBitmap(32, 32);

        var q = new GradingQuestion("1", "微光", new NormalizedRect(0.05, 0.08, 0.9, 0.85), null, 50d);
        var res = await engine.GradeWithContextAsync(
            crop, q, GradingAnswerSource.AiSolved,
            new GradingRunContext(GradingWorkMode.Essay, EssayConfig: new EssayGradingConfig()),
            CancellationToken.None);

        Assert.Equal(GradingVerdict.Correct, res.Verdict);
        Assert.Contains("批改学生手写作文", handler.LastRequestBody!, StringComparison.Ordinal);

        // Dictation AI list generation
        var genHandler = new CapturingHttpHandler("""{"items":[{"id":"1","prompt":"春望首句","answer":"国破山河在","score":2}]}""");
        using var genEngine = new HttpGradingEngine(opts, genHandler, TimeSpan.Zero);
        var generated = await genEngine.GenerateAsync("《春望》", DictationSubject.Chinese, 5, CancellationToken.None);
        Assert.Single(generated);
        Assert.Equal("国破山河在", generated[0].Answer);

        // Wiring defaults to Noop when disabled/walkthrough
        var noopGen = HomeworkGradingWiring.CreateDictationGenerator(
            isWalkthrough: true,
            new HomeworkGradingSettings(Enabled: true, BaseUrl: opts.BaseUrl, Model: opts.Model, ApiKey: opts.ApiKey));
        Assert.IsType<NoopGradingEngine>(noopGen);
    }

    [Fact]
    public void TemplateViewModel_TypeStageFirst_ThenConfigForEssayAndDictation()
    {
        using var temp = new TempTemplateStore();
        var vm = new GradingTemplateViewModel(temp.Store);

        // 第一界面默认显示作业类型选择
        Assert.True(vm.IsTypeStage);
        Assert.False(vm.IsConfigStage);

        // 切入作文设置并直接保存（无需手动框选即可使用整页作文区）
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.Essay);
        Assert.False(vm.IsTypeStage);
        Assert.True(vm.IsConfigStage);
        Assert.True(vm.IsEssayMode);
        Assert.True(vm.CanSave);
        vm.EssaySubject = EssaySubject.English;
        Assert.Equal(15d, vm.EssayTotalScore);
        vm.EssayStrictness = EssayGradingStrictness.Lenient;
        vm.EssayRequirements = "Write a thank-you note in ~100 words.";
        Assert.True(vm.SaveTemplate());

        var savedEssay = temp.Store.Load(vm.Id)!;
        Assert.Equal(GradingWorkMode.Essay, savedEssay.WorkMode);
        Assert.NotNull(savedEssay.EssayConfig);
        Assert.Single(savedEssay.Questions);

        // 切回类型界面 -> 进入默写/听写
        vm.NewTemplate();
        Assert.True(vm.IsTypeStage);
        vm.SelectWorkModeAndEnterSettings(GradingWorkMode.Dictation);
        Assert.True(vm.IsDictationMode);
        Assert.False(vm.CanSave);

        vm.DictationTopic = "八上古诗文默写";
        vm.DictationInputText = "大漠孤烟直 -> 长河落日圆\n会当凌绝顶 -> 一览众山小";
        vm.ParseDictationInputLines();
        Assert.Equal(2, vm.DictationItems.Count);
        Assert.True(vm.CanSave);
        Assert.True(vm.SaveTemplate());

        // 通过 OpenTemplate 打开已保存作业直接停在第 2 界面设置页
        var reopened = new GradingTemplateViewModel(temp.Store);
        Assert.True(reopened.OpenTemplate(vm.Id));
        Assert.True(reopened.IsConfigStage);
        Assert.True(reopened.IsDictationMode);
        Assert.Equal(2, reopened.DictationItems.Count);
        Assert.Equal("八上古诗文默写", reopened.DictationTopic);
    }
}
