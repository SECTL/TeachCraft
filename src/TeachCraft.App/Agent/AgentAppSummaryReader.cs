using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

/// <summary>
/// 只读应用摘要的采集器：只问宿主回调「这个 key 对应的应用现在是什么状态」，
/// 不调用任何 Ensure*WindowOpen、不读归档 / 快照文件。
/// 宿主回调未注入（测试 / 走查）时，所有应用一律返回 IsOpen=false。
/// </summary>
public static class AgentAppSummaryReader
{
    /// <summary>
    /// 采集摘要。appKey 为空返回 9 个应用（未打开的也返回 IsOpen=false 的占位）；
    /// 非空只返回该 key（认不出返回空列表）。
    /// </summary>
    public static IReadOnlyList<AgentAppSummary> ReadAll(
        Func<string, AgentAppSummary?>? hostReader,
        string? appKey = null)
    {
        if (!string.IsNullOrWhiteSpace(appKey))
        {
            var normalized = AgentAppSummaryCatalog.NormalizeKey(appKey);
            if (normalized is null) return Array.Empty<AgentAppSummary>();
            return [ReadOne(hostReader, normalized)];
        }

        var list = new List<AgentAppSummary>(AgentAppSummaryCatalog.Keys.Count);
        foreach (var key in AgentAppSummaryCatalog.Keys)
            list.Add(ReadOne(hostReader, key));
        return list;
    }

    private static AgentAppSummary ReadOne(Func<string, AgentAppSummary?>? hostReader, string key)
    {
        if (hostReader is null) return AgentAppSummaryCatalog.NotOpen(key);

        AgentAppSummary? summary;
        try
        {
            summary = hostReader(key);
        }
        catch (Exception)
        {
            // 采集失败只当作未打开，绝不把异常文本塞进摘要。
            return AgentAppSummaryCatalog.NotOpen(key);
        }

        if (summary is null) return AgentAppSummaryCatalog.NotOpen(key);
        if (!string.Equals(summary.AppKey, key, StringComparison.Ordinal))
            summary = summary with { AppKey = key };
        if (string.IsNullOrWhiteSpace(summary.AppName))
            summary = summary with { AppName = AgentAppSummaryCatalog.AppNameOf(key) };

        // 运行时防御：不合白名单的摘要整条丢弃，只报「已打开」不带任何字段。
        return AgentAppSummaryCatalog.IsPiiFree(summary)
            ? summary
            : new AgentAppSummary(key, summary.AppName, summary.IsOpen, new Dictionary<string, object?>());
    }

    /// <summary>构造一个未打开应用的占位摘要（宿主回调用）。</summary>
    public static AgentAppSummary NotOpen(string key) => AgentAppSummaryCatalog.NotOpen(key);
}
