using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// 可注入的批改引擎。App 层编排只依赖此接口，测试可注入假引擎返回确定结果，
/// 不依赖真实模型服务或网络。
/// </summary>
public interface IGradingEngine
{
    /// <summary>
    /// 批改一道题的裁切图。<paramref name="source"/> 决定提示词走「以标准答案为准」还是「自行解题」。
    /// </summary>
    Task<GradingResult> GradeAsync(
        SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token);

    /// <summary>
    /// 批量批改：一次调用处理多个裁切图。默认实现逐项调用 <see cref="GradeAsync"/>，
    /// Noop 与测试假引擎无需改动即可继续工作；HTTP 引擎覆盖为一次请求多张裁图。
    /// Core 只处理给定的项，绝不为凑批自己裁页或发送整页。
    /// </summary>
    async Task<IReadOnlyList<GradingBatchResult>> GradeBatchAsync(
        IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        var results = new List<GradingBatchResult>(items.Count);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var result = await GradeAsync(item.Crop, item.Question, source, token).ConfigureAwait(false);
            results.Add(new GradingBatchResult(item.PageId, item.Question.Id, result));
        }
        return results;
    }
}

/// <summary>
/// 批改服务的连接与生成参数。ApiKey 只在内存中流转，ToString 必须脱敏，
/// 否则 record 自动生成的字符串会把 key 明文打进日志。
/// <para>Effort（思考强度）留空表示由服务端决定，请求体不携带 effort 键；
/// token 上限不再由客户端设置，输出预算交给服务端配置。</para>
/// </summary>
public sealed record GradingEngineOptions(
    string BaseUrl, string Model, string ApiKey, int MaxEdge, int TimeoutSeconds, double Temperature,
    string Effort = "")
{
    /// <summary>只把 ApiKey 打成掩码，其余字段照常输出以便排查连接问题。</summary>
    public override string ToString()
        => $"GradingEngineOptions(BaseUrl={BaseUrl}, Model={Model}, ApiKey=sk-***, " +
           $"MaxEdge={MaxEdge}, TimeoutSeconds={TimeoutSeconds}, Temperature={Temperature}, Effort={Effort})";
}

/// <summary>批改流程共用的版面常量，与填涂识别的 PDF DPI 保持一致。</summary>
public static class GradingOptions
{
    public const int PdfDpi = 200;

    /// <summary>单个批量请求最多携带的裁图数；App 负责把更大的批拆小，Core 只处理给定项。</summary>
    public const int MaxImagesPerRequest = 10;
}

/// <summary>批改未启用时的默认引擎：恒返回可复核的 Unreadable 与空读数，且尊重取消。</summary>
public sealed class NoopGradingEngine : IGradingEngine, IRosterMatchReader
{
    public Task<GradingResult> GradeAsync(
        SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(GradingResult.Unreadable("批改未启用"));
    }

    public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(RosterMatchReading.Empty(string.Empty));
    }
}
