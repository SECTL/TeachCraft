namespace TeachCraft.Core.Agent;

/// <summary>
/// 模型连接设置（不含密钥）。密钥单独走 <see cref="IAgentSecretStore"/>，绝不写进这份记录。
/// </summary>
/// <param name="Enabled">是否允许把认不出的输入交给模型；默认关闭。</param>
/// <param name="BaseUrl">OpenAI 兼容接口根地址，例如 https://api.example.com/v1。</param>
/// <param name="Model">模型名。</param>
/// <param name="SendContext">是否把常驻记忆与未完成任务一并作为上下文发送；默认关闭。</param>
/// <param name="TimeoutSeconds">单次请求超时秒数。</param>
public sealed record AgentModelSettings(
    bool Enabled,
    string BaseUrl,
    string Model,
    bool SendContext,
    int TimeoutSeconds)
{
    public const int DefaultTimeoutSeconds = 60;
    public const int MinTimeoutSeconds = 5;
    public const int MaxTimeoutSeconds = 300;

    public static AgentModelSettings Default { get; } = new(
        Enabled: false,
        BaseUrl: string.Empty,
        Model: string.Empty,
        SendContext: false,
        TimeoutSeconds: DefaultTimeoutSeconds);

    /// <summary>去掉首尾空白并夹住超时；空地址 / 空模型不算「配置完整」。</summary>
    public AgentModelSettings Normalized() => this with
    {
        BaseUrl = (BaseUrl ?? string.Empty).Trim().TrimEnd('/'),
        Model = (Model ?? string.Empty).Trim(),
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds),
    };

    public bool IsConfigured => BaseUrl.Length > 0 && Model.Length > 0;

    /// <summary>只有开关打开且地址、模型、密钥都齐了才会真的发请求。</summary>
    public bool IsUsable(bool hasApiKey) => Enabled && IsConfigured && hasApiKey;
}

/// <summary>读取结果：设置 + 读失败时给老师的一句话（失败时按默认关闭处理）。</summary>
public sealed record AgentModelSettingsLoadResult(AgentModelSettings Settings, string? Error);

/// <summary>模型连接设置的落盘位置：%LOCALAPPDATA%\TeachCraft\Agent\model-settings.json。</summary>
public interface IAgentModelSettingsStore
{
    AgentModelSettingsLoadResult Load();

    /// <summary>保存成功返回 true；失败时 <see cref="LastError"/> 给出原因。</summary>
    bool Save(AgentModelSettings settings);

    string? LastError { get; }

    string RootDirectory { get; }
}

/// <summary>
/// API Key 的落盘位置。实现必须加密保存、读不出就当没有密钥（fail-closed），
/// 并且绝不在 <see cref="LastError"/>、日志或任何 ToString 里回显密钥本身。
/// </summary>
public interface IAgentSecretStore
{
    /// <summary>加密后落盘；成功返回 true。</summary>
    bool Save(string apiKey);

    /// <summary>读不到、文件损坏或解密失败一律返回 null——宁可当作没配过，也不降级成明文。</summary>
    string? Load();

    bool Clear();

    bool HasKey { get; }

    string? LastError { get; }

    string RootDirectory { get; }
}

/// <summary>提供给模型的 OpenAI Function Calling 工具规格。</summary>
public sealed record AgentToolDefinition(
    string Name,
    string Description,
    string ParametersSchemaJson);

/// <summary>模型发出的一次工具调用。</summary>
public sealed record AgentToolCall(
    string CallId,
    string Name,
    string ArgumentsJson);

/// <summary>流式响应增量片段：推理链增量或正文增量。</summary>
public sealed record AgentStreamDelta(
    string? ReasoningDelta = null,
    string? TextDelta = null);

/// <summary>一条发给模型的消息。</summary>
public sealed record AgentChatMessage(
    string Role,
    string Content,
    IReadOnlyList<AgentToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? Name = null,
    string? ReasoningContent = null);

/// <summary>一次补全请求。</summary>
public sealed record AgentChatRequest(
    string BaseUrl,
    string ApiKey,
    string Model,
    IReadOnlyList<AgentChatMessage> Messages,
    TimeSpan Timeout,
    double? Temperature = null,
    IReadOnlyList<AgentToolDefinition>? Tools = null,
    string? ReasoningEffort = null,
    int? MaxOutputTokens = null);

/// <summary>补全结果：成功带正文/工具调用，失败带一句可读中文（绝不把异常原文或密钥拼进去）。</summary>
public sealed record AgentChatResult(
    bool Success,
    string? Text,
    string? Error,
    IReadOnlyList<AgentToolCall>? ToolCalls = null,
    string? Reasoning = null,
    string? FinishReason = null,
    int? PromptTokens = null,
    int? CompletionTokens = null)
{
    public static AgentChatResult Ok(string text) => new(true, text, null);

    public static AgentChatResult Ok(
        string? text,
        IReadOnlyList<AgentToolCall>? toolCalls,
        string? reasoning = null,
        string? finishReason = null,
        int? promptTokens = null,
        int? completionTokens = null) => new(true, text, null, toolCalls, reasoning, finishReason, promptTokens, completionTokens);

    public static AgentChatResult Fail(string error) => new(false, null, error);
}

/// <summary>获取可用模型列表的请求：GET {BaseUrl}/models，只带 Bearer 密钥，不发送任何对话内容。</summary>
public sealed record AgentModelListRequest(
    string BaseUrl,
    string ApiKey,
    TimeSpan Timeout);

/// <summary>模型列表结果：成功带模型 ID 列表（保持接口返回顺序、已去重），失败带一句可读中文。</summary>
public sealed record AgentModelListResult(
    bool Success,
    IReadOnlyList<string> ModelIds,
    string? Error)
{
    public static AgentModelListResult Ok(IReadOnlyList<string> modelIds) => new(true, modelIds, null);

    public static AgentModelListResult Fail(string error) => new(false, Array.Empty<string>(), error);
}

/// <summary>
/// 模型客户端。只有设置里开关打开、地址与密钥齐全时才会被调用；
/// 关闭时不得构造请求、不得建立连接。
/// </summary>
public interface IAgentModelClient
{
    Task<AgentChatResult> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取该接口可用的模型 ID 列表（GET /models）。默认实现返回不支持，自动兼容只实现补全的替身客户端。
    /// </summary>
    Task<AgentModelListResult> ListModelsAsync(
        AgentModelListRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult(AgentModelListResult.Fail("当前模型客户端不支持获取模型列表。"));

    /// <summary>
    /// 流式补全：默认实现自动兼容只实现 <see cref="CompleteAsync"/> 的替身客户端。
    /// </summary>
    async Task<AgentChatResult> StreamCompleteAsync(
        AgentChatRequest request,
        Action<AgentStreamDelta>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        var result = await CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            if (!string.IsNullOrEmpty(result.Reasoning))
                onDelta?.Invoke(new AgentStreamDelta(ReasoningDelta: result.Reasoning));
            if (!string.IsNullOrEmpty(result.Text))
                onDelta?.Invoke(new AgentStreamDelta(TextDelta: result.Text));
        }
        return result;
    }
}
