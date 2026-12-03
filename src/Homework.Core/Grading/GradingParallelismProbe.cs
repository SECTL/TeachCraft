using Homework.Core;

namespace Homework.Core.Grading;

/// <summary>并发探测的结论：能全部成功的最高并发；全失败时为 1 并带最后一次失败的原因。</summary>
public sealed record GradingProbeResult(int MaxWorking, string? Reason);

/// <summary>
/// 最高并发的自动探测：按 max→max/2→…→1 逐级同时发出 N 个最小请求，
/// 第一级全部成功即认定该级可用。鉴权拒绝立即抛出——key 或额度有问题时降级毫无意义；
/// 其余失败（限流、超时、网络）视为「该级扛不住」逐级下降；全失败返回 1 并带原因；取消即停。
/// </summary>
public static class GradingParallelismProbe
{
    public const int DefaultMax = 200;

    public static async Task<GradingProbeResult> ProbeAsync(
        Func<int, CancellationToken, Task> sendLevel,
        int max = DefaultMax,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(sendLevel);
        token.ThrowIfCancellationRequested();

        string? lastReason = null;
        var level = Math.Max(1, max);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var sends = new Task[level];
                for (var i = 0; i < level; i++)
                    sends[i] = sendLevel(level, token);
                await Task.WhenAll(sends).ConfigureAwait(false);
                return new GradingProbeResult(level, null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsAuthRejection(ex))
            {
                lastReason = ex.Message;
            }

            if (level <= 1)
                return new GradingProbeResult(1, lastReason ?? "并发探测全部失败，请稍后重试。");
            level = Math.Max(1, level / 2);
        }
    }

    /// <summary>
    /// 鉴权拒绝按引擎的固定文案识别：401/403 会抛「{服务}服务拒绝：请检查 API key 或额度」，
    /// 这条文案本身就是整批中止的契约（见 HttpGradingEngine.PostChatAsync），
    /// 而限流 / 超时等失败重试耗尽后也是 HomeworkException，必须靠文案区分。
    /// </summary>
    private static bool IsAuthRejection(Exception exception) =>
        exception is HomeworkException &&
        exception.Message.Contains("服务拒绝", StringComparison.Ordinal);
}
