using System.Net;
using System.Text;
using System.Text.Json;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 批量批改的契约：一次请求携带每项一个裁图、按 (page, question_id) 回填结果、
/// 缺失项 Unreadable、重复与未知元素忽略、重试 / 401 / 密钥规则与单题一致；
/// 接口默认实现逐项调用 GradeAsync，Noop 与假引擎无需改动即可继续工作。
/// 全部走注入的假 handler 与假引擎，不联网、不落盘。
/// </summary>
public sealed class GradingBatchEngineTests
{
    private const string ApiKey = "sk-test-only-not-a-real-key-9876543210";
    private const string BaseUrl = "https://example.invalid/v1/";
    private static readonly NormalizedRect RectA = new(0.1d, 0.2d, 0.3d, 0.4d);
    private static readonly NormalizedRect RectB = new(0.5d, 0.6d, 0.1d, 0.2d);

    private static GradingQuestion QuestionA => new("15.2", "求 x", RectA, "x=3", 5d);
    private static GradingQuestion QuestionB => new("16", "求 y", RectB, null, 3d);

    private static GradingEngineOptions Options(int timeoutSeconds = 30) =>
        new(BaseUrl, "vision-test", ApiKey, 1600, timeoutSeconds, 0.2d);

    private static HttpGradingEngine Create(HttpMessageHandler handler, int timeoutSeconds = 30) =>
        new(Options(timeoutSeconds), handler, TimeSpan.Zero);

    private static HttpResponseMessage Ok(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(ChatResponse(content), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code)
    {
        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
    };

    private static string ChatResponse(string content) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { content } },
            },
        });

    private static string Element(int page, string questionId, string verdict, string? studentAnswer = null) =>
        $"{{\"page\":{page},\"question_id\":\"{questionId}\","
        + $"\"student_answer\":{(studentAnswer is null ? "null" : $"\"{studentAnswer}\"")},"
        + "\"correct_answer\":\"x=3\",\"model_solved_answer\":\"x=3\","
        + $"\"verdict\":\"{verdict}\",\"confidence\":0.9,\"reason\":\"按标准答案判定\","
        + "\"needs_manual_review\":false,\"review_reason\":null}";

    private static string Envelope(params string[] elements) =>
        "{\"results\":[" + string.Join(",", elements) + "]}";

    private static string Fenced(string json) => $"```json\n{json}\n```";

    /// <summary>造一批动态题目：页号从 0 起，题号 1..count，答案与分值各不相同。</summary>
    private static List<GradingBatchItem> MakeItems(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new GradingBatchItem(
                Guid.NewGuid(), i,
                new GradingQuestion($"{i + 1}", $"题 {i + 1}",
                    new NormalizedRect(0.01d * i, 0.1d, 0.2d, 0.2d), $"答案{i}", i + 1d),
                new SKBitmap(16, 12)))
            .ToList();

    [Fact]
    public async Task GradeBatch_MultiResults_MappedByPageAndQuestionId_WithRectAndScore()
    {
        using var cropA = new SKBitmap(16, 12);
        using var cropB = new SKBitmap(16, 12);
        var itemA = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, cropA);
        var itemB = new GradingBatchItem(Guid.NewGuid(), 1, QuestionB, cropB);
        var handler = new ScriptedHandler(Ok(Fenced(Envelope(
            Element(0, "15.2", "correct", "x=3"),
            Element(1, "16", "incorrect", "y=4")))));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [itemA, itemB], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(itemA.PageId, results[0].PageId);
        Assert.Equal("15.2", results[0].QuestionId);
        Assert.Equal(GradingVerdict.Correct, results[0].Result.Verdict);
        Assert.Equal("x=3", results[0].Result.StudentAnswer);
        Assert.Equal(RectA, results[0].Result.Rect);
        Assert.Equal(5d, results[0].Result.Score);
        Assert.False(results[0].Result.NeedsManualReview);

        Assert.Equal(itemB.PageId, results[1].PageId);
        Assert.Equal("16", results[1].QuestionId);
        Assert.Equal(GradingVerdict.Incorrect, results[1].Result.Verdict);
        Assert.Equal("y=4", results[1].Result.StudentAnswer);
        Assert.Equal(RectB, results[1].Result.Rect);
        Assert.Equal(3d, results[1].Result.Score);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GradeBatch_RequestShape_TextListsItemsThenOneImagePerCropInOrder()
    {
        using var cropA = new SKBitmap(16, 12);
        using var cropB = new SKBitmap(16, 12);
        var itemA = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, cropA);
        var itemB = new GradingBatchItem(Guid.NewGuid(), 1, QuestionB, cropB);
        var handler = new ScriptedHandler(Ok("{\"results\":[]}"));
        using var engine = Create(handler);

        await engine.GradeBatchAsync(
            [itemA, itemB], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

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
        Assert.Equal(GradingBatchPrompt.System, messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());

        var parts = messages[1].GetProperty("content");
        Assert.Equal(3, parts.GetArrayLength());
        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        var text = parts[0].GetProperty("text").GetString();
        Assert.NotNull(text);
        // 每一项的题号与答案都要列进文本；QuestionB 没有答案，必须明说让模型自行解题。
        Assert.Contains("15.2", text, StringComparison.Ordinal);
        Assert.Contains("16", text, StringComparison.Ordinal);
        Assert.Contains("x=3", text, StringComparison.Ordinal);
        Assert.Contains("（未提供，请自行解题）", text, StringComparison.Ordinal);

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("image_url", parts[i + 1].GetProperty("type").GetString());
            var url = parts[i + 1].GetProperty("image_url").GetProperty("url").GetString();
            Assert.NotNull(url);
            Assert.StartsWith("data:image/jpeg;base64,", url!);
            var jpeg = Convert.FromBase64String(url!["data:image/jpeg;base64,".Length..]);
            Assert.Equal((byte)0xFF, jpeg[0]);
            Assert.Equal((byte)0xD8, jpeg[1]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(12)]
    public async Task Effort_Batch_NeverSendsTokenLimitKeys_AtAnyBatchSize(int count)
    {
        var items = MakeItems(count);
        var handler = new ScriptedHandler(Ok("{\"results\":[]}"));
        using var engine = Create(handler);

        await engine.GradeBatchAsync(
            items, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(
            body.RootElement.TryGetProperty("max_tokens", out _),
            "批量请求不得携带 max_tokens：输出预算由服务端配置。");
        Assert.False(
            body.RootElement.TryGetProperty("max_completion_tokens", out _),
            "批量请求不得携带 max_completion_tokens。");
    }

    [Fact]
    public async Task Effort_Batch_Set_SendsEffortKey()
    {
        var items = MakeItems(2);
        var handler = new ScriptedHandler(Ok("{\"results\":[]}"));
        using var engine = new HttpGradingEngine(
            Options() with { Effort = "high" }, handler, TimeSpan.Zero);

        await engine.GradeBatchAsync(
            items, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal("high", body.RootElement.GetProperty("effort").GetString());
    }

    [Fact]
    public async Task Effort_Batch_Empty_OmitsEffortKey()
    {
        var items = MakeItems(2);
        var handler = new ScriptedHandler(Ok("{\"results\":[]}"));
        using var engine = Create(handler);

        await engine.GradeBatchAsync(
            items, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(
            body.RootElement.TryGetProperty("effort", out _),
            "effort 留空时不得出现 effort 键（也不能是 null）。");
    }

    [Fact]
    public async Task GradeBatch_MissingResult_ThatItemUnreadableOthersFine()
    {
        using var cropA = new SKBitmap(16, 12);
        using var cropB = new SKBitmap(16, 12);
        var itemA = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, cropA);
        var itemB = new GradingBatchItem(Guid.NewGuid(), 1, QuestionB, cropB);
        var handler = new ScriptedHandler(Ok(Envelope(Element(0, "15.2", "correct", "x=3"))));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [itemA, itemB], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(GradingVerdict.Correct, results[0].Result.Verdict);
        Assert.Equal(GradingVerdict.Unreadable, results[1].Result.Verdict);
        Assert.Contains("模型未返回该题结果", results[1].Result.Reason, StringComparison.Ordinal);
        Assert.True(results[1].Result.NeedsManualReview);
        Assert.Equal(RectB, results[1].Result.Rect);
        Assert.Equal(3d, results[1].Result.Score);
    }

    [Fact]
    public async Task GradeBatch_SameQuestionIdOnTwoPages_MappedByPageNotIdAlone()
    {
        using var cropA = new SKBitmap(16, 12);
        using var cropB = new SKBitmap(16, 12);
        // 整份试卷合一个请求时，两页会有同号题；路由键必须是 (page, question_id) 的组合。
        var itemA = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, cropA);
        var itemB = new GradingBatchItem(Guid.NewGuid(), 1, QuestionA, cropB);
        var handler = new ScriptedHandler(Ok(Envelope(
            Element(0, "15.2", "correct", "x=3"),
            Element(1, "15.2", "incorrect", "y=4"))));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [itemA, itemB], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(itemA.PageId, results[0].PageId);
        Assert.Equal(GradingVerdict.Correct, results[0].Result.Verdict);
        Assert.Equal(itemB.PageId, results[1].PageId);
        Assert.Equal(GradingVerdict.Incorrect, results[1].Result.Verdict);
        Assert.Equal(RectA, results[1].Result.Rect);
    }

    [Fact]
    public async Task GradeBatch_BareArrayResponse_AlsoAccepted()
    {
        using var crop = new SKBitmap(16, 12);
        var item = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, crop);
        var handler = new ScriptedHandler(Ok($"[{Element(0, "15.2", "correct", "x=3")}]"));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [item], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        var single = Assert.Single(results);
        Assert.Equal(GradingVerdict.Correct, single.Result.Verdict);
        Assert.Equal(RectA, single.Result.Rect);
        Assert.Equal(5d, single.Result.Score);
    }

    [Fact]
    public async Task GradeBatch_DuplicateAndUnknownElements_FirstWinsOthersIgnored()
    {
        using var crop = new SKBitmap(16, 12);
        var item = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, crop);
        // 第 1 条命中且有未知键 → 采纳；第 2 条重复 (page, question_id) → 忽略；
        // 第 3 条是未知项、第 4 条缺 question_id → 一律忽略。
        var handler = new ScriptedHandler(Ok(Envelope(
            Element(0, "15.2", "correct", "first-answer")[..^1] + ",\"unknown_key\":123}",
            Element(0, "15.2", "incorrect", "duplicate"),
            Element(9, "zz", "blank"),
            "{\"page\":0}")));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [item], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        var single = Assert.Single(results);
        Assert.Equal(GradingVerdict.Correct, single.Result.Verdict);
        Assert.Equal("first-answer", single.Result.StudentAnswer);
    }

    [Fact]
    public async Task GradeBatch_Two429Then200_ExactlyThreeRequestsAndParsed()
    {
        using var crop = new SKBitmap(16, 12);
        var item = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, crop);
        var handler = new ScriptedHandler(
            Status(HttpStatusCode.TooManyRequests),
            Status(HttpStatusCode.TooManyRequests),
            Ok(Envelope(Element(0, "15.2", "correct", "x=3"))));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [item], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        var single = Assert.Single(results);
        Assert.Equal(GradingVerdict.Correct, single.Result.Verdict);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task GradeBatch_Auth401_NoRetry_ThrowsRejectionWithoutKey()
    {
        using var crop = new SKBitmap(16, 12);
        var item = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, crop);
        var handler = new ScriptedHandler(
            Status(HttpStatusCode.Unauthorized),
            Ok(Envelope(Element(0, "15.2", "correct", "x=3"))));
        using var engine = Create(handler);

        var ex = await Assert.ThrowsAsync<HomeworkException>(
            () => engine.GradeBatchAsync([item], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None));

        Assert.Equal("批改服务拒绝：请检查 API key 或额度", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("我看不清")]
    [InlineData("{}")]
    public async Task GradeBatch_UnparseableContent_AllItemsUnreadable(string content)
    {
        using var cropA = new SKBitmap(16, 12);
        using var cropB = new SKBitmap(16, 12);
        var itemA = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, cropA);
        var itemB = new GradingBatchItem(Guid.NewGuid(), 1, QuestionB, cropB);
        var handler = new ScriptedHandler(Ok(content));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [itemA, itemB], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(2, results.Count);
        foreach (var result in results)
        {
            Assert.Equal(GradingVerdict.Unreadable, result.Result.Verdict);
            Assert.Contains("未返回可解析", result.Result.Reason, StringComparison.Ordinal);
            Assert.True(result.Result.NeedsManualReview);
        }
        Assert.Equal(RectA, results[0].Result.Rect);
        Assert.Equal(5d, results[0].Result.Score);
        Assert.Equal(RectB, results[1].Result.Rect);
        Assert.Equal(3d, results[1].Result.Score);
    }

    [Fact]
    public async Task GradeBatch_EmptyItems_NoRequestAndEmptyResult()
    {
        var handler = new ScriptedHandler(Ok("{\"results\":[]}"));
        using var engine = Create(handler);

        var results = await engine.GradeBatchAsync(
            [], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Empty(results);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GradeBatch_CanceledToken_ThrowsBeforeSending()
    {
        using var crop = new SKBitmap(16, 12);
        var item = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, crop);
        var handler = new ScriptedHandler(Ok("{\"results\":[]}"));
        using var engine = Create(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => engine.GradeBatchAsync([item], GradingAnswerSource.TeacherAnswerSheet, cts.Token));
        Assert.Empty(handler.Requests);
    }

    // --------------------- 接口默认实现（Noop / 假引擎兼容） ---------------------

    [Fact]
    public async Task GradeBatch_DefaultImplementation_LoopsGradeAsyncPerItem()
    {
        using var cropA = new SKBitmap(16, 12);
        using var cropB = new SKBitmap(16, 12);
        var itemA = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, cropA);
        var itemB = new GradingBatchItem(Guid.NewGuid(), 1, QuestionB, cropB);
        var fake = new LoopFakeEngine();
        IGradingEngine engine = fake;

        var results = await engine.GradeBatchAsync(
            [itemA, itemB], GradingAnswerSource.AiSolved, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(itemA.PageId, results[0].PageId);
        Assert.Equal("15.2", results[0].QuestionId);
        Assert.Contains("逐项:15.2", results[0].Result.Reason, StringComparison.Ordinal);
        Assert.Equal(itemB.PageId, results[1].PageId);
        Assert.Equal("16", results[1].QuestionId);
        Assert.Contains("逐项:16", results[1].Result.Reason, StringComparison.Ordinal);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal("15.2", fake.Calls[0].Id);
        Assert.Equal("16", fake.Calls[1].Id);
    }

    [Fact]
    public async Task GradeBatch_NoopEngine_ReturnsPerItemUnreadable()
    {
        using var crop = new SKBitmap(16, 12);
        var item = new GradingBatchItem(Guid.NewGuid(), 0, QuestionA, crop);
        IGradingEngine engine = new NoopGradingEngine();

        var results = await engine.GradeBatchAsync(
            [item], GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        var single = Assert.Single(results);
        Assert.Equal(item.PageId, single.PageId);
        Assert.Equal("15.2", single.QuestionId);
        Assert.Equal(GradingVerdict.Unreadable, single.Result.Verdict);
        Assert.Contains("未启用", single.Result.Reason, StringComparison.Ordinal);
        Assert.True(single.Result.NeedsManualReview);
    }

    private sealed class LoopFakeEngine : IGradingEngine
    {
        public List<GradingQuestion> Calls { get; } = [];

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            Calls.Add(question);
            return Task.FromResult(GradingResult.Unreadable($"引擎逐项:{question.Id}"));
        }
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
}
