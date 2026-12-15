using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.CommandPalette.Providers;

namespace TeachCraft.Tests;

/// <summary>
/// Lane 6：成卷 + 制式命令。重点锁住「命令不可用时返回禁用项，而不是静默吞掉点击」。
/// </summary>
public sealed class CommandPalettePaperCraftFormLedgerProviderTests
{
    private static CommandPaletteIndex Build(FakeCommandPaletteHost host) =>
        new(new[] { new PaperCraftFormLedgerCommandsProvider() }, host);

    [Fact]
    public void Provider_DeclaresBothAppsInOrder()
    {
        var provider = new PaperCraftFormLedgerCommandsProvider();
        var items = provider.GetItems();

        Assert.Equal("papercraft-formledger", provider.ProviderId);
        Assert.Equal(new[] { "open-papercraft", "open-formledger" }, items.Select(i => i.Id));
        // 次序跟案头常备目录走：成卷第 7、制式第 8。
        Assert.Equal(new[] { 70, 80 }, items.Select(i => i.Order));
        Assert.All(items, item => Assert.Equal(CommandPaletteGroup.App, item.Group));
        Assert.All(items, item => Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind));
        Assert.Equal("成卷 · PaperCraft", items[0].Title);
        Assert.Equal("组卷衔接与试卷精排", items[0].Subtitle);
        Assert.Equal("制式 · FormLedger", items[1].Title);
        Assert.Equal("班级表格模板", items[1].Subtitle);
    }

    [Fact]
    public void Index_HasNoDuplicatesOrRejections()
    {
        var index = Build(new FakeCommandPaletteHost());

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);
    }

    [Theory]
    [InlineData("组卷", "open-papercraft")]
    [InlineData("试卷", "open-papercraft")]
    [InlineData("答题卡", "open-papercraft")]
    [InlineData("papercraft", "open-papercraft")]
    [InlineData("表格", "open-formledger")]
    [InlineData("模板", "open-formledger")]
    [InlineData("花名册", "open-formledger")]
    [InlineData("formledger", "open-formledger")]
    public void Search_MatchesAliasesAndIds(string query, string expectedId)
    {
        var index = Build(new FakeCommandPaletteHost());

        var results = index.Search(query).Entries;

        // 「试卷」还会命中工具「试卷排版」，但应用组永远排在工具组前面。
        Assert.Equal(expectedId, results[0].Item.Id);
        Assert.Equal(CommandPaletteGroup.App, results[0].Group);
    }

    [Fact]
    public void Search_MatchesPinyinInitials()
    {
        var index = Build(new FakeCommandPaletteHost());

        // 拼音首字母由 CommandPalettePinyin 实算，这里只断言算出来的串确实能命中。
        var chengjuan = CommandPalettePinyin.Initials("成卷");
        var zhishi = CommandPalettePinyin.Initials("制式");
        Assert.Equal("cj", chengjuan);
        Assert.Equal("zs", zhishi);

        // 首字母可能有歧义（「cj」既是成卷也是成绩），所以断言命中即可；全拼没有歧义。
        Assert.Contains(index.Search(chengjuan).Entries, e => e.Item.Id == "open-papercraft");
        Assert.Contains(index.Search(zhishi).Entries, e => e.Item.Id == "open-formledger");
        Assert.Equal("open-papercraft", index.Search(CommandPalettePinyin.Full("成卷")).Entries[0].Item.Id);
        Assert.Equal("open-formledger", index.Search(CommandPalettePinyin.Full("制式")).Entries[0].Item.Id);
    }

    [Fact]
    public void AvailableHost_KeepsBothCommandsEnabled()
    {
        var index = Build(new FakeCommandPaletteHost());

        Assert.All(index.Items, item =>
        {
            Assert.True(item.IsEnabled);
            Assert.Null(item.DisabledReason);
            Assert.NotNull(item.UnavailableProbe);
        });
    }

    [Fact]
    public void UnavailableTarget_BecomesDisabledItemThatStaysVisible()
    {
        var host = new FakeCommandPaletteHost();
        host.MarkUnavailable(CommandPaletteTarget.App("formledger"), "制式暂时不可用");
        var index = Build(host);

        var formLedger = index.Find("open-formledger")!;
        Assert.False(formLedger.IsEnabled);
        Assert.Equal("制式暂时不可用", formLedger.DisabledReason);

        // 禁用项要看得见：仍然出现在检索结果里，而不是从列表里消失。
        var results = index.Search("制式").Entries;
        Assert.Single(results);
        Assert.False(results[0].Item.IsEnabled);

        // 另一条不受影响。
        Assert.True(index.Find("open-papercraft")!.IsEnabled);
    }

    [Fact]
    public void Probe_ReturnsHostReasonVerbatim()
    {
        var host = new FakeCommandPaletteHost();
        host.MarkUnavailable(CommandPaletteTarget.App("papercraft"), "成卷窗口暂时打不开");
        var item = new PaperCraftFormLedgerCommandsProvider().GetItems()[0];

        Assert.Equal("成卷窗口暂时打不开", item.UnavailableProbe!(host));
        Assert.Null(new PaperCraftFormLedgerCommandsProvider().GetItems()[1].UnavailableProbe!(new FakeCommandPaletteHost()));
    }

    [Fact]
    public async Task Execution_GoesThroughAppTargetAndSendsNoNetworkRequest()
    {
        var host = new FakeCommandPaletteHost();
        var index = Build(host);

        foreach (var item in index.Items)
        {
            var outcome = item.Target!.Kind switch
            {
                CommandPaletteTargetKind.App => await host.OpenAppAsync(item.Target.Key),
                _ => throw new InvalidOperationException("本 Provider 只应有 App 目标。"),
            };
            Assert.True(outcome.Succeeded);
        }

        Assert.Equal(2, host.Calls.Count);
        Assert.All(host.Calls, call => Assert.Equal(CommandPaletteTargetKind.App, call.Kind));
        Assert.Equal(0, host.NetworkRequestCount);
    }

    [Fact]
    public void Provider_ExposesNoModelOrNetworkEntrypoints()
    {
        var items = new PaperCraftFormLedgerCommandsProvider().GetItems();
        string[] forbidden = { "AI", "改卷", "批改", "模型", "Agent" };

        foreach (var item in items)
        {
            var surface = string.Join(' ', new[] { item.Id, item.Title, item.Subtitle }.Concat(item.Keywords));
            foreach (var token in forbidden)
                Assert.DoesNotContain(token, surface, StringComparison.OrdinalIgnoreCase);
        }
    }
}
