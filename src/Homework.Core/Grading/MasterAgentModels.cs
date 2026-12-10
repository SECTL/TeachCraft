using System.Text.Json.Nodes;

namespace Homework.Core.Grading;

/// <summary>总控 Agent 与工具调用循环的消息。</summary>
public sealed record MasterAgentChatMessage(
    string Role,
    string? Content = null,
    IReadOnlyList<MasterAgentToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? Name = null,
    string? ReasoningContent = null);

/// <summary>模型发出的一条函数工具调用。</summary>
public sealed record MasterAgentToolCall(
    string CallId,
    string Name,
    string ArgumentsJson);

/// <summary>暴露给总控模型的工具定义（OpenAI function calling 规范）。</summary>
public sealed record MasterAgentToolSpec(
    string Name,
    string Description,
    JsonObject ParametersSchema);

/// <summary>总控模型单轮响应：自然语言答复、可选推理思考链与/或待执行工具清单。</summary>
public sealed record MasterAgentModelTurn(
    string? Text,
    IReadOnlyList<MasterAgentToolCall> ToolCalls,
    string? Reasoning = null);

/// <summary>总控模型流式响应的增量片段（推理思考增量 / 正文增量）。</summary>
public sealed record MasterAgentStreamDelta(
    string? ReasoningDelta = null,
    string? TextDelta = null);

/// <summary>总控 Agent 对话引擎接口；走查与未启用 AI 时使用 <see cref="NoopMasterAgentLlmClient"/>。</summary>
public interface IMasterAgentLlmClient
{
    Task<MasterAgentModelTurn> CompleteAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        CancellationToken token);

    /// <summary>
    /// 流式对话接口：支持 SSE 的模型会实时回调 <paramref name="onDelta"/>；
    /// 默认回退至 <see cref="CompleteAsync"/> 并一次性回吐结果，保持已有实现完全兼容。
    /// </summary>
    async Task<MasterAgentModelTurn> StreamCompleteAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        Action<MasterAgentStreamDelta>? onDelta,
        CancellationToken token)
    {
        var turn = await CompleteAsync(messages, tools, token).ConfigureAwait(false);
        if (onDelta is not null)
        {
            if (!string.IsNullOrEmpty(turn.Reasoning))
                onDelta(new MasterAgentStreamDelta(ReasoningDelta: turn.Reasoning));
            if (!string.IsNullOrEmpty(turn.Text))
                onDelta(new MasterAgentStreamDelta(TextDelta: turn.Text));
        }
        return turn;
    }
}

/// <summary>未启用 AI 或走查模式下使用的空总控引擎，保证零网络请求。</summary>
public sealed class NoopMasterAgentLlmClient : IMasterAgentLlmClient
{
    public Task<MasterAgentModelTurn> CompleteAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        CancellationToken token) =>
        Task.FromResult(new MasterAgentModelTurn(null, Array.Empty<MasterAgentToolCall>()));
}
