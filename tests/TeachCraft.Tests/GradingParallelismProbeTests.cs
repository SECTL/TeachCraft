using System.Collections.Concurrent;
using Homework.Core;
using Homework.Core.Grading;

namespace TeachCraft.Tests;

/// <summary>
/// 并发探测：按 max→max/2→…→1 逐级同时发出 N 个最小请求，第一级全成功即返回该级；
/// 鉴权拒绝立即抛出，其余失败逐级下降，全失败返回 1 并带原因，取消即停。
/// 全部用假 sender，不联网。
/// </summary>
public sealed class GradingParallelismProbeTests
{
    private const string RejectionMessage = "批改服务拒绝：请检查 API key 或额度";
    private const string OverloadMessage = "批改服务请求失败（HTTP 429），请稍后重试。";

    [Fact]
    public async Task Probe_AllLevelsSucceed_ReturnsMaxImmediately()
    {
        var sender = new FakeSender(FakeSenderMode.Ok);

        var result = await GradingParallelismProbe.ProbeAsync(
            sender.SendAsync, max: 200, CancellationToken.None);

        Assert.Equal(200, result.MaxWorking);
        Assert.Null(result.Reason);
        Assert.Equal(new[] { 200 }, sender.RequestedLevels);
        Assert.Equal(200, sender.CallsPerLevel[200]);
    }

    [Fact]
    public async Task Probe_ConcurrencyCap50_RampsDownTo50()
    {
        var sender = new FakeSender(FakeSenderMode.CappedOverload, cap: 50);

        var result = await GradingParallelismProbe.ProbeAsync(
            sender.SendAsync, max: 200, CancellationToken.None);

        Assert.Equal(50, result.MaxWorking);
        Assert.Null(result.Reason);
        // 200 / 100 两级扛不住逐级下降；50 级全成功即止。
        Assert.Equal(new[] { 200, 100, 50 }, sender.RequestedLevels);
        Assert.Equal(200, sender.CallsPerLevel[200]);
        Assert.Equal(100, sender.CallsPerLevel[100]);
        Assert.Equal(50, sender.CallsPerLevel[50]);
        Assert.False(sender.CallsPerLevel.ContainsKey(25));
    }

    [Fact]
    public async Task Probe_AuthRejection_RethrowsWithoutRampingDown()
    {
        var sender = new FakeSender(FakeSenderMode.AuthRejection);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => GradingParallelismProbe.ProbeAsync(sender.SendAsync, max: 200, CancellationToken.None));

        Assert.Equal(RejectionMessage, ex.Message);
        Assert.Equal(new[] { 200 }, sender.RequestedLevels);
    }

    [Fact]
    public async Task Probe_CanceledToken_StopsProbe()
    {
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        // Task.WhenAll 把取消包成 TaskCanceledException（OperationCanceledException 的子类），
        // 契约是「取消以 OCE 家族浮出」而非具体类型，因此用 ThrowsAny。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GradingParallelismProbe.ProbeAsync(
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), max: 200, cts.Token));
    }

    [Fact]
    public async Task Probe_Max8_LevelsAre8_4_2_1_AllFailReturnsOneWithReason()
    {
        var sender = new FakeSender(FakeSenderMode.AlwaysOverload);

        var result = await GradingParallelismProbe.ProbeAsync(
            sender.SendAsync, max: 8, CancellationToken.None);

        Assert.Equal(1, result.MaxWorking);
        Assert.NotNull(result.Reason);
        Assert.Contains("429", result.Reason, StringComparison.Ordinal);
        Assert.Equal(new[] { 8, 4, 2, 1 }, sender.RequestedLevels);
    }

    private enum FakeSenderMode
    {
        Ok,
        CappedOverload,
        AuthRejection,
        AlwaysOverload,
    }

    /// <summary>
    /// 假 sender：记录每次被请求的级别与调用次数。
    /// CappedOverload 模式在并发上限内的级别用「同级到齐屏障」返回——
    /// 探测若没有真正同时发出 level 个调用，屏障等不到同级到齐就会超时失败，测试随之变红。
    /// </summary>
    private sealed class FakeSender(FakeSenderMode mode, int cap = 0)
    {
        private readonly object _gate = new();
        private readonly ConcurrentDictionary<int, int> _arrived = new();

        public List<int> RequestedLevels { get; } = [];

        public Dictionary<int, int> CallsPerLevel { get; } = [];

        public Task SendAsync(int level, CancellationToken token)
        {
            lock (_gate)
            {
                if (RequestedLevels.Count == 0 || RequestedLevels[^1] != level)
                    RequestedLevels.Add(level);
                CallsPerLevel[level] = CallsPerLevel.GetValueOrDefault(level) + 1;
            }

            return mode switch
            {
                FakeSenderMode.Ok => Task.CompletedTask,
                FakeSenderMode.AuthRejection => throw new HomeworkException(RejectionMessage),
                FakeSenderMode.AlwaysOverload => throw new HomeworkException(OverloadMessage),
                _ => SendCappedAsync(level, token),
            };
        }

        private async Task SendCappedAsync(int level, CancellationToken token)
        {
            if (level > cap)
                throw new HomeworkException(OverloadMessage);

            // 到达数按级别只增不减：谁先到齐就全体放行，退出屏障不能撤销「已到齐」的事实。
            _arrived.AddOrUpdate(level, 1, (_, v) => v + 1);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (_arrived[level] < level)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException(
                        $"并发屏障超时：level={level}，已到齐 {_arrived[level]} 个调用");
                await Task.Delay(10, token).ConfigureAwait(false);
            }
        }
    }
}
