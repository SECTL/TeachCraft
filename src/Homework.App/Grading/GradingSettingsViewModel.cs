using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;

namespace Homework.App.Grading;

/// <summary>
/// 批改设置编辑（todo 31：落在「识别工具」inspector-section，不另建设置窗口）。
/// 必填四项：启用开关 / 接口地址 / 模型 / API key（界面以掩码显示，永不回显明文、不写日志）；
/// 另暴露云存档开关——没有它，云存档入口永远置灰，「显式存档」就无从谈起。
/// 落盘只走 <see cref="IHomeworkGradingSettingsStore.TrySave"/>：信封与 fail-closed 语义都在存储层，
/// 这里不缓存第二份、不改写、失败时如实报告且不回调宿主刷新。
/// </summary>
public sealed class GradingSettingsViewModel : ObservableObject
{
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

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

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
        StatusText = _loaded.Enabled
            ? "批改已启用；改动后记得保存。"
            : "批改默认关闭；打开开关前不会发出任何请求。";
    }

    /// <summary>
    /// 只写界面暴露的字段；复核模式 / 批改前确认等其余设置保持盘上原值。
    /// 保存失败（目录不可写、凭据保护失败）时返回 false 且不回调宿主刷新——界面不假装保存成功。
    /// </summary>
    public bool Save()
    {
        var candidate = _loaded with
        {
            Enabled = Enabled,
            AiMatchingEnabled = AiMatchingEnabled,
            CloudArchiveEnabled = CloudArchiveEnabled,
            BaseUrl = (BaseUrl ?? string.Empty).Trim(),
            Model = (Model ?? string.Empty).Trim(),
            ApiKey = ApiKey ?? string.Empty,
        };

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
}
