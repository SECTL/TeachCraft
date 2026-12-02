using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 复核模式（DoublePass）的编排语义：开启时每题调两次引擎，判定或归一化作答不一致
/// 就保留第一次判定并置 Unstable；关闭时每题只调一次，与单次批改完全一致。
/// 全部注入脚本化假引擎与合成 PNG，不联网、不依赖真实模型。全部使用合成姓名与虚构题面。
/// </summary>
public sealed class HomeworkGradingDoublePassTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-double-pass", Guid.NewGuid().ToString("N"));

    public HomeworkGradingDoublePassTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    // ----------------------------- 脚本化假引擎与合成文件 -----------------------------

    /// <summary>按「该题第几次调用」返回脚本结果，并统计总调用次数，用来钉死 1 倍 / 2 倍调用量。</summary>
    private sealed class ScriptedGradingEngine : IGradingEngine
    {
        private readonly Func<GradingQuestion, int, GradingResult> _script;
        private readonly Dictionary<string, int> _callsPerQuestion = [];

        public ScriptedGradingEngine(Func<GradingQuestion, int, GradingResult> script) => _script = script;

        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            _callsPerQuestion.TryGetValue(question.Id, out var nth);
            nth++;
            _callsPerQuestion[question.Id] = nth;
            token.ThrowIfCancellationRequested();
            return Task.FromResult(_script(question, nth));
        }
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

    private static GradingTemplate Template() =>
        new(Guid.NewGuid(), "批改模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Correctness,
            [
                new GradingQuestion("1", "第一题", Q1Rect, "3", 5d),
                new GradingQuestion("2", "第二题", Q2Rect, "4", 5d),
            ]);

    private static HomeworkGradingSettings SinglePassSettings =>
        HomeworkGradingSettings.Default with { MaxEdge = 4000, RegionMargin = 0.006 };

    private static HomeworkGradingSettings DoublePassSettings =>
        HomeworkGradingSettings.Default with { MaxEdge = 4000, RegionMargin = 0.006, DoublePass = true };

    /// <summary>两页分别匹配两名学生，均处于编辑态；pageCount=1 时只有第一页参与批改。</summary>
    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2) NewBatch(int pageCount = 2)
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        var p1 = Add(batch, NewPng("a"));
        var p2 = Add(batch, NewPng("b"));
        batch.Match(p1.Id, a.Id);
        if (pageCount > 1) batch.Match(p2.Id, b.Id);
        return (batch, p1, p2);
    }

    private static GradingResult Result(GradingQuestion question, GradingVerdict verdict, string? answer) =>
        new(verdict, answer, question.Answer, null, 0.9d, null, "fake",
            DateTimeOffset.UtcNow, question.Rect, question.Score);

    private static void AssertUnstableAll(IReadOnlyDictionary<string, GradingResult>? grading, bool unstable)
    {
        Assert.NotNull(grading);
        Assert.Equal(2, grading!.Count);
        Assert.All(grading.Values, r => Assert.Equal(unstable, r.Unstable));
    }

    // ----------------------------- 复核模式 -----------------------------

    [Fact]
    public async Task RunGradingAsync_DoublePass_DisagreementKeepsFirstVerdictAndMarksUnstable()
    {
        // 单页批次：脚本按「该题第几次调用」返回结果，此时第几次就是第几遍。
        // 第 1 题第一次对第二次错，第 2 题第一次错第二次对：两个方向都必须保留第一次判定。
        var (batch, p1, _) = NewBatch(1);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new ScriptedGradingEngine((q, nth) => q.Id == "1"
            ? nth == 1 ? Result(q, GradingVerdict.Correct, "作答一") : Result(q, GradingVerdict.Incorrect, "作答二")
            : nth == 1 ? Result(q, GradingVerdict.Incorrect, "作答三") : Result(q, GradingVerdict.Correct, "作答四"));

        await vm.RunGradingAsync(Template(), engine, DoublePassSettings, null, CancellationToken.None);

        Assert.Equal(4, engine.CallCount); // 1 页 × 2 题 × 2 遍
        var g1 = batch.GradingsOf(p1.Id);
        Assert.NotNull(g1);
        Assert.Equal(GradingVerdict.Correct, g1!["1"].Verdict); // 保留第一次判定，不是第二次
        Assert.Equal("作答一", g1["1"].StudentAnswer); // 第一次的内容原样保留
        Assert.Equal(GradingVerdict.Incorrect, g1["2"].Verdict); // 反方向同样保留第一次
        Assert.Equal("作答三", g1["2"].StudentAnswer);
        AssertUnstableAll(g1, unstable: true);

        // 整批仍只有一个撤销步。
        Assert.True(vm.CanUndo);
        Assert.Equal("AI 批改", vm.UndoLabel);
        vm.Undo();
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunGradingAsync_DoublePass_AgreeingResults_KeepFirstAndNotUnstable()
    {
        var (batch, p1, p2) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new ScriptedGradingEngine((q, _) => Result(q, GradingVerdict.Correct, "作答"));

        await vm.RunGradingAsync(Template(), engine, DoublePassSettings, null, CancellationToken.None);

        Assert.Equal(8, engine.CallCount);
        AssertUnstableAll(batch.GradingsOf(p1.Id), unstable: false);
        AssertUnstableAll(batch.GradingsOf(p2.Id), unstable: false);
        Assert.Equal(GradingVerdict.Correct, batch.GradingsOf(p1.Id)!["1"].Verdict);
        Assert.Equal(GradingVerdict.Correct, batch.GradingsOf(p2.Id)!["2"].Verdict);
    }

    // ----------------------------- 单次批改不受影响 -----------------------------

    [Fact]
    public async Task RunGradingAsync_SinglePass_CallsEngineExactlyOncePerQuestion()
    {
        var (batch, p1, p2) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new ScriptedGradingEngine((q, _) => Result(q, GradingVerdict.Correct, "作答"));

        await vm.RunGradingAsync(Template(), engine, SinglePassSettings, null, CancellationToken.None);

        Assert.Equal(4, engine.CallCount); // 2 页 × 2 题 × 1 次，不是两倍
        AssertUnstableAll(batch.GradingsOf(p1.Id), unstable: false);
        AssertUnstableAll(batch.GradingsOf(p2.Id), unstable: false);
        Assert.Equal(GradingVerdict.Correct, batch.GradingsOf(p1.Id)!["1"].Verdict);
        Assert.Equal(GradingVerdict.Correct, batch.GradingsOf(p2.Id)!["2"].Verdict);
        Assert.True(vm.CanUndo);
        vm.Undo();
        Assert.Null(batch.GradingsOf(p1.Id));
        Assert.Null(batch.GradingsOf(p2.Id));
        Assert.False(vm.CanUndo);
    }

    // ----------------------------- 归一化作答比较 -----------------------------

    [Fact]
    public async Task RunGradingAsync_DoublePass_AnswerDiffers_MarksUnstable()
    {
        // 单页批次：每题两次调用的作答不同（3 与 4），判定一致也必须标 Unstable。
        var (batch, p1, _) = NewBatch(1);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new ScriptedGradingEngine((q, nth) => nth == 1
            ? Result(q, GradingVerdict.Correct, "3")
            : Result(q, GradingVerdict.Correct, "4")); // 判定一致、作答不同

        await vm.RunGradingAsync(Template(), engine, DoublePassSettings, null, CancellationToken.None);

        Assert.Equal(4, engine.CallCount);
        var g1 = batch.GradingsOf(p1.Id);
        Assert.NotNull(g1);
        Assert.All(g1!.Values, r => Assert.True(r.Unstable));
        Assert.Equal(GradingVerdict.Correct, g1["1"].Verdict);
        Assert.Equal("3", g1["1"].StudentAnswer); // 保留第一次作答
    }

    [Fact]
    public async Task RunGradingAsync_DoublePass_AnswerDiffersOnlyInTrimOrCase_NotUnstable()
    {
        // 单页批次：第 1 题两遍只差首尾空白，第 2 题只差大小写：归一化后一致，不得误标 Unstable。
        var (batch, p1, _) = NewBatch(1);
        var vm = new BatchWorkspaceViewModel(batch);
        var engine = new ScriptedGradingEngine((q, nth) => q.Id == "1"
            ? Result(q, GradingVerdict.Correct, nth == 1 ? " 4 " : "4")
            : Result(q, GradingVerdict.Correct, nth == 1 ? "Abc" : "aBc"));

        await vm.RunGradingAsync(Template(), engine, DoublePassSettings, null, CancellationToken.None);

        Assert.Equal(4, engine.CallCount);
        AssertUnstableAll(batch.GradingsOf(p1.Id), unstable: false);
    }
}
