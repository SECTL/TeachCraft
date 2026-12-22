using SubmitBoard.App;
using TeachCraft.App.ViewModels;

namespace TeachCraft.Tests;

/// <summary>交册 · SubmitBoard 视图模型与教师端设置集成测试。</summary>
public sealed class SubmitBoardTests
{
    [Fact]
    public void DemoSnapshot_LoadsSubjectsCountsFiltersAndCyclesState()
    {
        var vm = new SubmitBoardViewModel();
        Assert.True(vm.ShowEmptyState);

        vm.LoadDemoData();
        Assert.True(vm.HasData);
        Assert.True(vm.IsDemo);
        Assert.Equal("数学", vm.ActiveSubject);
        Assert.Equal(45, vm.TotalCount);
        Assert.Equal(38, vm.SubmittedCount);
        Assert.Equal(3, vm.PendingCount);
        Assert.Equal(4, vm.MissingCount);

        vm.SetStateFilter("missing");
        Assert.Equal(4, vm.VisibleCards.Count);

        var firstMissing = vm.VisibleCards[0];
        vm.ToggleCard(firstMissing);
        Assert.Equal(39, vm.SubmittedCount);
        Assert.Equal(3, vm.MissingCount);

        vm.SwitchSubject("语文");
        Assert.Equal(41, vm.SubmittedCount);
        Assert.Equal(2, vm.PendingCount);
        Assert.Equal(2, vm.MissingCount);
    }

    [Fact]
    public void MainViewModel_SharesClassroomLinkAndRegistersSubmitBoardAsTenthApp()
    {
        var vm = new MainViewModel(showOobe: false);
        Assert.NotNull(vm.ClassroomLink);
        Assert.Equal(ToolDescriptionCatalog.SubmitBoardKey, vm.SubmitBoardCard.Key);
        Assert.Equal("交册", vm.SubmitBoardCard.Name);
        Assert.True(vm.IsSubmitBoardVisible);
        Assert.True(vm.ShowRow4Apps);

        vm.SearchText = "交册";
        Assert.True(vm.IsSubmitBoardVisible);
        Assert.Equal(1, vm.MatchCount);
    }
}
