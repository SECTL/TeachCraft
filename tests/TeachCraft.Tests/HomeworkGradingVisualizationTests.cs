using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Homework.App;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改可视化增强：统计分布、高频错题热点、页卡语义标识、快捷改判、
/// 实时 HUD 焦点/分布/完结摘要条以及画布题目双向联动。
/// </summary>
public sealed class HomeworkGradingVisualizationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-viz", Guid.NewGuid().ToString("N"));

    public HomeworkGradingVisualizationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private sealed class ControlledGradingEngine : IGradingEngine
    {
        private readonly Func<int, GradingQuestion, CancellationToken, Task<GradingResult>> _behavior;

        public ControlledGradingEngine(
            Func<int, GradingQuestion, CancellationToken, Task<GradingResult>> behavior) =>
            _behavior = behavior;

        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            token.ThrowIfCancellationRequested();
            return _behavior(CallCount, question, token);
        }
    }

    private static readonly NormalizedRect Q1Rect = new(0.08d, 0.12d, 0.38d, 0.16d);
    private static readonly NormalizedRect Q2Rect = new(0.08d, 0.36d, 0.38d, 0.16d);
    private static readonly NormalizedRect Q10Rect = new(0.08d, 0.62d, 0.80d, 0.22d);

    private static GradingTemplate SampleTemplate() =>
        new(Guid.NewGuid(), "数学练习模板", 800, 1100,
            GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Points,
            [
                new GradingQuestion("1", "第 1 题", Q1Rect, "B", 3d),
                new GradingQuestion("2", "第 2 题", Q2Rect, "±2", 4d),
                new GradingQuestion("10", "第 10 题", Q10Rect, "12", 5d),
            ]);

    private static HomeworkGradingSettings Settings =>
        HomeworkGradingSettings.Default with { MaxEdge = 4000, RegionMargin = 0.006 };

    private string NewPng(string name, int width = 200, int height = 280)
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
            200, 280, out var page, out var error), error);
        return page!;
    }

    private (HomeworkBatch Batch, HomeworkStudent S1, HomeworkStudent S2, HomeworkPage P1, HomeworkPage P2) NewBatch()
    {
        var batch = HomeworkBatch.Create("高一数学练习");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);
        var p1 = AddPage(batch, NewPng("p1"));
        var p2 = AddPage(batch, NewPng("p2"));
        batch.Match(p1.Id, s1.Id);
        batch.Match(p2.Id, s2.Id);
        return (batch, s1, s2, p1, p2);
    }

    private static GradingResult Result(
        GradingQuestion q,
        GradingVerdict verdict,
        bool manualReview = false,
        bool unstable = false,
        double? confidence = 0.92d,
        string? studentAnswer = "作答",
        string? reason = "依据") =>
        new(verdict, studentAnswer, q.Answer, null, confidence, reason, "fake",
            DateTimeOffset.UtcNow, q.Rect, q.Score,
            Unstable: unstable, NeedsManualReview: manualReview,
            ReviewReason: manualReview ? "建议核对步骤" : null);

    // ----------------------------- 统计分布与高频热点 -----------------------------

    [Fact]
    public void GradingStatistics_BreakdownCountsScoresAndAccuracy_AreExact()
    {
        var t = SampleTemplate();
        var results = new[]
        {
            Result(t.Questions[0], GradingVerdict.Correct),
            Result(t.Questions[1], GradingVerdict.Partial, manualReview: true),
            Result(t.Questions[2], GradingVerdict.Incorrect, unstable: true),
            new GradingResult(GradingVerdict.Blank, null, "1", null, null, null, "fake",
                DateTimeOffset.UtcNow, Q1Rect, 2d),
        };

        var b = GradingVerdictBreakdown.FromResults(results);

        Assert.Equal(4, b.Total);
        Assert.Equal(1, b.Correct);
        Assert.Equal(1, b.Partial);
        Assert.Equal(1, b.Incorrect);
        Assert.Equal(1, b.Blank);
        Assert.Equal(0, b.Unreadable);
        Assert.Equal(1, b.ManualReviewCount);
        Assert.Equal(1, b.UnstableCount);
        Assert.True(b.HasScore);
        Assert.Equal(3d, b.CorrectScore);
        Assert.Equal(14d, b.TotalScore);
        Assert.Equal(0.25d, b.AccuracyRatio, 3);
        Assert.Equal("25%", b.AccuracyText);
    }

    [Fact]
    public void GradingStatistics_ForBatchAndStudent_AndTopHotspots_OrderByAttentionAndNumericId()
    {
        var (batch, s1, s2, p1, p2) = NewBatch();
        var unmatched = AddPage(batch, NewPng("p3"));
        var t = SampleTemplate();

        // 苏晚晴：1 全对，2 错，10 部分对（待审）
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct),
            ["2"] = Result(t.Questions[1], GradingVerdict.Incorrect),
            ["10"] = Result(t.Questions[2], GradingVerdict.Partial, manualReview: true),
        });
        // 陈屿：1 全对，2 部分对，10 错（待审）
        batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct),
            ["2"] = Result(t.Questions[1], GradingVerdict.Partial),
            ["10"] = Result(t.Questions[2], GradingVerdict.Incorrect, manualReview: true),
        });
        // 未匹配页的结果不应混入已匹配班级统计
        batch.SetGrading(unmatched.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Incorrect),
        });

        var batchStats = GradingStatistics.ForBatch(batch);
        Assert.Equal(6, batchStats.Total);
        Assert.Equal(2, batchStats.Correct);
        Assert.Equal(2, batchStats.Partial);
        Assert.Equal(2, batchStats.Incorrect);
        Assert.Equal(2, batchStats.ManualReviewCount);

        var s1Stats = GradingStatistics.ForStudent(batch, s1.Id, t);
        Assert.Equal(3, s1Stats.Total);
        Assert.Equal(1, s1Stats.Correct);
        Assert.Equal(1, s1Stats.Partial);
        Assert.Equal(1, s1Stats.Incorrect);

        // Q10 与 Q2 都有 2 处非正确，但 Q10 多出 2 题待人工审查 -> 排序应 Q10 在前，Q2 在后，全对的 Q1 不入热点
        var hotspots = GradingStatistics.TopHotspots(batch, t, maxCount: 3);
        Assert.Equal(2, hotspots.Count);
        Assert.Equal("10", hotspots[0].QuestionId);
        Assert.Equal("2", hotspots[1].QuestionId);
        Assert.Equal(2, hotspots[0].ManualReviewCount);

        // 数字题号排序器验证 "1" < "2" < "10"
        var sorted = new[] { "10", "2", "1" }.OrderBy(x => x, GradingStatistics.QuestionIdComparer).ToArray();
        Assert.Equal(["1", "2", "10"], sorted);
    }

    // ----------------------------- 页卡与逐题卡片 ViewModel -----------------------------

    [Fact]
    public void PageItemViewModel_SemanticFlagsAndMetricText_ReflectGradingState()
    {
        var (batch, s1, _, p1, _) = NewBatch();
        var t = SampleTemplate();

        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct),
            ["2"] = Result(t.Questions[1], GradingVerdict.Correct),
        });
        var vmAllOk = new PageItemViewModel(p1, s1);
        Assert.True(vmAllOk.IsGradingAllCorrect);
        Assert.False(vmAllOk.IsGradingProblem);
        Assert.False(vmAllOk.GradingNeedsManualReview);
        Assert.Equal("全对", vmAllOk.GradingBadge);
        Assert.Equal("7/7分", vmAllOk.GradingMetricText);

        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct),
            ["2"] = Result(t.Questions[1], GradingVerdict.Incorrect),
        });
        var vmProblem = new PageItemViewModel(p1, s1);
        Assert.False(vmProblem.IsGradingAllCorrect);
        Assert.True(vmProblem.IsGradingProblem);
        Assert.Equal("1 处问题", vmProblem.GradingBadge);

        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct, manualReview: true),
        });
        var vmReview = new PageItemViewModel(p1, s1);
        Assert.True(vmReview.GradingNeedsManualReview);
        Assert.False(vmReview.IsGradingAllCorrect);
        Assert.False(vmReview.IsGradingProblem);
        Assert.Equal("1 题待人工审查", vmReview.GradingBadge);
    }

    [Fact]
    public void GradingQuestionRowViewModel_QuickVerdict_AlsoConfirmsSameVerdictManualReview()
    {
        var t = SampleTemplate();
        var seen = new List<GradingVerdict>();
        var needsReviewCorrect = Result(
            t.Questions[0], GradingVerdict.Correct, manualReview: true,
            studentAnswer: "B", reason: "", confidence: 0.78d);

        var row = new GradingQuestionRowViewModel("1", needsReviewCorrect, v => seen.Add(v), isSelected: true);
        Assert.True(row.IsSelected);
        Assert.True(row.HasStudentAnswer);
        Assert.True(row.HasCorrectAnswer);
        Assert.False(row.HasReason);
        Assert.True(row.HasReviewReason);
        Assert.False(row.HasTeacherNote);
        Assert.Equal("待人工审查", row.StatusFlagText);
        Assert.Equal(0.78d, row.ConfidenceRatio, 3);

        // 即使原判定已经是 Correct，待人工审查状态点击快捷 ✓ 也必须触发改判确认写入
        row.ApplyQuickVerdict(GradingVerdict.Correct);
        Assert.Equal([GradingVerdict.Correct], seen);
    }

    // ----------------------------- 实时批改焦点 / 完成摘要 / 双向选择 / 热点跳入 -----------------------------

    [Fact]
    public async Task BatchWorkspace_LiveGradingFocusBreakdownAndSummary_WorkEndToEnd()
    {
        var (batch, _, _, p1, p2) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = SampleTemplate();
        vm.SelectedGradingTemplate = template;
        vm.SelectPage(vm.MatchedPages.First(p => p.Id == p1.Id));

        var pauseOnThirdCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseThirdCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new ControlledGradingEngine(async (call, q, token) =>
        {
            if (call == 3)
            {
                pauseOnThirdCall.TrySetResult();
                await releaseThirdCall.Task.WaitAsync(token);
            }
            return call switch
            {
                1 => Result(q, GradingVerdict.Correct),
                2 => Result(q, GradingVerdict.Incorrect, manualReview: true),
                _ => Result(q, GradingVerdict.Correct),
            };
        });

        var runTask = vm.RunGradingAsync(template, engine, Settings, null, CancellationToken.None);
        await pauseOnThirdCall.Task;

        // 进行中：第 1 页前 2 题刚出，第 3 题（10）正是实时焦点
        Assert.True(vm.IsGradingLive);
        Assert.NotNull(vm.ActiveLiveCanvasQuestion);
        Assert.Equal("10", vm.ActiveLiveCanvasQuestion!.QuestionId);
        Assert.Contains("苏晚晴", vm.LiveCurrentFocusText, StringComparison.Ordinal);
        Assert.Contains("第 10 题", vm.LiveCurrentFocusText, StringComparison.Ordinal);
        Assert.Equal(1, vm.LiveVerdictBreakdown.Correct);
        Assert.Equal(1, vm.LiveVerdictBreakdown.Incorrect);
        Assert.Equal(4, vm.LivePendingCount);
        Assert.True(vm.MatchedPages.Single(p => p.Id == p1.Id).IsLiveGradingTarget);
        Assert.False(vm.MatchedPages.Single(p => p.Id == p2.Id).IsLiveGradingTarget);

        // 用户切到第 2 页查看时，HUD 显示跳回当前页；点击 JumpToLiveActivePage 立即跳回 p1
        vm.SelectPage(vm.MatchedPages.First(p => p.Id == p2.Id));
        Assert.True(vm.ShowJumpToLivePage);
        Assert.Null(vm.ActiveLiveCanvasQuestion);
        vm.JumpToLiveActivePage();
        Assert.Equal(p1.Id, vm.SelectedPage?.Id);
        Assert.False(vm.ShowJumpToLivePage);
        Assert.NotNull(vm.ActiveLiveCanvasQuestion);

        releaseThirdCall.TrySetResult();
        await runTask;

        // 完成后：实时字段清零，弹出可关闭的非阻塞摘要条并支持直达待人工审查
        Assert.False(vm.IsGradingLive);
        Assert.Null(vm.ActiveLiveCanvasQuestion);
        Assert.All(vm.MatchedPages, p => Assert.False(p.IsLiveGradingTarget));
        Assert.True(vm.HasGradingCompletionSummary);
        Assert.NotNull(vm.LastGradingSummary);
        Assert.Equal(2, vm.LastGradingSummary!.PageCount);
        Assert.Equal(6, vm.LastGradingSummary.QuestionCount);
        Assert.Equal(1, vm.LastGradingSummary.Breakdown.ManualReviewCount);
        Assert.True(vm.LastGradingSummary.HasManualReview);

        vm.ReviewNeedsManualFromSummary();
        Assert.False(vm.HasGradingCompletionSummary);
        Assert.True(vm.ShowOnlyNeedsManualReview);
    }

    [Fact]
    public async Task BatchWorkspace_CancelOrAuthRejection_DoesNotShowCompletionSummary()
    {
        var (batch, _, _, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var template = SampleTemplate();
        using var cts = new CancellationTokenSource();

        var cancelEngine = new ControlledGradingEngine((call, q, _) =>
        {
            if (call == 2) cts.Cancel();
            return Task.FromResult(Result(q, GradingVerdict.Correct));
        });

        await vm.RunGradingAsync(template, cancelEngine, Settings, null, cts.Token);
        Assert.False(vm.HasGradingCompletionSummary);
        Assert.Null(vm.LastGradingSummary);

        var authEngine = new ControlledGradingEngine((_, _, _) =>
            throw new HomeworkException("批改服务拒绝（401 Unauthorized）。"));
        await vm.RunGradingAsync(template, authEngine, Settings, null, CancellationToken.None);
        Assert.False(vm.HasGradingCompletionSummary);
        Assert.Null(vm.LastGradingSummary);
    }

    [Fact]
    public void BatchWorkspace_SelectGradingQuestion_AndOpenHotspotInQuestionMajor_SyncState()
    {
        var (batch, _, _, p1, p2) = NewBatch();
        var t = SampleTemplate();
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct),
            ["2"] = Result(t.Questions[1], GradingVerdict.Incorrect),
        });
        batch.SetGrading(p2.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = Result(t.Questions[0], GradingVerdict.Correct),
            ["2"] = Result(t.Questions[1], GradingVerdict.Incorrect),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectedGradingTemplate = t;
        vm.SelectPage(vm.MatchedPages.First(p => p.Id == p1.Id));

        vm.SelectGradingQuestion("2");
        Assert.Equal("2", vm.SelectedGradingQuestionId);
        Assert.True(vm.GradingQuestions.Single(q => q.QuestionId == "2").IsSelected);
        Assert.False(vm.GradingQuestions.Single(q => q.QuestionId == "1").IsSelected);

        // 改判同页同一题应保留当前选中题号不跳失焦点
        vm.OverrideVerdict("2", GradingVerdict.Correct);
        Assert.Equal("2", vm.SelectedGradingQuestionId);
        Assert.True(vm.GradingQuestions.Single(q => q.QuestionId == "2").IsSelected);

        // 切到另一页后清空旧选中题号
        vm.SelectPage(vm.MatchedPages.First(p => p.Id == p2.Id));
        Assert.Null(vm.SelectedGradingQuestionId);

        // 进度表空态随名单与批改结果实时收敛，高频错题芯片可一键切入按题批并锁定到同一道题
        vm.IsProgressView = true;
        Assert.False(vm.ShowProgressEmptyState);
        Assert.False(vm.ShowProgressNotGradedState);
        Assert.True(vm.ShowProgressTable);
        var hotspot = Assert.Single(vm.BatchHotspots);
        Assert.Equal("2", hotspot.QuestionId);
        vm.OpenHotspotInQuestionMajor(hotspot);
        Assert.True(vm.IsQuestionMajor);
        Assert.Equal("2", vm.QuestionMajorQuestions.Single(q => q.IsSelected).QuestionId);
    }
}
