using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;

namespace Homework.App.Grading;

/// <summary>请求单位下拉的一个选项：枚举值 + 中文显示名。</summary>
public sealed record GradingBatchUnitOption(GradingBatchUnit Unit, string Name)
{
    public override string ToString() => Name;
}

/// <summary>并行检测的结论：检测结果、是否已写回设置与给用户看的状态文案。</summary>
public sealed record GradingProbeOutcome(int? MaxWorking, string? Reason, string StatusText, bool Saved);

/// <summary>
/// 批改设置编辑（todo 31：落在「识别工具」inspector-section，不另建设置窗口）。
/// 必填四项：启用开关 / 接口地址 / 模型 / API key（界面以掩码显示，永不回显明文、不写日志）；
/// 另暴露云存档开关——没有它，云存档入口永远置灰，「显式存档」就无从谈起。
/// 批量参数（todo 39）：请求单位、每 X 个单位一组、最高并行数，随同一份信封落盘。
/// 落盘只走 <see cref="IHomeworkGradingSettingsStore.TrySave"/>：信封与 fail-closed 语义都在存储层，
/// 这里不缓存第二份、不改写、失败时如实报告且不回调宿主刷新。
/// </summary>
public sealed class GradingSettingsViewModel : ObservableObject
{
    private const int ProbeImageSize = 32;

    /// <summary>请求单位下拉的固定三项：每道题（默认）/ 每页 / 每份试卷。</summary>
    public static IReadOnlyList<GradingBatchUnitOption> BatchUnitOptions { get; } =
    [
        new(GradingBatchUnit.Question, "每道题"),
        new(GradingBatchUnit.Page, "每页"),
        new(GradingBatchUnit.Paper, "每份试卷"),
    ];

    private readonly IHomeworkGradingSettingsStore _store;
    private readonly Action? _onSaved;
    private HomeworkGradingSettings _loaded = HomeworkGradingSettings.Default;
    private bool _enabled;
    private bool _aiMatchingEnabled;
    private bool _cloudArchiveEnabled;
    private string _baseUrl = string.Empty;
    private string _model = string.Empty;
    private string _apiKey = string.Empty;
    private string _statusText = string.Empty;
    private GradingBatchUnitOption _selectedUnit = BatchUnitOptions[0];
    private int _batchSize = 1;
    private int _maxParallelism = 1;
    private int _timeoutSeconds = HomeworkGradingSettings.DefaultTimeoutSeconds;
    private string _effort = string.Empty;

    public GradingSettingsViewModel(IHomeworkGradingSettingsStore store, Action? onSaved = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onSaved = onSaved;
    }

    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    /// <summary>AI 匹配开关：与 AI 批改共用接口地址 / 模型 / key，但默认独立关闭；
    /// 开着也只发送老师框选的姓名 / 学号裁片，不发整页。</summary>
    public bool AiMatchingEnabled
    {
        get => _aiMatchingEnabled;
        set => SetProperty(ref _aiMatchingEnabled, value);
    }

    /// <summary>云存档开关：与 <see cref="CloudArchivePolicy.CanExport"/> 的设置位同源。</summary>
    public bool CloudArchiveEnabled
    {
        get => _cloudArchiveEnabled;
        set => SetProperty(ref _cloudArchiveEnabled, value);
    }

    public string BaseUrl
    {
        get => _baseUrl;
        set => SetProperty(ref _baseUrl, value);
    }

    public string Model
    {
        get => _model;
        set => SetProperty(ref _model, value);
    }

    /// <summary>只进掩码输入框与存储层；不进状态文案、不进任何日志。</summary>
    public string ApiKey
    {
        get => _apiKey;
        set => SetProperty(ref _apiKey, value);
    }

    /// <summary>请求单位：每道题（默认）/ 每页 / 每份试卷合一个 AI 请求。</summary>
    public GradingBatchUnitOption SelectedUnit
    {
        get => _selectedUnit;
        set
        {
            if (SetProperty(ref _selectedUnit, value))
                OnPropertyChanged(nameof(BatchSizeLabel));
        }
    }

    /// <summary>每 X 个请求单位一组（1–50）：标签文字随请求单位变化。</summary>
    public int BatchSize
    {
        get => _batchSize;
        set
        {
            if (SetProperty(ref _batchSize, Math.Clamp(
                    value, HomeworkGradingSettings.BatchSizeMin, HomeworkGradingSettings.BatchSizeMax)))
                OnPropertyChanged(nameof(BatchSizeLabel));
        }
    }

    /// <summary>最高并行数（1–200，默认 1）：同时在飞的批量请求数上限。</summary>
    public int MaxParallelism
    {
        get => _maxParallelism;
        set => SetProperty(ref _maxParallelism, Math.Clamp(
            value, HomeworkGradingSettings.MaxParallelismMin, HomeworkGradingSettings.MaxParallelismMax));
    }

    /// <summary>单次 AI 请求超时上限（15–600 秒，默认 180 秒）。</summary>
    public int TimeoutSeconds
    {
        get => _timeoutSeconds;
        set => SetProperty(ref _timeoutSeconds, Math.Clamp(
            value, HomeworkGradingSettings.TimeoutSecondsMin, HomeworkGradingSettings.TimeoutSecondsMax));
    }

    /// <summary>思考强度（low / medium / high / max）；留空由服务端决定，请求体不携带 effort 键。</summary>
    public string Effort
    {
        get => _effort;
        set => SetProperty(ref _effort, value);
    }

    /// <summary>「每 X 个请求一组」的标签：按请求单位显示对应的量词。</summary>
    public string BatchSizeLabel => SelectedUnit.Unit switch
    {
        GradingBatchUnit.Page => $"每 {BatchSize} 页一个 AI",
        GradingBatchUnit.Paper => $"每 {BatchSize} 份试卷一个 AI",
        _ => $"每 {BatchSize} 道题一个 AI",
    };

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>宿主把探测等外部结论写进面板状态；不改任何字段。</summary>
    public void ShowStatus(string text) => StatusText = text;

    /// <summary>每次展开都重读本机设置：以盘上最新为准，不做跨窗口缓存。</summary>
    public void Load()
    {
        _loaded = _store.Load();
        Enabled = _loaded.Enabled;
        AiMatchingEnabled = _loaded.AiMatchingEnabled;
        CloudArchiveEnabled = _loaded.CloudArchiveEnabled;
        BaseUrl = _loaded.BaseUrl;
        Model = _loaded.Model;
        ApiKey = _loaded.ApiKey;
        SelectedUnit = BatchUnitOptions.FirstOrDefault(o => o.Unit == _loaded.BatchUnit) ?? BatchUnitOptions[0];
        BatchSize = _loaded.BatchSize;
        MaxParallelism = _loaded.MaxParallelism;
        TimeoutSeconds = _loaded.Normalized().TimeoutSeconds;
        Effort = _loaded.Effort;
        StatusText = _loaded.Enabled
            ? "批改已启用；改动后记得保存。"
            : "批改默认关闭；打开开关前不会发出任何请求。";
    }

    /// <summary>按当前界面值构造候选设置；探测与保存共用同一份口径。</summary>
    private HomeworkGradingSettings CurrentCandidate() => _loaded with
    {
        Enabled = Enabled,
        AiMatchingEnabled = AiMatchingEnabled,
        CloudArchiveEnabled = CloudArchiveEnabled,
        BaseUrl = (BaseUrl ?? string.Empty).Trim(),
        Model = (Model ?? string.Empty).Trim(),
        ApiKey = ApiKey ?? string.Empty,
        BatchUnit = SelectedUnit.Unit,
        BatchSize = Math.Clamp(BatchSize, HomeworkGradingSettings.BatchSizeMin, HomeworkGradingSettings.BatchSizeMax),
        MaxParallelism = Math.Clamp(
            MaxParallelism, HomeworkGradingSettings.MaxParallelismMin, HomeworkGradingSettings.MaxParallelismMax),
        TimeoutSeconds = Math.Clamp(
            TimeoutSeconds, HomeworkGradingSettings.TimeoutSecondsMin, HomeworkGradingSettings.TimeoutSecondsMax),
        Effort = (Effort ?? string.Empty).Trim(),
    };

    /// <summary>
    /// 只写界面暴露的字段；复核模式 / 批改前确认等其余设置保持盘上原值。
    /// 保存失败（目录不可写、凭据保护失败）时返回 false 且不回调宿主刷新——界面不假装保存成功。
    /// </summary>
    public bool Save()
    {
        var candidate = CurrentCandidate();

        if (!_store.TrySave(candidate))
        {
            StatusText = _store.LastError ?? "保存批改设置失败，请检查本机目录是否可写。";
            return false;
        }

        StatusText = candidate.Enabled
            ? "批改设置已保存：下一次「AI 批改」按新设置运行。"
            : "批改设置已保存：开关保持关闭，不会发出任何请求。";
        _onSaved?.Invoke();
        return true;
    }

    /// <summary>
    /// 自动检测并行上限（todo 39）：先按门禁拒绝（走查 / 未启用 / 连接信息不全——零请求），
    /// 再经 <see cref="GradingParallelismProbe.ProbeAsync"/> 逐级并发发送最小请求
    /// （32×32 占位图 + 无关题面，绝不含真实页面），结果写回「最高并行数」并保存。
    /// 鉴权拒绝原样外抛，由宿主如实报错。
    /// </summary>
    public async Task<GradingProbeOutcome> RunProbeAsync(
        Func<IGradingEngine> engineFactory, bool isWalkthrough, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(engineFactory);
        return await RunProbeCoreAsync(
            isWalkthrough,
            () =>
            {
                var engine = engineFactory();
                var question = new GradingQuestion(
                    "0", "并行探测", new NormalizedRect(0, 0, 1, 1), null, 0d);
                return (_, probeToken) =>
                {
                    using var crop = new SKBitmap(ProbeImageSize, ProbeImageSize);
                    return engine.GradeAsync(crop, question, GradingAnswerSource.AiSolved, probeToken);
                };
            },
            token).ConfigureAwait(false);
    }

    /// <summary>仅启用了「启用 AI 匹配」而未打开「启用 AI 批改」时，通过名单读取口执行同一并行上限探测。</summary>
    public async Task<GradingProbeOutcome> RunProbeAsync(
        Func<IRosterMatchReader> readerFactory, bool isWalkthrough, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(readerFactory);
        return await RunProbeCoreAsync(
            isWalkthrough,
            () =>
            {
                var reader = readerFactory();
                return (_, probeToken) =>
                {
                    using var crop = new SKBitmap(ProbeImageSize, ProbeImageSize);
                    return reader.ReadAsync(crop, probeToken);
                };
            },
            token).ConfigureAwait(false);
    }

    private async Task<GradingProbeOutcome> RunProbeCoreAsync(
        bool isWalkthrough,
        Func<Func<int, CancellationToken, Task>> buildSendLevel,
        CancellationToken token)
    {
        var refusal = GradingProbeGate.Refusal(isWalkthrough, _store.Load());
        if (refusal is not null)
        {
            StatusText = refusal;
            return new GradingProbeOutcome(null, refusal, refusal, Saved: false);
        }

        var sendLevel = buildSendLevel();
        var result = await GradingParallelismProbe.ProbeAsync(
            sendLevel, GradingParallelismProbe.DefaultMax, token).ConfigureAwait(false);

        MaxParallelism = result.MaxWorking;
        var saved = Save();
        var status = saved
            ? (result.Reason is null
                ? $"自动检测完成：最高并行 {result.MaxWorking}，已保存。"
                : $"自动检测完成：最高并行 {result.MaxWorking}，已保存。（{result.Reason}）")
            : $"检测到最高并行 {result.MaxWorking}，但保存失败：{_store.LastError ?? "请检查本机目录是否可写。"}";
        StatusText = status;
        return new GradingProbeOutcome(result.MaxWorking, result.Reason, status, saved);
    }
}
