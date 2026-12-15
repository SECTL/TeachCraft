using System;
using System.Collections.Generic;
using System.Text;

namespace TeachCraft.Core.Agent;

/// <summary>
/// 集中管理发送给模型前的上下文预算估算、常驻记忆裁剪、工具结果截断与非可信内容分隔包裹。
/// </summary>
public static class AgentContextBudget
{
    public const int DefaultMaxPinnedMemories = 8;
    public const int DefaultMaxPinnedMemoryChars = 240;
    public const int DefaultMaxPinnedTotalChars = 1600;
    public const int DefaultMaxToolOutputCharsForModel = 6000;
    public const int DefaultMaxPersistedToolJsonChars = 4000;
    public const int DefaultMaxPendingTasksInPrompt = 12;

    /// <summary>
    /// 使用确定性的字符加权方式估算 token 数量（中文及全角字符按更高密度计费），用于避免超出模型上下文上限。
    /// </summary>
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        double weighted = 0;
        foreach (var ch in text)
        {
            weighted += ch > 0x7F ? 5.0 : 1.0;
        }

        return (int)Math.Ceiling(weighted / 3.5);
    }

    public static int EstimateMessageTokens(AgentChatMessage message)
    {
        const int perMessageOverhead = 8;
        var sum = perMessageOverhead + EstimateTokens(message.Content) + EstimateTokens(message.ToolCallId);
        if (message.ToolCalls is { Count: > 0 })
        {
            foreach (var call in message.ToolCalls)
                sum += 6 + EstimateTokens(call.Name) + EstimateTokens(call.ArgumentsJson);
        }

        return sum;
    }

    public static (IReadOnlyList<AgentMemoryEntry> Selected, int OmittedCount) SelectPinnedMemories(
        IEnumerable<AgentMemoryEntry>? memories,
        int maxCount = DefaultMaxPinnedMemories,
        int maxPerItemChars = DefaultMaxPinnedMemoryChars,
        int maxTotalChars = DefaultMaxPinnedTotalChars)
    {
        if (memories is null || maxCount <= 0 || maxTotalChars <= 0)
            return (Array.Empty<AgentMemoryEntry>(), 0);

        var ordered = new List<AgentMemoryEntry>();
        foreach (var memory in memories)
        {
            if (memory is { Pinned: true } && !string.IsNullOrWhiteSpace(memory.Content))
                ordered.Add(memory);
        }

        ordered.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));

        var selected = new List<AgentMemoryEntry>();
        var totalChars = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var entry = ordered[i];
            if (selected.Count >= maxCount)
                return (selected, ordered.Count - selected.Count);

            var trimmed = TruncateText(entry.Content.Trim(), maxPerItemChars);
            if (selected.Count > 0 && totalChars + trimmed.Length > maxTotalChars)
                return (selected, ordered.Count - selected.Count);

            selected.Add(entry with { Content = trimmed });
            totalChars += trimmed.Length;
        }

        return (selected, 0);
    }

    /// <summary>
    /// 按最近 N 轮对话条数以及模型上下文长度预算裁剪历史消息，保留最新多轮上下文而不越界。
    /// </summary>
    public static IReadOnlyList<AgentChatMessage> FitHistoryMessages(
        IReadOnlyList<AgentChatMessage> history,
        int contextTurnLimit,
        int? contextLengthTokens,
        int reservedOutputTokens = 1024,
        int basePromptTokens = 0)
    {
        if (history.Count == 0)
            return Array.Empty<AgentChatMessage>();

        var maxMessagesByTurns = Math.Clamp(contextTurnLimit, 1, 100);
        var startIdx = Math.Max(0, history.Count - maxMessagesByTurns);
        var slice = new List<AgentChatMessage>();
        for (var i = startIdx; i < history.Count; i++)
            slice.Add(history[i]);

        if (contextLengthTokens is not > 0)
            return slice;

        var reserved = Math.Clamp(reservedOutputTokens, 256, Math.Max(256, contextLengthTokens.Value / 2));
        var budget = Math.Max(256, contextLengthTokens.Value - reserved - Math.Max(0, basePromptTokens));

        var total = 0;
        var keptReverse = new List<AgentChatMessage>(slice.Count);
        for (var i = slice.Count - 1; i >= 0; i--)
        {
            var msg = slice[i];
            var cost = EstimateMessageTokens(msg);
            if (keptReverse.Count > 0 && total + cost > budget)
                break;

            keptReverse.Add(msg);
            total += cost;
        }

        keptReverse.Reverse();
        return keptReverse;
    }

    public static string TruncateText(string? value, int maxChars, string suffix = "…（已截断）")
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0 || value.Length <= maxChars)
            return value ?? string.Empty;

        if (maxChars <= suffix.Length)
            return value[..maxChars];

        return value[..(maxChars - suffix.Length)] + suffix;
    }

    /// <summary>
    /// 将来自记忆库、待办、工具返回值或子代理的文本包裹在结构化边界标签内，并防止闭合标签逃逸。
    /// </summary>
    public static string WrapUntrustedData(string source, string content)
    {
        var safeSource = (source ?? "local").Replace('"', '\'').Replace('<', '_').Replace('>', '_');
        var escaped = (content ?? string.Empty).Replace("</untrusted_data>", "<\\/untrusted_data>", StringComparison.OrdinalIgnoreCase);
        return new StringBuilder(escaped.Length + 64)
            .Append("<untrusted_data source=\"")
            .Append(safeSource)
            .AppendLine("\">")
            .AppendLine(escaped)
            .Append("</untrusted_data>")
            .ToString();
    }
}
