namespace TeachCraft.Tests;

/// <summary>
/// todo 28 守护：SeatGrid 窗口局部样式必须以同名提升到 App.axaml 的 Application.Styles，
/// 否则作业批改窗口（Homework）解析不到 roster / seat-cell / question-cell / assigned 四个类。
///
/// 这里只做源码扫描，不实例化 Avalonia 控件：断言的是「全局 Selector 是否存在」这一契约本身。
/// 特别地，选中态必须是 <c>.selected</c> 类选择器，不能靠 <c>:selected</c> 伪类蒙混过去。
/// </summary>
public sealed class HomeworkGradingStylePromotionTests
{
    private const string AppAxml = "src/TeachCraft.App/App.axaml";
    private const string SeatGridWindowAxml = "src/SeatGrid.App/SeatGridWindow.axaml";

    private static string AppStyles() => RepoRoot.Read(AppAxml);

    /// <summary>
    /// QA happy 主扫描。QA failure（红证）会临时删掉 App.axaml 里的 Button.seat-cell 样式块，
    /// 本测试必须变红且失败信息点名 seat-cell。
    /// </summary>
    [Fact]
    public void App_DefinesPromotedSeatGridStyles()
    {
        var app = AppStyles();

        Assert.Contains("<Style Selector=\"ListBox.roster\">", app, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.seat-cell\">", app, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.question-cell\">", app, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Border.seat-tag.assigned\">", app, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.seat-cell.selected", app, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.question-cell.selected", app, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectedStateUsesClassNotPseudoClass()
    {
        var app = AppStyles();

        Assert.Contains("<Style Selector=\"Button.seat-cell.selected", app, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.question-cell.selected", app, StringComparison.Ordinal);

        // 伪类写法会让守护⑩误以为选中态已全局存在；这里明确拒绝。
        Assert.False(app.Contains("Button.seat-cell:selected", StringComparison.Ordinal),
            "Button.seat-cell 的选中态必须是 .selected 类，不是 :selected 伪类。");
        Assert.False(app.Contains("Button.question-cell:selected", StringComparison.Ordinal),
            "Button.question-cell 的选中态必须是 .selected 类，不是 :selected 伪类。");
    }

    [Fact]
    public void TopAndAccentOutlineAreNotDuplicated()
    {
        var app = AppStyles();

        // 这两条早已是全局样式（App.axaml 原 ~965 / ~977 行）。重复定义会改变
        // ActivityEditorWindow 等既有窗口的外观，因此必须各只有一份基础定义。
        Assert.True(Count(app, "<Style Selector=\"Button.top\">") == 1,
            "Button.top 基础样式必须恰好定义一次，不得重复添加。");
        Assert.True(Count(app, "<Style Selector=\"Button.accent-outline\">") == 1,
            "Button.accent-outline 基础样式必须恰好定义一次，不得重复添加。");
    }

    [Fact]
    public void SeatGridWindowKeepsItsLocalStyles()
    {
        // 局部同名样式优先，提升为全局不应改动 SeatGrid 自身行为。
        var window = RepoRoot.Read(SeatGridWindowAxml);

        Assert.Contains("<Style Selector=\"ListBox.roster\">", window, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Border.seat-tag.assigned\">", window, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.seat-cell\">", window, StringComparison.Ordinal);
        Assert.Contains("<Style Selector=\"Button.seat-cell.selected", window, StringComparison.Ordinal);
    }

    private static int Count(string text, string token)
    {
        var n = 0;
        var i = 0;
        while ((i = text.IndexOf(token, i, StringComparison.Ordinal)) >= 0)
        {
            n++;
            i += token.Length;
        }
        return n;
    }
}
