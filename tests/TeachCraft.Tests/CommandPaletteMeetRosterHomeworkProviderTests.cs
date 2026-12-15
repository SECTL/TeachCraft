using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.CommandPalette.Providers;

namespace TeachCraft.Tests;

/// <summary>Lane 5：竞名 + 辑册命令。面板不得出现任何会触发模型或联网的入口。</summary>
public sealed class CommandPaletteMeetRosterHomeworkProviderTests
{
    private static CommandPaletteIndex Build(FakeCommandPaletteHost? host = null) =>
        new(new[] { new MeetRosterHomeworkCommandsProvider() }, host ?? new FakeCommandPaletteHost());

    [Fact]
    public void Provider_DeclaresBothAppsInOrder()
    {
        var provider = new MeetRosterHomeworkCommandsProvider();
        var items = provider.GetItems();

        Assert.Equal("meetroster-homework", provider.ProviderId);
        Assert.Equal(new[] { "open-meetroster", "open-homework" }, items.Select(i => i.Id));
        // 次序跟案头常备目录走：竞名第 5、辑册第 6。
        Assert.Equal(new[] { 50, 60 }, items.Select(i => i.Order));
        Assert.All(items, item =>
        {
            Assert.Equal(CommandPaletteGroup.App, item.Group);
            Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind);
            Assert.Null(item.Execute);
        });
        Assert.Equal("竞名 · MeetRoster", items[0].Title);
        Assert.Equal("运动会报名与赛程", items[0].Subtitle);
        Assert.Equal("辑册 · WorkFolio", items[1].Title);
        Assert.Equal("扫描作业归档", items[1].Subtitle);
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
    [InlineData("运动会", "open-meetroster")]
    [InlineData("报名", "open-meetroster")]
    [InlineData("赛程", "open-meetroster")]
    [InlineData("秩序册", "open-meetroster")]
    [InlineData("meetroster", "open-meetroster")]
    [InlineData("作业", "open-homework")]
    [InlineData("归档", "open-homework")]
    [InlineData("扫描", "open-homework")]
    [InlineData("homework", "open-homework")]
    [InlineData("workfolio", "open-homework")]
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
        var jingming = CommandPalettePinyin.Initials("竞名");
        var jice = CommandPalettePinyin.Initials("辑册");
        Assert.Equal("jm", jingming);
        Assert.Equal("jc", jice);

        Assert.Contains(index.Search(jingming).Entries, e => e.Item.Id == "open-meetroster");
        Assert.Contains(index.Search(jice).Entries, e => e.Item.Id == "open-homework");
    }

    [Fact]
    public void UnavailableTarget_BecomesDisabledItemWithHostReason()
    {
        var host = new FakeCommandPaletteHost()
            .MarkUnavailable(CommandPaletteTarget.App("homework"), "辑册暂时不可用");
        var index = Build(host);

        var homework = index.Find("open-homework")!;
        Assert.False(homework.IsEnabled);
        Assert.Equal("辑册暂时不可用", homework.DisabledReason);
        Assert.False(Assert.Single(index.Search("作业").Entries).Item.IsEnabled);
        Assert.True(index.Find("open-meetroster")!.IsEnabled);
    }

    [Fact]
    public void Provider_ExposesNoModelOrNetworkEntrypoints()
    {
        string[] forbidden = { "AI", "批改", "匹配", "模型", "Agent" };

        foreach (var item in new MeetRosterHomeworkCommandsProvider().GetItems())
        {
            var surface = string.Join(' ', new[] { item.Id, item.Title, item.Subtitle }.Concat(item.Keywords));
            foreach (var token in forbidden)
                Assert.DoesNotContain(token, surface, StringComparison.OrdinalIgnoreCase);
        }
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
