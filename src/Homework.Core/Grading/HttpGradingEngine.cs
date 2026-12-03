using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// OpenAI 兼容的视觉模型实现：批改一整道题，或读取老师框选区域里的姓名 / 学号。
/// 只在调用方显式启用时才会被构造，HttpClient 一律由注入的 handler 创建，
/// 便于测试桩接管、绝不自行建默认 handler。
/// <para>API key 只进 Authorization 头，不进任何异常消息、日志或 ToString。</para>
/// </summary>
public sealed class HttpGradingEngine : IGradingEngine, IRosterMatchReader, IDisposable
{
    /// <summary>与原型一致：初次请求 + 2 次重试，总共最多 3 次。</summary>
    private const int MaxAttempts = 3;
    private const int MaxTokens = 400;
    private const string DataUrlPrefix = "data:image/jpeg;base64,";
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

    /// <param name="retryBaseDelay">
    /// 退避基数，生产默认 1 秒（1s / 2s）；测试传 TimeSpan.Zero 以免真的等待。
    /// </param>
    public HttpGradingEngine(
        GradingEngineOptions options, HttpMessageHandler handler, TimeSpan? retryBaseDelay = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);

        _options = options;
        _client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = options.TimeoutSeconds > 0
                ? TimeSpan.FromSeconds(options.TimeoutSeconds)
                : Timeout.InfiniteTimeSpan,
        };
        _retryBaseDelay = retryBaseDelay ?? DefaultRetryBaseDelay;
    }

    /// <summary>第 attempt 次重试的等待时长：1× / 2× / 4× 基数。</summary>
    internal static TimeSpan RetryDelay(int attempt, TimeSpan baseDelay) =>
        TimeSpan.FromTicks(baseDelay.Ticks * (1L << Math.Clamp(attempt, 0, 30)));

    public async Task<GradingResult> GradeAsync(
        SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(question);
        token.ThrowIfCancellationRequested();

        using var encoded = crop.Encode(SKEncodedImageFormat.Jpeg, 90);
        var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());

        var payload = new
        {
            model = _options.Model,
            messages = new object[]
            {
                new { role = "system", content = GradingPrompt.System },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = GradingPrompt.BuildUser(question, source) },
                        new { type = "image_url", image_url = new { url = imageUrl } },
                    },
                },
            },
            temperature = _options.Temperature,
            max_tokens = MaxTokens,
        };
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "批改", token).ConfigureAwait(false);
        var content = ReadMessageContent(raw);
        if (content is null || !LooksLikeJson(content))
            return GradingResult.Unreadable("批改服务未返回可解析的批改结果，请人工复核。")
                with { Rect = question.Rect, Score = question.Score };

        // 判定 JSON 只有 FromJson 一个解析器；这里只负责取出信封里的 content。
        return GradingResult.FromJson(content) with { Rect = question.Rect, Score = question.Score };
    }

    /// <summary>
    /// 读取老师框选区域里的姓名 / 学号。裁切图由调用方按 <see cref="RosterMatchOptions"/> 传入，
    /// 本方法不知道整页；提示词只允许模型读姓名与学号。
    /// 读不出或返回不可解析时给出空读数，绝不抛错（网络 / 鉴权失败除外）。
    /// </summary>
    public async Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(crop);
        token.ThrowIfCancellationRequested();

        using var encoded = crop.Encode(SKEncodedImageFormat.Jpeg, 90);
        var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());

        var payload = new
        {
            model = _options.Model,
            messages = new object[]
            {
                new { role = "system", content = RosterMatchPrompt.System },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = RosterMatchPrompt.BuildUser() },
                        new { type = "image_url", image_url = new { url = imageUrl } },
                    },
                },
            },
            temperature = _options.Temperature,
            max_tokens = MaxTokens,
        };
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "AI 匹配", token).ConfigureAwait(false);
        return ParseRosterReading(ReadMessageContent(raw));
    }

    /// <summary>
    /// POST {BaseUrl}/chat/completions：初次请求 + 最多 2 次重试（仅 429/500/502/503/504），
    /// 401/403 不重试；超时与网络失败转为面向老师的可读中文异常。<paramref name="label"/>
    /// 只用于文案（「批改」/「AI 匹配」），API key 绝不进异常消息。
    /// </summary>
    private async Task<string> PostChatAsync(string body, string label, CancellationToken token)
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
                // HttpClient.Timeout 触发的取消与调用方取消分开：前者是面向老师的可读失败。
                throw new HomeworkException($"{label}服务请求超时，请稍后重试。");
            }
            catch (HttpRequestException)
            {
                if (attempt + 1 < MaxAttempts)
                {
                    await Task.Delay(RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                    continue;
                }
                throw new HomeworkException($"无法连接{label}服务，请检查网络后重试。");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                response.Dispose();
                // todo 13 靠这条固定文案整批中止，文案不得随服务端返回内容变化；AI 匹配同款只换服务名。
                throw new HomeworkException($"{label}服务拒绝：请检查 API key 或额度");
            }

            if (RetryableStatuses.Contains(response.StatusCode) && attempt + 1 < MaxAttempts)
            {
                response.Dispose();
                await Task.Delay(RetryDelay(attempt, _retryBaseDelay), token).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                    throw new HomeworkException(
                        $"{label}服务请求失败（HTTP {(int)response.StatusCode}），请稍后重试。");
                return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 从 choices[0].message.content 的 JSON 里取姓名 / 学号读数；取不到信封、JSON 不完整
    /// 或字段缺失时一律返回空读数，绝不抛错。
    /// </summary>
    private RosterMatchReading ParseRosterReading(string? content)
    {
        if (content is null) return RosterMatchReading.Empty(_options.Model);

        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        if (first < 0 || last <= first) return RosterMatchReading.Empty(_options.Model);

        try
        {
            using var document = JsonDocument.Parse(content[first..(last + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return RosterMatchReading.Empty(_options.Model);

            return new RosterMatchReading(
                GetStringOrNull(root, "name"),
                GetStringOrNull(root, "student_number"),
                GetDoubleOrNull(root, "confidence"),
                GetBoolOrFalse(root, "ambiguous"),
                GetStringOrNull(root, "reason"),
                _options.Model,
                DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return RosterMatchReading.Empty(_options.Model);
        }
    }

    private static string? GetStringOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() : null;

    private static double? GetDoubleOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number
            && e.TryGetDouble(out var v) ? v : null;

    private static bool GetBoolOrFalse(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e)
        && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False)
            ? e.GetBoolean() : false;

    /// <summary>只取 choices[0].message.content；字符串或 text 片段数组都接受，结构异常返回 null。</summary>
    private static string? ReadMessageContent(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return null;

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object ||
                !first.TryGetProperty("message", out var message) ||
                message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("content", out var content))
                return null;

            if (content.ValueKind == JsonValueKind.String)
                return content.GetString();

            if (content.ValueKind == JsonValueKind.Array)
            {
                var text = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object ||
                        !part.TryGetProperty("type", out var type) ||
                        type.ValueKind != JsonValueKind.String ||
                        !string.Equals(type.GetString(), "text", StringComparison.Ordinal) ||
                        !part.TryGetProperty("text", out var piece) ||
                        piece.ValueKind != JsonValueKind.String)
                        continue;
                    text.Append(piece.GetString());
                }
                return text.Length == 0 ? null : text.ToString();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>与原型 extract_json 同款的最小守卫：有完整花括号才交给 FromJson。</summary>
    private static bool LooksLikeJson(string content)
    {
        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        return first >= 0 && last > first;
    }

    public void Dispose() => _client.Dispose();
}
