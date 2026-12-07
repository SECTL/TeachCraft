using Homework.Core.Grading;

namespace Homework.App.Grading;

/// <summary>
/// 答案卷导入编排（todo 31 的入口回调）：选文件 → 校验 → 引擎读取 → 确认列表 → 写回模板 → 保存。
/// 生产路径的引擎一律经 <see cref="HomeworkGradingWiring.Create"/> 装配（走查 / 未启用 → Noop）；
/// 走查与测试可注入假引擎与假选文件回调，让端到端流程零网络。
/// 校验与导入抛出的 <see cref="HomeworkException"/> 交由宿主的回调包装翻译成可读状态，这里不吞。
/// </summary>
public sealed class GradingAnswerSheetImportFlow
{
    private readonly IHomeworkGradingSettingsStore _settingsStore;
    private readonly bool _isWalkthrough;
    private readonly Func<Task<string?>> _pickAnswerSheetAsync;
    private readonly IGradingEngine? _engineOverride;

    public GradingAnswerSheetImportFlow(
        IHomeworkGradingSettingsStore settingsStore,
        bool isWalkthrough,
        Func<Task<string?>> pickAnswerSheetAsync,
        IGradingEngine? engineOverride = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _pickAnswerSheetAsync = pickAnswerSheetAsync
            ?? throw new ArgumentNullException(nameof(pickAnswerSheetAsync));
        _isWalkthrough = isWalkthrough;
        _engineOverride = engineOverride;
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
    /// 跑完一次答案卷导入。没有选文件只提示不报错；引擎读取抛出的异常原样上抛，
    /// 由编辑器 VM 的回调包装统一翻译成状态文案。
    /// </summary>
    public async Task<ImportOutcome> RunAsync(
        GradingTemplateViewModel editor, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(editor);

        if (!editor.TryBuildTemplateForImport(out var template, out var error))
        {
            editor.StatusText = error ?? "请先框选题目区域，再导入答案卷。";
            return ImportOutcome.InvalidDraft;
        }

        var path = await _pickAnswerSheetAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path))
        {
            editor.StatusText = "未选择答案卷，本次导入已取消。";
            return ImportOutcome.NoFile;
        }

        GradingAnswerSheetImporter.ValidateSourceFiles([path]);

        var engine = _engineOverride
                     ?? HomeworkGradingWiring.Create(_isWalkthrough, _settingsStore.Load());
        var answers = await GradingAnswerSheetImporter
            .ImportAsync(path, template!, engine, token)
            .ConfigureAwait(true);

        var rows = GradingAnswerSheetImporter.BuildConfirmationRows(template!, answers);
        editor.BeginImportConfirmation(rows);
        bool confirmed;
        IReadOnlyDictionary<string, string> confirmedAnswers;
        try
        {
            confirmed = await editor.WaitForImportConfirmationAsync().ConfigureAwait(true);
            // 必须在清空确认列表之前收集答案：EndImportConfirmation 会把 ImportRows 清掉。
            confirmedAnswers = editor.CollectImportedAnswers();
        }
        finally
        {
            editor.EndImportConfirmation();
        }

        if (!confirmed)
        {
            editor.StatusText = "已取消答案卷写入，作业信息保持原样。";
            return ImportOutcome.Cancelled;
        }

        var applied = GradingAnswerSheetImporter.ApplyAnswers(template!, confirmedAnswers);
        editor.ApplyImportedAnswers(applied);
        if (!editor.SaveTemplate())
            return ImportOutcome.SaveFailed;

        editor.StatusText = $"答案卷已导入并写入作业「{editor.Name}」。";
        return ImportOutcome.Saved;
    }
}
