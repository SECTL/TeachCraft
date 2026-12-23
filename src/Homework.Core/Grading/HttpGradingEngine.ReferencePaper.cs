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

    public Task<ReferencePaperExtraction> ReadPaperWithModeAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        GradingWorkMode workMode,
        string? topicHint,
        CancellationToken token) =>
        ReadPaperWithModeAsync(pages, hintQuestionIds, workMode, topicHint, GradingRegionGranularity.WholeQuestions, token);

    public async Task<ReferencePaperExtraction> ReadPaperWithModeAsync(
        IReadOnlyList<SKBitmap> pages,
        IReadOnlyList<string> hintQuestionIds,
        GradingWorkMode workMode,
        string? topicHint,
        GradingRegionGranularity granularity,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(hintQuestionIds);
        token.ThrowIfCancellationRequested();
        if (pages.Count == 0) return ReferencePaperExtraction.Empty;

        var parts = new List<object>(pages.Count + 1)
        {
            new { type = "text", text = GradingReferencePaperPrompt.BuildUser(hintQuestionIds, workMode, topicHint, granularity) },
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

        var raw = await PostChatAsync(body, label, token, $"参考卷共 {pages.Count} 页").ConfigureAwait(false);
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

    public Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        CancellationToken token) =>
        DetectRegionsAsync(samplePage, hints, workMode, GradingRegionGranularity.WholeQuestions, token);

    public async Task<IReadOnlyList<DetectedQuestionRegion>> DetectRegionsAsync(
        SKBitmap samplePage,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        GradingRegionGranularity granularity,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(samplePage);
        ArgumentNullException.ThrowIfNull(hints);
        token.ThrowIfCancellationRequested();

        // 横版双栏 A3 / 8K 答题卡自动拆成左/右两栏并裁紧外围白边，让有效作答区放大 2–4 倍后再叠加 0–1000 网格定位。
        var panels = GradingRegionLayoutSplitter.SplitIntoPanels(samplePage);
        var combined = new List<DetectedQuestionRegion>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            foreach (var panel in panels)
            {
                token.ThrowIfCancellationRequested();
                var panelRegions = await DetectPanelRegionsAsync(panel, hints, workMode, granularity, token)
                    .ConfigureAwait(false);
                foreach (var local in panelRegions)
                {
                    var mappedRect = GradingRegionLayoutSplitter.MapPanelRectToPage(panel.PageBounds, local.Rect);
                    if (!mappedRect.IsUsable) continue;
                    var mapped = local with { Rect = mappedRect };
                    if (seen.TryGetValue(mapped.Id, out var idx))
                    {
                        // 中缝重复检出时，保留中心更靠自己栏位内部（而非贴缝边缘）的结果。
                        var prev = combined[idx];
                        if (mapped.Rect.Width * mapped.Rect.Height > prev.Rect.Width * prev.Rect.Height)
                            combined[idx] = mapped;
                    }
                    else
                    {
                        seen[mapped.Id] = combined.Count;
                        combined.Add(mapped);
                    }
                }
            }
        }
        finally
        {
            foreach (var panel in panels)
                panel.Dispose();
        }

        // 确定性印刷边框贴合：把模型预测边精准吸合到附近真实连续黑框线上（无印刷线时保持原坐标不变）。
        return GradingRegionBoxSnapper.SnapToPrintedBorders(samplePage, combined);
    }

    private async Task<IReadOnlyList<DetectedQuestionRegion>> DetectPanelRegionsAsync(
        RegionDetectionPanel panel,
        IReadOnlyList<GradingQuestionHint> hints,
        GradingWorkMode workMode,
        GradingRegionGranularity granularity,
        CancellationToken token)
    {
        // 第一轮：在栏内图副本上叠加 0–1000 蓝青色辅助坐标网格，大幅降低视觉模型对行偏移与比例的误差。
        IReadOnlyList<DetectedQuestionRegion> initial;
        using (var gridded = GradingRegionGridAnnotator.DrawCoordinateGrid(panel.Bitmap))
        {
            using var encoded = gridded.Encode(SKEncodedImageFormat.Jpeg, 90);
            var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());
            var payload = BuildPayload(
                new { role = "system", content = GradingRegionDetectionPrompt.System },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = GradingRegionDetectionPrompt.BuildUser(hints, workMode, granularity, panel.ColumnHint) },
                        new { type = "image_url", image_url = new { url = imageUrl } },
                    },
                });
            var body = JsonSerializer.Serialize(payload, WireOptions);
            var raw = await PostChatAsync(body, "AI 自动框选", token, panel.ColumnHint ?? "整页网格初选").ConfigureAwait(false);
            initial = GradingRegionDetectionPrompt.ParseRegions(ReadMessageContent(raw));
        }

        if (initial.Count == 0) return [];

        // 第二轮：把初选红框叠回栏内网格图让模型目视自检，修正错行、误框标题、漏框与粒度不一致；失败则回退初选。
        try
        {
            using var annotated = GradingRegionGridAnnotator.DrawCandidateBoxes(panel.Bitmap, initial);
            using var encoded = annotated.Encode(SKEncodedImageFormat.Jpeg, 90);
            var imageUrl = DataUrlPrefix + Convert.ToBase64String(encoded.ToArray());
            var verifyPayload = BuildPayload(
                new { role = "system", content = GradingRegionDetectionPrompt.System },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = GradingRegionDetectionPrompt.BuildVerifyUser(initial, hints, workMode, granularity, panel.ColumnHint) },
                        new { type = "image_url", image_url = new { url = imageUrl } },
                    },
                });
            var verifyBody = JsonSerializer.Serialize(verifyPayload, WireOptions);
            var verifyRaw = await PostChatAsync(verifyBody, "AI 自动框选校验", token, panel.ColumnHint ?? "整页红框自检").ConfigureAwait(false);
            var refined = GradingRegionDetectionPrompt.ParseRegions(ReadMessageContent(verifyRaw));
            if (refined.Count == 0) return initial;

            var byId = initial.ToDictionary(r => r.Id, StringComparer.Ordinal);
            return refined.Select(r =>
            {
                if (!byId.TryGetValue(r.Id, out var prev)) return r;
                var label = r.Label == $"题{r.Id}" && prev.Label != $"题{prev.Id}" ? prev.Label : r.Label;
                var score = r.Score is > 0 ? r.Score : prev.Score;
                var answer = !string.IsNullOrWhiteSpace(r.Answer) ? r.Answer : prev.Answer;
                var rubric = !string.IsNullOrWhiteSpace(r.Rubric) ? r.Rubric : prev.Rubric;
                var isEssay = r.IsEssay || prev.IsEssay;
                var essaySubject = r.EssaySubject ?? prev.EssaySubject;
                var essayGenre = !string.IsNullOrWhiteSpace(r.EssayGenre) ? r.EssayGenre : prev.EssayGenre;
                var essayMinWords = r.EssayMinWordCount ?? prev.EssayMinWordCount;
                return r with
                {
                    Label = label,
                    Score = score,
                    Answer = answer,
                    Rubric = rubric,
                    IsEssay = isEssay,
                    EssaySubject = essaySubject,
                    EssayGenre = essayGenre,
                    EssayMinWordCount = essayMinWords,
                };
            }).ToArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return initial;
        }
    }
}
