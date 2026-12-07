using System.Text.Json;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// <see cref="HttpGradingEngine"/> 的原试卷识读部分：供「布置作业 · 答题卡模式」一次性理解原卷题目、选项、图形条件与标准答案。
/// 传输与密钥规则复用主文件 <see cref="PostChatAsync"/>，不发送任何学生作答页。
/// </summary>
public sealed partial class HttpGradingEngine
{
    public async Task<ReferencePaperExtraction> ReadPaperAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(hintQuestionIds);
        token.ThrowIfCancellationRequested();
        if (pages.Count == 0) return ReferencePaperExtraction.Empty;

        var parts = new List<object>(pages.Count + 1)
        {
            new { type = "text", text = GradingReferencePaperPrompt.BuildUser(hintQuestionIds) },
        };
        foreach (var page in pages)
        {
            ArgumentNullException.ThrowIfNull(page);
            using var encoded = page.Encode(SKEncodedImageFormat.Jpeg, 90);
            var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());
            parts.Add(new { type = "image_url", image_url = new { url = imageUrl } });
        }

        var payload = BuildPayload(
            new { role = "system", content = GradingReferencePaperPrompt.System },
            new { role = "user", content = parts.ToArray() });
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "原卷识读", token).ConfigureAwait(false);
        return GradingReferencePaperPrompt.ParseExtraction(ReadMessageContent(raw));
    }
}
