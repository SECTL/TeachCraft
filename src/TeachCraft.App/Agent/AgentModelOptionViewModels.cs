using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.Core.Agent;

namespace TeachCraft.App.Agent;

/// <summary>悬停浮窗里可选的思考程度按钮项。</summary>
public sealed record AgentQuickEffortChoice(string ModelId, string Key, string Label, bool IsSelected);

/// <summary>悬停浮窗里可选的上下文长度按钮项。</summary>
public sealed record AgentQuickContextChoice(string ModelId, int? Tokens, string Label, bool IsSelected);

/// <summary>会话内快速切换菜单中的模型项。</summary>
public sealed class AgentQuickModelOption
{
    public AgentQuickModelOption(
        string id,
        string note,
        bool isPrimary,
        bool isSubagent,
        string reasoningEffort = "",
        int? contextLengthTokens = null)
    {
        Id = id;
        Note = note;
        IsPrimary = isPrimary;
        IsSubagent = isSubagent;
        ReasoningEffort = AgentReasoningEfforts.NormalizeKey(reasoningEffort);
        ContextLengthTokens = contextLengthTokens is > 0 ? contextLengthTokens : null;

        EffortChoices = AgentReasoningEfforts.All
            .Select(opt => new AgentQuickEffortChoice(
                id,
                opt.Key,
                opt.Label,
                string.Equals(opt.Key, ReasoningEffort, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        ContextChoices = AgentContextLengthPresets.All
            .Select(opt => new AgentQuickContextChoice(
                id,
                opt.Tokens,
                opt.Label,
                opt.Tokens == ContextLengthTokens))
            .ToArray();
    }

    public string Id { get; }

    public string Note { get; }

    public bool IsPrimary { get; }

    public bool IsSubagent { get; }

    public string ReasoningEffort { get; }

    public int? ContextLengthTokens { get; }

    public string ReasoningLabel => AgentReasoningEfforts.Format(ReasoningEffort);

    public string ContextLabel => AgentContextLengthPresets.Format(ContextLengthTokens);

    public string SpecSummary =>
        new AgentConfiguredModel(Id, Note, ReasoningEffort, ContextLengthTokens).FormatSpecSummary();

    public bool HasSpecSummary =>
        !string.IsNullOrEmpty(ReasoningEffort) || ContextLengthTokens.HasValue;

    public IReadOnlyList<AgentQuickEffortChoice> EffortChoices { get; }

    public IReadOnlyList<AgentQuickContextChoice> ContextChoices { get; }

    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    public string RoleBadge => (IsPrimary, IsSubagent) switch
    {
        (true, true) => "主模型 · 子代理",
        (true, false) => "主模型",
        (false, true) => "子代理",
        _ => string.Empty,
    };

    public bool HasRoleBadge => IsPrimary || IsSubagent;
}

/// <summary>会话内快速切换菜单 / 设置页里的供应商档案摘要。</summary>
public sealed class AgentQuickProfileOption
{
    public AgentQuickProfileOption(
        Guid id,
        string name,
        string presetName,
        string activeModel,
        int modelCount,
        bool isActive,
        bool hasKey)
    {
        Id = id;
        Name = name;
        PresetName = presetName;
        ActiveModel = activeModel;
        ModelCount = modelCount;
        IsActive = isActive;
        HasKey = hasKey;
    }

    public Guid Id { get; }

    public string Name { get; }

    public string PresetName { get; }

    public string ActiveModel { get; }

    public int ModelCount { get; }

    public bool IsActive { get; }

    public bool HasKey { get; }

    public string MetaLine => string.IsNullOrWhiteSpace(ActiveModel)
        ? $"{PresetName} · 未设模型"
        : $"{PresetName} · {ActiveModel}（{ModelCount} 个模型）";
}

/// <summary>设置页里的模型列表编辑行：支持设为主模型、设为子代理、改备注、思考程度与上下文长度、调序与删除。</summary>
public sealed partial class AgentModelEditorRow : ObservableObject
{
    public AgentModelEditorRow(
        string id,
        string note,
        bool isPrimary,
        bool isSubagent,
        string reasoningEffort = "",
        int? contextLengthTokens = null,
        int? maxOutputTokens = null)
    {
        _id = id;
        _note = note;
        _isPrimary = isPrimary;
        _isSubagent = isSubagent;
        _reasoningEffort = AgentReasoningEfforts.NormalizeKey(reasoningEffort);
        _contextLengthTokens = contextLengthTokens is > 0 ? contextLengthTokens : null;
        _maxOutputTokens = maxOutputTokens is > 0 ? maxOutputTokens : null;

        ContextChoices = _contextLengthTokens is int custom && AgentContextLengthPresets.All.All(o => o.Tokens != custom)
            ? AgentContextLengthPresets.All
                .Concat([new AgentContextLengthOption(custom, AgentContextLengthPresets.Format(custom))])
                .ToArray()
            : AgentContextLengthPresets.All;
    }

    [ObservableProperty] private string _id;
    [ObservableProperty] private string _note;
    [ObservableProperty] private bool _isPrimary;
    [ObservableProperty] private bool _isSubagent;
    [ObservableProperty] private string _reasoningEffort;
    [ObservableProperty] private int? _contextLengthTokens;
    [ObservableProperty] private int? _maxOutputTokens;

    public IReadOnlyList<AgentReasoningEffortOption> ReasoningChoices => AgentReasoningEfforts.All;

    public IReadOnlyList<AgentContextLengthOption> ContextChoices { get; }

    public AgentReasoningEffortOption SelectedReasoningOption
    {
        get => ReasoningChoices.FirstOrDefault(o =>
                   string.Equals(o.Key, AgentReasoningEfforts.NormalizeKey(ReasoningEffort), StringComparison.OrdinalIgnoreCase))
               ?? ReasoningChoices[0];
        set
        {
            var next = AgentReasoningEfforts.NormalizeKey(value?.Key);
            if (!string.Equals(ReasoningEffort, next, StringComparison.OrdinalIgnoreCase))
                ReasoningEffort = next;
        }
    }

    public AgentContextLengthOption SelectedContextOption
    {
        get
        {
            var normalized = ContextLengthTokens is > 0 ? ContextLengthTokens : null;
            return ContextChoices.FirstOrDefault(o => o.Tokens == normalized) ?? ContextChoices[0];
        }
        set
        {
            var next = value?.Tokens is > 0 ? value.Tokens : null;
            if (ContextLengthTokens != next)
                ContextLengthTokens = next;
        }
    }

    public string PrimaryButtonText => IsPrimary ? "主模型" : "设为主";

    public string SubagentButtonText => IsSubagent ? "子代理" : "设子代理";

    partial void OnIsPrimaryChanged(bool value) => OnPropertyChanged(nameof(PrimaryButtonText));

    partial void OnIsSubagentChanged(bool value) => OnPropertyChanged(nameof(SubagentButtonText));

    partial void OnReasoningEffortChanged(string value) => OnPropertyChanged(nameof(SelectedReasoningOption));

    partial void OnContextLengthTokensChanged(int? value) => OnPropertyChanged(nameof(SelectedContextOption));

    public AgentConfiguredModel ToModel() =>
        new AgentConfiguredModel(Id, Note, ReasoningEffort, ContextLengthTokens, MaxOutputTokens).Normalized();
}

/// <summary>设置页左侧（CC Switch 风格）的供应商档案草稿。</summary>
public sealed partial class AgentProviderDraftRow : ObservableObject
{
    public AgentProviderDraftRow(AgentProviderProfile profile, bool isActiveProfile, bool isSelected, bool hasSavedKey, string keyHint)
    {
        Id = profile.Id;
        _name = profile.Name;
        _presetKey = profile.PresetKey;
        _baseUrl = profile.BaseUrl;
        _activeModel = profile.ActiveModel;
        _subagentModel = profile.SubagentModel;
        _timeoutSeconds = profile.TimeoutSeconds;
        _isActiveProfile = isActiveProfile;
        _isSelected = isSelected;
        _hasSavedKey = hasSavedKey;
        _savedKeyHint = keyHint;

        Models = new ObservableCollection<AgentModelEditorRow>(
            profile.Models.Select(m => new AgentModelEditorRow(
                m.Id,
                m.Note,
                string.Equals(m.Id, profile.ActiveModel, StringComparison.OrdinalIgnoreCase),
                string.Equals(m.Id, profile.SubagentModel, StringComparison.OrdinalIgnoreCase),
                m.ReasoningEffort,
                m.ContextLengthTokens,
                m.MaxOutputTokens)));
    }

    public Guid Id { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _presetKey;
    [ObservableProperty] private string _baseUrl;
    [ObservableProperty] private string _activeModel;
    [ObservableProperty] private string _subagentModel;
    [ObservableProperty] private int _timeoutSeconds;
    [ObservableProperty] private bool _isActiveProfile;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _hasSavedKey;
    [ObservableProperty] private string _savedKeyHint;
    [ObservableProperty] private string _pendingNewKey = string.Empty;
    [ObservableProperty] private bool _clearSavedKey;

    public ObservableCollection<AgentModelEditorRow> Models { get; }

    public string PresetLabel => AgentProviderPresets.Find(PresetKey).Name;

    public string EffectiveSubagentModel =>
        !string.IsNullOrWhiteSpace(SubagentModel) ? SubagentModel : ActiveModel;

    public string SummaryLine
    {
        get
        {
            var modelPart = string.IsNullOrWhiteSpace(ActiveModel) ? "未设模型" : ActiveModel;
            return $"{PresetLabel} · {modelPart} · {Models.Count} 个模型";
        }
    }

    public bool IsReady => !string.IsNullOrWhiteSpace(BaseUrl)
        && !string.IsNullOrWhiteSpace(ActiveModel)
        && ((HasSavedKey && !ClearSavedKey) || !string.IsNullOrWhiteSpace(PendingNewKey));

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(SummaryLine));
    partial void OnPresetKeyChanged(string value)
    {
        OnPropertyChanged(nameof(PresetLabel));
        OnPropertyChanged(nameof(SummaryLine));
    }

    partial void OnBaseUrlChanged(string value) => OnPropertyChanged(nameof(IsReady));

    partial void OnActiveModelChanged(string value)
    {
        OnPropertyChanged(nameof(EffectiveSubagentModel));
        OnPropertyChanged(nameof(SummaryLine));
        OnPropertyChanged(nameof(IsReady));
        SyncRowBadges();
    }

    partial void OnSubagentModelChanged(string value)
    {
        OnPropertyChanged(nameof(EffectiveSubagentModel));
        SyncRowBadges();
    }

    partial void OnHasSavedKeyChanged(bool value) => OnPropertyChanged(nameof(IsReady));
    partial void OnPendingNewKeyChanged(string value) => OnPropertyChanged(nameof(IsReady));
    partial void OnClearSavedKeyChanged(bool value) => OnPropertyChanged(nameof(IsReady));

    public void SyncRowBadges()
    {
        foreach (var row in Models)
        {
            row.IsPrimary = string.Equals(row.Id, ActiveModel, StringComparison.OrdinalIgnoreCase);
            row.IsSubagent = !string.IsNullOrWhiteSpace(SubagentModel)
                && string.Equals(row.Id, SubagentModel, StringComparison.OrdinalIgnoreCase);
        }
        OnPropertyChanged(nameof(SummaryLine));
    }

    public AgentProviderProfile ToProfile(DateTimeOffset now) => new AgentProviderProfile(
        Id,
        Name,
        PresetKey,
        BaseUrl,
        Models.Select(m => m.ToModel()).ToArray(),
        ActiveModel,
        SubagentModel,
        TimeoutSeconds,
        now).Normalized();
}
