using System.Net;
using System.Text;
using System.Text.Json;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 知微 Agent 模型客户端的契约：请求形状、固定中文报错、超时与凭据不泄漏。
/// 全部走注入的假 handler，不联网；端点与密钥都是合成数据。
/// </summary>
public sealed class AgentModelClientTests
{
    private const string ApiKey = "sk-synthetic-9f3c7a21";
    private const string BaseUrl = "https://model.invalid/v1";
    private const string Model = "synthetic-model";

    private static AgentChatRequest Request(
        string baseUrl = BaseUrl,
        string apiKey = ApiKey,
        string model = Model,
        TimeSpan? timeout = null) => new(
            baseUrl,
            apiKey,
            model,
            [new AgentChatMessage("system", "你是助教。"), new AgentChatMessage("user", "帮我把成绩条按班级拆开")],
            timeout ?? TimeSpan.FromSeconds(30));

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static string ChatBody(string content) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { role = "assistant", content } } },
    });

    private static HttpResponseMessage ChatOk(string content) => Json(HttpStatusCode.OK, ChatBody(content));

    [Fact]
    public async Task MissingConfig_ReturnsFailWithoutSendingAnything()
    {
        foreach (var request in new[]
                 {
                     Request(baseUrl: ""),
                     Request(baseUrl: "   "),
                     Request(apiKey: ""),
                     Request(apiKey: "  "),
                     Request(model: ""),
                     Request(model: "  "),
                 })
        {
            var handler = new FakeModelHandler(ChatOk("好的"));
            var client = new OpenAiCompatibleAgentModelClient(handler);

            var result = await client.CompleteAsync(request);

            Assert.False(result.Success);
            Assert.Null(result.Text);
            Assert.Equal("接口地址、模型名称或密钥为空。", result.Error);
            Assert.Empty(handler.Requests);
        }
    }

    [Fact]
    public async Task RequestShape_PostsToChatCompletionsWithBearerAndPlainMessages()
    {
        var handler = new FakeModelHandler(ChatOk("好的"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        await client.CompleteAsync(Request(baseUrl: BaseUrl + "/"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://model.invalid/v1/chat/completions", request.Uri);
        Assert.Equal($"Bearer {ApiKey}", request.Authorization);
        Assert.Equal("application/json", request.Accept);
        Assert.Equal("application/json", request.ContentType);

        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal(
            new[] { "model", "messages", "stream" },
            root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(Model, root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("你是助教。", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("帮我把成绩条按班级拆开", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task RequestShape_IncludesTemperatureOnlyWhenProvided()
    {
        var handler = new FakeModelHandler(ChatOk("好的"), ChatOk("好的"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        await client.CompleteAsync(Request());
        await client.CompleteAsync(Request() with { Temperature = 0.35 });

        Assert.Equal(2, handler.Requests.Count);
        using (var first = JsonDocument.Parse(handler.Requests[0].Body))
            Assert.False(first.RootElement.TryGetProperty("temperature", out _));

        using (var second = JsonDocument.Parse(handler.Requests[1].Body))
        {
            Assert.Equal(
                new[] { "model", "messages", "stream", "temperature" },
                second.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal(0.35, second.RootElement.GetProperty("temperature").GetDouble(), 2);
        }
    }

    [Fact]
    public async Task BaseUrlAlreadyPointingAtChatCompletions_IsNotAppendedTwice()
    {
        var handler = new FakeModelHandler(ChatOk("好的"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        await client.CompleteAsync(Request(baseUrl: "https://model.invalid/v1/chat/completions"));

        Assert.Equal(
            "https://model.invalid/v1/chat/completions",
            Assert.Single(handler.Requests).Uri);
    }

    [Fact]
    public async Task Success_ParsesChoicesMessageContent()
    {
        var handler = new FakeModelHandler(ChatOk("已按班级拆好"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request());

        Assert.True(result.Success);
        Assert.Equal("已按班级拆好", result.Text);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "接口拒绝了请求，请检查 API Key 是否正确。")]
    [InlineData(HttpStatusCode.Forbidden, "接口拒绝了请求，请检查 API Key 是否正确。")]
    [InlineData(HttpStatusCode.NotFound, "接口地址或模型名称不正确。")]
    [InlineData(HttpStatusCode.TooManyRequests, "模型服务限流，请稍后重试。")]
    [InlineData(HttpStatusCode.InternalServerError, "模型服务返回了错误（HTTP 500）。")]
    public async Task HttpFailures_MapToFixedChineseSentences(HttpStatusCode status, string expected)
    {
        var handler = new FakeModelHandler(Json(status, "{}"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request());

        Assert.False(result.Success);
        Assert.Null(result.Text);
        Assert.Equal(expected, result.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task MalformedJson_ReturnsUnrecognizableSentence()
    {
        var handler = new FakeModelHandler(Json(HttpStatusCode.OK, "{ 这不是 JSON"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request());

        Assert.False(result.Success);
        Assert.Equal("模型返回的内容无法识别。", result.Error);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"choices": []}""")]
    [InlineData("""{"choices": [{"message": {"content": ""}}]}""")]
    [InlineData("""{"choices": [{"message": {"content": "   "}}]}""")]
    [InlineData("""{"choices": [{"message": {"content": null}}]}""")]
    public async Task EmptyContent_ReturnsNoContentSentence(string body)
    {
        var handler = new FakeModelHandler(Json(HttpStatusCode.OK, body));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request());

        Assert.False(result.Success);
        Assert.Null(result.Text);
        Assert.Equal("模型没有返回内容。", result.Error);
    }

    [Fact]
    public async Task ConnectionFailure_ReturnsConnectionSentence()
    {
        var handler = new FakeModelHandler(
            ct => Task.FromException<HttpResponseMessage>(new HttpRequestException("boom")));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request());

        Assert.False(result.Success);
        Assert.Equal("连不上模型服务，请检查接口地址与网络。", result.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Timeout_ReturnsTimeoutSentence()
    {
        var handler = new HangingHandler();
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request(timeout: TimeSpan.FromMilliseconds(200)));

        Assert.False(result.Success);
        Assert.Null(result.Text);
        Assert.Equal("模型响应超时，请稍后重试或调大超时。", result.Error);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesInsteadOfFakingATimeout()
    {
        var handler = new FakeModelHandler(ChatOk("好的"));
        var client = new OpenAiCompatibleAgentModelClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.CompleteAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task EveryErrorPath_NeverMentionsTheApiKeyOrExceptionText()
    {
        var failures = new List<AgentChatResult>
        {
            await new OpenAiCompatibleAgentModelClient(new FakeModelHandler(ChatOk("好的")))
                .CompleteAsync(Request(apiKey: "")),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.Unauthorized, "{}")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.Forbidden, "{}")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.NotFound, "{}")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.TooManyRequests, "{}")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.InternalServerError, "{}")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.OK, "{ 这不是 JSON")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(
                    new FakeModelHandler(Json(HttpStatusCode.OK, "{}")))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(new FakeModelHandler(
                    ct => Task.FromException<HttpResponseMessage>(new HttpRequestException("boom"))))
                .CompleteAsync(Request()),
            await new OpenAiCompatibleAgentModelClient(new HangingHandler())
                .CompleteAsync(Request(timeout: TimeSpan.FromMilliseconds(50))),
        };

        Assert.All(failures, result =>
        {
            Assert.False(result.Success);
            Assert.NotNull(result.Error);
            Assert.DoesNotContain(ApiKey, result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Bearer", result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("boom", result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Exception", result.Error, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task StreamCompleteAsync_AccumulatesReasoningContentAndToolCalls()
    {
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"reasoning_content":"先查"}}]}""",
            "",
            """data: {"choices":[{"delta":{"reasoning_content":"记忆库"}}]}""",
            "",
            """data: {"choices":[{"delta":{"content":"<think>再想一下</think>正在"}}]}""",
            "",
            """data: {"choices":[{"delta":{"content":"处理。"}}]}""",
            "",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"remember","arguments":"{\"content\":"}}]}}]}""",
            "",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"周三开会\"}"}}]}}]}""",
            "",
            "data: [DONE]",
            "");

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        var handler = new FakeModelHandler(response);
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var deltas = new List<AgentStreamDelta>();
        var tools = new[]
        {
            new AgentToolDefinition("remember", "记住内容", """{"type":"object","properties":{"content":{"type":"string"}}}"""),
        };

        var result = await client.StreamCompleteAsync(
            Request() with { Tools = tools },
            d => deltas.Add(d));

        Assert.True(result.Success);
        Assert.Contains("先查记忆库", result.Reasoning);
        Assert.Contains("再想一下", result.Reasoning);
        Assert.Equal("正在处理。", result.Text);
        var call = Assert.Single(result.ToolCalls!);
        Assert.Equal("call_1", call.CallId);
        Assert.Equal("remember", call.Name);
        Assert.Equal("""{"content":"周三开会"}""", call.ArgumentsJson);
        Assert.Contains(deltas, d => d.TextDelta == "正在");
        Assert.Contains(deltas, d => d.TextDelta == "处理。");
    }

    [Fact]
    public async Task StreamCompleteAsync_FallsBackToNonStreamWhenServerRejectsStream()
    {
        var handler = new FakeModelHandler(
            Json(HttpStatusCode.BadRequest, """{"error":"stream is not supported"}"""),
            ChatOk("非流式回退成功"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var chunks = new List<string>();
        var result = await client.StreamCompleteAsync(
            Request(),
            d => { if (!string.IsNullOrEmpty(d.TextDelta)) chunks.Add(d.TextDelta); });

        Assert.True(result.Success);
        Assert.Equal("非流式回退成功", result.Text);
        Assert.Contains("非流式回退成功", chunks);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ReasoningEffortField_SerializedIffReasoningEffortSpecified()
    {
        var handler = new FakeModelHandler(ChatOk("默认请求成功"), ChatOk("高推理请求成功"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var defaultResult = await client.CompleteAsync(Request());
        var effortResult = await client.CompleteAsync(Request() with { ReasoningEffort = "  HIGH  " });

        Assert.True(defaultResult.Success);
        Assert.True(effortResult.Success);
        Assert.Equal(2, handler.Requests.Count);

        using var defaultDoc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.False(defaultDoc.RootElement.TryGetProperty("reasoning_effort", out _));
        Assert.False(defaultDoc.RootElement.TryGetProperty("effort", out _));

        using var effortDoc = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.True(effortDoc.RootElement.TryGetProperty("reasoning_effort", out var effortProp));
        Assert.Equal("HIGH", effortProp.GetString());
        Assert.False(effortDoc.RootElement.TryGetProperty("effort", out _));
    }

    [Fact]
    public async Task ListModelsAsync_GetsModelsEndpointWithBearer_AndParsesDataArray()
    {
        var handler = new FakeModelHandler(Json(HttpStatusCode.OK,
            """{"object":"list","data":[{"id":"cn:deepseek-v4.1-flash","object":"model"},{"id":"cn:glm-5.3-flash"},{"id":"cn:deepseek-v4.1-flash"}]}"""));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.ListModelsAsync(new AgentModelListRequest(BaseUrl, ApiKey, TimeSpan.FromSeconds(20)));

        Assert.True(result.Success);
        Assert.Null(result.Error);
        Assert.Equal(["cn:deepseek-v4.1-flash", "cn:glm-5.3-flash"], result.ModelIds); // 去重且保持顺序
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://model.invalid/v1/models", request.Uri);
        Assert.Equal($"Bearer {ApiKey}", request.Authorization);
        Assert.Equal("application/json", request.Accept);
        Assert.Equal(string.Empty, request.Body);
    }

    [Fact]
    public async Task ListModelsAsync_StripsChatCompletionsSuffix_AndToleratesAlternativeShapes()
    {
        var handler = new FakeModelHandler(
            Json(HttpStatusCode.OK, """["alpha","beta"]"""),
            Json(HttpStatusCode.OK, """{"models":[{"name":"gamma"},{"model":"delta"},{"id":"alpha"}]}"""));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var arrayShape = await client.ListModelsAsync(new AgentModelListRequest(BaseUrl + "/chat/completions", ApiKey, TimeSpan.FromSeconds(20)));
        var modelsShape = await client.ListModelsAsync(new AgentModelListRequest(BaseUrl + "/", ApiKey, TimeSpan.FromSeconds(20)));

        Assert.True(arrayShape.Success);
        Assert.Equal(["alpha", "beta"], arrayShape.ModelIds);
        Assert.True(modelsShape.Success);
        Assert.Equal(["gamma", "delta", "alpha"], modelsShape.ModelIds);
        Assert.Equal("https://model.invalid/v1/models", handler.Requests[0].Uri);
        Assert.Equal("https://model.invalid/v1/models", handler.Requests[1].Uri);
    }

    [Fact]
    public async Task ListModelsAsync_MapsFailuresToFixedChineseMessages_WithoutSendingOnBadConfig()
    {
        var badConfigHandler = new FakeModelHandler(Array.Empty<HttpResponseMessage>());
        var badConfigClient = new OpenAiCompatibleAgentModelClient(badConfigHandler);
        var missing = await badConfigClient.ListModelsAsync(new AgentModelListRequest(BaseUrl, "", TimeSpan.FromSeconds(20)));
        Assert.False(missing.Success);
        Assert.Equal("接口地址或密钥为空。", missing.Error);
        Assert.Empty(badConfigHandler.Requests);

        var insecure = await badConfigClient.ListModelsAsync(new AgentModelListRequest("http://remote.invalid/v1", ApiKey, TimeSpan.FromSeconds(20)));
        Assert.False(insecure.Success);
        Assert.Contains("https://", insecure.Error);
        Assert.Empty(badConfigHandler.Requests);

        var authHandler = new FakeModelHandler(Json(HttpStatusCode.Unauthorized, "{}"));
        var auth = await new OpenAiCompatibleAgentModelClient(authHandler)
            .ListModelsAsync(new AgentModelListRequest(BaseUrl, ApiKey, TimeSpan.FromSeconds(20)));
        Assert.False(auth.Success);
        Assert.Equal("接口拒绝了请求，请检查 API Key 是否正确。", auth.Error);

        var garbageHandler = new FakeModelHandler(Json(HttpStatusCode.OK, "not json"));
        var garbage = await new OpenAiCompatibleAgentModelClient(garbageHandler)
            .ListModelsAsync(new AgentModelListRequest(BaseUrl, ApiKey, TimeSpan.FromSeconds(20)));
        Assert.False(garbage.Success);
        Assert.Equal("模型返回的内容无法识别。", garbage.Error);
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string? Uri,
        string? Authorization,
        string Accept,
        string? ContentType,
        string Body);

    /// <summary>按脚本逐个回应的假 handler；请求形状全部记录下来供断言。</summary>
    private sealed class FakeModelHandler : HttpMessageHandler
    {
        private readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> _steps;

        public FakeModelHandler(params HttpResponseMessage[] responses)
            : this(responses.Select(response =>
                (Func<CancellationToken, Task<HttpResponseMessage>>)(_ => Task.FromResult(response))).ToArray())
        {
        }

        public FakeModelHandler(params Func<CancellationToken, Task<HttpResponseMessage>>[] steps)
        {
            _steps = new Queue<Func<CancellationToken, Task<HttpResponseMessage>>>(steps);
        }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri?.ToString(),
                request.Headers.Authorization?.ToString(),
                string.Join(", ", request.Headers.Accept.Select(v => v.ToString())),
                request.Content?.Headers.ContentType?.MediaType,
                body));

            if (_steps.Count == 0)
                throw new InvalidOperationException("假 handler 的脚本已耗尽。");

            return await _steps.Dequeue()(cancellationToken).ConfigureAwait(false);
        }
    }

    [Fact]
    public void EndpointPolicy_RejectsNonHttpsRemote_UserInfo_Fragment_AndAllowsLoopbackHttp()
    {
        Assert.False(AgentEndpointPolicy.TryValidateBaseUrl("http://evil.invalid/v1", out _, out _));
        Assert.False(AgentEndpointPolicy.TryValidateBaseUrl("https://user:pass@model.invalid/v1", out _, out _));
        Assert.False(AgentEndpointPolicy.TryValidateBaseUrl("https://model.invalid/v1#frag", out _, out _));
        Assert.False(AgentEndpointPolicy.TryValidateBaseUrl("file:///C:/secret.txt", out _, out _));

        Assert.True(AgentEndpointPolicy.TryValidateBaseUrl("https://model.invalid/v1", out _, out _));
        Assert.True(AgentEndpointPolicy.TryValidateBaseUrl("http://localhost:11434/v1", out _, out _));
        Assert.True(AgentEndpointPolicy.TryValidateBaseUrl("http://127.0.0.1:8080/v1", out _, out _));
        Assert.True(AgentEndpointPolicy.TryValidateBaseUrl("http://[::1]:8080/v1", out _, out _));
    }

    [Fact]
    public async Task CompleteAsync_RejectsInsecureRemoteHttp_BeforeMakingRequest()
    {
        var handler = new FakeModelHandler(ChatOk("不该到达"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request(baseUrl: "http://remote.invalid/v1"));

        Assert.False(result.Success);
        Assert.Contains("https://", result.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CompleteAsync_AllowsLoopbackHttp()
    {
        var handler = new FakeModelHandler(ChatOk("本地模型响应"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var result = await client.CompleteAsync(Request(baseUrl: "http://localhost:11434/v1"));

        Assert.True(result.Success);
        Assert.Equal("本地模型响应", result.Text);
        Assert.Equal("http://localhost:11434/v1/chat/completions", Assert.Single(handler.Requests).Uri);
    }

    [Fact]
    public async Task MaxOutputTokens_SerializedIffPositiveSpecified()
    {
        var handler = new FakeModelHandler(ChatOk("默认"), ChatOk("限长"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        await client.CompleteAsync(Request());
        await client.CompleteAsync(Request() with { MaxOutputTokens = 2048 });

        Assert.Equal(2, handler.Requests.Count);
        using (var first = JsonDocument.Parse(handler.Requests[0].Body))
            Assert.False(first.RootElement.TryGetProperty("max_tokens", out _));

        using (var second = JsonDocument.Parse(handler.Requests[1].Body))
        {
            Assert.True(second.RootElement.TryGetProperty("max_tokens", out var maxProp));
            Assert.Equal(2048, maxProp.GetInt32());
        }
    }

    [Fact]
    public async Task StreamCompleteAsync_MergesMixedIndexedUnindexedToolCalls_WithoutRepeatingName()
    {
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"add_task","arguments":"{\"titles\":[\"甲\""}}]}}]}""",
            "",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"add_task","arguments":"]}"}}]}}]}""",
            "",
            """data: {"choices":[{"delta":{"tool_calls":[{"id":"call_2","function":{"name":"remember","arguments":"{\"content\":\"周三调课\"}"}}]}}]}""",
            "",
            "data: [DONE]",
            "");

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        var client = new OpenAiCompatibleAgentModelClient(new FakeModelHandler(response));

        var result = await client.StreamCompleteAsync(Request());

        Assert.True(result.Success);
        Assert.NotNull(result.ToolCalls);
        Assert.Equal(2, result.ToolCalls!.Count);
        Assert.Equal("call_1", result.ToolCalls[0].CallId);
        Assert.Equal("add_task", result.ToolCalls[0].Name);
        Assert.Equal("""{"titles":["甲"]}""", result.ToolCalls[0].ArgumentsJson);
        Assert.Equal("call_2", result.ToolCalls[1].CallId);
        Assert.Equal("remember", result.ToolCalls[1].Name);
        Assert.Equal("""{"content":"周三调课"}""", result.ToolCalls[1].ArgumentsJson);
    }

    [Fact]
    public async Task StreamCompleteAsync_ParsesCrossChunkThinkTags_SameAsNonStream()
    {
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"content":"<thi"}}]}""",
            "",
            """data: {"choices":[{"delta":{"content":"nk>内部"}}]}""",
            "",
            """data: {"choices":[{"delta":{"content":"推理</th"}}]}""",
            "",
            """data: {"choices":[{"delta":{"content":"ink>最终回复"}}]}""",
            "",
            "data: [DONE]",
            "");

        var streamResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        var client = new OpenAiCompatibleAgentModelClient(new FakeModelHandler(
            streamResponse,
            ChatOk("<think>内部推理</think>最终回复")));

        var deltas = new List<AgentStreamDelta>();
        var streamed = await client.StreamCompleteAsync(Request(), d => deltas.Add(d));
        var nonStreamed = await client.CompleteAsync(Request());

        Assert.True(streamed.Success);
        Assert.True(nonStreamed.Success);
        Assert.Equal("内部推理", streamed.Reasoning);
        Assert.Equal("最终回复", streamed.Text);
        Assert.Equal(streamed.Reasoning, nonStreamed.Reasoning);
        Assert.Equal(streamed.Text, nonStreamed.Text);
        Assert.DoesNotContain(deltas, d => !string.IsNullOrEmpty(d.TextDelta) && d.TextDelta.Contains("<thi", StringComparison.Ordinal));
        Assert.Contains(deltas, d => d.TextDelta == "最终回复");
    }

    [Fact]
    public async Task StreamCompleteAsync_CombinesMultiLineDataAndInlineJsonEvents_WithUsageAndFinishReason()
    {
        var sse = string.Join("\n",
            "data: {\"choices\":[",
            "data: {\"delta\":{\"content\":\"第一段\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"第二段\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":8}}",
            "",
            "data: [DONE]",
            "");

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        var client = new OpenAiCompatibleAgentModelClient(new FakeModelHandler(response));

        var result = await client.StreamCompleteAsync(Request());

        Assert.True(result.Success);
        Assert.Equal("第一段第二段", result.Text);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(12, result.PromptTokens);
        Assert.Equal(8, result.CompletionTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamCompleteAsync_DoesNotFallbackToNonStream_AfterPartialStreamDeltasArrived(bool throwHttpException)
    {
        var firstResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new PartialThenThrowStreamContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"已收到半截\"}}]}\n\n",
                throwHttpException),
        };
        var handler = new FakeModelHandler(firstResponse, ChatOk("不该触发的非流式回退"));
        var client = new OpenAiCompatibleAgentModelClient(handler);

        var deltas = new List<AgentStreamDelta>();
        var result = await client.StreamCompleteAsync(Request(), d => deltas.Add(d));

        Assert.False(result.Success);
        Assert.Contains(deltas, d => d.TextDelta == "已收到半截");
        Assert.Single(handler.Requests);
    }

    private sealed class PartialThenThrowStreamContent : HttpContent
    {
        private readonly byte[] _chunkBytes;
        private readonly bool _throwHttpException;

        public PartialThenThrowStreamContent(string initialChunk, bool throwHttpException)
        {
            _chunkBytes = Encoding.UTF8.GetBytes(initialChunk);
            _throwHttpException = throwHttpException;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            => new ThrowAfterFirstChunkStream(_chunkBytes, _throwHttpException);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new ThrowAfterFirstChunkStream(_chunkBytes, _throwHttpException));

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(_chunkBytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowAfterFirstChunkStream(byte[] chunkBytes, bool throwHttpException) : Stream
    {
        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                var n = Math.Min(count, chunkBytes.Length);
                Array.Copy(chunkBytes, 0, buffer, offset, n);
                return n;
            }
            throw throwHttpException
                ? new HttpRequestException("mid-stream disconnect")
                : new IOException("connection reset mid-stream");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                var n = Math.Min(buffer.Length, chunkBytes.Length);
                chunkBytes.AsSpan(0, n).CopyTo(buffer.Span);
                return ValueTask.FromResult(n);
            }
            throw throwHttpException
                ? new HttpRequestException("mid-stream disconnect")
                : new IOException("connection reset mid-stream");
        }
    }

    /// <summary>一直挂住直到被取消，用来触发请求级超时。</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        public int Count;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
