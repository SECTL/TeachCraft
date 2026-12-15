using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Commands;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.Cloud;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Cloud;
using TeachCraft.Core.Integrations;
using TeachCraft.Core.Updating;
using TeachCraft.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 设置中心重构的验收契约：侧栏底部只留 Agent 与设置、旧入口在设置页各有唯一位置、
/// 深链与命令面板直达分类、打开各分类本身不联网、锁定 / 引导 / 更新守卫不回归、
/// 返回工作台与窄宽度布局可用。
/// </summary>
public sealed class SettingsCenterTests
{
    private const string ViewsDir = "src/TeachCraft.App/Views";

    private static string MainWindowXaml => RepoRoot.Read(Path.Combine(ViewsDir, "MainWindow.axaml"));
    private static string MainWindowCode => RepoRoot.Read(Path.Combine(ViewsDir, "MainWindow.axaml.cs"));
    private static string SettingsXaml => RepoRoot.Read(Path.Combine(ViewsDir, "SettingsPageView.axaml"));
    private static string SettingsCode => RepoRoot.Read(Path.Combine(ViewsDir, "SettingsPageView.axaml.cs"));

    /// <summary>主侧栏底部那一段（从底部导航注释到主区注释之间）。</summary>
    private static string SidebarBottom()
    {
        var xaml = MainWindowXaml;
        var from = xaml.IndexOf("底部导航：只有「Agent」与「设置」", StringComparison.Ordinal);
        var to = xaml.IndexOf("主区", from, StringComparison.Ordinal);
        Assert.True(from > 0 && to > from, "未能定位侧栏底部导航段，测试需随源码更新。");
        return xaml[from..to];
    }

    // ----------------------------- 侧栏底部 -----------------------------

    [Fact]
    public void SidebarBottom_HasOnlyAgentAndSettingsAsClickableEntries()
    {
        var bottom = SidebarBottom();

        Assert.Contains("Click=\"OnAgentClick\"", bottom, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnSettingsClick\"", bottom, StringComparison.Ordinal);

        // 只有两个可交互入口：整段里 Click 出现两次，Agent 在前、设置在后。
        Assert.Equal(2, CountOccurrences(bottom, "Click=\""));
        Assert.True(
            bottom.IndexOf("OnAgentClick", StringComparison.Ordinal)
            < bottom.IndexOf("OnSettingsClick", StringComparison.Ordinal),
            "侧栏底部顺序必须是 Agent 在前、设置在后。");
    }

    [Fact]
    public void SidebarBottom_NoLongerCarriesTheOldEntries()
    {
        var bottom = SidebarBottom();

        foreach (var gone in new[]
                 {
                     "OnRosterLibraryClick", "OnGlobalSummonClick", "OnWorkBuddyClick", "OnAccountClick",
                     "OnControlClick", "OnSecurityClick", "OnCheckUpdateClick", "OnTogglePrivacyPopover",
                     "OnOpenOobeClick", "dock-tile", "privacy-pill",
                 })
            Assert.DoesNotContain(gone, bottom, StringComparison.Ordinal);

        // 窗口代码里也不再留着只为旧底部入口存在的处理器与抽屉方法。
        var code = MainWindowCode;
        foreach (var gone in new[]
                 {
                     "OnRosterLibraryClick", "OnGlobalSummonClick", "OnWorkBuddyClick", "OnAccountClick",
                     "OnControlClick", "OnSecurityClick", "OnCheckUpdateClick", "OnTogglePrivacyPopover",
                     "OpenAccountPanelFromChildWindow",
                 })
            Assert.DoesNotContain(gone, code, StringComparison.Ordinal);
    }

    [Fact]
    public void SidebarBottom_KeepsLocalFirstNoteAsStaticText()
    {
        var bottom = SidebarBottom();

        Assert.Contains("本机优先 · 5 处联网", bottom, StringComparison.Ordinal);
        // 状态说明不是按钮：它不包在 Button 里，也没有任何 Click。
        var note = bottom[bottom.IndexOf("本机优先 · 5 处联网", StringComparison.Ordinal)..];
        Assert.DoesNotContain("Click=", note, StringComparison.Ordinal);
    }

    // ----------------------------- 设置页：旧入口各有唯一位置 -----------------------------

    [Theory]
    [InlineData("GlobalSummonSettingsView")]
    [InlineData("OnManageRostersClick")]
    [InlineData("WorkBuddyPanelView")]
    [InlineData("AccountPanelView")]
    [InlineData("ControlPanelView")]
    [InlineData("SecurityPanelView")]
    [InlineData("UpdatePanelView")]
    public void SettingsPage_HostsEveryFormerEntryExactlyOnce(string marker)
    {
        Assert.Equal(1, CountOccurrences(SettingsXaml, marker));
    }

    [Fact]
    public void SettingsPage_UsesAPageTitleNotAMarketingHeadline()
    {
        var xaml = SettingsXaml;

        Assert.Contains("Text=\"设置\"", xaml, StringComparison.Ordinal);
        Assert.Contains("返回工作台", xaml, StringComparison.Ordinal);
        // 页面标题不是 32px 的大衬线标题；大标题只属于被嵌进来、且已收起外壳的面板。
        Assert.DoesNotContain("FontSize=\"32\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPage_KeepsPanelsEmbeddedInsteadOfCopyingTheirLogic()
    {
        // 账号 / 集控 / WorkBuddy / 安全 / 更新都仍是原来的视图，
        // 业务逻辑没有在设置页里再写一份。
        Assert.Contains("x:Name=\"AccountPanelHost\" DataContext=\"{Binding Account}\"", SettingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ControlPanelHost\" DataContext=\"{Binding ControlCenter}\"", SettingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WorkBuddyPanelHost\" DataContext=\"{Binding WorkBuddy}\"", SettingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SecurityPanelHost\" DataContext=\"{Binding SecurityPanel}\"", SettingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UpdatePanelHost\"", SettingsXaml, StringComparison.Ordinal);

        // 嵌进设置中心时收起抽屉外壳（关闭钮 + 大标题），并关掉 WorkBuddy 的实时活动台。
        var code = SettingsCode;
        Assert.Contains("AccountPanel.IsEmbeddedInSettings = true;", code, StringComparison.Ordinal);
        Assert.Contains("WorkBuddyPanel.IsEmbeddedInSettings = true;", code, StringComparison.Ordinal);
        Assert.Contains("SecurityPanel.IsEmbeddedInSettings = true;", code, StringComparison.Ordinal);
        Assert.Contains("UpdatePanel.IsEmbeddedInSettings = true;", code, StringComparison.Ordinal);
        Assert.Contains("ControlPanel.IsEmbeddedInSettings = true;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPage_PrivacyPopoverAndOobeStayOutsideTheSettingsPage()
    {
        var main = MainWindowXaml;

        // 隐私说明浮层与首次引导遮罩不是设置页内容：它们仍挂在主窗口上。
        Assert.Contains("IsPrivacyPopoverOpen", main, StringComparison.Ordinal);
        Assert.Contains("controls:OobeOverlayView", main, StringComparison.Ordinal);
        Assert.DoesNotContain("OobeOverlayView", SettingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPrivacyPopoverOpen", SettingsXaml, StringComparison.Ordinal);
    }

    // ----------------------------- 分类与导航状态 -----------------------------

    [Fact]
    public void Catalog_HasTheSevenFixedSectionsInOrder()
    {
        Assert.Equal(
            new[]
            {
                SettingsSection.General,
                SettingsSection.LocalData,
                SettingsSection.AccountSync,
                SettingsSection.ControlDevice,
                SettingsSection.Collaboration,
                SettingsSection.SecurityPrivacy,
                SettingsSection.UpdateAbout,
            },
            SettingsSectionCatalog.All.Select(info => info.Section).ToArray());

        Assert.Equal(
            new[] { "常规与唤起", "本机数据", "账号与同步", "集控与设备", "协同与扩展", "安全与隐私", "更新与关于" },
            SettingsSectionCatalog.All.Select(info => info.Title).ToArray());
    }

    [Fact]
    public void SelectingTheSameSectionAgain_IsANoOp()
    {
        var settings = new SettingsViewModel();

        Assert.True(settings.Open(SettingsSection.AccountSync));
        // 重复点当前分类：既不产生新的导航，也不该让内容区滚回顶部。
        Assert.False(settings.Select(SettingsSection.AccountSync));
        Assert.True(settings.Select(SettingsSection.SecurityPrivacy));
        Assert.Equal(SettingsSection.SecurityPrivacy, settings.CurrentSection);
        Assert.True(settings.IsSecurityPrivacySection);
        Assert.False(settings.IsAccountSyncSection);
    }

    [Fact]
    public void NavigationRows_FollowTheCurrentSection()
    {
        var settings = new SettingsViewModel();
        settings.Open(SettingsSection.UpdateAbout);

        Assert.Equal(7, settings.Rows.Count);
        var selected = Assert.Single(settings.Rows, row => row.IsSelected);
        Assert.Equal(SettingsSection.UpdateAbout, selected.Section);
    }

    // ----------------------------- 命令面板直达 -----------------------------

    [Fact]
    public void Palette_CanReachEverySettingsSection()
    {
        var index = new CommandPaletteIndex(
            CommandPaletteProviders.CreateDefault(),
            new FakeCommandPaletteHost());

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.TitleCollisions);

        foreach (var info in SettingsSectionCatalog.All)
        {
            var item = index.Find(CommandPaletteIds.Panel(info.Key));
            Assert.NotNull(item);
            Assert.Equal(CommandPaletteTargetKind.Panel, item!.Target!.Kind);
            Assert.Equal(info.Key, item.Target.Key);
        }
    }

    [Fact]
    public void Palette_KeepsTheOldPanelKeysSoRecentUsageSurvives()
    {
        // 账号 / 更新 / 安全 / 集控 / WorkBuddy 的 key 没改：改名等于换命令，最近使用会被清空。
        Assert.Equal("account", CommandPaletteKeys.AccountPanel);
        Assert.Equal("update", CommandPaletteKeys.UpdatePanel);
        Assert.Equal("security", CommandPaletteKeys.SecurityPanel);
        Assert.Equal("control", CommandPaletteKeys.ControlPanel);
        Assert.Equal("workbuddy", CommandPaletteKeys.WorkBuddyPanel);
    }

    // ----------------------------- 深链 -----------------------------

    [Fact]
    public void ChildWindowDeepLinks_OpenTheAccountSettingsSection()
    {
        var seatBridge = RepoRoot.Read("src/TeachCraft.App/Cloud/SeatGridCloudBridge.cs");
        var homeworkBridge = RepoRoot.Read("src/TeachCraft.App/Cloud/HomeworkRosterBridge.cs");
        var code = MainWindowCode;

        Assert.Contains("OpenSettingsAsync(SettingsSection.AccountSync)", seatBridge, StringComparison.Ordinal);
        Assert.Contains("OpenSettingsAsync(SettingsSection.AccountSync)", homeworkBridge, StringComparison.Ordinal);
        Assert.Contains("internal async Task OpenSettingsAsync(SettingsSection section)", code, StringComparison.Ordinal);
        // 深链要唤回主窗口，而不是只在后台改状态。
        Assert.Contains("if (!IsVisible) Show();", code, StringComparison.Ordinal);
    }

    [Fact]
    public void DeepLink_CannotBypassTheReadOnlyLock()
    {
        // 设置页不能成为绕过锁定的入口：锁定期间深链直接返回。
        Assert.Contains("if (ViewModel.SecurityPanel.IsLocked) return;", MainWindowCode, StringComparison.Ordinal);
    }

    // ----------------------------- 打开分类不联网 -----------------------------

    private sealed class ThrowingAccountService : ICloudAccountService
    {
        public int Calls { get; private set; }
        public bool IsSignedIn => false;
        public string? LastSignOutNotice => null;
        public CloudAccount? Current => null;
        public event EventHandler? StateChanged { add { } remove { } }

        public CloudSignInRequest CreateSignInRequest()
        {
            Calls++;
            throw new InvalidOperationException("打开账号栏不该发起登录");
        }

        public Task<CloudAccount> CompleteSignInAsync(
            CloudSignInRequest request, string code, string state, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("打开账号栏不该换 token");
        }

        public Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("打开账号栏不该取令牌");
        }

        public Task SignOutAsync(CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("打开账号栏不该退出登录");
        }
    }

    private sealed class ThrowingCheckService : IUpdateCheckService
    {
        public Task<UpdateCheckResult> CheckAsync(
            BuildIdentity current,
            UpdateChannel channel = UpdateChannel.Stable,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("打开更新栏不该联网");
    }

    private sealed class MemoryStateStore : IUpdateStateStore
    {
        public UpdateState State { get; private set; } = UpdateState.Empty;
        public UpdateState Load() => State;
        public void Save(UpdateState state) => State = state;
    }

    [Fact]
    public void OpeningAccountControlUpdateAndWorkBuddy_DoesNotGoOnline()
    {
        var account = new ThrowingAccountService();
        var runtime = new CloudRuntime(true, account, null, null,
            new NoopCloudSyncSettingsStore(), CloudSyncSettings.Default);
        var launcher = new NoopWorkBuddyLauncher();
        var vm = new MainViewModel(
            checkService: new ThrowingCheckService(),
            identity: BuildIdentity.Parse("1.17.0.sc.win-x64"),
            installInfo: new InstallInfo(InstallKind.InnoInstall, @"C:\app", "sc", "win-x64"),
            stateStore: new MemoryStateStore(),
            showOobe: false,
            cloudRuntime: runtime,
            workBuddyIntegrator: new WorkBuddyIntegrator(launcher: launcher));

        vm.OpenSettings(SettingsSection.AccountSync);
        vm.OpenSettings(SettingsSection.ControlDevice);
        vm.OpenSettings(SettingsSection.UpdateAbout);
        vm.OpenSettings(SettingsSection.Collaboration);
        vm.OpenSettings(SettingsSection.SecurityPrivacy);

        Assert.True(vm.Settings.IsOpen);
        Assert.Equal(0, account.Calls);
        Assert.False(vm.Account.IsBusy);
        Assert.False(vm.ControlCenter.ControlEnabled);
        Assert.False(vm.IsUpdateAvailable);
        Assert.Equal(0, launcher.LaunchCalls);
    }

    // ----------------------------- 返回工作台与抽屉 -----------------------------

    [Fact]
    public void ClosingSettings_ReturnsToTheWorkbench()
    {
        var vm = new MainViewModel(showOobe: false);

        vm.OpenSettings(SettingsSection.General);
        Assert.True(vm.Settings.IsOpen);
        Assert.Equal("设置", vm.CurrentViewTitle);

        vm.CloseSettings();
        Assert.False(vm.Settings.IsOpen);
        Assert.NotEqual("设置", vm.CurrentViewTitle);
    }

    [Fact]
    public void OpeningADrawer_LeavesTheSettingsPage()
    {
        var vm = new MainViewModel(showOobe: false);
        vm.OpenSettings(SettingsSection.AccountSync);

        vm.OpenProject();

        Assert.False(vm.Settings.IsOpen);
        Assert.True(vm.IsProjectPanelOpen);
    }

    [Fact]
    public void WorkbenchNav_HighlightsOnlyWhileTheWorkbenchIsShowing()
    {
        var vm = new MainViewModel(showOobe: false);

        Assert.True(vm.IsAllNavActive);

        vm.OpenSettings(SettingsSection.General);
        Assert.False(vm.IsAllNavActive);
        // 工作台自己的分类状态原样保留：退出设置页后高亮自然回来。
        Assert.True(vm.IsAllActive);

        vm.CloseSettings();
        Assert.True(vm.IsAllNavActive);
    }

    [Fact]
    public void MainWindow_RestoresTheWorkbenchScrollPosition()
    {
        var code = MainWindowCode;

        // 进设置页前记住位置，离开时还原——设置页关闭后要回到原处。
        Assert.Contains("_workbenchOffset = MainScroll.Offset;", code, StringComparison.Ordinal);
        Assert.Contains("MainScroll.Offset = offset", code, StringComparison.Ordinal);
        // 主侧栏入口先退出设置页再回工作台。
        Assert.Contains("private void LeaveSettings()", code, StringComparison.Ordinal);
    }

    // ----------------------------- 布局与窄宽度 -----------------------------

    [Fact]
    public void SettingsPage_SwitchesToATopCategoryRowOnNarrowWidths()
    {
        var xaml = SettingsXaml;
        var code = SettingsCode;

        // 左 210 DIP 的分类导航 + 右侧内容；窄宽度改成顶部横向分类。
        Assert.Contains("Width=\"210\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SideNav\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TopNav\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CompactThreshold", code, StringComparison.Ordinal);
        Assert.Contains("TopNav.IsVisible = compact;", code, StringComparison.Ordinal);
        Assert.Contains("SideNav.IsVisible = !compact;", code, StringComparison.Ordinal);
        // 内容区独立滚动，导航与侧栏保持稳定。
        Assert.Contains("x:Name=\"ContentScroll\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPage_ReusesTheSameSectionScrollAndDoesNotJumpOnReselect()
    {
        var code = SettingsCode;

        Assert.Contains("var changed = ViewModel?.Settings.Select(section) ?? false;", code, StringComparison.Ordinal);
        Assert.Contains("if (changed) ContentScroll.Offset = new Vector(0, 0);", code, StringComparison.Ordinal);
    }

    // ----------------------------- 名单库规则 -----------------------------

    [Fact]
    public void LocalDataSummary_ShowsCountsAndPathsButNoStudentContent()
    {
        var store = new InMemoryRosterLibraryStore();
        var created = store.Create(
            "八年级1班",
            "八年级1班",
            new[]
            {
                new RosterEntry("示例学生甲", "0001"),
                new RosterEntry("示例学生乙", "0002"),
            },
            "测试");
        Assert.True(created.Ok);

        var settings = new SettingsViewModel(rosterStore: () => store);
        settings.RefreshLocalDataSummary();

        Assert.Contains("1 份名单", settings.RosterCountText, StringComparison.Ordinal);
        Assert.Contains("最后更新", settings.RosterUpdatedText, StringComparison.Ordinal);
        Assert.Equal(store.RootDirectory, settings.RosterDirectoryText);
        Assert.NotEmpty(settings.AgentWorkspaceDirectoryText);
        Assert.NotEmpty(settings.OutputRecoveryDirectoryText);

        // 学生姓名与学号都不进设置页。
        foreach (var text in new[]
                 {
                     settings.RosterCountText, settings.RosterUpdatedText, settings.RosterDirectoryText,
                 })
        {
            Assert.DoesNotContain("示例学生甲", text, StringComparison.Ordinal);
            Assert.DoesNotContain("0001", text, StringComparison.Ordinal);
        }

        // 页面本身也不绑名单行。
        Assert.DoesNotContain("RosterSummary", SettingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{Binding Rosters", SettingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("RosterEntry", SettingsXaml, StringComparison.Ordinal);
    }

    // ----------------------------- 更新与关于 -----------------------------

    [Fact]
    public void RestoreSkippedUpdates_ClearsTheSkippedList()
    {
        var state = new MemoryStateStore();
        state.Save(new UpdateState(null, new[] { "1.18.0" }, UpdateSource.SectlMirror, UpdateChannel.Preview));
        var vm = new MainViewModel(showOobe: false, stateStore: state);

        Assert.True(vm.RestoreSkippedUpdates());

        Assert.Empty(state.Load().SkippedVersions);
        // 源与通道原样保留，不能顺手换回默认。
        Assert.Equal(UpdateSource.SectlMirror, state.Load().PreferredSource);
        Assert.Equal(UpdateChannel.Preview, state.Load().PreferredChannel);
        Assert.False(vm.RestoreSkippedUpdates());
    }

    [Fact]
    public void UpdateGuards_SurviveTheMoveIntoSettings()
    {
        var code = MainWindowCode;

        // 下载 / 检查进行中仍然挡住重复点击。
        Assert.Contains("if (ViewModel.IsUpdateBusy) return;", code, StringComparison.Ordinal);
        // 更新栏仍然是唯一出站动作：打开它本身不联网。
        Assert.Contains("private async void OnPanelCheckUpdate", code, StringComparison.Ordinal);
        Assert.Contains("await ViewModel.CheckUpdateAsync(fromUserGesture: true);", code, StringComparison.Ordinal);
    }

    // ----------------------------- 走查通道 -----------------------------

    [Fact]
    public void Walkthrough_CanCaptureEverySettingsSection()
    {
        var app = RepoRoot.Read("src/TeachCraft.App/App.axaml.cs");

        Assert.Contains("--settings-shot", app, StringComparison.Ordinal);
        Assert.Contains("--settings-all", app, StringComparison.Ordinal);
        // 走查一律注入内存名单库，绝不读写开发者本机的名单目录。
        Assert.Contains("RosterLibrary.UseInMemory()", app, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = text.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
