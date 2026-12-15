using TeachCraft.App.Output;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 启动恢复入口（Lane 6）：状态栏文案是纯函数，接线靠源码断言。
/// 恢复本身的行为由 TeachCraft.IO.Tests 的 63 项覆盖，这里只管「主窗口确实会在启动时调用它」。
/// </summary>
public sealed class OutputRecoveryStartupTests
{
    [Fact]
    public void Describe_NoItems_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, StartupOutputRecovery.Describe(Report()));
    }

    [Fact]
    public void Describe_CleanedOnly_TellsUserNothingWasLost()
    {
        var report = Report(Item(OutputRecoveryAction.CleanedStaging));

        var text = StartupOutputRecovery.Describe(report);

        Assert.Contains("已清理", text);
        Assert.DoesNotContain("人工核对", text);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void Describe_NeedsAttention_PointsAtStagingDirectory()
    {
        var report = Report(Item(OutputRecoveryAction.NeedsAttention));

        var text = StartupOutputRecovery.Describe(report);

        Assert.Contains("D:\\.tc-txn-abc", text);
        Assert.Contains("人工核对", text);
        Assert.True(report.NeedsAttention);
    }

    [Fact]
    public void Describe_OnlyInProgress_SaysSkipped()
    {
        var report = Report(Item(OutputRecoveryAction.InProgress));

        var text = StartupOutputRecovery.Describe(report);

        Assert.Contains("另一个知微窗口", text);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void AppStartup_RunsRecoveryOnNormalStartupOnly()
    {
        var source = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml.cs"));

        const string call = "StartupOutputRecovery.Run(viewModel);";
        var index = source.IndexOf(call, StringComparison.Ordinal);
        Assert.True(index >= 0, "主窗口启动时必须扫描遗留输出事务。");

        // 调用必须落在「非走查」分支里：走查通道不该碰开发者真实的本机状态。
        var guard = source.LastIndexOf("if (!isWalkthrough)", index, StringComparison.Ordinal);
        Assert.True(guard >= 0, "启动恢复必须放在 if (!isWalkthrough) 块内。");
        Assert.DoesNotContain("isWalkthrough =", source[guard..index]);
    }

    private static OutputRecoveryItem Item(OutputRecoveryAction action) => new(
        "0123456789abcdef0123456789abcdef",
        "D:\\导出\\成绩条.xlsx",
        "D:\\.tc-txn-abc",
        action,
        "测试条目。");

    private static OutputRecoveryReport Report(params OutputRecoveryItem[] items) =>
        new(items, DateTimeOffset.UtcNow);
}
