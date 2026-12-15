using TeachCraft.App.CommandPalette.Commands;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 名单库在主界面壳层的接线：命令面板、Agent「打开名单库」与走查通道。
/// Agent 只负责打开窗口——名单内容不进会话、不发给模型。
/// </summary>
public sealed class RosterShellWiringTests
{
    private static CommandPaletteIndex BuildIndex() =>
        new(new[] { new RosterLibraryCommandsProvider() }, new FakeCommandPaletteHost());

    [Fact]
    public void Palette_DeclaresTheRosterLibraryEntry()
    {
        var provider = new RosterLibraryCommandsProvider();
        var item = provider.GetItems().Single();

        Assert.Equal("roster-library", provider.ProviderId);
        Assert.Equal("open-rosters", item.Id);
        Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind);
        Assert.Equal("rosters", item.Target.Key);
        Assert.Null(item.Execute);
    }

    [Fact]
    public void Palette_IndexHasNoDuplicatesAndSearchFindsIt()
    {
        var index = BuildIndex();

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);

        var results = index.Search("名单库").Entries;
        Assert.Equal("open-rosters", results[0].Item.Id);
    }

    [Fact]
    public void Palette_DefaultProvidersIncludeTheRosterLibrary()
    {
        var providers = TeachCraft.App.CommandPalette.CommandPaletteProviders.CreateDefault();

        Assert.Contains(providers, provider => provider.ProviderId == "roster-library");
    }

    [Fact]
    public void Agent_CanOpenTheRosterLibrary_WithoutReadingStudentContent()
    {
        var target = AgentAppCatalog.Match("名单库");
        Assert.NotNull(target);
        Assert.Equal("rosters", target!.Key);

        var intent = AgentCommandEngine.Parse("/打开 名单库");
        Assert.Equal(AgentCommandKind.OpenApp, intent.Kind);
        Assert.Equal("rosters", intent.AppKey);
    }

    [Fact]
    public void MainWindow_OpensTheRosterLibrarySingleInstance()
    {
        var window = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));

        Assert.Contains("EnsureRosterLibraryWindowOpen", window);
        Assert.Contains("RosterWindows.CreateLibraryWindow", window);
        Assert.Contains("case \"rosters\":", window);
    }

    [Fact]
    public void SettingsPage_HasARosterLibraryEntry()
    {
        // 名单库入口从侧栏底部搬进了设置中心「本机数据」：入口必须还在，只是不再是侧栏按钮。
        var axaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "SettingsPageView.axaml"));

        Assert.Contains("OnManageRostersClick", axaml);
        Assert.Contains("管理名单", axaml);
    }

    [Fact]
    public void Walkthrough_InjectsAnInMemoryRosterLibrary()
    {
        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));

        Assert.Contains("--roster-shot", app);
        Assert.Contains("RosterLibrary.UseInMemory", app);
    }

    [Fact]
    public void Shell_AddsNoNetworkEntry()
    {
        // 名单库入口只开窗口：不新增任何联网通道，也不把名单内容送进 Agent 会话。
        var provider = RepoRoot.Read(Path.Combine(
            "src", "TeachCraft.App", "CommandPalette", "Commands", "RosterLibraryCommandsProvider.cs"));

        var window = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));
        var windowRosterSection = Slice(
            window,
            "// ----------------------------- 本机班级名单库",
            "// ----------------------------- 分晓");

        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));
        var appRosterSection = Slice(
            app,
            "private static bool CaptureRosterLibraryIfRequested",
            "private static bool CaptureAgentIfRequested");

        foreach (var text in new[] { provider, windowRosterSection, appRosterSection })
        {
            Assert.DoesNotContain("HttpClient", text);
            Assert.DoesNotContain("ISharedRosterSource", text);
            Assert.DoesNotContain("IAgentModelClient", text);
            Assert.DoesNotContain("Sectl", text);
        }
    }

    private static string Slice(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        var to = text.IndexOf(end, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from, $"未能在源码里定位「{start}」到「{end}」这一段。");
        return text[from..to];
    }
}
