using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// <see cref="HttpGradingEngine"/> 的 AI 匹配读取部分：读取老师框选区域里的姓名 / 学号。
/// 传输（重试 / 401 / 密钥）与信封提取在主文件，这里只关心匹配线协议。
/// </summary>
public sealed partial class HttpGradingEngine
{
    /// <summary>
    /// 读取老师框选区域里的班级 / 姓名 / 学号。裁切图由调用方按 <see cref="RosterMatchOptions"/> 传入，
    /// 本方法不知道整页；提示词优先辨认班级，再读姓名与学号。
    /// 读不出或返回不可解析时给出空读数，绝不抛错（网络 / 鉴权失败除外）。
    /// </summary>
    public Task<RosterMatchReading> ReadAsync(SKBitmap crop, CancellationToken token) =>
        ReadWithPromptsAsync(crop, RosterMatchPrompt.System, RosterMatchPrompt.BuildUser(), token);

    /// <summary>二次复核裁切图里的班级字段（首轮按班级查找未命中或未读清班级时触发）。</summary>
    public Task<RosterMatchReading> ReadClassAsync(SKBitmap crop, string? previousClassName, CancellationToken token) =>
        ReadWithPromptsAsync(crop, RosterMatchPrompt.ClassSystem, RosterMatchPrompt.BuildClassUser(previousClassName), token);

    private async Task<RosterMatchReading> ReadWithPromptsAsync(
        SKBitmap crop, string systemPrompt, string userPrompt, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(crop);
        token.ThrowIfCancellationRequested();

        using var encoded = crop.Encode(SKEncodedImageFormat.Jpeg, 90);
        var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());

        var payload = BuildPayload(
            new { role = "system", content = systemPrompt },
            new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = userPrompt },
                    new { type = "image_url", image_url = new { url = imageUrl } },
                },
            });
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "AI 匹配", token).ConfigureAwait(false);
        return ParseRosterReading(ReadMessageContent(raw));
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
                DateTimeOffset.UtcNow,
                GetStringOrNull(root, "class_name"));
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
}
