using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.GlobalSummon;

namespace TeachCraft.Tests;

/// <summary>
/// 全局唤起框的状态机：本地结果永远优先、「询问知微 Agent」只预填不发送、
/// 查询与提问正文不进最近使用。全部跑在内存替身上，不起窗口、不联网、不写本机目录。
/// </summary>
public sealed class GlobalSummonViewModelTests
{
    private static (GlobalSummonViewModel Vm, FakeAppWindowCoordinator Coordinator) Build(
        ICommandPaletteUsageStore? usageStore = null)
    {
        var coordinator = new FakeAppWindowCoordinator(usageStore);
        var index = new CommandPaletteIndex(CommandPaletteProviders.CreateDefault(), coordinator);
        return (new GlobalSummonViewModel(index, coordinator, coordinator.UsageStore), coordinator);
    }

    private static GlobalSummonRowViewModel AskRow(GlobalSummonViewModel vm) =>
        vm.Rows.Single(row => row.IsAskAgent);

    // ----------------------------- 结果与默认选择 -----------------------------

    [Fact]
    public void Open_EmptyQuery_ShowsCommandsAndNoAskAgentRow()
    {
        var (vm, _) = Build();

        vm.Open();

        Assert.True(vm.IsOpen);
        Assert.Equal(string.Empty, vm.Query);
        Assert.NotEmpty(vm.Rows);
        Assert.False(vm.HasAskAgentRow);
        Assert.True(vm.HasLocalResults);
        Assert.Equal(0, vm.SelectedIndex);
    }

    [Fact]
    public void Query_AppendsTheAskAgentRowAfterEveryLocalResult()
    {
        var (vm, _) = Build();
        vm.Open();

        vm.Query = "归位";

        Assert.True(vm.HasLocalResults);
        Assert.True(vm.HasAskAgentRow);
        Assert.True(vm.Rows[^1].IsAskAgent);
        // 本地结果永远排在前面：Agent 提问行只能是最后一行。
        Assert.All(vm.Rows.Take(vm.Rows.Count - 1), row => Assert.False(row.IsAskAgent));
        Assert.Equal("询问知微 Agent：归位", vm.Rows[^1].Title);
    }

    [Fact]
    public void Query_DefaultSelectionIsTheBestLocalMatch()
    {
        var (vm, _) = Build();
        vm.Open();

        vm.Query = "归位";

        Assert.Equal(0, vm.SelectedIndex);
        Assert.False(vm.SelectedRow!.IsAskAgent);
    }

    [Fact]
    public async Task Enter_WithLocalResults_ExecutesTheLocalCommandOnly()
    {
        var (vm, coordinator) = Build();
        vm.Open();
        vm.Query = "归位";
        var expected = vm.SelectedRow!.Command!.Item;

        var outcome = await vm.ActivateAsync();

        Assert.True(outcome.Succeeded);
        Assert.Single(coordinator.Calls);
        Assert.Empty(coordinator.PrefilledQuestions);
        Assert.Equal(expected.Id, coordinator.UsageStore.Load().Entries.Single().CommandId);
        Assert.False(vm.IsOpen);
    }

    [Fact]
    public async Task Query_WithoutLocalMatch_SelectsNothingSoEnterSendsNothing()
    {
        var (vm, coordinator) = Build();
        vm.Open();

        vm.Query = "这条命令本机一定没有xyz";

        Assert.False(vm.HasLocalResults);
        Assert.True(vm.HasAskAgentRow);
        // 本地一条都没有时默认不选中任何行：回车因此不会把问题发给模型。
        Assert.Equal(-1, vm.SelectedIndex);
        Assert.Null(vm.SelectedRow);

        var outcome = await vm.ActivateAsync();

        Assert.False(outcome.Succeeded);
        Assert.Empty(coordinator.PrefilledQuestions);
        Assert.Equal(0, coordinator.ModelRequestCount);
        Assert.True(vm.IsOpen);
    }

    // ----------------------------- 询问知微 Agent -----------------------------

    [Fact]
    public async Task AskAgent_OnlyPrefillsAndNeverSends()
    {
        var (vm, coordinator) = Build();
        vm.Open();
        vm.Query = "帮我整理这份课表";

        var outcome = await vm.ActivateAsync(AskRow(vm));

        Assert.True(outcome.Succeeded);
        Assert.Equal(new[] { "帮我整理这份课表" }, coordinator.PrefilledQuestions);
        // 只预填：模型请求数必须还是 0（模型关闭时更不可能有请求）。
        Assert.Equal(0, coordinator.ModelRequestCount);
        Assert.Equal(0, coordinator.NetworkRequestCount);
        Assert.False(vm.IsOpen);
    }

    [Fact]
    public async Task AskAgent_NeedsAnExplicitSelection()
    {
        var (vm, coordinator) = Build();
        vm.Open();
        vm.Query = "归位";

        // 默认选中的是本地命令；不明确选中那一行，Agent 流程不会被触发。
        Assert.False(vm.SelectedRow!.IsAskAgent);
        Assert.True(vm.SelectRow(vm.Rows.Count - 1));
        Assert.True(vm.SelectedRow!.IsAskAgent);

        await vm.ActivateAsync();

        Assert.Single(coordinator.PrefilledQuestions);
        Assert.Equal("归位", coordinator.PrefilledQuestions[0]);
    }

    [Fact]
    public async Task AskAgent_DoesNotRecordUsage()
    {
        var (vm, coordinator) = Build();
        vm.Open();
        vm.Query = "帮我整理这份课表";

        await vm.ActivateAsync(AskRow(vm));

        Assert.Empty(coordinator.UsageStore.Load().Entries);
    }

    [Fact]
    public async Task AskAgent_WhenTheWindowCannotOpen_StaysOpenAndExplains()
    {
        var (vm, coordinator) = Build();
        coordinator.NextPrefillOutcome = CommandPaletteOutcome.Stay("打开 Agent 失败。");
        vm.Open();
        vm.Query = "帮我整理这份课表";

        var outcome = await vm.ActivateAsync(AskRow(vm));

        Assert.False(outcome.Succeeded);
        Assert.True(vm.IsOpen);
        Assert.Equal("打开 Agent 失败。", vm.HintText);
    }

    // ----------------------------- 最近使用 -----------------------------

    [Fact]
    public async Task Usage_FileOnlyEverContainsCommandIdsAndTimes()
    {
        using var dir = new TempDir();
        var store = new CommandPaletteUsageFileStore(dir.Path);
        var (vm, _) = Build(store);
        vm.Open();

        // 先走一次「询问 Agent」：它不记使用记录，文件里不该出现任何东西。
        vm.Query = "帮我整理这份课表";
        await vm.ActivateAsync(AskRow(vm));
        Assert.True(!File.Exists(store.FilePath) || !File.ReadAllText(store.FilePath).Contains("帮我整理这份课表"));

        // 再执行一条本地命令：文件里只有稳定命令 ID 与时间，没有查询文字。
        vm.Open();
        vm.Query = "归位";
        var item = vm.SelectedRow!.Command!.Item;
        await vm.ActivateAsync();

        var text = File.ReadAllText(store.FilePath);
        Assert.Contains(item.Id, text);
        Assert.DoesNotContain("归位", text);
        Assert.DoesNotContain("帮我整理这份课表", text);
    }

    // ----------------------------- 守卫与禁用项 -----------------------------

    [Fact]
    public async Task Blocked_ShowsTheReasonAndExecutesNothing()
    {
        var (vm, coordinator) = Build();

        vm.Open("当前处于只读锁定状态，验证身份解锁后才能唤起命令。");
        vm.Query = "归位";

        Assert.True(vm.IsBlocked);
        Assert.False(vm.HasLocalResults);
        Assert.False(vm.HasAskAgentRow);
        Assert.Equal(-1, vm.SelectedIndex);

        var outcome = await vm.ActivateAsync();

        Assert.False(outcome.Succeeded);
        Assert.Empty(coordinator.Calls);
        Assert.Empty(coordinator.PrefilledQuestions);
        Assert.True(vm.IsOpen);
    }

    [Fact]
    public async Task Blocked_EvenAnExplicitRowClickExecutesNothing()
    {
        var (vm, coordinator) = Build();
        vm.Open("首次引导正在显示，结束引导后才能唤起命令。");

        // 被拦下时一行都不列；即使有人硬把一行塞进来点，也执行不了。
        Assert.Empty(vm.Rows);
        var outcome = await vm.ActivateAsync(GlobalSummonRowViewModel.ForAskAgent("帮我整理这份课表"));

        Assert.False(outcome.Succeeded);
        Assert.Empty(coordinator.Calls);
        Assert.Empty(coordinator.PrefilledQuestions);
    }

    [Fact]
    public async Task DisabledCommand_StaysOpenAndShowsTheReason()
    {
        var coordinator = new FakeAppWindowCoordinator()
            .MarkUnavailable(CommandPaletteTarget.Panel("security"), "演示不可用");
        var index = new CommandPaletteIndex(CommandPaletteProviders.CreateDefault(), coordinator);
        var vm = new GlobalSummonViewModel(index, coordinator, coordinator.UsageStore);
        vm.Open();
        vm.Query = "安全";

        var disabled = vm.Rows.First(row => !row.IsAskAgent && !row.IsEnabled);
        var outcome = await vm.ActivateAsync(disabled);

        Assert.False(outcome.Succeeded);
        Assert.Equal("演示不可用", vm.HintText);
        Assert.True(vm.IsOpen);
        Assert.Empty(coordinator.Calls);
    }

    // ----------------------------- 键盘 -----------------------------

    [Fact]
    public void MoveSelection_WrapsAndPages()
    {
        var (vm, _) = Build();
        vm.Open();
        var total = vm.Rows.Count;

        vm.MoveSelection(-1);
        Assert.Equal(total - 1, vm.SelectedIndex);

        vm.MoveSelection(1);
        Assert.Equal(0, vm.SelectedIndex);

        var before = vm.SelectedIndex;
        vm.MovePage(1);
        Assert.NotEqual(before, vm.SelectedIndex);
    }

    [Fact]
    public void Close_ReportsWhetherACommandTookTheFocus()
    {
        var (vm, _) = Build();
        GlobalSummonClosedEventArgs? closed = null;
        vm.Closed += (_, e) => closed = e;

        vm.Open();
        vm.Close(commandTookFocus: true);

        Assert.False(vm.IsOpen);
        Assert.NotNull(closed);
        Assert.True(closed!.CommandTookFocus);
    }

    [Fact]
    public void KeyPolicy_ReusesTheInAppPaletteAndAddsPaging()
    {
        Assert.Equal(
            GlobalSummonKeyIntent.MoveDown,
            GlobalSummonKeyPolicy.Decide(Avalonia.Input.Key.Down, Avalonia.Input.KeyModifiers.None, isComposing: false));
        Assert.Equal(
            GlobalSummonKeyIntent.Activate,
            GlobalSummonKeyPolicy.Decide(Avalonia.Input.Key.Enter, Avalonia.Input.KeyModifiers.None, isComposing: false));
        Assert.Equal(
            GlobalSummonKeyIntent.Close,
            GlobalSummonKeyPolicy.Decide(Avalonia.Input.Key.Escape, Avalonia.Input.KeyModifiers.None, isComposing: false));
        Assert.Equal(
            GlobalSummonKeyIntent.PageDown,
            GlobalSummonKeyPolicy.Decide(Avalonia.Input.Key.PageDown, Avalonia.Input.KeyModifiers.None, isComposing: false));
        Assert.Equal(
            GlobalSummonKeyIntent.PageUp,
            GlobalSummonKeyPolicy.Decide(Avalonia.Input.Key.PageUp, Avalonia.Input.KeyModifiers.None, isComposing: false));

        // 组字期间的 Enter / Esc 归输入法，不归悬浮框。
        Assert.Equal(
            GlobalSummonKeyIntent.None,
            GlobalSummonKeyPolicy.Decide(Avalonia.Input.Key.Enter, Avalonia.Input.KeyModifiers.None, isComposing: true));
    }
}
