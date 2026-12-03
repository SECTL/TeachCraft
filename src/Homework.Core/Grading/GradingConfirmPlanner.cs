using System.Globalization;

namespace Homework.Core.Grading;

/// <summary>批改花费估算区间。次数与 token 都是有界闭区间，且下界不大于上界。</summary>
public sealed record GradingTokenEstimate(long MinCalls, long MaxCalls, long MinTokens, long MaxTokens);

/// <summary>
/// 批改调用量与 token 的纯函数估算。按最坏界算：
/// 调用次数 = 页数 × 每页题数 × 趟数 × 重试上限。
/// </summary>
public static class GradingTokenEstimator
{
    /// <summary>每次调用的输入 token 上限。</summary>
    public const int InputTokensPerCall = 800;

    /// <summary>每次调用的输出 token 上限。</summary>
    public const int OutputTokensPerCall = 700;

    /// <summary>引擎重试上限：最坏情况下每次批改调用会尝试这么多次。</summary>
    public const int RetryCeiling = 3;

    private const long TokensPerCall = InputTokensPerCall + (long)OutputTokensPerCall;

    /// <summary>
    /// 估算调用与 token 的有界区间。
    /// <para>下界按「每题一次调用、不重试」计：页数 × 每页题数 × 趟数；上界再乘 <see cref="RetryCeiling"/>。</para>
    /// <para>页数或题数非正时按 0 处理，区间退化为 [0, 0]，仍然有序。</para>
    /// </summary>
    public static GradingTokenEstimate Estimate(int pageCount, int questionCount, bool doublePass)
    {
        var pages = Math.Max(0, pageCount);
        var questions = Math.Max(0, questionCount);
        var passes = doublePass ? 2 : 1;
        var baseCalls = (long)pages * questions * passes;
        var minCalls = baseCalls;
        var maxCalls = baseCalls * RetryCeiling;
        return new GradingTokenEstimate(
            minCalls,
            maxCalls,
            minCalls * TokensPerCall,
            maxCalls * TokensPerCall);
    }

    /// <summary>
    /// 按实际分组的批列表估算：<paramref name="batchImageCounts"/> 是每批的裁图数（见
    /// <see cref="GradingBatchPlanner.PlanBatchSizes"/>）。下界按「每批一次调用、不重试」计，
    /// 输入 token 随批内张数放大（每张 800）、输出按每次 700；上界再乘 <see cref="RetryCeiling"/>。
    /// Page / Paper 分组时调用次数不再是页数 × 题数。
    /// </summary>
    public static GradingTokenEstimate Estimate(IReadOnlyList<int> batchImageCounts, bool doublePass)
    {
        ArgumentNullException.ThrowIfNull(batchImageCounts);
        var passes = doublePass ? 2 : 1;
        long minCalls = batchImageCounts.Count * passes;
        var minTokens = 0L;
        foreach (var images in batchImageCounts)
            minTokens += (Math.Max(0, images) * (long)InputTokensPerCall + OutputTokensPerCall) * passes;
        return new GradingTokenEstimate(minCalls, minCalls * RetryCeiling, minTokens, minTokens * RetryCeiling);
    }
}

/// <summary>
/// 批改前确认文案。纯函数，不弹窗、不联网、不落盘。
/// <para>调用方必须只在 <see cref="HomeworkGradingSettings.ConfirmBeforeRun"/> 为 true 时咨询本规划器；
/// 为 false 时直接跳过确认、不弹窗。页数非正时返回 null，表示既不弹窗也不启动批改。</para>
/// <para><paramref name="doublePass"/> 由调用方原样传入以便与估算保持同一判定；区间已编码在
/// <paramref name="estimate"/> 里，文案不重复计算，避免两处口径漂移。</para>
/// </summary>
public static class GradingConfirmPlanner
{
    /// <summary>
    /// 生成一句中文确认文案；页数非正时返回 null。
    /// <paramref name="planNote"/> 是按实际分组生成的计划说明（如「每页 1 个 AI · 最高 8 并行」，
    /// 见 <see cref="GradingBatchPlanner.DescribePlan"/>）；为空时文案保持原形态。
    /// </summary>
    public static string? Describe(
        int pageCount, int questionCount, int unansweredKeyCount, bool doublePass, GradingTokenEstimate estimate,
        string? planNote = null)
    {
        if (pageCount <= 0) return null;

        var minCalls = estimate.MinCalls.ToString(CultureInfo.InvariantCulture);
        var maxCalls = estimate.MaxCalls.ToString(CultureInfo.InvariantCulture);
        var minTokens = estimate.MinTokens.ToString(CultureInfo.InvariantCulture);
        var maxTokens = estimate.MaxTokens.ToString(CultureInfo.InvariantCulture);
        var plan = string.IsNullOrWhiteSpace(planNote) ? string.Empty : $"{planNote}，";

        return $"本批 {pageCount} 页 · {questionCount} 道题（其中 {unansweredKeyCount} 题未填标准答案），"
            + $"{plan}预计调用 {minCalls}–{maxCalls} 次、约 {minTokens}–{maxTokens} token（含重试上限），"
            + "将产生费用，是否继续？";
    }
}
