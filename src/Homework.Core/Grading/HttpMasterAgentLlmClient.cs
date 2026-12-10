using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Homework.Core.Grading;

/// <summary>
/// OpenAI 兼容的总控 Agent 对话与函数调用客户端。
/// 只由唯一装配点 <c>HomeworkGradingWiring.CreateMasterAgent</c> 在用户明确启用 AI 后构造；
/// 凭据只进请求头，绝不进入异常、日志或状态文本，重试与超时规则与 <see cref="HttpGradingEngine"/> 同源。
/// </summary>
public sealed class HttpMasterAgentLlmClient : IMasterAgentLlmClient, IDisposable
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan DefaultRetryBaseDelay = TimeSpan.FromSeconds(1);

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<HttpStatusCode> RetryableStatuses =
    [
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout,
    ];

    private static readonly Regex BearerTokenPattern = new(
        @"Bearer\s+[A-Za-z0-9._\-+/=]{6,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SkTokenPattern = new(
        @"\bsk-[A-Za-z0-9_\-]{8,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HtmlTagPattern = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private readonly GradingEngineOptions _options;
    private readonly HttpClient _client;
    private readonly TimeSpan _retryBaseDelay;

    public HttpMasterAgentLlmClient(
        GradingEngineOptions options, HttpMessageHandler handler, TimeSpan? retryBaseDelay = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);

        _options = options;
        _client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = options.TimeoutSeconds > 0
                ? TimeSpan.FromSeconds(Math.Max(options.TimeoutSeconds, 90))
                : Timeout.InfiniteTimeSpan,
        };
        _retryBaseDelay = retryBaseDelay ?? DefaultRetryBaseDelay;
    }

    public async Task<MasterAgentModelTurn> CompleteAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        token.ThrowIfCancellationRequested();

        var payload = BuildPayload(messages, tools, stream: false);
        var body = payload.ToJsonString(WireOptions);
        var raw = await PostChatAsync(body, token).ConfigureAwait(false);
        return ParseResponse(raw, _options.ApiKey);
    }

    public async Task<MasterAgentModelTurn> StreamCompleteAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        Action<MasterAgentStreamDelta>? onDelta,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        token.ThrowIfCancellationRequested();

        var payload = BuildPayload(messages, tools, stream: true);
        var body = payload.ToJsonString(WireOptions);
        var uri = BuildEndpointUri();

        var emittedAnyDelta = false;
        Action<MasterAgentStreamDelta>? wrappedDelta = onDelta is null
            ? null
            : d =>
            {
                if (!string.IsNullOrEmpty(d.ReasoningDelta) || !string.IsNullOrEmpty(d.TextDelta))
                    emittedAnyDelta = true;
                onDelta(d);
            };

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new HomeworkException(BuildTimeoutErrorMessage(uri, ex));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (attempt + 1 < MaxAttempts)
                {
                    await Task.Delay(HttpGradingEngine.RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                    continue;
                }
                // 部分免费中转或反向代理拒绝 SSE 长连接；仅对非明显不可达错误在首字节前尝试一次非流式回退
                if (!emittedAnyDelta && ShouldFallbackFromStreamError(ex))
                {
                    try
                    {
                        var fallback = await CompleteSingleAttemptAsync(messages, tools, token).ConfigureAwait(false);
                        EmitCompleteFallbackDeltas(fallback, onDelta);
                        return fallback;
                    }
                    catch (HomeworkException)
                    {
                        throw;
                    }
                }
                throw new HomeworkException(BuildNetworkErrorMessage(uri, ex, attempt + 1));
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var errBody = await ReadErrorBodySafeAsync(response, token).ConfigureAwait(false);
                response.Dispose();
                throw new HomeworkException(BuildHttpStatusErrorMessage(response.StatusCode, response.ReasonPhrase, errBody, uri, attempt + 1));
            }

            if (RetryableStatuses.Contains(response.StatusCode) && attempt + 1 < MaxAttempts)
            {
                response.Dispose();
                await Task.Delay(HttpGradingEngine.RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var errBody = await ReadErrorBodySafeAsync(response, token).ConfigureAwait(false);
                    // 若服务端因不支持 stream 返回 400/422/501，自动回退一次非流式请求
                    if (!emittedAnyDelta &&
                        (int)response.StatusCode is 400 or 422 or 501 &&
                        errBody.Contains("stream", StringComparison.OrdinalIgnoreCase))
                    {
                        var fallback = await CompleteSingleAttemptAsync(messages, tools, token).ConfigureAwait(false);
                        EmitCompleteFallbackDeltas(fallback, onDelta);
                        return fallback;
                    }
                    throw new HomeworkException(BuildHttpStatusErrorMessage(response.StatusCode, response.ReasonPhrase, errBody, uri, attempt + 1));
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    var raw = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    if (LooksLikeSse(raw))
                        return ParseSsePayload(raw, wrappedDelta, _options.ApiKey);

                    var nonStreamTurn = ParseResponse(raw, _options.ApiKey);
                    EmitCompleteFallbackDeltas(nonStreamTurn, onDelta);
                    return nonStreamTurn;
                }

                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    return await ReadSseStreamAsync(reader, wrappedDelta, token, _options.ApiKey).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    throw new HomeworkException(BuildTimeoutErrorMessage(uri, ex));
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    if (!emittedAnyDelta && attempt + 1 < MaxAttempts)
                    {
                        await Task.Delay(HttpGradingEngine.RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                        continue;
                    }
                    if (!emittedAnyDelta && ShouldFallbackFromStreamError(ex))
                    {
                        var fallback = await CompleteSingleAttemptAsync(messages, tools, token).ConfigureAwait(false);
                        EmitCompleteFallbackDeltas(fallback, onDelta);
                        return fallback;
                    }
                    throw new HomeworkException(BuildNetworkErrorMessage(uri, ex, attempt + 1));
                }
            }
        }
    }

    private async Task<MasterAgentModelTurn> CompleteSingleAttemptAsync(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        CancellationToken token)
    {
        var payload = BuildPayload(messages, tools, stream: false);
        var body = payload.ToJsonString(WireOptions);
        var raw = await PostChatAsync(body, token, maxAttempts: 1).ConfigureAwait(false);
        return ParseResponse(raw, _options.ApiKey);
    }

    private static bool ShouldFallbackFromStreamError(Exception ex)
    {
        var httpErr = ex is HttpRequestException hre ? hre.HttpRequestError : HttpRequestError.Unknown;
        var socketEx = FindInner<SocketException>(ex);
        var authEx = FindInner<AuthenticationException>(ex);

        if (httpErr is HttpRequestError.NameResolutionError
            or HttpRequestError.SecureConnectionError
            or HttpRequestError.ProxyTunnelError)
        {
            return false;
        }
        if (authEx is not null)
            return false;
        if (socketEx?.SocketErrorCode is SocketError.HostNotFound
            or SocketError.NoData
            or SocketError.TryAgain
            or SocketError.ConnectionRefused
            or SocketError.NetworkUnreachable
            or SocketError.HostUnreachable)
        {
            return false;
        }
        return true;
    }

    private static void EmitCompleteFallbackDeltas(MasterAgentModelTurn turn, Action<MasterAgentStreamDelta>? onDelta)
    {
        if (onDelta is null) return;
        if (!string.IsNullOrEmpty(turn.Reasoning))
            onDelta(new MasterAgentStreamDelta(ReasoningDelta: turn.Reasoning));
        if (!string.IsNullOrEmpty(turn.Text))
            onDelta(new MasterAgentStreamDelta(TextDelta: turn.Text));
    }

    private JsonObject BuildPayload(
        IReadOnlyList<MasterAgentChatMessage> messages,
        IReadOnlyList<MasterAgentToolSpec> tools,
        bool stream)
    {
        var wireMessages = new JsonArray();
        foreach (var msg in messages)
        {
            var obj = new JsonObject
            {
                ["role"] = msg.Role,
            };
            if (msg.Content is not null)
                obj["content"] = msg.Content;
            if (!string.IsNullOrWhiteSpace(msg.ReasoningContent))
                obj["reasoning_content"] = msg.ReasoningContent;
            if (!string.IsNullOrWhiteSpace(msg.ToolCallId))
                obj["tool_call_id"] = msg.ToolCallId;
            if (!string.IsNullOrWhiteSpace(msg.Name))
                obj["name"] = msg.Name;
            if (msg.ToolCalls is { Count: > 0 } calls)
            {
                var callArr = new JsonArray();
                foreach (var call in calls)
                {
                    callArr.Add(new JsonObject
                    {
                        ["id"] = call.CallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson,
                        },
                    });
                }
                obj["tool_calls"] = callArr;
            }
            wireMessages.Add(obj);
        }

        var payload = new JsonObject
        {
            ["model"] = _options.Model,
            ["messages"] = wireMessages,
            ["temperature"] = _options.Temperature,
        };
        if (stream)
            payload["stream"] = true;

        if (tools.Count > 0)
        {
            var wireTools = new JsonArray();
            foreach (var tool in tools)
            {
                wireTools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.ParametersSchema.DeepClone(),
                    },
                });
            }
            payload["tools"] = wireTools;
            payload["tool_choice"] = "auto";
        }

        if (!string.IsNullOrWhiteSpace(_options.Effort))
            payload["effort"] = _options.Effort;

        return payload;
    }

    private static bool LooksLikeSse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var span = raw.AsSpan().TrimStart();
        return span.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
    }

    internal static MasterAgentModelTurn ParseSsePayload(
        string raw, Action<MasterAgentStreamDelta>? onDelta = null, string? apiKeyToRedact = null)
    {
        using var sr = new StringReader(raw);
        return ReadSseStreamAsync(sr, onDelta, CancellationToken.None, apiKeyToRedact).GetAwaiter().GetResult();
    }

    private static async Task<MasterAgentModelTurn> ReadSseStreamAsync(
        TextReader reader, Action<MasterAgentStreamDelta>? onDelta, CancellationToken token, string? apiKeyToRedact = null)
    {
        var textSb = new StringBuilder();
        var reasoningSb = new StringBuilder();
        var toolAccum = new SortedDictionary<int, (string? Id, StringBuilder Name, StringBuilder Args)>();
        var inInlineThink = false;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null) break;
            if (line.Length == 0 || line.StartsWith(':')) continue;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("error", out var sseErr) &&
                    sseErr.ValueKind != JsonValueKind.Null)
                {
                    var detail = RedactSecretsStatic(ExtractServerErrorDetail(data), apiKeyToRedact);
                    throw new HomeworkException(
                        $"**模型流式输出中途报错**\n\n" +
                        $"- **原因解释**：服务端在流式响应（SSE）中返回了错误事件，常见于上游通道限流、模型过载或额度不足，请结合下方服务端报错排查。\n" +
                        $"- **服务端报错**：`{detail}`");
                }
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0)
                {
                    continue;
                }

                var choice = choices[0];
                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                {
                    if (!choice.TryGetProperty("message", out delta) || delta.ValueKind != JsonValueKind.Object)
                        continue;
                }

                var rPiece = ExtractDeltaText(delta, "reasoning_content")
                    ?? ExtractDeltaText(delta, "reasoning")
                    ?? ExtractDeltaText(delta, "thinking");
                if (!string.IsNullOrEmpty(rPiece))
                {
                    reasoningSb.Append(rPiece);
                    onDelta?.Invoke(new MasterAgentStreamDelta(ReasoningDelta: rPiece));
                }

                var cPiece = ExtractDeltaText(delta, "content");
                if (!string.IsNullOrEmpty(cPiece))
                {
                    RouteInlineThinkChunk(cPiece, ref inInlineThink, reasoningSb, textSb, onDelta);
                }

                if (delta.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                {
                    var fallbackIdx = toolAccum.Count;
                    foreach (var tc in tcArr.EnumerateArray())
                    {
                        if (tc.ValueKind != JsonValueKind.Object) continue;
                        var idx = tc.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out var iv)
                            ? iv
                            : fallbackIdx++;
                        if (!toolAccum.TryGetValue(idx, out var entry))
                            entry = (null, new StringBuilder(), new StringBuilder());

                        if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString()))
                            entry.Id = idEl.GetString();

                        if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                        {
                            if (fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                                entry.Name.Append(nEl.GetString());
                            if (fnEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                                entry.Args.Append(aEl.GetString());
                        }
                        toolAccum[idx] = entry;
                    }
                }
            }
            catch (JsonException)
            {
                // 跳过不完整或心跳事件行
            }
        }

        var calls = new List<MasterAgentToolCall>(toolAccum.Count);
        var order = 0;
        foreach (var (_, (id, nameSb, argsSb)) in toolAccum)
        {
            order++;
            var name = nameSb.ToString().Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var callId = string.IsNullOrWhiteSpace(id)
                ? $"call_{order}_{Guid.NewGuid():N}"[..16]
                : id.Trim();
            var args = argsSb.Length > 0 ? argsSb.ToString() : "{}";
            calls.Add(new MasterAgentToolCall(callId, name, args));
        }

        var finalText = textSb.Length > 0 ? textSb.ToString().Trim() : null;
        var reasoningParts = new List<string>();
        if (reasoningSb.Length > 0)
            reasoningParts.Add(reasoningSb.ToString().Trim());
        if (!string.IsNullOrWhiteSpace(finalText))
            finalText = ExtractThinkTags(finalText, reasoningParts);

        if (calls.Count == 0 && TryExtractInlineToolCalls(finalText, out var inlineCalls, out var cleaned))
        {
            calls.AddRange(inlineCalls);
            finalText = cleaned;
        }

        var finalReasoning = reasoningParts.Count > 0
            ? string.Join("\n\n", reasoningParts.Where(static s => !string.IsNullOrWhiteSpace(s)))
            : null;
        return new MasterAgentModelTurn(finalText, calls, finalReasoning);
    }

    private static string? ExtractDeltaText(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.String) return el.GetString();
        if (el.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in el.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("text", out var tEl) &&
                    tEl.ValueKind == JsonValueKind.String)
                {
                    sb.Append(tEl.GetString());
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        return null;
    }

    private static void RouteInlineThinkChunk(
        string chunk,
        ref bool inInlineThink,
        StringBuilder reasoningSb,
        StringBuilder textSb,
        Action<MasterAgentStreamDelta>? onDelta)
    {
        var cursor = 0;
        while (cursor < chunk.Length)
        {
            if (!inInlineThink)
            {
                var openThink = chunk.IndexOf("<think>", cursor, StringComparison.OrdinalIgnoreCase);
                var openThought = chunk.IndexOf("<thought>", cursor, StringComparison.OrdinalIgnoreCase);
                int openIdx = -1;
                int openLen = 0;
                if (openThink >= 0 && (openThought < 0 || openThink <= openThought)) { openIdx = openThink; openLen = 7; }
                else if (openThought >= 0) { openIdx = openThought; openLen = 9; }

                if (openIdx < 0)
                {
                    var piece = chunk[cursor..];
                    textSb.Append(piece);
                    onDelta?.Invoke(new MasterAgentStreamDelta(TextDelta: piece));
                    break;
                }

                if (openIdx > cursor)
                {
                    var before = chunk[cursor..openIdx];
                    textSb.Append(before);
                    onDelta?.Invoke(new MasterAgentStreamDelta(TextDelta: before));
                }
                inInlineThink = true;
                cursor = openIdx + openLen;
            }
            else
            {
                var closeThink = chunk.IndexOf("</think>", cursor, StringComparison.OrdinalIgnoreCase);
                var closeThought = chunk.IndexOf("</thought>", cursor, StringComparison.OrdinalIgnoreCase);
                int closeIdx = -1;
                int closeLen = 0;
                if (closeThink >= 0 && (closeThought < 0 || closeThink <= closeThought)) { closeIdx = closeThink; closeLen = 8; }
                else if (closeThought >= 0) { closeIdx = closeThought; closeLen = 10; }

                if (closeIdx < 0)
                {
                    var piece = chunk[cursor..];
                    reasoningSb.Append(piece);
                    onDelta?.Invoke(new MasterAgentStreamDelta(ReasoningDelta: piece));
                    break;
                }

                if (closeIdx > cursor)
                {
                    var inside = chunk[cursor..closeIdx];
                    reasoningSb.Append(inside);
                    onDelta?.Invoke(new MasterAgentStreamDelta(ReasoningDelta: inside));
                }
                inInlineThink = false;
                cursor = closeIdx + closeLen;
            }
        }
    }

    private async Task<string> PostChatAsync(string body, CancellationToken token, int maxAttempts = MaxAttempts)
    {
        var uri = BuildEndpointUri();

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new HomeworkException(BuildTimeoutErrorMessage(uri, ex));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (attempt + 1 < maxAttempts)
                {
                    await Task.Delay(HttpGradingEngine.RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                    continue;
                }
                throw new HomeworkException(BuildNetworkErrorMessage(uri, ex, attempt + 1));
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var errBody = await ReadErrorBodySafeAsync(response, token).ConfigureAwait(false);
                response.Dispose();
                throw new HomeworkException(BuildHttpStatusErrorMessage(response.StatusCode, response.ReasonPhrase, errBody, uri, attempt + 1));
            }

            if (RetryableStatuses.Contains(response.StatusCode) && attempt + 1 < maxAttempts)
            {
                response.Dispose();
                await Task.Delay(HttpGradingEngine.RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var errBody = await ReadErrorBodySafeAsync(response, token).ConfigureAwait(false);
                    throw new HomeworkException(BuildHttpStatusErrorMessage(response.StatusCode, response.ReasonPhrase, errBody, uri, attempt + 1));
                }
                return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }
        }
    }

    private Uri BuildEndpointUri()
    {
        var rawUrl = $"{(_options.BaseUrl ?? string.Empty).Trim().TrimEnd('/')}/chat/completions";
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri;
        }
        throw new HomeworkException(
            $"**接口地址格式无效**\n\n- **原因解释**：当前填写的接口地址无法解析为合法的 `http://` 或 `https://` 地址，请打开「AI 设置」检查 Base URL（例如 `https://api.openai.com/v1`）。\n- **原始报错**：`Invalid BaseUrl: {RedactSecrets(rawUrl)}`");
    }

    private string BuildTimeoutErrorMessage(Uri uri, Exception ex)
    {
        var sec = _client.Timeout == Timeout.InfiniteTimeSpan
            ? 0
            : (int)Math.Round(_client.Timeout.TotalSeconds);
        var waitText = sec > 0 ? $"（已等待 {sec} 秒）" : string.Empty;
        var raw = RedactSecrets($"{ex.GetType().Name}: {ex.Message}");
        return $"**请求模型服务超时{waitText}**\n\n" +
               $"- **原因解释**：目标服务 `{uri.Host}` 长时间未返回数据，常见于模型深度思考耗时较长、网络波动或免费中转排队拥堵；建议稍后重试，或在「AI 设置」切换响应更快的模型。\n" +
               $"- **原始报错**：`{raw}`";
    }

    private string BuildNetworkErrorMessage(Uri uri, Exception ex, int attempts)
    {
        var explanation = ExplainNetworkException(ex, uri);
        var rawChain = CollectExceptionChain(ex);
        return $"**无法连接到模型服务（已尝试 {attempts} 次）**\n\n" +
               $"- **原因解释**：{explanation}\n" +
               $"- **请求目标**：`{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}`（模型：`{_options.Model}`）\n" +
               $"- **原始报错**：`{RedactSecrets(rawChain)}`";
    }

    private string BuildHttpStatusErrorMessage(
        HttpStatusCode status, string? reasonPhrase, string? responseBody, Uri uri, int attempts)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(reasonPhrase) ? status.ToString() : reasonPhrase.Trim();
        var serverDetail = ExtractServerErrorDetail(responseBody);

        var explanation = code switch
        {
            400 => $"请求参数被服务端拒绝（HTTP 400）：可能是当前模型 `{_options.Model}` 不支持函数调用（`tools`）、思考强度（`effort`）或消息格式，请对照下方服务端报错调整模型或设置。",
            401 => "身份认证失败（HTTP 401）：API Key 无效、已过期或填错，请在「AI 设置」重新核对并保存密钥。",
            403 => $"权限不足或额度受限（HTTP 403）：当前 API Key 无权访问模型 `{_options.Model}`、账号额度不足或 IP/地区受限。",
            404 => $"接口路径或模型不存在（HTTP 404）：请检查「AI 设置」中的接口地址是否缺少 `/v1`，或确认模型名 `{_options.Model}` 是否与服务商一致。",
            429 => "触发限流或配额耗尽（HTTP 429）：当前渠道请求频率过高或免费额度已用完，请稍等片刻再试或切换模型。",
            500 or 502 or 503 or 504 => $"远端模型服务异常或网关不可用（HTTP {code}，已自动重试 {attempts} 次）：属于服务商或中转节点临时故障/过载，请稍后重试或切换备用接口。",
            _ => $"模型服务端返回异常状态码（HTTP {code}），请结合下方服务端返回的原始报错排查。",
        };

        var sb = new StringBuilder();
        sb.Append($"**模型服务请求失败（HTTP {code} {reason}）**\n\n");
        sb.Append($"- **原因解释**：{explanation}\n");
        sb.Append($"- **请求目标**：`{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}`（模型：`{_options.Model}`）");
        if (!string.IsNullOrWhiteSpace(serverDetail))
            sb.Append($"\n- **服务端报错**：`{RedactSecrets(serverDetail)}`");
        return sb.ToString();
    }

    private static string ExplainNetworkException(Exception ex, Uri uri)
    {
        var httpErr = ex is HttpRequestException hre ? hre.HttpRequestError : HttpRequestError.Unknown;
        var socketEx = FindInner<SocketException>(ex);
        var authEx = FindInner<AuthenticationException>(ex);

        if (httpErr == HttpRequestError.NameResolutionError ||
            socketEx?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            return $"域名 `{uri.Host}` 无法解析（DNS 解析失败）：请检查接口地址是否拼写错误，或排查本机网络与 DNS/代理设置。";
        }

        if (socketEx?.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return $"目标主机 `{uri.Authority}` 拒绝连接：端口未开放或服务未启动（若为本地模型如 Ollama / LM Studio，请先启动本地服务）。";
        }

        if (httpErr == HttpRequestError.SecureConnectionError || authEx is not null)
        {
            return $"与 `{uri.Host}` 建立 HTTPS 安全连接（TLS/SSL 握手）失败：常见于代理软件拦截证书、系统时间偏差或目标端口不支持 HTTPS。";
        }

        if (httpErr == HttpRequestError.ProxyTunnelError)
        {
            return "本机 HTTP/HTTPS 代理隧道连接失败：请检查系统代理软件是否已启动、代理端口是否有效，或关闭无效的系统代理后重试。";
        }

        if (httpErr == HttpRequestError.ResponseEnded ||
            socketEx?.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown ||
            ex is IOException)
        {
            return $"与 `{uri.Host}` 通信时连接被远端提前中断：常见于免费中转节点过载断流、防火墙重置连接或网关超时；建议稍后重试或更换稳定的 API 渠道。";
        }

        if (socketEx?.SocketErrorCode == SocketError.TimedOut)
        {
            return $"连接 `{uri.Authority}` 握手超时：网络不可达或被防火墙拦截，请检查网络连通性与代理设置。";
        }

        return $"无法建立到 `{uri.Authority}` 的网络连接：请检查本机网络、系统代理与「AI 设置」中的接口地址后重试。";
    }

    private static T? FindInner<T>(Exception? ex) where T : Exception
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is T hit) return hit;
        }
        return null;
    }

    private static string CollectExceptionChain(Exception ex)
    {
        var parts = new List<string>();
        for (var cur = ex; cur is not null && parts.Count < 3; cur = cur.InnerException)
        {
            var msg = (cur.Message ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            var label = cur is SocketException se
                ? $"{cur.GetType().Name}({se.SocketErrorCode}): {msg}"
                : cur is HttpRequestException hre && hre.HttpRequestError != HttpRequestError.Unknown
                    ? $"{cur.GetType().Name}({hre.HttpRequestError}): {msg}"
                    : $"{cur.GetType().Name}: {msg}";
            if (parts.Count == 0 || !parts[^1].Contains(msg, StringComparison.Ordinal))
                parts.Add(label);
        }
        return string.Join(" → ", parts);
    }

    private static async Task<string> ReadErrorBodySafeAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            var raw = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return raw.Length > 4096 ? raw[..4096] : raw;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    internal static string ExtractServerErrorDetail(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return string.Empty;
        var trimmed = rawBody.Trim();

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var errEl))
                {
                    if (errEl.ValueKind == JsonValueKind.String)
                        return ClampOneLine(errEl.GetString() ?? string.Empty);
                    if (errEl.ValueKind == JsonValueKind.Object)
                    {
                        var msg = errEl.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
                        var code = errEl.TryGetProperty("code", out var cEl) ? cEl.ToString() : null;
                        var type = errEl.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                        var combined = string.Join(" | ", new[] { type, code, msg }.Where(s => !string.IsNullOrWhiteSpace(s)));
                        if (!string.IsNullOrWhiteSpace(combined))
                            return ClampOneLine(combined);
                    }
                }
                foreach (var key in new[] { "message", "detail", "msg", "error_msg" })
                {
                    if (root.TryGetProperty(key, out var vEl) && vEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(vEl.GetString()))
                        return ClampOneLine(vEl.GetString()!);
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误页（如 HTML 网关报错）走文本清洗
        }

        var cleaned = HtmlTagPattern.Replace(trimmed, " ");
        return ClampOneLine(cleaned);
    }

    private string RedactSecrets(string text) => RedactSecretsStatic(text, _options.ApiKey);

    private static string RedactSecretsStatic(string text, string? apiKey)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var s = text;
        if (!string.IsNullOrWhiteSpace(apiKey))
            s = s.Replace(apiKey, "***", StringComparison.Ordinal);
        s = BearerTokenPattern.Replace(s, "Bearer ***");
        s = SkTokenPattern.Replace(s, "sk-***");
        return ClampOneLine(s);
    }

    private static string ClampOneLine(string s)
    {
        var collapsed = Regex.Replace(s, @"\s+", " ").Trim();
        return collapsed.Length > 320 ? collapsed[..320] + "…" : collapsed;
    }

    internal static MasterAgentModelTurn ParseResponse(string raw, string? apiKeyToRedact = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new HomeworkException(
                "**模型服务返回空内容**\n\n" +
                "- **原因解释**：服务端虽然返回了 HTTP 200，但响应体为空，常见于中转节点超时截断或上游模型异常。\n" +
                "- **原始报错**：`Empty HTTP 200 response body`");
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out var errEl) &&
                errEl.ValueKind != JsonValueKind.Null)
            {
                var detail = RedactSecretsStatic(ExtractServerErrorDetail(raw), apiKeyToRedact);
                throw new HomeworkException(
                    "**模型服务返回业务错误**\n\n" +
                    "- **原因解释**：服务端返回了错误对象（而非模型回答），常见于模型名无效、额度不足、限流或参数不兼容，请结合下方服务端报错调整设置。\n" +
                    $"- **服务端报错**：`{detail}`");
            }

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                var snippet = RedactSecretsStatic(ExtractServerErrorDetail(raw), apiKeyToRedact);
                throw new HomeworkException(
                    "**模型返回结构不兼容**\n\n" +
                    "- **原因解释**：服务端返回的 JSON 缺少 OpenAI 兼容格式所需的 `choices` 数组，请确认接口地址指向 `/v1`（OpenAI Chat Completions 兼容协议）且所选模型可用。\n" +
                    $"- **响应摘要**：`{snippet}`");
            }

            var message = choices[0].GetProperty("message");
            var reasoningParts = new List<string>();
            CollectReasoningProperty(message, "reasoning_content", reasoningParts);
            CollectReasoningProperty(message, "reasoning", reasoningParts);
            CollectReasoningProperty(message, "thinking", reasoningParts);

            string? text = null;
            if (message.TryGetProperty("content", out var contentEl))
            {
                if (contentEl.ValueKind == JsonValueKind.String)
                {
                    text = contentEl.GetString();
                }
                else if (contentEl.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var part in contentEl.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object) continue;
                        var partType = part.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                            ? typeEl.GetString()?.Trim().ToLowerInvariant()
                            : null;

                        if (partType is "thinking" or "reasoning" or "thought")
                        {
                            CollectReasoningProperty(part, "thinking", reasoningParts);
                            CollectReasoningProperty(part, "reasoning", reasoningParts);
                            CollectReasoningProperty(part, "text", reasoningParts);
                            continue;
                        }

                        if (part.TryGetProperty("text", out var piece) &&
                            piece.ValueKind == JsonValueKind.String)
                        {
                            sb.Append(piece.GetString());
                        }
                    }
                    text = sb.Length > 0 ? sb.ToString() : null;
                }
            }

            if (!string.IsNullOrWhiteSpace(text))
                text = ExtractThinkTags(text, reasoningParts);

            var calls = new List<MasterAgentToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCallsEl) &&
                toolCallsEl.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var callEl in toolCallsEl.EnumerateArray())
                {
                    idx++;
                    if (callEl.ValueKind != JsonValueKind.Object) continue;
                    var callId = callEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(callId))
                        callId = $"call_{idx}_{Guid.NewGuid():N}"[..16];

                    if (!callEl.TryGetProperty("function", out var fnEl) || fnEl.ValueKind != JsonValueKind.Object)
                        continue;

                    var name = fnEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    var argsJson = "{}";
                    if (fnEl.TryGetProperty("arguments", out var argsEl))
                    {
                        argsJson = argsEl.ValueKind == JsonValueKind.String
                            ? (argsEl.GetString() ?? "{}")
                            : argsEl.GetRawText();
                    }

                    calls.Add(new MasterAgentToolCall(callId, name.Trim(), argsJson));
                }
            }

            if (calls.Count == 0 && TryExtractInlineToolCalls(text, out var fallbackCalls, out var cleanedText))
            {
                calls.AddRange(fallbackCalls);
                text = cleanedText;
            }

            var reasoning = reasoningParts.Count > 0
                ? string.Join("\n\n", reasoningParts.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()))
                : null;
            return new MasterAgentModelTurn(text, calls, reasoning);
        }
        catch (JsonException ex)
        {
            throw new HomeworkException(BuildInvalidJsonErrorMessage(raw, ex, apiKeyToRedact));
        }
        catch (KeyNotFoundException ex)
        {
            throw new HomeworkException(BuildMissingMessageFieldErrorMessage(ex, apiKeyToRedact));
        }
    }

    private static string BuildInvalidJsonErrorMessage(string raw, JsonException ex, string? apiKeyToRedact)
    {
        var snippet = RedactSecretsStatic(ExtractServerErrorDetail(raw), apiKeyToRedact);
        var rawErr = RedactSecretsStatic(CollectExceptionChain(ex), apiKeyToRedact);
        return "**模型返回内容无法解析为 JSON**\n\n" +
               "- **原因解释**：接口返回了非 JSON 文本（例如 HTML 网页、反代错误页或登录页），请检查「AI 设置」中的接口地址是否填对、是否缺少 `/v1`。\n" +
               $"- **原始报错**：`{rawErr}`\n" +
               $"- **响应摘要**：`{snippet}`";
    }

    private static string BuildMissingMessageFieldErrorMessage(KeyNotFoundException ex, string? apiKeyToRedact)
    {
        var rawErr = RedactSecretsStatic(CollectExceptionChain(ex), apiKeyToRedact);
        return "**模型返回缺少 `message` 字段**\n\n" +
               "- **原因解释**：服务端返回的 `choices[0]` 中不包含标准 `message` 对象，可能是接口协议与 OpenAI Chat Completions 不兼容。\n" +
               $"- **原始报错**：`{rawErr}`";
    }

    private static void CollectReasoningProperty(JsonElement obj, string propertyName, List<string> target)
    {
        if (!obj.TryGetProperty(propertyName, out var el)) return;
        if (el.ValueKind == JsonValueKind.String)
        {
            var val = el.GetString();
            if (!string.IsNullOrWhiteSpace(val)) target.Add(val.Trim());
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            CollectReasoningProperty(el, "text", target);
            CollectReasoningProperty(el, "content", target);
        }
    }

    private static string? ExtractThinkTags(string raw, List<string> reasoningParts)
    {
        var remaining = new StringBuilder(raw.Length);
        var cursor = 0;

        while (cursor < raw.Length)
        {
            var thinkIdx = raw.IndexOf("<think>", cursor, StringComparison.OrdinalIgnoreCase);
            var thoughtIdx = raw.IndexOf("<thought>", cursor, StringComparison.OrdinalIgnoreCase);

            int openIdx;
            string closeTag;
            int openLen;
            if (thinkIdx >= 0 && (thoughtIdx < 0 || thinkIdx <= thoughtIdx))
            {
                openIdx = thinkIdx;
                openLen = "<think>".Length;
                closeTag = "</think>";
            }
            else if (thoughtIdx >= 0)
            {
                openIdx = thoughtIdx;
                openLen = "<thought>".Length;
                closeTag = "</thought>";
            }
            else
            {
                remaining.Append(raw, cursor, raw.Length - cursor);
                break;
            }

            if (openIdx > cursor)
                remaining.Append(raw, cursor, openIdx - cursor);

            var contentStart = openIdx + openLen;
            var closeIdx = raw.IndexOf(closeTag, contentStart, StringComparison.OrdinalIgnoreCase);
            if (closeIdx < 0)
            {
                var dangling = raw[contentStart..].Trim();
                if (!string.IsNullOrEmpty(dangling))
                    reasoningParts.Add(dangling);
                break;
            }

            var block = raw[contentStart..closeIdx].Trim();
            if (!string.IsNullOrEmpty(block))
                reasoningParts.Add(block);
            cursor = closeIdx + closeTag.Length;
        }

        var result = remaining.ToString().Trim();
        return string.IsNullOrEmpty(result) ? null : result;
    }

    private static bool TryExtractInlineToolCalls(
        string? text,
        out List<MasterAgentToolCall> calls,
        out string? remainingText)
    {
        calls = [];
        remainingText = text;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var start = text.IndexOf("```json", StringComparison.OrdinalIgnoreCase);
        var end = start >= 0 ? text.IndexOf("```", start + 7, StringComparison.Ordinal) : -1;
        string candidate;
        if (start >= 0 && end > start)
        {
            candidate = text[(start + 7)..end].Trim();
        }
        else
        {
            var trimmed = text.Trim();
            if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return false;
            candidate = trimmed;
        }

        try
        {
            using var doc = JsonDocument.Parse(candidate);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("tool_calls", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var idx = 0;
            foreach (var item in arr.EnumerateArray())
            {
                idx++;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var fnEl = item.TryGetProperty("function", out var nestedFn) && nestedFn.ValueKind == JsonValueKind.Object
                    ? nestedFn
                    : item;

                var name = fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var argsJson = "{}";
                if (fnEl.TryGetProperty("arguments", out var aEl))
                {
                    argsJson = aEl.ValueKind == JsonValueKind.String
                        ? (aEl.GetString() ?? "{}")
                        : aEl.GetRawText();
                }

                var callId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString())
                    ? idEl.GetString()!
                    : $"inline_{idx}_{Guid.NewGuid().ToString("N")[..6]}";
                calls.Add(new MasterAgentToolCall(callId, name.Trim(), argsJson));
            }

            if (calls.Count == 0) return false;

            if (start >= 0 && end > start)
            {
                remainingText = (text[..start] + text[(end + 3)..]).Trim();
                if (string.IsNullOrWhiteSpace(remainingText)) remainingText = null;
            }
            else
            {
                remainingText = null;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public void Dispose() => _client.Dispose();
}
