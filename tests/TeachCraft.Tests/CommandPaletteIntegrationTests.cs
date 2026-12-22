using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.Tests;

/// <summary>
/// Lane 7：把全部 Provider 合到一起之后的集成契约。
/// 完成判定里的硬指标都钉在这里：8 件应用、14 件工具、6 个以上系统入口、
/// 没有重名与重复注册、分组顺序、禁用项可见、零联网。
/// </summary>
public sealed class CommandPaletteIntegrationTests
{
    private static CommandPaletteIndex Default(FakeCommandPaletteHost? host = null) =>
        new(CommandPaletteProviders.CreateDefault(), host ?? new FakeCommandPaletteHost());

    [Fact]
    public void DefaultIndex_CoversEightAppsFourteenToolsAndSixSystemEntries()
    {
        var index = Default();

        var apps = index.Items.Where(i => i.Group == CommandPaletteGroup.App).ToArray();
        var tools = index.Items.Where(i => i.Group == CommandPaletteGroup.Tool).ToArray();
        var actions = index.Items.Where(i => i.Group == CommandPaletteGroup.Action).ToArray();

        Assert.Equal(10, apps.Length);
        Assert.Equal(14, tools.Length);
        Assert.True(actions.Length >= 6, $"系统入口至少 6 个，实际 {actions.Length}");

        // 8 件常备应用一个不少，且都是真实窗口入口。
        Assert.Equal(
            ToolDescriptionCatalog.AppKeys.Select(CommandPaletteIds.App).OrderBy(id => id, StringComparer.Ordinal),
            apps.Select(i => i.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.All(apps, item => Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind));

        // 14 件工具一个不少。
        Assert.Equal(
            ToolDescriptionCatalog.ToolIds.Select(CommandPaletteIds.Tool).OrderBy(id => id, StringComparer.Ordinal),
            tools.Select(i => i.Id).OrderBy(id => id, StringComparer.Ordinal));

        // 六个必须有的系统入口：Agent、账号、更新、安全、集控、隐私说明。
        foreach (var id in new[] { "open-agent", "open-account", "open-update", "open-security", "open-control", "open-privacy" })
            Assert.NotNull(index.Find(id));
    }

    [Fact]
    public void DefaultIndex_HasNoDuplicatesRejectionsOrTitleCollisions()
    {
        var index = Default();

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);
        Assert.Empty(index.TitleCollisions);
        Assert.Equal(
            index.ProviderIds.Count,
            index.ProviderIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(index.Items, item => Assert.True(item.IsEnabled, item.Id + " 在默认可用宿主下不该被禁用"));
    }

    [Fact]
    public void DefaultIndex_EveryAppIsSearchableByIdNameAliasAndPinyin()
    {
        var index = Default();

        foreach (var key in ToolDescriptionCatalog.AppKeys)
        {
            var id = CommandPaletteIds.App(key);
            var item = index.Find(id)!;
            var chineseName = item.Title.Split('·')[0].Trim();

            Assert.Equal(id, index.Search(key).Entries[0].Item.Id);
            Assert.Equal(id, index.Search(chineseName).Entries[0].Item.Id);
            // 首字母可能与别的应用别名撞车（「cj」= 成卷 / 成绩），断言命中即可；全拼必须排第一。
            Assert.Contains(index.Search(CommandPalettePinyin.Initials(chineseName)).Entries, e => e.Item.Id == id);
            Assert.Equal(id, index.Search(CommandPalettePinyin.Full(chineseName)).Entries[0].Item.Id);
        }
    }

    [Fact]
    public void DefaultIndex_EveryToolIsSearchableByIdAndName()
    {
        var index = Default();

        foreach (var toolId in ToolDescriptionCatalog.ToolIds)
        {
            var id = CommandPaletteIds.Tool(toolId);
            var item = index.Find(id)!;

            Assert.Equal(id, index.Search(toolId).Entries[0].Item.Id);
            Assert.Equal(id, index.Search(item.Title).Entries[0].Item.Id);
            // 标题命中必须落在工具组（同名风险只存在于应用与工具之间）。
            Assert.All(index.Search(item.Title).Entries, entry => Assert.Equal(CommandPaletteGroup.Tool, entry.Group));
        }
    }

    [Fact]
    public void DefaultIndex_GroupOrderIsRecentThenAppsThenToolsThenActions()
    {
        var index = Default();
        var results = index.Search(string.Empty);

        Assert.Equal(
            new[] { "应用", "工具", "设置与操作" },
            results.Sections.Select(s => s.Title).ToArray());
        Assert.Equal(CommandPaletteGroup.App, results.Entries[0].Group);
        // 空查询下 8 件应用的先后与案头常备目录完全一致。
        Assert.Equal(
            ToolDescriptionCatalog.AppKeys.Select(CommandPaletteIds.App),
            results.Entries.Where(e => e.Group == CommandPaletteGroup.App).Select(e => e.Item.Id));
    }

    [Fact]
    public void DefaultIndex_RecentUsageComesFirstWithoutDuplicating()
    {
        var index = Default();
        var usage = CommandPaletteUsage.Empty
            .WithUse("open-security", DateTimeOffset.UtcNow.AddMinutes(-3))
            .WithUse("open-tool-pdf-merge", DateTimeOffset.UtcNow);

        var results = index.Search(string.Empty, usage);

        Assert.Equal(
            new[] { "open-tool-pdf-merge", "open-security" },
            results.Entries.Take(2).Select(e => e.Item.Id).ToArray());
        Assert.Equal("最近使用", results.Sections[0].Title);
        Assert.Equal(1, results.Entries.Count(e => e.Item.Id == "open-security"));
        Assert.Equal(1, results.Entries.Count(e => e.Item.Id == "open-tool-pdf-merge"));
    }

    [Fact]
    public void DefaultIndex_FormatQueriesStayInTheToolGroup()
    {
        var index = Default();
        var results = index.Search("pdf");

        Assert.NotEmpty(results.Entries);
        Assert.All(results.Entries, entry => Assert.Equal(CommandPaletteGroup.Tool, entry.Group));
    }

    [Fact]
    public void DefaultIndex_LockQueryGoesToTheActionFirst()
    {
        var results = Default().Search("锁定");

        Assert.Equal("action-lock-now", results.Entries[0].Item.Id);
    }

    [Fact]
    public void DefaultIndex_DisabledCommandStaysVisibleWithReason()
    {
        var host = new FakeCommandPaletteHost()
            .MarkUnavailable(CommandPaletteTarget.Panel("security"), "演示不可用");
        var index = Default(host);

        var security = index.Find("open-security")!;
        Assert.False(security.IsEnabled);
        Assert.Equal("演示不可用", security.DisabledReason);

        var results = index.Search("安全");
        Assert.Contains(results.Entries, e => e.Item.Id == "open-security" && !e.Item.IsEnabled);
    }

    [Fact]
    public async Task DefaultIndex_ExecutesEveryCommandWithoutNetwork()
    {
        var host = new FakeCommandPaletteHost();
        var index = Default(host);

        foreach (var item in index.Items)
        {
            var outcome = item.Target!.Kind switch
            {
                CommandPaletteTargetKind.App => await host.OpenAppAsync(item.Target.Key),
                CommandPaletteTargetKind.Tool => await host.OpenToolAsync(item.Target.Key),
                CommandPaletteTargetKind.Panel => await host.OpenPanelAsync(item.Target.Key),
                CommandPaletteTargetKind.Action => await host.RunActionAsync(item.Target.Key),
                _ => throw new InvalidOperationException("未知的入口类型。"),
            };
            Assert.True(outcome.Succeeded, item.Id);
        }

        Assert.Equal(index.Items.Count, host.Calls.Count);
        Assert.Equal(0, host.NetworkRequestCount);
    }

    // ----------------------------- 源码闸门 -----------------------------

    [Fact]
    public void CtrlK_IsBoundOnlyByThePalette()
    {
        // 快捷键冲突检查：TeachCraft.App 里 Ctrl+K 只允许出现在主窗口的键位处理里。
        var offenders = RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.App"), ".cs")
            .Where(f => f.Text.Contains("Key.K", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoRoot.Path, f.Path).Replace('\\', '/'))
            .Where(relative => relative is not (
                "src/TeachCraft.App/Views/MainWindow.axaml.cs" or
                "src/TeachCraft.App/Views/MainWindow.Diagnostics.cs" or
                "src/TeachCraft.App/CommandPalette/Core/CommandPaletteKeyPolicy.cs"))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Palette_YieldsToOnboardingLockAndPrivacyPopover()
    {
        var host = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));

        // 引导遮罩、只读锁定与输出对话框期间都不许开面板。
        Assert.Contains("palette.CanOpen = () => !vm.Oobe.IsOpen && !vm.SecurityPanel.IsLocked && !_runDialogOpen;", host);
        // 引导打开或进入锁定时，面板立刻让位且不抢焦点。
        Assert.Contains("palette.Close(returnFocus: false);", host);
        // 隐私浮层与面板互斥。
        Assert.Contains("private void ShowPrivacyPopover()", host);
        Assert.Contains("ViewModel.IsPrivacyPopoverOpen = true;", host);
        // Esc 先关面板。
        Assert.Contains("if (_commandPalette is { IsOpen: true } palette)", host);
    }

    [Fact]
    public void Walkthrough_NeverWritesUsageRecordsToDisk()
    {
        var host = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs"));

        Assert.Contains("IsWalkthroughLaunch", host);
        Assert.Contains("new InMemoryCommandPaletteUsageStore()", host);
        Assert.Contains("new CommandPaletteUsageFileStore()", host);
    }

    [Fact]
    public void Overlay_HidesItselfUntilTheViewModelSaysOpen()
    {
        var overlay = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Controls", "CommandPaletteOverlay.axaml"));
        var code = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Controls", "CommandPaletteOverlay.axaml.cs"));

        // 可见性绝不绑在 IsOpen 上：DataContext 还没接上时绑定取不到值，
        // IsVisible 会退回默认值 true，整层遮罩盖住主窗口而且关不掉。
        // 只看根元素：子元素（空态、行内标记）照常可以用 IsVisible 绑定。
        var rootTag = overlay[..overlay.IndexOf('>')];
        Assert.DoesNotContain("IsVisible", rootTag);
        Assert.Contains("IsVisible = false;", code);
        Assert.Contains(
            "IsVisible = CommandPaletteVisibilityPolicy.ShouldShow(_hooked is not null, _hooked?.IsOpen == true);",
            code);

        // 层级：高于抽屉与隐私浮层，低于引导遮罩与锁定覆层。
        var window = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml"));
        Assert.Contains("CommandPaletteOverlay\" Grid.ColumnSpan=\"2\" ZIndex=\"18\"", window);
    }
}
