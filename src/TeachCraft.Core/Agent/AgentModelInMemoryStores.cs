namespace TeachCraft.Core.Agent;

/// <summary>走查与测试用：模型连接设置只在内存里读写，不碰本机文件。</summary>
public sealed class InMemoryAgentModelSettingsStore : IAgentModelSettingsStore
{
    private AgentModelSettings? _settings;
    private string? _nextFailure;

    public InMemoryAgentModelSettingsStore(AgentModelSettings? initial = null) => _settings = initial;

    public string RootDirectory => "走查 · 内存设置";

    public string? LastError { get; private set; }

    public AgentModelSettingsLoadResult Load() => new(_settings ?? AgentModelSettings.Default, null);

    public bool Save(AgentModelSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (_nextFailure is not null)
        {
            LastError = _nextFailure;
            _nextFailure = null;
            return false;
        }

        _settings = settings;
        LastError = null;
        return true;
    }

    public void FailNextSave(string message) => _nextFailure = message;
}

/// <summary>走查与测试用：密钥只在内存里，不落盘、不加密。</summary>
public sealed class InMemoryAgentSecretStore : IAgentSecretStore
{
    private string? _key;
    private string? _nextFailure;

    public InMemoryAgentSecretStore(string? initial = null) => _key = initial;

    public string RootDirectory => "走查 · 内存密钥";

    public string? LastError { get; private set; }

    public bool HasKey => !string.IsNullOrEmpty(_key);

    public string? Load() => HasKey ? _key : null;

    public bool Save(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            LastError = "密钥不能为空。";
            return false;
        }

        if (_nextFailure is not null)
        {
            LastError = _nextFailure;
            _nextFailure = null;
            return false;
        }

        _key = apiKey;
        LastError = null;
        return true;
    }

    public bool Clear()
    {
        _key = null;
        LastError = null;
        return true;
    }

    public void FailNextSave(string message) => _nextFailure = message;
}
