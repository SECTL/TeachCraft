using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using TeachCraft.App.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 「知微 Agent」动画物理与视觉收缩契约回归测试：
/// 覆盖临界阻尼弹簧无过冲、半途打断速度连续性、抽屉/折叠宿主失焦隐藏与 XAML allow-motion 守卫。
/// </summary>
public sealed class AgentMotionTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";

    [Fact]
    public void AgentSpring1D_CriticallyDamped_ApproachesMonotonicallyWithoutOvershoot()
    {
        var spring = new AgentSpring1D(0) { Target = 1.0 };
        var prev = spring.Value;
        var settled = false;

        for (var i = 0; i < 120; i++)
        {
            settled = spring.Step(1.0 / 60.0, responseSeconds: 0.20);
            Assert.InRange(spring.Value, 0.0, 1.0);
            Assert.True(spring.Value >= prev - 1e-12, $"step {i}: value regressed {spring.Value} < {prev}");
            prev = spring.Value;
            if (settled) break;
        }

        Assert.True(settled);
        Assert.Equal(1.0, spring.Value);
        Assert.Equal(0.0, spring.Velocity);
    }

    [Fact]
    public void AgentSpring1D_MidFlightReversal_BlendsVelocityWithoutDiscontinuity()
    {
        var spring = new AgentSpring1D(0) { Target = 1.0 };
        for (var i = 0; i < 4; i++)
            spring.Step(1.0 / 60.0, responseSeconds: 0.20);

        var valueBeforeReverse = spring.Value;
        var velocityBeforeReverse = spring.Velocity;
        Assert.True(valueBeforeReverse is > 0.05 and < 0.95);
        Assert.True(velocityBeforeReverse > 0);

        // 运动中途反转为收起：速度应保持连续（不瞬移归零或负跳），位置平滑减速后折返。
        spring.Target = 0.0;
        spring.Step(1.0 / 120.0, responseSeconds: 0.20);
        Assert.True(Math.Abs(spring.Value - valueBeforeReverse) < 0.06);
        Assert.True(spring.Velocity < velocityBeforeReverse);

        var settled = false;
        for (var i = 0; i < 180; i++)
        {
            settled = spring.Step(1.0 / 60.0, responseSeconds: 0.20);
            if (settled) break;
        }

        Assert.True(settled);
        Assert.Equal(0.0, spring.Value);
        Assert.Equal(0.0, spring.Velocity);
    }

    [Fact]
    public void AgentSpring1D_CoarseDeltaTime_RemainsStableAndBounded()
    {
        var spring = new AgentSpring1D(1.0) { Target = 0.0 };

        for (var i = 0; i < 20; i++)
        {
            spring.Step(0.08, responseSeconds: 0.16);
            Assert.InRange(spring.Value, 0.0, 1.0);
        }

        Assert.True(spring.IsSettled());
    }

    [Fact]
    public void AgentSidebarReveal_SyncsExpandedVisibilityAndWidthProgress()
    {
        var reveal = new AgentSidebarReveal
        {
            TargetWidth = 252,
            Edge = AgentRevealEdge.Left,
            IsExpanded = false,
        };

        Assert.Equal(0.0, reveal.Progress);
        Assert.False(reveal.IsVisible);
        Assert.False(reveal.IsHitTestVisible);
        Assert.False(reveal.IsRevealRunning);

        reveal.IsExpanded = true;
        Assert.Equal(1.0, reveal.Progress);
        Assert.True(reveal.IsVisible);
        Assert.True(reveal.IsHitTestVisible);

        reveal.IsExpanded = false;
        Assert.Equal(0.0, reveal.Progress);
        Assert.False(reveal.IsVisible);
        Assert.False(reveal.IsHitTestVisible);
    }

    [Fact]
    public void AgentSectionReveal_SyncsExpandedVisibilityAndHeightProgress()
    {
        var child = new Border { Width = 200, Height = 64 };
        var reveal = new AgentSectionReveal
        {
            IsExpanded = false,
            SlideOffset = 6,
            Child = child,
        };

        Assert.Equal(0.0, reveal.Progress);
        Assert.False(reveal.IsVisible);

        reveal.Measure(new Size(300, 400));
        Assert.Equal(0.0, reveal.DesiredSize.Height);

        reveal.IsExpanded = true;
        reveal.Measure(new Size(300, 400));
        Assert.Equal(1.0, reveal.Progress);
        Assert.True(reveal.IsVisible);
        Assert.True(reveal.DesiredSize.Height >= 63.9);

        reveal.IsExpanded = false;
        reveal.Measure(new Size(300, 400));
        Assert.Equal(0.0, reveal.Progress);
        Assert.False(reveal.IsVisible);
        Assert.Equal(0.0, reveal.DesiredSize.Height);
    }

    [Fact]
    public void AgentEntranceMotion_NullAndDetachedTargets_SnapCleanlyWithoutThrowing()
    {
        AgentEntranceMotion.RunDirectionalReveal(null, 1);
        AgentEntranceMotion.RunPopIn(null);

        var host = new Border { Opacity = 0.25 };
        AgentEntranceMotion.RunDirectionalReveal(host, -1, distance: 12);
        Assert.Equal(1.0, host.Opacity);

        AgentEntranceMotion.RunPopIn(host, startOffsetX: -10, startScale: 0.96);
        Assert.Equal(1.0, host.Opacity);
    }

    [Fact]
    public void AgentEntranceMotion_RunDirectionalDismiss_DetachedTargetCompletesImmediately()
    {
        var completed = 0;
        AgentEntranceMotion.RunDirectionalDismiss(null, 1, onCompleted: () => completed++);
        Assert.Equal(1, completed);

        // 脱离可视树的控件（无 TopLevel）直接落位并回调，不启动计时器。
        var host = new Border { Opacity = 0.5 };
        var detachedCompleted = 0;
        AgentEntranceMotion.RunDirectionalDismiss(host, 1, distance: 8, responseSeconds: 0.15, onCompleted: () => detachedCompleted++);
        Assert.Equal(1, detachedCompleted);
        Assert.Equal(1.0, host.Opacity);
    }

    [Fact]
    public void WorkflowEditor_CancelAndDeleteUseSymmetricDismissAnimation()
    {
        // 「取消编辑」与「删除流程」关闭编辑器时要播放与打开时对称的退场动画，而不是瞬间消失。
        var code = File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "TeachCraft.App", "Agent", "AgentSettingsWindow.axaml.cs"));
        var xaml = File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "TeachCraft.App", "Agent", "AgentSettingsWindow.axaml"));
        var motion = File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "TeachCraft.App", "Agent", "AgentMotion.cs"));

        Assert.Contains("RunDirectionalDismiss(", motion, StringComparison.Ordinal);
        Assert.Contains("PlayWorkflowEditorReveal()", code, StringComparison.Ordinal);
        Assert.Contains("PlayWorkflowEditorDismiss()", code, StringComparison.Ordinal);
        Assert.Contains("RunDirectionalReveal(WorkflowEditorGrid", code, StringComparison.Ordinal);
        Assert.Contains("RunDirectionalDismiss(", code, StringComparison.Ordinal);

        // 编辑器与空态的可见性只由 code-behind 单点控制：XAML 不得绑 IsWorkflowEditorOpen
        //（曾因 ClearValue 连绑定一起清掉，导致标题与空态提示叠在一起），code-behind 也不得再用 ClearValue。
        Assert.DoesNotContain("ClearValue(IsVisibleProperty)", code, StringComparison.Ordinal);
        Assert.DoesNotContain("IsVisible=\"{Binding IsWorkflowEditorOpen}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsVisible=\"{Binding !IsWorkflowEditorOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SyncWorkflowEditorVisibility()", code, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentWindowAndSettings_UseAllowMotionSelectorsAndRevealContainers()
    {
        var root = FindRepoRoot();
        var windowXaml = XDocument.Load(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentWindow.axaml"));
        var settingsXaml = XDocument.Load(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentSettingsWindow.axaml"));

        var windowText = File.ReadAllText(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentWindow.axaml"));
        var settingsText = File.ReadAllText(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentSettingsWindow.axaml"));

        Assert.Contains("<agent:AgentSidebarReveal", windowText, StringComparison.Ordinal);
        Assert.Contains("Edge=\"Left\"", windowText, StringComparison.Ordinal);
        Assert.Contains("Edge=\"Right\"", windowText, StringComparison.Ordinal);
        Assert.Contains("<agent:AgentSectionReveal", windowText, StringComparison.Ordinal);

        AssertTransitionStylesGuardedByAllowMotion(windowXaml, "AgentWindow.axaml");
        AssertTransitionStylesGuardedByAllowMotion(settingsXaml, "AgentSettingsWindow.axaml");
        Assert.Contains("WorkflowEditorGrid", settingsText, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelFlyout_HoverSpecCard_NeverResizesFlyout_OnlyTogglesOpacityAndHitTest()
    {
        // 悬停模型切换浮窗曾因规格卡 IsVisible 切换 + 逐帧改根网格 Height 导致浮窗一抽一抽。
        // 契约：根网格三列宽度固定；规格卡常驻占位，只切透明度 / 可点性，不得再用 IsVisible 或改 Height 做伸缩。
        var xaml = File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "TeachCraft.App", "Agent", "AgentWindow.axaml"));
        var code = File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "TeachCraft.App", "Agent", "AgentWindow.axaml.cs"));

        Assert.Contains("ColumnDefinitions=\"306,8,248\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"HoverSpecCard\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Canvas.Left=\"0\" Canvas.Top=\"34\"", xaml, StringComparison.Ordinal);

        Assert.DoesNotContain("HoverSpecCard.IsVisible", code, StringComparison.Ordinal);
        Assert.DoesNotContain("ModelFlyoutRoot.Height", code, StringComparison.Ordinal);
        Assert.DoesNotContain("AnimateFlyoutHeight", code, StringComparison.Ordinal);
        Assert.Contains("HoverSpecCard.Opacity = 0", code, StringComparison.Ordinal);
        Assert.Contains("SyncHoverSpecContent()", code, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelPicker_RefetchSuccess_SoftFadesListOnce_OnlyOnExplicitRefreshSuccessPath()
    {
        // 只给「重新获取」成功分支挂 RunSoftFade(0.72, 0.13)：搜索 / 只看已选 / 勾选变化走 VisibleRows 过滤，
        // 不经过这条路径；失败分支与空列表（Ok 但 0 个模型，例如服务端 {"data":[]}）不得调用。
        // 目标必须是列表内容控件（ScrollViewer），不能是外层卡片 Border。
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentModelPickerWindow.axaml"));
        var code = File.ReadAllText(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentModelPickerWindow.axaml.cs"));

        Assert.Contains("x:Name=\"ModelListScroll\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PaperEntrance.RunSoftFade(ModelListScroll, fromOpacity: 0.72, responseSeconds: 0.13);", code, StringComparison.Ordinal);
        Assert.Contains("WindowMotion.Attach(this);", code, StringComparison.Ordinal);

        var callIndex = code.IndexOf("PaperEntrance.RunSoftFade(", StringComparison.Ordinal);
        var successIndex = code.IndexOf("if (result.Success)", StringComparison.Ordinal);
        var replaceIndex = code.IndexOf("_viewModel.ReplaceAvailable(result.ModelIds);", StringComparison.Ordinal);
        var emptyGuardIndex = code.IndexOf("if (result.ModelIds.Count > 0)", StringComparison.Ordinal);
        var elseIndex = code.IndexOf("RefreshStatusText.Text = result.Error ??", StringComparison.Ordinal);
        Assert.True(callIndex > successIndex && callIndex > replaceIndex, "RunSoftFade 必须在成功分支 ReplaceAvailable 之后。");
        Assert.True(emptyGuardIndex > replaceIndex && emptyGuardIndex < callIndex,
            "空列表（Ok 但 0 个模型）不得调用 RunSoftFade：调用必须包在 if (result.ModelIds.Count > 0) 里。");
        Assert.True(callIndex < elseIndex, "RunSoftFade 只能在成功分支，不得进入失败分支。");
        Assert.Equal(1, CountOccurrences(code, "PaperEntrance.RunSoftFade("));

        // 搜索 / 只看已选 / 勾选变化路径（ViewModel）不出现任何动效调用。
        var vm = File.ReadAllText(Path.Combine(root, "src", "TeachCraft.App", "Agent", "AgentModelPickerViewModel.cs"));
        Assert.DoesNotContain("PaperEntrance", vm, StringComparison.Ordinal);
        Assert.DoesNotContain("RunSoftFade", vm, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static void AssertTransitionStylesGuardedByAllowMotion(XDocument doc, string fileLabel)
    {
        foreach (var setter in doc.Descendants(AvaloniaNs + "Setter"))
        {
            if (setter.Attribute("Property")?.Value != "Transitions")
                continue;

            var style = setter.Ancestors(AvaloniaNs + "Style").FirstOrDefault();
            var selector = style?.Attribute("Selector")?.Value ?? string.Empty;
            Assert.True(
                selector.Contains("Window.allow-motion", StringComparison.Ordinal),
                $"{fileLabel} 中的 Transitions 样式未受 Window.allow-motion 门控：{selector}");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TeachCraft.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录 TeachCraft.slnx。");
    }
}
