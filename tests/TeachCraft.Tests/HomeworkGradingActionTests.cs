using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// AI 批改按钮与模板选择：开关关闭或没有模板时按钮置灰并给出可读提示，
/// 设置与模板属于窗口而不是批次，新开的批次沿用同一份选择。
/// </summary>
public sealed class HomeworkGradingActionTests
{
    private static GradingTemplate Template(string name = "批改模板") =>
        new(Guid.NewGuid(), name, 800, 1100, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Correctness,
            [new GradingQuestion("1", "第 1 题", new NormalizedRect(0.1, 0.1, 0.8, 0.3), "3", 5)]);

    [Fact]
    public void ConfigureGrading_EnabledWithTemplate_AllowsRunAndSelectsFirst()
    {
        var vm = new BatchWorkspaceViewModel(HomeworkBatch.Create("批次1"));
        var template = Template();

        vm.ConfigureGrading(new HomeworkGradingSettings(Enabled: true), [template]);

        Assert.Same(template, vm.SelectedGradingTemplate);
        Assert.True(vm.CanRunGrading);
        Assert.Contains(template.Name, vm.GradingButtonTip, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigureGrading_Disabled_DisablesButtonAndTipSaysNotEnabled()
    {
        var vm = new BatchWorkspaceViewModel(HomeworkBatch.Create("批次1"));

        vm.ConfigureGrading(new HomeworkGradingSettings(Enabled: false), [Template()]);

        Assert.False(vm.CanRunGrading);
        Assert.Contains("未启用", vm.GradingButtonTip, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigureGrading_NoTemplate_DisablesButtonAndTipAsksForTemplate()
    {
        var vm = new BatchWorkspaceViewModel(HomeworkBatch.Create("批次1"));

        vm.ConfigureGrading(new HomeworkGradingSettings(Enabled: true), Array.Empty<GradingTemplate>());

        Assert.False(vm.CanRunGrading);
        Assert.Contains("布置作业", vm.GradingButtonTip, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigureGrading_Reload_KeepsSelectionById()
    {
        var vm = new BatchWorkspaceViewModel(HomeworkBatch.Create("批次1"));
        var first = Template("模板甲");
        var second = Template("模板乙");

        vm.ConfigureGrading(new HomeworkGradingSettings(Enabled: true), [first, second]);
        vm.SelectedGradingTemplate = second;
        vm.ConfigureGrading(new HomeworkGradingSettings(Enabled: true), [first, second]);

        Assert.Same(second, vm.SelectedGradingTemplate);
    }

    [Fact]
    public void Shell_ConfigureGrading_AppliesToWorkspaceOpenedLater()
    {
        var shell = new HomeworkViewModel();
        var template = Template();

        shell.ConfigureGrading(new HomeworkGradingSettings(Enabled: true), [template]);
        shell.BeginNewBatch();

        Assert.NotNull(shell.Workspace);
        Assert.Same(template, shell.Workspace!.SelectedGradingTemplate);
        Assert.True(shell.Workspace.CanRunGrading);
    }

    [Fact]
    public void WindowXaml_HasGradingButtonAndTemplatePicker()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml"));
        var clearRegion = xaml.IndexOf("AutomationProperties.Name=\"清除填涂区域\"", StringComparison.Ordinal);
        var grading = xaml.IndexOf("Content=\"AI 批改\"", StringComparison.Ordinal);

        Assert.True(clearRegion >= 0 && grading > clearRegion, "AI 批改按钮必须插在清除区域之后。");
        Assert.Contains("Click=\"OnRunGrading\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"AI 批改\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding GradingTemplates}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeBehind_GradingAction_UsesFiveArgCallAndGuards()
    {
        var code = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));

        Assert.Contains("if (ws is null || ViewModel.IsBusy) return;", code, StringComparison.Ordinal);
        Assert.Contains("BeginBusy(\"正在批改…\")", code, StringComparison.Ordinal);
        Assert.Contains("RunGradingAsync(template, engine, settings, progress, cts.Token, refImages)",
            code, StringComparison.Ordinal);
        Assert.Contains("HomeworkGradingWiring.Create(_isWalkthrough, settings)", code, StringComparison.Ordinal);
        Assert.Contains("ErrorText.Describe(ex, \"AI 批改\")", code, StringComparison.Ordinal);
        Assert.Contains("GradingConfirmPlanner.Describe(", code, StringComparison.Ordinal);
        Assert.Contains("settings.ConfirmBeforeRun", code, StringComparison.Ordinal);
    }
}
