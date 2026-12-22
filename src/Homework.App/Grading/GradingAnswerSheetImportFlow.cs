using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Pages;

namespace Homework.App.Grading;

/// <summary>
/// 答案卷导入编排：检查 AI 与草稿（若尚无题框但有样例页且 AI 可用，先自动框选）→ 选文件 → 校验 →
/// 引擎读取答案/分值并生成预览图 → 确认列表 → 写回模板 → 保存。
/// </summary>
public sealed class GradingAnswerSheetImportFlow
{
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly bool _isWalkthrough;
    private readonly Func<Task<string?>> _pickAnswerSheetAsync;
    private readonly IGradingEngine? _engineOverride;
    private readonly IQuestionRegionDetector? _detectorOverride;

    public GradingAnswerSheetImportFlow(
        IHomeworkGradingSettingsStore settingsStore,
        bool isWalkthrough,
        Func<Task<string?>> pickAnswerSheetAsync,
        IGradingEngine? engineOverride = null,
        IQuestionRegionDetector? detectorOverride = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _pickAnswerSheetAsync = pickAnswerSheetAsync
            ?? throw new ArgumentNullException(nameof(pickAnswerSheetAsync));
        _isWalkthrough = isWalkthrough;
        _engineOverride = engineOverride;
        _detectorOverride = detectorOverride;
    }

    /// <summary>一次导入的结果口径，供测试与走查断言。</summary>
    public enum ImportOutcome
    {
        Saved,
        Cancelled,
        NoFile,
        InvalidDraft,
        SaveFailed,
    }

    /// <summary>
    /// 跑完一次答案卷导入。若尚未框选题目但样例页存在且 AI 可用，先由 AI 根据原卷/样例自动框选再继续读答案卷。
    /// </summary>
    public async Task<ImportOutcome> RunAsync(
        GradingTemplateViewModel editor, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(editor);

        var settings = _settingsStore.Load();
        var engine = _engineOverride
                     ?? HomeworkGradingWiring.Create(_isWalkthrough, settings);
        var detector = _detectorOverride
                       ?? (engine as IQuestionRegionDetector)
                       ?? HomeworkGradingWiring.CreateRegionDetector(_isWalkthrough, settings);

        // 若还没有框选任何题目，但画布已有样例/空白答题卡页且 AI 可用，优先逐页自动框选后再继续导入答案卷。
        if (editor.Questions.Count == 0
            && editor.SamplePages.Count > 0
            && detector is not NoopGradingEngine
            && engine is not NoopGradingEngine)
        {
            var hints = editor.UnboxedReferenceQuestions
                .Select(q => new GradingQuestionHint(q.Id, q.Label, q.Score, q.Answer))
                .ToArray();
            var isMultiPage = editor.TotalSamplePageCount > 1;
            for (var i = 0; i < editor.SamplePages.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var pageNo = i + 1;
                editor.AnswerSheetFeedbackText = editor.SamplePages.Count > 1
                    ? $"尚未框选题目，AI 正在自动框选第 {pageNo}/{editor.SamplePages.Count} 页…"
                    : "尚未框选题目，AI 正在根据当前样例页自动框选…";
                editor.StatusText = editor.AnswerSheetFeedbackText;
                using var sampleBitmap = await Task.Run(
                    () => SamplePageBitmapLoader.Decode(editor.SamplePages[i], GradingReferencePaperImporter.PageMaxEdge, token), token)
                    .ConfigureAwait(true);
                if (sampleBitmap is null) continue;
                var detected = await detector.DetectRegionsAsync(sampleBitmap, hints, editor.WorkMode, editor.RegionGranularity, token)
                    .ConfigureAwait(true);
                if (detected.Count > 0)
                    editor.ApplyAutoDetectedRegions(detected, isMultiPage ? pageNo : null);
            }
        }

        if (!editor.TryBuildTemplateForImport(out var template, out var error))
        {
            var msg = error ?? "请先框选题目区域（或在工作区选中样例页并开启 AI 自动框选），再导入答案卷。";
            editor.AnswerSheetFeedbackText = msg;
            editor.StatusText = msg;
            return ImportOutcome.InvalidDraft;
        }

        if (engine is NoopGradingEngine)
        {
            const string msg = "尚未在「批改设置」启用 AI 接口（或接口地址 / 模型 / 密钥不完整），请先配置后再导入答案卷。";
            editor.AnswerSheetFeedbackText = msg;
            editor.StatusText = msg;
            throw new HomeworkException(msg);
        }

        editor.AnswerSheetFeedbackText = "正在打开文件选择框，请选择答案卷图片或 PDF…";
        var path = await _pickAnswerSheetAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path))
        {
            const string msg = "未选择答案卷，本次导入已取消。";
            editor.AnswerSheetFeedbackText = msg;
            editor.StatusText = msg;
            return ImportOutcome.NoFile;
        }

        GradingAnswerSheetImporter.ValidateSourceFiles([path]);

        editor.AnswerSheetFeedbackText = $"AI 正在识读答案卷「{Path.GetFileName(path)}」的答案、分值与预览图…";
        editor.StatusText = editor.AnswerSheetFeedbackText;

        var result = await GradingAnswerSheetImporter
            .ImportWithDetailsAsync(path, template!, engine, token)
            .ConfigureAwait(true);

        if (result.PageJpegs.Count > 0)
            editor.ApplyAnswerSheetPreviewPages(result.PageJpegs, Path.GetFileName(path));

        var rows = GradingAnswerSheetImporter.BuildConfirmationRows(template!, result.Answers, result.Scores);
        editor.BeginImportConfirmation(rows);
        editor.AnswerSheetFeedbackText = $"已读到 {result.Answers.Count} 题答案"
            + (result.Scores.Count > 0 ? $"与 {result.Scores.Count} 题分值" : string.Empty)
            + "，请在下方「答案卷确认」核对后点「写入作业」。";

        bool confirmed;
        IReadOnlyDictionary<string, string> confirmedAnswers;
        IReadOnlyDictionary<string, double> confirmedScores;
        try
        {
            confirmed = await editor.WaitForImportConfirmationAsync().ConfigureAwait(true);
            // 必须在清空确认列表之前收集答案与分值：EndImportConfirmation 会把 ImportRows 清掉。
            confirmedAnswers = editor.CollectImportedAnswers();
            confirmedScores = editor.CollectImportedScores();
        }
        finally
        {
            editor.EndImportConfirmation();
        }

        if (!confirmed)
        {
            const string msg = "已取消答案卷写入，作业信息保持原样。";
            editor.AnswerSheetFeedbackText = msg;
            editor.StatusText = msg;
            return ImportOutcome.Cancelled;
        }

        var applied = GradingAnswerSheetImporter.ApplyAnswers(template!, confirmedAnswers, confirmedScores);
        editor.ApplyImportedAnswers(applied);
        if (!editor.SaveTemplate())
        {
            editor.AnswerSheetFeedbackText = editor.StatusText;
            return ImportOutcome.SaveFailed;
        }

        var doneMsg = $"答案卷已导入并写入作业「{editor.Name}」。";
        editor.AnswerSheetFeedbackText = doneMsg;
        editor.StatusText = doneMsg;
        return ImportOutcome.Saved;
    }
}
