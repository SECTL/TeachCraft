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
        var draftAt = xaml.IndexOf("AutomationProperties.Name=\"题目区域框选\"", StringComparison.Ordinal);
        Assert.True(overlayAt >= 0 && draftAt > overlayAt, "覆盖层必须声明在草稿选区控件之前。");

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
    }
}
