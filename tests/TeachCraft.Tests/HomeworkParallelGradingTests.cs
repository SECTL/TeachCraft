using Homework.App;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Core.Cloud;

namespace TeachCraft.Tests;

/// <summary>
/// todo 39 · 批改并发（App/UI）：分组规划（纯函数）、并行执行（峰值并发 ≤ 设置值）、
/// 设置项持久化、自动检测并行上限（走查 / 未启用零请求）与守护。
/// 全部注入假引擎与合成 PNG，不联网、不依赖真实模型；全部使用合成姓名与虚构题面。
/// </summary>
public sealed class HomeworkParallelGradingTests : IDisposable
{
    private const string SentinelKey = "sk-parallel-sentinel-39b4e2";
    private const string AuthMessage = "批改服务拒绝：请检查 API key 或额度";
    private const string OverloadMessage = "批改服务请求失败（HTTP 429），请稍后重试。";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-parallel", Guid.NewGuid().ToString("N"));

    public HomeworkParallelGradingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    // ----------------------------- 合成文件与批次 -----------------------------

    private string NewPng(string name, int width = 120, int height = 160)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, height);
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

    private static readonly NormalizedRect Q1Rect = new(0.05d, 0.05d, 0.3d, 0.2d);
    private static readonly NormalizedRect Q2Rect = new(0.05d, 0.4d, 0.3d, 0.2d);
    private static readonly NormalizedRect Q3Rect = new(0.55d, 0.05d, 0.3d, 0.2d);

    private static GradingTemplate Template() =>
        new(Guid.NewGuid(), "批改模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Correctness,
            [
                new GradingQuestion("1", "第一题", Q1Rect, "3", 5d),
                new GradingQuestion("2", "第二题", Q2Rect, "4", 5d),
                new GradingQuestion("3", "第三题", Q3Rect, "5", 5d),
            ]);

    private static HomeworkGradingSettings Settings(
        int maxParallelism = 1,
        GradingBatchUnit unit = GradingBatchUnit.Question,
        int batchSize = 1,
        bool doublePass = false) =>
        HomeworkGradingSettings.Default with
        {
            MaxEdge = 4000,
            RegionMargin = 0.006,
            MaxParallelism = maxParallelism,
            BatchUnit = unit,
            BatchSize = batchSize,
            DoublePass = doublePass,
        };

    /// <summary>pageCount 名合成学生各匹配一页，均处于编辑态。</summary>
    private (HomeworkBatch Batch, List<HomeworkPage> Pages) NewBatch(int pageCount)
    {
        string[] names = ["苏晚晴", "陈屿", "林之遥", "沈书言", "顾星辞", "叶临溪"];
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var students = Enumerable.Range(0, pageCount)
            .Select(i => new HomeworkStudent(Guid.NewGuid(), cls.Id, (i + 1).ToString("00"), names[i % names.Length]))
            .ToList();
        batch.LoadRoster([cls], students);
        var pages = new List<HomeworkPage>();
        for (var i = 0; i < pageCount; i++)
        {
            var page = Add(batch, NewPng("p" + i));
            batch.Match(page.Id, students[i].Id);
            pages.Add(page);
        }
        return (batch, pages);
    }

    /// <summary>两份试卷、各若干页（按名单顺序匹配），用于 Paper 分组。</summary>
    private (HomeworkBatch Batch, List<HomeworkPage> Pages, List<int> PagesPerPaper) NewBatchWithPapers()
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        var pages = new List<HomeworkPage>();
        for (var i = 0; i < 3; i++)
        {
            var page = Add(batch, NewPng("p" + i));
            batch.Match(page.Id, i < 2 ? a.Id : b.Id);
            pages.Add(page);
        }
        return (batch, pages, [2, 1]);
    }

    // ----------------------------- 假引擎 -----------------------------

    /// <summary>
    /// 批量假引擎：默认按项调 <see cref="GradeAsync"/>（与接口默认实现同构），
    /// 记录每批张数、批次数、项调用数与峰值并发；可注入每题第 N 次调用的脚本、
    /// 按批次的失败与整批覆盖返回。
    /// </summary>
    private sealed class FakeBatchEngine : IGradingEngine
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _callsPerQuestion = [];
        private readonly TimeSpan _hold;
        private int _inFlight;

        public FakeBatchEngine(TimeSpan? hold = null) => _hold = hold ?? TimeSpan.Zero;

        /// <summary>question.Id 第 nth 次被调用的脚本结果；null 用默认全对。</summary>
        public Func<GradingQuestion, int, GradingResult>? PerQuestionCall { get; set; }

        /// <summary>第 N 批抛出的异常；null 表示该批正常。</summary>
        public Func<int, Exception?>? BatchFailure { get; set; }

        /// <summary>第 N 批整批覆盖返回（用于缺项 / 少结果）；null 走逐项路径。</summary>
        public Func<int, IReadOnlyList<GradingBatchItem>, IReadOnlyList<GradingBatchResult>?>? BatchOverride { get; set; }

        public Action<int>? OnBatchCall { get; set; }

        public int Peak { get; private set; }
        public int ItemCalls { get; private set; }
        public int BatchCalls { get; private set; }
        public List<int> BatchSizes { get; } = [];

        public static GradingResult Correct(GradingQuestion question, string? answer = null) =>
            new(GradingVerdict.Correct, answer ?? question.Answer, question.Answer, null, 0.9d, null, "fake",
                DateTimeOffset.UtcNow, question.Rect, question.Score);

        public async Task<IReadOnlyList<GradingBatchResult>> GradeBatchAsync(
            IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source, CancellationToken token)
        {
            int call;
            lock (_gate)
            {
                call = ++BatchCalls;
                BatchSizes.Add(items.Count);
            }
            OnBatchCall?.Invoke(call);
            if (BatchFailure?.Invoke(call) is { } failure) throw failure;
            if (BatchOverride?.Invoke(call, items) is { } results) return results;

            var batchResults = new List<GradingBatchResult>(items.Count);
            foreach (var item in items)
                batchResults.Add(new GradingBatchResult(item.PageId, item.Question.Id,
                    await GradeAsync(item.Crop, item.Question, source, token).ConfigureAwait(false)));
            return batchResults;
        }

        public async Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            int nth;
            lock (_gate)
            {
                ItemCalls++;
                _inFlight++;
                if (_inFlight > Peak) Peak = _inFlight;
                _callsPerQuestion.TryGetValue(question.Id, out nth);
                _callsPerQuestion[question.Id] = nth + 1;
                nth++;
            }
            try
            {
                if (_hold > TimeSpan.Zero) await Task.Delay(_hold, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return PerQuestionCall?.Invoke(question, nth) ?? Correct(question);
            }
            finally
            {
                lock (_gate) _inFlight--;
            }
        }
    }

    /// <summary>只数 GradeAsync 调用与峰值并发的探测引擎（并发到齐后才判定成败）。</summary>
    private sealed class CappedProbeEngine(int cap) : IGradingEngine
    {
        private readonly object _gate = new();
        private int _inFlight;
        private int _levelPeak;

        public int CallCount { get; private set; }
        public int MaxObservedPeak { get; private set; }

        public async Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            lock (_gate)
            {
                CallCount++;
                _inFlight++;
                if (_inFlight > _levelPeak) _levelPeak = _inFlight;
            }
            try
            {
                // 等同级并发到齐再判定：探测逐级 await WhenAll，级别之间天然隔开。
                await Task.Delay(150, token).ConfigureAwait(false);
                int peak;
                lock (_gate) peak = _levelPeak;
                if (peak > cap) throw new HomeworkException(OverloadMessage);
                return FakeBatchEngine.Correct(question);
            }
            finally
            {
                lock (_gate)
                {
                    _inFlight--;
                    if (_levelPeak > MaxObservedPeak) MaxObservedPeak = _levelPeak;
                    if (_inFlight == 0) _levelPeak = 0;
                }
            }
        }
    }

    /// <summary>只数 GradeAsync 调用的引擎：走查 / 拒绝路径必须零调用。</summary>
    private sealed class CountingProbeEngine : IGradingEngine
    {
        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(FakeBatchEngine.Correct(question));
        }
    }

    private sealed class FakeSettingsStore(HomeworkGradingSettings seed) : IHomeworkGradingSettingsStore
    {
        public HomeworkGradingSettings Current { get; private set; } = seed;
        public int SaveCount { get; private set; }
        public HomeworkGradingSettings Load() => Current;
        public void Save(HomeworkGradingSettings settings) { Current = settings; SaveCount++; }
        public string Path => "";
    }

    private static HomeworkGradingSettings EnabledProbeSettings => HomeworkGradingSettings.Default with
    {
        Enabled = true,
        BaseUrl = "https://grader.example.test/v1",
        Model = "vision-parallel-test",
        ApiKey = SentinelKey,
    };

    private static void AssertAllUnwritten(HomeworkBatch batch, IReadOnlyList<HomeworkPage> pages)
    {
        foreach (var page in pages)
            Assert.Null(batch.GradingsOf(page.Id));
    }

    // ----------------------------- 分组规划（纯函数） -----------------------------

    [Fact]
    public void Planner_QuestionUnit_ChunksFlattenedItems()
    {
        // 2 页 × 3 题 = 6 项拉平；批大小 1/2/4/50 的切法。
        var ones = GradingBatchPlanner.ItemsPerUnit(2, 3, [1, 1], GradingBatchUnit.Question);
        Assert.Equal(new[] { 1, 1, 1, 1, 1, 1 }, GradingBatchPlanner.PlanBatchSizes(ones, 1));
        Assert.Equal(new[] { 2, 2, 2 }, GradingBatchPlanner.PlanBatchSizes(ones, 2));
        Assert.Equal(new[] { 4, 2 }, GradingBatchPlanner.PlanBatchSizes(ones, 4));
        Assert.Equal(new[] { 6 }, GradingBatchPlanner.PlanBatchSizes(ones, 50));
    }

    [Fact]
    public void Planner_PageUnit_GroupsPagesWithAllQuestions()
    {
        var perPage = GradingBatchPlanner.ItemsPerUnit(2, 3, [1, 1], GradingBatchUnit.Page);
        Assert.Equal(new[] { 3, 3 }, perPage);
        Assert.Equal(new[] { 3, 3 }, GradingBatchPlanner.PlanBatchSizes(perPage, 1));
        Assert.Equal(new[] { 6 }, GradingBatchPlanner.PlanBatchSizes(perPage, 2));

        var fourPages = GradingBatchPlanner.ItemsPerUnit(4, 3, [1, 1, 1, 1], GradingBatchUnit.Page);
        Assert.Equal(new[] { 3, 3, 3, 3 }, GradingBatchPlanner.PlanBatchSizes(fourPages, 1));
        Assert.Equal(new[] { 9, 3 }, GradingBatchPlanner.PlanBatchSizes(fourPages, 3));
    }

    [Fact]
    public void Planner_PaperUnit_GroupsWholePapers()
    {
        // 试卷 A 2 页、试卷 B 1 页，每页 3 题。
        var perPaper = GradingBatchPlanner.ItemsPerUnit(3, 3, [2, 1], GradingBatchUnit.Paper);
        Assert.Equal(new[] { 6, 3 }, perPaper);
        Assert.Equal(new[] { 6, 3 }, GradingBatchPlanner.PlanBatchSizes(perPaper, 1));
        Assert.Equal(new[] { 9 }, GradingBatchPlanner.PlanBatchSizes(perPaper, 2));
    }

    [Fact]
    public void Planner_SplitsGroupsBeyondTenImages()
    {
        // 3 页 × 12 题：Page/1 → 每组 12 张，超过 MaxImagesPerRequest=10 → 10+2，共 6 批。
        var perPage = GradingBatchPlanner.ItemsPerUnit(3, 12, [1, 1, 1], GradingBatchUnit.Page);
        Assert.Equal(new[] { 10, 2, 10, 2, 10, 2 }, GradingBatchPlanner.PlanBatchSizes(perPage, 1));

        // Question 单元 12 项、批大小 50：一组拉平后仍要按 10 张拆小。
        var ones = GradingBatchPlanner.ItemsPerUnit(4, 3, [1, 1, 1, 1], GradingBatchUnit.Question);
        Assert.Equal(new[] { 10, 2 }, GradingBatchPlanner.PlanBatchSizes(ones, 50));
    }

    [Fact]
    public void Planner_CountBatches_MatchesPlanBatchSizes()
    {
        Assert.Equal(6, GradingBatchPlanner.CountBatches(2, 3, [1, 1], GradingBatchUnit.Question, 1));
        Assert.Equal(2, GradingBatchPlanner.CountBatches(2, 3, [1, 1], GradingBatchUnit.Page, 1));
        Assert.Equal(1, GradingBatchPlanner.CountBatches(2, 3, [1, 1], GradingBatchUnit.Paper, 2));
        Assert.Equal(6, GradingBatchPlanner.CountBatches(3, 12, [1, 1, 1], GradingBatchUnit.Page, 1));
        // 越界批大小与并行数夹回安全范围。
        Assert.Equal(1, GradingBatchPlanner.CountBatches(2, 3, [1, 1], GradingBatchUnit.Question, 99));
        Assert.Equal(0, GradingBatchPlanner.CountBatches(2, 0, [1, 1], GradingBatchUnit.Page, 1));
    }

    [Fact]
    public void Planner_DescribePlan_TextPerUnit()
    {
        Assert.Equal("每道题 1 个 AI · 最高 8 并行",
            GradingBatchPlanner.DescribePlan(GradingBatchUnit.Question, 1, 8));
        Assert.Equal("每 2 页 1 个 AI · 最高 8 并行",
            GradingBatchPlanner.DescribePlan(GradingBatchUnit.Page, 2, 8));
        Assert.Equal("每份试卷 1 个 AI · 最高 4 并行",
            GradingBatchPlanner.DescribePlan(GradingBatchUnit.Paper, 1, 4));
        // 越界值夹回 1–50 / 1–200。
        Assert.Equal("每 50 页 1 个 AI · 最高 200 并行",
            GradingBatchPlanner.DescribePlan(GradingBatchUnit.Page, 99, 999));
    }

    // ----------------------------- 估算与确认文案 -----------------------------

    [Fact]
    public void Estimate_BatchAware_UsesActualGrouping()
    {
        // 每页 1 个 AI：2 页 × 3 题 → 2 个批（每批 3 张），不是页×题 = 6 次调用。
        var estimate = GradingTokenEstimator.Estimate([3, 3], doublePass: false);
        Assert.Equal(2, estimate.MinCalls);
        Assert.Equal(6, estimate.MaxCalls); // 重试上限 ×3
        Assert.Equal(2 * (3 * 800 + 700), estimate.MinTokens);
        Assert.Equal(6 * (3 * 800 + 700), estimate.MaxTokens);

        var dual = GradingTokenEstimator.Estimate([3, 3], doublePass: true);
        Assert.Equal(4, dual.MinCalls);
        Assert.Equal(12, dual.MaxCalls);
    }

    [Fact]
    public void ConfirmText_IncludesPlanNote()
    {
        var estimate = GradingTokenEstimator.Estimate([3, 3], doublePass: false);

        var text = GradingConfirmPlanner.Describe(
            2, 3, 1, false, estimate, "每页 1 个 AI · 最高 8 并行");

        Assert.NotNull(text);
        Assert.Contains("本批 2 页 · 3 道题", text, StringComparison.Ordinal);
        Assert.Contains("每页 1 个 AI · 最高 8 并行", text, StringComparison.Ordinal);
        Assert.Contains("预计调用 2–6 次", text, StringComparison.Ordinal);
        Assert.Contains("费用", text, StringComparison.Ordinal);
        Assert.EndsWith("是否继续？", text, StringComparison.Ordinal);

        // 不传计划说明时保持旧文案形态。
        var plain = GradingConfirmPlanner.Describe(2, 3, 1, false, estimate);
        Assert.NotNull(plain);
        Assert.DoesNotContain("AI ·", plain, StringComparison.Ordinal);
        Assert.Contains("预计调用 2–6 次", plain, StringComparison.Ordinal);
    }

    // ----------------------------- 默认值与设置持久化 -----------------------------

    [Fact]
    public void ParallelGrading_DefaultsToOne()
    {
        Assert.Equal(GradingBatchUnit.Question, HomeworkGradingSettings.Default.BatchUnit);
        Assert.Equal(1, HomeworkGradingSettings.Default.BatchSize);
        Assert.Equal(1, HomeworkGradingSettings.Default.MaxParallelism);

        // 越界值夹回 1–50 / 1–200。
        var clamped = HomeworkGradingSettings.Default with { BatchSize = 99, MaxParallelism = 500 };
        Assert.Equal(50, clamped.Normalized().BatchSize);
        Assert.Equal(200, clamped.Normalized().MaxParallelism);
        var low = HomeworkGradingSettings.Default with { BatchSize = 0, MaxParallelism = -3 };
        Assert.Equal(1, low.Normalized().BatchSize);
        Assert.Equal(1, low.Normalized().MaxParallelism);

        // 设置落盘往返：BatchUnit / BatchSize / MaxParallelism 都进信封。
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        Assert.True(store.TrySave(HomeworkGradingSettings.Default with
        {
            BatchUnit = GradingBatchUnit.Paper,
            BatchSize = 5,
            MaxParallelism = 8,
        }));
        var loaded = store.Load();
        Assert.Equal(GradingBatchUnit.Paper, loaded.BatchUnit);
        Assert.Equal(5, loaded.BatchSize);
        Assert.Equal(8, loaded.MaxParallelism);
    }

    [Fact]
    public void SettingsViewModel_BatchFields_PersistThroughStore()
    {
        var store = new FakeSettingsStore(EnabledProbeSettings);
        var refreshed = 0;
        var vm = new GradingSettingsViewModel(store, onSaved: () => refreshed++);
        vm.Load();

        Assert.Equal(GradingBatchUnit.Question, vm.SelectedUnit.Unit);
        Assert.Equal("每道题", vm.SelectedUnit.Name);
        Assert.Equal(1, vm.BatchSize);
        Assert.Equal(1, vm.MaxParallelism);
        Assert.Contains("道题", vm.BatchSizeLabel, StringComparison.Ordinal);

        vm.SelectedUnit = GradingSettingsViewModel.BatchUnitOptions.Single(o => o.Unit == GradingBatchUnit.Page);
        vm.BatchSize = 3;
        vm.MaxParallelism = 8;
        Assert.Contains("每 3 页一个 AI", vm.BatchSizeLabel, StringComparison.Ordinal);

        Assert.True(vm.Save());
        Assert.Equal(1, refreshed);
        Assert.Equal(GradingBatchUnit.Page, store.Current.BatchUnit);
        Assert.Equal(3, store.Current.BatchSize);
        Assert.Equal(8, store.Current.MaxParallelism);

        // 重开面板：以盘上为准。
        var reloaded = new GradingSettingsViewModel(store);
        reloaded.Load();
        Assert.Equal(GradingBatchUnit.Page, reloaded.SelectedUnit.Unit);
        Assert.Equal(3, reloaded.BatchSize);
        Assert.Equal(8, reloaded.MaxParallelism);
    }

    [Fact]
    public void SettingsViewModel_BatchFields_AreClamped()
    {
        var vm = new GradingSettingsViewModel(new FakeSettingsStore(EnabledProbeSettings));
        vm.Load();

        vm.BatchSize = 99;
        vm.MaxParallelism = 500;
        Assert.Equal(50, vm.BatchSize);
        Assert.Equal(200, vm.MaxParallelism);

        vm.BatchSize = 0;
        vm.MaxParallelism = -3;
        Assert.Equal(1, vm.BatchSize);
        Assert.Equal(1, vm.MaxParallelism);
    }

    // ----------------------------- 并行执行守护 -----------------------------

    [Fact]
    public async Task ParallelGrading_NeverExceedsMax_PageUnit()
    {
        // 4 页 × 3 题、每页 1 个 AI、最高 2 并行：峰值并发必须恰为 2（不是 1 也不是 4）。
        var (batch, pages) = NewBatch(4);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine(TimeSpan.FromMilliseconds(40));

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page),
            null, CancellationToken.None);

        Assert.Equal([3, 3, 3, 3], engine.BatchSizes); // 每页一个批，与规划口径一致
        Assert.Equal(2, engine.Peak);
        Assert.Equal(12, engine.ItemCalls);
        foreach (var page in pages)
        {
            var grading = batch.GradingsOf(page.Id);
            Assert.NotNull(grading);
            Assert.Equal(3, grading!.Count);
        }

        // 整批仍只有一个撤销步。
        Assert.True(vm.CanUndo);
        Assert.Equal("AI 批改", vm.UndoLabel);
        vm.Undo();
        AssertAllUnwritten(batch, pages);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelGrading_NeverExceedsMax_QuestionUnit()
    {
        var (batch, pages) = NewBatch(4);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine(TimeSpan.FromMilliseconds(40));

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 3, batchSize: 2),
            null, CancellationToken.None);

        // 12 项、每 2 题一批 → 6 批，峰值并发 3。
        Assert.Equal([2, 2, 2, 2, 2, 2], engine.BatchSizes);
        Assert.Equal(3, engine.Peak);
        Assert.Equal(12, engine.ItemCalls);
        Assert.All(pages, p => Assert.NotNull(batch.GradingsOf(p.Id)));
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelGrading_ParallelismOne_KeepsSequentialPeak()
    {
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine(TimeSpan.FromMilliseconds(20));

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 1, unit: GradingBatchUnit.Page),
            null, CancellationToken.None);

        Assert.Equal([3, 3], engine.BatchSizes);
        Assert.Equal(1, engine.Peak); // 最高并行 1 → 峰值 1
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelGrading_PaperUnit_GroupsWholePapers()
    {
        var (batch, pages, pagesPerPaper) = NewBatchWithPapers();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine();

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Paper),
            null, CancellationToken.None);

        // 试卷 A（2 页）6 题、试卷 B（1 页）3 题：Paper/1 → 两批 [6, 3]。
        Assert.Equal(new[] { 6, 3 }, engine.BatchSizes);
        Assert.All(pages, p => Assert.NotNull(batch.GradingsOf(p.Id)));
        Assert.Equal(9, engine.ItemCalls);
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelGrading_PageUnit_ProgressPerCompletedPage()
    {
        var (batch, _) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine();
        var progress = new List<int>();
        var collector = new Progress<int>(progress.Add);

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page),
            collector, CancellationToken.None);

        Assert.Equal(new[] { 50, 100 }, progress);
    }

    [Fact]
    public async Task ParallelGrading_BatchRequestFailure_MarksWholeBatchUnreadable()
    {
        // Page/1：一个批的批量请求失败 → 该批每题 Unreadable，其余批正常、整批不中断。
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine { BatchFailure = call => call == 1
            ? new InvalidOperationException("模型返回了坏数据")
            : null };

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page),
            null, CancellationToken.None);

        var g1 = batch.GradingsOf(pages[0].Id);
        var g2 = batch.GradingsOf(pages[1].Id);
        Assert.NotNull(g1);
        Assert.NotNull(g2);
        Assert.All(g1!.Values, r => Assert.Equal(GradingVerdict.Unreadable, r.Verdict));
        Assert.All(g1.Values, r => Assert.True(r.NeedsManualReview));
        Assert.All(g2!.Values, r => Assert.Equal(GradingVerdict.Correct, r.Verdict));
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelGrading_MissingBatchResults_BecomeUnreadable()
    {
        // 批量响应缺题：缺的记 Unreadable，其余正常回填。
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine
        {
            BatchOverride = (call, items) => call == 1
                ? items.Take(1).Select(i => new GradingBatchResult(i.PageId, i.Question.Id,
                        FakeBatchEngine.Correct(i.Question))).ToList()
                : null,
        };

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 1, unit: GradingBatchUnit.Page),
            null, CancellationToken.None);

        var g1 = batch.GradingsOf(pages[0].Id);
        var g2 = batch.GradingsOf(pages[1].Id);
        Assert.NotNull(g1);
        Assert.NotNull(g2);
        Assert.Equal(GradingVerdict.Correct, g1!["1"].Verdict);
        Assert.Equal(GradingVerdict.Unreadable, g1["2"].Verdict);
        Assert.Equal(GradingVerdict.Unreadable, g1["3"].Verdict);
        Assert.Equal(3, g2!.Count);
        Assert.All(g2.Values, r => Assert.Equal(GradingVerdict.Correct, r.Verdict));
    }

    [Fact]
    public async Task ParallelGrading_CancelMidRun_WritesNothingNoUndo()
    {
        var (batch, pages) = NewBatch(4);
        var vm = new BatchWorkspaceViewModel(batch);
        using var cts = new CancellationTokenSource();
        var engine = new FakeBatchEngine(TimeSpan.FromMilliseconds(20));
        engine.OnBatchCall = call =>
        {
            if (call == 1) cts.Cancel();
        };

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page),
            null, cts.Token);

        AssertAllUnwritten(batch, pages);
        Assert.False(vm.CanUndo);
        Assert.Contains("取消", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.IsGradingLive);
        Assert.Empty(vm.LiveGradingEntries);
    }

    [Fact]
    public async Task ParallelGrading_AuthRejection_AbortsWholeRunWithoutWrite()
    {
        var (batch, pages) = NewBatch(4);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine { BatchFailure = _ => new HomeworkException(AuthMessage) };

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page),
            null, CancellationToken.None);

        // 排队中的批不得再发：只有起初同时在飞的两批碰过引擎。
        Assert.InRange(engine.BatchCalls, 1, 2);
        AssertAllUnwritten(batch, pages);
        Assert.False(vm.CanUndo);
        Assert.Contains("拒绝", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelGrading_DoublePass_MergesPerQuestionWithinBatches()
    {
        // 单页批次：每题第 1 次调用与第 2 次调用给出不同结论，页内双遍必须按题合并。
        var (batch, pages) = NewBatch(1);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine
        {
            PerQuestionCall = (q, nth) => nth == 1
                ? new GradingResult(GradingVerdict.Correct, "作答一", q.Answer, null, 0.9d, null, "fake",
                    DateTimeOffset.UtcNow, q.Rect, q.Score)
                : new GradingResult(GradingVerdict.Incorrect, "作答二", q.Answer, null, 0.9d, null, "fake",
                    DateTimeOffset.UtcNow, q.Rect, q.Score),
        };

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page, doublePass: true),
            null, CancellationToken.None);

        // 1 页 × 3 题 × 2 遍 = 6 次调用；每批跑两次。
        Assert.Equal(6, engine.ItemCalls);
        foreach (var page in pages)
        {
            var grading = batch.GradingsOf(page.Id);
            Assert.NotNull(grading);
            Assert.Equal(3, grading!.Count);
            Assert.All(grading.Values, r =>
            {
                Assert.Equal(GradingVerdict.Correct, r.Verdict); // 保留第一次判定
                Assert.Equal("作答一", r.StudentAnswer);
                Assert.True(r.Unstable); // 判定不一致 → 待复核
            });
        }
        Assert.True(vm.CanUndo);
        vm.Undo();
        AssertAllUnwritten(batch, pages);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelGrading_DoublePass_AgreeingBatches_NotUnstable()
    {
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine();

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 2, unit: GradingBatchUnit.Page, doublePass: true),
            null, CancellationToken.None);

        Assert.Equal(12, engine.ItemCalls);
        foreach (var page in pages)
        {
            var grading = batch.GradingsOf(page.Id);
            Assert.NotNull(grading);
            Assert.All(grading!.Values, r => Assert.False(r.Unstable));
        }
    }

    [Fact]
    public async Task ParallelGrading_DoesNotLogSecrets()
    {
        // 带哨兵 key 的设置跑并行批改（含整批失败路径）：状态栏、实时日志、
        // 完成摘要与撤销标签一律不得出现明文 key。
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var entries = new List<string>();
        vm.LiveGradingEntries.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                entries.AddRange(e.NewItems!.Cast<GradingLiveEntry>().Select(entry => entry.Display));
        };
        var engine = new FakeBatchEngine { BatchFailure = call => call == 1
            ? new InvalidOperationException("模型返回了坏数据")
            : null };
        var settings = Settings(maxParallelism: 2, unit: GradingBatchUnit.Page) with { ApiKey = SentinelKey };

        await vm.RunGradingAsync(Template(), engine, settings, null, CancellationToken.None);

        Assert.DoesNotContain(SentinelKey, vm.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelKey, vm.UndoLabel, StringComparison.Ordinal);
        Assert.All(entries, entry => Assert.DoesNotContain(SentinelKey, entry, StringComparison.Ordinal));
        Assert.DoesNotContain(SentinelKey, settings.ToString(), StringComparison.Ordinal);
    }

    // ----------------------------- 自动检测并行上限 -----------------------------

    [Fact]
    public async Task ParallelGrading_ProbeCappedAt200()
    {
        // 假引擎并发上限 50：探测逐级下降到 50，结果写回最高并行数并保存。
        var store = new FakeSettingsStore(EnabledProbeSettings);
        var vm = new GradingSettingsViewModel(store);
        vm.Load();
        var engine = new CappedProbeEngine(cap: 50);

        var outcome = await vm.RunProbeAsync(() => engine, isWalkthrough: false, CancellationToken.None);

        Assert.Equal(50, outcome.MaxWorking);
        Assert.Null(outcome.Reason);
        Assert.True(outcome.Saved);
        Assert.Equal(50, store.Current.MaxParallelism);
        Assert.Equal(50, vm.MaxParallelism);
        Assert.Contains("50", outcome.StatusText, StringComparison.Ordinal);

        // 引擎上限 200：检测到 200 且从没发出超过 200 的并发。
        var store2 = new FakeSettingsStore(EnabledProbeSettings);
        var vm2 = new GradingSettingsViewModel(store2);
        vm2.Load();
        var engine2 = new CappedProbeEngine(cap: GradingParallelismProbe.DefaultMax);

        var outcome2 = await vm2.RunProbeAsync(() => engine2, isWalkthrough: false, CancellationToken.None);

        Assert.Equal(200, outcome2.MaxWorking);
        Assert.Equal(200, engine2.MaxObservedPeak);
        Assert.Equal(200, store2.Current.MaxParallelism);
    }

    [Fact]
    public async Task ParallelGrading_Probe_WalkthroughRefusedZeroRequests()
    {
        var store = new FakeSettingsStore(EnabledProbeSettings);
        var vm = new GradingSettingsViewModel(store);
        vm.Load();
        var engine = new CountingProbeEngine();

        var outcome = await vm.RunProbeAsync(() => engine, isWalkthrough: true, CancellationToken.None);

        Assert.Null(outcome.MaxWorking);
        Assert.False(outcome.Saved);
        Assert.Contains("走查", outcome.StatusText, StringComparison.Ordinal);
        Assert.Equal(0, engine.CallCount); // 零请求
        Assert.Equal(1, store.Current.MaxParallelism); // 未被改写
        Assert.Equal(0, store.SaveCount);
        Assert.Contains("走查", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelGrading_Probe_DisabledRefusedZeroRequests()
    {
        var store = new FakeSettingsStore(HomeworkGradingSettings.Default with
        {
            BaseUrl = "https://grader.example.test/v1",
            Model = "vision-parallel-test",
            ApiKey = SentinelKey,
        });
        var vm = new GradingSettingsViewModel(store);
        vm.Load();
        var engine = new CountingProbeEngine();

        var outcome = await vm.RunProbeAsync(() => engine, isWalkthrough: false, CancellationToken.None);

        Assert.Null(outcome.MaxWorking);
        Assert.False(outcome.Saved);
        Assert.Contains("未启用", outcome.StatusText, StringComparison.Ordinal);
        Assert.Equal(0, engine.CallCount);
    }

    [Fact]
    public async Task ParallelGrading_Probe_IncompleteConnectionRefusedZeroRequests()
    {
        var store = new FakeSettingsStore(EnabledProbeSettings with { ApiKey = "" });
        var vm = new GradingSettingsViewModel(store);
        vm.Load();
        var engine = new CountingProbeEngine();

        var outcome = await vm.RunProbeAsync(() => engine, isWalkthrough: false, CancellationToken.None);

        Assert.Null(outcome.MaxWorking);
        Assert.Contains("API key", outcome.StatusText, StringComparison.Ordinal);
        Assert.Equal(0, engine.CallCount);
    }

    [Fact]
    public async Task ParallelGrading_Probe_AuthRejection_SurfacesAndDoesNotSave()
    {
        var store = new FakeSettingsStore(EnabledProbeSettings);
        var vm = new GradingSettingsViewModel(store);
        vm.Load();
        var engine = new CountingProbeEngine();

        await Assert.ThrowsAsync<HomeworkException>(() => vm.RunProbeAsync(
            () => new ThrowingProbeEngine(new HomeworkException(AuthMessage)),
            isWalkthrough: false, CancellationToken.None));

        Assert.Equal(1, store.Current.MaxParallelism); // 未写回
        Assert.DoesNotContain(SentinelKey, vm.StatusText, StringComparison.Ordinal);
        _ = engine; // 拒绝发生在引擎装配之后、首个请求即抛，计数引擎不该被用到
    }

    private sealed class ThrowingProbeEngine(HomeworkException error) : IGradingEngine
    {
        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
            => Task.FromException<GradingResult>(error);
    }

    [Fact]
    public async Task ParallelGrading_WalkthroughZeroRequests()
    {
        // 走查装配点返回 Noop 引擎，整批批改全程零 HTTP 请求。
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var handler = new WalkthroughCountingHandler();
        var engine = HomeworkGradingWiring.Create(isWalkthrough: true, EnabledProbeSettings, handler);
        Assert.IsType<NoopGradingEngine>(engine);

        await vm.RunGradingAsync(Template(), engine, Settings(), null, CancellationToken.None);

        Assert.Equal(0, handler.RequestCount);
        // Noop 引擎逐题返回 Unreadable，仍然一次性写入（不联网但有结果）。
        foreach (var page in pages)
        {
            var grading = batch.GradingsOf(page.Id);
            Assert.NotNull(grading);
            Assert.All(grading!.Values, r => Assert.Equal(GradingVerdict.Unreadable, r.Verdict));
        }
    }

    private sealed class WalkthroughCountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            });
        }
    }

    // ----------------------------- 入口接线（源码守护） -----------------------------

    [Fact]
    public void ParallelGrading_ProbeEntryWired()
    {
        var panel = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml"));
        Assert.Contains("请求单位", panel, StringComparison.Ordinal);
        Assert.Contains("最高并行数", panel, StringComparison.Ordinal);
        Assert.Contains("自动检测并行上限", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("<Style Selector=", panel, StringComparison.Ordinal);

        var codeBehind = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml.cs"));
        Assert.Contains("ProbeRequested", codeBehind, StringComparison.Ordinal);

        var window = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("OnProbeGradingParallelism", window, StringComparison.Ordinal);
        Assert.Contains("GradingProbeGate.Refusal", window, StringComparison.Ordinal);
        Assert.Contains("GradingBatchPlanner.DescribePlan", window, StringComparison.Ordinal);
        Assert.Contains("GradingTokenEstimator.Estimate(batchSizes", window, StringComparison.Ordinal);
    }

    // ----------------------------- 顺序派发 / 超时文案 / 背面隐藏姓名框 -----------------------------

    [Fact]
    public async Task ParallelGrading_MonotonicHeader_AndSortedLiveEntries_WhenLaterBatchFinishesFirst()
    {
        var (batch, pages) = NewBatch(3);
        var vm = new BatchWorkspaceViewModel(batch);
        var observedHeaders = new List<int>();
        var finalSnapshot = new List<(int Page, int Question)>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BatchWorkspaceViewModel.LivePageIndex) && vm.IsGradingLive && vm.LivePageIndex > 0)
                observedHeaders.Add(vm.LivePageIndex);
        };
        vm.LiveGradingEntries.CollectionChanged += (_, _) =>
        {
            if (vm.LiveGradingEntries.Count == 9)
                finalSnapshot = vm.LiveGradingEntries.Select(x => (x.PageIndex, x.QuestionIndex)).ToList();
        };

        // 故意让第 1 页慢、第 2/3 页快完成，验证顶部页号仍单调前进、实时列表按 (页, 题) 升序排列。
        var engine = new PageDelayEngine(delayByPage: p => p == 1 ? 120 : 10);
        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 3, unit: GradingBatchUnit.Page), null, CancellationToken.None);

        Assert.Equal(9, finalSnapshot.Count);
        Assert.Equal(
            new[] { (1, 1), (1, 2), (1, 3), (2, 1), (2, 2), (2, 3), (3, 1), (3, 2), (3, 3) },
            finalSnapshot);
        // 顶部页号在进入 Stage 2（重置回第 1 页）之后应单调不减，不出现 3 -> 1 的回跳。
        var stage2Start = observedHeaders.LastIndexOf(1);
        Assert.True(stage2Start >= 0);
        var stage2Headers = observedHeaders.Skip(stage2Start).ToArray();
        for (var i = 1; i < stage2Headers.Length; i++)
            Assert.True(stage2Headers[i] >= stage2Headers[i - 1], $"页号回跳：{string.Join(",", stage2Headers)}");
    }

    [Fact]
    public void TimeoutAndServiceErrors_DisplaySpecificLabelsInsteadOfUnreadableText()
    {
        Assert.Equal("请求超时", GradingVerdictOption.LabelFor(GradingVerdict.Unreadable, "批改服务请求超时（超过 180 秒），请稍后重试。"));
        Assert.Equal("连接失败", GradingVerdictOption.LabelFor(GradingVerdict.Unreadable, "无法连接批改服务，请检查网络后重试。"));
        Assert.Equal("服务失败", GradingVerdictOption.LabelFor(GradingVerdict.Unreadable, "批改服务请求失败（HTTP 502），请稍后重试。"));
        Assert.Equal("返回异常", GradingVerdictOption.LabelFor(GradingVerdict.Unreadable, "模型未返回该题结果"));
        Assert.Equal("看不清", GradingVerdictOption.LabelFor(GradingVerdict.Unreadable, "字迹过于潦草无法辨认"));

        var timeoutResult = GradingResult.Unreadable("批改服务请求超时（超过 180 秒），请稍后重试。");
        var row = new GradingQuestionRowViewModel("19", timeoutResult, _ => { });
        Assert.Equal("请求超时", row.VerdictLabel);

        var entry = new GradingLiveEntry(1, 2, 1, 3, "苏晚晴", "19",
            GradingVerdict.Unreadable, true, false, null, null, timeoutResult.Reason);
        Assert.Equal("请求超时", entry.VerdictLabel);
        Assert.Contains("请求超时", entry.Display);
        Assert.DoesNotContain("看不清", entry.Display);
        Assert.Contains("超时", entry.AnswerHint);

        Assert.Equal(180, HomeworkGradingWiring.DefaultTimeoutSeconds);
        Assert.Equal(1600, GradingOptions.GradingCropMaxEdge);
    }

    [Fact]
    public async Task MatchRegionOverlay_HiddenOnBackPages_AndDuringOrAfterGrading()
    {
        var (batch, pages, _) = NewBatchWithPapers(); // 学生 A 有 2 页（p0 正面、p1 背面），学生 B 有 1 页（p2 正面）
        batch.SetMatchRegion(new NormalizedRect(0.05, 0.05, 0.25, 0.08));
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ExpectedPagesPerStudent = 2;

        // 正面待批改页：显示姓名框。
        vm.SelectPage(vm.MatchedPages.Single(p => p.Id == pages[0].Id));
        Assert.True(vm.ShowMatchRegionOverlay);

        // 同一学生的第 2 页（背面）：必须隐藏姓名框。
        vm.SelectPage(vm.MatchedPages.Single(p => p.Id == pages[1].Id));
        Assert.False(vm.ShowMatchRegionOverlay);

        // 另一学生的正面页：切回显示；但在 AI 批改运行期间与批改完成后隐藏。
        vm.SelectPage(vm.MatchedPages.Single(p => p.Id == pages[2].Id));
        Assert.True(vm.ShowMatchRegionOverlay);

        var visibleDuringLive = false;
        var engine = new FakeBatchEngine
        {
            OnBatchCall = _ => { if (vm.ShowMatchRegionOverlay) visibleDuringLive = true; },
        };
        await vm.RunGradingAsync(Template(), engine, Settings(), null, CancellationToken.None);
        Assert.False(visibleDuringLive);
        // 批改完成后页面已有留痕，继续隐藏姓名框，不遮挡批改勾叉。
        Assert.False(vm.ShowMatchRegionOverlay);
    }

    [Fact]
    public async Task RunGradingAsync_TimeoutBatch_PopulatesCompletionSummaryAndQuestionRowEscalation()
    {
        var (batch, pages) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeBatchEngine
        {
            BatchFailure = call => call == 1
                ? new HomeworkException("批改服务请求超时（等待 180.2s，上限 180s · 模型 vision-v1 · 端点 api.example.test · 本批 3 题 · 请求体 220 KB）。")
                : null,
        };

        await vm.RunGradingAsync(Template(), engine, Settings(maxParallelism: 1, unit: GradingBatchUnit.Page),
            null, CancellationToken.None);

        Assert.NotNull(vm.LastGradingSummary);
        Assert.Equal(3, vm.LastGradingSummary!.TimeoutCount);
        Assert.Equal(3, vm.LastGradingSummary.ServiceErrorCount);
        Assert.True(vm.LastGradingSummary.HasTimeoutErrors);
        Assert.True(vm.LastGradingSummary.HasServiceErrors);
        Assert.Contains("解决超时 (3 题)", vm.LastGradingSummary.TimeoutAgentActionText);
        Assert.Contains("请求超时 3", vm.LastGradingSummary.BreakdownText);
        Assert.Contains("请求超时", vm.StatusText);

        var timedOut = batch.GradingsOf(pages[0].Id)!["1"];
        var row = new GradingQuestionRowViewModel("1", timedOut, _ => { });
        Assert.True(row.IsTimeoutFailure);
        Assert.True(row.IsServiceFailure);
        Assert.Equal("请求超时", row.VerdictLabel);
        Assert.Contains("总 Agent", row.AgentResolveText);
    }

    private sealed class PageDelayEngine(Func<int, int> delayByPage) : IGradingEngine
    {
        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token) =>
            Task.FromResult(FakeBatchEngine.Correct(question));

        public async Task<IReadOnlyList<GradingBatchResult>> GradeBatchAsync(
            IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source, CancellationToken token)
        {
            var delay = items.Count > 0 ? delayByPage(items[0].PageIndex) : 0;
            if (delay > 0) await Task.Delay(delay, token).ConfigureAwait(false);
            return items.Select(i => new GradingBatchResult(i.PageId, i.Question.Id, FakeBatchEngine.Correct(i.Question))).ToList();
        }
    }
}
