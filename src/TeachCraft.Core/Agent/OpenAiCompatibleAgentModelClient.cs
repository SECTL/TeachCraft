using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TeachCraft.Core.Updating;

namespace TeachCraft.Core.Agent;

/// <summary>
/// OpenAI 兼容的补全与 SSE 流式客户端：POST {BaseUrl}/chat/completions，支持工具调用与流式推理/正文分片。
/// HttpClient 只在构造时建一次、绝不逐请求重建，默认禁止自动跟随重定向；
/// 每次请求先经端点安全策略校验并用联锁 CTS 按设置秒数计时；
/// 所有失败都是固定的一句中文——绝不拼异常原文、响应体或密钥。
/// </summary>
public sealed class OpenAiCompatibleAgentModelClient : IAgentModelClient
{
    private const string EmptyConfigError = "接口地址、模型名称或密钥为空。";
    private const string ModelListEmptyConfigError = "接口地址或密钥为空。";
    private const string ConnectionError = "连不上模型服务，请检查接口地址与网络。";
    private const string StreamInterruptedError = "模型流式输出中断，请稍后重试。";
    private const string TimeoutError = "模型响应超时，请稍后重试或调大超时。";
    private const string AuthRejectedError = "接口拒绝了请求，请检查 API Key 是否正确。";
    private const string NotFoundError = "接口地址或模型名称不正确。";
    private const string RateLimitedError = "模型服务限流，请稍后重试。";
    private const string UnrecognizableError = "模型返回的内容无法识别。";
    private const string NoContentError = "模型没有返回内容。";
    private const string ResponseTooLargeError = "模型返回内容过长，已停止读取。";

    private const int MaxErrorBodyChars = 64 * 1024;
    private const int MaxResponseChars = 4 * 1024 * 1024;
    private const int MaxModelListCount = 2000;

    private readonly HttpClient _http;

    public OpenAiCompatibleAgentModelClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? SharedHandlers.NoRedirect, disposeHandler: false)
        {
            // HttpClient 级别的统一超时关掉：每次请求按设置里的秒数用联锁 CTS 逐次计时。
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public Task<AgentChatResult> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default)
        => ExecuteAsync(request, stream: false, onDelta: null, cancellationToken);

    public Task<AgentChatResult> StreamCompleteAsync(
        AgentChatRequest request,
        Action<AgentStreamDelta>? onDelta = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(request, stream: true, onDelta, cancellationToken);

    /// <summary>
    /// 获取接口可用的模型列表：GET {BaseUrl}/models，带 Bearer 密钥，不发送任何对话内容。
    /// 只在老师于设置页显式点击「获取模型列表」时调用；同样先经端点安全策略校验、禁重定向、按超时秒数计时。
    /// </summary>
    public async Task<AgentModelListResult> ListModelsAsync(
        AgentModelListRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.BaseUrl) || string.IsNullOrWhiteSpace(request.ApiKey))
            return AgentModelListResult.Fail(ModelListEmptyConfigError);

        if (!AgentEndpointPolicy.TryValidateBaseUrl(request.BaseUrl, out _, out var endpointError))
            return AgentModelListResult.Fail(endpointError!);

        cancellationToken.ThrowIfCancellationRequested();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(request.Timeout);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, BuildModelsUrl(request.BaseUrl));
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey.Trim());
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return AgentModelListResult.Fail(MapHttpError((int)response.StatusCode));

            var (body, tooLarge) = await ReadLimitedStringAsync(response.Content, MaxResponseChars, timeoutCts.Token).ConfigureAwait(false);
            if (tooLarge)
                return AgentModelListResult.Fail(ResponseTooLargeError);

            return ParseModelListResponse(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AgentModelListResult.Fail(TimeoutError);
        }
        catch (HttpRequestException)
        {
            return AgentModelListResult.Fail(ConnectionError);
        }
        catch (IOException)
        {
            return AgentModelListResult.Fail(ConnectionError);
        }
    }

    private async Task<AgentChatResult> ExecuteAsync(
        AgentChatRequest request,
        bool stream,
        Action<AgentStreamDelta>? onDelta,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.BaseUrl)
            || string.IsNullOrWhiteSpace(request.ApiKey)
            || string.IsNullOrWhiteSpace(request.Model))
        {
            return AgentChatResult.Fail(EmptyConfigError);
        }

        if (!AgentEndpointPolicy.TryValidateBaseUrl(request.BaseUrl, out _, out var endpointError))
            return AgentChatResult.Fail(endpointError!);

        ArgumentNullException.ThrowIfNull(request.Messages);
        cancellationToken.ThrowIfCancellationRequested();

        var payload = BuildPayloadJson(request, stream);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(request.Timeout);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, BuildUrl(request.BaseUrl))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(stream ? "text/event-stream" : "application/json"));
        if (stream)
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var streamProgress = new StreamProgressTracker(onDelta);

        try
        {
            var completionOption = stream
                ? HttpCompletionOption.ResponseHeadersRead
                : HttpCompletionOption.ResponseContentRead;
            using var response = await _http.SendAsync(httpRequest, completionOption, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                if (stream && code is 400 or 422 or 501)
                {
                    var (errBody, _) = await ReadLimitedStringAsync(response.Content, MaxErrorBodyChars, timeoutCts.Token).ConfigureAwait(false);
                    if (errBody.Contains("stream", StringComparison.OrdinalIgnoreCase))
                    {
                        var fallback = await ExecuteAsync(request, stream: false, onDelta: null, cancellationToken).ConfigureAwait(false);
                        EmitFallbackDeltas(fallback, onDelta);
                        return fallback;
                    }
                }

                return AgentChatResult.Fail(MapHttpError(code));
            }

            if (stream)
            {
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    await using var netStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(netStream, Encoding.UTF8);
                    return await ReadSseStreamAsync(reader, streamProgress, MaxResponseChars, timeoutCts.Token).ConfigureAwait(false);
                }

                var (rawBody, rawTooLarge) = await ReadLimitedStringAsync(response.Content, MaxResponseChars, timeoutCts.Token).ConfigureAwait(false);
                if (rawTooLarge)
                    return AgentChatResult.Fail(ResponseTooLargeError);

                if (LooksLikeSse(rawBody))
                {
                    using var sr = new StringReader(rawBody);
                    return await ReadSseStreamAsync(sr, streamProgress, MaxResponseChars, timeoutCts.Token).ConfigureAwait(false);
                }

                var parsedNonStream = ParseCompletionResponse(rawBody);
                EmitFallbackDeltas(parsedNonStream, onDelta);
                return parsedNonStream;
            }

            var (body, tooLarge) = await ReadLimitedStringAsync(response.Content, MaxResponseChars, timeoutCts.Token).ConfigureAwait(false);
            if (tooLarge)
                return AgentChatResult.Fail(ResponseTooLargeError);

            return ParseCompletionResponse(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 老师自己取消的不算模型失败，按取消原样抛回。
            throw;
        }
        catch (OperationCanceledException)
        {
            return AgentChatResult.Fail(TimeoutError);
        }
        catch (HttpRequestException)
        {
            if (stream && !streamProgress.HasReceivedAnyData)
            {
                // 部分网关或中间件在未吐出任何事件前主动切断 SSE 长连接，可静默降级一次非流式；若已吐出分片则中止以免重复。
                try
                {
                    var fallback = await ExecuteAsync(request, stream: false, onDelta: null, cancellationToken).ConfigureAwait(false);
                    EmitFallbackDeltas(fallback, onDelta);
                    return fallback;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return AgentChatResult.Fail(ConnectionError);
                }
            }

            return AgentChatResult.Fail(streamProgress.HasReceivedAnyData ? StreamInterruptedError : ConnectionError);
        }
        catch (IOException)
        {
            return AgentChatResult.Fail(streamProgress.HasReceivedAnyData ? StreamInterruptedError : ConnectionError);
        }
    }

    private static async Task<(string Content, bool ExceededLimit)> ReadLimitedStringAsync(
        HttpContent content,
        int maxChars,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sb = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                return (sb.ToString(), false);

            var remaining = maxChars - sb.Length;
            if (read > remaining)
            {
                sb.Append(buffer, 0, remaining);
                return (sb.ToString(), true);
            }

            sb.Append(buffer, 0, read);
        }
    }

    private static string MapHttpError(int code) => code switch
    {
        401 or 403 => AuthRejectedError,
        404 => NotFoundError,
        429 => RateLimitedError,
        _ => $"模型服务返回了错误（HTTP {code}）。",
    };

    private static void EmitFallbackDeltas(AgentChatResult result, Action<AgentStreamDelta>? onDelta)
    {
        if (onDelta is null || !result.Success) return;
        if (!string.IsNullOrEmpty(result.Reasoning))
            onDelta(new AgentStreamDelta(ReasoningDelta: result.Reasoning));
        if (!string.IsNullOrEmpty(result.Text))
            onDelta(new AgentStreamDelta(TextDelta: result.Text));
    }

    private static string BuildPayloadJson(AgentChatRequest request, bool stream)
    {
        var hasExtendedMessages = request.Messages.Any(m =>
            (m.ToolCalls is { Count: > 0 })
            || !string.IsNullOrWhiteSpace(m.ToolCallId)
            || !string.IsNullOrWhiteSpace(m.Name)
            || !string.IsNullOrWhiteSpace(m.ReasoningContent));
        var hasTools = request.Tools is { Count: > 0 };
        var hasEffort = !string.IsNullOrWhiteSpace(request.ReasoningEffort);
        var hasMaxTokens = request.MaxOutputTokens is > 0;

        // 无工具与扩展字段时走精简匿名对象，保持原有严格的 { model, messages, stream[, temperature] } 字段顺序。
        if (!hasExtendedMessages && !hasTools && !hasEffort && !hasMaxTokens)
        {
            var messagesPayload = request.Messages.Select(m => new { role = m.Role, content = m.Content });
            return request.Temperature is { } temperature
                ? JsonSerializer.Serialize(new
                {
                    model = request.Model,
                    messages = messagesPayload,
                    stream,
                    temperature = Math.Clamp(temperature, 0.0, 2.0),
                })
                : JsonSerializer.Serialize(new
                {
                    model = request.Model,
                    messages = messagesPayload,
                    stream,
                });
        }

        var wireMessages = new JsonArray();
        foreach (var msg in request.Messages)
        {
            var obj = new JsonObject
            {
                ["role"] = msg.Role,
                ["content"] = msg.Content ?? string.Empty,
            };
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
            ["model"] = request.Model,
            ["messages"] = wireMessages,
            ["stream"] = stream,
        };
        if (request.Temperature is { } temp)
            payload["temperature"] = Math.Clamp(temp, 0.0, 2.0);

        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
            payload["reasoning_effort"] = request.ReasoningEffort.Trim();

        if (request.MaxOutputTokens is { } maxTokens and > 0)
            payload["max_tokens"] = maxTokens;

        if (request.Tools is { Count: > 0 } tools)
        {
            var wireTools = new JsonArray();
            foreach (var tool in tools)
            {
                JsonNode? schemaNode;
                try
                {
                    schemaNode = JsonNode.Parse(tool.ParametersSchemaJson);
                }
                catch (JsonException)
                {
                    schemaNode = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                }

                wireTools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = schemaNode,
                    },
                });
            }
            payload["tools"] = wireTools;
            payload["tool_choice"] = "auto";
        }

        return payload.ToJsonString();
    }

    private static AgentChatResult ParseCompletionResponse(string body)
    {
        if (!AgentModelResponseJson.TryParse(body, out var text, out var toolCalls, out var reasoning, out var finishReason, out var promptTokens, out var completionTokens))
            return AgentChatResult.Fail(UnrecognizableError);

        if (toolCalls.Count > 0)
            return AgentChatResult.Ok(text, toolCalls, reasoning, finishReason, promptTokens, completionTokens);

        if (string.IsNullOrWhiteSpace(text))
            return AgentChatResult.Fail(NoContentError);

        return AgentChatResult.Ok(text, null, reasoning, finishReason, promptTokens, completionTokens);
    }

    private static bool LooksLikeSse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.AsSpan().TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<AgentChatResult> ReadSseStreamAsync(
        TextReader reader,
        StreamProgressTracker progress,
        int maxChars,
        CancellationToken token)
    {
        var textSb = new StringBuilder();
        var reasoningSb = new StringBuilder();
        var toolAccum = new SortedDictionary<int, ToolCallAccumulator>();
        var thinkParser = new InlineThinkStreamParser();
        var eventDataSb = new StringBuilder();
        var totalChars = 0;
        string? finishReason = null;
        int? promptTokens = null;
        int? completionTokens = null;

        bool TryConsumeEvent(string jsonPayload, bool tolerateIncompleteJson, out AgentChatResult? failure)
        {
            failure = null;
            var trimmed = jsonPayload.Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, "[DONE]", StringComparison.Ordinal))
                return true;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return true;
                if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind != JsonValueKind.Null)
                {
                    failure = AgentChatResult.Fail("模型流式输出中途返回错误，请稍后重试。");
                    return true;
                }

                if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
                {
                    if (usageEl.TryGetProperty("prompt_tokens", out var ptEl) && ptEl.TryGetInt32(out var pt))
                        promptTokens = pt;
                    if (usageEl.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt32(out var ct))
                        completionTokens = ct;
                }

                if (!root.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    return true;
                }

                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                {
                    var fr = frEl.GetString();
                    if (!string.IsNullOrWhiteSpace(fr))
                        finishReason = fr;
                }

                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                {
                    if (!choice.TryGetProperty("message", out delta) || delta.ValueKind != JsonValueKind.Object)
                        return true;
                }

                var rPiece = ExtractDeltaText(delta, "reasoning_content")
                    ?? ExtractDeltaText(delta, "reasoning")
                    ?? ExtractDeltaText(delta, "thinking");
                if (!string.IsNullOrEmpty(rPiece))
                {
                    reasoningSb.Append(rPiece);
                    progress.Emit(new AgentStreamDelta(ReasoningDelta: rPiece));
                }

                var cPiece = ExtractDeltaText(delta, "content");
                if (!string.IsNullOrEmpty(cPiece))
                    thinkParser.Push(cPiece, reasoningSb, textSb, progress.Emit);

                if (delta.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                {
                    progress.MarkActivity();
                    MergeToolCalls(tcArr, toolAccum);
                }

                return true;
            }
            catch (JsonException)
            {
                return !tolerateIncompleteJson;
            }
        }

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null) break;

            totalChars += line.Length + 1;
            if (totalChars > maxChars)
                return AgentChatResult.Fail(ResponseTooLargeError);

            if (line.Length == 0)
            {
                if (eventDataSb.Length > 0)
                {
                    var payload = eventDataSb.ToString();
                    eventDataSb.Clear();
                    TryConsumeEvent(payload, tolerateIncompleteJson: false, out var failure);
                    if (failure is not null) return failure;
                }
                continue;
            }

            if (line.StartsWith(':')) continue;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;

            var slice = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
            if (string.Equals(slice.Trim(), "[DONE]", StringComparison.Ordinal))
            {
                if (eventDataSb.Length > 0)
                {
                    var pending = eventDataSb.ToString();
                    eventDataSb.Clear();
                    TryConsumeEvent(pending, tolerateIncompleteJson: false, out var failure);
                    if (failure is not null) return failure;
                }
                break;
            }

            if (eventDataSb.Length > 0)
                eventDataSb.Append('\n');
            eventDataSb.Append(slice);

            if (TryConsumeEvent(eventDataSb.ToString(), tolerateIncompleteJson: true, out var inlineFailure))
            {
                eventDataSb.Clear();
                if (inlineFailure is not null) return inlineFailure;
            }
        }

        if (eventDataSb.Length > 0)
        {
            TryConsumeEvent(eventDataSb.ToString(), tolerateIncompleteJson: false, out var tailFailure);
            if (tailFailure is not null) return tailFailure;
        }

        thinkParser.Flush(reasoningSb, textSb, progress.Emit);

        var calls = new List<AgentToolCall>(toolAccum.Count);
        var order = 0;
        foreach (var (_, entry) in toolAccum)
        {
            order++;
            var name = entry.Name.ToString().Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var callId = string.IsNullOrWhiteSpace(entry.Id)
                ? $"call_{order}_{Guid.NewGuid():N}"[..16]
                : entry.Id.Trim();
            var args = entry.Args.Length > 0 ? entry.Args.ToString() : "{}";
            calls.Add(new AgentToolCall(callId, name, args));
        }

        var finalText = textSb.Length > 0 ? textSb.ToString() : null;
        var finalReasoning = reasoningSb.Length > 0 ? reasoningSb.ToString().Trim() : null;

        if (calls.Count > 0)
            return AgentChatResult.Ok(finalText?.Trim(), calls, finalReasoning, finishReason, promptTokens, completionTokens);

        if (string.IsNullOrWhiteSpace(finalText))
            return AgentChatResult.Fail(NoContentError);

        return AgentChatResult.Ok(finalText, null, finalReasoning, finishReason, promptTokens, completionTokens);
    }

    private static void MergeToolCalls(JsonElement tcArr, SortedDictionary<int, ToolCallAccumulator> toolAccum)
    {
        var arrCount = tcArr.GetArrayLength();
        foreach (var tc in tcArr.EnumerateArray())
        {
            if (tc.ValueKind != JsonValueKind.Object) continue;

            var chunkId = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()?.Trim()
                : null;
            string? chunkName = null;
            string? chunkArgs = null;
            if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
            {
                if (fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    chunkName = nEl.GetString();
                if (fnEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                    chunkArgs = aEl.GetString();
            }

            int idx;
            if (tc.TryGetProperty("index", out var idxEl)
                && idxEl.ValueKind == JsonValueKind.Number
                && idxEl.TryGetInt32(out var iv)
                && iv >= 0)
            {
                idx = iv;
            }
            else if (!string.IsNullOrWhiteSpace(chunkId) && TryFindById(toolAccum, chunkId, out var idKey))
            {
                idx = idKey;
            }
            else if (arrCount == 1
                && toolAccum.Count == 1
                && string.IsNullOrWhiteSpace(chunkId)
                && string.IsNullOrWhiteSpace(chunkName))
            {
                idx = toolAccum.Keys.First();
            }
            else
            {
                idx = 0;
                while (toolAccum.ContainsKey(idx))
                    idx++;
            }

            if (!toolAccum.TryGetValue(idx, out var entry))
            {
                entry = new ToolCallAccumulator();
                toolAccum[idx] = entry;
            }

            if (!string.IsNullOrWhiteSpace(chunkId))
                entry.Id = chunkId;

            if (!string.IsNullOrEmpty(chunkName))
            {
                // 部分 OpenAI 中转在每个参数分片都会重复下发完整 function.name；相同名称绝不重复拼接。
                var currentName = entry.Name.ToString();
                if (!string.Equals(currentName, chunkName, StringComparison.Ordinal))
                    entry.Name.Append(chunkName);
            }

            if (!string.IsNullOrEmpty(chunkArgs))
                entry.Args.Append(chunkArgs);
        }
    }

    private static bool TryFindById(SortedDictionary<int, ToolCallAccumulator> toolAccum, string id, out int key)
    {
        foreach (var (k, acc) in toolAccum)
        {
            if (string.Equals(acc.Id, id, StringComparison.Ordinal))
            {
                key = k;
                return true;
            }
        }
        key = -1;
        return false;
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
                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("text", out var tEl)
                    && tEl.ValueKind == JsonValueKind.String)
                {
                    sb.Append(tEl.GetString());
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        return null;
    }

    /// <summary>去掉首尾空白与结尾斜杠；已经指向 /chat/completions 的地址不再追加第二次。</summary>
    private static string BuildUrl(string baseUrl)
    {
        var root = baseUrl.Trim().TrimEnd('/');
        return root.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? root
            : root + "/chat/completions";
    }

    /// <summary>模型列表地址：接口根地址 + /models；若地址指向 /chat/completions，先剥掉它再拼 /models。</summary>
    private static string BuildModelsUrl(string baseUrl)
    {
        var root = baseUrl.Trim().TrimEnd('/');
        const string chatSuffix = "/chat/completions";
        if (root.EndsWith(chatSuffix, StringComparison.OrdinalIgnoreCase))
            root = root[..^chatSuffix.Length];
        return root.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
            ? root
            : root + "/models";
    }

    /// <summary>
    /// 解析 GET /models 的响应：标准形状是 {"data":[{"id":"..."}]}；
    /// 也兼容顶层数组、{"models":[...]}、条目为字符串或带 name / model 字段的写法。保持返回顺序并去重。
    /// </summary>
    private static AgentModelListResult ParseModelListResponse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array)
            {
                array = root;
            }
            else if (root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                array = data;
            }
            else if (root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                array = models;
            }
            else
            {
                return AgentModelListResult.Fail(UnrecognizableError);
            }

            var ids = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in array.EnumerateArray())
            {
                string? id = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String => idEl.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String => nameEl.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String => modelEl.GetString(),
                    _ => null,
                };
                id = id?.Trim();
                if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                ids.Add(id);
                if (ids.Count >= MaxModelListCount) break;
            }

            return AgentModelListResult.Ok(ids);
        }
        catch (JsonException)
        {
            return AgentModelListResult.Fail(UnrecognizableError);
        }
    }

    private sealed class StreamProgressTracker
    {
        private readonly Action<AgentStreamDelta>? _inner;

        public StreamProgressTracker(Action<AgentStreamDelta>? inner) => _inner = inner;

        public bool HasReceivedAnyData { get; private set; }

        public void MarkActivity() => HasReceivedAnyData = true;

        public void Emit(AgentStreamDelta delta)
        {
            HasReceivedAnyData = true;
            _inner?.Invoke(delta);
        }
    }

    private sealed class ToolCallAccumulator
    {
        public string? Id { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Args { get; } = new();
    }
}

/// <summary>
/// 跨 chunk 边界的有状态 &lt;think&gt;/&lt;thought&gt; 分流器：SSE 流与非流式响应共用同一套语义。
/// </summary>
internal sealed class InlineThinkStreamParser
{
    private static readonly string[] OpenTags = ["<think>", "<thought>"];
    private static readonly string[] CloseTags = ["</think>", "</thought>"];

    private string _pending = string.Empty;
    private bool _inThink;

    public void Push(
        string chunk,
        StringBuilder reasoningSb,
        StringBuilder textSb,
        Action<AgentStreamDelta>? onDelta)
    {
        if (string.IsNullOrEmpty(chunk)) return;

        var data = _pending.Length == 0 ? chunk : _pending + chunk;
        _pending = string.Empty;

        var cursor = 0;
        while (cursor < data.Length)
        {
            if (!_inThink)
            {
                var (openIdx, openLen) = FindEarliest(data, cursor, OpenTags);
                if (openIdx < 0)
                {
                    var hold = TrailingTagPrefixLength(data, cursor, OpenTags);
                    var emitEnd = data.Length - hold;
                    if (emitEnd > cursor)
                    {
                        var piece = data[cursor..emitEnd];
                        textSb.Append(piece);
                        onDelta?.Invoke(new AgentStreamDelta(TextDelta: piece));
                    }
                    if (hold > 0)
                        _pending = data[emitEnd..];
                    break;
                }

                if (openIdx > cursor)
                {
                    var before = data[cursor..openIdx];
                    textSb.Append(before);
                    onDelta?.Invoke(new AgentStreamDelta(TextDelta: before));
                }

                _inThink = true;
                cursor = openIdx + openLen;
            }
            else
            {
                var (closeIdx, closeLen) = FindEarliest(data, cursor, CloseTags);
                if (closeIdx < 0)
                {
                    var hold = TrailingTagPrefixLength(data, cursor, CloseTags);
                    var emitEnd = data.Length - hold;
                    if (emitEnd > cursor)
                    {
                        var piece = data[cursor..emitEnd];
                        reasoningSb.Append(piece);
                        onDelta?.Invoke(new AgentStreamDelta(ReasoningDelta: piece));
                    }
                    if (hold > 0)
                        _pending = data[emitEnd..];
                    break;
                }

                if (closeIdx > cursor)
                {
                    var inside = data[cursor..closeIdx];
                    reasoningSb.Append(inside);
                    onDelta?.Invoke(new AgentStreamDelta(ReasoningDelta: inside));
                }

                _inThink = false;
                cursor = closeIdx + closeLen;
            }
        }
    }

    public void Flush(
        StringBuilder reasoningSb,
        StringBuilder textSb,
        Action<AgentStreamDelta>? onDelta)
    {
        if (_pending.Length == 0) return;

        var rest = _pending;
        _pending = string.Empty;
        if (_inThink)
        {
            reasoningSb.Append(rest);
            onDelta?.Invoke(new AgentStreamDelta(ReasoningDelta: rest));
        }
        else
        {
            textSb.Append(rest);
            onDelta?.Invoke(new AgentStreamDelta(TextDelta: rest));
        }
    }

    private static (int Index, int Length) FindEarliest(string text, int startIndex, string[] candidates)
    {
        var bestIdx = -1;
        var bestLen = 0;
        foreach (var tag in candidates)
        {
            var idx = text.IndexOf(tag, startIndex, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (bestIdx < 0 || idx < bestIdx))
            {
                bestIdx = idx;
                bestLen = tag.Length;
            }
        }
        return (bestIdx, bestLen);
    }

    private static int TrailingTagPrefixLength(string text, int startIndex, string[] candidates)
    {
        var available = text.Length - startIndex;
        if (available <= 0) return 0;

        var maxLen = 0;
        foreach (var tag in candidates)
            maxLen = Math.Max(maxLen, tag.Length - 1);

        var checkMax = Math.Min(available, maxLen);
        var span = text.AsSpan();
        for (var len = checkMax; len >= 1; len--)
        {
            var tail = span[(text.Length - len)..];
            foreach (var tag in candidates)
            {
                if (len < tag.Length && tail.Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
                    return len;
            }
        }
        return 0;
    }
}

/// <summary>
/// 解析 choices[0].message（支持正文、tool_calls 与 reasoning_content / think 标签）。
/// 整段 JSON 都读不出来返回 false；结构认识但缺内容且无工具调用则返回 content=null。
/// </summary>
internal static class AgentModelResponseJson
{
    public static bool TryParse(
        string body,
        out string? content,
        out IReadOnlyList<AgentToolCall> toolCalls,
        out string? reasoning)
        => TryParse(body, out content, out toolCalls, out reasoning, out _, out _, out _);

    public static bool TryParse(
        string body,
        out string? content,
        out IReadOnlyList<AgentToolCall> toolCalls,
        out string? reasoning,
        out string? finishReason,
        out int? promptTokens,
        out int? completionTokens)
    {
        content = null;
        toolCalls = Array.Empty<AgentToolCall>();
        reasoning = null;
        finishReason = null;
        promptTokens = null;
        completionTokens = null;
        if (string.IsNullOrWhiteSpace(body)) return false;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return true;

            if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                if (usageEl.TryGetProperty("prompt_tokens", out var ptEl) && ptEl.TryGetInt32(out var pt))
                    promptTokens = pt;
                if (usageEl.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt32(out var ct))
                    completionTokens = ct;
            }

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return true;
            }

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object)
                return true;

            if (first.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                finishReason = frEl.GetString();

            if (!first.TryGetProperty("message", out var message)
                || message.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            string? explicitReasoning = null;
            if (message.TryGetProperty("reasoning_content", out var rcEl) && rcEl.ValueKind == JsonValueKind.String)
                explicitReasoning = rcEl.GetString();
            else if (message.TryGetProperty("reasoning", out var rEl) && rEl.ValueKind == JsonValueKind.String)
                explicitReasoning = rEl.GetString();
            else if (message.TryGetProperty("thinking", out var thEl) && thEl.ValueKind == JsonValueKind.String)
                explicitReasoning = thEl.GetString();

            string? rawContent = null;
            if (message.TryGetProperty("content", out var value) && value.ValueKind == JsonValueKind.String)
                rawContent = value.GetString();

            if (!string.IsNullOrEmpty(rawContent))
            {
                var thinkParser = new InlineThinkStreamParser();
                var inlineReasoningSb = new StringBuilder();
                var cleanTextSb = new StringBuilder();
                thinkParser.Push(rawContent, inlineReasoningSb, cleanTextSb, onDelta: null);
                thinkParser.Flush(inlineReasoningSb, cleanTextSb, onDelta: null);

                content = cleanTextSb.ToString();
                var inlineReasoning = inlineReasoningSb.Length > 0 ? inlineReasoningSb.ToString().Trim() : null;
                reasoning = MergeReasoning(explicitReasoning, inlineReasoning);
            }
            else
            {
                reasoning = string.IsNullOrWhiteSpace(explicitReasoning) ? null : explicitReasoning;
            }

            if (message.TryGetProperty("tool_calls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array)
            {
                var calls = new List<AgentToolCall>();
                var order = 0;
                foreach (var tc in tcEl.EnumerateArray())
                {
                    if (tc.ValueKind != JsonValueKind.Object) continue;
                    order++;
                    var id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    if (!tc.TryGetProperty("function", out var fnEl) || fnEl.ValueKind != JsonValueKind.Object)
                        continue;
                    var name = fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                        ? nEl.GetString()?.Trim()
                        : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var args = fnEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String
                        ? aEl.GetString()
                        : "{}";
                    calls.Add(new AgentToolCall(
                        string.IsNullOrWhiteSpace(id) ? $"call_{order}_{Guid.NewGuid():N}"[..16] : id.Trim(),
                        name!,
                        string.IsNullOrWhiteSpace(args) ? "{}" : args!));
                }
                toolCalls = calls;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? MergeReasoning(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first)) return string.IsNullOrWhiteSpace(second) ? null : second;
        if (string.IsNullOrWhiteSpace(second)) return first;
        return $"{first.Trim()}\n\n{second.Trim()}";
    }
}
