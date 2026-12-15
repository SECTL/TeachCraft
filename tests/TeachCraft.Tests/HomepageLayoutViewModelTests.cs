using System.Linq;
using TeachCraft.App.ViewModels;

namespace TeachCraft.Tests;

/// <summary>
/// 新版首页（v2）视图模型行为回归：侧栏视角切换、工具内嵌分段标签、
/// 案头常备行内互斥展开，以及 14 件工具的独立线框图标与格式标签契约。
/// </summary>
public sealed class HomepageLayoutViewModelTests
{
    [Fact]
    public void SidebarSections_ControlPinnedAndToolVisibility()
    {
        var vm = new MainViewModel(showOobe: false);

        Assert.True(vm.IsAllActive);
        Assert.True(vm.ShowPinnedSection);
        Assert.True(vm.ShowToolsSection);
        Assert.True(vm.ShowImageGroup);
        Assert.True(vm.ShowFileGroup);
        Assert.True(vm.ShowTeachGroup);
        Assert.True(vm.ShowToolGroupHeaders);
        Assert.Equal("22", vm.TotalWorkspaceCountLabel);
        Assert.Equal("工作台", vm.CurrentViewTitle);

        vm.SetSection("apps");
        Assert.True(vm.IsAppsOnlyActive);
        Assert.False(vm.IsAllActive);
        Assert.True(vm.ShowPinnedSection);
        Assert.False(vm.ShowToolsSection);
        Assert.Equal("案头常备", vm.CurrentViewTitle);

        vm.SetSection("teach");
        Assert.True(vm.IsTeachActive);
        Assert.False(vm.ShowPinnedSection);
        Assert.True(vm.ShowToolsSection);
        Assert.False(vm.ShowImageGroup);
        Assert.False(vm.ShowFileGroup);
        Assert.True(vm.ShowTeachGroup);
        Assert.False(vm.ShowToolGroupHeaders);
        Assert.Equal("教学工具", vm.CurrentViewTitle);
    }

    [Fact]
    public void ToolCategoryTabs_FilterGroupsWithoutClearingVisibleCollections()
    {
        var vm = new MainViewModel(showOobe: false);

        vm.SetToolCategory("file");
        Assert.True(vm.IsToolTabFile);
        Assert.False(vm.IsToolTabAll);
        Assert.False(vm.ShowImageGroup);
        Assert.True(vm.ShowFileGroup);
        Assert.False(vm.ShowTeachGroup);
        Assert.False(vm.ShowToolGroupHeaders);
        // 集合保持全量供顶部计数与外部诊断读取
        Assert.Equal(4, vm.VisibleImageTools.Count);
        Assert.Equal(6, vm.VisibleFileTools.Count);
        Assert.Equal(4, vm.VisibleTeachTools.Count);

        vm.SetToolCategory("all");
        Assert.True(vm.IsToolTabAll);
        Assert.True(vm.ShowImageGroup);
        Assert.True(vm.ShowFileGroup);
        Assert.True(vm.ShowTeachGroup);
        Assert.True(vm.ShowToolGroupHeaders);
    }

    [Fact]
    public void ToggleAppCardInRow_KeepsOnlyOneExpandedPerRow()
    {
        var vm = new MainViewModel(showOobe: false);

        // 第一行内互斥（分晓 / 辑册 / 成卷）
        vm.ToggleAppCardInRow(vm.GradeStripCard);
        Assert.True(vm.GradeStripCard.IsDescriptionExpanded);

        vm.ToggleAppCardInRow(vm.HomeworkCard);
        Assert.False(vm.GradeStripCard.IsDescriptionExpanded);
        Assert.True(vm.HomeworkCard.IsDescriptionExpanded);

        // 第二行展开不影响第一行
        vm.ToggleAppCardInRow(vm.SeatGridCard);
        Assert.True(vm.HomeworkCard.IsDescriptionExpanded);
        Assert.True(vm.SeatGridCard.IsDescriptionExpanded);

        // 第二行内互斥
        vm.ToggleAppCardInRow(vm.GradeWeaveCard);
        Assert.False(vm.SeatGridCard.IsDescriptionExpanded);
        Assert.True(vm.GradeWeaveCard.IsDescriptionExpanded);
        Assert.True(vm.HomeworkCard.IsDescriptionExpanded);

        // 再次点击当前已展开项应收起
        vm.ToggleAppCardInRow(vm.GradeWeaveCard);
        Assert.False(vm.GradeWeaveCard.IsDescriptionExpanded);
    }

    [Fact]
    public void EveryTool_HasDistinctIconPathDataAndIoBadge()
    {
        var vm = new MainViewModel(showOobe: false);
        var allTools = vm.VisibleImageTools
            .Concat(vm.VisibleFileTools)
            .Concat(vm.VisibleTeachTools)
            .ToList();

        Assert.Equal(14, allTools.Count);
        foreach (var tool in allTools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.IoBadge), $"{tool.Id} 缺少格式胶囊标签");
            Assert.False(string.IsNullOrWhiteSpace(tool.IconPathData), $"{tool.Id} 缺少独立 SVG 路径");
        }

        Assert.Equal(14, allTools.Select(t => t.IconPathData).Distinct().Count());
    }
}
