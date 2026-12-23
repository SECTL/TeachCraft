using System.Net;
using System.Text;
using System.Text.Json;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// OpenAI 兼容批改引擎的契约：请求形状、重试 / 鉴权 / 超时、不可解析回落与凭据不泄漏。
/// 全部走注入的假 handler，不联网、不落盘、不写真实账号状态。
/// </summary>
public sealed class HttpGradingEngineTests
{
    private const string ApiKey = "sk-test-only-not-a-real-key-0123456789";
    private const string BaseUrl = "https://example.invalid/v1/";
    private static readonly NormalizedRect Rect = new(0.1d, 0.2d, 0.3d, 0.4d);

    private static GradingQuestion Question => new("15.2", "求 x", Rect, "x=3", 5d);

    private static GradingEngineOptions Options(int timeoutSeconds = 30) =>
        new(BaseUrl, "vision-test", ApiKey, 1600, timeoutSeconds, 0.2d);

    private static HttpGradingEngine Create(
        HttpMessageHandler handler, int timeoutSeconds = 30) =>
        new(Options(timeoutSeconds), handler, TimeSpan.Zero);

    private static string ChatResponse(string content) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { content } },
            },
        });

    private static HttpResponseMessage Ok(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(ChatResponse(content), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code)
    {
        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
    };

    private const string FencedJson = """
        ```json
        {"student_answer":"x=3","correct_answer":"x=3","model_solved_answer":"x=3",
         "verdict":"correct","confidence":0.95,"reason":"作答正确","needs_manual_review":false}
        ```
        """;

    [Fact]
    public async Task Happy_FencedJson_ParsesVerdictAnswersRectAndScore()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(FencedJson));
        using var engine = Create(handler);

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Equal("x=3", result.StudentAnswer);
        Assert.Equal("x=3", result.CorrectAnswer);
        Assert.Equal("x=3", result.ModelSolvedAnswer);
        Assert.Equal(Rect, result.Rect);
        Assert.Equal(5d, result.Score);
        Assert.False(result.NeedsManualReview);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Request_Shape_UrlAuthAndMultimodalBody()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(FencedJson));
        using var engine = Create(handler);

        await engine.GradeAsync(
            crop, Question, GradingAnswerSource.AiSolved, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://example.invalid/v1/chat/completions", request.Uri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Authorization);

        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal("vision-test", root.GetProperty("model").GetString());
        Assert.Equal(0.2d, root.GetProperty("temperature").GetDouble());

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Contains("needs_manual_review", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());

        var parts = messages[1].GetProperty("content");
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        Assert.Equal(
            GradingPrompt.BuildUser(Question, GradingAnswerSource.AiSolved),
            parts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        var url = parts[1].GetProperty("image_url").GetProperty("url").GetString();
        Assert.NotNull(url);
        Assert.StartsWith("data:image/jpeg;base64,", url!);

        var jpeg = Convert.FromBase64String(url!["data:image/jpeg;base64,".Length..]);
        Assert.True(jpeg.Length > 4);
        Assert.Equal((byte)0xFF, jpeg[0]);
        Assert.Equal((byte)0xD8, jpeg[1]);
        Assert.Equal((byte)0xFF, jpeg[2]);
    }

    // --------------------- effort 与 token 预算（todo 42） ---------------------

    [Fact]
    public async Task Effort_SingleGrade_NeverSendsTokenLimitKeys()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(FencedJson));
        using var engine = Create(handler);

        await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(
            body.RootElement.TryGetProperty("max_tokens", out _),
            "单题请求不得携带 max_tokens：输出预算由服务端配置。");
        Assert.False(
            body.RootElement.TryGetProperty("max_completion_tokens", out _),
            "单题请求不得携带 max_completion_tokens。");
    }

    [Fact]
    public async Task Effort_SingleGrade_Set_SendsEffortKey()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(FencedJson));
        using var engine = new HttpGradingEngine(
            Options() with { Effort = "high" }, handler, TimeSpan.Zero);

        await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal("high", body.RootElement.GetProperty("effort").GetString());
    }

    [Fact]
    public async Task Effort_SingleGrade_Empty_OmitsEffortKey()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(FencedJson));
        using var engine = Create(handler);

        await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(
            body.RootElement.TryGetProperty("effort", out _),
            "effort 留空时不得出现 effort 键（也不能是 null）。");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Retry_TransientStatus_ThenSuccess(HttpStatusCode transient)
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Status(transient), Ok(FencedJson));
        using var engine = Create(handler);

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Retry_Two429Then200_ExactlyThreeRequestsAndSuccess()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(
            Status(HttpStatusCode.TooManyRequests),
            Status(HttpStatusCode.TooManyRequests),
            Ok(FencedJson));
        using var engine = Create(handler);

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Retry_TransientExhausted_ThrowsChineseHomeworkException()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(
            Status(HttpStatusCode.ServiceUnavailable),
            Status(HttpStatusCode.ServiceUnavailable),
            Status(HttpStatusCode.ServiceUnavailable));
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Contains("批改服务", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AuthFailure_NoRetry_ThrowsRejection(HttpStatusCode code)
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Status(code));
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Equal("批改服务拒绝：请检查 API key 或额度", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task OtherHttpFailure_NoRetry_ThrowsChineseHomeworkException()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Status(HttpStatusCode.BadRequest));
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Contains("批改服务", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Unreadable_ProseResponse_ReasonContainsUnparseable()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok("我看不清"));
        using var engine = Create(handler);

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Contains("未返回可解析", result.Reason);
        Assert.True(result.NeedsManualReview);
        Assert.Equal(Rect, result.Rect);
        Assert.Equal(5d, result.Score);
    }

    [Fact]
    public async Task Unreadable_MalformedJson_NoExceptionAndCopiesRectScore()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok("{这不是 JSON"));
        using var engine = Create(handler);

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Equal(Rect, result.Rect);
        Assert.Equal(5d, result.Score);
    }

    [Fact]
    public async Task Unreadable_MissingChoices_NoException()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
        using var engine = Create(handler);

        var result = await engine.GradeAsync(
            crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);
        Assert.Contains("未返回可解析", result.Reason);
    }

    [Fact]
    public async Task SecretLeak_AuthAndNetworkFailures_NeverExposeApiKey()
    {
        using var crop = new SKBitmap(16, 12);
        var authHandler = new ScriptedHandler(Status(HttpStatusCode.Forbidden));
        using var authEngine = Create(authHandler);
        var authEx = await Assert.ThrowsAsync<HomeworkException>(
            () => authEngine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        var networkHandler = new ScriptedHandler(
            Throw(new HttpRequestException("boom")),
            Throw(new HttpRequestException("boom")),
            Throw(new HttpRequestException("boom")));
        using var networkEngine = Create(networkHandler);
        var networkEx = await Assert.ThrowsAsync<HomeworkException>(
            () => networkEngine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        foreach (var ex in new Exception[] { authEx, networkEx })
        {
            Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(ApiKey, ex.ToString(), StringComparison.Ordinal);
        }
        Assert.DoesNotContain(ApiKey, Options().ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_HonorsTimeoutSeconds_ThrowsChineseHomeworkException()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new HangingHandler();
        using var engine = Create(handler, timeoutSeconds: 1);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Contains("超时", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task CanceledToken_ThrowsBeforeSending()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(FencedJson));
        using var engine = Create(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, cts.Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void RetryDelay_IsExponential()
    {
        var oneSecond = TimeSpan.FromSeconds(1);

        Assert.Equal(oneSecond, HttpGradingEngine.RetryDelay(0, oneSecond));
        Assert.Equal(TimeSpan.FromSeconds(2), HttpGradingEngine.RetryDelay(1, oneSecond));
        Assert.Equal(TimeSpan.FromSeconds(4), HttpGradingEngine.RetryDelay(2, oneSecond));
    }

    // ----------------------------- AI 匹配读取器 -----------------------------

    private const string RosterJson =
        """{"name":"苏晚晴","student_number":"07","confidence":0.9,"ambiguous":false,"reason":null}""";

    private const string RosterFencedJson =
        """
        ```json
        {"name":"苏晚晴","student_number":"07","confidence":0.9,"ambiguous":false,"reason":null}
        ```
        """;

    [Fact]
    public async Task ReadAsync_HappyJson_ParsesReadingAndSendsPromptAndCropOnly()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(RosterJson));
        using var engine = Create(handler);

        var reading = await engine.ReadAsync(crop, CancellationToken.None);

        Assert.Equal("苏晚晴", reading.Name);
        Assert.Equal("07", reading.StudentNumber);
        Assert.Equal(0.9, reading.Confidence);
        Assert.False(reading.Ambiguous);
        Assert.Null(reading.Reason);
        Assert.Equal("vision-test", reading.Model);
        Assert.NotEqual(default, reading.ReadAt);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://example.invalid/v1/chat/completions", request.Uri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Authorization);

        using var body = JsonDocument.Parse(request.Body);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal(RosterMatchPrompt.System, messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        var parts = messages[1].GetProperty("content");
        Assert.Equal(RosterMatchPrompt.BuildUser(), parts[0].GetProperty("text").GetString());
        var url = parts[1].GetProperty("image_url").GetProperty("url").GetString();
        Assert.NotNull(url);
        Assert.StartsWith("data:image/jpeg;base64,", url!);
    }

    [Fact]
    public async Task ReadAsync_FencedJson_Parses()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(RosterFencedJson));
        using var engine = Create(handler);

        var reading = await engine.ReadAsync(crop, CancellationToken.None);

        Assert.Equal("苏晚晴", reading.Name);
        Assert.Equal("07", reading.StudentNumber);
    }

    [Fact]
    public async Task ReadAsync_AndReadClassAsync_ParseClassName_AndSendClassPrompt()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(
            Ok("""{"class_name":"九(1)班","name":"苏晚晴","student_number":"07","confidence":0.9,"ambiguous":false,"reason":null}"""),
            Ok("""{"class_name":"九(2)班","name":null,"student_number":null,"confidence":0.95,"ambiguous":false,"reason":"重读确认2班"}"""));
        using var engine = Create(handler);

        var first = await engine.ReadAsync(crop, CancellationToken.None);
        var second = await engine.ReadClassAsync(crop, first.ClassName, CancellationToken.None);

        Assert.Equal("九(1)班", first.ClassName);
        Assert.Equal("九(2)班", second.ClassName);
        Assert.Equal(2, handler.Requests.Count);
        using var secondBody = JsonDocument.Parse(handler.Requests[1].Body);
        var messages = secondBody.RootElement.GetProperty("messages");
        Assert.Equal(RosterMatchPrompt.ClassSystem, messages[0].GetProperty("content").GetString());
        Assert.Equal(RosterMatchPrompt.BuildClassUser("九(1)班"), messages[1].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ReadAsync_Two429Then200_ExactlyThreeRequestsAndParsed()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(
            Status(HttpStatusCode.TooManyRequests),
            Status(HttpStatusCode.TooManyRequests),
            Ok(RosterJson));
        using var engine = Create(handler);

        var reading = await engine.ReadAsync(crop, CancellationToken.None);

        Assert.Equal("苏晚晴", reading.Name);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ReadAsync_AuthFailure_NoRetry_ThrowsRejectionWithoutKey(HttpStatusCode code)
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Status(code));
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.ReadAsync(crop, CancellationToken.None));

        Assert.Equal("AI 匹配服务拒绝：请检查 API key 或额度", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReadAsync_TransientExhausted_ThrowsChineseHomeworkExceptionWithoutKey()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(
            Status(HttpStatusCode.ServiceUnavailable),
            Status(HttpStatusCode.ServiceUnavailable),
            Status(HttpStatusCode.ServiceUnavailable));
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.ReadAsync(crop, CancellationToken.None));

        Assert.Contains("AI 匹配服务", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ReadAsync_UnparseableContent_EmptyReadingWithoutThrow()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok("我看不清"));
        using var engine = Create(handler);

        var reading = await engine.ReadAsync(crop, CancellationToken.None);

        Assert.Null(reading.Name);
        Assert.Null(reading.StudentNumber);
        Assert.Null(reading.Confidence);
        Assert.False(reading.Ambiguous);
        Assert.Null(reading.Reason);
        Assert.Equal("vision-test", reading.Model);
    }

    [Fact]
    public async Task ReadAsync_ContentMissingFields_EmptyReadingWithoutThrow()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok("{}"));
        using var engine = Create(handler);

        var reading = await engine.ReadAsync(crop, CancellationToken.None);

        Assert.Null(reading.Name);
        Assert.Null(reading.StudentNumber);
        Assert.Null(reading.Confidence);
        Assert.False(reading.Ambiguous);
        Assert.Null(reading.Reason);
        Assert.Equal("vision-test", reading.Model);
    }

    [Fact]
    public async Task Effort_RosterRead_NeverSendsTokenLimitKeys()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(RosterJson));
        using var engine = Create(handler);

        await engine.ReadAsync(crop, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(
            body.RootElement.TryGetProperty("max_tokens", out _),
            "AI 匹配请求不得携带 max_tokens：输出预算由服务端配置。");
        Assert.False(
            body.RootElement.TryGetProperty("max_completion_tokens", out _),
            "AI 匹配请求不得携带 max_completion_tokens。");
    }

    [Fact]
    public async Task Effort_RosterRead_Set_SendsEffortKey()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(RosterJson));
        using var engine = new HttpGradingEngine(
            Options() with { Effort = "high" }, handler, TimeSpan.Zero);

        await engine.ReadAsync(crop, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal("high", body.RootElement.GetProperty("effort").GetString());
    }

    [Fact]
    public async Task Effort_RosterRead_Empty_OmitsEffortKey()
    {
        using var crop = new SKBitmap(16, 12);
        var handler = new ScriptedHandler(Ok(RosterJson));
        using var engine = Create(handler);

        await engine.ReadAsync(crop, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(
            body.RootElement.TryGetProperty("effort", out _),
            "effort 留空时不得出现 effort 键（也不能是 null）。");
    }

    [Fact]
    public void Effort_OptionsToString_ContainsEffort()
    {
        var text = (Options() with { Effort = "high" }).ToString();

        Assert.Contains("Effort=high", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_DetailedMessageIncludesDiagnosticContextWithoutLeakingApiKey()
    {
        using var crop = new SKBitmap(24, 18);
        var handler = new HangingHandler();
        var options = Options() with { TimeoutSeconds = 1 };
        using var engine = new HttpGradingEngine(options, handler, retryBaseDelay: TimeSpan.FromMilliseconds(1));

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Contains("超时", ex.Message);
        Assert.Contains("上限 1s", ex.Message);
        Assert.Contains("模型 vision-test", ex.Message);
        Assert.Contains("接口 example.invalid", ex.Message);
        Assert.Contains("单题 15.2 裁图", ex.Message);
        Assert.Contains("请求体", ex.Message);
        Assert.Contains("总控 Agent", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task HttpFailure_ExtractsGatewayErrorMessageAndRedactsApiKey()
    {
        using var crop = new SKBitmap(16, 12);
        var badBody = $"{{\"error\":{{\"message\":\"upstream gateway overloaded for key {ApiKey}\"}}}}";
        var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(badBody, Encoding.UTF8, "application/json"),
        };
        var handler = new ScriptedHandler(response);
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeAsync(crop, Question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Contains("HTTP 400", ex.Message);
        Assert.Contains("upstream gateway overloaded", ex.Message);
        Assert.Contains("模型 vision-test", ex.Message);
        Assert.Contains("接口 example.invalid", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
    }

    private sealed record RecordedRequest(
        HttpMethod Method, string? Uri, string? Authorization, string Body);

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _steps;

        public ScriptedHandler(params Func<HttpResponseMessage>[] steps)
        {
            _steps = new Queue<Func<HttpResponseMessage>>(steps);
        }

        public ScriptedHandler(params HttpResponseMessage[] responses)
            : this(responses.Select(r => (Func<HttpResponseMessage>)(() => r)).ToArray())
        {
        }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add(new RecordedRequest(
                request.Method, request.RequestUri?.ToString(),
                request.Headers.Authorization?.ToString(), body));

            if (_steps.Count == 0)
                throw new InvalidOperationException("假 handler 的脚本已耗尽。");
            return _steps.Dequeue()();
        }
    }

    private static Func<HttpResponseMessage> Throw(Exception exception) => () => throw exception;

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
