using Avalonia;
using TeachCraft.App.Agent;
using TeachCraft.App.GlobalSummon;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 全局唤起的守卫、焦点去向、落位与源码闸门。
/// 全局入口在主窗口之外，所以「不能绕过锁定 / 引导 / 隐私」与「不新增联网、不调用模型」
/// 这几条必须在这里钉死，而不是靠主线程自测。
/// </summary>
public sealed class GlobalSummonIntegrationTests
{
    private sealed class RecordingFocusTracker : IGlobalSummonFocusTracker
    {
        public nint Foreground { get; set; } = 0x1234;

        public List<nint> Restored { get; } = new();

        public bool CanRestore { get; set; } = true;

        public nint CaptureForegroundWindow() => Foreground;

        public bool TryRestoreForegroundWindow(nint handle)
        {
            Restored.Add(handle);
            return CanRestore;
        }

        public bool TryGetCursorPosition(out int x, out int y)
        {
            x = 100;
            y = 80;
            return true;
        }
    }

    private sealed class StubGuardSource(GlobalSummonGuardState state) : IGlobalSummonGuardSource
    {
        public GlobalSummonGuardState GetState() => state;
    }

    // ----------------------------- 守卫 -----------------------------

    [Fact]
    public void GuardPolicy_BlocksLockOnboardingPrivacyAndRunningDialogs()
    {
        Assert.Contains("只读锁定", GlobalSummonGuardPolicy.BlockReason(
            new GlobalSummonGuardState(true, false, false, false)));
        Assert.Contains("首次引导", GlobalSummonGuardPolicy.BlockReason(
            new GlobalSummonGuardState(false, true, false, false)));
        Assert.Contains("隐私说明", GlobalSummonGuardPolicy.BlockReason(
            new GlobalSummonGuardState(false, false, true, false)));
        Assert.Contains("任务", GlobalSummonGuardPolicy.BlockReason(
            new GlobalSummonGuardState(false, false, false, true)));

        Assert.Null(GlobalSummonGuardPolicy.BlockReason(default));
        Assert.True(GlobalSummonGuardPolicy.CanSummon(default));
    }

    [Fact]
    public void Controller_WhenLocked_StillRaisesSummonButOnlyWithTheReason()
    {
        var tracker = new RecordingFocusTracker();
        var controller = new GlobalSummonController(
            new FakeGlobalShortcutService(),
            new InMemoryGlobalSummonSettingsStore(),
            new StubGuardSource(new GlobalSummonGuardState(true, false, false, false)),
            tracker);

        GlobalSummonRequestedEventArgs? request = null;
        controller.SummonRequested += (_, e) => request = e;

        var allowed = controller.RequestSummon();

        Assert.False(allowed);
        Assert.NotNull(request);
        Assert.True(request!.IsBlocked);
        Assert.Contains("只读锁定", request.BlockedReason!);
        // 被拦下时不记前台窗口：没有什么可还的，也不该去碰别人的焦点。
        Assert.Equal(0, request.ForegroundWindow);
    }

    [Fact]
    public void Controller_WhenGuardsAreClear_PassesTheForegroundWindowAndCursor()
    {
        var tracker = new RecordingFocusTracker { Foreground = 0x4321 };
        var controller = new GlobalSummonController(
            new FakeGlobalShortcutService(),
            new InMemoryGlobalSummonSettingsStore(),
            new AlwaysOpenGlobalSummonGuardSource(),
            tracker);

        GlobalSummonRequestedEventArgs? request = null;
        controller.SummonRequested += (_, e) => request = e;

        Assert.True(controller.RequestSummon());
        Assert.NotNull(request);
        Assert.False(request!.IsBlocked);
        Assert.Equal(0x4321, request.ForegroundWindow);
        Assert.True(request.HasCursorPosition);
    }

    // ----------------------------- 焦点去向 -----------------------------

    [Fact]
    public void Close_AfterACommand_LeavesTheFocusToTheWindowItOpened()
    {
        var tracker = new RecordingFocusTracker();
        var controller = new GlobalSummonController(
            new FakeGlobalShortcutService(),
            new InMemoryGlobalSummonSettingsStore(),
            new AlwaysOpenGlobalSummonGuardSource(),
            tracker);
        controller.RequestSummon();

        var restored = controller.NotifyClosed(commandTookFocus: true);

        Assert.False(restored);
        Assert.Empty(tracker.Restored);
    }

    [Fact]
    public void Close_WithoutACommand_GivesTheFocusBackToTheWindowInFrontBeforeSummoning()
    {
        var tracker = new RecordingFocusTracker { Foreground = 0x77 };
        var controller = new GlobalSummonController(
            new FakeGlobalShortcutService(),
            new InMemoryGlobalSummonSettingsStore(),
            new AlwaysOpenGlobalSummonGuardSource(),
            tracker);
        controller.RequestSummon();

        var restored = controller.NotifyClosed(commandTookFocus: false);

        Assert.True(restored);
        Assert.Equal(new nint[] { 0x77 }, tracker.Restored);
    }

    [Fact]
    public void Close_WhenThePlatformCannotRestore_ReportsFailureInsteadOfPretending()
    {
        var tracker = new RecordingFocusTracker { CanRestore = false };
        var controller = new GlobalSummonController(
            new FakeGlobalShortcutService(),
            new InMemoryGlobalSummonSettingsStore(),
            new AlwaysOpenGlobalSummonGuardSource(),
            tracker);
        controller.RequestSummon();

        Assert.False(controller.NotifyClosed(commandTookFocus: false));
    }

    // ----------------------------- 落位 -----------------------------

    [Fact]
    public void Placement_CentersHorizontallyAndSitsAboveTheMiddle()
    {
        var area = new PixelRect(0, 0, 1920, 1040);

        var point = GlobalSummonPlacement.Compute(area, scaling: 1.0, widthDip: 720, heightDip: 460);

        Assert.Equal((1920 - 720) / 2, point.X);
        Assert.True(point.Y < (1040 - 460) / 2, "悬浮框应当居中偏上");
        Assert.True(point.Y >= area.Y);
    }

    [Fact]
    public void Placement_StaysOnScreenOn1366x768At125Percent()
    {
        // 1366×768 @125%：工作区约 1092×580 DIP。
        var area = new PixelRect(0, 0, 1366, 728);
        const double scale = 1.25;
        var width = GlobalSummonPlacement.ResolveWidth(area.Width / scale);
        var height = GlobalSummonPlacement.ResolveMaxHeight(area.Height / scale) + 120;

        var point = GlobalSummonPlacement.Compute(area, scale, width, height);

        Assert.InRange(width, 700, 760);
        Assert.True(point.X >= area.X);
        Assert.True(point.Y >= area.Y);
        Assert.True(point.X + (int)Math.Ceiling(width * scale) <= area.Right);
        Assert.True(point.Y + (int)Math.Ceiling(height * scale) <= area.Bottom);
    }

    [Fact]
    public void Placement_RespectsTheOriginOfASecondaryScreen()
    {
        var area = new PixelRect(1920, 0, 1920, 1080);

        var point = GlobalSummonPlacement.Compute(area, scaling: 1.5, widthDip: 720, heightDip: 460);

        Assert.True(point.X >= area.X);
        Assert.True(point.X + (int)Math.Ceiling(720 * 1.5) <= area.Right);
        Assert.True(point.Y >= area.Y);
    }

    [Fact]
    public void Placement_WhenTheWindowIsBiggerThanTheScreen_PinsItToTheTopLeft()
    {
        var area = new PixelRect(0, 0, 800, 600);

        var point = GlobalSummonPlacement.Compute(area, scaling: 1.0, widthDip: 1200, heightDip: 900);

        Assert.Equal(area.X, point.X);
        Assert.Equal(area.Y, point.Y);
    }

    // ----------------------------- 不联网 / 不调用模型 -----------------------------

    [Fact]
    public void GlobalSummonSources_IntroduceNoNetworkOrModelCalls()
    {
        // 注册与抓键是平台原生调用（不算联网），这里查的是整目录里
        // 任何可能联网或调用模型的标记。
        string[] modelOnly = { "OpenAiCompatible", "IAgentModelClient", "SendAsync", "HttpClient", "https://", "http://" };

        var offenders = new List<string>();
        foreach (var (path, text) in RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.App", "GlobalSummon"), ".cs"))
        {
            foreach (var token in modelOnly)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{Path.GetRelativePath(RepoRoot.Path, path)} 含标记「{token}」");
        }

        Assert.True(offenders.Count == 0, "全局唤起不得引入联网或模型调用：" + string.Join("；", offenders));
    }

    [Fact]
    public void Prefill_PutsTheQuestionInTheAgentInputWithoutSending()
    {
        var client = new CountingModelClient();
        var vm = new AgentViewModel(new InMemoryAgentWorkspaceStore(), modelClient: client);
        var turnsBefore = vm.TurnCount;

        // 这正是 AgentWindow.PrefillInput 做的事：只写输入框，不点发送。
        vm.Input = "帮我整理这份课表";

        Assert.Equal("帮我整理这份课表", vm.Input);
        Assert.Equal(turnsBefore, vm.TurnCount);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void PrefillSources_NeverCallSend()
    {
        var window = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Agent", "AgentWindow.axaml.cs"));
        var start = window.IndexOf("public void PrefillInput", StringComparison.Ordinal);
        Assert.True(start > 0, "未能定位 PrefillInput，测试需随源码更新");
        var end = window.IndexOf("/// <summary>走查取证用的一行状态", start, StringComparison.Ordinal);
        Assert.True(end > start);

        var body = window[start..end];
        Assert.DoesNotContain("SendAsync", body);
        Assert.DoesNotContain("Send()", body);

        var coordinator = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "CommandPalette", "AppWindowCoordinator.cs"));
        var prefillStart = coordinator.IndexOf("public async Task<CommandPaletteOutcome> PrefillAgentAsync", StringComparison.Ordinal);
        Assert.True(prefillStart > 0);
        var prefillEnd = coordinator.IndexOf("public string? GetUnavailableReason", prefillStart, StringComparison.Ordinal);
        Assert.True(prefillEnd > prefillStart);
        Assert.DoesNotContain("SendAsync", coordinator[prefillStart..prefillEnd]);
    }

    // ----------------------------- 装配与走查 -----------------------------

    [Fact]
    public void Walkthrough_NeverRegistersAHotkeyOrTouchesTheRealSettings()
    {
        var service = GlobalShortcutServiceFactory.Create(isWalkthrough: true);

        Assert.False(service.IsSupported);
        Assert.False(service.Register(GlobalShortcutGesture.Default).Succeeded);

        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));
        Assert.Contains("GlobalShortcutServiceFactory.Create(isWalkthrough)", app);
        Assert.Contains("new InMemoryGlobalSummonSettingsStore()", app);
        Assert.Contains("new FileGlobalSummonSettingsStore()", app);
        Assert.Contains("--global-summon-shot", app);
    }

    [Fact]
    public void PaletteHost_NoLongerBindsToTheConcreteMainWindow()
    {
        var host = RepoRoot.Read(Path.Combine(
            "src", "TeachCraft.App", "CommandPalette", "MainWindowCommandPaletteHost.cs"));

        Assert.DoesNotContain("using TeachCraft.App.Views;", host);
        Assert.DoesNotContain("MainWindow _window", host);
        Assert.Contains("IAppWindowCoordinator", host);

        // 两层入口共用同一个分发实现：谁也不许自己再写一份。
        var dispatcher = RepoRoot.Read(Path.Combine(
            "src", "TeachCraft.App", "CommandPalette", "Core", "CommandPaletteDispatcher.cs"));
        Assert.Contains("CommandPaletteTargetKind.App => host.OpenAppAsync", dispatcher);
    }

    [Fact]
    public void SummonWindow_IsBorderlessTaskbarFreeTopmostAndNarrowerThanTheMainWindow()
    {
        var xaml = RepoRoot.Read(Path.Combine(
            "src", "TeachCraft.App", "GlobalSummon", "GlobalSummonWindow.axaml"));

        Assert.Contains("ShowInTaskbar=\"False\"", xaml);
        Assert.Contains("WindowDecorations=\"None\"", xaml);
        Assert.Contains("Topmost=\"True\"", xaml);
        Assert.Contains("CanResize=\"False\"", xaml);
        Assert.Contains("Width=\"720\"", xaml);
        // 不复用主窗口视觉树：悬浮框是独立窗口。
        Assert.DoesNotContain("CommandPaletteOverlay", xaml);
    }

    [Fact]
    public void SettingsPage_OffersTheSummonSettingEntry()
    {
        // 全局唤起入口从侧栏底部搬进了设置中心「常规与唤起」。
        var xaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "SettingsPageView.axaml"));
        var code = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));

        Assert.Contains("GlobalSummonSettingsView", xaml);
        Assert.Contains("全局唤起", xaml);
        Assert.Contains("GlobalSummonSettingsViewModel", code);
    }

    [Fact]
    public void App_WiresTheGuardsSoTheGlobalEntryCannotBypassThem()
    {
        var app = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));

        // 守卫来源必须是真的：锁定服务 + 引导 + 隐私浮层 + 运行中的对话框。
        Assert.Contains("new MainWindowGlobalSummonGuardSource(window, viewModel, securityRuntime.Service)", app);
        // 守卫变化时已经开着的悬浮框立刻让位。
        Assert.Contains("summonViewModel.Close(commandTookFocus: false)", app);
        // 关闭后焦点去向由控制器决定：命令打开了窗口就归它，否则还给召唤前的系统窗口。
        Assert.Contains("summonController.NotifyClosed(e.CommandTookFocus)", app);

        var guard = RepoRoot.Read(Path.Combine(
            "src", "TeachCraft.App", "GlobalSummon", "MainWindowGlobalSummonGuardSource.cs"));
        Assert.Contains("SecurityPanel.IsLocked", guard);
        Assert.Contains("Oobe.IsOpen", guard);
        Assert.Contains("IsPrivacyPopoverOpen", guard);
        Assert.Contains("IsRunDialogOpen", guard);
    }

    private sealed class CountingModelClient : IAgentModelClient
    {
        public List<AgentChatRequest> Requests { get; } = new();

        public Task<AgentChatResult> CompleteAsync(
            AgentChatRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(AgentChatResult.Ok("模型回答"));
        }
    }
}
