using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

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

        var body = payload.ToJsonString(WireOptions);
        var raw = await PostChatAsync(body, token).ConfigureAwait(false);
        return ParseResponse(raw);
    }

    private async Task<string> PostChatAsync(string body, CancellationToken token)
    {
        var url = $"{_options.BaseUrl.TrimEnd('/')}/chat/completions";

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url));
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
            catch (OperationCanceledException)
            {
                throw new HomeworkException("总控 Agent 服务请求超时，请稍后重试。");
            }
            catch (HttpRequestException)
            {
                if (attempt + 1 < MaxAttempts)
                {
                    await Task.Delay(HttpGradingEngine.RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                    continue;
                }
                throw new HomeworkException("无法连接总控 Agent 服务，请检查网络与接口地址后重试。");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                response.Dispose();
                throw new HomeworkException("总控 Agent 服务拒绝：请检查 API key 或额度。");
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
                    throw new HomeworkException(
                        $"总控 Agent 服务请求失败（HTTP {(int)response.StatusCode}），请稍后重试。");
                return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }
        }
    }

    internal static MasterAgentModelTurn ParseResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new HomeworkException("总控 Agent 服务未返回任何内容。");

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new HomeworkException("总控 Agent 返回结构异常，请检查模型兼容性。");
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
        catch (JsonException)
        {
            throw new HomeworkException("总控 Agent 返回内容无法解析为 JSON。");
        }
        catch (KeyNotFoundException)
        {
            throw new HomeworkException("总控 Agent 返回缺少 message 字段。");
        }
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
