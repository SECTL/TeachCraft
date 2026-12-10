using System.Collections.Specialized;
using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 操作顺序守卫 Wave 2A（Todo 2）：
/// ① 重新批改前置跳过已改判（IsManual）题，不裁图不送模型；
/// ② 收尾二次兜底保留飞行中老师改判，零变化不压假撤销步，中途删页不崩溃；
/// ③ 整批仍只记一步撤销；
/// ④ VM 层填涂区域（含单页覆盖、清除全部、属性 setter）与列数变更清旧识别并刷新 UI。
/// 全部注入假引擎与合成 PNG，不联网、不依赖真实模型；全部使用合成姓名与虚构题面。
/// </summary>
public sealed class HomeworkGradingPreserveManualTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-preserve-manual", Guid.NewGuid().ToString("N"));

    public HomeworkGradingPreserveManualTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private sealed class RecordingGradingEngine : IGradingEngine
    {
        private readonly object _gate = new();
        private readonly Func<Guid, GradingQuestion, CancellationToken, Task<GradingResult>> _handler;

        public RecordingGradingEngine(Func<Guid, GradingQuestion, CancellationToken, Task<GradingResult>> handler) =>
            _handler = handler;

        public List<(Guid PageId, string QuestionId)> Received { get; } = [];

        public int CallCount
        {
            get { lock (_gate) return Received.Count; }
        }

        public async Task<IReadOnlyList<GradingBatchResult>> GradeBatchAsync(
            IReadOnlyList<GradingBatchItem> items,
            GradingAnswerSource source,
            CancellationToken token)
        {
            var output = new List<GradingBatchResult>(items.Count);
            foreach (var item in items)
            {
                lock (_gate) Received.Add((item.PageId, item.Question.Id));
                token.ThrowIfCancellationRequested();
                var result = await _handler(item.PageId, item.Question, token).ConfigureAwait(false);
                output.Add(new GradingBatchResult(item.PageId, item.Question.Id, result));
            }
            return output;
        }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            lock (_gate) Received.Add((Guid.Empty, question.Id));
            token.ThrowIfCancellationRequested();
            return _handler(Guid.Empty, question, token);
        }

        public static GradingResult Correct(GradingQuestion question, string studentAnswer = "作答") =>
            new(GradingVerdict.Correct, studentAnswer, question.Answer, null, 0.92d, null, "fake",
                DateTimeOffset.UtcNow, question.Rect, question.Score);
    }

    private sealed class SynchronousProgress : IProgress<int>
    {
        public List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

    private static readonly NormalizedRect Q1Rect = new(0.05d, 0.05d, 0.35d, 0.25d);
    private static readonly NormalizedRect Q2Rect = new(0.05d, 0.45d, 0.35d, 0.25d);

    private static GradingTemplate TwoQuestionTemplate() =>
        new(Guid.NewGuid(), "两题模板", 120, 160,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness,
            [
                new GradingQuestion("1", "第一题", Q1Rect, "3", 5d),
                new GradingQuestion("2", "第二题", Q2Rect, "4", 5d),
            ]);

    private static HomeworkGradingSettings DefaultSettings(
        int maxParallelism = 1,
        GradingBatchUnit unit = GradingBatchUnit.Question,
        int batchSize = 1) =>
        HomeworkGradingSettings.Default with
        {
            MaxEdge = 4000,
            RegionMargin = 0.006,
            MaxParallelism = maxParallelism,
            BatchUnit = unit,
            BatchSize = batchSize,
        };

    private string NewPng(string name, int width = 120, int height = 160)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
        using (var stream = File.Create(path))
            Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private static HomeworkPage AddPage(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            120, 160, out var page, out var error), error);
        return page!;
    }

    private (HomeworkBatch Batch, HomeworkPage Page) NewSingleMatchedPageBatch()
    {
        var batch = HomeworkBatch.Create("语文随堂练");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        batch.LoadRoster([cls], [student]);
        var page = AddPage(batch, NewPng("p1"));
        batch.Match(page.Id, student.Id);
        return (batch, page);
    }

    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2) NewTwoMatchedPagesBatch()
    {
        var batch = HomeworkBatch.Create("数学随堂练");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);
        var p1 = AddPage(batch, NewPng("p1"));
        var p2 = AddPage(batch, NewPng("p2"));
        batch.Match(p1.Id, s1.Id);
        batch.Match(p2.Id, s2.Id);
        return (batch, p1, p2);
    }

    // ----------------------------- 1. 前置跳过已改判题 + 摘要与状态栏 -----------------------------

    [Fact]
    public async Task RunGradingAsync_SkipsManualOverrideUpfront_OnlyCallsEngineForRemaining_AndKeepsSummary()
    {
        var (batch, page) = NewSingleMatchedPageBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        // 第一轮批改：两题全对。
        var firstEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "第一轮作答")));
        await vm.RunGradingAsync(template, firstEngine, DefaultSettings(), null, CancellationToken.None);
        Assert.Equal(2, firstEngine.CallCount);

        // 老师手动把第 1 题改判为有错（IsManual = true）。
        vm.SelectPage(vm.MatchedPages.Single(p => p.Id == page.Id));
        vm.OverrideVerdict("1", GradingVerdict.Incorrect);
        Assert.True(batch.GradingsOf(page.Id)!["1"].IsManual);
        Assert.Equal(GradingVerdict.Incorrect, batch.GradingsOf(page.Id)!["1"].Verdict);

        // 第二轮重新批改：假引擎总是返回 Correct。
        var secondEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "第二轮作答")));
        var progress = new SynchronousProgress();
        await vm.RunGradingAsync(template, secondEngine, DefaultSettings(), progress, CancellationToken.None);

        // 假引擎必须只收到第 2 题（1 次调用，绝不为第 1 题重复调用模型）。
        Assert.Equal(1, secondEngine.CallCount);
        var received = Assert.Single(secondEngine.Received);
        Assert.Equal((page.Id, "2"), received);

        // 第 1 题保留老师改判（Incorrect + IsManual=true），第 2 题更新为第二轮结果。
        var finalGrading = batch.GradingsOf(page.Id)!;
        Assert.Equal(2, finalGrading.Count);
        Assert.Equal(GradingVerdict.Incorrect, finalGrading["1"].Verdict);
        Assert.True(finalGrading["1"].IsManual);
        Assert.Equal("第一轮作答", finalGrading["1"].StudentAnswer);
        Assert.Equal(GradingVerdict.Correct, finalGrading["2"].Verdict);
        Assert.False(finalGrading["2"].IsManual);
        Assert.Equal("第二轮作答", finalGrading["2"].StudentAnswer);

        // 摘要按合并后的 2 题统计（1 对 1 错），状态栏明确提示保留 1 处，进度走到 100%。
        Assert.NotNull(vm.LastGradingSummary);
        Assert.Equal(1, vm.LastGradingSummary!.PageCount);
        Assert.Equal(2, vm.LastGradingSummary.QuestionCount);
        Assert.Equal(1, vm.LastGradingSummary.Breakdown.Correct);
        Assert.Equal(1, vm.LastGradingSummary.Breakdown.Incorrect);
        Assert.Contains("保留老师改判 1 处", vm.StatusText, StringComparison.Ordinal);
        Assert.Equal(new[] { 100 }, progress.Values);
    }

    // ----------------------------- 2. 单步撤销回到第二次批改前状态 -----------------------------

    [Fact]
    public async Task RunGradingAsync_WithPreservedManual_UndoOnceRevertsWholeSecondRun()
    {
        var (batch, p1, p2) = NewTwoMatchedPagesBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        var firstEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "初批作答")));
        await vm.RunGradingAsync(template, firstEngine, DefaultSettings(), null, CancellationToken.None);

        vm.OverrideVerdict(p1.Id, "1", GradingVerdict.Incorrect);
        var preSecondP1 = batch.GradingsOf(p1.Id)!;
        var preSecondP2 = batch.GradingsOf(p2.Id)!;

        var secondEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "复批作答")));
        await vm.RunGradingAsync(template, secondEngine, DefaultSettings(), null, CancellationToken.None);

        // 4 题中跳过 p1 的 q1，仅送 3 题给模型。
        Assert.Equal(3, secondEngine.CallCount);
        Assert.Equal("AI 批改", vm.UndoLabel);
        Assert.Equal("复批作答", batch.GradingsOf(p1.Id)!["2"].StudentAnswer);
        Assert.Equal("复批作答", batch.GradingsOf(p2.Id)!["1"].StudentAnswer);

        // 撤销一次：整批（p1 与 p2）同时回到第二次批改前状态，且 p1.q1 仍保持改判。
        vm.Undo();

        Assert.Same(preSecondP1, batch.GradingsOf(p1.Id));
        Assert.Same(preSecondP2, batch.GradingsOf(p2.Id));
        Assert.Equal(GradingVerdict.Incorrect, batch.GradingsOf(p1.Id)!["1"].Verdict);
        Assert.True(batch.GradingsOf(p1.Id)!["1"].IsManual);
        Assert.Equal("初批作答", batch.GradingsOf(p1.Id)!["2"].StudentAnswer);
        Assert.Equal("改判第 1 题", vm.UndoLabel);
    }

    // ----------------------------- 3. 全页均已人工确认：0 次调用且不压假撤销步 -----------------------------

    [Fact]
    public async Task RunGradingAsync_AllQuestionsManual_MakesZeroCallsAndPushesNoUndoStep()
    {
        var (batch, page) = NewSingleMatchedPageBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        var firstEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q)));
        await vm.RunGradingAsync(template, firstEngine, DefaultSettings(), null, CancellationToken.None);

        vm.OverrideVerdict(page.Id, "1", GradingVerdict.Incorrect);
        vm.OverrideVerdict(page.Id, "2", GradingVerdict.Partial);
        var gradingBefore = batch.GradingsOf(page.Id);
        var undoLabelBefore = vm.UndoLabel;
        var canUndoBefore = vm.CanUndo;

        var secondEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "绝不应写入")));
        await vm.RunGradingAsync(template, secondEngine, DefaultSettings(), null, CancellationToken.None);

        Assert.Equal(0, secondEngine.CallCount);
        Assert.Same(gradingBefore, batch.GradingsOf(page.Id));
        Assert.Equal(canUndoBefore, vm.CanUndo);
        Assert.Equal(undoLabelBefore, vm.UndoLabel);
        Assert.Contains("均已由老师人工确认", vm.StatusText, StringComparison.Ordinal);
        Assert.Contains("清除对应页批改", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.IsGradingLive);
    }

    // ----------------------------- 4. 飞行中改判竞态兜底（含零变更防假撤销步） -----------------------------

    [Fact]
    public async Task RunGradingAsync_ManualOverrideInFlight_IsPreservedOnCommitAndNotOverdrawnLive()
    {
        var (batch, page) = NewSingleMatchedPageBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        // 先有一轮批改结果，老师稍后在第二轮飞行中改判第 2 题。
        var seedEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "初批")));
        await vm.RunGradingAsync(template, seedEngine, DefaultSettings(), null, CancellationToken.None);

        var q2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var q2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveQuestionIds = new List<string>();
        vm.LiveGradingEntries.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add)
                liveQuestionIds.AddRange(e.NewItems!.Cast<GradingLiveEntry>().Select(x => x.QuestionId));
        };

        var inFlightEngine = new RecordingGradingEngine(async (_, q, _) =>
        {
            if (q.Id == "2")
            {
                q2Entered.TrySetResult();
                await q2Release.Task.ConfigureAwait(false);
            }
            return RecordingGradingEngine.Correct(q, "二轮AI");
        });

        var runTask = vm.RunGradingAsync(template, inFlightEngine, DefaultSettings(), null, CancellationToken.None);
        await q2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 飞行中老师把第 2 题改为 Incorrect（IsManual = true）。
        vm.OverrideVerdict(page.Id, "2", GradingVerdict.Incorrect);
        Assert.True(batch.GradingsOf(page.Id)!["2"].IsManual);

        q2Release.TrySetResult();
        await runTask;

        var finalGrading = batch.GradingsOf(page.Id)!;
        Assert.Equal(GradingVerdict.Correct, finalGrading["1"].Verdict);
        Assert.Equal("二轮AI", finalGrading["1"].StudentAnswer);
        Assert.Equal(GradingVerdict.Incorrect, finalGrading["2"].Verdict);
        Assert.True(finalGrading["2"].IsManual);
        Assert.DoesNotContain("2", liveQuestionIds);
        Assert.Contains("保留老师改判 1 处", vm.StatusText, StringComparison.Ordinal);
        Assert.Equal(1, vm.LastGradingSummary!.Breakdown.Correct);
        Assert.Equal(1, vm.LastGradingSummary.Breakdown.Incorrect);
    }

    [Fact]
    public async Task RunGradingAsync_InFlightOverrideOfLastNonManualQuestion_PushesNoFakeUndoStep()
    {
        var (batch, page) = NewSingleMatchedPageBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        var seedEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "初批")));
        await vm.RunGradingAsync(template, seedEngine, DefaultSettings(), null, CancellationToken.None);

        // 先手动改判第 1 题，因此第二轮只送第 2 题给模型。
        vm.OverrideVerdict(page.Id, "1", GradingVerdict.Incorrect);

        var q2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var q2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingGradingEngine(async (_, q, _) =>
        {
            q2Entered.TrySetResult();
            await q2Release.Task.ConfigureAwait(false);
            return RecordingGradingEngine.Correct(q, "被丢弃的AI结果");
        });

        var runTask = vm.RunGradingAsync(template, engine, DefaultSettings(), null, CancellationToken.None);
        await q2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 飞行中老师也改判了第 2 题，此时全页均为 IsManual，收尾内容与当前批次完全一致。
        vm.OverrideVerdict(page.Id, "2", GradingVerdict.Partial);
        var dictAfterManual = batch.GradingsOf(page.Id);
        Assert.Equal("改判第 2 题", vm.UndoLabel);

        q2Release.TrySetResult();
        await runTask;

        Assert.Equal(1, engine.CallCount);
        Assert.Same(dictAfterManual, batch.GradingsOf(page.Id));
        Assert.Equal("改判第 2 题", vm.UndoLabel);
        Assert.Contains("保留老师改判 2 处", vm.StatusText, StringComparison.Ordinal);
    }

    // ----------------------------- 5. 多页混合（整页全改判跳过）与中途删页安全 -----------------------------

    [Fact]
    public async Task RunGradingAsync_FullyManualPageSkippedInMultiPageBatch_AndPageUnitStillCompletes()
    {
        var (batch, p1, p2) = NewTwoMatchedPagesBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        var firstEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "第一轮")));
        await vm.RunGradingAsync(template, firstEngine, DefaultSettings(), null, CancellationToken.None);

        // p1 两题全部手动确认；p2 未确认。
        vm.OverrideVerdict(p1.Id, "1", GradingVerdict.Incorrect);
        vm.OverrideVerdict(p1.Id, "2", GradingVerdict.Partial);
        var p1DictBefore = batch.GradingsOf(p1.Id);

        var secondEngine = new RecordingGradingEngine((_, q, _) =>
            Task.FromResult(RecordingGradingEngine.Correct(q, "第二轮")));
        var progress = new SynchronousProgress();
        await vm.RunGradingAsync(
            template,
            secondEngine,
            DefaultSettings(maxParallelism: 2, unit: GradingBatchUnit.Page),
            progress,
            CancellationToken.None);

        // 仅批 p2 的两题，p1 字典引用保持不变（未调 SetGrading）。
        Assert.Equal(2, secondEngine.CallCount);
        Assert.All(secondEngine.Received, r => Assert.Equal(p2.Id, r.PageId));
        Assert.Same(p1DictBefore, batch.GradingsOf(p1.Id));
        Assert.Equal("第二轮", batch.GradingsOf(p2.Id)!["1"].StudentAnswer);
        Assert.Equal("第二轮", batch.GradingsOf(p2.Id)!["2"].StudentAnswer);
        Assert.Equal(new[] { 50, 100 }, progress.Values);
        Assert.Contains("保留老师改判 2 处", vm.StatusText, StringComparison.Ordinal);
        Assert.Equal(2, vm.LastGradingSummary!.PageCount);
        Assert.Equal(4, vm.LastGradingSummary.QuestionCount);
    }

    [Fact]
    public async Task RunGradingAsync_PageRemovedMidRun_CompletesWithoutThrowing()
    {
        var (batch, p1, p2) = NewTwoMatchedPagesBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingGradingEngine(async (pageId, q, _) =>
        {
            if (pageId == p2.Id && q.Id == "1")
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
            return RecordingGradingEngine.Correct(q);
        });

        var runTask = vm.RunGradingAsync(template, engine, DefaultSettings(), null, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 批改中途删掉 p1，收尾时不得因找不到页抛异常或中断 p2 写回。
        batch.DeletePage(p1.Id);

        release.TrySetResult();
        await runTask;

        Assert.Single(batch.Pages);
        Assert.NotNull(batch.GradingsOf(p2.Id));
        Assert.Equal(1, vm.LastGradingSummary!.PageCount);
        Assert.Equal(2, vm.LastGradingSummary.QuestionCount);
    }

    // ----------------------------- 6. VM 层填涂区域 / 单页覆盖 / 清除 / 列数清旧识别并刷新 UI -----------------------------

    [Fact]
    public void FillInRegion_PerPageApplyAndClearOnlyOverride_ClearsRecognitionAndRefreshesUi()
    {
        var (batch, p1, p2) = NewTwoMatchedPagesBatch();
        var r1 = new PageRecognition(RecognitionMethod.FillIn, "001", 0.95d, null, DateTimeOffset.UtcNow);
        var r2 = new PageRecognition(RecognitionMethod.FillIn, "002", 0.95d, null, DateTimeOffset.UtcNow);
        batch.SetRecognition(p1.Id, r1);
        batch.SetRecognition(p2.Id, r2);

        var vm = new BatchWorkspaceViewModel(batch);
        var contentChanges = 0;
        vm.ContentChanged += (_, _) => contentChanges++;

        var p1VmBefore = vm.MatchedPages.Single(p => p.Id == p1.Id);
        var p2VmBefore = vm.MatchedPages.Single(p => p.Id == p2.Id);
        Assert.True(p1VmBefore.HasRecognition);
        Assert.Equal("填涂 001", p1VmBefore.RecognitionBadge);
        Assert.True(p2VmBefore.HasRecognition);

        // ApplyFillInRegion(perPage: true)：仅设置 p1 单页覆盖，应清空 p1 旧识别并刷新 VM，不影响 p2。
        vm.SelectPage(p1VmBefore);
        vm.StartFillInRegionSelection();
        vm.DraftFillInRegion = new NormalizedRect(0.15d, 0.15d, 0.35d, 0.25d);
        vm.ApplyFillInRegion(perPage: true);

        Assert.Null(p1.Recognition);
        Assert.Equal(r2, p2.Recognition);
        var p1VmAfterApply = vm.MatchedPages.Single(p => p.Id == p1.Id);
        Assert.NotSame(p1VmBefore, p1VmAfterApply);
        Assert.False(p1VmAfterApply.HasRecognition);
        Assert.Equal(string.Empty, p1VmAfterApply.RecognitionBadge);
        Assert.True(vm.MatchedPages.Single(p => p.Id == p2.Id).HasRecognition);
        Assert.True(contentChanges > 0);

        // 批次区域仍为 null，仅 p1 存在单页覆盖；给 p1 写入新识别后调用 ClearFillInRegion()，
        // 必须通过 Core.ClearAllFillInRegions() 清空 p1 的覆盖与识别并刷新 UI。
        Assert.Null(batch.FillInRegion);
        Assert.NotNull(p1.FillInRegionOverride);
        batch.SetRecognition(p1.Id, new PageRecognition(RecognitionMethod.FillIn, "001", 0.96d, null, DateTimeOffset.UtcNow));
        vm.ClearFillInRegion();

        Assert.Null(p1.FillInRegionOverride);
        Assert.Null(p1.Recognition);
        Assert.Equal(r2, p2.Recognition);
        var p1VmAfterClear = vm.MatchedPages.Single(p => p.Id == p1.Id);
        Assert.False(p1VmAfterClear.HasRecognition);
        Assert.Equal(string.Empty, p1VmAfterClear.RecognitionBadge);
    }

    [Fact]
    public void FillInRegionAndColumnsSetters_RefreshUiAndNotifyContentChangedWhenValueChanges()
    {
        var (batch, p1) = NewSingleMatchedPageBatch();
        batch.SetRecognition(p1.Id,
            new PageRecognition(RecognitionMethod.FillIn, "001", 0.95d, null, DateTimeOffset.UtcNow));

        var vm = new BatchWorkspaceViewModel(batch);
        var contentChanges = 0;
        vm.ContentChanged += (_, _) => contentChanges++;

        var pageVmBefore = vm.MatchedPages.Single(p => p.Id == p1.Id);
        Assert.True(pageVmBefore.HasRecognition);

        // 改 FillInRegion：清空识别并触发 Refresh（重建 PageItemViewModel + 触发 ContentChanged）。
        var rect = new NormalizedRect(0.1d, 0.1d, 0.4d, 0.2d);
        vm.FillInRegion = rect;

        Assert.Null(p1.Recognition);
        Assert.Equal(1, contentChanges);
        var pageVmAfterRegion = vm.MatchedPages.Single(p => p.Id == p1.Id);
        Assert.NotSame(pageVmBefore, pageVmAfterRegion);
        Assert.False(pageVmAfterRegion.HasRecognition);

        // 设为相同值：不重复 Refresh、不清空新写入的识别。
        batch.SetRecognition(p1.Id,
            new PageRecognition(RecognitionMethod.FillIn, "001", 0.95d, null, DateTimeOffset.UtcNow));
        vm.FillInRegion = new NormalizedRect(0.1d, 0.1d, 0.4d, 0.2d);
        Assert.NotNull(p1.Recognition);
        Assert.Equal(1, contentChanges);

        // 改 FillInColumns：清空识别并触发 Refresh + ContentChanged。
        vm.FillInColumns = 5;

        Assert.Null(p1.Recognition);
        Assert.Equal(2, contentChanges);
        var pageVmAfterCols = vm.MatchedPages.Single(p => p.Id == p1.Id);
        Assert.NotSame(pageVmAfterRegion, pageVmAfterCols);
        Assert.False(pageVmAfterCols.HasRecognition);

        // 设为相同列数：不重复 Refresh。
        vm.FillInColumns = 5;
        Assert.Equal(2, contentChanges);
    }
}
