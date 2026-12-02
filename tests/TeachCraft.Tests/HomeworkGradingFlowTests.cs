using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批改主流程编排：全部注入假 <see cref="IGradingEngine"/>，页来源用 SkiaSharp 合成 PNG，
/// 不联网、不依赖真实模型。全部使用合成姓名与虚构题面。
/// </summary>
public sealed class HomeworkGradingFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-flow", Guid.NewGuid().ToString("N"));

    public HomeworkGradingFlowTests() => Directory.CreateDirectory(_root);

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

        /// <summary>每次调用收到的裁切图尺寸，用来证明送进模型的是裁切图而不是整页原图。</summary>
        public List<(int Width, int Height)> Crops { get; } = [];

        /// <summary>每次调用收到的答案来源，用来证明它取自模板而不是写死在编排里。</summary>
        public List<GradingAnswerSource> Sources { get; } = [];

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            Crops.Add((crop.Width, crop.Height));
            Sources.Add(source);
            token.ThrowIfCancellationRequested();
            return _behavior(CallCount, question, token);
        }

        public static GradingResult Correct(GradingQuestion question) =>
            new(GradingVerdict.Correct, "作答", question.Answer, null, 0.9d, null, "fake",
                DateTimeOffset.UtcNow, question.Rect, question.Score);
    }

    private sealed class ProgressCollector : IProgress<int>
    {
        public List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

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

    private static GradingTemplate Template(GradingScoreMode mode = GradingScoreMode.Correctness) =>
        new(Guid.NewGuid(), "批改模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, mode,
            [
                new GradingQuestion("1", "第一题", Q1Rect, "3", 5d),
                new GradingQuestion("2", "第二题", Q2Rect, "4", 5d),
            ]);

    private static HomeworkGradingSettings Settings =>
        HomeworkGradingSettings.Default with { MaxEdge = 4000, RegionMargin = 0.006 };

    /// <summary>两页分别匹配两名学生，均处于编辑态。</summary>
    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2, HomeworkStudent A, HomeworkStudent B) NewBatch()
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
        return (batch, p1, p2, a, b);
    }

    // -----------------------------  happy path -----------------------------

    [Fact]
    public async Task RunGradingAsync_PointsMode_WritesEveryQuestionAndOneUndoStep()
    {
        var (batch, p1, p2, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, q, _) => Task.FromResult(FakeGradingEngine.Correct(q)));
        var progress = new ProgressCollector();
        var beforeStudentIds = batch.Pages.Select(p => p.StudentId).ToList();
        var beforeCanCommit = vm.CanCommit;

        await vm.RunGradingAsync(Template(GradingScoreMode.Points), engine, Settings, progress, CancellationToken.None);

        Assert.Equal(4, engine.CallCount);
        var g1 = batch.GradingsOf(p1.Id);
        var g2 = batch.GradingsOf(p2.Id);
        Assert.NotNull(g1);
        Assert.NotNull(g2);
        Assert.Equal(2, g1!.Count);
        Assert.Equal(2, g2!.Count);
        Assert.Equal(GradingVerdict.Correct, g1["1"].Verdict);
        Assert.Equal(GradingVerdict.Correct, g2["2"].Verdict);
        Assert.True(g1["1"].ShowScore);
        Assert.True(g2["2"].ShowScore);
        Assert.Equal(Q1Rect, g1["1"].Rect);
        Assert.Equal(5d, g1["1"].Score);
        Assert.Equal(new[] { 50, 100 }, progress.Values);
        Assert.Equal(beforeStudentIds, batch.Pages.Select(p => p.StudentId).ToList());
        Assert.Equal(beforeCanCommit, vm.CanCommit);

        Assert.True(vm.CanUndo);
        Assert.Equal("AI 批改", vm.UndoLabel);
        vm.Undo();
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
        Assert.False(vm.CanUndo); // 整批只有一步撤销
    }

    [Fact]
    public async Task RunGradingAsync_CorrectnessMode_ClearsShowScore()
    {
        var (batch, p1, _, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, q, _) => Task.FromResult(FakeGradingEngine.Correct(q)));

        await vm.RunGradingAsync(Template(GradingScoreMode.Correctness), engine, Settings, null, CancellationToken.None);

        var grading = batch.GradingsOf(p1.Id);
        Assert.NotNull(grading);
        Assert.All(grading!.Values, r => Assert.False(r.ShowScore));
    }

    [Fact]
    public async Task RunGradingAsync_SendsCroppedRegionAndTemplateAnswerSource()
    {
        var (batch, _, _, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, q, _) => Task.FromResult(FakeGradingEngine.Correct(q)));
        var template = Template() with { AnswerSource = GradingAnswerSource.AiSolved };

        await vm.RunGradingAsync(template, engine, Settings, null, CancellationToken.None);

        Assert.Equal(4, engine.Sources.Count);
        Assert.All(engine.Sources, s => Assert.Equal(GradingAnswerSource.AiSolved, s));
        Assert.All(engine.Crops, crop =>
        {
            // 页面是 120×160；送进模型的必须是题目区域裁切图，不能是整页原图。
            Assert.InRange(crop.Width, 1, 119);
            Assert.InRange(crop.Height, 1, 159);
        });
    }

    // ----------------------------- 取消 / 鉴权 / 单题失败 -----------------------------

    [Fact]
    public async Task RunGradingAsync_CancelAfterSecondQuestion_WritesNothingAndReportsCancellation()
    {
        var (batch, p1, p2, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        using var cts = new CancellationTokenSource();
        var engine = new FakeGradingEngine((call, q, token) =>
        {
            if (call == 2) cts.Cancel();
            return Task.FromResult(FakeGradingEngine.Correct(q));
        });

        await vm.RunGradingAsync(Template(), engine, Settings, null, cts.Token);

        Assert.Equal(2, engine.CallCount);
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
        Assert.Contains("取消", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunGradingAsync_AuthRejection_AbortsWholeBatchWithoutWrite()
    {
        var (batch, p1, p2, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, _, _) =>
            Task.FromException<GradingResult>(new HomeworkException("批改服务拒绝：请检查 API key 或额度")));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(1, engine.CallCount); // 立即中止，不再发后续请求
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
        Assert.Contains("拒绝", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunGradingAsync_SingleQuestionFailure_OthersStillWritten()
    {
        var (batch, p1, p2, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((call, q, _) => call == 2
            ? Task.FromException<GradingResult>(new InvalidOperationException("模型返回了坏数据"))
            : Task.FromResult(FakeGradingEngine.Correct(q)));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(4, engine.CallCount);
        var g1 = batch.GradingsOf(p1.Id);
        var g2 = batch.GradingsOf(p2.Id);
        Assert.NotNull(g1);
        Assert.NotNull(g2);
        Assert.Equal(GradingVerdict.Correct, g1!["1"].Verdict);
        Assert.Equal(GradingVerdict.Unreadable, g1["2"].Verdict);
        Assert.True(g1["2"].NeedsManualReview);
        Assert.Equal(Q2Rect, g1["2"].Rect);
        Assert.Equal(5d, g1["2"].Score);
        Assert.Equal(GradingVerdict.Correct, g2!["1"].Verdict);
        Assert.Equal(GradingVerdict.Correct, g2["2"].Verdict);
        Assert.True(vm.CanUndo);
    }

    // ----------------------------- 范围与守卫 -----------------------------

    [Fact]
    public async Task RunGradingAsync_OnlyMatchedPages_AreGraded()
    {
        var (batch, p1, p2, _, _) = NewBatch();
        var unmatched = Add(batch, NewPng("c"));
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, q, _) => Task.FromResult(FakeGradingEngine.Correct(q)));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(4, engine.CallCount); // 未匹配页不送模型
        Assert.NotNull(batch.GradingsOf(p1.Id));
        Assert.NotNull(batch.GradingsOf(p2.Id));
        Assert.Null(batch.GradingsOf(unmatched.Id));
    }

    [Fact]
    public async Task RunGradingAsync_CommittedBatch_DoesNotRun()
    {
        var (batch, _, _, _, _) = NewBatch();
        batch.Commit();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new FakeGradingEngine((_, q, _) => Task.FromResult(FakeGradingEngine.Correct(q)));

        await vm.RunGradingAsync(Template(), engine, Settings, null, CancellationToken.None);

        Assert.Equal(0, engine.CallCount);
        Assert.Contains("已结束编辑", vm.StatusText, StringComparison.Ordinal);
    }
}
