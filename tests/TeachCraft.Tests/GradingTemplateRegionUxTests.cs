using Avalonia;
using Homework.App;
using Homework.App.Controls;
using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 32 · 模板编辑器框选体验：连续多框、框后即填题号、大题 / 小题分组、画布全区域总览。
/// 全部走 ViewModel 公共入口与 XAML 接线断言（XAML 无渲染测试通道，接线沿用仓库既有的源码扫描范式）；
/// 存储只走 Noop / 临时目录，不碰本机真实模板。
/// </summary>
public sealed class GradingTemplateRegionUxTests
{
    private sealed class TempStore : IDisposable
    {
        public TempStore()
        {
            Root = Path.Combine(Path.GetTempPath(), "tc-grading-regionux-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Root);
            Store = new FileGradingTemplateStore(Root);
        }

        public string Root { get; }
        public FileGradingTemplateStore Store { get; }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(Root, recursive: true); }
            catch (IOException) { /* 临时目录清理失败不影响测试结论 */ }
        }
    }

    private static NormalizedRect Rect(double x = 0.1) => new(x, 0.1, 0.2, 0.1);

    private static GradingTemplateViewModel Editor(IGradingTemplateStore? store = null) =>
        new(store ?? new NoopGradingTemplateStore());

    /// <summary>模拟一次完整的「开始框选 → 填题号 → 拖出草稿 → 添加区域」操作。</summary>
    private static void FrameAndAdd(GradingTemplateViewModel vm, string id, double x = 0.1)
    {
        vm.StartRegionSelection();
        vm.PendingRegionId = id;
        vm.DraftRect = Rect(x);
        vm.ApplyDraftRegion();
    }

    // ------------------------------ ① 连续框选 ------------------------------

    [Fact]
    public void ApplyDraftRegion_KeepsSelectingMode_ClearsDraft_AndAdvancesPendingId()
    {
        var vm = Editor();

        vm.StartRegionSelection();
        vm.DraftRect = Rect(0.1);
        vm.ApplyDraftRegion();

        Assert.Single(vm.Questions);
        Assert.Equal("1", vm.Questions[0].Id);
        // todo 32 ①：加完一个区域保持框选模式，草稿清空、题号顺延，紧接着画下一题。
        Assert.True(vm.IsSelectingRegion);
        Assert.Null(vm.DraftRect);
        Assert.Equal("2", vm.PendingRegionId);

        vm.DraftRect = Rect(0.5);
        vm.ApplyDraftRegion();

        Assert.Equal(2, vm.Questions.Count);
        Assert.Equal("2", vm.Questions[1].Id);
        Assert.True(vm.IsSelectingRegion);
        Assert.Null(vm.DraftRect);
    }

    [Fact]
    public void FinishRegionSelection_ExitsMode_ClearsDraft_AndStartPrefillsNextId()
    {
        var vm = Editor();
        FrameAndAdd(vm, "1");
        vm.DraftRect = Rect(0.5);

        vm.FinishRegionSelection();

        Assert.False(vm.IsSelectingRegion);
        Assert.Null(vm.DraftRect);
        Assert.Single(vm.Questions);

        // 退出后再点「开始框选」：预填智能续号，之后的新框接着 2 编。
        vm.StartRegionSelection();
        Assert.True(vm.IsSelectingRegion);
        Assert.Equal("2", vm.PendingRegionId);
    }

    // ------------------------------ ② 框后即填题号 ------------------------------

    [Fact]
    public void StartRegionSelection_PrefillsPendingId_WithSmartNextId()
    {
        var vm = Editor();
        Assert.Equal("1", vm.PendingRegionId); // 新模板一打开就有智能预填

        vm.AddRegion(Rect(0.1), "2");
        vm.StartRegionSelection();

        Assert.Equal("3", vm.PendingRegionId); // 末号是纯整数 → 递增大题
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1a")]
    [InlineData("1.")]
    [InlineData("a1")]
    public void ApplyDraftRegion_WithInvalidId_RejectsAndKeepsDraft(string id)
    {
        var vm = Editor();
        vm.StartRegionSelection();
        vm.PendingRegionId = id;
        vm.DraftRect = Rect(0.1);

        vm.ApplyDraftRegion();

        Assert.Empty(vm.Questions);
        Assert.NotNull(vm.DraftRect); // 草稿保留，改完题号可以直接再点
        Assert.True(vm.IsSelectingRegion);
        Assert.Contains("题号", vm.StatusText);
        Assert.Contains("格式", vm.StatusText);
        Assert.Contains(id, vm.StatusText);
    }

    [Fact]
    public void ApplyDraftRegion_WithEmptyId_RejectsAndKeepsDraft()
    {
        var vm = Editor();
        vm.StartRegionSelection();
        vm.PendingRegionId = "   ";
        vm.DraftRect = Rect(0.1);

        vm.ApplyDraftRegion();

        Assert.Empty(vm.Questions);
        Assert.NotNull(vm.DraftRect);
        Assert.True(vm.IsSelectingRegion);
        Assert.Contains("题号", vm.StatusText);
    }

    [Fact]
    public void ApplyDraftRegion_WithDuplicateId_RejectsAndKeepsDraft()
    {
        var vm = Editor();
        vm.AddRegion(Rect(0.1), "15");
        vm.StartRegionSelection();
        vm.PendingRegionId = "15";
        vm.DraftRect = Rect(0.5);

        vm.ApplyDraftRegion();

        Assert.Single(vm.Questions);
        Assert.NotNull(vm.DraftRect);
        Assert.True(vm.IsSelectingRegion);
        Assert.Contains("已存在", vm.StatusText);
        Assert.Contains("15", vm.StatusText);
    }

    [Theory]
    [InlineData("15")]
    [InlineData("2.1")]
    [InlineData(" 15 ")]
    public void ApplyDraftRegion_WithWellFormedId_AddsTrimmedRow_AndSelectsIt(string id)
    {
        var vm = Editor();
        FrameAndAdd(vm, id);

        var row = Assert.Single(vm.Questions);
        Assert.Equal(id.Trim(), row.Id);
        Assert.Same(row, vm.SelectedQuestion);
        Assert.Null(vm.DraftRect);
        Assert.True(vm.IsSelectingRegion);
    }

    [Fact]
    public void ApplyDraftRegion_AdvancesPendingId_ToNextSubQuestion()
    {
        var vm = Editor();
        FrameAndAdd(vm, "2.1");

        Assert.Equal("2.2", vm.PendingRegionId); // 末号带点 → 递增小问
        Assert.True(vm.IsSelectingRegion);
    }

    // ------------------------------ ③ 智能续号 ------------------------------

    [Theory]
    [InlineData("1.3", "1.4")]
    [InlineData("1.9", "1.10")]
    [InlineData("2", "3")]
    [InlineData("1.10", "1.11")]
    public void AutoId_ContinuesMinorAndMajorNumbering(string existingId, string expected)
    {
        var vm = Editor();
        vm.AddRegion(Rect(0.1), existingId);

        var next = vm.AddRegion(Rect(0.5)); // 未给题号 → 智能续号

        Assert.Equal(expected, next.Id);
    }

    [Fact]
    public void AutoId_StartsAtOne_OnEmptyTemplate()
    {
        var vm = Editor();

        Assert.Equal("1", vm.AddRegion(Rect(0.1)).Id);
    }

    [Fact]
    public void AutoId_ContinuesHighestNumbering_AcrossMixedQuestions()
    {
        var vm = Editor();
        vm.AddRegion(Rect(0.1), "15");
        vm.AddRegion(Rect(0.3), "15.2");
        vm.AddRegion(Rect(0.5), "16.3");

        Assert.Equal("16.4", vm.AddRegion(Rect(0.7)).Id);
    }

    // ------------------------------ ③ 大题 / 小题分组 ------------------------------

    [Fact]
    public void Questions_SortNaturally_AndMarkSubQuestionsForIndent()
    {
        var vm = Editor();
        vm.AddRegion(Rect(0.1), "2");
        vm.AddRegion(Rect(0.3), "1.2");
        vm.AddRegion(Rect(0.5), "1");
        vm.AddRegion(Rect(0.7), "1.1");

        Assert.Equal(new[] { "1", "1.1", "1.2", "2" }, vm.Questions.Select(q => q.Id).ToArray());

        var flags = vm.Questions.ToDictionary(q => q.Id, q => q.IsSubQuestion);
        Assert.False(flags["1"]);
        Assert.False(flags["2"]);
        Assert.True(flags["1.1"]);
        Assert.True(flags["1.2"]);
    }

    [Fact]
    public void OpenTemplate_SortsQuestionsNaturally_AndPrefillsPendingId()
    {
        using var temp = new TempStore();
        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "乱序存盘的模板", 2480, 3508,
        [
            new GradingQuestion("2", "题2", Rect(0.1), "A", 5),
            new GradingQuestion("1.1", "题1.1", Rect(0.3), "B", 2),
            new GradingQuestion("1", "题1", Rect(0.5), "C", 3),
        ]);
        template.Normalize(requireAnswers: false);
        temp.Store.Save(template);

        var vm = Editor(temp.Store);
        vm.LoadTemplates();
        Assert.True(vm.OpenTemplate(template.Id));

        Assert.Equal(new[] { "1", "1.1", "2" }, vm.Questions.Select(q => q.Id).ToArray());
        Assert.Equal("3", vm.PendingRegionId); // 末号 2 是纯整数 → 下一个大题
    }

    [Fact]
    public void QuestionRow_IdRename_TogglesSubQuestionMark()
    {
        var vm = Editor();
        var row = vm.AddRegion(Rect(0.1), "1");
        Assert.False(row.IsSubQuestion);
        Assert.Equal(default, row.ListIndent);

        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        row.Id = "1.2";

        Assert.True(row.IsSubQuestion);
        Assert.NotEqual(default, row.ListIndent);
        Assert.Contains(nameof(GradingQuestionRow.IsSubQuestion), raised);
    }

    // ------------------------------ ③ 新增小题 ------------------------------

    [Fact]
    public void AddSubQuestion_OnPlainMajor_PrefillsFirstMinor_AndStartsSelection()
    {
        var vm = Editor();
        var major = vm.AddRegion(Rect(0.1), "2");
        vm.SelectRegion(major);
        Assert.True(vm.CanAddSubQuestion);

        vm.AddSubQuestion();

        Assert.Equal("2.1", vm.PendingRegionId);
        Assert.True(vm.IsSelectingRegion);
        Assert.Null(vm.DraftRect);
    }

    [Fact]
    public void AddSubQuestion_ContinuesNextMinor_FromSelectedSubQuestion()
    {
        var vm = Editor();
        vm.AddRegion(Rect(0.1), "2");
        vm.AddRegion(Rect(0.3), "2.1");
        vm.AddRegion(Rect(0.5), "2.3"); // 自动选中最后一行（小问 2.3）

        vm.AddSubQuestion();

        Assert.Equal("2.4", vm.PendingRegionId);
    }

    [Fact]
    public void AddSubQuestion_FromPlainMajorWithSubs_PrefillsNextMinor()
    {
        var vm = Editor();
        vm.AddRegion(Rect(0.1), "2");
        vm.AddRegion(Rect(0.3), "2.1");
        vm.SelectRegion(vm.Questions.Single(q => q.Id == "2"));

        vm.AddSubQuestion();

        Assert.Equal("2.2", vm.PendingRegionId);
    }

    [Fact]
    public void AddSubQuestion_WithoutSelection_ShowsHint_AndKeepsPendingId()
    {
        var vm = Editor();
        Assert.False(vm.CanAddSubQuestion);

        vm.AddSubQuestion();

        Assert.False(vm.IsSelectingRegion);
        Assert.Equal("1", vm.PendingRegionId);
        Assert.Contains("选中", vm.StatusText);
    }

    // ------------------------------ ④ 画布全区域总览 ------------------------------

    [Fact]
    public void OverlayBoundList_HoldsEveryRegion_WithIdRectAndSelection()
    {
        var vm = Editor();
        FrameAndAdd(vm, "1.1", 0.1);
        FrameAndAdd(vm, "1.2", 0.4);
        FrameAndAdd(vm, "1.3", 0.7);

        // 画布覆盖层绑定的就是这份题目集合：三个区域都在，各自带题号与区域。
        Assert.Equal(new[] { "1.1", "1.2", "1.3" }, vm.Questions.Select(q => q.Id).ToArray());
        Assert.Equal(Rect(0.1), vm.Questions[0].Rect);
        Assert.Equal(Rect(0.4), vm.Questions[1].Rect);
        Assert.Equal(Rect(0.7), vm.Questions[2].Rect);

        // 选中项高亮由行上的 IsSelected 表达：恰好一行、且是老师点的那一行。
        vm.SelectRegion(vm.Questions[1]);
        Assert.Equal(new[] { false, true, false }, vm.Questions.Select(q => q.IsSelected).ToArray());

        // 删掉一行后覆盖层跟着少一个，其余两个不受影响。
        vm.RemoveRegion(vm.Questions[0]);
        Assert.Equal(new[] { "1.2", "1.3" }, vm.Questions.Select(q => q.Id).ToArray());
    }

    // ------------------------------ XAML 接线 ------------------------------

    /// <summary>
    /// XAML 没有渲染测试通道，接线沿用仓库既有范式（EntryWiring / 样式白名单测试）做源码扫描：
    /// 覆盖层绑题目集合、置于交互选区之下、题号输入双向绑定、「完成框选 / 新增小题」路由到 ViewModel。
    /// </summary>
    [Fact]
    public void TemplateEditorWindow_WiresRegionUxControls()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml"));

        Assert.Contains("<controls:GradingRegionOverlay", xaml, StringComparison.Ordinal);
        Assert.Contains("Regions=\"{Binding CurrentPageQuestions}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsHitTestVisible=\"False\"", xaml, StringComparison.Ordinal);
        // 覆盖层必须画在交互选区控件之下（先声明 = 下层），草稿框才能继续接指针。
        var overlayAt = xaml.IndexOf("GradingRegionOverlay", StringComparison.Ordinal);
        var editorAt = xaml.IndexOf("<controls:GradingRegionEditor", StringComparison.Ordinal);
        var draftAt = xaml.IndexOf("AutomationProperties.Name=\"题目区域框选\"", StringComparison.Ordinal);
        Assert.True(overlayAt >= 0 && editorAt > overlayAt && draftAt > editorAt,
            "层级顺序必须为：只读覆盖层 → 已有题框调整层 → 新建草稿选区层。");
        Assert.Contains("SelectedRegion=\"{Binding SelectedQuestion, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsInteractionEnabled=\"{Binding !IsSelectingRegion}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsHitTestVisible=\"{Binding !IsSelectingRegion}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("RegionCommitted=\"OnRegionCommitted\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsHitTestVisible=\"{Binding IsSelectingRegion}\"", xaml, StringComparison.Ordinal);

        Assert.Contains("Text=\"{Binding PendingRegionId, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"完成框选\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnFinishSelection", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"新增小题\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnAddSubQuestion", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanAddSubQuestion}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"{Binding ListIndent}\"", xaml, StringComparison.Ordinal);

        var codeBehind = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml.cs"));
        Assert.Contains("ViewModel.FinishRegionSelection()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ViewModel.AddSubQuestion()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ViewModel.CommitRegionRect(row, rect)", codeBehind, StringComparison.Ordinal);
    }

    // ------------------------------ ⑤ 已有题框拖拽与缩放 ------------------------------

    [Fact]
    public void RegionEditor_HitTestHandle_CoversCornersEdgesAndBand_AndProtectsTinyBoxCenter()
    {
        var box = new Rect(100, 100, 200, 120);

        Assert.Equal(RectHandle.TopLeft, GradingRegionEditor.HitTestHandle(new Point(100, 100), box));
        Assert.Equal(RectHandle.Top, GradingRegionEditor.HitTestHandle(new Point(200, 100), box));
        Assert.Equal(RectHandle.TopRight, GradingRegionEditor.HitTestHandle(new Point(300, 100), box));
        Assert.Equal(RectHandle.Right, GradingRegionEditor.HitTestHandle(new Point(300, 160), box));
        Assert.Equal(RectHandle.BottomRight, GradingRegionEditor.HitTestHandle(new Point(300, 220), box));
        Assert.Equal(RectHandle.Bottom, GradingRegionEditor.HitTestHandle(new Point(200, 220), box));
        Assert.Equal(RectHandle.BottomLeft, GradingRegionEditor.HitTestHandle(new Point(100, 220), box));
        Assert.Equal(RectHandle.Left, GradingRegionEditor.HitTestHandle(new Point(100, 160), box));

        // 边带命中：远离中点但贴边的位置也能直接拉伸。
        Assert.Equal(RectHandle.Right, GradingRegionEditor.HitTestHandle(new Point(302, 130), box));
        Assert.Equal(RectHandle.Bottom, GradingRegionEditor.HitTestHandle(new Point(140, 222), box));

        // 框内中心留给整体移动。
        Assert.Equal(RectHandle.None, GradingRegionEditor.HitTestHandle(new Point(200, 160), box));

        // 极小框隐藏边中点手柄，只留四角，且中心可拖动。
        var tiny = new Rect(100, 100, 24, 24);
        Assert.Equal(4, GradingRegionEditor.ActiveHandles(tiny).Count());
        Assert.Equal(RectHandle.TopLeft, GradingRegionEditor.HitTestHandle(new Point(100, 100), tiny));
        Assert.Equal(RectHandle.BottomRight, GradingRegionEditor.HitTestHandle(new Point(124, 124), tiny));
        Assert.Equal(RectHandle.None, GradingRegionEditor.HitTestHandle(new Point(112, 112), tiny));
    }

    [Fact]
    public void RegionEditor_HitTestRegion_PrefersSmallestOverlappingBox()
    {
        var major = new GradingQuestionRow("15", "大题", new NormalizedRect(0.1, 0.1, 0.5, 0.5), null, 10);
        var sub = new GradingQuestionRow("15.1", "小题", new NormalizedRect(0.15, 0.15, 0.15, 0.12), null, 4);
        var surface = new Size(1000, 1400);

        var regions = new[] { major, sub };
        Assert.Same(sub, GradingRegionEditor.HitTestRegion(regions, new Point(200, 250), surface));
        Assert.Same(major, GradingRegionEditor.HitTestRegion(regions, new Point(550, 750), surface));
        Assert.Null(GradingRegionEditor.HitTestRegion(regions, new Point(900, 1200), surface));
    }

    [Fact]
    public void CommitRegionRect_ClampsPreservesFields_AndRoundTripsThroughStore()
    {
        using var temp = new TempStore();
        var vm = Editor(temp.Store);
        var q1 = vm.AddRegion(new NormalizedRect(0.1, 0.1, 0.2, 0.1), "1", "选择题", 3, "A", "选对得3分", pageNumber: 1);
        var q2 = vm.AddRegion(new NormalizedRect(0.1, 0.3, 0.2, 0.1), "2", "填空题", 2, "42", null, pageNumber: 1);

        var surface = new Size(1000, 1000);
        var resized = RectSelectionMath.Resize(q1.Rect, RectHandle.BottomRight, new Vector(150, 80), surface);
        Assert.Equal(0.1, resized.X, 4);
        Assert.Equal(0.1, resized.Y, 4);
        Assert.Equal(0.35, resized.Width, 4);
        Assert.Equal(0.18, resized.Height, 4);

        // 反向拖过左边界时对边固定并保证最小宽高，且夹在 0..1 内。
        var clampedMin = RectSelectionMath.Resize(new NormalizedRect(0.2, 0.2, 0.1, 0.1), RectHandle.Right, new Vector(-500, 0), surface);
        Assert.Equal(0.2, clampedMin.X, 4);
        Assert.Equal(RectSelectionMath.MinSize, clampedMin.Width, 4);

        vm.CommitRegionRect(q1, new NormalizedRect(0.1, 0.1, 1.2, 0.18));
        Assert.Equal(0.0, q1.Rect.X, 4);
        Assert.Equal(1.0, q1.Rect.Width, 4);
        Assert.Equal("A", q1.Answer);
        Assert.Equal(3, q1.Score);
        Assert.Equal("选对得3分", q1.Rubric);
        Assert.Equal(1, q1.PageNumber);
        Assert.Equal(new NormalizedRect(0.1, 0.3, 0.2, 0.1), q2.Rect);
        Assert.Contains("已调整第 1 题框区", vm.StatusText);

        // 按真实归一化大小提交并保存重开验证持久化。
        vm.CommitRegionRect(q1, resized);
        Assert.True(vm.SaveTemplate());

        var reopened = Editor(temp.Store);
        Assert.True(reopened.OpenTemplate(vm.Id));
        var savedQ1 = reopened.Questions.Single(q => q.Id == "1");
        Assert.Equal(0.1, savedQ1.Rect.X, 4);
        Assert.Equal(0.1, savedQ1.Rect.Y, 4);
        Assert.Equal(0.35, savedQ1.Rect.Width, 4);
        Assert.Equal(0.18, savedQ1.Rect.Height, 4);
    }
}
