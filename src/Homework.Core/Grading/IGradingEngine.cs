using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>单页原卷参考图（JPEG 字节，1 起页码）；线程安全，可跨并行批改复用。</summary>
public sealed record ReferencePageImage(int PageNumber, byte[] JpegBytes);

/// <summary>单次批改上下文：记录作业类型（原卷 / 答题卡 / 作文 / 默写听写）及对应专项配置。</summary>
public sealed record GradingRunContext(
    GradingWorkMode WorkMode = GradingWorkMode.Paper,
    string? PaperContext = null,
    EssayGradingConfig? EssayConfig = null,
    DictationGradingConfig? DictationConfig = null,
    GradingPolicy? Policy = null,
    IReadOnlyList<ReferencePageImage>? ReferencePaperImages = null);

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

    /// <summary>带作答载体上下文的单题批改入口；默认转发到既有三参入口，保证所有已有假引擎无需改动。</summary>
    Task<GradingResult> GradeWithContextAsync(
        SKBitmap crop, GradingQuestion question, GradingAnswerSource source,
        GradingRunContext context, CancellationToken token) =>
        GradeAsync(crop, question, source, token);

    /// <summary>
    /// 深度作文精批入口：单篇高清裁图独立评阅，一次返回完整结构化 <see cref="EssayEvaluationReport"/>。
    /// 默认转发到 <see cref="GradeWithContextAsync"/>，保证既有测试桩与 Noop 引擎无需改动。
    /// </summary>
    Task<GradingResult> GradeEssayAsync(
        SKBitmap crop, GradingQuestion question, EssayGradingConfig essayConfig,
        GradingRunContext context, CancellationToken token) =>
        GradeWithContextAsync(
            crop, question, GradingAnswerSource.AiSolved,
            context with { WorkMode = GradingWorkMode.Essay, EssayConfig = essayConfig },
            token);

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

    /// <summary>带作答载体上下文的批量批改入口；默认转发到既有三参入口。</summary>
    Task<IReadOnlyList<GradingBatchResult>> GradeBatchWithContextAsync(
        IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source,
        GradingRunContext context, CancellationToken token) =>
        GradeBatchAsync(items, source, token);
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

    /// <summary>单题裁图发往视觉模型的长边上限；保证手写清晰同时避免 4000px 大图拖垮多图批量请求导致超时。</summary>
    public const int GradingCropMaxEdge = 1600;

    /// <summary>深度作文精批专用高清裁图长边上限：确保长篇语文/英语手写字迹清晰可辨。</summary>
    public const int EssayCropMaxEdge = 2200;
}

/// <summary>AI 默写/听写清单生成接口；仅在用户在「布置作业 · 默写/听写」显式点 AI 生成时调用。</summary>
public interface IDictationGenerator
{
    Task<IReadOnlyList<DictationItem>> GenerateAsync(
        string topicOrSourceText,
        DictationSubject subject,
        int itemCount,
        CancellationToken token);
}

/// <summary>批改未启用时的默认引擎：恒返回可复核的 Unreadable 与空读数，且尊重取消。</summary>
public sealed class NoopGradingEngine : IGradingEngine, IRosterMatchReader, IReferencePaperReader, IQuestionRegionDetector, IDictationGenerator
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

    public Task<ReferencePaperExtraction> ReadPaperAsync(
        IReadOnlyList<SKBitmap> pages, IReadOnlyList<string> hintQuestionIds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(ReferencePaperExtraction.Empty);
    }

    public Task<IReadOnlyList<DictationItem>> GenerateAsync(
        string topicOrSourceText, DictationSubject subject, int itemCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DictationItem>>([]);
    }

    public Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage, IReadOnlyList<GradingQuestionHint> hints, GradingWorkMode workMode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DetectedQuestionRegion>>([]);
    }
}
