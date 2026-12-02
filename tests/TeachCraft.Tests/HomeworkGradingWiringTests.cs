using System.Net;
using System.Net.Http;
using System.Text.Json;
using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 装配闸门：只有用户显式打开开关、且地址 / 模型 / 凭据齐全时才构造联网引擎。
/// 走查路径一律拿 Noop，连一次请求都不许发——与 CloudWiringTests 同一条本地优先红线。
/// </summary>
public sealed class HomeworkGradingWiringTests
{
    private const string ApiKey = "sk-wiring-sentinel-4f3a9c";
    private const string BaseUrl = "https://grader.example.test/v1";
    private const string Model = "vision-grading-test";

    private static HomeworkGradingSettings EnabledSettings(
        string baseUrl = BaseUrl, string model = Model, string apiKey = ApiKey)
        => new(Enabled: true, BaseUrl: baseUrl, Model: model, ApiKey: apiKey, MaxEdge: 1800);

    /// <summary>收到请求就计数并记下请求形状；不联网、不抛异常，便于断言「零请求」。</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? LastUri { get; private set; }
        public string? LastAuthorization { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastUri = request.RequestUri?.ToString();
            LastAuthorization = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var content = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = "{\"verdict\":\"correct\",\"confidence\":0.95}" } } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) };
        }
    }

    [Fact]
    public void Walkthrough_ReturnsNoop_AndMakesZeroRequests()
    {
        var handler = new CountingHandler();

        var engine = HomeworkGradingWiring.Create(
            isWalkthrough: true, settings: EnabledSettings(), handler: handler);

        Assert.IsType<NoopGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void Disabled_ReturnsNoop_EvenWithApiKeyFilled()
    {
        var handler = new CountingHandler();
        var settings = EnabledSettings() with { Enabled = false };

        var engine = HomeworkGradingWiring.Create(false, settings, handler);

        Assert.IsType<NoopGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void EmptyBaseUrl_ReturnsNoop()
    {
        var handler = new CountingHandler();

        var engine = HomeworkGradingWiring.Create(false, EnabledSettings(baseUrl: ""), handler);

        Assert.IsType<NoopGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void EmptyModel_ReturnsNoop()
    {
        var handler = new CountingHandler();

        var engine = HomeworkGradingWiring.Create(false, EnabledSettings(model: ""), handler);

        Assert.IsType<NoopGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void EmptyApiKey_ReturnsNoop()
    {
        var handler = new CountingHandler();

        var engine = HomeworkGradingWiring.Create(false, EnabledSettings(apiKey: ""), handler);

        Assert.IsType<NoopGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void WhitespaceFields_AreTreatedAsMissing()
    {
        var handler = new CountingHandler();

        Assert.IsType<NoopGradingEngine>(
            HomeworkGradingWiring.Create(false, EnabledSettings(baseUrl: "  "), handler));
        Assert.IsType<NoopGradingEngine>(
            HomeworkGradingWiring.Create(false, EnabledSettings(model: "\t"), handler));
        Assert.IsType<NoopGradingEngine>(
            HomeworkGradingWiring.Create(false, EnabledSettings(apiKey: "\r\n"), handler));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void EnabledAndComplete_ReturnsHttpEngine_WithoutRequestAtConstruction()
    {
        var handler = new CountingHandler();

        var engine = HomeworkGradingWiring.Create(false, EnabledSettings(), handler);

        Assert.IsType<HttpGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task EnabledAndComplete_UsesOptionsAndInjectedHandler()
    {
        var handler = new CountingHandler();
        var engine = HomeworkGradingWiring.Create(false, EnabledSettings(), handler);
        var question = new GradingQuestion(
            "1", "第 1 题", new NormalizedRect(0.1, 0.2, 0.3, 0.4), "参考答案", 2.5);

        var result = await engine.GradeAsync(
            new SKBitmap(4, 4), question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal($"{BaseUrl}/chat/completions", handler.LastUri);
        Assert.Equal($"Bearer {ApiKey}", handler.LastAuthorization);
        Assert.Contains(Model, handler.LastBody!, StringComparison.Ordinal);
        Assert.Contains("\"temperature\":0.2", handler.LastBody!, StringComparison.Ordinal);
        Assert.Equal(question.Rect, result.Rect);
        Assert.Equal(question.Score, result.Score);
    }

    [Fact]
    public void ApiKey_NeverLeaksThroughToStringOrWiringSource()
    {
        var engine = HomeworkGradingWiring.Create(false, EnabledSettings(), new CountingHandler());
        var options = new GradingEngineOptions(BaseUrl, Model, ApiKey, 1800, 60, 0.2);

        Assert.DoesNotContain(ApiKey, engine.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, options.ToString(), StringComparison.Ordinal);

        var source = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "HomeworkGradingWiring.cs"));
        Assert.DoesNotContain("Console.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("settings.ApiKey}", source, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyWiring_ConstructsHttpEngine()
    {
        var wiringRelative = Path.Combine("src", "Homework.App", "Grading", "HomeworkGradingWiring.cs");
        var offenders = RepoRoot.ReadAll("src", ".cs")
            .Where(p => !p.Path.EndsWith(wiringRelative, StringComparison.Ordinal))
            .Where(p => p.Text.Contains("new HttpGradingEngine", StringComparison.Ordinal))
            .Select(p => p.Path)
            .ToArray();

        Assert.Empty(offenders);
        Assert.Contains("new HttpGradingEngine", RepoRoot.Read(wiringRelative), StringComparison.Ordinal);
    }
}
