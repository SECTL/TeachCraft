namespace TeachCraft.Core.Agent;

/// <summary>
/// 子代理批量调度器：统一使用配置里的「子代理模型」（未指定时跟随主模型），
/// 并通过 <see cref="SemaphoreSlim"/> 严格限制同时在途的模型请求数不超过「子代理并发上限」。
/// </summary>
public static class AgentSubagentDispatcher
{
    public static async Task<IReadOnlyList<AgentChatResult>> RunBatchAsync<T>(
        IAgentModelClient client,
        AgentModelHubConfig hub,
        string? apiKey,
        IEnumerable<T> items,
        Func<T, IReadOnlyList<AgentChatMessage>> buildMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(buildMessages);

        var profile = hub.ActiveProfile;
        if (!hub.Enabled || profile is null || string.IsNullOrWhiteSpace(profile.BaseUrl) || string.IsNullOrWhiteSpace(apiKey))
            return [AgentChatResult.Fail("模型连接未启用或配置不完整。")];

        var subagentModel = profile.EffectiveSubagentModel;
        if (string.IsNullOrWhiteSpace(subagentModel))
            return [AgentChatResult.Fail("未配置可用的主模型或子代理模型。")];

        var workItems = items.ToArray();
        if (workItems.Length == 0) return Array.Empty<AgentChatResult>();

        var limit = Math.Clamp(
            hub.SubagentConcurrencyLimit,
            AgentModelHubConfig.MinSubagentConcurrency,
            AgentModelHubConfig.MaxSubagentConcurrency);
        using var gate = new SemaphoreSlim(limit, limit);
        var timeout = TimeSpan.FromSeconds(profile.TimeoutSeconds);

        var tasks = workItems.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var request = new AgentChatRequest(
                    profile.BaseUrl,
                    apiKey,
                    subagentModel,
                    buildMessages(item),
                    timeout,
                    hub.Temperature,
                    ReasoningEffort: profile.SubagentReasoningEffort);
                return await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
