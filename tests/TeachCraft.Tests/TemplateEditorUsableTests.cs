using Homework.App;
using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 35 · 模板编辑器可用性：真实样例页（看得到才框得准）、画布旁状态、
/// AI 解题明示与「完成」退出刷新工作区模板下拉。
/// ViewModel 全走公共入口；窗口与工作区接线沿用仓库既有的源码扫描范式
/// （XAML 无渲染测试通道），存储走临时目录，不碰本机真实模板。
/// </summary>
public sealed class TemplateEditorUsableTests
{
    private sealed class TempStore : IDisposable
    {
        public TempStore()
        {
            Root = Path.Combine(Path.GetTempPath(), "tc-grading-usable-" + Guid.NewGuid().ToString("N"));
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

    private static GradingSamplePage Sample(
        int w = 1240, int h = 1754, string label = "未匹配 · 作业1.png") =>
        new("C:\\样例\\作业1.png", w, h, label);

    private static PageItemViewModel Page(string fileName, int w, int h, string thumbnail)
    {
        var page = new HomeworkPage
        {
            Id = Guid.NewGuid(),
            SourcePath = Path.Combine("C:", "样例", fileName),
            Kind = HomeworkPageKind.Image,
            SourcePageNumber = 1,
            UnknownLabel = "未知1",
            ContentHash = "h",
            PixelWidth = w,
            PixelHeight = h,
        };
        return new PageItemViewModel(page, null, thumbnail);
    }

    // ------------------------------ ① 真实样例页 ------------------------------

    [Fact]
    public void SamplePage_SetsCanvasDims_AndEnablesRegionSelection()
    {
        using var temp = new TempStore();
        var vm = new GradingTemplateViewModel(temp.Store, Sample(w: 1240, h: 1754));

        Assert.True(vm.HasSamplePage);
        Assert.True(vm.CanSelectRegion);
        // 样例页的像素尺寸就是模板的页面尺寸；逻辑画布与其同比例（宽固定 1000）。
        Assert.Equal(1240, vm.PageWidth);
        Assert.Equal(1754, vm.PageHeight);
        Assert.Equal("未匹配 · 作业1.png", vm.SamplePageLabel);
        Assert.Equal(1000d * 1754 / 1240, vm.SampleCanvasHeight, 3);
    }

    [Fact]
    public void WithoutSamplePage_StartButtonBlocked_AndLabelEmpty()
    {
        using var temp = new TempStore();
        var vm = new GradingTemplateViewModel(temp.Store);

        Assert.False(vm.HasSamplePage);
        Assert.False(vm.CanSelectRegion);
        Assert.Equal(string.Empty, vm.SamplePageLabel);
    }

    [Fact]
    public void SamplePagePicker_UsesSelectedPage_PreviewPathAndDims()
    {
        var selected = Page("作业1.png", 1240, 1754, thumbnail: "C:\\thumb\\1.png");

        var sample = GradingSamplePage.From(selected, [selected], "C:\\preview\\hi.png", 2480, 3508);

        Assert.NotNull(sample);
        Assert.Equal("C:\\preview\\hi.png", sample.ImagePath);
        Assert.Equal(2480, sample.PixelWidth);
        Assert.Equal(3508, sample.PixelHeight);
        Assert.Contains("作业1.png", sample.Label);
    }

    [Fact]
    public void SamplePagePicker_SelectedWithoutPreview_FallsBackToThumbnailPath()
    {
        var selected = Page("作业1.png", 1240, 1754, thumbnail: "C:\\thumb\\1.png");

        var sample = GradingSamplePage.From(selected, [selected], "", 0, 0);

        Assert.NotNull(sample);
        Assert.Equal("C:\\thumb\\1.png", sample.ImagePath);
        Assert.Equal(1240, sample.PixelWidth);
        Assert.Equal(1754, sample.PixelHeight);
    }

    [Fact]
    public void SamplePagePicker_WithoutSelection_TakesFirstPageWithPreview()
    {
        var bare = Page("作业1.png", 1240, 1754, thumbnail: "");
        var withThumb = Page("作业2.png", 1000, 1400, thumbnail: "C:\\thumb\\2.png");

        var sample = GradingSamplePage.From(null, [bare, withThumb], "", 0, 0);

        Assert.NotNull(sample);
        Assert.Equal("C:\\thumb\\2.png", sample.ImagePath);
        Assert.Equal(1000, sample.PixelWidth);
        Assert.Equal(1400, sample.PixelHeight);
        Assert.Contains("作业2.png", sample.Label);
    }

    [Fact]
    public void SamplePagePicker_WithNoPreviewAnywhere_ReturnsNull()
    {
        var bare = Page("作业1.png", 1240, 1754, thumbnail: "");

        Assert.Null(GradingSamplePage.From(null, [bare], "", 0, 0));
        Assert.Null(GradingSamplePage.From(null, Array.Empty<PageItemViewModel>(), "", 0, 0));
    }

    // ------------------------------ ② AI 解题明示 ------------------------------

    [Fact]
    public void AiSolved_WithOneQuestion_CanSave_AndSavesWithoutAnswers()
    {
        using var temp = new TempStore();
        var vm = new GradingTemplateViewModel(temp.Store, Sample());
        vm.AnswerSource = GradingAnswerSource.AiSolved;
        vm.AddRegion(Rect(), "1", "题1", 5, answer: null);

        Assert.True(vm.CanSave);
        Assert.False(vm.ShowImportAnswerSheet);

        Assert.True(vm.SaveTemplate());

        var saved = Assert.Single(temp.Store.List());
        Assert.Equal(GradingAnswerSource.AiSolved, saved.AnswerSource);
        Assert.All(saved.Questions, q => Assert.Null(q.Answer));
    }

    [Fact]
    public void SwitchingSourceToAiSolved_UpdatesHintAndImportVisibilityImmediately()
    {
        using var temp = new TempStore();
        var vm = new GradingTemplateViewModel(temp.Store);
        vm.AddRegion(Rect(), "1");
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectedAnswerSourceOption = vm.AnswerSources.First(o => o.Value == GradingAnswerSource.AiSolved);

        Assert.Contains("无需答案卷", vm.AnswerSourceHint, StringComparison.Ordinal);
        Assert.Contains("仍需先框选题目并保存作业", vm.AnswerSourceHint, StringComparison.Ordinal);
        Assert.False(vm.ShowImportAnswerSheet);
        // ComboBox 选择必须立即刷新提示与导入按钮，不允许「点了没反应」。
        Assert.Contains(nameof(GradingTemplateViewModel.AnswerSourceHint), raised);
        Assert.Contains(nameof(GradingTemplateViewModel.ShowImportAnswerSheet), raised);
    }

    // ------------------------------ ③ 保存闸门提示 ------------------------------

    [Fact]
    public void SaveHint_ExplainsWhySaveIsBlocked_UntilFirstQuestionAdded()
    {
        using var temp = new TempStore();
        var vm = new GradingTemplateViewModel(temp.Store);

        Assert.False(vm.CanSave);
        Assert.Equal("先框选至少一题才能保存", vm.SaveHint);
        Assert.True(vm.ShowSaveHint);

        vm.AddRegion(Rect(), "1");

        Assert.True(vm.CanSave);
        Assert.Equal(string.Empty, vm.SaveHint);
        Assert.False(vm.ShowSaveHint);
    }

    // ------------------------------ ④ 窗口 / 工作区接线（源码扫描） ------------------------------

    /// <summary>
    /// XAML 没有渲染测试通道，接线沿用仓库既有范式做源码扫描：
    /// 画布里必须有绑定样例页的 Image 与等比 Viewbox、无样例时的空状态、
    /// 开始框选闸门、画布旁状态与保存闸门提示、页脚「完成」按钮；
    /// 工作区入口必须把当前页（或首个有预览的页）作为样例传进编辑器。
    /// </summary>
    [Fact]
    public void EditorWindow_RendersSamplePage_AndOffersFinish()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml"));

        Assert.Contains("Source=\"{Binding ActiveSamplePreviewItem, Converter={StaticResource RefPreviewToBitmap}}\"",
            xaml, StringComparison.Ordinal);
        Assert.Contains("<Viewbox Stretch=\"Uniform\"", xaml, StringComparison.Ordinal);
        Assert.Contains("EmptySampleTitleText", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanSelectRegion}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"画布状态\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SaveHint}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"完成\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanSave}\"", xaml, StringComparison.Ordinal);

        var codeBehind = RepoRoot.Read(
            Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml.cs"));
        Assert.Contains("Close(true)", codeBehind, StringComparison.Ordinal);

        var homeworkWindow = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("GradingSamplePage.FromBatch(", homeworkWindow, StringComparison.Ordinal);
    }
}
