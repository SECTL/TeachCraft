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
public sealed partial class HttpGradingEngine : IGradingEngine, IRosterMatchReader, IReferencePaperReader, IQuestionRegionDetector, IDictationGenerator, IDisposable
{
    /// <summary>与原型一致：初次请求 + 2 次重试，总共最多 3 次。</summary>
    private const int MaxAttempts = 3;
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

    /// <summary>
    /// 批量批改：一次请求携带每项的裁图。文本按 <see cref="GradingBatchPrompt"/> 列出每一项，
    /// 后面按同样顺序附一个 image_url；Core 只处理给定的项，绝不发送整页。
    /// 重试 / 401 / 密钥规则与 <see cref="GradeAsync"/> 完全一致。
    /// </summary>
    public Task<IReadOnlyList<GradingBatchResult>> GradeBatchAsync(
        IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source, CancellationToken token) =>
        GradeBatchWithContextAsync(items, source, new GradingRunContext(), token);

    public async Task<IReadOnlyList<GradingBatchResult>> GradeBatchWithContextAsync(
        IReadOnlyList<GradingBatchItem> items, GradingAnswerSource source,
        GradingRunContext context, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(context);
        token.ThrowIfCancellationRequested();
        if (items.Count == 0) return [];

        var refPages = context.WorkMode == GradingWorkMode.AnswerCard
            ? GradingReferencePaperImporter.SelectPagesForQuestions(
                context.ReferencePaperImages,
                items.Select(i => i.Question).ToArray())
            : [];

        var parts = new List<object>(items.Count * 2 + refPages.Count * 2 + 1)
        {
            new { type = "text", text = GradingBatchPrompt.BuildUser(items, source, context) },
        };
        if (refPages.Count > 0)
        {
            foreach (var refPage in refPages)
            {
                parts.Add(new
                {
                    type = "text",
                    text = $"【原卷参考图 · 第 {refPage.PageNumber} 页】（仅用于看懂原卷题干、选项、图形、电路图、图像与表格条件；不是学生作答）",
                });
                parts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = DataUrlPrefix + Convert.ToBase64String(refPage.JpegBytes) },
                });
            }
        }
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            ArgumentNullException.ThrowIfNull(item.Crop);
            ArgumentNullException.ThrowIfNull(item.Question);
            if (refPages.Count > 0)
            {
                parts.Add(new
                {
                    type = "text",
                    text = $"【学生答题卡作答区 · 第 {i + 1} 项（页号 {item.PageIndex}，题号 {item.Question.Id}）】",
                });
            }
            using var encoded = item.Crop.Encode(SKEncodedImageFormat.Jpeg, 90);
            var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());
            parts.Add(new { type = "image_url", image_url = new { url = imageUrl } });
        }

        var systemPrompt = context.WorkMode switch
        {
            GradingWorkMode.AnswerCard => GradingBatchPrompt.AnswerCardSystem,
            GradingWorkMode.Essay => GradingBatchPrompt.EssaySystem,
            GradingWorkMode.Dictation => GradingBatchPrompt.DictationSystem,
            _ => GradingBatchPrompt.System,
        };
        var payload = BuildPayload(
            new { role = "system", content = systemPrompt },
            new { role = "user", content = parts.ToArray() });
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "批改", token).ConfigureAwait(false);
        var content = ReadMessageContent(raw);
        return GradingBatchPrompt.ParseResults(content, items);
    }

    public Task<GradingResult> GradeAsync(
        SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token) =>
        GradeWithContextAsync(crop, question, source, new GradingRunContext(), token);

    public async Task<GradingResult> GradeWithContextAsync(
        SKBitmap crop, GradingQuestion question, GradingAnswerSource source,
        GradingRunContext context, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(context);
        token.ThrowIfCancellationRequested();

        using var encoded = crop.Encode(SKEncodedImageFormat.Jpeg, 90);
        var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());

        var systemPrompt = context.WorkMode switch
        {
            GradingWorkMode.AnswerCard => GradingPrompt.AnswerCardSystem,
            GradingWorkMode.Essay => GradingPrompt.EssaySystem,
            GradingWorkMode.Dictation => GradingPrompt.DictationSystem,
            _ => GradingPrompt.System,
        };
        var refPages = context.WorkMode == GradingWorkMode.AnswerCard
            ? GradingReferencePaperImporter.SelectPagesForQuestions(context.ReferencePaperImages, [question])
            : [];
        var userParts = new List<object>(refPages.Count * 2 + 3)
        {
            new { type = "text", text = GradingPrompt.BuildUser(question, source, context) },
        };
        if (refPages.Count > 0)
        {
            foreach (var refPage in refPages)
            {
                userParts.Add(new
                {
                    type = "text",
                    text = $"【原卷参考图 · 第 {refPage.PageNumber} 页】（仅用于看懂原卷题干、选项、图形、电路图、图像与表格条件；不是学生作答）",
                });
                userParts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = DataUrlPrefix + Convert.ToBase64String(refPage.JpegBytes) },
                });
            }
            userParts.Add(new
            {
                type = "text",
                text = $"【学生答题卡作答区 · 题 {question.Id}】（只在这里辨认学生实际填涂或手写的内容）",
            });
        }
        userParts.Add(new { type = "image_url", image_url = new { url = imageUrl } });

        var payload = BuildPayload(
            new { role = "system", content = systemPrompt },
            new
            {
                role = "user",
                content = userParts.ToArray(),
            });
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
    /// 三种 AI 请求（单题批改 / 批量批改 / AI 匹配）共用的负载底座。
    /// token 上限不在这里设：输出预算由服务端配置；effort 由设置下发，留空时不出现该键。
    /// </summary>
    private Dictionary<string, object?> BuildPayload(params object[] messages)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = _options.Model,
            ["messages"] = messages,
            ["temperature"] = _options.Temperature,
        };
        if (!string.IsNullOrWhiteSpace(_options.Effort))
            payload["effort"] = _options.Effort;
        return payload;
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
