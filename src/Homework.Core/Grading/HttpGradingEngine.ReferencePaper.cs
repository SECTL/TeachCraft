using System.Text.Json;
using SkiaSharp;

namespace Homework.Core.Grading;

/// <summary>
/// <see cref="HttpGradingEngine"/> 的原试卷识读部分：供「布置作业 · 答题卡模式」一次性理解原卷题目、选项、图形条件与标准答案。
/// 传输与密钥规则复用主文件 <see cref="PostChatAsync"/>，不发送任何学生作答页。
/// </summary>
public sealed partial class HttpGradingEngine
{
    public Task<ReferencePaperExtraction> ReadPaperAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        CancellationToken token) =>
        ReadPaperWithModeAsync(pages, hintQuestionIds, GradingWorkMode.AnswerCard, null, token);

    public async Task<ReferencePaperExtraction> ReadPaperWithModeAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        GradingWorkMode workMode,
        string? topicHint,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(hintQuestionIds);
        token.ThrowIfCancellationRequested();
        if (pages.Count == 0) return ReferencePaperExtraction.Empty;

        var parts = new List<object>(pages.Count + 1)
        {
            new { type = "text", text = GradingReferencePaperPrompt.BuildUser(hintQuestionIds, workMode, topicHint) },
        };
        foreach (var page in pages)
        {
            ArgumentNullException.ThrowIfNull(page);
            using var encoded = page.Encode(SKEncodedImageFormat.Jpeg, 90);
            var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());
            parts.Add(new { type = "image_url", image_url = new { url = imageUrl } });
        }

        var system = workMode == GradingWorkMode.Dictation
            ? GradingReferencePaperPrompt.DictationSystem
            : GradingReferencePaperPrompt.System;
        var label = workMode == GradingWorkMode.Dictation ? "默写参考卷识读" : "原卷识读";
        var payload = BuildPayload(
            new { role = "system", content = system },
            new { role = "user", content = parts.ToArray() });
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, label, token).ConfigureAwait(false);
        return GradingReferencePaperPrompt.ParseExtraction(ReadMessageContent(raw));
    }

    public async Task<IReadOnlyList<DictationItem>> GenerateAsync(
        string topicOrSourceText,
        DictationSubject subject,
        int itemCount,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(topicOrSourceText)) return [];

        var payload = BuildPayload(
            new { role = "system", content = GradingDictationListHelper.GeneratorSystem },
            new { role = "user", content = GradingDictationListHelper.BuildGenerateUser(topicOrSourceText, subject, itemCount) });
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "生成默写清单", token).ConfigureAwait(false);
        return GradingDictationListHelper.ParseGeneratedItems(ReadMessageContent(raw));
    }

    public async Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(samplePage);
        ArgumentNullException.ThrowIfNull(hints);
        token.ThrowIfCancellationRequested();

        using var encoded = samplePage.Encode(SKEncodedImageFormat.Jpeg, 88);
        var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());
        var payload = BuildPayload(
            new { role = "system", content = GradingRegionDetectionPrompt.System },
            new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = GradingRegionDetectionPrompt.BuildUser(hints, workMode) },
                    new { type = "image_url", image_url = new { url = imageUrl } },
                },
            });
        var body = JsonSerializer.Serialize(payload, WireOptions);

        var raw = await PostChatAsync(body, "AI 自动框选", token).ConfigureAwait(false);
        return GradingRegionDetectionPrompt.ParseRegions(ReadMessageContent(raw));
    }
}
