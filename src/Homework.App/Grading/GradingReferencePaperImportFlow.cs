using Homework.Core.Grading;

namespace Homework.App.Grading;

/// <summary>
/// 原试卷识读编排（答题卡模式）：选原试卷图片/PDF → 校验 → 经唯一装配点取读图引擎 → 合并回布置作业草稿。
/// 未开启 AI / 接口未配置时提示可用手填方案，不抛未授权错误、不触碰学生作业页。
/// </summary>
public sealed class GradingReferencePaperImportFlow
{
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly bool _isWalkthrough;
    private readonly Func<Task<IReadOnlyList<string>>> _pickReferenceFilesAsync;
    private readonly IReferencePaperReader? _readerOverride;

    public GradingReferencePaperImportFlow(
        IHomeworkGradingSettingsStore settingsStore,
        bool isWalkthrough,
        Func<Task<IReadOnlyList<string>>> pickReferenceFilesAsync,
        IReferencePaperReader? readerOverride = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _pickReferenceFilesAsync = pickReferenceFilesAsync
            ?? throw new ArgumentNullException(nameof(pickReferenceFilesAsync));
        _isWalkthrough = isWalkthrough;
        _readerOverride = readerOverride;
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

        var paths = await _pickReferenceFilesAsync().ConfigureAwait(true);
        if (paths is null || paths.Count == 0)
        {
            editor.StatusText = "已取消选择原试卷。";
            return ReferenceImportOutcome.NoFile;
        }

        GradingReferencePaperImporter.ValidateReferenceFiles(paths);

        var reader = _readerOverride
            ?? HomeworkGradingWiring.CreateReferencePaperReader(_isWalkthrough, _settingsStore.Load());
        if (reader is NoopGradingEngine)
        {
            editor.StatusText = "尚未在「批改设置」启用 AI 接口，暂不能自动识读原卷；你仍可直接在右侧填写原卷背景与每题题面/答案。";
            return ReferenceImportOutcome.NotConfigured;
        }

        var hintIds = editor.Questions.Select(q => q.Id).ToArray();
        var extraction = await GradingReferencePaperImporter
            .ImportAsync(paths, hintIds, reader, token, editor.WorkMode, editor.DictationTopic)
            .ConfigureAwait(true);

        var displayName = paths.Count == 1
            ? Path.GetFileName(paths[0])
            : $"{Path.GetFileName(paths[0])} 等 {paths.Count} 个文件";
        editor.ApplyReferenceExtraction(extraction, displayName);
        return ReferenceImportOutcome.Imported;
    }
}
