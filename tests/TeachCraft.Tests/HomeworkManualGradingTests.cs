using Homework.App;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// todo 25 · 人工批改界面（不依赖 AI）：全程零引擎调用；点选题目区域 → 五值判定 + 可选分值，
/// 复用 todo 16 的写路径（复制整份字典 → 替换该题 → SetGrading → RecordChange，逐项相等不写）；
/// 同页连续人工判定合并成一步撤销；「只看待人工审查」队列逐题跳转；进度「已批 N / 共 M」；
/// 未批完也能导出（Warnings 报数）。全部使用合成数据与临时文件，不联网、不依赖模型。
/// </summary>
public sealed class HomeworkManualGradingTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "manual-grading", Guid.NewGuid().ToString("N"));

    public HomeworkManualGradingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    // ----------------------------- 假引擎与合成数据 -----------------------------

    /// <summary>只当观测器：人工批改全程不应碰到它，CallCount 必须保持 0。</summary>
    private sealed class FakeGradingEngine : IGradingEngine
    {
        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(new GradingResult(GradingVerdict.Correct, "作答", question.Answer,
                null, 0.9d, null, "fake", DateTimeOffset.UtcNow, question.Rect, question.Score));
        }
    }

    private sealed class FakeProbe : IFileProbe
    {
        public bool FileExists(string path) => false;
        public bool DirectoryExists(string path) => false;
    }

    private static readonly NormalizedRect Q1 = new(0.05d, 0.05d, 0.30d, 0.20d);
    private static readonly NormalizedRect Q2 = new(0.05d, 0.40d, 0.30d, 0.20d);
    private static readonly NormalizedRect Q3 = new(0.05d, 0.70d, 0.30d, 0.20d);

    private static GradingTemplate Template(GradingScoreMode mode = GradingScoreMode.Correctness) =>
        new(Guid.NewGuid(), "人工模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, mode,
            [
                new GradingQuestion("1", "第一题", Q1, "3", 2d),
                new GradingQuestion("2", "第二题", Q2, "4", 3d),
                new GradingQuestion("3", "第三题", Q3, "5", 5d),
            ]);

    private static HomeworkGradingSettings Settings(bool enabled = true) =>
        HomeworkGradingSettings.Default with { Enabled = enabled };

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(120, 160);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
        using (var stream = File.Create(path))
            Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            120, 160, out var page, out var error), error);
        return page!;
    }

    /// <summary>名单 + 指定数量的已匹配页，返回批次与全部页。</summary>
    private (HomeworkBatch Batch, List<HomeworkPage> Pages) NewBatch(int pages)
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var students = Enumerable.Range(1, pages)
            .Select(i => new HomeworkStudent(Guid.NewGuid(), cls.Id, $"0{i}",
                i == 1 ? "苏晚晴" : $"学生{i}"))
            .ToList();
        batch.LoadRoster([cls], students);
        var added = new List<HomeworkPage>();
        for (var i = 0; i < pages; i++)
        {
            var page = Add(batch, NewSource($"p{i}"));
            batch.Match(page.Id, students[i].Id);
            added.Add(page);
        }
        return (batch, added);
    }

    private static Dictionary<string, GradingResult> Grading(params (string Id, GradingResult Result)[] items)
    {
        var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (id, result) in items) dict[id] = result;
        return dict;
    }

    private static GradingResult AiResult(
        GradingVerdict verdict = GradingVerdict.Correct,
        bool unstable = false,
        bool needsReview = false,
        string? reviewReason = null,
        string? teacherNote = null,
        double score = 5d,
        bool showScore = true) =>
        new(verdict, "作答", "参考", null, 0.92d, "模型理由", "fake", DateTimeOffset.UtcNow,
            Q1, score, Unstable: unstable, NeedsManualReview: needsReview, ReviewReason: reviewReason,
            TeacherNote: teacherNote, ShowScore: showScore);

    private static PageItemViewModel PageOf(BatchWorkspaceViewModel vm, Guid pageId) =>
        vm.MatchedPages.Single(p => p.Id == pageId);

    /// <summary>注入模板并选中首页；enabled 可为 false，证明人工批改不依赖 AI 开关。</summary>
    private BatchWorkspaceViewModel Ready(
        HomeworkBatch batch, GradingTemplate template, HomeworkPage first, bool enabled = true)
    {
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(Settings(enabled), [template]);
        vm.SelectPage(PageOf(vm, first.Id));
        return vm;
    }

    /// <summary>进入人工批改模式后按「点选 → 判定 → 确认」标完一题。</summary>
    private static void Mark(BatchWorkspaceViewModel vm, string questionId, GradingVerdict verdict)
    {
        vm.BeginManualVerdict(questionId);
        vm.PickManualVerdict(verdict);
        vm.ConfirmManualVerdict();
    }

    // ----------------------------- QA happy：三题一步撤销 -----------------------------

    [Fact]
    public void ManualMark_ThreeQuestions_ProgressAndOneUndoStepRevertAll_EngineNeverCalled()
    {
        var (batch, pages) = NewBatch(1);
        var engine = new FakeGradingEngine();
        var vm = Ready(batch, Template(), pages[0]);

        Assert.Equal("已批 0 / 共 3", vm.ManualGradingProgress);

        vm.IsManualGrading = true;
        Mark(vm, "1", GradingVerdict.Correct);
        Mark(vm, "2", GradingVerdict.Incorrect);
        Mark(vm, "3", GradingVerdict.Partial);

        var gradings = batch.GradingsOf(pages[0].Id);
        Assert.NotNull(gradings);
        Assert.Equal(3, gradings!.Count);
        Assert.All(gradings.Values, r => Assert.True(r.IsManual));
        Assert.Equal(GradingVerdict.Correct, gradings["1"].Verdict);
        Assert.Equal(GradingVerdict.Incorrect, gradings["2"].Verdict);
        Assert.Equal(GradingVerdict.Partial, gradings["3"].Verdict);
        Assert.Equal(0, engine.CallCount);                    // 整个流程引擎零调用
        Assert.Equal("已批 3 / 共 3", vm.ManualGradingProgress);
        Assert.True(vm.CanUndo);

        vm.Undo();                                            // 一步撤销，三题全部回退

        Assert.Null(batch.GradingsOf(pages[0].Id));
        Assert.Equal("已批 0 / 共 3", vm.ManualGradingProgress);
        Assert.False(vm.CanUndo);                             // 三次确认只有一步撤销
        Assert.Equal(0, engine.CallCount);
    }

    // ----------------------------- 未批过的题：Manual 工厂 -----------------------------

    [Theory]
    [InlineData(GradingScoreMode.Points, true)]
    [InlineData(GradingScoreMode.Correctness, false)]
    public void ManualMark_UngradedQuestion_UsesManualFactory_WithTemplateScoreMode(
        GradingScoreMode mode, bool expectedShowScore)
    {
        var (batch, pages) = NewBatch(1);
        var vm = Ready(batch, Template(mode), pages[0]);
        vm.IsManualGrading = true;

        Mark(vm, "2", GradingVerdict.Incorrect);

        var result = batch.GradingsOf(pages[0].Id)!["2"];
        Assert.Equal(GradingVerdict.Incorrect, result.Verdict);
        Assert.True(result.IsManual);
        Assert.Equal("manual", result.Model);
        Assert.Equal(Q2, result.Rect);                        // 区域来自模板
        Assert.Equal(3d, result.Score);                       // 弹窗预填模板分值
        Assert.Equal(expectedShowScore, result.ShowScore);    // ShowScore 必须按模板 ScoreMode
        Assert.Null(result.StudentAnswer);
        Assert.Null(result.Reason);
        Assert.Null(result.ReviewReason);
    }

    // ----------------------------- 已批过的题：old with 覆盖 -----------------------------

    [Fact]
    public void ManualMark_AlreadyGraded_KeepsAiContent_ClearsReviewFlags_AllowsScoreOverride()
    {
        var (batch, pages) = NewBatch(1);
        var old = Grading(("1", AiResult(
            GradingVerdict.Unreadable, unstable: true, needsReview: true,
            reviewReason: "低置信度", teacherNote: "书写工整", score: 5d, showScore: false)));
        batch.SetGrading(pages[0].Id, old);
        var vm = Ready(batch, Template(), pages[0]);
        vm.IsManualGrading = true;

        vm.BeginManualVerdict("1");                           // 预填旧判定与旧分值
        Assert.Equal(GradingVerdict.Unreadable, vm.PendingManualVerdict);
        Assert.Equal(5d, vm.PendingManualScore);
        vm.PickManualVerdict(GradingVerdict.Correct);
        vm.PendingManualScore = 4d;                           // 老师调整分值
        vm.ConfirmManualVerdict();

        var updated = batch.GradingsOf(pages[0].Id)!;
        Assert.NotSame(old, updated);                         // 整份字典被复制替换
        var result = updated["1"];
        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.True(result.IsManual);
        Assert.False(result.Unstable);
        Assert.False(result.NeedsManualReview);
        Assert.Null(result.ReviewReason);
        Assert.Equal("书写工整", result.TeacherNote);          // 保留老师评语
        Assert.Equal("作答", result.StudentAnswer);            // 保留模型读到的作答
        Assert.False(result.ShowScore);                       // 沿用原结果的 ShowScore
        Assert.Equal(4d, result.Score);
        Assert.True(old["1"].NeedsManualReview);              // 旧字典未被原地改
    }

    // ----------------------------- 逐项相等：不写、不记撤销 -----------------------------

    [Fact]
    public void ManualMark_SameResultConfirmedAgain_DoesNotWriteOrRecordUndo()
    {
        var (batch, pages) = NewBatch(1);
        var vm = Ready(batch, Template(GradingScoreMode.Points), pages[0]);
        vm.IsManualGrading = true;

        Mark(vm, "1", GradingVerdict.Correct);
        var first = batch.GradingsOf(pages[0].Id);
        Assert.True(vm.CanUndo);                              // 第一次确认记了一步

        vm.BeginManualVerdict("1");                           // 预填出完全相同的判定与分值
        vm.PickManualVerdict(GradingVerdict.Correct);
        vm.ConfirmManualVerdict();                            // 逐项相等 → 不写

        Assert.Same(first, batch.GradingsOf(pages[0].Id));
        vm.Undo();
        Assert.Null(batch.GradingsOf(pages[0].Id));
        Assert.False(vm.CanUndo);                             // 第二次确认没有追加撤销步
    }

    // ----------------------------- QA failure：未选区域 -----------------------------

    [Fact]
    public void ManualConfirm_WithoutSelectedRegion_PromptsAndWritesNothing()
    {
        var (batch, pages) = NewBatch(1);
        var engine = new FakeGradingEngine();
        var vm = Ready(batch, Template(), pages[0]);
        vm.IsManualGrading = true;

        // 没有点选任何题目区域就直接选了判定并确认。
        vm.PickManualVerdict(GradingVerdict.Correct);
        vm.ConfirmManualVerdict();

        Assert.Contains("题目区域", vm.StatusText);
        Assert.Null(batch.GradingsOf(pages[0].Id));           // 没有写到任何题
        Assert.False(vm.CanUndo);
        Assert.Equal(0, engine.CallCount);

        // 命中检测在区域外、不存在的题号同样不得选中任何题。
        Assert.Null(vm.HitTestManualQuestion(0.95d, 0.95d));
        vm.BeginManualVerdict("99");
        Assert.False(vm.HasPendingManualQuestion);
        vm.ConfirmManualVerdict();
        Assert.Null(batch.GradingsOf(pages[0].Id));
        Assert.Equal(0, engine.CallCount);
    }

    [Fact]
    public void ManualQuestionHitTest_FindsRegionUnderPoint_AndIgnoresOutsideAndOtherModes()
    {
        var (batch, pages) = NewBatch(1);
        var vm = Ready(batch, Template(), pages[0]);
        vm.IsManualGrading = true;

        Assert.Equal("1", vm.HitTestManualQuestion(0.1d, 0.1d));
        Assert.Equal("2", vm.HitTestManualQuestion(0.2d, 0.5d));
        Assert.Equal("3", vm.HitTestManualQuestion(0.2d, 0.75d));
        Assert.Null(vm.HitTestManualQuestion(0.5d, 0.5d));    // 区域之间
        Assert.Null(vm.HitTestManualQuestion(-0.1d, 0.1d));

        vm.IsManualGrading = false;                           // 非人工批改模式不命中
        Assert.Null(vm.HitTestManualQuestion(0.1d, 0.1d));
    }

    // ----------------------------- 不依赖 AI -----------------------------

    [Fact]
    public void ManualMode_WorksWhileAiGradingDisabled_AndNeedsTemplate()
    {
        var (batch, pages) = NewBatch(1);
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(Settings(enabled: false), []);

        Assert.False(vm.CanEnterManualGrading);               // 没有模板不能进人工批改

        vm.ConfigureGrading(Settings(enabled: false), [Template()]);
        Assert.True(vm.CanEnterManualGrading);                // AI 开关关闭也能进
        vm.SelectPage(PageOf(vm, pages[0].Id));
        vm.IsManualGrading = true;

        Mark(vm, "1", GradingVerdict.Blank);

        var gradings = batch.GradingsOf(pages[0].Id);
        Assert.NotNull(gradings);
        Assert.Equal(GradingVerdict.Blank, gradings!["1"].Verdict);
        Assert.True(gradings["1"].IsManual);
    }

    // ----------------------------- 与 AI 批改共用同一份状态 -----------------------------

    [Fact]
    public async Task ManualMark_AfterAiGrading_SharesSameState_AndAddsNoEngineCalls()
    {
        var (batch, pages) = NewBatch(1);
        var template = Template();
        var engine = new FakeGradingEngine();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(Settings(), [template]);

        await vm.RunGradingAsync(template, engine, Settings(), null, CancellationToken.None);
        var ai = batch.GradingsOf(pages[0].Id);
        Assert.NotNull(ai);
        Assert.Equal(3, engine.CallCount);

        vm.SelectPage(PageOf(vm, pages[0].Id));
        vm.IsManualGrading = true;
        Mark(vm, "2", GradingVerdict.Incorrect);

        var updated = batch.GradingsOf(pages[0].Id)!;
        Assert.Same(ai!["1"], updated["1"]);                  // AI 结论原样保留：同一份 Grading 状态
        Assert.Equal(GradingVerdict.Incorrect, updated["2"].Verdict);
        Assert.True(updated["2"].IsManual);
        Assert.Equal(3, engine.CallCount);                    // 人工批改没有加一次调用

        vm.Undo();                                            // 撤销回到 AI 整批结果
        Assert.Same(ai, batch.GradingsOf(pages[0].Id));
        Assert.Equal("全对", vm.SelectedPage!.GradingBadge);
    }

    // ----------------------------- 「只看待人工审查」队列逐题跳转 -----------------------------

    [Fact]
    public void ManualReviewQueue_ListsPendingQuestions_JumpSelectsPageAndQuestion()
    {
        var (batch, pages) = NewBatch(2);
        var (p1, p2) = (pages[0], pages[1]);
        batch.SetGrading(p1.Id, Grading(
            ("1", AiResult(GradingVerdict.Unreadable, needsReview: true, reviewReason: "看不清")),
            ("2", AiResult())));
        batch.SetGrading(p2.Id, Grading(
            ("1", AiResult()),
            ("2", AiResult(GradingVerdict.Unreadable, needsReview: true, reviewReason: "低置信度"))));
        var vm = Ready(batch, Template(), p1);
        vm.ShowAllPages = true;
        vm.IsManualGrading = true;

        Assert.Equal(2, vm.ManualReviewQueue.Count);
        Assert.Equal((p1.Id, "1"),
            (vm.ManualReviewQueue[0].PageId, vm.ManualReviewQueue[0].QuestionId));
        Assert.Equal((p2.Id, "2"),
            (vm.ManualReviewQueue[1].PageId, vm.ManualReviewQueue[1].QuestionId));
        Assert.True(vm.HasManualReviewQueue);
        Assert.Equal("共 2 题待审查", vm.ManualReviewSummary);

        vm.JumpToManualReview(vm.ManualReviewQueue[1]);       // 逐题跳转：换页并选中该题

        Assert.Equal(p2.Id, vm.SelectedPage!.Id);
        Assert.True(vm.HasPendingManualQuestion);
        Assert.Equal("2", vm.PendingManualQuestionId);

        vm.PickManualVerdict(GradingVerdict.Correct);
        vm.ConfirmManualVerdict();

        Assert.Single(vm.ManualReviewQueue);                  // 改判清掉待审查标记
        Assert.Equal(1, vm.ManualReviewQuestionCount);
    }

    // ----------------------------- 未批完也能导出 -----------------------------

    [Fact]
    public void ManualMark_PartiallyGraded_ExportPlanWarnsUngradedPage_AndUngradedStaysNotGraded()
    {
        var (batch, pages) = NewBatch(2);
        var (p1, p2) = (pages[0], pages[1]);
        var vm = Ready(batch, Template(), p1);
        vm.IsManualGrading = true;
        Mark(vm, "1", GradingVerdict.Correct);

        Assert.False(vm.MatchedPages.Single(p => p.Id == p2.Id).HasGrading); // 未批的题保持「未批改」

        var outputDir = Path.Combine(_root, "out");
        var plan = vm.BuildExportPlan(
            new HomeworkExportOptions(outputDir, HomeworkExportMode.GradedArchive), new FakeProbe());

        Assert.Contains(plan.Warnings, w => w.Contains("1 页没有批改结果"));
        Assert.Equal(2, plan.Entries.Count);                  // 未批完也能出完整导出计划
    }
}
