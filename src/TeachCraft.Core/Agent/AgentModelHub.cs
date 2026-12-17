namespace TeachCraft.Core.Agent;

/// <summary>内置 OpenAI 兼容供应商预设；纯静态目录，选中仅填入本机输入框，不发起任何网络请求。</summary>
public sealed record AgentProviderPreset(
    string Key,
    string Name,
    string DefaultBaseUrl,
    IReadOnlyList<string> SuggestedModels,
    string Note);

public static class AgentProviderPresets
{
    public static IReadOnlyList<AgentProviderPreset> All { get; } =
    [
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1",
            ["deepseek-chat", "deepseek-reasoner"], "通用对话与推理模型"),
        new("openai", "OpenAI", "https://api.openai.com/v1",
            ["gpt-4o", "gpt-4o-mini", "o3-mini"], "OpenAI 官方或兼容代理"),
        new("dashscope", "通义千问", "https://dashscope.aliyuncs.com/compatible-mode/v1",
            ["qwen-plus", "qwen-turbo", "qwen-max"], "阿里云百炼 OpenAI 兼容模式"),
        new("zhipu", "智谱 BigModel", "https://open.bigmodel.cn/api/paas/v4",
            ["glm-4-plus", "glm-4-flash"], "智谱开放平台 v4 接口"),
        new("moonshot", "Kimi / Moonshot", "https://api.moonshot.cn/v1",
            ["moonshot-v1-8k", "moonshot-v1-32k"], "月之暗面长文本接口"),
        new("ollama", "Ollama (本机)", "http://localhost:11434/v1",
            ["qwen2.5:7b", "llama3.2", "deepseek-r1:7b"], "本机 Ollama OpenAI 兼容端口"),
        new("custom", "自定义", string.Empty,
            [], "任意 OpenAI 兼容 /chat/completions 服务"),
    ];

    public static AgentProviderPreset Find(string? key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) ?? All[^1];
}

/// <summary>模型思考程度可选值；留空由服务端默认决定。</summary>
public sealed record AgentReasoningEffortOption(string Key, string Label);

public static class AgentReasoningEfforts
{
    public static IReadOnlyList<AgentReasoningEffortOption> All { get; } =
    [
        new("", "默认"),
        new("low", "低"),
        new("medium", "中"),
        new("high", "高"),
        new("xhigh", "超高"),
        new("max", "极限"),
    ];

    public static string Format(string? key)
    {
        var clean = NormalizeKey(key);
        if (clean.Length == 0)
            return string.IsNullOrWhiteSpace(key) ? "默认" : (key ?? string.Empty).Trim().ToLowerInvariant();
        return All.FirstOrDefault(o => string.Equals(o.Key, clean, StringComparison.Ordinal))?.Label ?? clean;
    }

    public static string NormalizeKey(string? key)
    {
        var clean = (key ?? string.Empty).Trim().ToLowerInvariant();
        // 旧档位 minimal 已下线：老 model-hub.json 里存的值按最低一档「低」读入，不静默退回默认。
        if (clean == "minimal") return "low";
        return All.Any(o => string.Equals(o.Key, clean, StringComparison.Ordinal)) ? clean : string.Empty;
    }
}

/// <summary>模型上下文窗口长度预设；留空由服务端默认决定。</summary>
public sealed record AgentContextLengthOption(int? Tokens, string Label);

public static class AgentContextLengthPresets
{
    public static IReadOnlyList<AgentContextLengthOption> All { get; } =
    [
        new(null, "默认"),
        new(64_000, "64k"),
        new(128_000, "128k"),
        new(256_000, "256k"),
        new(512_000, "512k"),
        new(1_000_000, "1M"),
        new(2_000_000, "2M"),
    ];

    public static string Format(int? tokens)
    {
        if (tokens is not { } v || v <= 0) return "默认";
        if (v >= 1_000_000 && v % 1_000_000 == 0) return $"{v / 1_000_000}M";
        if (v >= 1_000_000) return $"{v / 1_000_000.0:0.#}M";
        if (v >= 1_000 && v % 1_000 == 0) return $"{v / 1_000}k";
        return v.ToString();
    }
}

/// <summary>供应商配置下的一个可选模型；支持备注、独立思考程度、上下文长度与最大输出长度。</summary>
public sealed record AgentConfiguredModel(
    string Id,
    string Note = "",
    string ReasoningEffort = "",
    int? ContextLengthTokens = null,
    int? MaxOutputTokens = null)
{
    public AgentConfiguredModel Normalized() => new(
        (Id ?? string.Empty).Trim(),
        (Note ?? string.Empty).Trim(),
        AgentReasoningEfforts.NormalizeKey(ReasoningEffort),
        ContextLengthTokens is { } tokens && tokens > 0 ? Math.Clamp(tokens, 1_000, 10_000_000) : null,
        MaxOutputTokens is { } maxOut && maxOut > 0 ? Math.Clamp(maxOut, 16, 1_000_000) : null);

    public string FormatSpecSummary()
    {
        var hasEffort = !string.IsNullOrEmpty(ReasoningEffort);
        var hasCtx = ContextLengthTokens is > 0;
        var hasMaxOut = MaxOutputTokens is > 0;
        if (!hasEffort && !hasCtx && !hasMaxOut) return string.Empty;

        var parts = new List<string>(3);
        if (hasEffort) parts.Add($"思考:{AgentReasoningEfforts.Format(ReasoningEffort)}");
        if (hasCtx) parts.Add(AgentContextLengthPresets.Format(ContextLengthTokens));
        if (hasMaxOut) parts.Add($"上限:{MaxOutputTokens}tok");
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// 一套供应商档案（仿 CC Switch 多配置切换）：含名称、接口地址、模型列表、主对话模型与子代理模型。
/// 密钥绝不写入这里，按 Profile Id 单独走加密存储。
/// </summary>
public sealed record AgentProviderProfile(
    Guid Id,
    string Name,
    string PresetKey,
    string BaseUrl,
    IReadOnlyList<AgentConfiguredModel> Models,
    string ActiveModel,
    string SubagentModel,
    int TimeoutSeconds,
    DateTimeOffset UpdatedAt)
{
    public static AgentProviderProfile Create(
        string name,
        string presetKey,
        string baseUrl,
        IEnumerable<string>? models = null,
        string? activeModel = null,
        string? subagentModel = null,
        int timeoutSeconds = AgentModelSettings.DefaultTimeoutSeconds,
        DateTimeOffset? now = null)
    {
        var list = (models ?? [])
            .Select(m => new AgentConfiguredModel(m))
            .ToArray();
        var primary = !string.IsNullOrWhiteSpace(activeModel)
            ? activeModel.Trim()
            : list.FirstOrDefault()?.Id ?? string.Empty;

        return new AgentProviderProfile(
            Guid.NewGuid(),
            name,
            presetKey,
            baseUrl,
            list,
            primary,
            subagentModel ?? string.Empty,
            timeoutSeconds,
            now ?? DateTimeOffset.Now).Normalized();
    }

    public static AgentProviderProfile CreateFromPreset(
        AgentProviderPreset preset,
        string? customName = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return Create(
            string.IsNullOrWhiteSpace(customName) ? preset.Name : customName.Trim(),
            preset.Key,
            preset.DefaultBaseUrl,
            preset.SuggestedModels,
            preset.SuggestedModels.FirstOrDefault(),
            subagentModel: string.Empty,
            now: now);
    }

    /// <summary>子代理实际使用的模型：未单独指定时跟随当前主对话模型。</summary>
    public string EffectiveSubagentModel =>
        !string.IsNullOrWhiteSpace(SubagentModel) ? SubagentModel.Trim() : ActiveModel.Trim();

    public AgentConfiguredModel? FindModel(string? modelId)
    {
        var trimmed = (modelId ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        return Models.FirstOrDefault(m => string.Equals(m.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public AgentConfiguredModel? ActiveModelSpec => FindModel(ActiveModel);

    public string? ActiveReasoningEffort =>
        ActiveModelSpec is { ReasoningEffort.Length: > 0 } m ? m.ReasoningEffort : null;

    public int? ActiveContextLengthTokens => ActiveModelSpec?.ContextLengthTokens;

    public string? SubagentReasoningEffort =>
        FindModel(EffectiveSubagentModel) is { ReasoningEffort.Length: > 0 } m ? m.ReasoningEffort : null;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ActiveModel);

    public AgentProviderProfile Normalized()
    {
        var url = (BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        var active = (ActiveModel ?? string.Empty).Trim();
        var subagent = (SubagentModel ?? string.Empty).Trim();
        var preset = (PresetKey ?? string.Empty).Trim();
        if (preset.Length == 0) preset = "custom";

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedModels = new List<AgentConfiguredModel>();
        foreach (var item in Models ?? [])
        {
            if (item is null) continue;
            var clean = item.Normalized();
            if (clean.Id.Length == 0 || !seen.Add(clean.Id)) continue;
            normalizedModels.Add(clean);
        }

        if (active.Length > 0 && seen.Add(active))
            normalizedModels.Insert(0, new AgentConfiguredModel(active));
        else if (active.Length == 0 && normalizedModels.Count > 0)
            active = normalizedModels[0].Id;

        if (subagent.Length > 0 && seen.Add(subagent))
            normalizedModels.Add(new AgentConfiguredModel(subagent));

        var name = (Name ?? string.Empty).Trim();
        if (name.Length == 0)
            name = AgentProviderPresets.Find(preset).Name;

        return this with
        {
            Name = name,
            PresetKey = preset,
            BaseUrl = url,
            Models = normalizedModels,
            ActiveModel = active,
            SubagentModel = subagent,
            TimeoutSeconds = Math.Clamp(
                TimeoutSeconds,
                AgentModelSettings.MinTimeoutSeconds,
                AgentModelSettings.MaxTimeoutSeconds),
        };
    }
}

/// <summary>
/// 知微 Agent 模型与子代理调度中心配置（不含 API Key）。
/// 落盘在 %LOCALAPPDATA%\TeachCraft\Agent\model-hub.json，并与旧版 model-settings.json 保持双向同步。
/// </summary>
public sealed record AgentModelHubConfig(
    int SchemaVersion,
    bool Enabled,
    bool SendContext,
    Guid? ActiveProfileId,
    IReadOnlyList<AgentProviderProfile> Profiles,
    int SubagentConcurrencyLimit,
    int ContextTurnLimit,
    double? Temperature,
    string SystemPromptAppendix,
    bool ShareAppSummaries = false)
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultSubagentConcurrency = 3;
    public const int MinSubagentConcurrency = 1;
    public const int MaxSubagentConcurrency = 12;

    public const int DefaultContextTurnLimit = 10;
    public const int MinContextTurnLimit = 2;
    public const int MaxContextTurnLimit = 30;

    public const double MinTemperature = 0.0;
    public const double MaxTemperature = 1.5;
    public const double DefaultTemperature = 0.7;

    public static AgentModelHubConfig Default { get; } = CreateDefault();

    public static AgentModelHubConfig CreateDefault(DateTimeOffset? now = null)
    {
        var profile = AgentProviderProfile.Create("默认配置", "custom", string.Empty, now: now);
        return new AgentModelHubConfig(
            CurrentSchemaVersion,
            Enabled: false,
            SendContext: false,
            ActiveProfileId: profile.Id,
            Profiles: [profile],
            SubagentConcurrencyLimit: DefaultSubagentConcurrency,
            ContextTurnLimit: DefaultContextTurnLimit,
            Temperature: null,
            SystemPromptAppendix: string.Empty,
            ShareAppSummaries: false);
    }

    public AgentProviderProfile? ActiveProfile =>
        Profiles.FirstOrDefault(p => p.Id == ActiveProfileId) ?? Profiles.FirstOrDefault();

    public AgentModelHubConfig Normalized()
    {
        var normalizedProfiles = (Profiles ?? [])
            .Where(p => p is not null)
            .Select(p => p.Normalized())
            .GroupBy(p => p.Id)
            .Select(g => g.First())
            .ToArray();

        if (normalizedProfiles.Length == 0)
            normalizedProfiles = [AgentProviderProfile.Create("默认配置", "custom", string.Empty)];

        var activeId = normalizedProfiles.Any(p => p.Id == ActiveProfileId)
            ? ActiveProfileId
            : normalizedProfiles[0].Id;

        double? temp = Temperature is { } t
            ? Math.Round(Math.Clamp(t, MinTemperature, MaxTemperature), 2)
            : null;

        return this with
        {
            SchemaVersion = CurrentSchemaVersion,
            ActiveProfileId = activeId,
            Profiles = normalizedProfiles,
            SubagentConcurrencyLimit = Math.Clamp(
                SubagentConcurrencyLimit, MinSubagentConcurrency, MaxSubagentConcurrency),
            ContextTurnLimit = Math.Clamp(ContextTurnLimit, MinContextTurnLimit, MaxContextTurnLimit),
            Temperature = temp,
            SystemPromptAppendix = (SystemPromptAppendix ?? string.Empty).Trim(),
        };
    }

    /// <summary>同步投影为单档案兼容结构，供旧版读取与契约验证使用。</summary>
    public AgentModelSettings ToLegacySettings()
    {
        var active = ActiveProfile;
        return new AgentModelSettings(
            Enabled,
            active?.BaseUrl ?? string.Empty,
            active?.ActiveModel ?? string.Empty,
            SendContext,
            active?.TimeoutSeconds ?? AgentModelSettings.DefaultTimeoutSeconds).Normalized();
    }

    /// <summary>从旧版 model-settings.json 升级为多配置中心；保留原有地址、模型与开关。</summary>
    public static AgentModelHubConfig BootstrapFromLegacy(AgentModelSettings legacy, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        var clean = legacy.Normalized();
        var models = string.IsNullOrWhiteSpace(clean.Model)
            ? Array.Empty<string>()
            : new[] { clean.Model };
        var preset = DetectPresetKey(clean.BaseUrl);
        var profile = AgentProviderProfile.Create(
            preset == "custom" ? "默认配置" : AgentProviderPresets.Find(preset).Name,
            preset,
            clean.BaseUrl,
            models,
            clean.Model,
            subagentModel: string.Empty,
            clean.TimeoutSeconds,
            now);

        return new AgentModelHubConfig(
            CurrentSchemaVersion,
            clean.Enabled,
            clean.SendContext,
            profile.Id,
            [profile],
            DefaultSubagentConcurrency,
            DefaultContextTurnLimit,
            Temperature: null,
            SystemPromptAppendix: string.Empty,
            ShareAppSummaries: false).Normalized();
    }

    private static string DetectPresetKey(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return "custom";
        foreach (var preset in AgentProviderPresets.All)
        {
            if (preset.DefaultBaseUrl.Length > 0 &&
                baseUrl.Contains(preset.DefaultBaseUrl.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase))
            {
                return preset.Key;
            }
        }

        return "custom";
    }
}
