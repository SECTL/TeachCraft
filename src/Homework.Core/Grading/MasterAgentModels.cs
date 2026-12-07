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

/// <summary>总控 Agent 对话引擎接口；走查与未启用 AI 时使用 <see cref="NoopMasterAgentLlmClient"/>。</summary>
public interface IMasterAgentLlmClient
{
    Task<MasterAgentModelTurn> CompleteAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        CancellationToken token);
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
