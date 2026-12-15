using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.CommandPalette.Providers;

namespace TeachCraft.Tests;

/// <summary>Lane 4：时序 + 织序命令。</summary>
public sealed class CommandPaletteClassBlockGradeWeaveProviderTests
{
    private static CommandPaletteIndex Build(FakeCommandPaletteHost? host = null) =>
        new(new[] { new ClassBlockGradeWeaveCommandsProvider() }, host ?? new FakeCommandPaletteHost());

    [Fact]
    public void Provider_DeclaresBothAppsInOrder()
    {
        var provider = new ClassBlockGradeWeaveCommandsProvider();
        var items = provider.GetItems();

        Assert.Equal("classblock-gradeweave", provider.ProviderId);
        Assert.Equal(new[] { "open-classblock", "open-gradeweave" }, items.Select(i => i.Id));
        // 次序跟案头常备目录走：时序第 3、织序第 4。
        Assert.Equal(new[] { 30, 40 }, items.Select(i => i.Order));
        Assert.All(items, item =>
        {
            Assert.Equal(CommandPaletteGroup.App, item.Group);
            Assert.Equal(CommandPaletteTargetKind.App, item.Target!.Kind);
            Assert.Null(item.Execute);
        });
        Assert.Equal("时序 · ClassBlock", items[0].Title);
        Assert.Equal("课程表生成器", items[0].Subtitle);
        Assert.Equal("织序 · GradeWeave", items[1].Title);
        Assert.Equal("全年级课表编排", items[1].Subtitle);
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
    [InlineData("课程表", "open-classblock")]
    [InlineData("课表", "open-classblock")]
    [InlineData("班级课表", "open-classblock")]
    [InlineData("classblock", "open-classblock")]
    [InlineData("课表编排", "open-gradeweave")]
    [InlineData("全年级", "open-gradeweave")]
    [InlineData("排课", "open-gradeweave")]
    [InlineData("走班", "open-gradeweave")]
    [InlineData("gradeweave", "open-gradeweave")]
    public void Search_MatchesAliasesAndIds(string query, string expectedId)
    {
        var results = Build().Search(query).Entries;

        // 「课表」同时命中织序的别名，但时序的别名完全相等，必须排第一。
        Assert.Equal(expectedId, results[0].Item.Id);
        Assert.Equal(CommandPaletteGroup.App, results[0].Group);
    }

    [Fact]
    public void Search_MatchesPinyinInitials()
    {
        var index = Build();
        var shixu = CommandPalettePinyin.Initials("时序");
        var zhixu = CommandPalettePinyin.Initials("织序");
        Assert.Equal("sx", shixu);
        Assert.Equal("zx", zhixu);

        Assert.Contains(index.Search(shixu).Entries, e => e.Item.Id == "open-classblock");
        Assert.Contains(index.Search(zhixu).Entries, e => e.Item.Id == "open-gradeweave");
    }

    [Fact]
    public void UnavailableTarget_BecomesDisabledItemWithHostReason()
    {
        var host = new FakeCommandPaletteHost()
            .MarkUnavailable(CommandPaletteTarget.App("gradeweave"), "织序暂时不可用");
        var index = Build(host);

        var weave = index.Find("open-gradeweave")!;
        Assert.False(weave.IsEnabled);
        Assert.Equal("织序暂时不可用", weave.DisabledReason);
        Assert.False(Assert.Single(index.Search("排课").Entries).Item.IsEnabled);
        Assert.True(index.Find("open-classblock")!.IsEnabled);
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
