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
/// todo 37 · AI 匹配（App/UI）：假 <see cref="IRosterMatchReader"/> 全链路。
/// 页与名单全用合成数据，不联网、不依赖真实模型；窗口接线与设置面板用源码扫描钉住
/// （与 <see cref="HomeworkGradingEntryWiringTests"/> 同一做法）。守护：默认关闭、
/// 走查零请求、只送框选裁片、不泄凭据。
/// </summary>
public sealed class HomeworkAiMatchingTests : IDisposable
{
    private const string SentinelKey = "sk-ai-match-sentinel-37b2";
    private const string BaseUrl = "https://matcher.example.test/v1";
    private const string Model = "vision-match-test";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "ai-match", Guid.NewGuid().ToString("N"));

    public HomeworkAiMatchingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    // ----------------------------- 假件与合成数据 -----------------------------

    /// <summary>按调用次序返回读数的假读取器；记录每次收到的裁片尺寸。</summary>
    private sealed class FakeRosterReader(Func<int, Task<RosterMatchReading>> behavior) : IRosterMatchReader
    {
        public int CallCount { get; private set; }

        /// <summary>每次调用收到的裁片尺寸，用来证明送出去的是框选裁片而不是整页。</summary>
        public List<(int Width, int Height)> Crops { get; } = [];

        public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
        {
            CallCount++;
            Crops.Add((crop.Width, crop.Height));
            return behavior(CallCount);
        }
    }

    /// <summary>收到请求就计数；不联网，便于断言「零请求」。</summary>
    private sealed class CountingHandler : HttpMessageHandler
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

    private sealed class ProgressCollector : IProgress<int>
    {
        public List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

    private string NewPng(string name)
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

    private static RosterMatchReading ExactReading(string name) =>
        new(name, null, 0.95d, false, null, "fake", DateTimeOffset.UtcNow);

    private static RosterMatchReading FuzzyReading(string raw) =>
        new(raw, null, 0.5d, false, null, "fake", DateTimeOffset.UtcNow);

    /// <summary>两名学生、两页未匹配页；不预框选区域（区域语义各测试自设）。</summary>
    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2, HomeworkStudent A, HomeworkStudent B) NewBatch()
    {
        var batch = HomeworkBatch.Create("AI匹配批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        var p1 = Add(batch, NewPng("a"));
        var p2 = Add(batch, NewPng("b"));
        return (batch, p1, p2, a, b);
    }

    /// <summary>姓名 / 学号区域：页顶半宽、高 0.08——裁片必须远小于整页（120×160）。</summary>
    private static readonly NormalizedRect NameRegion = new(0.1d, 0.05d, 0.5d, 0.08d);

    private static HomeworkPage PageOf(HomeworkBatch batch, HomeworkPage page) =>
        batch.Pages.Single(p => p.Id == page.Id);

    // ----------------------------- 主流程：精确 / 模糊 / 撤销 -----------------------------

    [Fact]
    public async Task RunAiMatchingAsync_ExactAndFuzzyMatch_WithOneUndoStep()
    {
        var (batch, p1, p2, a, b) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        // 第 1 页读到精确姓名「陈屿」→ 直接匹配；第 2 页读到「苏?晴」→ 模糊建议苏晚晴。
        var reader = new FakeRosterReader(call => Task.FromResult(
            call == 1 ? ExactReading("陈屿") : FuzzyReading("苏?晴")));
        var progress = new ProgressCollector();

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, progress, CancellationToken.None);

        Assert.Equal(2, reader.CallCount);
        Assert.Equal(b.Id, PageOf(batch, p1).StudentId);
        Assert.Null(PageOf(batch, p1).MatchSuggestion);
        Assert.Equal(a.Id, PageOf(batch, p2).StudentId);
        var suggestion = PageOf(batch, p2).MatchSuggestion;
        Assert.NotNull(suggestion);
        Assert.True(suggestion!.NeedsConfirmation);
        Assert.Contains("苏?晴", suggestion.Reason, StringComparison.Ordinal);
        Assert.Contains("苏晚晴", suggestion.Reason, StringComparison.Ordinal);
        Assert.Equal(new[] { 50, 100 }, progress.Values);
        Assert.Contains("直接匹配 1 页 · 待确认 1 页 · 未匹配 0 页", vm.StatusText, StringComparison.Ordinal);

        // 整次运行只有一步撤销；撤销把匹配与建议一起退回。
        Assert.True(vm.CanUndo);
        Assert.Equal("AI 匹配", vm.UndoLabel);
        vm.Undo();
        Assert.All(batch.Pages, p => Assert.Null(p.StudentId));
        Assert.All(batch.Pages, p => Assert.Null(p.MatchSuggestion));
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunAiMatchingAsync_EmptyReadings_PagesStayUnmatchedWithReason()
    {
        var (batch, p1, _, _, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromResult(RosterMatchReading.Empty("fake")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        var page = PageOf(batch, p1);
        Assert.Null(page.StudentId);
        var note = page.MatchSuggestion;
        Assert.NotNull(note);
        Assert.False(note!.NeedsConfirmation);
        Assert.Contains("人工匹配", note.Reason ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(0, vm.PendingAiMatchSuggestionCount);
        Assert.Contains("未匹配 2 页", vm.StatusText, StringComparison.Ordinal);
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task RunAiMatchingAsync_PerPageFailure_CountsUnmatchedAndKeepsBatch()
    {
        var (batch, p1, p2, _, b) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        // 第 1 页读取失败（非鉴权）：只记该页未匹配与原因，第 2 页继续。
        var reader = new FakeRosterReader(call => call == 1
            ? Task.FromException<RosterMatchReading>(new InvalidOperationException("bad model output"))
            : Task.FromResult(ExactReading("陈屿")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        Assert.Equal(2, reader.CallCount);
        Assert.Null(PageOf(batch, p1).StudentId);
        var note = PageOf(batch, p1).MatchSuggestion;
        Assert.NotNull(note);
        Assert.False(note!.NeedsConfirmation);
        Assert.Contains("AI 匹配", note.Reason ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(b.Id, PageOf(batch, p2).StudentId);
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task RunAiMatchingAsync_CancelMidRun_WritesNothingAndNoUndoStep()
    {
        var (batch, _, _, _, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        using var cts = new CancellationTokenSource();
        var reader = new FakeRosterReader(call =>
        {
            if (call == 2) cts.Cancel();
            return Task.FromResult(ExactReading("陈屿"));
        });

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, cts.Token);

        Assert.Equal(2, reader.CallCount);
        Assert.All(batch.Pages, p => Assert.Null(p.StudentId));
        Assert.All(batch.Pages, p => Assert.Null(p.MatchSuggestion));
        Assert.Contains("取消", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunAiMatchingAsync_AuthRejection_AbortsWholeBatchWithoutWrite()
    {
        var (batch, _, _, _, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromException<RosterMatchReading>(
            new HomeworkException("AI 匹配服务拒绝：请检查 API key 或额度")));

        await vm.RunAiMatchingAsync(
            reader, HomeworkGradingSettings.Default with { ApiKey = SentinelKey }, null, CancellationToken.None);

        Assert.Equal(1, reader.CallCount); // 立即中止，不再发后续请求
        Assert.All(batch.Pages, p => Assert.Null(p.StudentId));
        Assert.All(batch.Pages, p => Assert.Null(p.MatchSuggestion));
        Assert.Contains("拒绝", vm.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelKey, vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunAiMatchingAsync_SkipsMatchedPages_AndNeverRunsTwice()
    {
        var (batch, p1, _, a, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        batch.Match(p1.Id, a.Id); // 已匹配页不送模型
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromResult(ExactReading("陈屿")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        Assert.Equal(1, reader.CallCount);
        Assert.Equal(a.Id, PageOf(batch, p1).StudentId); // 已有匹配不被覆盖
        Assert.Null(PageOf(batch, p1).MatchSuggestion);
    }

    [Fact]
    public async Task RunAiMatchingAsync_NoRegion_DoesNotCallReader()
    {
        var (batch, _, _, _, _) = NewBatch(); // 未框选区域
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromResult(ExactReading("陈屿")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        Assert.Equal(0, reader.CallCount);
        Assert.Contains("框选匹配区域", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RunAiMatchingAsync_NoUnmatchedPages_DoesNotCallReader()
    {
        var (batch, p1, p2, a, b) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        batch.Match(p1.Id, a.Id);
        batch.Match(p2.Id, b.Id);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromResult(ExactReading("陈屿")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        Assert.Equal(0, reader.CallCount);
        Assert.Contains("没有待匹配的页", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAiMatchingAsync_CommittedBatch_DoesNotRun()
    {
        var (batch, p1, p2, a, b) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        batch.Match(p1.Id, a.Id);
        batch.Match(p2.Id, b.Id);
        batch.Commit();
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromResult(ExactReading("陈屿")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        Assert.Equal(0, reader.CallCount);
        Assert.Contains("已结束编辑", vm.StatusText, StringComparison.Ordinal);
    }

    // ----------------------------- 守护：只送框选裁片 -----------------------------

    [Fact]
    public async Task AiMatching_SendsOnlySelectedRegion()
    {
        var (batch, _, _, _, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        var reader = new FakeRosterReader(_ => Task.FromResult(ExactReading("陈屿")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        // 两页都送了模型，且每次送进去的都是这块裁片——不是整页原图（宽 120 / 高 160）。
        Assert.Equal(2, reader.Crops.Count);
        foreach (var crop in reader.Crops)
        {
            Assert.InRange(crop.Width, 40, 100);  // ≈ 0.512 × 120 ≈ 61
            Assert.InRange(crop.Height, 8, 40);   // ≈ 0.092 × 160 ≈ 15，远小于整页
        }
    }

    // ----------------------------- 按钮门槛与提示 -----------------------------

    [Fact]
    public void AiMatching_GatingAndTips()
    {
        var (batch, _, _, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);

        // 默认（AI 匹配关）→ 置灰，提示先打开开关。
        vm.ConfigureGrading(HomeworkGradingSettings.Default, []);
        Assert.False(vm.CanRunAiMatching);
        Assert.Contains("启用 AI 匹配", vm.AiMatchingTip, StringComparison.Ordinal);

        // 开关开了但没框选区域 → 提示先框选。
        vm.ConfigureGrading(HomeworkGradingSettings.Default with { AiMatchingEnabled = true }, []);
        Assert.False(vm.CanRunAiMatching);
        Assert.Contains("框选匹配区域", vm.AiMatchingTip, StringComparison.Ordinal);

        // 走界面路径框选区域后放开；提示写明只发送框选区域。
        vm.SelectPage(vm.PendingPages[0]);
        vm.StartMatchRegionSelection();
        Assert.True(vm.IsSelectingMatchRegion);
        vm.DraftMatchRegion = NameRegion;
        vm.ApplyMatchRegion();
        Assert.False(vm.IsSelectingMatchRegion);
        Assert.True(vm.HasMatchRegion);
        Assert.True(vm.CanRunAiMatching);
        Assert.Contains("只发送", vm.AiMatchingTip, StringComparison.Ordinal);
        Assert.Contains("不含题目与整页", vm.AiMatchingTip, StringComparison.Ordinal);
        Assert.Contains("已框选", vm.MatchRegionSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void AiMatching_ApplyRejectsMissingOrTinyDraft()
    {
        var (batch, _, _, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(vm.PendingPages[0]);

        vm.StartMatchRegionSelection();
        vm.ApplyMatchRegion(); // 没画框
        Assert.False(vm.HasMatchRegion);
        Assert.False(vm.CanRunAiMatching);
        Assert.Contains("框选", vm.StatusText, StringComparison.Ordinal);

        vm.DraftMatchRegion = new NormalizedRect(0.1, 0.1, 0.001, 0.1); // 太小
        vm.ApplyMatchRegion();
        Assert.False(vm.HasMatchRegion);
    }

    [Fact]
    public void AiMatching_NoPages_StaysDisabled()
    {
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        ws.ConfigureGrading(HomeworkGradingSettings.Default with { AiMatchingEnabled = true }, []);
        Assert.False(ws.CanRunAiMatching);
        Assert.Contains("还没有作业页", ws.AiMatchingTip, StringComparison.Ordinal);
    }

    // ----------------------------- 框选匹配区域入口（todo 40） -----------------------------

    [Fact]
    public void StartMatchRegionSelection_WithPagesAndNoSelection_SelectsFirstAndStarts()
    {
        // 复现用户反馈：导入页后默认不选页，直接点「框选匹配区域」要自动选中第一页（按
        // Index）并进入框选，而不是写一句「请先选择一页」就没反应。
        var (batch, p1, _, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        Assert.Null(vm.SelectedPage);
        Assert.True(vm.CanStartMatchRegion);
        Assert.Contains("在预览上框出姓名", vm.MatchRegionTip, StringComparison.Ordinal);

        vm.StartMatchRegionSelection();

        Assert.NotNull(vm.SelectedPage);
        Assert.Equal(p1.Id, vm.SelectedPage!.Id); // 第一页按 Index 排序
        Assert.True(vm.IsSelectingMatchRegion);
        Assert.Contains("框选", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void StartMatchRegionSelection_WithoutPages_DoesNotStart()
    {
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        Assert.False(ws.CanStartMatchRegion);
        Assert.Contains("先导入作业页", ws.MatchRegionTip, StringComparison.Ordinal);

        ws.StartMatchRegionSelection();

        Assert.False(ws.IsSelectingMatchRegion);
        Assert.Contains("先导入作业页", ws.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void StartMatchRegionSelection_CommittedBatch_DoesNotStart()
    {
        var (batch, p1, p2, a, b) = NewBatch();
        batch.Match(p1.Id, a.Id);
        batch.Match(p2.Id, b.Id);
        batch.Commit();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(vm.MatchedPages[0]); // 即使选了页，已提交也必须拒绝
        Assert.False(vm.CanStartMatchRegion);
        Assert.Contains("批次已结束编辑", vm.MatchRegionTip, StringComparison.Ordinal);

        vm.StartMatchRegionSelection();

        Assert.False(vm.IsSelectingMatchRegion);
        Assert.Contains("已结束编辑", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void MatchRegion_WindowBindsGateAndTip_AutoSelectsPage()
    {
        // 源码扫描：按钮绑定 CanStartMatchRegion / MatchRegionTip，禁用时悬浮也能看到提示。
        var axaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml"));
        Assert.Contains("IsEnabled=\"{Binding CanStartMatchRegion}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"{Binding MatchRegionTip}\"", axaml, StringComparison.Ordinal);

        // StartMatchRegionSelection 方法体：未选页时按 Index 自动选第一页；无页时提示先导入。
        var source = RepoRoot.Read(Path.Combine("src", "Homework.App", "BatchWorkspaceViewModel.cs"));
        var start = source.IndexOf("public void StartMatchRegionSelection()", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 StartMatchRegionSelection");
        var end = source.IndexOf("把草稿写回批次级匹配区域", start, StringComparison.Ordinal);
        Assert.True(end > start, "方法体边界定位失败");
        var body = source[start..end];
        Assert.Contains("SetSelectedPage", body, StringComparison.Ordinal);
        Assert.Contains("OrderBy(p => p.Page.Index)", body, StringComparison.Ordinal);
        Assert.Contains("先导入作业页", body, StringComparison.Ordinal);
    }

    // ----------------------------- 徽标与确认 -----------------------------

    [Fact]
    public async Task AiMatchSuggestion_BadgeTextAndReasonOnSuggestedPage()
    {
        var (batch, _, p2, a, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        // 第 1 页什么都没读到；第 2 页读到「苏?晴」→ 模糊建议苏晚晴（应交 1 页，容量充足）。
        var reader = new FakeRosterReader(call => Task.FromResult(
            call == 1 ? RosterMatchReading.Empty("fake") : FuzzyReading("苏?晴")));

        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        var row = vm.MatchedPages.Single(r => r.Id == p2.Id);
        Assert.True(row.HasAiMatchSuggestion);
        Assert.True(row.HasAiMatchNote);
        Assert.Equal($"AI 建议：{a.Name} · 待确认", row.AiMatchSuggestionText);
        Assert.Contains("苏?晴", row.AiMatchSuggestionReason, StringComparison.Ordinal);
        Assert.Contains("请确认", row.AiMatchSuggestionReason, StringComparison.Ordinal);

        vm.SelectPage(row);
        Assert.True(vm.HasSelectedPageAiMatchSuggestion);
        Assert.Contains("苏?晴", vm.SelectedPageAiMatchSuggestionReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmAiMatchSuggestion_ClearsFlagKeepsMatch_IsUndoable()
    {
        var (batch, _, p2, a, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        var vm = new BatchWorkspaceViewModel(batch);
        // 第 1 页不命中（空读数），第 2 页模糊命中苏晚晴；否则两页抢同一个名额，第二页会被
        // 「已交齐」双保险拦下，测不到待确认徽标。
        var reader = new FakeRosterReader(call => Task.FromResult(
            call == 1 ? RosterMatchReading.Empty("fake") : FuzzyReading("苏?晴")));
        await vm.RunAiMatchingAsync(reader, HomeworkGradingSettings.Default, null, CancellationToken.None);

        vm.SelectPage(vm.MatchedPages.Single(r => r.Id == p2.Id));
        vm.ConfirmAiMatchSuggestion();

        var page = PageOf(batch, p2);
        Assert.Null(page.MatchSuggestion);
        Assert.Equal(a.Id, page.StudentId); // 确认保留匹配
        Assert.Equal(0, vm.PendingAiMatchSuggestionCount);
        Assert.False(vm.HasSelectedPageAiMatchSuggestion);

        vm.Undo();
        var restored = PageOf(batch, p2);
        Assert.NotNull(restored.MatchSuggestion);
        Assert.True(restored.MatchSuggestion!.NeedsConfirmation);
        Assert.Equal(a.Id, restored.StudentId);
    }

    [Fact]
    public void PendingAiMatchSuggestionCount_CountsOnlyUnconfirmedSuggestions()
    {
        var (batch, p1, p2, _, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        Assert.Equal(0, vm.PendingAiMatchSuggestionCount);

        batch.SetMatchSuggestion(p1.Id, new PageMatchSuggestion(true, "AI 读到『苏?晴』，请确认。"));
        Assert.Equal(1, vm.PendingAiMatchSuggestionCount);

        batch.SetMatchSuggestion(p2.Id, new PageMatchSuggestion(false, "AI 没有读到姓名或学号，请人工匹配。"));
        Assert.Equal(1, vm.PendingAiMatchSuggestionCount); // 非待确认的备注不计数
    }

    [Fact]
    public void ManualMatchAndUnmatch_ClearAiSuggestion()
    {
        var (batch, _, p2, a, _) = NewBatch();
        batch.SetMatchSuggestion(p2.Id, new PageMatchSuggestion(true, "AI 读到『苏?晴』，请确认。"));
        var vm = new BatchWorkspaceViewModel(batch);

        // 手动取消匹配清空建议。
        vm.SelectPage(vm.PendingPages.Single(r => r.Id == p2.Id));
        vm.UnmatchSelected();
        var page = PageOf(batch, p2);
        Assert.Null(page.StudentId);
        Assert.Null(page.MatchSuggestion);

        // 手动匹配同样不带回建议标记。
        var studentRow = vm.Students.First(s => s.Id == a.Id);
        vm.MatchStudent(studentRow);
        Assert.Equal(a.Id, PageOf(batch, p2).StudentId);
        Assert.Null(PageOf(batch, p2).MatchSuggestion);
    }

    // ----------------------------- 设置面板 -----------------------------

    [Fact]
    public void GradingSettings_AiMatchingEnabled_RoundTripsThroughStore()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        var editor = new GradingSettingsViewModel(store);
        editor.Load();
        Assert.False(editor.AiMatchingEnabled); // 默认关闭

        editor.AiMatchingEnabled = true;
        editor.Save();

        var reloaded = new GradingSettingsViewModel(store);
        reloaded.Load();
        Assert.True(reloaded.AiMatchingEnabled);
        Assert.False(store.Load().DoublePass); // 界面外字段保持盘上原值
    }

    [Fact]
    public void SettingsSave_FlipsCanRunAiMatching()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        Assert.True(ws.Batch.TryAddPage(NewPng("p"), HomeworkPageKind.Image, 1, "h1",
            120, 160, out _, out _));
        ws.Batch.SetMatchRegion(NameRegion);
        ws.ConfigureGrading(store.Load(), []);
        Assert.False(ws.CanRunAiMatching);

        var editor = new GradingSettingsViewModel(store, onSaved: () => ws.ConfigureGrading(store.Load(), []));
        editor.Load();
        editor.AiMatchingEnabled = true;
        editor.BaseUrl = BaseUrl;
        editor.Model = Model;
        editor.ApiKey = SentinelKey;

        Assert.True(editor.Save());
        Assert.True(ws.CanRunAiMatching); // 保存回调刷新了工作区门槛
    }

    [Fact]
    public void SettingsPanel_HasAiMatchingCheckbox()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml"));
        Assert.Contains("启用 AI 匹配", xaml, StringComparison.Ordinal);
        Assert.Contains("AiMatchingEnabled", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Style Selector=", xaml, StringComparison.Ordinal);
    }

    // ----------------------------- 装配点 -----------------------------

    [Fact]
    public void AiMatching_CreateRosterReader_NoopUnlessEnabledAndComplete()
    {
        var handler = new CountingHandler();
        Assert.IsType<NoopGradingEngine>(
            HomeworkGradingWiring.CreateRosterReader(false, HomeworkGradingSettings.Default, handler));

        var enabledNoKey = HomeworkGradingSettings.Default with
        {
            AiMatchingEnabled = true, BaseUrl = BaseUrl, Model = Model,
        };
        Assert.IsType<NoopGradingEngine>(HomeworkGradingWiring.CreateRosterReader(false, enabledNoKey, handler));

        var complete = enabledNoKey with { ApiKey = SentinelKey };
        Assert.IsType<HttpGradingEngine>(HomeworkGradingWiring.CreateRosterReader(false, complete, handler));

        // 走查永远 Noop：即使本机偏好全填齐。
        Assert.IsType<NoopGradingEngine>(HomeworkGradingWiring.CreateRosterReader(true, complete, handler));
    }

    // ----------------------------- 守护 -----------------------------

    [Fact]
    public void AiMatching_DefaultsToOff()
    {
        Assert.False(HomeworkGradingSettings.Default.AiMatchingEnabled);

        // 空目录（没有 grading-settings.json）加载出来也必须是关。
        using var dir = new TempDir();
        Assert.False(new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector())
            .Load().AiMatchingEnabled);

        // 未配置设置的工作区恒置灰。
        var (batch, _, _, _, _) = NewBatch();
        batch.SetMatchRegion(NameRegion);
        Assert.False(new BatchWorkspaceViewModel(batch).CanRunAiMatching);
    }

    [Fact]
    public async Task AiMatching_WalkthroughZeroRequests()
    {
        // 走查（截图通道）即使本机偏好写着 AiMatchingEnabled=true 且凭据齐全，
        // 装配点也必须给出 Noop：读取全程一条请求都不发。
        var handler = new CountingHandler();
        var complete = HomeworkGradingSettings.Default with
        {
            AiMatchingEnabled = true, Enabled = true,
            BaseUrl = BaseUrl, Model = Model, ApiKey = SentinelKey,
        };

        var reader = HomeworkGradingWiring.CreateRosterReader(isWalkthrough: true, complete, handler);
        Assert.IsType<NoopGradingEngine>(reader);

        var reading = await reader.ReadAsync(new SKBitmap(61, 15), CancellationToken.None);
        Assert.Null(reading.Name);
        Assert.Null(reading.StudentNumber);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void AiMatching_DoesNotLogSecrets()
    {
        // AI 匹配新增面（装配点 / 工作区 VM / 窗口）不得写日志，更不得把 ApiKey 插值进字符串。
        string[] logApis = ["Console.", "Debug.", "Trace.", "ILogger"];
        var surface = new[]
        {
            (Path.Combine("src", "Homework.App", "Grading", "HomeworkGradingWiring.cs"),
                RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "HomeworkGradingWiring.cs"))),
            (Path.Combine("src", "Homework.App", "BatchWorkspaceViewModel.cs"),
                RepoRoot.Read(Path.Combine("src", "Homework.App", "BatchWorkspaceViewModel.cs"))),
            (Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"),
                RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"))),
        };

        var offenders = new List<string>();
        foreach (var (path, text) in surface)
        {
            foreach (var api in logApis)
                if (text.Contains(api, StringComparison.Ordinal))
                    offenders.Add($"{path} 含日志 API「{api}」");

            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Contains("ApiKey}", StringComparison.Ordinal))
                    offenders.Add($"{path} 疑似把 ApiKey 插值进字符串：{trimmed}");
            }
        }

        Assert.True(offenders.Count == 0,
            "AI 匹配面不得写日志或泄露凭据：" + string.Join("；", offenders));
    }

    // ----------------------------- 窗口接线（源码扫描） -----------------------------

    [Fact]
    public void WindowWiring_ExposesAiMatchingEntries()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml"));
        Assert.Contains("Content=\"AI 匹配\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnRunAiMatching", xaml, StringComparison.Ordinal);
        Assert.Contains("CanRunAiMatching", xaml, StringComparison.Ordinal);
        Assert.Contains("AiMatchingTip", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"框选匹配区域\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnStartMatchRegionSelection", xaml, StringComparison.Ordinal);
        Assert.Contains("OnApplyMatchRegion", xaml, StringComparison.Ordinal);
        Assert.Contains("IsSelectingMatchRegion", xaml, StringComparison.Ordinal);
        Assert.Contains("DraftMatchRegion", xaml, StringComparison.Ordinal);
        Assert.Contains("ShowMatchRegionOverlay", xaml, StringComparison.Ordinal);
        Assert.Contains("MatchRegionSummary", xaml, StringComparison.Ordinal);
        Assert.Contains("确认 AI 建议", xaml, StringComparison.Ordinal);
        Assert.Contains("OnConfirmAiMatchSuggestion", xaml, StringComparison.Ordinal);
        Assert.Contains("HasAiMatchNote", xaml, StringComparison.Ordinal);
        Assert.Contains("HasSelectedPageAiMatchSuggestion", xaml, StringComparison.Ordinal);
        Assert.Contains("AiMatchSuggestionText", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowWiring_ConfirmsSpendAndPendingSuggestions()
    {
        var window = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("HomeworkGradingWiring.CreateRosterReader", window, StringComparison.Ordinal);
        Assert.Contains("AI 匹配将只发送老师框选的姓名/学号区域", window, StringComparison.Ordinal);
        Assert.Contains("PendingAiMatchSuggestionCount", window, StringComparison.Ordinal);
        Assert.Contains("AI 建议匹配未确认", window, StringComparison.Ordinal);
    }
}
