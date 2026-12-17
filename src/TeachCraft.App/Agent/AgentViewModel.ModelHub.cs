using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

public sealed partial class AgentViewModel
{
    public AgentModelHubConfig ModelHub { get; private set; } = AgentModelHubConfig.Default;

    public AgentModelSettings ModelSettings { get; private set; } = AgentModelSettings.Default;

    public bool HasApiKey { get; private set; }

    /// <summary>只回显末四位（密钥不足四位时只说已保存），绝不回显整把密钥。</summary>
    public string ApiKeyHint { get; private set; } = "尚未保存密钥";

    public string? ModelSettingsError { get; private set; }

    public bool IsModelActive => ModelSettings.IsUsable(HasApiKey);

    public string ActiveProfileName => ModelHub.ActiveProfile?.Name ?? "默认配置";

    public int ProfileCount => ModelHub.Profiles.Count;

    public int SessionModelCount => SessionModelOptions.Count;

    public bool HasSessionModels => SessionModelOptions.Count > 0;

    public bool HasMultipleProfiles => SessionProfileOptions.Count > 1;

    public string EffectiveSubagentModel => ModelHub.ActiveProfile?.EffectiveSubagentModel ?? string.Empty;

    public int SubagentConcurrencyLimit => ModelHub.SubagentConcurrencyLimit;

    public string SubagentSummaryText
    {
        get
        {
            var profile = ModelHub.ActiveProfile;
            var modelLabel = profile is null || string.IsNullOrWhiteSpace(profile.ActiveModel)
                ? "未设模型"
                : string.IsNullOrWhiteSpace(profile.SubagentModel)
                    ? $"跟随主模型 ({profile.ActiveModel})"
                    : profile.SubagentModel;
            return $"子代理：{modelLabel} · 并发上限 {SubagentConcurrencyLimit}";
        }
    }

    public string ActiveModelSpecText => ModelHub.ActiveProfile?.ActiveModelSpec?.FormatSpecSummary() ?? string.Empty;

    public bool HasActiveModelSpec => IsModelActive && !string.IsNullOrWhiteSpace(ActiveModelSpecText);

    public string ModelStatusText => !ModelSettings.Enabled
        ? "本机解析"
        : IsModelActive
            ? $"模型已启用 · {ModelSettings.Model}"
            : "模型未配置完整";

    public string ModelCardTitle => !ModelSettings.Enabled
        ? "本机命令解析"
        : IsModelActive
            ? ModelSettings.Model
            : "模型未配置完整";

    public string ModelCardSubtitle => !ModelSettings.Enabled
        ? "不发起网络请求 · 点击配置"
        : IsModelActive
            ? (string.IsNullOrWhiteSpace(ActiveModelSpecText)
                ? $"{ActiveProfileName} · 并发 {SubagentConcurrencyLimit}"
                : $"{ActiveProfileName} · {ActiveModelSpecText}")
            : "请补全接口地址、模型或密钥";

    public string? GetProfileKeyHint(Guid profileId)
    {
        var key = _profileSecretStore.Load(profileId);
        if (string.IsNullOrEmpty(key) && ModelHub.Profiles.Count == 1 && ModelHub.ActiveProfile?.Id == profileId)
            key = _secretStore.Load();

        if (string.IsNullOrEmpty(key)) return "尚未保存密钥";
        return key.Length <= 4 ? "已保存密钥" : $"已保存 · 末四位 {key[^4..]}";
    }

    public bool HasProfileSavedKey(Guid profileId)
    {
        if (_profileSecretStore.HasKey(profileId)) return true;
        return ModelHub.Profiles.Count == 1
            && ModelHub.ActiveProfile?.Id == profileId
            && !string.IsNullOrEmpty(_secretStore.Load());
    }

    internal string? GetProfileSavedKeyForTest(Guid profileId)
    {
        var key = _profileSecretStore.Load(profileId);
        if (string.IsNullOrEmpty(key) && ModelHub.Profiles.Count == 1 && ModelHub.ActiveProfile?.Id == profileId)
            key = _secretStore.Load();
        return key;
    }

    private string? LoadActiveProfileApiKey()
    {
        var activeProfile = ModelHub.ActiveProfile;
        var key = activeProfile is null ? null : _profileSecretStore.Load(activeProfile.Id);
        if (string.IsNullOrEmpty(key) && ModelHub.Profiles.Count == 1)
            key = _secretStore.Load();
        return key;
    }

    public void ReloadModelSettings()
    {
        var legacyLoaded = _modelSettingsStore.Load();
        var legacy = legacyLoaded.Settings.Normalized();
        var hubLoaded = _modelHubStore.Load();

        ModelHub = hubLoaded.Config is { } loadedHub
            ? loadedHub.Normalized()
            : AgentModelHubConfig.BootstrapFromLegacy(legacy, _now());

        ModelSettings = ModelHub.ToLegacySettings();

        var key = LoadActiveProfileApiKey();
        HasApiKey = !string.IsNullOrEmpty(key);
        ApiKeyHint = !HasApiKey
            ? "尚未保存密钥"
            : key!.Length <= 4 ? "已保存密钥" : $"已保存 · 末四位 {key[^4..]}";

        ModelSettingsError = hubLoaded.Error ?? legacyLoaded.Error ?? _profileSecretStore.LastError ?? _secretStore.LastError;

        RebuildSessionModelOptions();
        RefreshQuickCommands();
        OnPropertyChanged(nameof(ModelHub));
        OnPropertyChanged(nameof(ModelSettings));
        OnPropertyChanged(nameof(HasApiKey));
        OnPropertyChanged(nameof(ApiKeyHint));
        OnPropertyChanged(nameof(ModelSettingsError));
        OnPropertyChanged(nameof(IsModelActive));
        OnPropertyChanged(nameof(ActiveProfileName));
        OnPropertyChanged(nameof(ProfileCount));
        OnPropertyChanged(nameof(SessionModelCount));
        OnPropertyChanged(nameof(HasSessionModels));
        OnPropertyChanged(nameof(HasMultipleProfiles));
        OnPropertyChanged(nameof(EffectiveSubagentModel));
        OnPropertyChanged(nameof(SubagentConcurrencyLimit));
        OnPropertyChanged(nameof(SubagentSummaryText));
        OnPropertyChanged(nameof(ModelStatusText));
        OnPropertyChanged(nameof(ActiveModelSpecText));
        OnPropertyChanged(nameof(HasActiveModelSpec));
        OnPropertyChanged(nameof(ModelCardTitle));
        OnPropertyChanged(nameof(ModelCardSubtitle));
        OnPropertyChanged(nameof(ThreadMetaText));
        OnPropertyChanged(nameof(ConnectionBadgeText));
        OnPropertyChanged(nameof(ComposerModeHintText));
    }

    private void RebuildSessionModelOptions()
    {
        var prevHoveredId = HoveredQuickModel?.Id;
        SessionModelOptions.Clear();
        SessionProfileOptions.Clear();

        var active = ModelHub.ActiveProfile;
        if (active is not null)
        {
            foreach (var model in active.Models)
            {
                var isPrimary = string.Equals(model.Id, active.ActiveModel, StringComparison.OrdinalIgnoreCase);
                var isSub = !string.IsNullOrWhiteSpace(active.SubagentModel)
                    && string.Equals(model.Id, active.SubagentModel, StringComparison.OrdinalIgnoreCase);
                SessionModelOptions.Add(new AgentQuickModelOption(
                    model.Id,
                    model.Note,
                    isPrimary,
                    isSub,
                    model.ReasoningEffort,
                    model.ContextLengthTokens));
            }
        }

        if (!string.IsNullOrWhiteSpace(prevHoveredId))
        {
            HoveredQuickModel = SessionModelOptions.FirstOrDefault(m =>
                string.Equals(m.Id, prevHoveredId, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var profile in ModelHub.Profiles)
        {
            var isActive = active is not null && profile.Id == active.Id;
            SessionProfileOptions.Add(new AgentQuickProfileOption(
                profile.Id,
                profile.Name,
                AgentProviderPresets.Find(profile.PresetKey).Name,
                profile.ActiveModel,
                profile.Models.Count,
                isActive,
                HasProfileSavedKey(profile.Id)));
        }
    }

    /// <summary>在快速切换菜单右侧浮窗修改指定模型的思考程度，立即持久化。</summary>
    public bool UpdateModelReasoningEffort(string modelId, string? reasoningEffort)
    {
        var normalized = AgentReasoningEfforts.NormalizeKey(reasoningEffort);
        return UpdateModelSpec(
            modelId,
            model => model with { ReasoningEffort = normalized },
            $"已设置「{modelId}」思考程度为「{AgentReasoningEfforts.Format(normalized)}」");
    }

    /// <summary>在快速切换菜单右侧浮窗修改指定模型的上下文长度，立即持久化。</summary>
    public bool UpdateModelContextLength(string modelId, int? contextLengthTokens)
    {
        var normalized = contextLengthTokens is > 0 ? contextLengthTokens : null;
        return UpdateModelSpec(
            modelId,
            model => model with { ContextLengthTokens = normalized },
            $"已设置「{modelId}」上下文长度为「{AgentContextLengthPresets.Format(normalized)}」");
    }

    private bool UpdateModelSpec(
        string modelId,
        Func<AgentConfiguredModel, AgentConfiguredModel> mutate,
        string successStatus)
    {
        var trimmed = (modelId ?? string.Empty).Trim();
        if (trimmed.Length == 0 || ModelHub.ActiveProfile is not { } active)
            return false;

        var matched = false;
        var nextModels = active.Models
            .Select(m =>
            {
                if (!string.Equals(m.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                    return m;
                matched = true;
                return mutate(m).Normalized();
            })
            .ToArray();

        if (!matched)
            return false;

        var updatedProfile = (active with { Models = nextModels, UpdatedAt = _now() }).Normalized();
        var nextHub = ModelHub with
        {
            Profiles = ModelHub.Profiles.Select(p => p.Id == updatedProfile.Id ? updatedProfile : p).ToArray(),
        };

        if (!SaveHubAndLegacy(nextHub, out var error))
        {
            ReloadModelSettings();
            SetStatus(error ?? "保存模型规格失败。", error: true);
            return false;
        }

        ReloadModelSettings();
        SetStatus(successStatus);
        return true;
    }

    private static readonly JsonSerializerOptions TraceJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string BuildRoundSpecJson(
        string model,
        string? reasoningEffort,
        int? contextLengthTokens,
        int? maxOutputTokens,
        int messageCount,
        int pinnedMemoryCount,
        int openTaskCount,
        int toolDefinitionCount) =>
        JsonSerializer.Serialize(new
        {
            model,
            reasoning_effort = string.IsNullOrWhiteSpace(reasoningEffort) ? "default" : reasoningEffort,
            context_length = AgentContextLengthPresets.Format(contextLengthTokens),
            max_output_tokens = maxOutputTokens,
            messages = messageCount,
            pinned_memories = pinnedMemoryCount,
            open_tasks = openTaskCount,
            tools_available = toolDefinitionCount,
        }, TraceJsonOptions);

    private static string BuildRoundResultJson(
        int toolCallCount,
        int outputChars,
        long durationMs,
        bool hasReasoning,
        string? finishReason = null) =>
        JsonSerializer.Serialize(new
        {
            tool_calls = toolCallCount,
            output_chars = outputChars,
            duration_ms = Math.Max(0, durationMs),
            has_reasoning = hasReasoning,
            finish_reason = string.IsNullOrWhiteSpace(finishReason) ? "stop" : finishReason,
        }, TraceJsonOptions);

    /// <summary>会话中直接切换当前供应商下的主对话模型，立即持久化。</summary>
    public bool SwitchActiveModel(string modelId)
    {
        var trimmed = (modelId ?? string.Empty).Trim();
        if (trimmed.Length == 0 || ModelHub.ActiveProfile is not { } active)
            return false;

        var updatedProfile = (active with { ActiveModel = trimmed, UpdatedAt = _now() }).Normalized();
        var nextHub = ModelHub with
        {
            Profiles = ModelHub.Profiles.Select(p => p.Id == updatedProfile.Id ? updatedProfile : p).ToArray(),
        };

        if (!SaveHubAndLegacy(nextHub, out var error))
        {
            ReloadModelSettings();
            SetStatus(error ?? "切换模型失败。", error: true);
            return false;
        }

        ReloadModelSettings();
        SetStatus($"已切换主对话模型为「{updatedProfile.ActiveModel}」");
        return true;
    }

    /// <summary>会话中直接切换供应商配置档案，同时同步该档案独立的加密密钥；配置写盘失败时完整回滚。</summary>
    public bool SwitchActiveProfile(Guid profileId)
    {
        var target = ModelHub.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (target is null) return false;

        PreserveLegacyKeyIntoProfileIfNeeded(ModelHub.ActiveProfile?.Id, cleared: false);

        var previousLegacyKey = _secretStore.Load();
        var targetKey = _profileSecretStore.Load(target.Id);
        if (!string.IsNullOrEmpty(targetKey))
        {
            if (!_secretStore.Save(targetKey))
            {
                SetStatus(_secretStore.LastError ?? "同步供应商密钥失败。", error: true);
                return false;
            }
        }
        else if (!_secretStore.Clear())
        {
            SetStatus(_secretStore.LastError ?? "切换供应商时清理旧密钥失败。", error: true);
            return false;
        }

        var nextHub = ModelHub with { ActiveProfileId = target.Id };
        if (!SaveHubAndLegacy(nextHub, out var error))
        {
            RestoreLegacySecret(previousLegacyKey);
            ReloadModelSettings();
            SetStatus(error ?? "切换供应商配置失败。", error: true);
            return false;
        }

        ReloadModelSettings();
        SetStatus($"已切换到「{target.Name}」" + (string.IsNullOrWhiteSpace(target.ActiveModel) ? string.Empty : $" · {target.ActiveModel}"));
        return true;
    }

    /// <summary>快速切换是否启用模型连接。</summary>
    public bool ToggleModelEnabled()
    {
        var nextHub = ModelHub with { Enabled = !ModelHub.Enabled };
        if (!SaveHubAndLegacy(nextHub, out var error))
        {
            ReloadModelSettings();
            SetStatus(error ?? "保存模型开关失败。", error: true);
            return false;
        }

        ReloadModelSettings();
        SetStatus(nextHub.Enabled ? "已启用模型连接" : "已关闭模型连接，Agent 只在本机解析");
        return true;
    }

    /// <summary>
    /// 保存模型连接设置。密钥只在 <paramref name="newApiKey"/> 非空时改写；
    /// <paramref name="clearKey"/> 为真时删除已保存的密钥。任一步失败都回滚并如实返回原因。
    /// </summary>
    public bool SaveModelSettings(AgentModelSettings settings, string? newApiKey, bool clearKey, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        error = null;

        var normalized = settings.Normalized();
        if (!string.IsNullOrWhiteSpace(normalized.BaseUrl)
            && !AgentEndpointPolicy.TryValidateBaseUrl(normalized.BaseUrl, out _, out var urlError))
        {
            error = urlError;
            return false;
        }

        var active = ModelHub.ActiveProfile ?? AgentProviderProfile.Create("默认配置", "custom", string.Empty, now: _now());
        var prevProfileKey = _profileSecretStore.Load(active.Id);
        var prevLegacyKey = _secretStore.Load();

        if (clearKey)
        {
            if (!_profileSecretStore.Clear(active.Id))
            {
                error = _profileSecretStore.LastError ?? "清除密钥失败。";
                return false;
            }
            if (!_secretStore.Clear())
            {
                RestoreProfileSecret(active.Id, prevProfileKey);
                error = _secretStore.LastError ?? "清除密钥失败。";
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            var trimmedKey = newApiKey.Trim();
            if (!_profileSecretStore.Save(active.Id, trimmedKey))
            {
                error = _profileSecretStore.LastError ?? "保存密钥失败。";
                return false;
            }
            if (!_secretStore.Save(trimmedKey))
            {
                RestoreProfileSecret(active.Id, prevProfileKey);
                error = _secretStore.LastError ?? "保存密钥失败。";
                return false;
            }
        }

        var updatedProfile = (active with
        {
            BaseUrl = normalized.BaseUrl,
            ActiveModel = normalized.Model,
            TimeoutSeconds = normalized.TimeoutSeconds,
            UpdatedAt = _now(),
        }).Normalized();

        var profiles = ModelHub.Profiles.Any(p => p.Id == updatedProfile.Id)
            ? ModelHub.Profiles.Select(p => p.Id == updatedProfile.Id ? updatedProfile : p).ToArray()
            : [updatedProfile];

        var nextHub = (ModelHub with
        {
            Enabled = normalized.Enabled,
            SendContext = normalized.SendContext,
            ActiveProfileId = updatedProfile.Id,
            Profiles = profiles,
        }).Normalized();

        if (!SaveHubAndLegacy(nextHub, out error, normalized))
        {
            RestoreProfileSecret(active.Id, prevProfileKey);
            RestoreLegacySecret(prevLegacyKey);
            ReloadModelSettings();
            return false;
        }

        ReloadModelSettings();
        SetStatus(normalized.Enabled ? "模型连接已保存" : "已关闭模型连接，Agent 只在本机解析");
        return true;
    }

    /// <summary>
    /// 从 CC Switch 风格设置页保存完整多供应商、模型列表与子代理调度配置。
    /// 先校验 URL 与配置完整度，密钥变更若途中或落盘失败自动按快照回滚；并清理已移除供应商的孤立密钥文件。
    /// </summary>
    public bool SaveModelHub(
        AgentModelHubConfig config,
        IReadOnlyDictionary<Guid, string?> newProfileKeys,
        IReadOnlySet<Guid> clearedProfileKeys,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(newProfileKeys);
        ArgumentNullException.ThrowIfNull(clearedProfileKeys);
        error = null;

        var previousActiveId = ModelHub.ActiveProfile?.Id;
        var prevCleared = previousActiveId is { } pid && clearedProfileKeys.Contains(pid);
        PreserveLegacyKeyIntoProfileIfNeeded(previousActiveId, prevCleared);

        var normalized = config.Normalized();
        foreach (var profile in normalized.Profiles)
        {
            if (!string.IsNullOrWhiteSpace(profile.BaseUrl)
                && !AgentEndpointPolicy.TryValidateBaseUrl(profile.BaseUrl, out _, out var urlError))
            {
                error = $"供应商「{profile.Name}」的{urlError}";
                return false;
            }
        }

        var previousProfileIds = ModelHub.Profiles.Select(p => p.Id).ToHashSet();
        var touchedProfileSnapshots = new Dictionary<Guid, string?>();
        var prevLegacyKey = _secretStore.Load();

        foreach (var profile in normalized.Profiles)
        {
            if (clearedProfileKeys.Contains(profile.Id)
                || (newProfileKeys.TryGetValue(profile.Id, out var k) && !string.IsNullOrWhiteSpace(k)))
            {
                touchedProfileSnapshots[profile.Id] = _profileSecretStore.Load(profile.Id);
            }
        }

        void RollbackAllSecrets()
        {
            foreach (var (id, oldVal) in touchedProfileSnapshots)
                RestoreProfileSecret(id, oldVal);
            RestoreLegacySecret(prevLegacyKey);
        }

        foreach (var profile in normalized.Profiles)
        {
            if (clearedProfileKeys.Contains(profile.Id))
            {
                if (!_profileSecretStore.Clear(profile.Id))
                {
                    RollbackAllSecrets();
                    error = _profileSecretStore.LastError ?? $"清除「{profile.Name}」的密钥失败。";
                    return false;
                }
            }
            else if (newProfileKeys.TryGetValue(profile.Id, out var rawKey) && !string.IsNullOrWhiteSpace(rawKey))
            {
                if (!_profileSecretStore.Save(profile.Id, rawKey.Trim()))
                {
                    RollbackAllSecrets();
                    error = _profileSecretStore.LastError ?? $"保存「{profile.Name}」的密钥失败。";
                    return false;
                }
            }
        }

        var activeProfile = normalized.ActiveProfile;
        if (activeProfile is not null)
        {
            var activeKey = _profileSecretStore.Load(activeProfile.Id);
            if (!string.IsNullOrEmpty(activeKey))
            {
                if (!_secretStore.Save(activeKey))
                {
                    RollbackAllSecrets();
                    error = _secretStore.LastError ?? "保存当前供应商密钥失败。";
                    return false;
                }
            }
            else if (!_secretStore.Clear())
            {
                RollbackAllSecrets();
                error = _secretStore.LastError ?? "同步当前供应商密钥失败。";
                return false;
            }
        }

        if (!SaveHubAndLegacy(normalized, out error))
        {
            RollbackAllSecrets();
            ReloadModelSettings();
            return false;
        }

        CleanupOrphanedProfileSecrets(previousProfileIds, normalized.Profiles);
        ReloadModelSettings();
        SetStatus(normalized.Enabled
            ? $"模型配置已保存 · {ActiveProfileName}" + (string.IsNullOrWhiteSpace(ModelSettings.Model) ? string.Empty : $" ({ModelSettings.Model})")
            : "模型配置已保存（模型连接当前关闭，Agent 只在本机解析）");
        return true;
    }

    private void CleanupOrphanedProfileSecrets(
        IReadOnlySet<Guid> previousProfileIds,
        IReadOnlyList<AgentProviderProfile> currentProfiles)
    {
        var activeIds = currentProfiles.Select(p => p.Id).ToHashSet();
        foreach (var removedId in previousProfileIds)
        {
            if (!activeIds.Contains(removedId))
                _profileSecretStore.Clear(removedId);
        }

        if (_profileSecretStore is FileAgentProfileSecretStore fileStore)
            fileStore.PruneOrphans(activeIds);
    }

    private void RestoreProfileSecret(Guid profileId, string? previousKey)
    {
        if (string.IsNullOrEmpty(previousKey))
            _profileSecretStore.Clear(profileId);
        else
            _profileSecretStore.Save(profileId, previousKey);
    }

    private void RestoreLegacySecret(string? previousKey)
    {
        if (string.IsNullOrEmpty(previousKey))
            _secretStore.Clear();
        else
            _secretStore.Save(previousKey);
    }

    private void PreserveLegacyKeyIntoProfileIfNeeded(Guid? previousActiveId, bool cleared)
    {
        if (cleared || previousActiveId is not { } pid) return;
        if (_profileSecretStore.HasKey(pid)) return;

        var legacyKey = _secretStore.Load();
        if (!string.IsNullOrEmpty(legacyKey))
            _profileSecretStore.Save(pid, legacyKey);
    }

    private bool SaveHubAndLegacy(
        AgentModelHubConfig hub,
        out string? error,
        AgentModelSettings? explicitLegacy = null)
    {
        error = null;
        var legacy = explicitLegacy ?? hub.ToLegacySettings();
        if (!_modelSettingsStore.Save(legacy))
        {
            error = _modelSettingsStore.LastError ?? "保存模型设置失败。";
            return false;
        }

        if (!_modelHubStore.Save(hub))
        {
            error = _modelHubStore.LastError ?? "保存多模型配置中心失败。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 获取设置窗口草稿里选中供应商的可用模型列表（GET /models）。
    /// 只有老师显式点击「获取模型列表」时才会调用；不要求「启用模型连接」开关打开，但需要接口地址与密钥齐全。
    /// </summary>
    public Task<AgentModelListResult> FetchDraftModelListAsync(
        AgentSettingsDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var row = draft.SelectedProfile ?? draft.Profiles.FirstOrDefault(p => p.IsActiveProfile) ?? draft.Profiles.FirstOrDefault();
        if (row is null)
            return Task.FromResult(AgentModelListResult.Fail("请先选择一个供应商配置。"));

        var baseUrl = (row.BaseUrl ?? string.Empty).Trim();
        if (baseUrl.Length == 0)
            return Task.FromResult(AgentModelListResult.Fail("请先填写接口地址（Base URL）。"));

        if (!AgentEndpointPolicy.TryValidateBaseUrl(baseUrl, out _, out var urlError))
            return Task.FromResult(AgentModelListResult.Fail(urlError!));

        string? key = !string.IsNullOrWhiteSpace(row.PendingNewKey)
            ? row.PendingNewKey.Trim()
            : (!row.ClearSavedKey ? GetProfileSavedKeyForTest(row.Id) : null);
        if (string.IsNullOrWhiteSpace(key))
            return Task.FromResult(AgentModelListResult.Fail("请先填写或保存 API Key。"));

        var timeoutSeconds = Math.Clamp(row.TimeoutSeconds <= 0 ? 30 : row.TimeoutSeconds, 5, 30);
        return FetchModelListCoreAsync(baseUrl, key, timeoutSeconds, cancellationToken);
    }

    private async Task<AgentModelListResult> FetchModelListCoreAsync(
        string baseUrl,
        string apiKey,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _modelClient.ListModelsAsync(
                new AgentModelListRequest(baseUrl, apiKey, TimeSpan.FromSeconds(timeoutSeconds)),
                cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return AgentModelListResult.Fail("获取模型列表时出错，请检查接口地址与网络后重试。");
        }
    }

    /// <summary>测试当前设置窗口草稿里选中的供应商档案（无需先保存，且要求开关处于启用状态）。</summary>
    public Task<(AgentChatResult Result, long LatencyMs)> TestDraftConnectionAsync(
        AgentSettingsDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!draft.Enabled)
            return Task.FromResult((AgentChatResult.Fail("请先勾选「启用模型连接」后再测试连接。"), 0L));

        var target = draft.BuildDraftTestTarget();
        if (target is null)
            return Task.FromResult((AgentChatResult.Fail("请先选择一个供应商配置。"), 0L));

        return ExecuteConnectionProbeAsync(
            target.BaseUrl,
            target.Model,
            target.ApiKey,
            target.TimeoutSeconds,
            cancellationToken);
    }

    /// <summary>按已保存的设置发一条最短请求并计算真实延迟（ms）。</summary>
    public Task<(AgentChatResult Result, long LatencyMs)> TestModelConnectionDetailedAsync(
        CancellationToken cancellationToken = default)
    {
        if (!ModelSettings.IsConfigured)
            return Task.FromResult((AgentChatResult.Fail("请先填写接口地址与模型名称。"), 0L));

        if (!ModelSettings.Enabled)
            return Task.FromResult((AgentChatResult.Fail("模型连接开关当前关闭，请先开启后再测试连接。"), 0L));

        return ExecuteConnectionProbeAsync(
            ModelSettings.BaseUrl,
            ModelSettings.Model,
            LoadActiveProfileApiKey(),
            ModelSettings.TimeoutSeconds,
            cancellationToken);
    }

    private async Task<(AgentChatResult Result, long LatencyMs)> ExecuteConnectionProbeAsync(
        string? baseUrl,
        string? model,
        string? apiKey,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return (AgentChatResult.Fail("请先填写接口地址与模型名称。"), 0);

        if (!AgentEndpointPolicy.TryValidateBaseUrl(baseUrl, out _, out var urlError))
            return (AgentChatResult.Fail(urlError!), 0);

        if (string.IsNullOrWhiteSpace(apiKey))
            return (AgentChatResult.Fail("请先填写或保存 API Key。"), 0);

        var clampedTimeout = Math.Clamp(timeoutSeconds <= 0 ? 30 : timeoutSeconds, 5, 30);
        var request = new AgentChatRequest(
            baseUrl.Trim(),
            apiKey.Trim(),
            model.Trim(),
            [new AgentChatMessage("user", "请只回复「连接正常」四个字。")],
            TimeSpan.FromSeconds(clampedTimeout));

        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await _modelClient.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            var elapsed = (long)Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return (result, Math.Max(0, elapsed));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            var elapsed = (long)Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return (AgentChatResult.Fail("请求模型时出错，请检查接口地址与网络后重试。"), Math.Max(0, elapsed));
        }
    }

    /// <summary>用当前设置发一条最短的请求，确认接口地址、模型与密钥可用。</summary>
    public async Task<AgentChatResult> TestModelConnectionAsync(CancellationToken cancellationToken = default)
    {
        var (result, _) = await TestModelConnectionDetailedAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// 按当前配置的「子代理模型」与「子代理并发上限」并发执行一批只读文本子任务。
    /// 只有模型连接已启用且配置完整时才会发送请求。
    /// </summary>
    public Task<IReadOnlyList<AgentChatResult>> RunSubagentBatchAsync<T>(
        IEnumerable<T> items,
        Func<T, IReadOnlyList<AgentChatMessage>> buildMessages,
        CancellationToken cancellationToken = default)
    {
        var apiKey = LoadActiveProfileApiKey();
        return AgentSubagentDispatcher.RunBatchAsync(
            _modelClient,
            ModelHub,
            apiKey,
            items,
            buildMessages,
            cancellationToken);
    }
}
