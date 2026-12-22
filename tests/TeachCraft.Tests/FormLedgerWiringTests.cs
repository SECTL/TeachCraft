using FormLedger.App;
using FormLedger.Core.Persistence;
using TeachCraft.App.Updating;
using TeachCraft.App.ViewModels;

namespace TeachCraft.Tests;

/// <summary>
/// 制式接进工具箱壳的接线：目录、首页卡片、行归属、搜索、启动器与更新守卫。
/// 这里断言的是「壳上的事实」，不是源码里有没有某个词。
/// </summary>
public sealed class FormLedgerWiringTests
{
    [Fact]
    public void Catalog_RegistersFormLedgerAsTheEighthApp()
    {
        Assert.Equal("formledger", ToolDescriptionCatalog.FormLedgerKey);
        // 新增第 10 件「交册 · SubmitBoard」，制式仍是第 8 位。
        Assert.Equal(10, ToolDescriptionCatalog.AppKeys.Count);
        Assert.Equal(ToolDescriptionCatalog.FormLedgerKey, ToolDescriptionCatalog.AppKeys[7]);
        Assert.Equal(ToolDescriptionCatalog.RetryBookKey, ToolDescriptionCatalog.AppKeys[8]);
        Assert.Equal(ToolDescriptionCatalog.SubmitBoardKey, ToolDescriptionCatalog.AppKeys[^1]);

        var description = ToolDescriptionCatalog.ForApp(ToolDescriptionCatalog.FormLedgerKey);
        Assert.NotNull(description);
        Assert.Equal("制式", description!.Name);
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

        // 初始是「全部」视图，副标题是另一句；切到「案头常备」才是独立常备应用那句。
        vm.SetSection("apps");
        Assert.Contains("10 件独立常备应用", vm.CurrentViewSubtitle);
        vm.SetSection("all");
        Assert.Contains("10 件案头常备与 14 件即用小工具", vm.CurrentViewSubtitle);
    }

    [Fact]
    public void Home_FormLedgerCardBindsItsOwnDescription()
    {
        var vm = new MainViewModel(showOobe: false);

        Assert.Equal(ToolDescriptionCatalog.FormLedgerKey, vm.FormLedgerCard.Key);
        Assert.Equal("制式", vm.FormLedgerCard.Name);
        Assert.Same(ToolDescriptionCatalog.ForApp(ToolDescriptionCatalog.FormLedgerKey), vm.FormLedgerCard.Detail);
        Assert.True(vm.IsFormLedgerVisible);
        Assert.True(vm.ShowRow3Apps);
        Assert.False(vm.FormLedgerCard.IsDescriptionExpanded);
    }

    [Theory]
    [InlineData("制式")]
    [InlineData("FormLedger")]
    [InlineData("formledger")]
    [InlineData("花名册")]
    [InlineData("值日表")]
    public void Search_FindsFormLedgerByNameEnglishAndTemplateKeyword(string query)
    {
        var vm = new MainViewModel(showOobe: false);

        vm.SearchText = query;

        Assert.True(vm.IsFormLedgerVisible);
        Assert.True(vm.ShowRow3Apps);
        Assert.Equal(1, vm.MatchCount);
    }

    [Fact]
    public void Search_KeepsTheOtherAppsHiddenWhenOnlyFormLedgerMatches()
    {
        var vm = new MainViewModel(showOobe: false);

        vm.SearchText = "值日表";

        Assert.False(vm.IsGradeStripVisible);
        Assert.False(vm.IsSeatGridVisible);
        Assert.False(vm.IsClassBlockVisible);
        Assert.False(vm.IsGradeWeaveVisible);
        Assert.False(vm.IsMeetRosterVisible);
        Assert.False(vm.IsHomeworkVisible);
        Assert.False(vm.IsPaperCraftVisible);
        Assert.False(vm.ShowRow1Apps);
        Assert.False(vm.ShowRow2Apps);
    }

    [Fact]
    public void FormLedgerCard_IsIndependentOfTheTwoExistingRows()
    {
        var vm = new MainViewModel(showOobe: false);

        vm.ToggleAppCardInRow(vm.GradeStripCard);
        vm.ToggleAppCardInRow(vm.SeatGridCard);
        vm.ToggleAppCardInRow(vm.FormLedgerCard);

        // 制式独占第三行：前两行各自展开的卡不受影响。
        Assert.True(vm.GradeStripCard.IsDescriptionExpanded);
        Assert.True(vm.SeatGridCard.IsDescriptionExpanded);
        Assert.True(vm.FormLedgerCard.IsDescriptionExpanded);

        vm.ToggleAppCardInRow(vm.HomeworkCard);
        Assert.False(vm.GradeStripCard.IsDescriptionExpanded);
        Assert.True(vm.HomeworkCard.IsDescriptionExpanded);
        Assert.True(vm.SeatGridCard.IsDescriptionExpanded);
        Assert.True(vm.FormLedgerCard.IsDescriptionExpanded);

        vm.ToggleAppCardInRow(vm.FormLedgerCard);
        Assert.False(vm.FormLedgerCard.IsDescriptionExpanded);
    }

    [Fact]
    public void Onboarding_NamesEveryAppIncludingFormLedger()
    {
        var text = string.Join("\n", OobeContent.Steps.Select(s =>
            string.Join("\n", s.Title, s.Lead, s.Body, string.Join("\n", s.Bullets))));

        Assert.Contains("10 件常备应用", text);
        Assert.Contains("十件常备应用各管一件事", text);
        Assert.Contains("分晓、归位、时序、织序、竞名、辑册、成卷、制式、温题、交册", text);
        Assert.DoesNotContain("6 件常备应用", text);
        Assert.DoesNotContain("六件常备应用", text);
    }

    [Fact]
    public void UpdateGuard_TreatsFormLedgerAsUnsavedOnlyWhenSavingFailed()
    {
        var store = new InMemoryFormWorkspaceStore();
        var vm = new FormLedgerViewModel(store, () => new DateOnly(2026, 9, 7));

        // 制式每次改动都立刻写工作区：正常情况下更新不该多一道确认。
        Assert.False(UnsavedWindowGuard.HasUnsavedWork(vm));

        store.FailNextSave("磁盘已满。");
        vm.ClassName = "八年级1班";

        // 写盘失败时数据只在内存里：这时必须拦住更新。
        Assert.True(vm.HasSaveError);
        Assert.True(UnsavedWindowGuard.HasUnsavedWork(vm));
    }

    [Fact]
    public void Projects_AreRegisteredAndLinkedToSharedFiles()
    {
        var solution = RepoRoot.Read("TeachCraft.slnx");
        Assert.Contains("src/FormLedger.App/FormLedger.App.csproj", solution);
        Assert.Contains("src/FormLedger.Core/FormLedger.Core.csproj", solution);

        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "TeachCraft.App.csproj"));
        Assert.Contains("FormLedger.App.csproj", app);

        var tests = RepoRoot.Read(Path.Combine("tests", "TeachCraft.Tests", "TeachCraft.Tests.csproj"));
        Assert.Contains("FormLedger.Core.csproj", tests);
        Assert.Contains("FormLedger.App.csproj", tests);

        // 窗口适配与报错文案必须与其它常备应用同源。
        var props = RepoRoot.Read("Directory.Build.props");
        Assert.Contains("'$(MSBuildProjectName)' == 'FormLedger.App'", props);
        Assert.Contains("'$(MSBuildProjectName)' == 'FormLedger.Core'", props);

        // 常备应用必须是 Library：改成 exe 会让 framework-dependent 发布报 NETSDK1151。
        var formApp = RepoRoot.Read(Path.Combine("src", "FormLedger.App", "FormLedger.App.csproj"));
        Assert.Contains("<OutputType>Library</OutputType>", formApp);
    }

    [Fact]
    public void Launcher_OpensFormLedgerInProcessAsASingleInstanceWindow()
    {
        var source = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));
        var launcher = source[source.IndexOf("EnsureFormLedgerWindowOpen", StringComparison.Ordinal)..];
        launcher = launcher[..launcher.IndexOf("private void OnLaunchFormLedger", StringComparison.Ordinal)];

        Assert.Contains("new FormLedger.App.FormLedgerWindow", launcher);
        Assert.Contains("created.Show()", launcher);
        Assert.Contains("IsVisible: true", launcher);
        Assert.Contains("已打开 制式 · FormLedger", launcher);
        Assert.DoesNotContain("Process.Start", launcher);

        var xaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml"));
        Assert.Contains("Click=\"OnLaunchFormLedger\"", xaml);
        Assert.Contains("打开制式", xaml);
        Assert.Contains("FormLedgerCard.Detail", xaml);
    }

    [Fact]
    public void FormLedger_IntroducesNoNetworkSurface()
    {
        // 制式全程本机处理：不建连接、没有端点、不起后台定时器。
        // 词表只收网络客户端与线程池 / 周期定时器：窗口里的 DispatcherTimer 是 UI 线程上的预览防抖
        // （用户改动后 120ms 出一次图，跑完即停），不属于后台定时器，不在禁止之列。
        string[] forbidden =
        [
            "http://", "https://", "HttpClient", "WebRequest", "ClientWebSocket",
            "System.Threading.Timer", "PeriodicTimer",
        ];
        var offenders = new List<string>();
        foreach (var (path, text) in RepoRoot.ReadAll(Path.Combine("src", "FormLedger.App"), ".cs")
                     .Concat(RepoRoot.ReadAll(Path.Combine("src", "FormLedger.Core"), ".cs")))
            foreach (var token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含网络 / 后台定时器标记「{token}」");

        Assert.True(offenders.Count == 0, "制式不得引入联网或后台定时器：" + string.Join("；", offenders));
    }

    [Fact]
    public void FormLedger_ShipsNoAbsolutePrivacyClaims()
    {
        // 与 LocalFirstCopyTests 同一张禁用词表：新应用的文案也不许出现绝对承诺。
        var surface = RepoRoot.ReadAll(Path.Combine("src", "FormLedger.App"), ".axaml", ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "FormLedger.Core"), ".cs"))
            .ToList();

        foreach (var banned in new[] { "不上传", "不留存", "无需联网", "全程本机，文件不上传" })
            Assert.DoesNotContain(surface, f => f.Text.Contains(banned, StringComparison.Ordinal));
    }

    [Fact]
    public void Walkthrough_NeverTouchesTheRealWorkspace()
    {
        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));
        var start = app.IndexOf("CaptureFormLedgerIfRequested", StringComparison.Ordinal);
        Assert.True(start >= 0, "App.axaml.cs 里找不到制式的走查通道");
        var end = app.IndexOf("设计走查：打开「织序」窗口并截图", start, StringComparison.Ordinal);
        Assert.True(end > start, "走查通道的结构变了，测试须同步锚点");
        var walkthrough = app[start..end];

        Assert.Contains("InMemoryFormWorkspaceStore", walkthrough);
        Assert.Contains("--formledger-shot", walkthrough);
        Assert.Contains("FormLedgerDemo.CreateRoster", walkthrough);
        Assert.DoesNotContain("new FormLedger.App.FormLedgerViewModel()", walkthrough);
    }

    [Fact]
    public void DemoData_UsesTheKnownSyntheticClassAndNames()
    {
        // 走查与演示数据只用合成班级与姓名（数据隐私红线）。
        var roster = FormLedgerDemo.CreateRoster();

        Assert.Equal("八年级1班", roster.ClassName);
        Assert.Equal(6, roster.Students.Count);
        Assert.Equal(
            new[] { "苏晚晴", "陈屿", "许砚", "沈青禾", "陆明川", "叶临溪" },
            roster.Students.Select(s => s.Name).ToArray());
        Assert.All(roster.Students, s => Assert.Matches(@"^\d{2}$", s.Number));
    }
}
