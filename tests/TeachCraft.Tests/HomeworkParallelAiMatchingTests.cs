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
/// AI 匹配并行机制测试：最高并行数闸门（峰值并发 ≤ 设置值且 > 1 时并发生效）、
/// 并行数=1 退化顺序、乱序完成下按页序号确定性写回、取消与 401/403 鉴权立即中止、
/// 单页隔离与单调进度，以及仅开 AI 匹配开关时的并行上限探测。
/// 全程注入假读取器与合成图片，零真实联网。
/// </summary>
public sealed class HomeworkParallelAiMatchingTests : IDisposable
{
    private const string SentinelKey = "sk-ai-match-parallel-sentinel";
    private const string BaseUrl = "https://matcher.example.test/v1";
    private const string Model = "vision-match-parallel";
    private const string AuthMessage = "AI 匹配服务拒绝：请检查 API key 或额度";
    private const string OverloadMessage = "AI 匹配服务请求失败（HTTP 429），请稍后重试。";

    private static readonly NormalizedRect NameRegion = new(0.1d, 0.05d, 0.5d, 0.08d);
    private static readonly string[] SyntheticNames =
        ["苏晚晴", "陈屿", "许砚", "林之遥", "沈书言", "顾星辞"];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "ai-match-parallel", Guid.NewGuid().ToString("N"));

    public HomeworkParallelAiMatchingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    // ----------------------------- 合成批次与假读取器 -----------------------------

    private string NewPng(string name, int width)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(width, 160);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
        using (var stream = File.Create(path))
            Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private (HomeworkBatch Batch, List<HomeworkPage> Pages, List<HomeworkStudent> Students) NewBatch(int count)
    {
        var batch = HomeworkBatch.Create("并行AI匹配批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var students = Enumerable.Range(0, count)
            .Select(i => new HomeworkStudent(
                Guid.NewGuid(), cls.Id, (i + 1).ToString("00"), SyntheticNames[i % SyntheticNames.Length]))
            .ToList();
        batch.LoadRoster([cls], students);
        batch.SetMatchRegion(NameRegion);

        var pages = new List<HomeworkPage>(count);
        for (var i = 0; i < count; i++)
        {
            var width = 120 + i * 40;
            Assert.True(batch.TryAddPage(NewPng($"p{i}", width), HomeworkPageKind.Image, 1,
                "h" + Guid.NewGuid().ToString("N"), width, 160, out var page, out var error), error);
            pages.Add(page!);
        }

        return (batch, pages, students);
    }

    private static int PageIndexFromCrop(SKBitmap crop, int count) =>
        Math.Clamp((int)Math.Round((crop.Width / 0.512d - 120d) / 40d), 0, count - 1);

    private static RosterMatchReading ExactReading(string name) =>
        new(name, null, 0.96d, false, null, "fake", DateTimeOffset.UtcNow);

    private sealed class ConcurrentFakeRosterReader(
        Func<int, SKBitmap, CancellationToken, Task<RosterMatchReading>> behavior) : IRosterMatchReader
    {
        private readonly object _gate = new();
        private int _inFlight;

        public int CallCount { get; private set; }
        public int Peak { get; private set; }

        public async Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            int nth;
            lock (_gate)
            {
                nth = ++CallCount;
                _inFlight++;
                if (_inFlight > Peak) Peak = _inFlight;
            }

            try
            {
                return await behavior(nth, crop, token).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate) _inFlight--;
            }
        }
    }

    private sealed class CappedRosterProbeReader(int cap) : IRosterMatchReader
    {
        private readonly object _gate = new();
        private int _inFlight;
        private int _levelPeak;

        public int CallCount { get; private set; }
        public int MaxObservedPeak { get; private set; }

        public async Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            lock (_gate)
            {
                CallCount++;
                _inFlight++;
                if (_inFlight > _levelPeak) _levelPeak = _inFlight;
            }

            try
            {
                await Task.Delay(120, token).ConfigureAwait(false);
                int peak;
                lock (_gate) peak = _levelPeak;
                if (peak > cap) throw new HomeworkException(OverloadMessage);
                return RosterMatchReading.Empty("probe");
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

    private sealed class FakeSettingsStore(HomeworkGradingSettings seed) : IHomeworkGradingSettingsStore
    {
        public HomeworkGradingSettings Current { get; private set; } = seed;
        public int SaveCount { get; private set; }
        public HomeworkGradingSettings Load() => Current;
        public void Save(HomeworkGradingSettings settings) { Current = settings; SaveCount++; }
        public string Path => "";
    }

    // ----------------------------- 并行上限与顺序守护 -----------------------------

    [Fact]
    public async Task ParallelAiMatching_RespectsMaxParallelism_AndMatchesAllPagesInOneUndoStep()
    {
        var (batch, pages, students) = NewBatch(6);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new ConcurrentFakeRosterReader(async (_, crop, token) =>
        {
            await Task.Delay(60, token).ConfigureAwait(false);
            return ExactReading(students[PageIndexFromCrop(crop, 6)].Name);
        });
        var settings = HomeworkGradingSettings.Default with { MaxParallelism = 3 };

        await vm.RunAiMatchingAsync(reader, settings, null, CancellationToken.None);

        Assert.Equal(6, reader.CallCount);
        Assert.InRange(reader.Peak, 2, 3);
        Assert.Equal(0, batch.UnmatchedCount);
        for (var i = 0; i < pages.Count; i++)
            Assert.Equal(students[i].Id, batch.Pages.Single(p => p.Id == pages[i].Id).StudentId);
        Assert.Contains("直接匹配 6 页 · 待确认 0 页 · 未匹配 0 页", vm.StatusText, StringComparison.Ordinal);

        Assert.True(vm.CanUndo);
        Assert.Equal("AI 匹配", vm.UndoLabel);
        vm.Undo();
        Assert.All(batch.Pages, p => Assert.Null(p.StudentId));
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task ParallelAiMatching_ParallelismOne_KeepsSequentialPeak()
    {
        var (batch, pages, students) = NewBatch(3);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new ConcurrentFakeRosterReader(async (_, crop, token) =>
        {
            await Task.Delay(25, token).ConfigureAwait(false);
            return ExactReading(students[PageIndexFromCrop(crop, 3)].Name);
        });
        var settings = HomeworkGradingSettings.Default with { MaxParallelism = 1 };

        await vm.RunAiMatchingAsync(reader, settings, null, CancellationToken.None);

        Assert.Equal(3, reader.CallCount);
        Assert.Equal(1, reader.Peak);
        Assert.Equal(0, batch.UnmatchedCount);
        for (var i = 0; i < pages.Count; i++)
            Assert.Equal(students[i].Id, batch.Pages.Single(p => p.Id == pages[i].Id).StudentId);
    }

    [Fact]
    public async Task ParallelAiMatching_OutOfOrderCompletion_CommitsInDeterministicPageOrder()
    {
        var (batch, pages, students) = NewBatch(2);
        var vm = new BatchWorkspaceViewModel(batch);
        // 明确让第 0 页等第 1 页先返回，验证乱序完成时仍按页序号（第 0 页）稳定获得唯一名额。
        var page1Finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new ConcurrentFakeRosterReader(async (_, crop, token) =>
        {
            var idx = PageIndexFromCrop(crop, 2);
            if (idx == 0)
            {
                await page1Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                await Task.Delay(20, token).ConfigureAwait(false);
                return ExactReading(students[1].Name);
            }

            try
            {
                return ExactReading(students[1].Name);
            }
            finally
            {
                page1Finished.TrySetResult();
            }
        });
        var settings = HomeworkGradingSettings.Default with { MaxParallelism = 2 };

        await vm.RunAiMatchingAsync(reader, settings, null, CancellationToken.None);

        Assert.Equal(2, reader.CallCount);
        Assert.Equal(2, reader.Peak);
        var first = batch.Pages.Single(p => p.Id == pages[0].Id);
        var second = batch.Pages.Single(p => p.Id == pages[1].Id);
        Assert.Equal(students[1].Id, first.StudentId);
        Assert.Null(second.StudentId);
        Assert.NotNull(second.MatchSuggestion);
        Assert.False(second.MatchSuggestion!.NeedsConfirmation);
        Assert.Contains("已达应交页数上限", second.MatchSuggestion.Reason ?? string.Empty, StringComparison.Ordinal);
    }

    // ----------------------------- 取消、鉴权中止、异常隔离与单调进度 -----------------------------

    [Fact]
    public async Task ParallelAiMatching_CancelMidRun_AbortsQueuedAndWritesNothing()
    {
        var (batch, _, students) = NewBatch(6);
        var vm = new BatchWorkspaceViewModel(batch);
        using var cts = new CancellationTokenSource();
        var reader = new ConcurrentFakeRosterReader(async (nth, _, token) =>
        {
            if (nth == 2) cts.Cancel();
            await Task.Delay(40, token).ConfigureAwait(false);
            return ExactReading(students[0].Name);
        });
        var settings = HomeworkGradingSettings.Default with { MaxParallelism = 2 };

        await vm.RunAiMatchingAsync(reader, settings, null, cts.Token);

        Assert.InRange(reader.CallCount, 2, 4);
        Assert.All(batch.Pages, p => Assert.Null(p.StudentId));
        Assert.All(batch.Pages, p => Assert.Null(p.MatchSuggestion));
        Assert.False(vm.CanUndo);
        Assert.Contains("取消", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelAiMatching_AuthRejection_AbortsQueuedCallsWithoutWritingOrLeakingKey()
    {
        var (batch, _, _) = NewBatch(6);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new ConcurrentFakeRosterReader(async (_, _, token) =>
        {
            await Task.Delay(30, token).ConfigureAwait(false);
            throw new HomeworkException(AuthMessage);
        });
        var settings = HomeworkGradingSettings.Default with
        {
            MaxParallelism = 2,
            ApiKey = SentinelKey,
        };

        await vm.RunAiMatchingAsync(reader, settings, null, CancellationToken.None);

        // 排队中的后续页不得再触及 reader：只有并发窗内的最多 2 页调用过接口。
        Assert.InRange(reader.CallCount, 1, 2);
        Assert.All(batch.Pages, p => Assert.Null(p.StudentId));
        Assert.All(batch.Pages, p => Assert.Null(p.MatchSuggestion));
        Assert.False(vm.CanUndo);
        Assert.Contains("拒绝", vm.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelKey, vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelAiMatching_PerPageFailure_IsolatesErrorAndReportsMonotonicProgress()
    {
        var (batch, pages, students) = NewBatch(4);
        var vm = new BatchWorkspaceViewModel(batch);
        var progressValues = new List<int>();
        var progress = new Progress<int>(progressValues.Add);
        var reader = new ConcurrentFakeRosterReader(async (_, crop, token) =>
        {
            await Task.Delay(25, token).ConfigureAwait(false);
            var idx = PageIndexFromCrop(crop, 4);
            if (idx == 1) throw new InvalidOperationException("bad crop response");
            return ExactReading(students[idx].Name);
        });
        var settings = HomeworkGradingSettings.Default with { MaxParallelism = 2 };

        await vm.RunAiMatchingAsync(reader, settings, progress, CancellationToken.None);

        Assert.Equal(4, reader.CallCount);
        Assert.Equal(1, batch.UnmatchedCount);
        Assert.Equal(new[] { 25, 50, 75, 100 }, progressValues);
        var failedPage = batch.Pages.Single(p => p.Id == pages[1].Id);
        Assert.Null(failedPage.StudentId);
        Assert.NotNull(failedPage.MatchSuggestion);
        Assert.False(failedPage.MatchSuggestion!.NeedsConfirmation);
        Assert.Contains("AI 匹配", failedPage.MatchSuggestion.Reason ?? string.Empty, StringComparison.Ordinal);
        Assert.True(vm.CanUndo);
    }

    // ----------------------------- 并行上限探测与弹窗接线 -----------------------------

    [Fact]
    public async Task ParallelAiMatching_ProbeAllowedWhenOnlyAiMatchingEnabled()
    {
        var onlyMatching = HomeworkGradingSettings.Default with
        {
            Enabled = false,
            AiMatchingEnabled = true,
            BaseUrl = BaseUrl,
            Model = Model,
            ApiKey = SentinelKey,
        };
        Assert.Null(GradingProbeGate.Refusal(isWalkthrough: false, onlyMatching));
        Assert.NotNull(GradingProbeGate.Refusal(isWalkthrough: true, onlyMatching));

        var store = new FakeSettingsStore(onlyMatching);
        var vm = new GradingSettingsViewModel(store);
        vm.Load();
        var reader = new CappedRosterProbeReader(cap: 6);

        var outcome = await vm.RunProbeAsync(() => reader, isWalkthrough: false, CancellationToken.None);

        Assert.Equal(6, outcome.MaxWorking);
        Assert.True(outcome.Saved);
        Assert.Equal(6, store.Current.MaxParallelism);
        Assert.Equal(6, vm.MaxParallelism);
    }

    [Fact]
    public void WindowWiring_AiMatchingConfirmShowsParallelPlan()
    {
        var window = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        var start = window.IndexOf("private async Task RunAiMatchingAsync()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = window.IndexOf("private void OnStartMatchRegionSelection", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = window[start..end];

        Assert.Contains("GradingBatchPlanner.DescribePlan", body, StringComparison.Ordinal);
        Assert.Contains("GradingBatchUnit.Page", body, StringComparison.Ordinal);
        Assert.Contains("settings.MaxParallelism", body, StringComparison.Ordinal);
        Assert.Contains("AI 匹配将只发送老师框选的姓名/学号区域", body, StringComparison.Ordinal);
    }
}
