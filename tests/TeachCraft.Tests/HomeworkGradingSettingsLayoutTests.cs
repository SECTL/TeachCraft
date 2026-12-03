using Homework.App;

namespace TeachCraft.Tests;

/// <summary>
/// todo 33 · 批改设置面板收不起来、待处理列表被挤到 0 高的布局守护。
/// 布局契约走仓库既有的源码扫描边界（<see cref="RepoRoot.Read"/>）：
/// 面板元素不得携带 <c>IsVisible="{Binding IsGradingSettingsOpen}"</c>（面板 DataContext 已被
/// code-behind 指到 GradingSettingsViewModel，绑上去必失效）；绑定必须在外层容器（DataContext
/// 是 BatchWorkspaceViewModel）且出现在面板之前；「识别工具」区必须有限高滚动容器，
/// 且在待处理列表的 <c>*</c> 行 ScrollViewer 之前。VM 侧另钉切换通知。
/// 证据：.omo/evidence/33/layout-fix-tests.txt（红 / 绿 / 反向验证三段）。
/// </summary>
public sealed class HomeworkGradingSettingsLayoutTests
{
    private const string WindowRelativePath = "HomeworkWindow.axaml";

    private static string WindowXaml() =>
        RepoRoot.Read(Path.Combine("src", "Homework.App", WindowRelativePath));

    private static int IndexOfOrFail(string text, string needle, string what)
    {
        var at = text.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(at >= 0, $"找不到{what}（{needle}）。");
        return at;
    }

    // ----------------------------- ① 可见性绑定在外层容器 -----------------------------

    [Fact]
    public void GradingSettingsPanel_ElementDoesNotCarryVisibilityBinding()
    {
        var xaml = WindowXaml();
        var panelAt = IndexOfOrFail(xaml, "<grading:GradingSettingsPanel", "批改设置面板元素");
        var panelEnd = IndexOfOrFail(xaml[panelAt..], "/>", "面板自闭合标记") + panelAt;
        var panelElement = xaml[panelAt..(panelEnd + 2)];

        Assert.DoesNotContain("IsGradingSettingsOpen", panelElement, StringComparison.Ordinal);
    }

    [Fact]
    public void VisibilityBinding_WrapsThePanel_BeforeIt()
    {
        var xaml = WindowXaml();
        var panelAt = IndexOfOrFail(xaml, "<grading:GradingSettingsPanel", "批改设置面板元素");
        var wrapperAt = IndexOfOrFail(
            xaml, "IsVisible=\"{Binding IsGradingSettingsOpen}\"", "外层容器的可见性绑定");

        Assert.True(wrapperAt < panelAt,
            "可见性绑定必须挂在面板的外层容器上（其 DataContext 是工作区），而不是面板自身。");
    }

    // ----------------------------- ② 识别工具区限高可滚 -----------------------------

    [Fact]
    public void RecognitionToolsSection_IsCappedScrollable_BeforePagesList()
    {
        var xaml = WindowXaml();
        var titleAt = IndexOfOrFail(xaml, "Text=\"识别工具\"", "识别工具标题");
        // 从标题往回找该节的 Border 开标签：限高容器在标题之前，切片必须把它包进来。
        var borderAt = xaml.LastIndexOf(
            "<Border Grid.Row=\"0\" Classes=\"inspector-section\"", titleAt, StringComparison.Ordinal);
        Assert.True(borderAt >= 0, "找不到识别工具区的 Border。");
        var sectionEnd = IndexOfOrFail(xaml[borderAt..], "<Border Grid.Row=\"1\"", "识别工具区之后的下一节") + borderAt;
        var section = xaml[borderAt..sectionEnd];

        var scrollAt = section.IndexOf("<ScrollViewer", StringComparison.Ordinal);
        Assert.True(scrollAt >= 0, "识别工具区缺少 ScrollViewer：设置展开后会把待处理列表挤到 0 高。");
        var scrollEnd = section.IndexOf('>', scrollAt);
        Assert.True(scrollEnd > scrollAt, "识别工具区 ScrollViewer 结构异常。");
        var scrollElement = section[scrollAt..(scrollEnd + 1)];

        Assert.Matches(@"MaxHeight=""\d+""", scrollElement);
        Assert.Contains("VerticalScrollBarVisibility=\"Auto\"", scrollElement, StringComparison.Ordinal);

        // 限高容器必须落在待处理 / 全部列表（* 行）的 ScrollViewer 之前，才能给它留出非零高度。
        var pagesAt = IndexOfOrFail(xaml, "<ScrollViewer Grid.Row=\"3\"", "待处理列表 ScrollViewer");
        Assert.True(borderAt + scrollAt < pagesAt, "识别工具区的限高 ScrollViewer 必须出现在待处理列表之前。");

        // 待处理列表自身保持纵向滚动。
        var pagesEnd = xaml.IndexOf('>', pagesAt);
        Assert.Contains("VerticalScrollBarVisibility=\"Auto\"", xaml[pagesAt..(pagesEnd + 1)], StringComparison.Ordinal);
    }

    // ----------------------------- ③ VM 切换通知 -----------------------------

    [Fact]
    public void SettingsToggle_RaisesPropertyChanged_TrueThenFalse()
    {
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        Assert.False(ws.IsGradingSettingsOpen);

        var raised = new List<string?>();
        ws.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        ws.IsGradingSettingsOpen = true;
        Assert.True(ws.IsGradingSettingsOpen);
        ws.IsGradingSettingsOpen = false;
        Assert.False(ws.IsGradingSettingsOpen);

        Assert.Equal(2, raised.Count(n => n == nameof(BatchWorkspaceViewModel.IsGradingSettingsOpen)));
    }
}
