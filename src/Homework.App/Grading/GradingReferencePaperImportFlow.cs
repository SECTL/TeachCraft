using Homework.Core.Grading;
using Homework.Core.Pages;

namespace Homework.App.Grading;

/// <summary>
/// 原试卷识读编排（答题卡 / 默写模式）：
/// 检查 AI 可用性 → 选原试卷图片/PDF → 校验 → 经唯一装配点取读图引擎 → 提取题干/答案/分值并保存原卷预览图 →
/// 若答题卡样例页已就绪且尚未手动框题，则立即触发 AI 根据原卷自动框选答题卡区域。
/// </summary>
public sealed class GradingReferencePaperImportFlow
{
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly bool _isWalkthrough;
    private readonly Func<Task<IReadOnlyList<string>>> _pickReferenceFilesAsync;
    private readonly IReferencePaperReader? _readerOverride;
    private readonly IQuestionRegionDetector? _detectorOverride;

    public GradingReferencePaperImportFlow(
        IHomeworkGradingSettingsStore settingsStore,
        bool isWalkthrough,
        Func<Task<IReadOnlyList<string>>> pickReferenceFilesAsync,
        IReferencePaperReader? readerOverride = null,
        IQuestionRegionDetector? detectorOverride = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _pickReferenceFilesAsync = pickReferenceFilesAsync
            ?? throw new ArgumentNullException(nameof(pickReferenceFilesAsync));
        _isWalkthrough = isWalkthrough;
        _readerOverride = readerOverride;
        _detectorOverride = detectorOverride;
    }

    public enum ReferenceImportOutcome
    {
        Imported,
        NoFile,
        NotConfigured,
    }

    public async Task<ReferenceImportOutcome> RunAsync(
        GradingTemplateViewModel editor, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(editor);

        var settings = _settingsStore.Load();
        var reader = _readerOverride
            ?? HomeworkGradingWiring.CreateReferencePaperReader(_isWalkthrough, settings);
        if (reader is NoopGradingEngine)
        {
            const string msg = "尚未在「批改设置」启用 AI 接口（或接口地址 / 模型 / 密钥不完整），暂不能自动识读原卷；请先配置并开启 AI 批改，或直接在下方手填原卷背景与题面。";
            editor.ReferencePaperFeedbackText = msg;
            editor.StatusText = msg;
            return ReferenceImportOutcome.NotConfigured;
        }

        editor.ReferencePaperFeedbackText = "正在打开文件选择框，请选择原卷图片或 PDF…";
        var paths = await _pickReferenceFilesAsync().ConfigureAwait(true);
        if (paths is null || paths.Count == 0)
        {
            const string msg = "已取消选择原试卷。";
            editor.ReferencePaperFeedbackText = msg;
            editor.StatusText = msg;
            return ReferenceImportOutcome.NoFile;
        }

        GradingReferencePaperImporter.ValidateReferenceFiles(paths);

        editor.ReferencePaperFeedbackText = paths.Count == 1
            ? $"AI 正在识读「{Path.GetFileName(paths[0])}」的题目、标准答案、分值与页图（多页约需 15–60 秒）…"
            : $"AI 正在识读 {paths.Count} 个原卷文件的题目、标准答案、分值与页图…";
        editor.StatusText = editor.ReferencePaperFeedbackText;

        var hintIds = editor.Questions.Select(q => q.Id).ToArray();
        var extraction = await GradingReferencePaperImporter
            .ImportAsync(paths, hintIds, reader, token, editor.WorkMode, editor.DictationTopic, editor.RegionGranularity)
            .ConfigureAwait(true);

        var displayName = paths.Count == 1
            ? Path.GetFileName(paths[0])
            : $"{Path.GetFileName(paths[0])} 等 {paths.Count} 个文件";
        editor.ApplyReferenceExtraction(extraction, displayName);

        // 若当前在答题卡模式、画布已有样例/空白答题卡页且还没有任何题框，自动让 AI 逐页根据原卷框选作答区。
        var detector = _detectorOverride
            ?? (reader as IQuestionRegionDetector)
            ?? HomeworkGradingWiring.CreateRegionDetector(_isWalkthrough, settings);
        if (editor.WorkMode == GradingWorkMode.AnswerCard
            && editor.Questions.Count == 0
            && extraction.Questions.Count > 0
            && editor.SamplePages.Count > 0
            && detector is not NoopGradingEngine)
        {
            var hints = extraction.Questions
                .Select(q => new GradingQuestionHint(q.Id, q.Label, q.Score, q.Answer))
                .ToArray();
            var appliedTotal = 0;
            var isMultiPage = editor.TotalSamplePageCount > 1;
            for (var i = 0; i < editor.SamplePages.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var pageNo = i + 1;
                editor.ReferencePaperFeedbackText = editor.SamplePages.Count > 1
                    ? $"已提取 {extraction.Questions.Count} 题，AI 正在自动框选第 {pageNo}/{editor.SamplePages.Count} 页答题卡作答区…"
                    : $"已提取 {extraction.Questions.Count} 题，AI 正在根据原卷自动框选样例页上的作答区…";
                editor.StatusText = editor.ReferencePaperFeedbackText;

                using var bitmap = await Task.Run(
                    () => SamplePageBitmapLoader.Decode(editor.SamplePages[i], GradingReferencePaperImporter.PageMaxEdge, token), token)
                    .ConfigureAwait(true);
                if (bitmap is null) continue;

                var detected = await detector.DetectRegionsAsync(bitmap, hints, editor.WorkMode, editor.RegionGranularity, token)
                    .ConfigureAwait(true);
                if (detected.Count > 0)
                    appliedTotal += editor.ApplyAutoDetectedRegions(detected, isMultiPage ? pageNo : null);
            }
            if (appliedTotal > 0)
            {
                var msg = $"已识读原卷 {extraction.Questions.Count} 题并生成预览图；AI 自动框选了 {appliedTotal} 道作答区，可在左侧切换页码拖动微调后再保存。";
                editor.ReferencePaperFeedbackText = msg;
                editor.StatusText = msg;
                return ReferenceImportOutcome.Imported;
            }
        }

        editor.ReferencePaperFeedbackText = editor.StatusText;
        return ReferenceImportOutcome.Imported;
    }
}
