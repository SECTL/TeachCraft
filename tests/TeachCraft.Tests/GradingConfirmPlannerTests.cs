using System.Globalization;
using Homework.Core.Grading;

namespace TeachCraft.Tests;

/// <summary>
/// 批改前花费拦截：估算区间必须按最坏界（页数 × 每页题数 × 趟数 × 重试上限），
/// 确认文案必须把页数、题数、未填答案数、调用区间与 token 区间如实说全。
/// 全程纯函数，不联网、不落盘。
/// </summary>
public sealed class GradingConfirmPlannerTests
{
    private static GradingTokenEstimate Estimate(int pages, int questions, bool doublePass)
        => GradingTokenEstimator.Estimate(pages, questions, doublePass);

    [Fact]
    public void Estimate_SinglePass_WorstCaseUsesRetryCeiling()
    {
        // 25 页 × 16 题 × 1 趟 × 3 次重试上限 = 1200 次；下界是每题一次、不重试 = 400 次。
        var estimate = Estimate(25, 16, doublePass: false);

        Assert.Equal(400, estimate.MinCalls);
        Assert.Equal(1200, estimate.MaxCalls);
        Assert.Equal(600_000, estimate.MinTokens);
        Assert.Equal(1_800_000, estimate.MaxTokens);
    }

    [Fact]
    public void Estimate_DoublePass_DoublesBothBounds()
    {
        var single = Estimate(25, 16, doublePass: false);
        var dual = Estimate(25, 16, doublePass: true);

        Assert.Equal(800, dual.MinCalls);
        Assert.Equal(2400, dual.MaxCalls);
        Assert.Equal(1_200_000, dual.MinTokens);
        Assert.Equal(3_600_000, dual.MaxTokens);
        Assert.Equal(2 * single.MinCalls, dual.MinCalls);
        Assert.Equal(2 * single.MaxCalls, dual.MaxCalls);
        Assert.Equal(2 * single.MinTokens, dual.MinTokens);
        Assert.Equal(2 * single.MaxTokens, dual.MaxTokens);
    }

    [Fact]
    public void Estimate_PageMultiplierIsNotDropped()
    {
        // 回归：漏乘页数会把 25×16 算成 48 次而不是 1200 次，把花费低估 25 倍。
        var onePage = Estimate(1, 16, doublePass: false);
        var manyPages = Estimate(25, 16, doublePass: false);

        Assert.Equal(48, onePage.MaxCalls);
        Assert.Equal(1200, manyPages.MaxCalls);
        Assert.Equal(25 * onePage.MaxCalls, manyPages.MaxCalls);
    }

    [Theory]
    [InlineData(0, 16, false)]
    [InlineData(-3, 16, false)]
    [InlineData(25, 0, false)]
    [InlineData(25, -2, true)]
    [InlineData(1, 1, true)]
    [InlineData(25, 16, false)]
    public void Estimate_IntervalIsBoundedAndOrdered(int pages, int questions, bool doublePass)
    {
        var estimate = Estimate(pages, questions, doublePass);

        Assert.True(estimate.MinCalls >= 0);
        Assert.True(estimate.MaxCalls >= estimate.MinCalls);
        Assert.True(estimate.MinTokens >= 0);
        Assert.True(estimate.MaxTokens >= estimate.MinTokens);
    }

    [Fact]
    public void Describe_HappyPath_ContainsAllRequiredPhrases()
    {
        var estimate = Estimate(25, 16, doublePass: false);

        var text = GradingConfirmPlanner.Describe(25, 16, 4, false, estimate);

        Assert.NotNull(text);
        Assert.Contains("本批 25 页", text, StringComparison.Ordinal);
        Assert.Contains("16 道题", text, StringComparison.Ordinal);
        Assert.Contains("其中 4 题未填标准答案", text, StringComparison.Ordinal);
        Assert.Contains("4 题未填", text, StringComparison.Ordinal);
        Assert.Contains("预计调用 400–1200 次", text, StringComparison.Ordinal);
        Assert.Contains("约 600000–1800000 token（含重试上限）", text, StringComparison.Ordinal);
        Assert.Contains("费用", text, StringComparison.Ordinal);
        Assert.EndsWith("是否继续？", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_DoublePass_UpperCallCountIsExactlyTwice()
    {
        var singleEstimate = Estimate(25, 16, doublePass: false);
        var dualEstimate = Estimate(25, 16, doublePass: true);

        var single = GradingConfirmPlanner.Describe(25, 16, 4, false, singleEstimate);
        var dual = GradingConfirmPlanner.Describe(25, 16, 4, true, dualEstimate);

        Assert.NotNull(single);
        Assert.NotNull(dual);
        Assert.Equal(2 * singleEstimate.MaxCalls, dualEstimate.MaxCalls);
        Assert.Contains("预计调用 400–1200 次", single, StringComparison.Ordinal);
        Assert.Contains("预计调用 800–2400 次", dual, StringComparison.Ordinal);
        Assert.Contains("约 1200000–3600000 token（含重试上限）", dual, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Describe_NonPositivePageCount_ReturnsNull(int pageCount)
    {
        var estimate = Estimate(pageCount, 16, doublePass: false);

        Assert.Null(GradingConfirmPlanner.Describe(pageCount, 16, 4, false, estimate));
    }

    [Fact]
    public void Describe_UsesSuppliedEstimateVerbatim()
    {
        // 文案不得自己另算一套数字：传入什么区间就如实印什么区间。
        var custom = new GradingTokenEstimate(7, 21, 10_500, 31_500);

        var text = GradingConfirmPlanner.Describe(3, 7, 2, false, custom);

        Assert.NotNull(text);
        Assert.Contains("预计调用 7–21 次", text, StringComparison.Ordinal);
        Assert.Contains("约 10500–31500 token（含重试上限）", text, StringComparison.Ordinal);
        Assert.Equal(
            $"本批 3 页 · 7 道题（其中 2 题未填标准答案），预计调用 7–21 次、"
            + $"约 10500–31500 token（含重试上限），将产生费用，是否继续？",
            text);
    }

    [Fact]
    public void TokenBounds_UseInvariantDigitsWithoutGroupSeparators()
    {
        var estimate = Estimate(25, 16, doublePass: false);

        Assert.Equal("600000", estimate.MinTokens.ToString(CultureInfo.InvariantCulture));
        Assert.Equal("1800000", estimate.MaxTokens.ToString(CultureInfo.InvariantCulture));
    }
}
