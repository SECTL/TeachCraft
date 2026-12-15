using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.CommandPalette.Providers;

namespace TeachCraft.Tests;

/// <summary>Lane 3：分晓 + 归位命令。</summary>
public sealed class CommandPaletteSeatGridGradeStripProviderTests
{
    private static CommandPaletteIndex Build(FakeCommandPaletteHost? host = null) =>
        new(new[] { new GradeStripSeatGridCommandsProvider() }, host ?? new FakeCommandPaletteHost());

    [Fact]
    public void Provider_DeclaresBothAppsInOrder()
    {
        var provider = new GradeStripSeatGridCommandsProvider();
        var items = provider.GetItems();

        Assert.Equal("gradestrip-seatgrid", provider.ProviderId);
        Assert.Equal(new[] { "open-gradestrip", "open-seatgrid" }, items.Select(i => i.Id));
        Assert.Equal(new[] { 10, 20 }, items.Select(i => i.Order));
        Assert.All(items, item =>
        {
            Assert.Equal(CommandPaletteGroup.App, item.Group);
            Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind);
            Assert.Null(item.Execute);
        });
        Assert.Equal("分晓 · GradeStrip", items[0].Title);
        Assert.Equal("成绩条生成器", items[0].Subtitle);
        Assert.Equal("归位 · SeatGrid", items[1].Title);
        Assert.Equal("座位表生成器", items[1].Subtitle);
    }

    [Fact]
    public void Index_HasNoDuplicatesOrRejections()
    {
        var index = Build();

        Assert.Empty(index.Duplicates);
        Assert.Empty(index.Rejections);
        Assert.Empty(index.TitleCollisions);
    }

    [Theory]
    [InlineData("成绩条", "open-gradestrip")]
    [InlineData("排名", "open-gradestrip")]
    [InlineData("报表", "open-gradestrip")]
    [InlineData("gradestrip", "open-gradestrip")]
    [InlineData("座位表", "open-seatgrid")]
    [InlineData("考场", "open-seatgrid")]
    [InlineData("排座", "open-seatgrid")]
    [InlineData("seatgrid", "open-seatgrid")]
    public void Search_MatchesAliasesAndIds(string query, string expectedId)
    {
        var results = Build().Search(query).Entries;

        Assert.Equal(expectedId, results[0].Item.Id);
        Assert.Equal(CommandPaletteGroup.App, results[0].Group);
    }

    [Fact]
    public void Search_MatchesPinyinInitials()
    {
        var index = Build();
        var fenxiao = CommandPalettePinyin.Initials("分晓");
        var guiwei = CommandPalettePinyin.Initials("归位");
        Assert.Equal("fx", fenxiao);
        Assert.Equal("gw", guiwei);

        Assert.Contains(index.Search(fenxiao).Entries, e => e.Item.Id == "open-gradestrip");
        Assert.Contains(index.Search(guiwei).Entries, e => e.Item.Id == "open-seatgrid");
    }

    [Fact]
    public void UnavailableTarget_BecomesDisabledItemWithHostReason()
    {
        var host = new FakeCommandPaletteHost()
            .MarkUnavailable(CommandPaletteTarget.App("seatgrid"), "归位暂时不可用");
        var index = Build(host);

        var seatGrid = index.Find("open-seatgrid")!;
        Assert.False(seatGrid.IsEnabled);
        Assert.Equal("归位暂时不可用", seatGrid.DisabledReason);
        // 禁用项仍然出现在结果里。
        Assert.False(Assert.Single(index.Search("座位表").Entries).Item.IsEnabled);
        Assert.True(index.Find("open-gradestrip")!.IsEnabled);
    }

    [Fact]
    public async Task Execution_GoesThroughAppTargetAndSendsNoNetworkRequest()
    {
        var host = new FakeCommandPaletteHost();
        var index = Build(host);

        foreach (var item in index.Items)
            Assert.True((await host.OpenAppAsync(item.Target!.Key)).Succeeded);

        Assert.Equal(2, host.Calls.Count);
        Assert.Equal(0, host.NetworkRequestCount);
    }
}
