using TeachCraft.App.CommandPalette;
using TeachCraft.App.CommandPalette.Commands;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.Tests;

/// <summary>
/// 核心命令（Agent 工作台 / 侧栏入口 / 一次性动作）的契约层：
/// 命令 ID、目标 key、检索面与分组次序。全部是纯声明，不起窗口、不碰网络。
///
/// 常备应用与工具的打开命令**不在这里**：它们由各自的 Provider 声明
/// （工具、成卷 / 制式已有），核心命令再声明一遍只会在索引里留下重复注册。
/// 「装配点」那两条走 <see cref="CommandPaletteProviders.CreateDefault"/>，
/// 查的是真正装进主窗口的那一份。
/// </summary>
public sealed class CommandPaletteCommandsTests
{
    /// <summary>核心命令的稳定 ID（声明顺序即空查询下的展示顺序）。</summary>
    private static readonly string[] CoreCommandIds =
    {
        "open-agent",
        "open-rosters",
        "open-general",
        "open-local-data",
        "open-account",
        "open-update",
        "open-security",
        "open-control",
        "open-workbuddy",
        "open-privacy",
        "open-oobe",
        "open-project",
        "action-lock-now",
        "action-clear-search",
        "action-show-all-apps",
    };

    private static CommandPaletteIndex CoreIndex(FakeCommandPaletteHost? host = null) =>
        new(CoreCommands.Create(), host ?? new FakeCommandPaletteHost());

    private static CommandPaletteIndex BuiltInIndex() =>
        new(CommandPaletteProviders.CreateDefault(), new FakeCommandPaletteHost());

    // ----------------------------- Agent -----------------------------

    [Fact]
    public void Agent_IsAnAppTargetShownUnderSettings()
    {
        var item = CoreIndex().Find("open-agent");

        Assert.NotNull(item);
        Assert.Equal("知微 Agent", item.Title);
        Assert.Equal(CommandPaletteGroup.Action, item.Group);
        Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind);
        Assert.Equal("agent", item.Target.Key);
        // 只声明入口：打开工作台不启用模型连接、不联网。
        Assert.Null(item.Execute);
        Assert.Null(item.UnavailableProbe);
    }

    // ----------------------------- 侧栏入口与动作 -----------------------------

    [Fact]
    public void Panels_CoverEverySidebarEntryInDeclaredOrder()
    {
        var panels = CoreIndex().Items
            .Where(item => item.Target?.Kind == CommandPaletteTargetKind.Panel)
            .ToArray();

        Assert.Equal(
            CommandPaletteKeys.PanelKeys.Select(CommandPaletteIds.Panel).ToArray(),
            panels.Select(item => item.Id).ToArray());

        foreach (var item in panels)
        {
            Assert.Equal(CommandPaletteGroup.Action, item.Group);
            Assert.Equal(CommandPaletteIds.Panel(item.Target!.Key), item.Id);
            Assert.False(string.IsNullOrWhiteSpace(item.Title));
            Assert.False(string.IsNullOrWhiteSpace(item.Subtitle));
            Assert.NotEmpty(item.Keywords);
        }
    }

    [Fact]
    public void Actions_CoverEveryOneShotActionInDeclaredOrder()
    {
        var actions = CoreIndex().Items
            .Where(item => item.Target?.Kind == CommandPaletteTargetKind.Action)
            .ToArray();

        Assert.Equal(
            CommandPaletteKeys.ActionKeys.Select(CommandPaletteIds.Action).ToArray(),
            actions.Select(item => item.Id).ToArray());

        foreach (var item in actions)
        {
            Assert.Equal(CommandPaletteGroup.Action, item.Group);
            Assert.Equal(CommandPaletteIds.Action(item.Target!.Key), item.Id);
            Assert.NotEmpty(item.Keywords);
        }
    }

    // ----------------------------- 稳定契约 -----------------------------

    [Fact]
    public void Keys_AreTheOnesTheHostDispatches()
    {
        // 宿主按这组 key 分发；改动必须与宿主同步，否则命令会被判成「本机没有这个入口」。
        Assert.Equal("agent", CommandPaletteKeys.AgentApp);
        Assert.Equal(
            new[] { "general", "local-data", "account", "update", "security", "control", "workbuddy", "privacy", "oobe", "project" },
            CommandPaletteKeys.PanelKeys);
        Assert.Equal(
            new[] { "lock-now", "clear-search", "show-all-apps" },
            CommandPaletteKeys.ActionKeys);
    }

    [Fact]
    public void Ids_FollowTheStableConvention()
    {
        foreach (var item in CoreIndex().Items)
        {
            var expected = item.Target!.Kind switch
            {
                CommandPaletteTargetKind.App => CommandPaletteIds.App(item.Target.Key),
                CommandPaletteTargetKind.Panel => CommandPaletteIds.Panel(item.Target.Key),
                CommandPaletteTargetKind.Action => CommandPaletteIds.Action(item.Target.Key),
                _ => throw new InvalidOperationException($"命令 {item.Id} 的入口类型无法识别。"),
            };

            Assert.Equal(expected, item.Id);
            Assert.Matches("^(open|action)-[a-z0-9-]+$", item.Id);
        }
    }

    [Fact]
    public void CoreCommands_DeclaresFourProvidersWithDistinctIds()
    {
        var providers = CoreCommands.Create();

        Assert.Equal(
            new[] { "agent", "roster-library", "panels", "actions" },
            providers.Select(p => p.ProviderId).ToArray());
        Assert.Equal(providers.Count, providers.Select(p => p.ProviderId).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void CoreCommands_LeaveAppCommandsToTheAppProviders()
    {
        var index = CoreIndex();
        var appKeys = ToolDescriptionCatalog.AppKeys;

        // 常备应用的打开命令由各应用自己的 Provider 声明（成卷 / 制式已如此）；
        // 核心命令再声明一遍只会在索引里留下重复注册，并把对方的标题与探针悄悄顶掉。
        Assert.DoesNotContain(
            index.Items,
            item => item.Target!.Kind == CommandPaletteTargetKind.App && appKeys.Contains(item.Target.Key));

        // Agent 与本机名单库是仅有的两个窗口入口：它们不是常备应用，但同样走 App 目标。
        Assert.Equal(
            new[] { "open-agent", "open-rosters" },
            index.Items
                .Where(item => item.Target!.Kind == CommandPaletteTargetKind.App)
                .Select(item => item.Id)
                .ToArray());
    }

    [Fact]
    public void Index_HasNoDuplicatesRejectionsOrTitleCollisions()
    {
        var index = CoreIndex();

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);
        Assert.Empty(index.TitleCollisions);
        Assert.Equal(CoreCommandIds, index.Items.Select(item => item.Id).ToArray());
        Assert.All(index.Items, item => Assert.True(item.IsEnabled, item.Id + " 不该被禁用"));
    }

    [Fact]
    public void Commands_AreDeclarativeOnly()
    {
        var host = new FakeCommandPaletteHost();
        var index = CoreIndex(host);

        foreach (var item in index.Items)
        {
            // 内置命令只声明目标：自定义执行器是「自己碰窗口 / 起进程 / 联网」的入口，不能有。
            Assert.Null(item.Execute);
            // 可用性交给宿主判定，Provider 不自己写探针。
            Assert.Null(item.UnavailableProbe);
            Assert.Equal(string.Empty, item.Glyph);
            Assert.True(item.Order > 0, item.Id + " 缺少稳定次序");
            Assert.False(string.IsNullOrWhiteSpace(item.Subtitle), item.Id + " 缺少副标题");
            Assert.NotEmpty(item.Keywords);
            Assert.All(item.Keywords, keyword => Assert.False(string.IsNullOrWhiteSpace(keyword)));
            Assert.Equal(item.Keywords.Count, item.Keywords.Distinct(StringComparer.Ordinal).Count());
        }

        // 声明与检索都不该触发任何执行，更不该联网。
        index.Search("安全");
        Assert.Empty(host.Calls);
        Assert.Equal(0, host.NetworkRequestCount);
    }

    [Fact]
    public void Providers_ReturnFreshItemsOnEveryCall()
    {
        var provider = new PanelCommandsProvider();
        var first = provider.GetItems();
        var second = provider.GetItems();

        Assert.Equal(first.Select(item => item.Id), second.Select(item => item.Id));
        Assert.NotSame(first[0], second[0]);

        // 索引会把禁用原因写回命令对象：两个索引各自拿到的必须是各自的实例，
        // 否则一个窗口的禁用状态会顺着共享实例漏到另一个窗口。
        var blocking = new FakeCommandPaletteHost()
            .MarkUnavailable(CommandPaletteTarget.Panel(CommandPaletteKeys.SecurityPanel), "这个入口暂时不可用");
        var blocked = new CommandPaletteIndex(new ICommandPaletteProvider[] { provider }, blocking);
        var free = new CommandPaletteIndex(new ICommandPaletteProvider[] { provider }, new FakeCommandPaletteHost());

        Assert.False(blocked.Find("open-security")!.IsEnabled);
        Assert.True(free.Find("open-security")!.IsEnabled);
    }

    // ----------------------------- 检索 -----------------------------

    [Theory]
    [InlineData("agent", "open-agent")]
    [InlineData("账号", "open-account")]
    [InlineData("更新", "open-update")]
    [InlineData("安全", "open-security")]
    [InlineData("aq", "open-security")]
    [InlineData("集控", "open-control")]
    [InlineData("mcp", "open-workbuddy")]
    [InlineData("隐私", "open-privacy")]
    [InlineData("引导", "open-oobe")]
    [InlineData("项目", "open-project")]
    [InlineData("只读", "open-security")]
    [InlineData("sectl", "open-control")]
    [InlineData("锁定", "action-lock-now")]
    [InlineData("清空", "action-clear-search")]
    [InlineData("查看全部", "action-show-all-apps")]
    public void Search_PutsTheCommandTeachersMeanFirst(string query, string expectedId)
    {
        var results = CoreIndex().Search(query);

        Assert.False(results.IsEmpty, $"「{query}」应当有命中");
        Assert.Equal(expectedId, results.Entries[0].Item.Id);
    }

    [Fact]
    public void Search_SectlSurfacesBothEntriesWithTheTitledOneFirst()
    {
        var results = CoreIndex().Search("sectl");

        // 两处都叫 SECTL：标题命中的集控中心在前，只靠别名命中的账号页在后，两条都不丢。
        Assert.Equal(
            new[] { "open-control", "open-account" },
            results.Entries.Select(entry => entry.Item.Id).ToArray());
    }

    [Fact]
    public void Search_LockQueryGoesToTheActionNotTheSettingsPanel()
    {
        var results = CoreIndex().Search("锁定");

        // 老师搜「锁定」想做的是那个动作：设置页只靠副标题蹭到词，必须排在动作后面。
        Assert.Equal("action-lock-now", results.Entries[0].Item.Id);
        Assert.Equal(
            new[] { "action-lock-now", "open-security" },
            results.Entries.Select(entry => entry.Item.Id).ToArray());
    }

    [Fact]
    public void Search_EmptyQueryListsSettingsInDeclaredOrder()
    {
        var results = CoreIndex().Search(string.Empty);

        Assert.Equal(new[] { "设置与操作" }, results.Sections.Select(section => section.Title).ToArray());
        Assert.Equal(CoreCommandIds, results.Entries.Select(entry => entry.Item.Id).ToArray());
    }

    // ----------------------------- 装配点 -----------------------------

    [Fact]
    public void AssemblyPoint_RegistersEveryCoreCommandExactlyOnce()
    {
        var index = BuiltInIndex();

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);
        Assert.Empty(index.TitleCollisions);
        Assert.Equal(
            index.ProviderIds.Count,
            index.ProviderIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var id in CoreCommandIds)
        {
            var item = index.Find(id);
            Assert.NotNull(item);
            Assert.True(item!.IsEnabled, id + " 在装配点里不可用");
        }
    }

    [Fact]
    public void BuiltIns_FormatQueriesStayInTheToolGroup()
    {
        var results = BuiltInIndex().Search("pdf");

        Assert.NotEmpty(results.Entries);
        // 搜「pdf」要看的是那几件 PDF 工具：别处的格式词不能把别的分组顶到前面。
        Assert.All(results.Entries, entry => Assert.Equal(CommandPaletteGroup.Tool, entry.Group));
        Assert.Contains("open-tool-pdf-merge", results.Entries.Select(entry => entry.Item.Id));
        Assert.Contains("open-tool-pdf-split", results.Entries.Select(entry => entry.Item.Id));
    }
}
