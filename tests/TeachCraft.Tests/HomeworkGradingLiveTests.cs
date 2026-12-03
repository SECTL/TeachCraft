using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改过程可视化：逐题实时日志、页 / 题两级进度、全屏遮罩抑制与当前页实时标记。
/// 全部注入假 <see cref="IGradingEngine"/>，用引擎回调在批改进行中采集界面状态，
/// 语义与 <see cref="HomeworkGradingFlowTests"/> 同构（先算后写、一次撤销、取消不写入）。
/// </summary>
public sealed class HomeworkGradingLiveTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-live", Guid.NewGuid().ToString("N"));

    public HomeworkGradingLiveTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    // ----------------------------- 假引擎与合成文件 -----------------------------

    private sealed class FakeGradingEngine : IGradingEngine
    {
        private readonly Func<int, GradingQuestion, CancellationToken, Task<GradingResult>> _behavior;

        public FakeGradingEngine(Func<int, GradingQuestion, CancellationToken, Task<GradingResult>> behavior) =>
            _behavior = behavior;

        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            token.ThrowIfCancellationRequested();
            return _behavior(CallCount, question, token);
        }

        public static GradingResult Correct(GradingQuestion question) =>
            new(GradingVerdict.Correct, "作答", question.Answer, null, 0.9d, null, "fake",
                DateTimeOffset.UtcNow, question.Rect, question.Score);
    }

    private static readonly NormalizedRect Q1Rect = new(0.05d, 0.05d, 0.3d, 0.2d);
    private static readonly NormalizedRect Q2Rect = new(0.05d, 0.4d, 0.3d, 0.2d);
    private static readonly NormalizedRect Q3Rect = new(0.55d, 0.05d, 0.3d, 0.2d);

    /// <summary>第 5 题带待复核（Unstable），第 6 题带待人工审查，其余为普通判定。</summary>
    private static GradingResult VerdictFor(int call, GradingQuestion question)
    {
        var verdict = call switch
        {
            1 => GradingVerdict.Correct,
            2 => GradingVerdict.Incorrect,
            3 => GradingVerdict.Partial,
            4 => GradingVerdict.Blank,
            5 => GradingVerdict.Correct,
            _ => GradingVerdict.Unreadable,
        };
        return new GradingResult(verdict, "作答", question.Answer, null, 0.9d, null, "fake",
            DateTimeOffset.UtcNow, question.Rect, question.Score,
            Unstable: call == 5, NeedsManualReview: call == 6);
    }

    private static GradingTemplate Template() =>
        new(Guid.NewGuid(), "批改模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Correctness,
            [
                new GradingQuestion("1", "第一题", Q1Rect, "3", 5d),
                new GradingQuestion("2", "第二题", Q2Rect, "4", 5d),
                new GradingQuestion("3", "第三题", Q3Rect, "5", 5d),
            ]);

    private static HomeworkGradingSettings Settings =>
        HomeworkGradingSettings.Default with { MaxEdge = 4000, RegionMargin = 0.006 };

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

    /// <summary>两页分别匹配两名学生，均处于编辑态。</summary>
    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2) NewBatch()
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        var p1 = Add(batch, NewPng("a"));
        var p2 = Add(batch, NewPng("b"));
        batch.Match(p1.Id, a.Id);
        batch.Match(p2.Id, b.Id);
        return (batch, p1, p2);
    }

    private static PageItemViewModel PageOf(BatchWorkspaceViewModel vm, Guid pageId) =>
        vm.MatchedPages.Single(p => p.Id == pageId);

    /// <summary>把运行期间加入过的每一条日志都收集起来（收尾会清空集合，必须边跑边记）。</summary>
    private static List<GradingLiveEntry> CollectEntries(ObservableCollection<GradingLiveEntry> entries)
    {
        var seen = new List<GradingLiveEntry>();
        entries.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add)
                seen.AddRange(e.NewItems!.Cast<GradingLiveEntry>());
        };
        return seen;
    }

    // ----------------------------- 逐题日志 -----------------------------

    [Fact]
    public async Task RunGradingAsync_AddsOneLiveEntryPerQuestion_WithIndicesAndVerdicts()
    {
        var (batch, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var seen = CollectEntries(vm.LiveGradingEntries);
        var engine = new FakeGradingEngine((call, q, _) => Task.FromResult(VerdictFor(call, q)));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(6, seen.Count);
        Assert.Equal(new[] { 1, 1, 1, 2, 2, 2 }, seen.Select(e => e.PageIndex).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 1, 2, 3 }, seen.Select(e => e.QuestionIndex).ToArray());
        Assert.Equal(new[] { "1", "2", "3", "1", "2", "3" }, seen.Select(e => e.QuestionId).ToArray());
        Assert.Equal(
            new[]
            {
                GradingVerdict.Correct, GradingVerdict.Incorrect, GradingVerdict.Partial,
                GradingVerdict.Blank, GradingVerdict.Correct, GradingVerdict.Unreadable,
            },
            seen.Select(e => e.Verdict).ToArray());
        Assert.All(seen, e => Assert.Equal(2, e.PageCount));
        Assert.All(seen, e => Assert.Equal(3, e.QuestionCount));
        Assert.Equal("苏晚晴", seen[0].PageLabel);
        Assert.Equal("陈屿", seen[3].PageLabel);
        Assert.True(seen[4].Unstable);
        Assert.False(seen[4].NeedsManualReview);
        Assert.True(seen[5].NeedsManualReview);
        Assert.Contains("待复核", seen[4].Display, StringComparison.Ordinal);
        Assert.Contains("待人工审查", seen[5].Display, StringComparison.Ordinal);
        Assert.Contains("全对", seen[0].Display, StringComparison.Ordinal);
        Assert.Contains("苏晚晴", seen[0].Display, StringComparison.Ordinal);
        // 日志只存在于运行期间：收尾必须清空。
        Assert.Empty(vm.LiveGradingEntries);
    }

    [Fact]
    public async Task RunGradingAsync_IsGradingLive_TrueDuringRun_FalseAfter()
    {
        var (batch, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        Assert.False(vm.IsGradingLive);
        var during = new List<bool>();
        var engine = new FakeGradingEngine((_, q, _) =>
        {
            during.Add(vm.IsGradingLive);
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(6, during.Count);
        Assert.All(during, value => Assert.True(value));
        Assert.False(vm.IsGradingLive);
    }

    [Fact]
    public async Task ShowBusyOverlay_HidesFullMaskWhileGradingLive()
    {
        var (batch, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        // 窗口 BeginBusy 的镜像：批改期间窗口忙碌标记一直为真。
        vm.IsGradingWindowBusy = true;
        Assert.True(vm.ShowBusyOverlay);
        var during = new List<bool>();
        var engine = new FakeGradingEngine((_, q, _) =>
        {
            during.Add(vm.ShowBusyOverlay);
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(6, during.Count);
        Assert.All(during, value => Assert.False(value));
        // 运行结束（窗口 EndBusy 之前）遮罩语义恢复；非批改忙碌仍走全屏遮罩。
        Assert.True(vm.ShowBusyOverlay);
        vm.IsGradingWindowBusy = false;
        Assert.False(vm.ShowBusyOverlay);
        vm.IsGradingWindowBusy = true;
        Assert.True(vm.ShowBusyOverlay);
    }

    // ----------------------------- 页 / 题两级进度 -----------------------------

    [Fact]
    public async Task RunGradingAsync_TracksPageAndQuestionProgress()
    {
        var (batch, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var during = new List<(int PageIndex, int QuestionIndex, int Value, int Max)>();
        var engine = new FakeGradingEngine((_, q, _) =>
        {
            during.Add((vm.LivePageIndex, vm.LiveQuestionIndex, vm.LiveGradingValue, vm.LiveGradingMaximum));
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });
        (int PageIndex, int QuestionIndex, int Value, int Max, string Text)? atLastEntry = null;
        vm.LiveGradingEntries.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add)
                atLastEntry = (vm.LivePageIndex, vm.LiveQuestionIndex,
                    vm.LiveGradingValue, vm.LiveGradingMaximum, vm.LiveGradingProgressText);
        };

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(6, during.Count);
        // 第 4 次调用 = 第 2 页第 1 题进行中（前 3 题已完成）。
        Assert.Equal(2, during[3].PageIndex);
        Assert.Equal(1, during[3].QuestionIndex);
        Assert.Equal(3, during[3].Value);
        Assert.Equal(6, during[3].Max);
        // 第 5 次调用 = 第 2 页第 2 题进行中。
        Assert.Equal(2, during[4].PageIndex);
        Assert.Equal(2, during[4].QuestionIndex);
        Assert.Equal(4, during[4].Value);
        // 最后一条日志加入时：两页全部完成，确定型进度走满。
        Assert.Equal(2, atLastEntry!.Value.PageIndex);
        Assert.Equal(3, atLastEntry.Value.QuestionIndex);
        Assert.Equal(6, atLastEntry.Value.Value);
        Assert.Equal(6, atLastEntry.Value.Max);
        Assert.Contains("第 2/2 页", atLastEntry.Value.Text, StringComparison.Ordinal);
        Assert.Contains("第 3/3 题", atLastEntry.Value.Text, StringComparison.Ordinal);
        // 收尾归零：横幅随 IsGradingLive 关闭，进度文案清空。
        Assert.False(vm.IsGradingLive);
        Assert.Equal(0, vm.LivePageIndex);
        Assert.Equal(0, vm.LivePageCount);
        Assert.Equal(0, vm.LiveQuestionIndex);
        Assert.Equal(0, vm.LiveQuestionCount);
        Assert.Equal(0, vm.LiveGradingMaximum);
        Assert.Equal(string.Empty, vm.LiveGradingProgressText);
    }

    // ----------------------------- 取消 / 中止的清理 -----------------------------

    [Fact]
    public async Task RunGradingAsync_Cancel_ClearsLiveStateAndWritesNothing()
    {
        var (batch, p1, p2) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        using var cts = new CancellationTokenSource();
        var engine = new FakeGradingEngine((call, q, _) =>
        {
            if (call == 2) cts.Cancel();
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });

        await vm.RunGradingAsync(Template(), engine, Settings, null, cts.Token);

        Assert.Equal(2, engine.CallCount);
        Assert.Empty(vm.LiveGradingEntries);
        Assert.False(vm.IsGradingLive);
        Assert.Empty(vm.PreviewGradingMarks);
        Assert.False(vm.HasPreviewGradingMarks);
        Assert.Equal(0, vm.LivePageIndex);
        Assert.Equal(string.Empty, vm.LiveGradingProgressText);
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
        Assert.False(vm.CanUndo);
        Assert.Contains("取消", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunGradingAsync_AuthRejection_AlsoClearsLiveState()
    {
        var (batch, p1, p2) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, _, _) =>
            Task.FromException<GradingResult>(new HomeworkException("批改服务拒绝：请检查 API key 或额度")));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(1, engine.CallCount);
        Assert.Empty(vm.LiveGradingEntries);
        Assert.False(vm.IsGradingLive);
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
        Assert.False(vm.CanUndo);
    }

    // ----------------------------- 当前页实时标记 -----------------------------

    [Fact]
    public async Task RunGradingAsync_Completion_RebuildsPreviewMarksFromCommittedResults()
    {
        var (batch, p1, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));
        Assert.False(vm.HasPreviewGradingMarks);
        var engine = new FakeGradingEngine((call, q, _) => Task.FromResult(VerdictFor(call, q)));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        var grading = batch.GradingsOf(p1.Id);
        Assert.NotNull(grading);
        Assert.True(vm.HasPreviewGradingMarks);
        var marks = vm.PreviewGradingMarks;
        Assert.Equal(3, marks.Count);
        Assert.Same(grading!["1"], marks[0]);
        Assert.Same(grading["2"], marks[1]);
        Assert.Same(grading["3"], marks[2]);
    }

    [Fact]
    public void SelectingAnotherPage_RebuildsPreviewMarksForThatPage()
    {
        var (batch, p1, p2) = NewBatch();
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = Mark(GradingVerdict.Correct),
            ["2"] = Mark(GradingVerdict.Incorrect),
        });
        batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = Mark(GradingVerdict.Partial),
        });
        var vm = new BatchWorkspaceViewModel(batch);
        Assert.Empty(vm.PreviewGradingMarks); // 未选中页时不显示任何标记

        vm.SelectPage(PageOf(vm, p1.Id));
        Assert.True(vm.HasPreviewGradingMarks);
        Assert.Equal(2, vm.PreviewGradingMarks.Count);
        Assert.Equal(GradingVerdict.Incorrect, vm.PreviewGradingMarks[1].Verdict);

        vm.SelectPage(PageOf(vm, p2.Id));
        var marks = vm.PreviewGradingMarks;
        Assert.Single(marks);
        Assert.Equal(GradingVerdict.Partial, marks[0].Verdict);
    }

    [Fact]
    public async Task RunGradingAsync_ResultsFromOtherPages_NeverEnterPreviewMarks()
    {
        var (batch, p1, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));
        var during = new List<int>();
        var engine = new FakeGradingEngine((_, q, _) =>
        {
            during.Add(vm.PreviewGradingMarks.Count);
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        // 第 4~6 次调用是第 2 页的题；当前页（第 1 页）的实时标记必须停在 3，不随别的页增长。
        Assert.Equal(3, during[3]);
        Assert.Equal(3, during[4]);
        Assert.Equal(3, during[5]);
        Assert.Equal(3, vm.PreviewGradingMarks.Count);
    }

    [Fact]
    public async Task RunGradingAsync_SwitchingSelectedPageMidRun_DoesNotLeakLiveMarksAcrossPages()
    {
        var (batch, p1, p2) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));
        // p2 预置旧结果：批改中切到 p2 不能露出旧结果，更不能露出第 1 页的实时结果。
        batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = Mark(GradingVerdict.Partial),
            ["2"] = Mark(GradingVerdict.Blank),
        });
        var marksWhenSwitchedToP2 = new List<GradingVerdict[]>();
        var marksOnP2AfterItsFirstResult = new List<GradingVerdict[]>();
        var marksWhenBackOnP1 = new List<GradingVerdict[]>();
        // 切页必须在引擎回调里做：逐题 AppendLiveEntry 先于下一次引擎调用，切页时上一题已叠完。
        var engine = new FakeGradingEngine((call, q, _) =>
        {
            if (call == 2)
            {
                vm.SelectPage(PageOf(vm, p2.Id));
                marksWhenSwitchedToP2.Add([.. vm.PreviewGradingMarks.Select(m => m.Verdict)]);
            }
            if (call == 5)
            {
                marksOnP2AfterItsFirstResult.Add([.. vm.PreviewGradingMarks.Select(m => m.Verdict)]);
                vm.SelectPage(PageOf(vm, p1.Id));
                marksWhenBackOnP1.Add([.. vm.PreviewGradingMarks.Select(m => m.Verdict)]);
            }
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        // Given 切到第 2 页时该页还没有实时结果：旧结果与第 1 页的结果都不该出现。
        var onP2 = Assert.Single(marksWhenSwitchedToP2);
        Assert.Empty(onP2);
        // When 第 2 页第 1 题算完：画布上只有这一题（缺陷形态是第 1 页的累积标记一起漏过来）。
        var p2Marks = Assert.Single(marksOnP2AfterItsFirstResult);
        var verdict = Assert.Single(p2Marks);
        Assert.Equal(GradingVerdict.Correct, verdict);
        // Then 切回第 1 页：显示第 1 页已累积的实时结果（3 题），不是空、也不是第 2 页的标记。
        var backOnP1 = Assert.Single(marksWhenBackOnP1);
        Assert.Equal(3, backOnP1.Length);
        // And 批改结束后按已提交结果重建：与批次里的 Grading 同源。
        var grading = batch.GradingsOf(p1.Id);
        Assert.NotNull(grading);
        var marks = vm.PreviewGradingMarks;
        Assert.Equal(3, marks.Count);
        Assert.Same(grading!["1"], marks[0]);
        Assert.Same(grading["2"], marks[1]);
        Assert.Same(grading["3"], marks[2]);
    }

    // ----------------------------- 日志条数封顶 -----------------------------

    [Fact]
    public async Task RunGradingAsync_KeepsAtMostFiftyLiveEntries()
    {
        var (batch, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var added = 0;
        vm.LiveGradingEntries.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add) added += e.NewItems!.Count;
        };
        var observedMax = 0;
        var engine = new FakeGradingEngine((_, q, _) =>
        {
            observedMax = Math.Max(observedMax, vm.LiveGradingEntries.Count);
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });
        var questions = Enumerable.Range(1, 60)
            .Select(i => new GradingQuestion(
                i.ToString(), $"第{i}题", new NormalizedRect(0.05d, (i - 1) % 10 * 0.095d, 0.3d, 0.05d), "3", 5d))
            .ToList();
        var template = new GradingTemplate(Guid.NewGuid(), "批改模板", 120, 160,
            GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, questions);

        await vm.RunGradingAsync(template, engine, Settings, null, CancellationToken.None);

        Assert.Equal(120, engine.CallCount);
        Assert.Equal(120, added);          // 每题一条，全部发生过
        Assert.Equal(50, observedMax);     // 集合始终封顶在 50 条
        Assert.Empty(vm.LiveGradingEntries);
    }

    private static GradingResult Mark(GradingVerdict verdict) =>
        new(verdict, "作答", "3", null, 0.9d, null, "fake", DateTimeOffset.UtcNow,
            new NormalizedRect(0.1d, 0.1d, 0.2d, 0.2d), 5d);
}
