using System.Xml.Linq;

namespace TeachCraft.Tests;

/// <summary>
/// 引导遮罩的版式护栏：白卡里的内容必须包在可滚动的容器里。
///
/// 回归来源：常备应用从 7 件加到 8 件后，第 3 页的要点多出两行。窗口只有 582 DIP 高
/// （1366×768 @125% 的工作区）时，最后两行画到卡片外面并压住底栏，而当时的读数把
/// 「被裁」误报成「放得下」——内容被布局压小之后，量到的已经是压缩后的高度。
/// </summary>
public sealed class OobeLayoutTests
{
    private const string XamlPath = "src/TeachCraft.App/Controls/OobeOverlayView.axaml";
    private const string CodePath = "src/TeachCraft.App/Controls/OobeOverlayView.axaml.cs";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>XAML 里的 x:Name 在 XML 中带命名空间前缀，不能按无前缀的 Name 读。</summary>
    private static string? NameOf(XElement element) => element.Attribute(Xaml + "Name")?.Value;

    private static XElement Card()
    {
        var document = XDocument.Parse(RepoRoot.Read(XamlPath.Replace('/', Path.DirectorySeparatorChar)));
        return document.Descendants(Avalonia + "Border")
            .Single(border => border.Attribute("Classes")?.Value.Split(' ').Contains("oobe-card") == true);
    }

    [Fact]
    public void Card_WrapsItsContentInAScrollViewer()
    {
        var card = Card();

        var scroll = Assert.Single(card.Elements(Avalonia + "ScrollViewer"));
        Assert.Equal("CardScroll", NameOf(scroll));
        Assert.Equal("Auto", scroll.Attribute("VerticalScrollBarVisibility")?.Value);
        Assert.Equal("Disabled", scroll.Attribute("HorizontalScrollBarVisibility")?.Value);

        var content = Assert.Single(scroll.Elements(Avalonia + "StackPanel"));
        Assert.Equal("CardContent", NameOf(content));

        // 标题、导语、正文、要点、入口都必须在滚动容器里面——漏在外面就还会画到卡外。
        Assert.Contains(content.Elements(Avalonia + "ItemsControl"), items => items.Attribute("ItemsSource")?.Value == "{Binding CurrentStep.Bullets}");
        Assert.Contains(content.Elements(Avalonia + "ItemsControl"), items => items.Attribute("ItemsSource")?.Value == "{Binding CurrentStep.Actions}");
        Assert.Contains(content.Elements(Avalonia + "TextBlock"), text => text.Attribute("Text")?.Value == "{Binding CurrentStep.Title}");
        Assert.Contains(content.Elements(Avalonia + "TextBlock"), text => text.Attribute("Text")?.Value == "{Binding CurrentStep.Body}");
    }

    [Fact]
    public void Overlay_LeavesTheCardFreeToScroll()
    {
        var code = RepoRoot.Read(CodePath.Replace('/', Path.DirectorySeparatorChar));

        // 吞掉卡片内部的按下事件会让滚动条的拖动与点轨失效。
        Assert.Contains("FindAncestorOfType<ScrollViewer>(includeSelf: true)", code, StringComparison.Ordinal);

        // 键位表补了滚动键；放得下时不抢键。
        Assert.Contains("private bool ScrollCard(", code, StringComparison.Ordinal);
        Assert.Contains("viewer.Extent.Height <= viewer.Viewport.Height + 0.5", code, StringComparison.Ordinal);
        foreach (var key in new[] { "Key.Down", "Key.Up", "Key.PageDown", "Key.PageUp", "Key.Home", "Key.End" })
            Assert.Contains(key, code, StringComparison.Ordinal);
    }

    [Fact]
    public void OnboardingCopy_DoesNotPromiseARuleThatDoesNotExist()
    {
        // 注释曾经写着「界面按 OobeOverflow 规则折叠」，全仓库并不存在这条规则。
        var content = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "ViewModels", "OobeContent.cs"));
        Assert.DoesNotContain("OobeOverflow", content, StringComparison.Ordinal);
        Assert.Contains("卡片内部滚动", content, StringComparison.Ordinal);
    }
}
