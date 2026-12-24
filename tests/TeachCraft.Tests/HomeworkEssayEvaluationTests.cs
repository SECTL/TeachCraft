using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.App;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 试卷内嵌作文深度精批与评价页生成全链路测试：
/// 1) 题级作文标记、分类器、向后兼容快照与评分汇总；
/// 2) 深度作文提示词契约、结构化 JSON 解析与 HttpGradingEngine.GradeEssayAsync；
/// 3) BatchWorkspace 两阶段 AI 批改（前置作文分流 + 运行时 is_essay 自动升级 + 普通卷零打扰 + IsManual 保护）；
/// 4) 试卷尺寸读取、奇偶页智能推荐与自适应评价页排版引擎（不裁字、超页预警与一键精简）；
/// 5) 批次主界面按学生末页后插入评价页、全面隔离不变量、原地替换与单步撤销/重做 + 条件留痕页签；
/// 6) 扫描顺序打印（全部 / 仅原卷 / 仅作文评价 + 仅打留痕保留评价页）与全部导出模式；
/// 7) 模板元信息透传、编辑器快捷动作与 IsManual 人工保护。
/// 全部使用合成姓名（苏晚晴 / 陈屿 / 许砚）与本地临时文件，零网络请求。
/// </summary>
public sealed class HomeworkEssayEvaluationTests
{
    private sealed class RealFileProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "tc-essay-eval-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            SheetStore = new FileEssayEvaluationSheetStore(Path.Combine(Root, "essay-sheets"));
        }

        public string Root { get; }
        public FileEssayEvaluationSheetStore SheetStore { get; }

        public string CreateSyntheticImage(string fileName, int width, int height)
        {
            var path = Path.Combine(Root, fileName);
            using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(SKColors.White);
                using var paint = new SKPaint { Color = new SKColor(40, 40, 40), IsAntialias = true };
                canvas.DrawRect(width * 0.1f, height * 0.1f, width * 0.8f, 20f, paint);
                canvas.DrawRect(width * 0.1f, height * 0.55f, width * 0.8f, height * 0.3f, paint);
            }
            using var image = SKImage.FromBitmap(bmp);
            using var data = image.Encode(SKEncodedImageFormat.Png, 90);
            using var fs = File.Create(path);
            data.SaveTo(fs);
            return path;
        }

        public string CreateSyntheticPdf(string fileName, double widthMm, double heightMm, int pageCount = 1)
        {
            var path = Path.Combine(Root, fileName);
            using var doc = new PdfDocument();
            for (var i = 0; i < pageCount; i++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromMillimeter(widthMm);
                page.Height = XUnit.FromMillimeter(heightMm);
                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawRectangle(XBrushes.White, 0, 0, page.Width.Point, page.Height.Point);
                gfx.DrawRectangle(XPens.Black, 30, 30, page.Width.Point - 60, page.Height.Point - 60);
            }
            doc.Save(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
                        ["message"] = new JsonObject { ["content"] = _replyJson },
                    },
                },
            }.ToJsonString();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class TwoStageFakeEngine : IGradingEngine
    {
        private readonly Func<GradingBatchItem, GradingResult> _batchHandler;
        private readonly Func<GradingQuestion, EssayGradingConfig, SKBitmap, GradingResult> _essayHandler;

        public List<string> BatchQuestionIds { get; } = [];
        public List<(string QuestionId, int CropMaxEdge)> EssayCalls { get; } = [];

        public TwoStageFakeEngine(
            Func<GradingBatchItem, GradingResult> batchHandler,
            Func<GradingQuestion, EssayGradingConfig, SKBitmap, GradingResult> essayHandler)
        {
            _batchHandler = batchHandler;
            _essayHandler = essayHandler;
        }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
            => Task.FromResult(_batchHandler(new GradingBatchItem(Guid.Empty, 1, question, crop)));

        public Task<IReadOnlyList<GradingBatchResult>> GradeBatchWithContextAsync(
            IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source, GradingRunContext context, CancellationToken token)
        {
            var results = new List<GradingBatchResult>(items.Count);
            foreach (var item in items)
            {
                lock (BatchQuestionIds) BatchQuestionIds.Add(item.Question.Id);
                results.Add(new GradingBatchResult(item.PageId, item.Question.Id, _batchHandler(item)));
            }
            return Task.FromResult<IReadOnlyList<GradingBatchResult>>(results);
        }

        public Task<GradingResult> GradeEssayAsync(
            SKBitmap crop, GradingQuestion question, EssayGradingConfig essayConfig, GradingRunContext context, CancellationToken token)
        {
            var maxEdge = Math.Max(crop.Width, crop.Height);
            lock (EssayCalls) EssayCalls.Add((question.Id, maxEdge));
            return Task.FromResult(_essayHandler(question, essayConfig, crop));
        }
    }

    private static GradingResult MakeResult(
        GradingVerdict verdict,
        NormalizedRect rect,
        double score,
        string? studentAnswer = "A",
        string? correctAnswer = "A",
        string? reason = "正确",
        double? maxScore = null,
        bool isManual = false,
        bool isEssay = false,
        EssayEvaluationReport? essayReport = null) =>
        new(
            Verdict: verdict,
            StudentAnswer: studentAnswer,
            CorrectAnswer: correctAnswer,
            ModelSolvedAnswer: null,
            Confidence: 0.94,
            Reason: reason,
            Model: "fake-vision",
            GradedAt: DateTimeOffset.UtcNow,
            Rect: rect,
            Score: score,
            ShowScore: true,
            IsManual: isManual,
            MaxScore: maxScore ?? score,
            IsEssay: isEssay,
            EssayReport: essayReport);

    private static EssayEvaluationReport BuildSampleEnglishReport(bool verbose = false)
    {
        var extraParagraph = verbose
            ? string.Join("\n", Enumerable.Range(1, 14).Select(i =>
                $"Paragraph {i}: Lang Lang's remarkable journey from a three-year-old child practicing scales in Shenyang to performing at the 2008 Beijing Olympic Opening Ceremony and concert halls worldwide demonstrates extraordinary perseverance, cultural confidence, and artistic warmth that continuously motivates students to face setbacks bravely."))
            : "China has many great musicians, and my favourite is Lang Lang. He began playing the piano at three and practiced diligently every day.\nHe performed at the 2008 Beijing Olympic Opening Ceremony and has given concerts around the world as an ambassador for Chinese culture.\nHis spirit of never giving up deeply inspires me whenever I meet challenges in study and life.";

        var strengths = verbose
            ? Enumerable.Range(1, 5).Select(i => new EssayHighlightPoint($"亮点维度 {i}", $"文章第 {i} 处内容紧扣思维导图要点，表达地道连贯，能够结合具体演奏经历自然过渡到个人启发与感悟。")).ToArray()
            : new[]
            {
                new EssayHighlightPoint("要点齐全", "完整涵盖早年经历、重要成就与个人感悟三项思维导图要点。"),
                new EssayHighlightPoint("结构清晰", "三段式展开，衔接词使用自然流畅。"),
            };

        var suggestions = verbose
            ? Enumerable.Range(1, 5).Select(i => new EssayHighlightPoint($"修改建议 {i}", $"第 {i} 处叙述历史事件时需统一动词一般过去时，并适当使用定语从句、状语从句与非谓语结构丰富句式层次。")).ToArray()
            : new[]
            {
                new EssayHighlightPoint("时态统一", "描述 2008 年奥运会经历请统一使用一般过去时。"),
            };

        var words = verbose
            ? Enumerable.Range(1, 6).Select(i => new EssayWordCorrection($"misspelled{i}", $"corrected{i}", $"第 {i} 处拼写与词性需要规范。")).ToArray()
            : new[] { new EssayWordCorrection("achivements", "achievements", "拼写漏字母 e") };

        var goodSentences = verbose
            ? Enumerable.Range(1, 4).Select(i => new EssayMarginNote($"As an ambassador for Chinese culture ({i}), he shares music with the whole world.", "身份概括精准，表达富有画面感与感染力。")).ToArray()
            : new[] { new EssayMarginNote("As an ambassador for Chinese culture, he shares music with the world.", "用词地道，概括准确。") };

        var upgrades = verbose
            ? Enumerable.Range(1, 4).Select(i => new EssayMarginNote($"He works very hard ({i}).", "可用具体细节与倒装或定语从句升格。", "Through years of tireless practice, he turned childhood passion into global excellence.")).ToArray()
            : new[] { new EssayMarginNote("He works very hard.", "可用具体细节升格。", "Through tireless daily practice, he mastered the piano.") };

        var fixes = verbose
            ? Enumerable.Range(1, 4).Select(i => new EssayMarginNote($"He play piano since three ({i}).", "He has played the piano since he was three.", "since 引导时间状语从句，主句须用现在完成时。")).ToArray()
            : new[] { new EssayMarginNote("He play piano since three.", "He has played the piano since he was three.", "主句应用现在完成时。") };

        return new EssayEvaluationReport(
            Subject: EssaySubject.English,
            EarnedScore: 13.0d,
            MaxScore: 15.0d,
            GradeLabel: "A-",
            DetectedGenre: "演讲稿",
            DetectedWordCount: 92,
            DetectedTitle: "My Favourite Musician—Lang Lang",
            OverallComment: "文章紧扣主题，完整涵盖思维导图三个要点，句意清晰、层次分明，注意个别过去时与拼写细节即可冲击满分。",
            Dimensions:
            [
                new("内容要点", 3.0, 3.0, 5),
                new("词汇运用", 2.5, 3.0, 4),
                new("语法准确", 2.0, 3.0, 4),
                new("篇章连贯", 2.5, 3.0, 4),
                new("表达亮点", 3.0, 3.0, 5),
            ],
            Strengths: strengths,
            RevisionSuggestions: suggestions,
            WordCorrections: words,
            GoodSentences: goodSentences,
            UpgradeSuggestions: upgrades,
            SentenceFixes: fixes,
            PolishedEssay: extraParagraph,
            CustomRequirementFeedback: "已完整回应思维导图 3 个核心要点，未出现真实校名与姓名。");
    }

    private static HomeworkBatch BuildSyntheticBatch(
        TempWorkspace ws,
        int pagesPerStudent,
        out HomeworkStudent stu1,
        out HomeworkStudent stu2)
    {
        var batch = HomeworkBatch.Create("九年级英语Unit7测试");
        var cls = new HomeworkClass(Guid.NewGuid(), "九(1)班");
        stu1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        stu2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [stu1, stu2]);
        batch.SetExpectedPages(pagesPerStudent);

        for (var s = 0; s < 2; s++)
        {
            var student = s == 0 ? stu1 : stu2;
            for (var p = 1; p <= pagesPerStudent; p++)
            {
                var img = ws.CreateSyntheticImage($"s{s + 1}_p{p}.png", 1240, 1754);
                Assert.True(batch.TryAddPage(img, HomeworkPageKind.Image, 1, $"hash_{s}_{p}", 1240, 1754, out var page, out var addErr), addErr);
                batch.Match(page!.Id, student.Id);
            }
        }

        return batch;
    }

    // ------------------------------------------------------------------
    // 1. Models, Classifier, Snapshot Backward Compatibility & Score Resolution
    // ------------------------------------------------------------------

    [Fact]
    public void EssayClassifier_And_Models_RoundTrip_And_KeepLegacyCompatibility()
    {
        var essayQ = new GradingQuestion(
            "81", "B. 书面表达（本题15分）My Favourite Musician—Lang Lang",
            new NormalizedRect(0.08, 0.50, 0.84, 0.42),
            null, 15d, "不少于80词",
            IsEssay: null);
        var objectiveQ = new GradingQuestion(
            "56", "阅读理解中关于作文的一道选择题",
            new NormalizedRect(0.08, 0.10, 0.84, 0.12),
            "B", 2d,
            IsEssay: null);
        var disabledQ = essayQ with { Id = "82", IsEssay = false };

        var paperTpl = new GradingTemplate(
            Guid.NewGuid(), "九年级英语Unit7", 1240, 1754,
            GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points, [objectiveQ, essayQ, disabledQ],
            GradingWorkMode.Paper,
            EssayTraceSettings: EssayEvaluationTraceSettings.DefaultForBack);

        Assert.True(GradingQuestionEssayClassifier.ShouldGradeAsEssayUpfront(paperTpl, essayQ));
        Assert.Equal(EssaySubject.English, GradingQuestionEssayClassifier.InferSubject(essayQ, paperTpl));
        Assert.False(GradingQuestionEssayClassifier.ShouldGradeAsEssayUpfront(paperTpl, objectiveQ));
        Assert.False(GradingQuestionEssayClassifier.ShouldGradeAsEssayUpfront(paperTpl, disabledQ));

        // 模板序列化往返保留题级 IsEssay / EssayConfig 与 EssayTraceSettings
        var json = GradingTemplate.ToJson(paperTpl);
        var restoredTpl = GradingTemplate.FromJson(json);
        Assert.NotNull(restoredTpl.EssayTraceSettings);
        Assert.Equal(EssayPrintMode.OriginalPaperBack, restoredTpl.EssayTraceSettings!.PrintMode);
        Assert.Equal(false, restoredTpl.Questions.First(q => q.Id == "82").IsEssay);

        // GradingMarkRenderer.ResolveScores 对作文精批结果返回精确得分与满分
        var report = BuildSampleEnglishReport();
        var essayResult = MakeResult(
            GradingVerdict.Partial, essayQ.Rect, 13d,
            studentAnswer: "Lang Lang is my favourite musician.", correctAnswer: null,
            reason: "语言流畅", maxScore: 15d, isEssay: true, essayReport: report);
        var (earned, max) = GradingMarkRenderer.ResolveScores(essayResult);
        Assert.Equal(13d, earned);
        Assert.Equal(15d, max);

        // GradingVerdictBreakdown 对作文部分得分也统计真实得分
        var breakdown = GradingVerdictBreakdown.FromResults([essayResult]);
        Assert.Equal(13d, breakdown.CorrectScore);
        Assert.Equal(15d, breakdown.TotalScore);

        // 快照往返保存 EssayEvaluation 页与 EssayTraceSettings
        using var ws = new TempWorkspace();
        var batch = BuildSyntheticBatch(ws, 1, out var stu1, out _);
        batch.SetEssayTraceSettings(EssayEvaluationTraceSettings.DefaultForBlankPaper);
        batch.SetGrading(batch.Pages[0].Id, new Dictionary<string, GradingResult> { ["81"] = essayResult });
        var sheetPath = ws.CreateSyntheticImage("sheet1.png", 1240, 1754);
        batch.ReplaceStudentEssayEvaluationPages(stu1.Id,
        [
            new EssayInsertedPageSpec(
                sheetPath, 1240, 1754, "sh1",
                new EssayEvaluationPageMeta("81", 1, 1, EssayPrintMode.BlankPaper, false, "A4 (210×297mm)")),
        ]);

        var snap = batch.Snapshot(DateTimeOffset.UtcNow);
        var snapJson = JsonSerializer.Serialize(snap);
        var restoredSnap = JsonSerializer.Deserialize<HomeworkBatchSnapshot>(snapJson)!;
        var restoredBatch = HomeworkBatch.Restore(restoredSnap);

        Assert.Equal(EssayPrintMode.BlankPaper, restoredBatch.EssayTraceSettings?.PrintMode);
        Assert.True(restoredBatch.HasAnyEssayEvaluationReport());
        var evalPages = restoredBatch.EssayEvaluationPagesOf(stu1.Id);
        Assert.Single(evalPages);
        Assert.Equal("81", evalPages[0].EssayEvaluationMeta?.SourceQuestionId);
        Assert.Equal("A4 (210×297mm)", evalPages[0].EssayEvaluationMeta?.PaperSizeLabel);
    }

    // ------------------------------------------------------------------
    // 2. Deep Essay Prompt Contract, Parsing & HttpGradingEngine.GradeEssayAsync
    // ------------------------------------------------------------------

    [Fact]
    public async Task DeepEssayPrompt_And_HttpGradingEngine_ParseStructuredReport()
    {
        var lastLine = EssayGradingPrompt.DeepEssaySystem
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];
        Assert.Contains("只输出一个 JSON 对象", lastLine, StringComparison.Ordinal);
        Assert.Contains("不要 Markdown 代码块", lastLine, StringComparison.Ordinal);

        Assert.Contains("is_essay", GradingPrompt.System, StringComparison.Ordinal);
        Assert.Contains("is_essay", GradingBatchPrompt.System, StringComparison.Ordinal);
        Assert.Contains("is_essay", GradingBatchPrompt.AnswerCardSystem, StringComparison.Ordinal);

        var q = new GradingQuestion("81", "书面表达：My Favourite Musician—Lang Lang",
            new NormalizedRect(0.05, 0.50, 0.90, 0.45), null, 15d, "包含3个要点，80词左右", IsEssay: true);
        var cfg = new EssayGradingConfig(EssaySubject.English, "演讲稿", EssayGradingStrictness.Strict, 15d, "不要出现真实姓名", 80);
        var userPrompt = EssayGradingPrompt.BuildDeepUser(q, cfg, new GradingRunContext(GradingWorkMode.Paper, "九年级英语"));
        Assert.Contains("英语作文", userPrompt, StringComparison.Ordinal);
        Assert.Contains("essay_report", userPrompt, StringComparison.Ordinal);
        Assert.Contains("80", userPrompt, StringComparison.Ordinal);

        const string replyJson = """
        {
          "verdict": "partial",
          "confidence": 0.95,
          "student_answer": "China has many great musicians...",
          "reason": "要点完整，表达自然，偶有拼写失误。",
          "needs_manual_review": false,
          "answer_rect": [0.05, 0.08, 0.9, 0.8],
          "essay_report": {
            "subject": "english",
            "earned_score": 13.5,
            "max_score": 15,
            "grade_label": "A",
            "detected_genre": "演讲稿",
            "detected_word_count": 90,
            "detected_title": "My Favourite Musician—Lang Lang",
            "overall_comment": "全文紧扣朗朗主题，要点无遗漏，结尾升华自然。",
            "dimensions": [
              {"name": "内容要点", "earned": 3, "max": 3, "stars": 5},
              {"name": "语法准确", "earned": 2.5, "max": 3, "stars": 4}
            ],
            "strengths": [{"tag": "切题自然", "detail": "三个思维导图要点均有展开。"}],
            "revision_suggestions": [{"tag": "时态一致", "detail": "奥运经历建议统一用一般过去时。"}],
            "word_corrections": [{"original": "achivement", "corrected": "achievement", "note": "漏写字母 e"}],
            "good_sentences": [{"original": "He is an ambassador for Chinese culture.", "comment": "措辞准确地道。"}],
            "upgrade_suggestions": [{"original": "He works hard.", "comment": "增加细节。", "improved": "He practiced tirelessly for hours every day."}],
            "sentence_fixes": [{"original": "He play piano well.", "comment": "He plays the piano well.", "improved": "第三人称单数需加 s。"}],
            "polished_essay": "China has many great musicians, and Lang Lang is my favourite.",
            "custom_requirement_feedback": "未泄露真实姓名，字数达标。"
          }
        }
        """;

        var parsed = EssayGradingPrompt.ParseDeepResult(replyJson, q, cfg);
        Assert.True(parsed.IsEssay);
        Assert.NotNull(parsed.EssayReport);
        Assert.Equal(13.5d, parsed.Score);
        Assert.Equal(15d, parsed.MaxScore);
        Assert.Equal("A", parsed.EssayReport!.GradeLabel);
        Assert.Equal(2, parsed.EssayReport.Dimensions!.Count);
        Assert.Single(parsed.EssayReport.WordCorrections!);
        Assert.Single(parsed.EssayReport.GoodSentences!);
        Assert.Contains("Lang Lang", parsed.EssayReport.PolishedEssay!);

        // 通过 HttpGradingEngine.GradeEssayAsync 端到端走查（纯内存假 Handler）
        var handler = new CapturingHttpHandler(replyJson);
        var opts = new GradingEngineOptions("https://essay.example.test/v1", "vision", "sk-test", 2200, 30, 0.2);
        using var engine = new HttpGradingEngine(opts, handler, TimeSpan.Zero);
        using var crop = new SKBitmap(64, 64);

        var httpRes = await engine.GradeEssayAsync(crop, q, cfg, new GradingRunContext(GradingWorkMode.Paper), CancellationToken.None);
        Assert.Equal(1, handler.CallCount);
        Assert.Contains("essay_report", handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.True(httpRes.IsEssay);
        Assert.NotNull(httpRes.EssayReport);
        Assert.Equal(13.5d, httpRes.EssayReport!.EarnedScore);
    }

    // ------------------------------------------------------------------
    // 3. Two-Stage RunGradingAsync (Upfront + Runtime Auto-Upgrade + No-Essay Quiet Path)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Workspace_TwoStageGrading_UpfrontAndRuntimeAutoUpgrade_And_QuietWhenNoEssay()
    {
        using var ws = new TempWorkspace();
        var batch = BuildSyntheticBatch(ws, 1, out _, out _);
        var vm = new BatchWorkspaceViewModel(batch, essaySheetStore: ws.SheetStore);
        var settings = HomeworkGradingSettings.Default with { Enabled = true, MaxParallelism = 2 };

        // 场景 A：试卷含普通选择题 Q1 + 显式作文题 Q81
        var q1 = new GradingQuestion("1", "单项选择", new NormalizedRect(0.05, 0.05, 0.90, 0.35), "A", 2d, IsEssay: null);
        var q81 = new GradingQuestion("81", "书面表达", new NormalizedRect(0.05, 0.48, 0.90, 0.45), null, 15d, IsEssay: true,
            EssayConfig: new EssayGradingConfig(EssaySubject.English, "演讲稿", EssayGradingStrictness.Strict, 15d, null, 80));
        var mixedTpl = new GradingTemplate(
            Guid.NewGuid(), "综合试卷", 1240, 1754,
            GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SeparateDocument,
            GradingScoreMode.Points, [q1, q81], GradingWorkMode.Paper);
        vm.ConfigureGrading(settings, [mixedTpl]);

        var sampleReport = BuildSampleEnglishReport();
        var engine = new TwoStageFakeEngine(
            batchHandler: item => MakeResult(GradingVerdict.Correct, item.Question.Rect, item.Question.Score),
            essayHandler: (q, _, _) => MakeResult(
                GradingVerdict.Partial, q.Rect, 13d,
                studentAnswer: "Lang Lang essay", correctAnswer: null, reason: "语言流畅",
                maxScore: 15d, isEssay: true, essayReport: sampleReport));

        await vm.RunGradingAsync(mixedTpl, engine, settings, null, CancellationToken.None);

        Assert.Equal(2, engine.BatchQuestionIds.Count);
        Assert.All(engine.BatchQuestionIds, id => Assert.Equal("1", id));
        Assert.Equal(2, engine.EssayCalls.Count);
        Assert.All(engine.EssayCalls, c => Assert.Equal("81", c.QuestionId));
        Assert.True(vm.LastGradingDetectedEssay);
        Assert.True(vm.HasEssayGrading);

        // 场景 B：中性题干 Q2（IsEssay = null），常规批改返回 is_essay: true -> 运行时自动升级精批
        var batchB = BuildSyntheticBatch(ws, 1, out _, out _);
        var vmB = new BatchWorkspaceViewModel(batchB, essaySheetStore: ws.SheetStore);
        var qNeutral1 = new GradingQuestion("1", "题1", new NormalizedRect(0.05, 0.05, 0.90, 0.35), "A", 2d, IsEssay: null);
        var qNeutral2 = new GradingQuestion("2", "题2", new NormalizedRect(0.05, 0.48, 0.90, 0.45), null, 15d, IsEssay: null);
        var autoTpl = new GradingTemplate(
            Guid.NewGuid(), "未标记作文卷", 1240, 1754,
            GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points, [qNeutral1, qNeutral2], GradingWorkMode.Paper);
        vmB.ConfigureGrading(settings, [autoTpl]);

        var autoEngine = new TwoStageFakeEngine(
            batchHandler: item => item.Question.Id == "2"
                ? MakeResult(GradingVerdict.Partial, item.Question.Rect, 12d,
                    studentAnswer: "Student wrote a full essay", correctAnswer: null, reason: "检测到短文写作",
                    maxScore: 15d, isEssay: true)
                : MakeResult(GradingVerdict.Correct, item.Question.Rect, item.Question.Score, isEssay: false),
            essayHandler: (q, _, _) => MakeResult(
                GradingVerdict.Partial, q.Rect, 13d,
                studentAnswer: "Full essay text", correctAnswer: null, reason: "深度精批完成",
                maxScore: 15d, isEssay: true, essayReport: sampleReport));

        await vmB.RunGradingAsync(autoTpl, autoEngine, settings, null, CancellationToken.None);

        Assert.Equal(4, autoEngine.BatchQuestionIds.Count); // 2 students * (Q1 + Q2)
        Assert.Equal(2, autoEngine.EssayCalls.Count);       // Q2 auto-upgraded for both students
        Assert.All(autoEngine.EssayCalls, c => Assert.Equal("2", c.QuestionId));
        Assert.True(vmB.LastGradingDetectedEssay);
        Assert.True(vmB.HasEssayGrading);

        // 场景 C：普通无作文试卷 -> 不触发 GradeEssayAsync，LastGradingDetectedEssay = false
        var batchC = BuildSyntheticBatch(ws, 1, out _, out _);
        var vmC = new BatchWorkspaceViewModel(batchC, essaySheetStore: ws.SheetStore);
        var plainTpl = new GradingTemplate(
            Guid.NewGuid(), "纯选择题卷", 1240, 1754,
            GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points, [qNeutral1], GradingWorkMode.Paper);
        vmC.ConfigureGrading(settings, [plainTpl]);

        var plainEngine = new TwoStageFakeEngine(
            batchHandler: item => MakeResult(GradingVerdict.Correct, item.Question.Rect, item.Question.Score, isEssay: false),
            essayHandler: (_, _, _) => throw new InvalidOperationException("普通卷不应调用作文精批"));

        await vmC.RunGradingAsync(plainTpl, plainEngine, settings, null, CancellationToken.None);

        Assert.Empty(plainEngine.EssayCalls);
        Assert.False(vmC.LastGradingDetectedEssay);
        Assert.False(vmC.HasEssayGrading);
    }

    // ------------------------------------------------------------------
    // 4. Paper Size Reader & Adaptive Sheet Renderer (Zero Clipping + Overflow Hints)
    // ------------------------------------------------------------------

    [Fact]
    public void PaperSizeReader_And_AdaptiveRenderer_ReadExactDimensions_NeverClip_AndAlertOverflow()
    {
        using var ws = new TempWorkspace();

        // PDF 精确读取 A3 横版尺寸
        var a3Pdf = ws.CreateSyntheticPdf("exam_a3.pdf", 420, 297);
        var a3Page = new HomeworkPage
        {
            Id = Guid.NewGuid(),
            SourcePath = a3Pdf,
            Kind = HomeworkPageKind.PdfPage,
            SourcePageNumber = 1,
            PixelWidth = 3508,
            PixelHeight = 2480,
        };
        var readA3 = HomeworkPaperSizeReader.ReadFromPage(a3Page);
        Assert.True(readA3.FromExactMetadata);
        Assert.InRange(readA3.WidthMm, 418, 422);
        Assert.InRange(readA3.HeightMm, 295, 299);

        // 奇偶页推荐：奇数页推荐原卷背面留痕，偶数页推荐空白纸打印评价
        var sampleRes = MakeResult(
            GradingVerdict.Partial, new NormalizedRect(0.05, 0.5, 0.9, 0.45), 13d,
            maxScore: 15d, isEssay: true, essayReport: BuildSampleEnglishReport(verbose: false));

        var oddBatch = BuildSyntheticBatch(ws, 3, out var oddS1, out var oddS2);
        // 尚无作文报告时按 ExpectedPagesPerStudent 兜底推荐
        Assert.Equal(EssayPrintMode.OriginalPaperBack, HomeworkPaperSizeReader.AnalyzeBatchParity(oddBatch).RecommendedPrintMode);
        oddBatch.SetGrading(oddBatch.OriginalPagesOf(oddS1.Id)[^1].Id, new Dictionary<string, GradingResult> { ["81"] = sampleRes });
        oddBatch.SetGrading(oddBatch.OriginalPagesOf(oddS2.Id)[^1].Id, new Dictionary<string, GradingResult> { ["81"] = sampleRes });
        var oddParity = HomeworkPaperSizeReader.AnalyzeBatchParity(oddBatch);
        Assert.Equal(EssayPrintMode.OriginalPaperBack, oddParity.RecommendedPrintMode);
        Assert.Equal(2, oddParity.OddPageStudentCount);
        Assert.Equal(0, oddParity.EvenPageStudentCount);

        var evenBatch = BuildSyntheticBatch(ws, 4, out var evenS1, out var evenS2);
        evenBatch.SetGrading(evenBatch.OriginalPagesOf(evenS1.Id)[^1].Id, new Dictionary<string, GradingResult> { ["81"] = sampleRes });
        evenBatch.SetGrading(evenBatch.OriginalPagesOf(evenS2.Id)[^1].Id, new Dictionary<string, GradingResult> { ["81"] = sampleRes });
        var evenParity = HomeworkPaperSizeReader.AnalyzeBatchParity(evenBatch);
        Assert.Equal(EssayPrintMode.BlankPaper, evenParity.RecommendedPrintMode);
        Assert.Equal(0, evenParity.OddPageStudentCount);
        Assert.Equal(2, evenParity.EvenPageStudentCount);

        // 常规报告在 A4 上完整落在 1 页内
        var normalCtx = new EssaySheetContext("苏晚晴", "01", "九(1)班", "九年级英语Unit7", "81", BuildSampleEnglishReport(verbose: false));
        var a4Paper = HomeworkPaperSizeReader.ResolveBlankPaperSize(EssayBlankPaperSize.A4, null);
        using (var normalRender = EssayEvaluationSheetRenderer.Render(normalCtx, EssayEvaluationTraceSettings.DefaultForBack, a4Paper))
        {
            Assert.Single(normalRender.Pages);
            Assert.False(normalRender.ExceedsSinglePage);
            Assert.False(normalRender.IsBackPrintOverflow);
            Assert.True(normalRender.EffectiveBodyFontPt >= 8.2d);
        }

        // 超长报告在 16K 原卷背面模式：绝不截断，完整拆成 >= 2 页，并给出超页提醒与精简建议
        var verboseCtx = new EssaySheetContext("陈屿", "02", "九(1)班", "九年级英语Unit7", "81", BuildSampleEnglishReport(verbose: true));
        var k16Paper = HomeworkPaperSizeReader.ResolveBlankPaperSize(EssayBlankPaperSize.K16, null);
        var fullBackSettings = EssayEvaluationTraceSettings.DefaultForBack with
        {
            ShowPolishedEssay = true,
            ShowWordCorrections = true,
            ShowGoodSentences = true,
            ShowUpgradeSuggestions = true,
            ShowSentenceFixes = true,
        };
        using (var overflowRender = EssayEvaluationSheetRenderer.Render(verboseCtx, fullBackSettings, k16Paper))
        {
            Assert.True(overflowRender.Pages.Count >= 2);
            Assert.True(overflowRender.ExceedsSinglePage);
            Assert.True(overflowRender.IsBackPrintOverflow);
            Assert.True(overflowRender.EffectiveBodyFontPt >= 8.2d);
            Assert.NotEmpty(overflowRender.SuggestedTrimHints);
        }

        // 关闭全文润色 + 改紧凑排版后页数显著减少
        var trimmedMeasure = EssayEvaluationSheetRenderer.Measure(
            verboseCtx,
            fullBackSettings with { ShowPolishedEssay = false, Density = EssayLayoutDensity.Compact },
            a4Paper);
        var fullMeasure = EssayEvaluationSheetRenderer.Measure(verboseCtx, fullBackSettings, a4Paper);
        Assert.True(trimmedMeasure.PageCount < fullMeasure.PageCount);
    }

    // ------------------------------------------------------------------
    // 5. Workspace Insertion, Full Isolation, Idempotent Replace, Undo/Redo & Conditional UI
    // ------------------------------------------------------------------

    [Fact]
    public async Task Workspace_InsertEssayPages_MaintainsOrder_Isolation_UndoRedo_And_ConditionalMarkTab()
    {
        using var ws = new TempWorkspace();
        var batch = BuildSyntheticBatch(ws, 3, out var stu1, out var stu2);
        var q81 = new GradingQuestion("81", "书面表达", new NormalizedRect(0.05, 0.50, 0.90, 0.45), null, 15d, IsEssay: true);
        var tpl = new GradingTemplate(
            Guid.NewGuid(), "九年级英语Unit7", 1240, 1754,
            GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points, [q81], GradingWorkMode.Paper);

        var essayResult = MakeResult(
            GradingVerdict.Partial, q81.Rect, 13d,
            studentAnswer: "Lang Lang essay", correctAnswer: null, reason: "语言流畅",
            maxScore: 15d, isEssay: true, essayReport: BuildSampleEnglishReport(verbose: false));

        // 仅在每个学生的最后一张原卷（第 3 页）挂上作文结果
        batch.SetGrading(batch.OriginalPagesOf(stu1.Id)[^1].Id, new Dictionary<string, GradingResult> { ["81"] = essayResult });
        batch.SetGrading(batch.OriginalPagesOf(stu2.Id)[^1].Id, new Dictionary<string, GradingResult> { ["81"] = essayResult });

        var vm = new BatchWorkspaceViewModel(batch, essaySheetStore: ws.SheetStore);
        vm.ConfigureGrading(HomeworkGradingSettings.Default, [tpl]);

        var backSettings = EssayEvaluationTraceSettings.DefaultForBack;
        var outcome = await vm.ApplyEssayEvaluationPagesAsync(backSettings);

        Assert.Equal(2, outcome.StudentCount);
        Assert.Equal(2, outcome.InsertedPageCount);
        Assert.Equal(0, outcome.OverflowStudentCount);
        Assert.True(vm.HasEssayEvaluationPages);

        // 顺序校验：苏晚晴 3 张原卷后紧跟苏晚晴评价页，陈屿 3 张原卷后紧跟陈屿评价页
        Assert.Equal(8, batch.Pages.Count);
        Assert.Equal(stu1.Id, batch.Pages[3].StudentId);
        Assert.Equal(HomeworkPageKind.EssayEvaluation, batch.Pages[3].Kind);
        Assert.Equal(stu2.Id, batch.Pages[7].StudentId);
        Assert.Equal(HomeworkPageKind.EssayEvaluation, batch.Pages[7].Kind);

        // 全面隔离校验：应交页数 / 进度表 / 按题批 / 模板页码均不把评价页算成学生原卷页
        Assert.Empty(batch.IncompleteStudents);
        Assert.Equal(0, batch.MissingPageCount);
        var progressRows = ClassProgressIndex.Build(batch, tpl);
        Assert.All(progressRows, r => Assert.Equal(3, r.PageCount));
        var qMajorProgress = QuestionMajorIndex.Progress(batch, tpl, "81");
        Assert.Equal(6, qMajorProgress.Total); // 2 students * 3 original pages, NOT 8
        var pageNumbers = GradingTemplate.BuildStudentPageNumbers(batch.Pages);
        Assert.Equal(6, pageNumbers.Count);
        Assert.DoesNotContain(batch.Pages[3].Id, pageNumbers.Keys);

        // 再次应用不同设置（空白纸含全文润色）-> 原地替换不重复叠加
        var blankSettings = EssayEvaluationTraceSettings.DefaultForBlankPaper;
        var outcome2 = await vm.ApplyEssayEvaluationPagesAsync(blankSettings);
        Assert.Equal(2, outcome2.StudentCount);
        Assert.All(batch.EssayEvaluationPagesOf(stu1.Id), p => Assert.Equal(EssayPrintMode.BlankPaper, p.EssayEvaluationMeta?.PrintMode));
        Assert.Equal(3, batch.OriginalPagesOf(stu1.Id).Count);

        // 单步撤销回到上一次设置，再撤一步回到插入前（仅剩 6 张原卷）
        vm.Undo();
        Assert.All(batch.EssayEvaluationPagesOf(stu1.Id), p => Assert.Equal(EssayPrintMode.OriginalPaperBack, p.EssayEvaluationMeta?.PrintMode));
        vm.Undo();
        Assert.Equal(6, batch.Pages.Count);
        Assert.False(vm.HasEssayEvaluationPages);

        // 重做恢复评价页
        vm.Redo();
        Assert.Equal(8, batch.Pages.Count);
        Assert.True(vm.HasEssayEvaluationPages);

        // 条件留痕设置页签：无作文不显示页签，有作文才显示页签
        using var plainMarkVm = new GradingMarkSettingsViewModel(renderPreviewBitmap: false);
        Assert.False(plainMarkVm.HasEssayEditor);
        Assert.Null(plainMarkVm.BuildResult().EssayTraceSettings);

        using var essayEditorVm = new EssayEvaluationEditorViewModel(batch, tpl, backSettings, renderPreviewBitmap: false);
        using var essayMarkVm = new GradingMarkSettingsViewModel(essayEditor: essayEditorVm, renderPreviewBitmap: false);
        Assert.True(essayMarkVm.HasEssayEditor);
        essayMarkVm.SelectEssayTab();
        Assert.True(essayMarkVm.IsEssayTabSelected);
        essayEditorVm.TogglePolishedEssay();
        Assert.True(essayMarkVm.BuildResult().EssayTraceSettings?.ShowPolishedEssay);
    }

    // ------------------------------------------------------------------
    // 6. Scan-Order Print & Export Pipelines
    // ------------------------------------------------------------------

    [Fact]
    public async Task ScanOrderPrint_And_Exporters_HandleEssayEvaluationPagesCleanly()
    {
        using var ws = new TempWorkspace();
        var batch = BuildSyntheticBatch(ws, 1, out var stu1, out var stu2);
        var q81 = new GradingQuestion("81", "书面表达", new NormalizedRect(0.05, 0.50, 0.90, 0.45), null, 15d, IsEssay: true);
        var tpl = new GradingTemplate(
            Guid.NewGuid(), "英语写作", 1240, 1754,
            GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points, [q81], GradingWorkMode.Paper);

        var essayResult = MakeResult(
            GradingVerdict.Partial, q81.Rect, 13d,
            studentAnswer: "Lang Lang essay", correctAnswer: null, reason: "语言流畅",
            maxScore: 15d, isEssay: true, essayReport: BuildSampleEnglishReport(verbose: false));
        batch.SetGrading(batch.OriginalPagesOf(stu1.Id)[0].Id, new Dictionary<string, GradingResult> { ["81"] = essayResult });
        batch.SetGrading(batch.OriginalPagesOf(stu2.Id)[0].Id, new Dictionary<string, GradingResult> { ["81"] = essayResult });

        var vm = new BatchWorkspaceViewModel(batch, essaySheetStore: ws.SheetStore);
        vm.ConfigureGrading(HomeworkGradingSettings.Default, [tpl]);
        await vm.ApplyEssayEvaluationPagesAsync(EssayEvaluationTraceSettings.DefaultForBack);

        // 1) ScanOrderPrintRenderer 三种页过滤 + 仅打留痕仍保留作文评价页
        var allSummary = ScanOrderPrintRenderer.Summarize(batch, oneBasedPages: null, pageFilter: ScanOrderPageFilter.AllPages);
        Assert.Equal(4, allSummary.TotalPages);
        Assert.Equal(2, allSummary.EssayEvaluationPages);
        Assert.Equal(0, allSummary.UngradedPages);

        var origOnlySummary = ScanOrderPrintRenderer.Summarize(
            batch, oneBasedPages: null, pageFilter: ScanOrderPageFilter.OriginalPagesOnly);
        Assert.Equal(2, origOnlySummary.TotalPages);
        Assert.Equal(0, origOnlySummary.EssayEvaluationPages);

        var essayOnlySummary = ScanOrderPrintRenderer.Summarize(
            batch, oneBasedPages: null, pageFilter: ScanOrderPageFilter.EssayEvaluationOnly);
        Assert.Equal(2, essayOnlySummary.TotalPages);
        Assert.Equal(2, essayOnlySummary.EssayEvaluationPages);

        var scanPdfPath = Path.Combine(ws.Root, "scan-overlay.pdf");
        ScanOrderPrintRenderer.WriteScanOrderPdf(
            batch, scanPdfPath, GradingMarkStyle.Default,
            ScanOrderContentMode.MarksOnlyOverlay, ScanOrderPaperMode.AutoMatchPage,
            pageFilter: ScanOrderPageFilter.AllPages);
        Assert.True(File.Exists(scanPdfPath));
        using (var pdf = PdfReader.Open(scanPdfPath, PdfDocumentOpenMode.Import))
            Assert.Equal(4, pdf.PageCount);

        var essayOnlyPdfPath = Path.Combine(ws.Root, "essay-only.pdf");
        ScanOrderPrintRenderer.WriteScanOrderPdf(
            batch, essayOnlyPdfPath, GradingMarkStyle.Default,
            ScanOrderContentMode.MarksOnlyOverlay, ScanOrderPaperMode.AutoMatchPage,
            pageFilter: ScanOrderPageFilter.EssayEvaluationOnly);
        using (var pdf = PdfReader.Open(essayOnlyPdfPath, PdfDocumentOpenMode.Import))
            Assert.Equal(2, pdf.PageCount);

        // 2) HomeworkExporter：MergePdf / GradedArchive / MarksOnly 均正常导出作文评价页
        var probe = new RealFileProbe();
        foreach (var mode in new[] { HomeworkExportMode.MergePdf, HomeworkExportMode.GradedArchive, HomeworkExportMode.MarksOnly })
        {
            var outDir = Path.Combine(ws.Root, $"out-{mode}");
            var expOpts = new HomeworkExportOptions(outDir, mode, OverwriteExisting: true, MarkStyle: GradingMarkStyle.Default);
            var plan = HomeworkExportPlanner.Build(batch, expOpts, probe);
            var result = HomeworkExporter.Execute(batch, expOpts, plan);
            Assert.True(result.FilesWritten >= 2);
            Assert.Equal(2, result.StudentsWritten);
            Assert.Empty(result.Warnings);
        }

        // 检查合并 PDF 每个学生含 2 页（原卷 + 评价页）
        var mergedFiles = Directory.GetFiles(Path.Combine(ws.Root, $"out-{HomeworkExportMode.MergePdf}"), "*.pdf", SearchOption.AllDirectories);
        Assert.Equal(2, mergedFiles.Length);
        foreach (var f in mergedFiles)
        {
            using var pdf = PdfReader.Open(f, PdfDocumentOpenMode.Import);
            Assert.Equal(2, pdf.PageCount);
        }
    }

    // ------------------------------------------------------------------
    // 7. Template Propagation, Editor Quick Actions & IsManual Protection
    // ------------------------------------------------------------------

    [Fact]
    public async Task TemplateViewModel_PropagatesEssayMetadata_And_EditorQuickActions_And_ManualProtection()
    {
        // 1) GradingTemplateViewModel：自动框选与原卷识读透传 IsEssay / Subject / Genre / MinWordCount
        var tplVm = new GradingTemplateViewModel(new NoopGradingTemplateStore());
        tplVm.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);
        tplVm.ApplyReferenceExtraction(new ReferencePaperExtraction(
            "九年级英语 Unit 7",
            [
                new ExtractedReferenceQuestion("1", "单项选择", "A", 2d, null, 1, null, IsEssay: false),
                new ExtractedReferenceQuestion("81", "书面表达：My Favourite Musician", null, 15d, "不少于80词", 4, null,
                    IsEssay: true, EssaySubject: EssaySubject.English, EssayGenre: "演讲稿", EssayMinWordCount: 80),
            ],
            0, 0));
        tplVm.ApplyAutoDetectedRegions(
        [
            new DetectedQuestionRegion("1", "单项选择", new NormalizedRect(0.05, 0.05, 0.90, 0.30)),
            new DetectedQuestionRegion("81", "书面表达", new NormalizedRect(0.05, 0.45, 0.90, 0.45),
                IsEssay: true, EssaySubject: EssaySubject.English, EssayGenre: "演讲稿", EssayMinWordCount: 80),
        ]);

        var essayRow = tplVm.Questions.First(q => q.Id == "81");
        Assert.True(essayRow.IsEssayExplicit);
        Assert.Equal(EssaySubject.English, essayRow.EssaySubject);
        Assert.Equal("演讲稿", essayRow.EssayGenre);
        Assert.Equal(80, essayRow.EssayMinWordCount);
        Assert.True(tplVm.TryBuildTemplate(out var built, out var err), err);
        Assert.True(built!.Questions.First(q => q.Id == "81").IsEssay);
        Assert.Equal(EssaySubject.English, built.Questions.First(q => q.Id == "81").EssayConfig?.Subject);

        // 2) EssayEvaluationEditorViewModel：超页检测与快捷动作（零 AI 重排）
        using var ws = new TempWorkspace();
        var batch = BuildSyntheticBatch(ws, 1, out var stu1, out _);
        var q81 = built.Questions.First(q => q.Id == "81");
        var verboseReport = BuildSampleEnglishReport(verbose: true);
        var manualEssayResult = MakeResult(
            GradingVerdict.Correct, q81.Rect, 14d,
            studentAnswer: "Original essay", correctAnswer: null, reason: "老师已确认",
            maxScore: 15d, isManual: true, isEssay: true, essayReport: verboseReport);
        batch.SetGrading(batch.OriginalPagesOf(stu1.Id)[0].Id, new Dictionary<string, GradingResult> { ["81"] = manualEssayResult });

        using var editorVm = new EssayEvaluationEditorViewModel(
            batch, built,
            EssayEvaluationTraceSettings.DefaultForBack with { ShowPolishedEssay = true },
            renderPreviewBitmap: false);
        Assert.True(editorVm.HasBackOverflowWarning);
        editorVm.QuickTrimForSingleBackPage();
        Assert.False(editorVm.Settings.ShowPolishedEssay);
        Assert.Equal(EssayLayoutDensity.Compact, editorVm.Settings.Density);
        editorVm.SwitchToBlankPaperMode();
        Assert.True(editorVm.IsBlankPaperMode);

        // 3) IsManual 保护：已人工确认的作文题在重批时绝不被覆盖
        var vm = new BatchWorkspaceViewModel(batch, essaySheetStore: ws.SheetStore);
        var settings = HomeworkGradingSettings.Default with { Enabled = true, MaxParallelism = 1 };
        var fakeEngine = new TwoStageFakeEngine(
            batchHandler: item => MakeResult(GradingVerdict.Correct, item.Question.Rect, item.Question.Score),
            essayHandler: (q, _, _) => MakeResult(
                GradingVerdict.Partial, q.Rect, 10d,
                studentAnswer: "New AI essay", correctAnswer: null, reason: "AI重批",
                maxScore: 15d, isEssay: true, essayReport: BuildSampleEnglishReport()));

        await vm.RunGradingAsync(built, fakeEngine, settings, null, CancellationToken.None);

        // stu1 的 Q81 已被人工确认，不应被重批覆盖（仅 stu2 的 Q81 被调）
        Assert.Single(fakeEngine.EssayCalls);
        Assert.Equal(14d, batch.OriginalPagesOf(stu1.Id)[0].Grading!["81"].Score);
        Assert.True(batch.OriginalPagesOf(stu1.Id)[0].Grading!["81"].IsManual);
    }

    // ------------------------------------------------------------------
    // 8. Duplex Back-Page Alignment (Mixed Presence, Blank Essays, Unmatched & Overflow)
    // ------------------------------------------------------------------

    [Fact]
    public async Task MixedEssayBatch_AutoPadsBlankBacks_InPrintPlan_And_InsertsBackPlaceholders_ThenCleansOnBlankPaperSwitch()
    {
        using var ws = new TempWorkspace();
        var cls = new HomeworkClass(Guid.NewGuid(), "九(1)班");
        var stuA = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var stuB = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        var stuC = new HomeworkStudent(Guid.NewGuid(), cls.Id, "03", "许砚");

        var batch = HomeworkBatch.Create("批次5");
        batch.LoadRoster([cls], [stuA, stuB, stuC]);
        batch.SetExpectedPages(1);

        var pA = ws.CreateSyntheticImage("stuA.png", 1240, 1754);
        var pB = ws.CreateSyntheticImage("stuB.png", 1240, 1754);
        var pC = ws.CreateSyntheticImage("stuC.png", 1240, 1754);
        var pU = ws.CreateSyntheticImage("unmatched.png", 1240, 1754);
        Assert.True(batch.TryAddPage(pA, HomeworkPageKind.Image, 1, "ha", 1240, 1754, out var pageA, out _));
        Assert.True(batch.TryAddPage(pB, HomeworkPageKind.Image, 1, "hb", 1240, 1754, out var pageB, out _));
        Assert.True(batch.TryAddPage(pC, HomeworkPageKind.Image, 1, "hc", 1240, 1754, out var pageC, out _));
        Assert.True(batch.TryAddPage(pU, HomeworkPageKind.Image, 1, "hu", 1240, 1754, out var pageU, out _));
        batch.Match(pageA!.Id, stuA.Id);
        batch.Match(pageB!.Id, stuB.Id);
        batch.Match(pageC!.Id, stuC.Id);

        var q81 = new GradingQuestion("81", "书面表达", new NormalizedRect(0.05, 0.50, 0.90, 0.45), null, 15d, IsEssay: true);
        var tpl = new GradingTemplate(
            Guid.NewGuid(), "九年级英语Unit7", 1240, 1754,
            GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points, [q81], GradingWorkMode.Paper);

        var reportResult = MakeResult(
            GradingVerdict.Partial, q81.Rect, 12.5d,
            studentAnswer: "My favourite musician", correctAnswer: null, reason: "不错",
            maxScore: 15d, isEssay: true, essayReport: BuildSampleEnglishReport(verbose: false));
        var blankEssayResult = MakeResult(
            GradingVerdict.Blank, q81.Rect, 0d,
            studentAnswer: null, correctAnswer: null, reason: "空白未作答",
            maxScore: 15d, isEssay: true, essayReport: null);

        // stuA 有作文报告；stuB 空白未作答（无报告）；stuC 未批改；pageU 未匹配
        batch.SetGrading(pageA.Id, new Dictionary<string, GradingResult> { ["81"] = reportResult });
        batch.SetGrading(pageB.Id, new Dictionary<string, GradingResult> { ["81"] = blankEssayResult });

        // 先模拟旧版遗留批次：只有 stuA 有一张真实评价页
        var evalPng = ws.CreateSyntheticImage("evalA.png", 1240, 1754);
        batch.ReplaceStudentEssayEvaluationPages(stuA.Id,
        [
            new EssayInsertedPageSpec(evalPng, 1240, 1754, "he",
                new EssayEvaluationPageMeta("81", 1, 1, EssayPrintMode.OriginalPaperBack, false, "A4 竖版", false)),
        ]);

        // 1) 不重插评价页，直接打开打印留痕：自动为 stuB / stuC / unmatched 各补 1 张空白背面占位 → 8 页严丝合缝对齐
        var aligned = ScanOrderPrintRenderer.BuildAlignedPlan(batch, ScanOrderPageFilter.AllPages, padMissingEssayBacks: true);
        Assert.Equal(8, aligned.Slots.Count);
        Assert.Equal(3, aligned.AutoPaddedBlankCount);
        Assert.Equal(pageA.Id, aligned.Slots[0].Page?.Id);
        Assert.Equal(HomeworkPageKind.EssayEvaluation, aligned.Slots[1].Page?.Kind);
        Assert.Equal(pageB.Id, aligned.Slots[2].Page?.Id);
        Assert.True(aligned.Slots[3].IsAutoBlankBackPlaceholder);
        Assert.Equal(stuB.Id, aligned.Slots[3].StudentId);
        Assert.Equal(pageC.Id, aligned.Slots[4].Page?.Id);
        Assert.True(aligned.Slots[5].IsAutoBlankBackPlaceholder);
        Assert.Equal(stuC.Id, aligned.Slots[5].StudentId);
        Assert.Equal(pageU!.Id, aligned.Slots[6].Page?.Id);
        Assert.True(aligned.Slots[7].IsAutoBlankBackPlaceholder);
        Assert.Null(aligned.Slots[7].StudentId);

        using var printVm = new ScanOrderPrintViewModel(batch, renderPreviewBitmap: false);
        Assert.True(printVm.ShowAutoAlignedInfo);
        Assert.False(printVm.HasSevereAlignmentRisk);
        Assert.Equal(8, printVm.TotalPages);

        // 关闭占位时立即报严重错位警告（含原卷打印模式同样提醒！）
        printVm.PadMissingEssayBacks = false;
        Assert.True(printVm.HasSevereAlignmentRisk);
        Assert.True(printVm.ShowOverlayParityWarning);
        Assert.Equal(5, printVm.TotalPages);

        // 导出 PDF（开启自动补齐）必须恰好 8 页
        printVm.PadMissingEssayBacks = true;
        var pdfPath = Path.Combine(ws.Root, "aligned-legacy.pdf");
        printVm.ExportPdf(pdfPath, null, CancellationToken.None);
        using (var pdf = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import))
            Assert.Equal(8, pdf.PageCount);

        // 2) 弹窗与工作区：原卷背面留痕模式下为 stuB / stuC 自动补插入「背面留白」占位页
        using var editorVm = new EssayEvaluationEditorViewModel(batch, tpl, EssayEvaluationTraceSettings.DefaultForBack, renderPreviewBitmap: false);
        Assert.Equal(2, editorVm.MissingEssayStudentCount);
        Assert.True(editorVm.HasMissingEssayStudentsNotice);

        var vm = new BatchWorkspaceViewModel(batch, essaySheetStore: ws.SheetStore);
        vm.ConfigureGrading(HomeworkGradingSettings.Default, [tpl]);
        var backOutcome = await vm.ApplyEssayEvaluationPagesAsync(EssayEvaluationTraceSettings.DefaultForBack);
        Assert.Equal(1, backOutcome.StudentCount);
        Assert.Equal(3, backOutcome.InsertedPageCount); // 1 张评价 + 2 张留白占位
        Assert.True(Assert.Single(batch.EssayEvaluationPagesOf(stuB.Id)).EssayEvaluationMeta?.IsBlankPlaceholder);
        Assert.True(Assert.Single(batch.EssayEvaluationPagesOf(stuC.Id)).EssayEvaluationMeta?.IsBlankPlaceholder);

        // 此时「仅作文评价」自动跳过 2 张留白占位，只输出 1 张真实评价页
        var evalOnly = ScanOrderPrintRenderer.BuildAlignedPlan(batch, ScanOrderPageFilter.EssayEvaluationOnly);
        Assert.Single(evalOnly.Slots);
        Assert.Equal(2, evalOnly.SkippedPlaceholderCount);

        // 「合并 PDF」导出同样跳过 stuB / stuC 的留白占位（stuA 为 2 页，stuB/stuC 为 1 页）
        var mergeOut = Path.Combine(ws.Root, "merge-out");
        var mergeOpts = new HomeworkExportOptions(mergeOut, HomeworkExportMode.MergePdf, OverwriteExisting: true, MarkStyle: GradingMarkStyle.Default);
        var mergePlan = HomeworkExportPlanner.Build(batch, mergeOpts, new RealFileProbe());
        HomeworkExporter.Execute(batch, mergeOpts, mergePlan);
        var pdfA = Directory.GetFiles(mergeOut, "*苏晚晴*.pdf", SearchOption.AllDirectories).Single();
        var pdfB = Directory.GetFiles(mergeOut, "*陈屿*.pdf", SearchOption.AllDirectories).Single();
        using (var pa = PdfReader.Open(pdfA, PdfDocumentOpenMode.Import)) Assert.Equal(2, pa.PageCount);
        using (var pb = PdfReader.Open(pdfB, PdfDocumentOpenMode.Import)) Assert.Equal(1, pb.PageCount);

        // 3) 切换为「空白纸打印评价」后，自动清理无评价学生的背面留白占位页
        await vm.ApplyEssayEvaluationPagesAsync(EssayEvaluationTraceSettings.DefaultForBlankPaper);
        Assert.NotEmpty(batch.EssayEvaluationPagesOf(stuA.Id));
        Assert.Empty(batch.EssayEvaluationPagesOf(stuB.Id));
        Assert.Empty(batch.EssayEvaluationPagesOf(stuC.Id));
    }

    [Fact]
    public void ScanOrderPrint_OverflowEvaluation_PadsTrailingBlank_AndWarnsEvenInWithOriginalMode()
    {
        using var ws = new TempWorkspace();
        var batch = BuildSyntheticBatch(ws, 1, out var stu1, out var stu2);
        var eval1 = ws.CreateSyntheticImage("e1.png", 1240, 1754);
        var eval2 = ws.CreateSyntheticImage("e2.png", 1240, 1754);
        batch.ReplaceStudentEssayEvaluationPages(stu1.Id,
        [
            new EssayInsertedPageSpec(eval1, 1240, 1754, "e1",
                new EssayEvaluationPageMeta("81", 1, 2, EssayPrintMode.OriginalPaperBack, true, "A4 竖版")),
            new EssayInsertedPageSpec(eval2, 1240, 1754, "e2",
                new EssayEvaluationPageMeta("81", 2, 2, EssayPrintMode.OriginalPaperBack, true, "A4 竖版")),
        ]);

        // stu1: 1原 + 2评 = 3面 → 自动补第 4 面空白翻页占位；stu2: 1原 → 自动补第 6 面空白背面占位
        var plan = ScanOrderPrintRenderer.BuildAlignedPlan(batch, ScanOrderPageFilter.AllPages, padMissingEssayBacks: true);
        Assert.Equal(6, plan.Slots.Count);
        Assert.Equal(1, plan.OverflowPacketCount);
        Assert.Equal(2, plan.AutoPaddedBlankCount);
        Assert.True(plan.Slots[3].IsAutoBlankBackPlaceholder);
        Assert.Equal(stu2.Id, plan.Slots[4].StudentId);
        Assert.True(plan.Slots[5].IsAutoBlankBackPlaceholder);

        using var printVm = new ScanOrderPrintViewModel(batch, renderPreviewBitmap: false);
        Assert.True(printVm.IsWithOriginalPage);
        Assert.True(printVm.HasSevereAlignmentRisk);
        Assert.True(printVm.ShowOverlayParityWarning);
    }
}
