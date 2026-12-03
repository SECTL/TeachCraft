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
}

/// <summary>
/// 批改服务的连接与生成参数。ApiKey 只在内存中流转，ToString 必须脱敏，
/// 否则 record 自动生成的字符串会把 key 明文打进日志。
/// </summary>
public sealed record GradingEngineOptions(
    string BaseUrl, string Model, string ApiKey, int MaxEdge, int TimeoutSeconds, double Temperature)
{
    /// <summary>只把 ApiKey 打成掩码，其余字段照常输出以便排查连接问题。</summary>
    public override string ToString()
        => $"GradingEngineOptions(BaseUrl={BaseUrl}, Model={Model}, ApiKey=sk-***, " +
           $"MaxEdge={MaxEdge}, TimeoutSeconds={TimeoutSeconds}, Temperature={Temperature})";
}

/// <summary>批改流程共用的版面常量，与填涂识别的 PDF DPI 保持一致。</summary>
public static class GradingOptions
{
    public const int PdfDpi = 200;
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
