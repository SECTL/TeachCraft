using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 43 · 待人工审查面板重排（用户反馈「一字丑」）。
/// 头部文案随筛选切换：未筛选「待处理 · 共 N 页」+ PAGES 小标，筛选后「待人工审查 · 共 N 题」+ REVIEW 小标；
/// 队列行卡片化（题号徽标 + 学生名 + 右箭头），滚动条留白不再压住文字。
/// VM 契约用合成批次钉住；布局契约走仓库既有的源码扫描边界（<see cref="RepoRoot.Read"/>）。
/// </summary>
public sealed class HomeworkReviewPanelTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "review-panel", Guid.NewGuid().ToString("N"));

    public HomeworkReviewPanelTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private static readonly NormalizedRect Rect = new(0.1d, 0.1d, 0.2d, 0.2d);

    private static GradingResult Result(
        GradingVerdict verdict = GradingVerdict.Correct,
        string? student = "3",
        string? correct = "3",
        string? model = null,
        double? confidence = 0.9d,
        string? reason = null,
        bool unstable = false,
        bool needsReview = false,
        string? reviewReason = null,
        string? teacherNote = null,
        bool isManual = false) =>
        new(verdict, student, correct, model, confidence, reason, "fake", DateTimeOffset.UtcNow,
            Rect, 5d, Unstable: unstable, NeedsManualReview: needsReview, ReviewReason: reviewReason,
            TeacherNote: teacherNote, IsManual: isManual);

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        File.WriteAllText(path, "x");
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            120, 160, out var page, out var error), error);
        return page!;
    }

    /// <summary>两页分别匹配两名学生，页处于编辑态（用于人工审查队列）。</summary>
    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2) NewBatch()
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        var p1 = Add(batch, NewSource("a"));
        var p2 = Add(batch, NewSource("b"));
        batch.Match(p1.Id, a.Id);
        batch.Match(p2.Id, b.Id);
        return (batch, p1, p2);
    }

    /// <summary>一名学生 + 两张未匹配页（用于待处理计数与匹配联动）。</summary>
    private (HomeworkBatch Batch, HomeworkStudent Student) NewPendingBatch()
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [a]);
        Add(batch, NewSource("a"));
        Add(batch, NewSource("b"));
        return (batch, a);
    }

    private static Dictionary<string, GradingResult> Grading(params (string Id, GradingResult Result)[] items)
    {
        var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (id, result) in items) dict[id] = result;
        return dict;
    }

    private static PageItemViewModel PageOf(BatchWorkspaceViewModel vm, Guid pageId) =>
        vm.MatchedPages.Single(p => p.Id == pageId);

    private static string WindowXaml() =>
        RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml"));

    private static string AppXaml() =>
        RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml"));

    private static int IndexOfOrFail(string text, string needle, string what)
    {
        var at = text.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(at >= 0, $"找不到{what}（{needle}）。");
        return at;
    }

    // ----------------------------- 头部文案随筛选切换 -----------------------------

    [Fact]
    public void LeftHeader_Unfiltered_ShowsPendingPageCount()
    {
        var (batch, _) = NewPendingBatch();
        var vm = new BatchWorkspaceViewModel(batch);

        Assert.Equal("待处理 · 共 2 页", vm.LeftHeader);
    }

    [Fact]
    public void LeftHeader_Filtered_ShowsManualReviewQuestionCount()
    {
        var (batch, p1, p2) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("1", Result(GradingVerdict.Unreadable, needsReview: true, reviewReason: "看不清")),
            ("2", Result())));
        batch.SetGrading(p2.Id, Grading(("1", Result(GradingVerdict.Unreadable, needsReview: true, reviewReason: "低置信度"))));
        var vm = new BatchWorkspaceViewModel(batch);

        vm.ShowOnlyNeedsManualReview = true;

        Assert.Equal("待人工审查 · 共 2 题", vm.LeftHeader);

        vm.ShowOnlyNeedsManualReview = false;

        Assert.Equal("待处理 · 共 0 页", vm.LeftHeader);
    }

    [Fact]
    public void FilterToggle_RaisesLeftHeader()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(("1", Result(needsReview: true, reviewReason: "看不清"))));
        var vm = new BatchWorkspaceViewModel(batch);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.ShowOnlyNeedsManualReview = true;

        Assert.Contains(nameof(BatchWorkspaceViewModel.LeftHeader), raised);
    }

    [Fact]
    public void LeftHeaderEyebrow_SwitchesPagesAndReview()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(("1", Result(needsReview: true, reviewReason: "看不清"))));
        var vm = new BatchWorkspaceViewModel(batch);

        Assert.Equal("PAGES", vm.LeftHeaderEyebrow);

        vm.ShowOnlyNeedsManualReview = true;

        Assert.Equal("REVIEW", vm.LeftHeaderEyebrow);
    }

    [Fact]
    public void FilterToggle_RaisesLeftHeaderEyebrow()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(("1", Result(needsReview: true, reviewReason: "看不清"))));
        var vm = new BatchWorkspaceViewModel(batch);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.ShowOnlyNeedsManualReview = true;
        vm.ShowOnlyNeedsManualReview = false;

        Assert.Equal(2, raised.Count(n => n == nameof(BatchWorkspaceViewModel.LeftHeaderEyebrow)));
    }

    [Fact]
    public void QueueItem_SplitsOwnerAndQuestionLabel()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("1", Result(GradingVerdict.Unreadable, needsReview: true, reviewReason: "看不清")),
            ("2", Result())));
        var vm = new BatchWorkspaceViewModel(batch);

        var item = vm.ManualReviewQueue.Single();

        Assert.Equal(p1.Id, item.PageId);
        Assert.Equal("1", item.QuestionId);
        Assert.Equal("苏晚晴", item.Owner);
        Assert.Equal("第 1 题", item.QuestionLabel);
        Assert.Equal("苏晚晴 · 第 1 题", item.Display);
        Assert.Equal("看不清", item.Reason);
    }

    [Fact]
    public void QueueRebuild_UpdatesFilteredLeftHeaderCount()
    {
        var (batch, p1, p2) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("1", Result(needsReview: true, reviewReason: "看不清")),
            ("2", Result())));
        batch.SetGrading(p2.Id, Grading(("1", Result(needsReview: true, reviewReason: "低置信度"))));
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ShowOnlyNeedsManualReview = true;
        vm.SelectPage(PageOf(vm, p1.Id));
        Assert.Equal("待人工审查 · 共 2 题", vm.LeftHeader);

        vm.OverrideVerdict("1", GradingVerdict.Correct);

        Assert.Single(vm.ManualReviewQueue);
        Assert.Equal("待人工审查 · 共 1 题", vm.LeftHeader);
    }

    [Fact]
    public void MatchingPage_RaisesLeftHeader_WithNewPendingCount()
    {
        var (batch, student) = NewPendingBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        Assert.Equal("待处理 · 共 2 页", vm.LeftHeader);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectPage(vm.VisiblePages[0]);
        vm.MatchStudent(vm.Students.Single(s => s.Id == student.Id));

        Assert.Equal("待处理 · 共 1 页", vm.LeftHeader);
        Assert.Contains(nameof(BatchWorkspaceViewModel.LeftHeader), raised);
    }

    // ----------------------------- 队列卡片行与滚动条留白（源码扫描） -----------------------------

    [Fact]
    public void WindowXaml_QueueRows_AreCardsWithScrollbarGap()
    {
        var xaml = WindowXaml();
        var queueAt = IndexOfOrFail(xaml, "IsVisible=\"{Binding HasManualReviewQueue}\"", "待人工审查队列");
        var viewerStart = xaml.LastIndexOf("<ScrollViewer", queueAt, StringComparison.Ordinal);
        Assert.True(viewerStart >= 0, "找不到队列 ScrollViewer 开标签。");
        var viewerEnd = IndexOfOrFail(xaml[queueAt..], ">", "队列 ScrollViewer 开标签结束") + queueAt;
        var viewer = xaml[viewerStart..(viewerEnd + 1)];

        Assert.Contains("MaxHeight=\"240\"", viewer, StringComparison.Ordinal);
        Assert.Contains("Padding=\"0,0,2,0\"", viewer, StringComparison.Ordinal);
        Assert.Contains("VerticalScrollBarVisibility=\"Auto\"", viewer, StringComparison.Ordinal);

        // 队列行是卡片按钮：保留跳转布线（Button + Tag + Click），右侧留白让滚动条不压文字。
        var rowAt = IndexOfOrFail(xaml, "Classes=\"review-row\"", "review-row 卡片行");
        Assert.True(rowAt > queueAt, "review-row 必须出现在待人工审查队列里。");
        var rowEnd = IndexOfOrFail(xaml[rowAt..], ">", "review-row 开标签结束") + rowAt;
        var row = xaml[rowAt..(rowEnd + 1)];
        Assert.Contains("Margin=\"0,0,6,0\"", row, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnJumpManualReview\"", row, StringComparison.Ordinal);
        Assert.Contains("Tag=\"{Binding}\"", row, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"{Binding Reason}\"", row, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowXaml_HeaderEyebrow_BindsLeftHeaderEyebrow()
    {
        var xaml = WindowXaml();
        var headerAt = IndexOfOrFail(xaml, "Text=\"{Binding LeftHeader}\"", "待处理区头部标题");
        var headEnd = IndexOfOrFail(xaml[headerAt..], "</Grid>", "头部标题行结束") + headerAt;

        Assert.Contains("Text=\"{Binding LeftHeaderEyebrow}\"", xaml[headerAt..headEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void WindowXaml_FilteredQueue_HasSectionTitleWithCountChip()
    {
        var xaml = WindowXaml();

        // 旧的孤行 helper（共 N 题待审查）被小节标题 + 计数徽标取代，不得重复出现。
        Assert.DoesNotContain(
            "Text=\"{Binding ManualReviewSummary}\" Classes=\"helper\"", xaml, StringComparison.Ordinal);
        var titleAt = IndexOfOrFail(xaml, "Text=\"待人工审查\" Classes=\"section-title\"", "待人工审查小节标题");
        var chipAt = IndexOfOrFail(xaml[titleAt..], "Classes=\"badge review\"", "待人工审查计数徽标") + titleAt;
        var chipEnd = IndexOfOrFail(xaml[chipAt..], "</Border>", "计数徽标结束") + chipAt;
        Assert.Contains("Text=\"{Binding ManualReviewSummary}\"", xaml[chipAt..chipEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void AppStyles_DefineGlobalReviewRowStyle()
    {
        var app = AppXaml();
        Assert.Contains("<Style Selector=\"Button.review-row\">", app, StringComparison.Ordinal);
        Assert.Contains(
            "<Style Selector=\"Button.review-row:pointerover /template/ ContentPresenter#PART_ContentPresenter\">",
            app, StringComparison.Ordinal);
        Assert.Contains(
            "<Style Selector=\"Button.review-row:pressed /template/ ContentPresenter#PART_ContentPresenter\">",
            app, StringComparison.Ordinal);
    }

    [Fact]
    public void HomeworkXaml_DefinesNoLocalReviewRowStyle()
    {
        foreach (var (path, text) in RepoRoot.ReadAll(Path.Combine("src", "Homework.App"), ".axaml"))
            Assert.True(!text.Contains("<Style Selector=\"Button.review-row\"", StringComparison.Ordinal),
                $"{path} 不得定义局部 review-row 样式（全局样式在 App.axaml）。");
    }
}
