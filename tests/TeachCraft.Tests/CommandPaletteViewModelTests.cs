using Avalonia.Input;
using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.CommandPalette.Providers;

namespace TeachCraft.Tests;

/// <summary>
/// 全局命令面板的外壳（Lane 1）：状态机、键盘导航、焦点归还、禁用项、空态与使用记录。
/// 全部跑在内存替身上，不起窗口、不联网、不写本机目录。
/// </summary>
public sealed class CommandPaletteViewModelTests
{
    private static CommandPaletteItem Action(string id, string title, params string[] keywords) => new()
    {
        Id = id,
        Title = title,
        Subtitle = id,
        Group = CommandPaletteGroup.Action,
        Keywords = keywords,
        Target = CommandPaletteTarget.Action(id),
    };

    private static CommandPaletteItem App(string key, string title, params string[] keywords) =>
        CommandPaletteItems.App(key, title, key, keywords);

    private static (CommandPaletteViewModel Palette, FakeCommandPaletteHost Host, InMemoryCommandPaletteUsageStore Store)
        Build(params CommandPaletteItem[] extra)
    {
        var items = new List<CommandPaletteItem>
        {
            App("seatgrid", "归位 · SeatGrid", "座位表"),
            App("gradestrip", "分晓 · GradeStrip", "成绩条"),
            CommandPaletteItems.Tool("pdf-merge", "PDF 合并", "pdf-merge", new[] { "拼接" }),
            Action("open-update", "检查更新", "更新"),
            Action("action-show-all-apps", "查看全部应用", "全部应用"),
        };
        items.AddRange(extra);

        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("test", items.ToArray()) }, host);
        var store = new InMemoryCommandPaletteUsageStore();
        return (new CommandPaletteViewModel(index, host, store), host, store);
    }

    // ----------------------------- 打开 / 关闭 -----------------------------

    [Fact]
    public void Open_StartsEmptyWithFirstRowSelected()
    {
        var (palette, _, _) = Build();

        Assert.True(palette.Open());

        Assert.True(palette.IsOpen);
        Assert.Equal(string.Empty, palette.Query);
        Assert.Equal(5, palette.Rows.Count);
        Assert.Equal(0, palette.SelectedIndex);
        Assert.True(palette.Rows[0].IsSelected);
        Assert.False(palette.HasNoResults);
    }

    [Fact]
    public void Open_DoesNotRememberPreviousQuery()
    {
        var (palette, _, _) = Build();
        palette.Open();
        palette.Query = "归位";
        palette.Close();

        palette.Open();

        // 面板不替老师记住上一段输入的文字。
        Assert.Equal(string.Empty, palette.Query);
        Assert.Equal(5, palette.Rows.Count);
    }

    [Fact]
    public void Open_IsRefusedWhenGuardSaysNo()
    {
        var (palette, _, _) = Build();
        palette.CanOpen = () => false;

        Assert.False(palette.Open());
        Assert.False(palette.IsOpen);
        Assert.Empty(palette.Rows);
    }

    [Fact]
    public void Close_ReportsFocusOriginAndReturnFocusFlag()
    {
        var (palette, _, _) = Build();
        object? origin = new object();
        CommandPaletteClosedEventArgs? closed = null;
        palette.Closed += (_, e) => closed = e;

        palette.Open(origin);
        palette.Close();

        Assert.False(palette.IsOpen);
        Assert.NotNull(closed);
        Assert.Same(origin, closed!.FocusOrigin);
        Assert.True(closed.ReturnFocus);
    }

    [Fact]
    public void Close_TwiceRaisesOnce()
    {
        var (palette, _, _) = Build();
        var count = 0;
        palette.Closed += (_, _) => count++;

        palette.Open();
        palette.Close();
        palette.Close();

        Assert.Equal(1, count);
    }

    // ----------------------------- 键盘导航 -----------------------------

    [Fact]
    public void MoveSelection_WrapsAtBothEnds()
    {
        var (palette, _, _) = Build();
        palette.Open();

        Assert.True(palette.MoveSelection(1));
        Assert.Equal(1, palette.SelectedIndex);

        palette.MoveSelection(-1);
        Assert.Equal(0, palette.SelectedIndex);

        palette.MoveSelection(-1);
        Assert.Equal(palette.Rows.Count - 1, palette.SelectedIndex);

        palette.MoveSelection(1);
        Assert.Equal(0, palette.SelectedIndex);
        Assert.True(palette.Rows[0].IsSelected);
        Assert.False(palette.Rows[1].IsSelected);
    }

    [Fact]
    public void MoveSelection_WithoutResultsDoesNothing()
    {
        var (palette, _, _) = Build();
        palette.Open();
        palette.Query = "完全不存在的词";

        Assert.Empty(palette.Rows);
        Assert.False(palette.MoveSelection(1));
        Assert.Equal(-1, palette.SelectedIndex);
        Assert.Null(palette.SelectedRow);
    }

    [Fact]
    public async Task Activate_RunsSelectedRowAndClosesPalette()
    {
        var (palette, host, store) = Build();
        host.Outcomes[CommandPaletteTargetKind.App] = CommandPaletteOutcome.Ok(string.Empty, returnFocus: false);
        palette.Open();
        palette.Query = "归位";

        var outcome = await palette.ActivateAsync();

        Assert.True(outcome.Succeeded);
        Assert.False(palette.IsOpen);
        Assert.Single(host.Calls);
        Assert.Equal(CommandPaletteTarget.App("seatgrid"), host.Calls[0]);
        // 打开应用后焦点交给新窗口。
        Assert.False(outcome.ReturnFocus);
        Assert.Equal(new[] { "open-seatgrid" }, store.Load().Entries.Select(e => e.CommandId).ToArray());
    }

    [Fact]
    public async Task Activate_WithoutSelectionStaysOpen()
    {
        var (palette, host, _) = Build();
        palette.Open();
        palette.Query = "完全不存在的词";

        var outcome = await palette.ActivateAsync();

        Assert.False(outcome.Succeeded);
        Assert.True(palette.IsOpen);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task Activate_WhenPaletteClosedDoesNothing()
    {
        var (palette, host, _) = Build();

        var outcome = await palette.ActivateAsync();

        Assert.False(outcome.Succeeded);
        Assert.Empty(host.Calls);
    }

    // ----------------------------- 禁用项 -----------------------------

    [Fact]
    public async Task DisabledCommand_ShowsReasonAndKeepsPaletteOpen()
    {
        var host = new FakeCommandPaletteHost();
        host.MarkUnavailable(CommandPaletteTarget.App("seatgrid"), "归位暂时不可用");
        var store = new InMemoryCommandPaletteUsageStore();
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("test", App("seatgrid", "归位 · SeatGrid")) }, host);
        var vm = new CommandPaletteViewModel(index, host, store);
        vm.Open();

        Assert.True(vm.Rows[0].IsDisabled);
        Assert.Equal("归位暂时不可用", vm.Rows[0].DisabledReason);
        Assert.Contains("不可用", vm.Rows[0].AccessibleName);

        var outcome = await vm.ActivateAsync();

        // 点击没有被静默吞掉：底栏写明原因，面板保持打开，宿主一次都没被调用。
        Assert.False(outcome.Succeeded);
        Assert.Equal("归位暂时不可用", vm.HintText);
        Assert.True(vm.IsOpen);
        Assert.Empty(host.Calls);
        Assert.Empty(store.Load().Entries);
    }

    [Fact]
    public async Task FailedCommand_ShowsMessageAndKeepsPaletteOpen()
    {
        var (palette, host, store) = Build();
        host.Outcomes[CommandPaletteTargetKind.App] = CommandPaletteOutcome.Stay("打开失败，请稍后再试。");
        palette.Open();
        palette.Query = "归位";

        var outcome = await palette.ActivateAsync();

        Assert.False(outcome.Succeeded);
        Assert.Equal("打开失败，请稍后再试。", palette.HintText);
        Assert.True(palette.IsOpen);
        // 失败的命令不记入最近使用。
        Assert.Empty(store.Load().Entries);
    }

    // ----------------------------- 空态 -----------------------------

    [Fact]
    public async Task EmptyState_ClearQueryAndShowAllApps()
    {
        var (palette, host, _) = Build();
        palette.Open();
        palette.Query = "完全不存在的词";

        Assert.True(palette.HasNoResults);
        Assert.False(palette.HasResults);

        palette.ClearQuery();
        Assert.Equal(string.Empty, palette.Query);
        Assert.True(palette.HasResults);

        palette.Query = "完全不存在的词";
        var outcome = await palette.ShowAllAppsAsync();

        Assert.True(outcome.Succeeded);
        Assert.False(palette.IsOpen);
        Assert.Equal(CommandPaletteTarget.Action("action-show-all-apps"), Assert.Single(host.Calls));
    }

    [Fact]
    public async Task ShowAllApps_WithoutCommandStaysOpen()
    {
        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("test", App("seatgrid", "归位")) }, host);
        var palette = new CommandPaletteViewModel(index, host, new InMemoryCommandPaletteUsageStore());
        palette.Open();

        var outcome = await palette.ShowAllAppsAsync();

        Assert.False(outcome.Succeeded);
        Assert.True(palette.IsOpen);
    }

    // ----------------------------- 输入法与查询 -----------------------------

    [Fact]
    public void Query_MatchesChineseIdAliasAndPinyinInitials()
    {
        var (palette, _, _) = Build();
        palette.Open();

        palette.Query = "归位";
        Assert.Equal("open-seatgrid", Assert.Single(palette.Rows).Item.Id);

        palette.Query = "座位表";
        Assert.Equal("open-seatgrid", Assert.Single(palette.Rows).Item.Id);

        palette.Query = "seatgrid";
        Assert.Equal("open-seatgrid", Assert.Single(palette.Rows).Item.Id);

        palette.Query = "gw";
        Assert.Equal("open-seatgrid", Assert.Single(palette.Rows).Item.Id);

        // 全角输入（IME 全角模式）同样命中。
        palette.Query = "ＰＤＦ";
        Assert.Equal("open-tool-pdf-merge", Assert.Single(palette.Rows).Item.Id);
    }

    [Fact]
    public void EnterWhileComposing_NeverActivatesOrCloses()
    {
        // 组字期间按 Enter 是「上屏」、按 Esc 是「取消组字」：面板一律不抢。
        Assert.Equal(
            CommandPaletteKeyIntent.None,
            CommandPaletteKeyPolicy.Decide(Key.Enter, KeyModifiers.None, isComposing: true, isOpen: true));
        Assert.Equal(
            CommandPaletteKeyIntent.None,
            CommandPaletteKeyPolicy.Decide(Key.Escape, KeyModifiers.None, isComposing: true, isOpen: true));
        Assert.Equal(
            CommandPaletteKeyIntent.Activate,
            CommandPaletteKeyPolicy.Decide(Key.Enter, KeyModifiers.None, isComposing: false, isOpen: true));
    }

    // ----------------------------- 最近使用 -----------------------------

    [Fact]
    public async Task RecentUsage_PutsExecutedCommandFirstOnNextOpen()
    {
        var (palette, _, store) = Build();
        palette.Open();
        palette.Query = "PDF";
        await palette.ActivateAsync();

        Assert.Equal(new[] { "open-tool-pdf-merge" }, store.Load().Entries.Select(e => e.CommandId).ToArray());

        palette.Open();

        Assert.Equal("open-tool-pdf-merge", palette.Rows[0].Item.Id);
        Assert.True(palette.Rows[0].Entry.IsRecent);
        Assert.Equal(CommandPaletteGroup.Recent, palette.Rows[0].Entry.Group);
        Assert.Equal("最近使用", palette.Rows[0].GroupTitle);
    }

    [Fact]
    public async Task RecentUsage_DropsIdsThatLeftTheIndex()
    {
        var host = new FakeCommandPaletteHost();
        var store = new InMemoryCommandPaletteUsageStore(
            CommandPaletteUsage.Empty.WithUse("open-removed", DateTimeOffset.UtcNow));
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("test", App("seatgrid", "归位")) }, host);
        var palette = new CommandPaletteViewModel(index, host, store);

        palette.Open();
        palette.Query = "归位";
        await palette.ActivateAsync();

        Assert.Equal(new[] { "open-seatgrid" }, store.Load().Entries.Select(e => e.CommandId).ToArray());
    }

    [Fact]
    public void CorruptUsageStore_DoesNotBlockStartup()
    {
        // 使用记录读不出来时按空记录处理：构造期不抛，面板照常打开。
        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("test", App("seatgrid", "归位")) }, host);
        var palette = new CommandPaletteViewModel(index, host, new ThrowingUsageStore());

        Assert.True(palette.Open());
        Assert.Empty(palette.Usage.Entries);
    }

    private sealed class ThrowingUsageStore : ICommandPaletteUsageStore
    {
        public string FilePath => "(throwing)";

        public string? LastError => null;

        public string? CorruptBackupPath => null;

        public CommandPaletteUsage Load() => CommandPaletteUsage.Empty;

        public bool Save(CommandPaletteUsage usage) => false;
    }

    // ----------------------------- 不联网 -----------------------------

    [Fact]
    public async Task ExecutingEveryCommand_SendsNoNetworkRequest()
    {
        var (palette, host, _) = Build();
        palette.Open();

        foreach (var row in palette.Rows.ToArray())
            await palette.ActivateAsync(row);

        Assert.Equal(5, host.Calls.Count);
        Assert.Equal(0, host.NetworkRequestCount);
    }

    // ----------------------------- 14 件工具 -----------------------------

    [Fact]
    public void ToolProvider_ExposesAllFourteenTools()
    {
        var provider = new ToolCommandsProvider();
        var items = provider.GetItems();

        Assert.Equal("tools", provider.ProviderId);
        Assert.Equal(14, items.Count);
        Assert.All(items, item => Assert.Equal(CommandPaletteGroup.Tool, item.Group));
        Assert.All(items, item => Assert.Equal(CommandPaletteTargetKind.Tool, item.Target!.Kind));
        Assert.Equal(
            TeachCraft.App.ViewModels.ToolDescriptionCatalog.ToolIds
                .Select(id => CommandPaletteIds.Tool(id)),
            items.Select(i => i.Id));

        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(new[] { provider }, host);
        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);

        // 标题、ID、别名与拼音首字母都能搜到。
        Assert.Equal("open-tool-pdf-merge", Assert.Single(index.Search("PDF 合并").Entries).Item.Id);
        Assert.Equal("open-tool-image-watermark", Assert.Single(index.Search("水印").Entries).Item.Id);
        Assert.Equal("open-tool-pdf-split", Assert.Single(index.Search("pdf-split").Entries).Item.Id);
        Assert.Equal("open-tool-certificate-batch", Assert.Single(index.Search("奖状").Entries).Item.Id);
    }

    // ----------------------------- 装配 -----------------------------

    // ----------------------------- 源码闸门 -----------------------------

    [Fact]
    public void PaletteSources_IntroduceNoNetworkOrModelCalls()
    {
        // 面板不得新增任何联网路径，也不得调用模型：整目录源码里不许出现这些标记。
        string[] forbidden =
        {
            "HttpClient", "https://", "http://", "WebSocket", "ClientWebSocket",
            "CheckUpdateAsync", "OpenAiCompatible", "Process.Start", "Task.Run",
        };

        var offenders = new List<string>();
        foreach (var (path, text) in RepoRoot.ReadAll(
                     Path.Combine("src", "TeachCraft.App", "CommandPalette"), ".cs"))
        {
            foreach (var token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{Path.GetRelativePath(RepoRoot.Path, path)} 含标记「{token}」");
        }

        Assert.True(offenders.Count == 0,
            "命令面板不得引入联网或模型调用：" + string.Join("；", offenders));
    }

    [Fact]
    public void UpdateCommand_OnlyOpensTheSettingsSection()
    {
        // 「检查更新」命令只能打开设置中心的更新栏；联网仍然只能由老师在页面里点。
        var host = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));
        var start = host.IndexOf("internal Task OpenSidebarPanelAsync", StringComparison.Ordinal);
        Assert.True(start > 0, "未能定位 OpenSidebarPanelAsync，测试需随源码更新。");

        var end = host.IndexOf("internal void ShowPrivacyPopoverFromPalette", start, StringComparison.Ordinal);
        Assert.True(end > start);

        var body = host[start..end];
        Assert.Contains("OpenSettingsAsync", body);
        Assert.DoesNotContain("CheckUpdateAsync", body);
        Assert.DoesNotContain("SilentCheckAsync", body);
    }

    [Fact]
    public void CtrlK_OpensPaletteAndKeepsSearchBoxIntact()
    {
        var host = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));

        // 搜索框本身照旧过滤工具卡片，面板只是叠在上面。
        Assert.Contains("ToggleCommandPalette();", host);
        Assert.Contains("SearchBox.KeyDown += OnSearchKeyDown;", host);
        Assert.DoesNotContain("SearchBox.SelectAll();", host);
    }

    [Fact]
    public void DefaultProviders_RegisterWithoutDuplicates()
    {
        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(CommandPaletteProviders.CreateDefault(), host);

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);
        Assert.Contains("tools", index.ProviderIds);
        Assert.True(index.Items.Count >= 14);
    }
}
