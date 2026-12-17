using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

/// <summary>当前选中供应商草稿的测试连接参数。</summary>
public sealed record AgentDraftConnectionTarget(
    string ProfileName,
    string BaseUrl,
    string Model,
    string? ApiKey,
    int TimeoutSeconds);

/// <summary>
/// CC Switch 风格的「模型与子代理调度」编辑草稿。
/// 所有供应商档案、模型列表与调度参数在窗口内暂存编辑，点「保存」才一次性校验并写回。
/// </summary>
public sealed partial class AgentSettingsDraft : ObservableObject
{
    public const string FollowPrimaryLabel = "（跟随主对话模型）";

    private readonly AgentViewModel _owner;
    private readonly List<AgentProviderDraftRow> _trackedProfiles = [];
    private readonly List<AgentModelEditorRow> _trackedModels = [];
    private bool _syncingSubagentChoice;
    private bool _suppressDirtyRefresh;
    private string _cleanSnapshot = string.Empty;

    public AgentSettingsDraft(AgentViewModel owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        PropertyChanged += OnDraftScalarPropertyChanged;
        ReloadFrom(_owner.ModelHub);
    }

    public IReadOnlyList<AgentProviderPreset> Presets => AgentProviderPresets.All;

    public ObservableCollection<AgentProviderDraftRow> Profiles { get; } = [];

    public ObservableCollection<string> SubagentModelChoices { get; } = [];

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private bool _sendContext;
    [ObservableProperty] private bool _shareAppSummaries;
    [ObservableProperty] private int _subagentConcurrencyLimit;
    [ObservableProperty] private int _contextTurnLimit;
    [ObservableProperty] private bool _useCustomTemperature;
    [ObservableProperty] private double _temperature;
    [ObservableProperty] private string _systemPromptAppendix = string.Empty;
    [ObservableProperty] private AgentProviderDraftRow? _selectedProfile;
    [ObservableProperty] private string _newModelInput = string.Empty;
    [ObservableProperty] private string _selectedSubagentChoice = FollowPrimaryLabel;
    [ObservableProperty] private bool _hasUnsavedChanges;

    public bool IsDirty => HasUnsavedChanges;

    public bool HasSelectedProfile => SelectedProfile is not null;

    public bool CanDeleteSelectedProfile => Profiles.Count > 1;

    public bool HasSelectedModels => SelectedProfile?.Models.Count > 0;

    public bool HasSuggestedModels =>
        SelectedProfile is not null && AgentProviderPresets.Find(SelectedProfile.PresetKey).SuggestedModels.Count > 0;

    public string SubagentConcurrencyLabel => $"{SubagentConcurrencyLimit} 路并行";

    public string ContextTurnLabel => $"{ContextTurnLimit} 条消息";

    public string TemperatureLabel => UseCustomTemperature ? $"{Temperature:0.00}" : "跟随服务端默认";

    public string ModelCountLabel => SelectedProfile is null ? "0 个模型" : $"{SelectedProfile.Models.Count} 个模型";

    public string ActiveSummaryText
    {
        get
        {
            var active = Profiles.FirstOrDefault(p => p.IsActiveProfile);
            if (active is null) return "尚未选择配置";
            var primary = string.IsNullOrWhiteSpace(active.ActiveModel) ? "未设主模型" : active.ActiveModel;
            var subagent = string.IsNullOrWhiteSpace(active.SubagentModel) ? "跟随主模型" : active.SubagentModel;
            return $"当前启用：{active.Name} · 主模型 {primary} · 子代理 {subagent} · 并发上限 {SubagentConcurrencyLimit}";
        }
    }

    public string SubagentPolicySummary
    {
        get
        {
            if (SelectedProfile is null) return string.Empty;
            var sub = string.IsNullOrWhiteSpace(SelectedProfile.SubagentModel)
                ? $"跟随主模型 ({(string.IsNullOrWhiteSpace(SelectedProfile.ActiveModel) ? "未选" : SelectedProfile.ActiveModel)})"
                : SelectedProfile.SubagentModel;
            return $"子代理将使用 {sub}，单批最多 {SubagentConcurrencyLimit} 路并发";
        }
    }

    public void ReloadFrom(AgentModelHubConfig hub)
    {
        _suppressDirtyRefresh = true;
        try
        {
            UntrackAllRows();

            var normalized = hub.Normalized();
            Enabled = normalized.Enabled;
            SendContext = normalized.SendContext;
            ShareAppSummaries = normalized.ShareAppSummaries;
            SubagentConcurrencyLimit = normalized.SubagentConcurrencyLimit;
            ContextTurnLimit = normalized.ContextTurnLimit;
            UseCustomTemperature = normalized.Temperature.HasValue;
            Temperature = normalized.Temperature ?? AgentModelHubConfig.DefaultTemperature;
            SystemPromptAppendix = normalized.SystemPromptAppendix;

            Profiles.Clear();
            var activeId = normalized.ActiveProfile?.Id;
            foreach (var profile in normalized.Profiles)
            {
                var isActive = activeId == profile.Id;
                var hasKey = _owner.HasProfileSavedKey(profile.Id);
                var keyHint = _owner.GetProfileKeyHint(profile.Id) ?? "尚未保存密钥";
                var row = new AgentProviderDraftRow(profile, isActive, isActive, hasKey, keyHint);
                Profiles.Add(row);
                TrackProfileRow(row);
            }

            SelectProfile(Profiles.FirstOrDefault(p => p.IsActiveProfile) ?? Profiles.FirstOrDefault());
            NotifySummary();
            MarkClean();
        }
        finally
        {
            _suppressDirtyRefresh = false;
        }
    }

    public void MarkClean()
    {
        _cleanSnapshot = ComputeSnapshot();
        RefreshDirtyState();
    }

    public AgentDraftConnectionTarget? BuildDraftTestTarget()
    {
        var row = SelectedProfile ?? Profiles.FirstOrDefault(p => p.IsActiveProfile) ?? Profiles.FirstOrDefault();
        if (row is null) return null;

        string? key = null;
        if (!string.IsNullOrWhiteSpace(row.PendingNewKey))
            key = row.PendingNewKey.Trim();
        else if (!row.ClearSavedKey)
            key = _owner.GetProfileSavedKeyForTest(row.Id);

        return new AgentDraftConnectionTarget(
            row.Name,
            row.BaseUrl,
            row.ActiveModel,
            key,
            row.TimeoutSeconds);
    }

    partial void OnEnabledChanged(bool value) => NotifySummary();
    partial void OnSubagentConcurrencyLimitChanged(int value)
    {
        OnPropertyChanged(nameof(SubagentConcurrencyLabel));
        NotifySummary();
    }

    partial void OnContextTurnLimitChanged(int value) => OnPropertyChanged(nameof(ContextTurnLabel));
    partial void OnUseCustomTemperatureChanged(bool value) => OnPropertyChanged(nameof(TemperatureLabel));
    partial void OnTemperatureChanged(double value) => OnPropertyChanged(nameof(TemperatureLabel));
    partial void OnHasUnsavedChangesChanged(bool value) => OnPropertyChanged(nameof(IsDirty));

    partial void OnSelectedSubagentChoiceChanged(string value)
    {
        if (_syncingSubagentChoice || SelectedProfile is null) return;

        SelectedProfile.SubagentModel = string.Equals(value, FollowPrimaryLabel, StringComparison.Ordinal)
            ? string.Empty
            : (value ?? string.Empty).Trim();
        NotifySummary();
    }

    public void SelectProfile(AgentProviderDraftRow? row)
    {
        if (ReferenceEquals(SelectedProfile, row))
        {
            RefreshSubagentChoices();
            return;
        }

        foreach (var item in Profiles)
            item.IsSelected = ReferenceEquals(item, row);

        SelectedProfile = row;
        NewModelInput = string.Empty;
        RefreshSubagentChoices();
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(CanDeleteSelectedProfile));
        OnPropertyChanged(nameof(HasSelectedModels));
        OnPropertyChanged(nameof(HasSuggestedModels));
        OnPropertyChanged(nameof(ModelCountLabel));
        NotifySummary();
    }

    public void ActivateProfile(AgentProviderDraftRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        foreach (var item in Profiles)
            item.IsActiveProfile = ReferenceEquals(item, row);

        SelectProfile(row);
        NotifySummary();
        RefreshDirtyState();
    }

    public AgentProviderDraftRow AddProfileFromPreset(AgentProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var uniqueName = MakeUniqueName(preset.Name);
        var profile = AgentProviderProfile.CreateFromPreset(preset, uniqueName);
        var shouldActivate = Profiles.Count == 0
            || (Profiles.Count == 1 && !Profiles[0].IsReady && string.IsNullOrWhiteSpace(Profiles[0].BaseUrl));

        if (shouldActivate)
        {
            foreach (var item in Profiles)
                item.IsActiveProfile = false;
        }

        var row = new AgentProviderDraftRow(profile, shouldActivate, true, false, "尚未保存密钥");
        Profiles.Add(row);
        TrackProfileRow(row);
        SelectProfile(row);
        OnPropertyChanged(nameof(CanDeleteSelectedProfile));
        NotifySummary();
        RefreshDirtyState();
        return row;
    }

    public AgentProviderDraftRow? DuplicateSelectedProfile()
    {
        if (SelectedProfile is null) return null;

        var source = SelectedProfile.ToProfile(DateTimeOffset.Now);
        var copy = (source with
        {
            Id = Guid.NewGuid(),
            Name = MakeUniqueName(source.Name + " 副本"),
            UpdatedAt = DateTimeOffset.Now,
        }).Normalized();

        var row = new AgentProviderDraftRow(copy, false, true, false, "尚未保存密钥（副本需单独填写）");
        Profiles.Add(row);
        TrackProfileRow(row);
        SelectProfile(row);
        OnPropertyChanged(nameof(CanDeleteSelectedProfile));
        NotifySummary();
        RefreshDirtyState();
        return row;
    }

    public bool DeleteProfile(AgentProviderDraftRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (Profiles.Count <= 1) return false;

        var wasActive = row.IsActiveProfile;
        var index = Profiles.IndexOf(row);
        if (index < 0) return false;

        UntrackProfileRow(row);
        Profiles.RemoveAt(index);
        if (wasActive && Profiles.Count > 0)
            Profiles[0].IsActiveProfile = true;

        if (ReferenceEquals(SelectedProfile, row))
            SelectProfile(Profiles.FirstOrDefault(p => p.IsActiveProfile) ?? Profiles.FirstOrDefault());

        OnPropertyChanged(nameof(CanDeleteSelectedProfile));
        NotifySummary();
        RefreshDirtyState();
        return true;
    }

    public void ApplyPresetToSelected(AgentProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (SelectedProfile is null) return;

        SelectedProfile.PresetKey = preset.Key;
        if (preset.DefaultBaseUrl.Length > 0)
            SelectedProfile.BaseUrl = preset.DefaultBaseUrl;
        if (SelectedProfile.Name is "默认配置" or "自定义" || string.IsNullOrWhiteSpace(SelectedProfile.Name))
            SelectedProfile.Name = preset.Name;

        AddModels(preset.SuggestedModels);
        OnPropertyChanged(nameof(HasSuggestedModels));
        NotifySummary();
        RefreshDirtyState();
    }

    public int AddModelsFromInput()
    {
        if (SelectedProfile is null) return 0;

        var parts = (NewModelInput ?? string.Empty)
            .Split([',', '，', ';', '；', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var added = AddModels(parts);
        if (added > 0) NewModelInput = string.Empty;
        return added;
    }

    public int FillSuggestedModels()
    {
        if (SelectedProfile is null) return 0;
        var preset = AgentProviderPresets.Find(SelectedProfile.PresetKey);
        return AddModels(preset.SuggestedModels);
    }

    /// <summary>
    /// 把「获取模型列表」弹窗的勾选结果套用到当前档案草稿：
    /// 在接口返回列表里被取消勾选的现有模型移除；勾选但尚未在列表里的模型按接口顺序追加（保留已有行的备注与规格）；
    /// 不在接口返回列表里的现有模型原样保留，不因为接口没列出就被删掉。
    /// </summary>
    public (int Added, int Removed) ApplyModelSelection(IReadOnlyList<string> availableIds, IReadOnlyList<string> selectedIds)
    {
        if (SelectedProfile is null) return (0, 0);

        var available = new HashSet<string>(
            (availableIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(
            (selectedIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var removed = 0;
        foreach (var row in SelectedProfile.Models.Where(m => available.Contains(m.Id) && !selected.Contains(m.Id)).ToArray())
        {
            RemoveModel(row);
            removed++;
        }

        var toAdd = new List<string>();
        foreach (var raw in selectedIds ?? Array.Empty<string>())
        {
            var id = (raw ?? string.Empty).Trim();
            if (id.Length == 0) continue;
            if (toAdd.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
            if (SelectedProfile.Models.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))) continue;
            toAdd.Add(id);
        }

        var added = AddModels(toAdd);
        return (added, removed);
    }

    private int AddModels(IEnumerable<string> modelIds)
    {
        if (SelectedProfile is null) return 0;

        var count = 0;
        foreach (var raw in modelIds)
        {
            var id = (raw ?? string.Empty).Trim();
            if (id.Length == 0) continue;
            if (SelectedProfile.Models.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
                continue;

            var modelRow = new AgentModelEditorRow(id, string.Empty, false, false);
            SelectedProfile.Models.Add(modelRow);
            TrackModelRow(modelRow);
            count++;
        }

        if (string.IsNullOrWhiteSpace(SelectedProfile.ActiveModel) && SelectedProfile.Models.Count > 0)
            SelectedProfile.ActiveModel = SelectedProfile.Models[0].Id;

        SelectedProfile.SyncRowBadges();
        RefreshSubagentChoices();
        OnPropertyChanged(nameof(HasSelectedModels));
        OnPropertyChanged(nameof(ModelCountLabel));
        NotifySummary();
        RefreshDirtyState();
        return count;
    }

    public void SetPrimaryModel(AgentModelEditorRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (SelectedProfile is null) return;

        SelectedProfile.ActiveModel = row.Id;
        RefreshSubagentChoices();
        NotifySummary();
        RefreshDirtyState();
    }

    public void ToggleSubagentModel(AgentModelEditorRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (SelectedProfile is null) return;

        SelectedProfile.SubagentModel = string.Equals(SelectedProfile.SubagentModel, row.Id, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : row.Id;
        RefreshSubagentChoices();
        NotifySummary();
        RefreshDirtyState();
    }

    public void MoveModel(AgentModelEditorRow row, int delta)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (SelectedProfile is null) return;

        var index = SelectedProfile.Models.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= SelectedProfile.Models.Count) return;

        SelectedProfile.Models.Move(index, target);
        RefreshSubagentChoices();
        RefreshDirtyState();
    }

    public void RemoveModel(AgentModelEditorRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (SelectedProfile is null) return;

        if (!SelectedProfile.Models.Remove(row)) return;
        UntrackModelRow(row);

        if (string.Equals(SelectedProfile.ActiveModel, row.Id, StringComparison.OrdinalIgnoreCase))
            SelectedProfile.ActiveModel = SelectedProfile.Models.FirstOrDefault()?.Id ?? string.Empty;

        if (string.Equals(SelectedProfile.SubagentModel, row.Id, StringComparison.OrdinalIgnoreCase))
            SelectedProfile.SubagentModel = string.Empty;

        SelectedProfile.SyncRowBadges();
        RefreshSubagentChoices();
        OnPropertyChanged(nameof(HasSelectedModels));
        OnPropertyChanged(nameof(ModelCountLabel));
        NotifySummary();
        RefreshDirtyState();
    }

    public void RefreshSubagentChoices()
    {
        _syncingSubagentChoice = true;
        try
        {
            SubagentModelChoices.Clear();
            SubagentModelChoices.Add(FollowPrimaryLabel);
            if (SelectedProfile is not null)
            {
                foreach (var model in SelectedProfile.Models)
                    SubagentModelChoices.Add(model.Id);

                if (!string.IsNullOrWhiteSpace(SelectedProfile.SubagentModel)
                    && !SubagentModelChoices.Contains(SelectedProfile.SubagentModel, StringComparer.OrdinalIgnoreCase))
                {
                    SubagentModelChoices.Add(SelectedProfile.SubagentModel);
                }

                SelectedSubagentChoice = string.IsNullOrWhiteSpace(SelectedProfile.SubagentModel)
                    ? FollowPrimaryLabel
                    : SelectedProfile.SubagentModel;
            }
            else
            {
                SelectedSubagentChoice = FollowPrimaryLabel;
            }
        }
        finally
        {
            _syncingSubagentChoice = false;
        }
    }

    public (AgentModelHubConfig Config, Dictionary<Guid, string?> NewKeys, HashSet<Guid> ClearedKeys) BuildCommitPayload()
    {
        var now = DateTimeOffset.Now;
        var profiles = Profiles.Select(p => p.ToProfile(now)).ToArray();
        var active = Profiles.FirstOrDefault(p => p.IsActiveProfile) ?? Profiles.FirstOrDefault();

        var newKeys = new Dictionary<Guid, string?>();
        var clearedKeys = new HashSet<Guid>();
        foreach (var row in Profiles)
        {
            if (row.ClearSavedKey)
                clearedKeys.Add(row.Id);
            else if (!string.IsNullOrWhiteSpace(row.PendingNewKey))
                newKeys[row.Id] = row.PendingNewKey.Trim();
        }

        var config = new AgentModelHubConfig(
            AgentModelHubConfig.CurrentSchemaVersion,
            Enabled,
            SendContext,
            active?.Id,
            profiles,
            SubagentConcurrencyLimit,
            ContextTurnLimit,
            UseCustomTemperature ? Temperature : null,
            SystemPromptAppendix,
            ShareAppSummaries).Normalized();

        return (config, newKeys, clearedKeys);
    }

    private void OnDraftScalarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressDirtyRefresh || string.IsNullOrEmpty(e.PropertyName)) return;
        if (e.PropertyName is nameof(Enabled)
            or nameof(SendContext)
            or nameof(ShareAppSummaries)
            or nameof(SubagentConcurrencyLimit)
            or nameof(ContextTurnLimit)
            or nameof(UseCustomTemperature)
            or nameof(Temperature)
            or nameof(SystemPromptAppendix)
            or nameof(NewModelInput))
        {
            RefreshDirtyState();
        }
    }

    private void OnTrackedRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressDirtyRefresh || string.IsNullOrEmpty(e.PropertyName)) return;
        if (e.PropertyName is nameof(AgentProviderDraftRow.IsSelected)
            or nameof(AgentProviderDraftRow.IsReady)
            or nameof(AgentProviderDraftRow.SummaryLine)
            or nameof(AgentProviderDraftRow.PresetLabel)
            or nameof(AgentProviderDraftRow.EffectiveSubagentModel))
        {
            return;
        }

        RefreshDirtyState();
    }

    private void OnTrackedModelsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (AgentModelEditorRow oldModel in e.OldItems)
                UntrackModelRow(oldModel);
        }

        if (e.NewItems is not null)
        {
            foreach (AgentModelEditorRow newModel in e.NewItems)
                TrackModelRow(newModel);
        }

        if (!_suppressDirtyRefresh)
            RefreshDirtyState();
    }

    private void TrackProfileRow(AgentProviderDraftRow row)
    {
        if (_trackedProfiles.Contains(row)) return;
        _trackedProfiles.Add(row);
        row.PropertyChanged += OnTrackedRowPropertyChanged;
        row.Models.CollectionChanged += OnTrackedModelsCollectionChanged;
        foreach (var model in row.Models)
            TrackModelRow(model);
    }

    private void UntrackProfileRow(AgentProviderDraftRow row)
    {
        if (!_trackedProfiles.Remove(row)) return;
        row.PropertyChanged -= OnTrackedRowPropertyChanged;
        row.Models.CollectionChanged -= OnTrackedModelsCollectionChanged;
        foreach (var model in row.Models)
            UntrackModelRow(model);
    }

    private void TrackModelRow(AgentModelEditorRow model)
    {
        if (_trackedModels.Contains(model)) return;
        _trackedModels.Add(model);
        model.PropertyChanged += OnTrackedRowPropertyChanged;
    }

    private void UntrackModelRow(AgentModelEditorRow model)
    {
        if (!_trackedModels.Remove(model)) return;
        model.PropertyChanged -= OnTrackedRowPropertyChanged;
    }

    private void UntrackAllRows()
    {
        foreach (var profile in _trackedProfiles.ToArray())
            UntrackProfileRow(profile);
        foreach (var model in _trackedModels.ToArray())
            UntrackModelRow(model);
    }

    private void RefreshDirtyState()
    {
        if (string.IsNullOrEmpty(_cleanSnapshot))
        {
            HasUnsavedChanges = false;
            return;
        }

        HasUnsavedChanges = !string.Equals(ComputeSnapshot(), _cleanSnapshot, StringComparison.Ordinal);
    }

    private string ComputeSnapshot()
    {
        var sb = new StringBuilder();
        sb.Append(Enabled).Append('|')
            .Append(SendContext).Append('|')
            .Append(ShareAppSummaries).Append('|')
            .Append(SubagentConcurrencyLimit).Append('|')
            .Append(ContextTurnLimit).Append('|')
            .Append(UseCustomTemperature).Append('|')
            .Append(Temperature.ToString("G17")).Append('|')
            .Append(SystemPromptAppendix ?? string.Empty).Append('|')
            .Append((NewModelInput ?? string.Empty).Trim()).AppendLine();

        foreach (var p in Profiles)
        {
            sb.Append(p.Id).Append('|')
                .Append(p.Name).Append('|')
                .Append(p.PresetKey).Append('|')
                .Append(p.BaseUrl).Append('|')
                .Append(p.ActiveModel).Append('|')
                .Append(p.SubagentModel).Append('|')
                .Append(p.TimeoutSeconds).Append('|')
                .Append(p.IsActiveProfile).Append('|')
                .Append(p.ClearSavedKey).Append('|')
                .Append(p.PendingNewKey ?? string.Empty).AppendLine();

            foreach (var m in p.Models)
            {
                sb.Append("  M:").Append(m.Id).Append('|')
                    .Append(m.Note).Append('|')
                    .Append(m.ReasoningEffort).Append('|')
                    .Append(m.ContextLengthTokens).Append('|')
                    .Append(m.MaxOutputTokens).AppendLine();
            }
        }

        return sb.ToString();
    }

    private string MakeUniqueName(string baseName)
    {
        var clean = string.IsNullOrWhiteSpace(baseName) ? "配置" : baseName.Trim();
        if (!Profiles.Any(p => string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase)))
            return clean;

        var index = 2;
        while (Profiles.Any(p => string.Equals(p.Name, $"{clean} {index}", StringComparison.OrdinalIgnoreCase)))
            index++;
        return $"{clean} {index}";
    }

    private void NotifySummary()
    {
        OnPropertyChanged(nameof(ActiveSummaryText));
        OnPropertyChanged(nameof(SubagentPolicySummary));
    }
}
