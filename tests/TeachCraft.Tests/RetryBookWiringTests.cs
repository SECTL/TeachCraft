using RetryBook.App;
using RetryBook.Core;
using RetryBook.Core.Models;
using RetryBook.Core.Persistence;
using RetryBook.Core.Sheets;
using RetryBook.Core.Export;
using TeachCraft.App.Updating;
using TeachCraft.App.ViewModels;

namespace TeachCraft.Tests;

/// <summary>
/// 温题 · RetryBook 接进工具箱壳的接线：目录、首页卡片、行归属、搜索、启动器与更新守卫。
/// 断言的是「壳上的事实」，不是源码里有没有某个词。
/// </summary>
public sealed class RetryBookWiringTests
{
    [Fact]
    public void Catalog_RegistersRetryBookAsTheNinthApp()
    {
        Assert.Equal("retrybook", ToolDescriptionCatalog.RetryBookKey);
        Assert.Equal(10, ToolDescriptionCatalog.AppKeys.Count);
        Assert.Equal(ToolDescriptionCatalog.SubmitBoardKey, ToolDescriptionCatalog.AppKeys[^1]);

        var description = ToolDescriptionCatalog.ForApp(ToolDescriptionCatalog.RetryBookKey);
        Assert.NotNull(description);
        Assert.Equal("温题", description!.Name);
        Assert.Equal(4, description.Highlights.Count);
        Assert.Equal(3, description.Features.Count);
    }

    [Fact]
    public void Home_CountsAndCardFollowTheCatalog()
    {
        var vm = new MainViewModel(showOobe: false);

        Assert.Equal("14 件工具 · 10 件常备", vm.ToolboxCountLabel);
        Assert.Equal("24", vm.TotalWorkspaceCountLabel);
        Assert.Equal("10", vm.PinnedCountLabel);
        Assert.Contains("10 APPS", vm.VersionLine);

        vm.SetSection("apps");
        Assert.Contains("10 件独立常备应用", vm.CurrentViewSubtitle);
        vm.SetSection("all");
        Assert.Contains("10 件案头常备与 14 件即用小工具", vm.CurrentViewSubtitle);
    }

    [Fact]
    public void Home_RetryBookCardBindsItsOwnDescription()
    {
        var vm = new MainViewModel(showOobe: false);

        Assert.Equal(ToolDescriptionCatalog.RetryBookKey, vm.RetryBookCard.Key);
        Assert.Equal("温题", vm.RetryBookCard.Name);
        Assert.Same(ToolDescriptionCatalog.ForApp(ToolDescriptionCatalog.RetryBookKey), vm.RetryBookCard.Detail);
        Assert.True(vm.IsRetryBookVisible);
        Assert.True(vm.ShowRow4Apps);
        Assert.False(vm.RetryBookCard.IsDescriptionExpanded);
    }

    [Theory]
    [InlineData("温题")]
    [InlineData("RetryBook")]
    [InlineData("retrybook")]
    [InlineData("错题本")]
    [InlineData("重练卷")]
    public void Search_FindsRetryBookByNameEnglishAndKeyword(string query)
    {
        var vm = new MainViewModel(showOobe: false);

        vm.SearchText = query;

        Assert.True(vm.IsRetryBookVisible);
        Assert.True(vm.ShowRow4Apps);
        Assert.Equal(1, vm.MatchCount);
    }

    [Fact]
    public void Search_KeepsTheOtherAppsHiddenWhenOnlyRetryBookMatches()
    {
        var vm = new MainViewModel(showOobe: false);

        vm.SearchText = "错题本";

        Assert.True(vm.IsRetryBookVisible);
        Assert.False(vm.IsFormLedgerVisible);
        Assert.False(vm.IsGradeStripVisible);
        Assert.False(vm.ShowRow1Apps);
        Assert.False(vm.ShowRow2Apps);
        Assert.False(vm.ShowRow3Apps);
        Assert.True(vm.ShowRow4Apps);
    }

    [Fact]
    public void Onboarding_NamesRetryBook()
    {
        var text = string.Join("\n", OobeContent.Steps.Select(s =>
            string.Join("\n", s.Title, s.Lead, s.Body, string.Join("\n", s.Bullets))));

        Assert.Contains("10 件常备应用", text);
        Assert.Contains("十件常备应用各管一件事", text);
        Assert.Contains("分晓、归位、时序、织序、竞名、辑册、成卷、制式、温题、交册", text);
        Assert.DoesNotContain("八件常备应用各管一件事", text);
    }

    [Fact]
    public void UpdateGuard_TreatsRetryBookAsUnsavedOnlyWhenSavingFailed()
    {
        var store = new InMemoryRetryBookStore();
        var vm = new RetryBookViewModel(store);

        Assert.False(UnsavedWindowGuard.HasUnsavedWork(vm));

        store.FailNextSave = true;
        vm.BookSubject = "数学";

        Assert.True(vm.HasSaveError);
        Assert.True(UnsavedWindowGuard.HasUnsavedWork(vm));
    }

    [Fact]
    public void Projects_AreRegisteredAndLinkedToSharedFiles()
    {
        var solution = RepoRoot.Read("TeachCraft.slnx");
        Assert.Contains("src/RetryBook.App/RetryBook.App.csproj", solution);
        Assert.Contains("src/RetryBook.Core/RetryBook.Core.csproj", solution);

        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "TeachCraft.App.csproj"));
        Assert.Contains("RetryBook.App.csproj", app);

        var tests = RepoRoot.Read(Path.Combine("tests", "TeachCraft.Tests", "TeachCraft.Tests.csproj"));
        Assert.Contains("RetryBook.Core.csproj", tests);
        Assert.Contains("RetryBook.App.csproj", tests);

        var props = RepoRoot.Read("Directory.Build.props");
        Assert.Contains("'$(MSBuildProjectName)' == 'RetryBook.App'", props);
        Assert.Contains("'$(MSBuildProjectName)' == 'RetryBook.Core'", props);

        var retryApp = RepoRoot.Read(Path.Combine("src", "RetryBook.App", "RetryBook.App.csproj"));
        Assert.Contains("<OutputType>Library</OutputType>", retryApp);
    }

    [Fact]
    public void Launcher_OpensRetryBookInProcessAsASingleInstanceWindow()
    {
        var source = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));
        var launcher = source[source.IndexOf("EnsureRetryBookWindowOpen", StringComparison.Ordinal)..];
        launcher = launcher[..launcher.IndexOf("private void OnLaunchRetryBook", StringComparison.Ordinal)];

        Assert.Contains("new RetryBook.App.RetryBookWindow", launcher);
        Assert.Contains("created.Show()", launcher);
        Assert.Contains("IsVisible: true", launcher);
        Assert.Contains("已打开 温题 · RetryBook", launcher);
        Assert.DoesNotContain("Process.Start", launcher);

        var xaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml"));
        Assert.Contains("Click=\"OnLaunchRetryBook\"", xaml);
        Assert.Contains("打开温题", xaml);
        Assert.Contains("RetryBookCard.Detail", xaml);
    }

    [Fact]
    public void RetryBook_IntroducesNoNetworkSurface()
    {
        string[] forbidden =
        [
            "http://", "https://", "HttpClient", "WebRequest", "ClientWebSocket",
            "System.Threading.Timer", "PeriodicTimer",
        ];
        var offenders = new List<string>();
        foreach (var (path, text) in RepoRoot.ReadAll(Path.Combine("src", "RetryBook.App"), ".cs")
                     .Concat(RepoRoot.ReadAll(Path.Combine("src", "RetryBook.Core"), ".cs")))
            foreach (var token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含网络 / 后台定时器标记「{token}」");

        Assert.True(offenders.Count == 0, "温题不得引入联网或后台定时器：" + string.Join("；", offenders));
    }

    [Fact]
    public void RetryBook_ShipsNoAbsolutePrivacyClaims()
    {
        var surface = RepoRoot.ReadAll(Path.Combine("src", "RetryBook.App"), ".axaml", ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "RetryBook.Core"), ".cs"))
            .ToList();

        foreach (var banned in new[] { "不上传", "不留存", "无需联网", "全程本机，文件不上传" })
            Assert.DoesNotContain(surface, f => f.Text.Contains(banned, StringComparison.Ordinal));
    }

    [Fact]
    public void Walkthrough_NeverTouchesTheRealStore()
    {
        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));
        var start = app.IndexOf("CaptureRetryBookIfRequested", StringComparison.Ordinal);
        Assert.True(start >= 0, "App.axaml.cs 里找不到温题的走查通道");
        var end = app.IndexOf("设计走查：打开本机班级名单库并截图", start, StringComparison.Ordinal);
        Assert.True(end > start, "走查通道的结构变了，测试须同步锚点");
        var walkthrough = app[start..end];

        Assert.Contains("InMemoryRetryBookStore", walkthrough);
        Assert.Contains("--retrybook-shot", walkthrough);
        Assert.Contains("RetryBookViewModel.CreateDemo", walkthrough);
        Assert.DoesNotContain("new RetryBook.App.RetryBookViewModel()", walkthrough);
    }

    [Fact]
    public void DemoData_UsesSyntheticNamesOnly()
    {
        var vm = RetryBookViewModel.CreateDemo();
        Assert.Equal(4, vm.ItemCount);
        Assert.True(vm.KnowledgePointCount >= 3);
        Assert.True(vm.SheetSelectedCount >= 3);
        Assert.Equal("数学", vm.Book.Items[0].Subject);
    }

    // ----------------------------- Agent 接入 -----------------------------

    [Fact]
    public void AgentCatalog_RecognizesRetryBookAndAlignsWithSummaryCatalog()
    {
        var target = TeachCraft.Core.Agent.AgentAppCatalog.Match("打开温题");
        Assert.NotNull(target);
        Assert.Equal("retrybook", target!.Key);
        Assert.Contains("retrybook", TeachCraft.Core.Agent.AgentAppSummaryCatalog.Keys);

        var intent = TeachCraft.Core.Agent.AgentCommandEngine.Parse("/打开 温题");
        Assert.Equal(TeachCraft.Core.Agent.AgentCommandKind.OpenApp, intent.Kind);
        Assert.Equal("retrybook", intent.AppKey);

        var summary = TeachCraft.Core.Agent.AgentCommandEngine.Parse("/概况 温题");
        Assert.Equal(TeachCraft.Core.Agent.AgentCommandKind.AppSummary, summary.Kind);
        Assert.Equal("retrybook", summary.AppKey);

        var natural = TeachCraft.Core.Agent.AgentCommandEngine.Parse("温题现在怎么样");
        Assert.Equal(TeachCraft.Core.Agent.AgentCommandKind.AppSummary, natural.Kind);
        Assert.Equal("retrybook", natural.AppKey);
    }

    [Fact]
    public void AgentCatalog_RetryBookAliasesDoNotStealExistingApps()
    {
        // 「错题」「重练卷」不应把「作业」「试卷」「表格」「名单」的既有别名抢走。
        Assert.Equal("homework", TeachCraft.Core.Agent.AgentAppCatalog.Match("打开作业")!.Key);
        Assert.Equal("papercraft", TeachCraft.Core.Agent.AgentAppCatalog.Match("打开试卷")!.Key);
        Assert.Equal("formledger", TeachCraft.Core.Agent.AgentAppCatalog.Match("打开表格")!.Key);
        Assert.Equal("rosters", TeachCraft.Core.Agent.AgentAppCatalog.Match("打开名单库")!.Key);
        Assert.Equal("retrybook", TeachCraft.Core.Agent.AgentAppCatalog.Match("打开错题本")!.Key);
    }

    [Fact]
    public void AgentWorkflow_OpenRetryBookIsAcceptedAndIrreversible()
    {
        var step = TeachCraft.Core.Agent.AgentCommandEngine.TryParseWorkflowStep("打开 温题", out var draft);
        Assert.True(step);
        Assert.Equal(TeachCraft.Core.Agent.AgentWorkflowStepKind.OpenApp, draft.Kind);
    }

    [Fact]
    public void AgentSummary_RetryBookCountsAreIntBoolOnlyAndPiiFree()
    {
        var vm = RetryBookViewModel.CreateDemo();
        var counts = RetryBookWindow.BuildAgentCounts(vm);

        foreach (var (key, value) in counts)
        {
            Assert.True(value is int or long or bool, $"{key} 的值类型必须是 int/long/bool，实际是 {value?.GetType().Name}");
        }

        var summary = new TeachCraft.Core.Agent.AgentAppSummary(
            "retrybook", TeachCraft.Core.Agent.AgentAppSummaryCatalog.AppNameOf("retrybook"), true, counts);
        Assert.True(TeachCraft.Core.Agent.AgentAppSummaryCatalog.IsPiiFree(summary));
    }
}
