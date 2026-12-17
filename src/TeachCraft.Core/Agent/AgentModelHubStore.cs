using System.Text.Json;

namespace TeachCraft.Core.Agent;

public sealed record AgentModelHubLoadResult(AgentModelHubConfig? Config, string? Error);

/// <summary>多供应商与子代理调度配置持久化：%LOCALAPPDATA%\TeachCraft\Agent\model-hub.json（不含密钥）。</summary>
public interface IAgentModelHubStore
{
    AgentModelHubLoadResult Load();

    bool Save(AgentModelHubConfig config);

    string? LastError { get; }
}

/// <summary>按供应商档案 Id 分隔保存的加密 API Key 仓库。</summary>
public interface IAgentProfileSecretStore
{
    string? Load(Guid profileId);

    bool Save(Guid profileId, string apiKey);

    bool Clear(Guid profileId);

    bool HasKey(Guid profileId);

    string? LastError { get; }
}

public sealed class FileAgentModelHubStore : IAgentModelHubStore
{
    private const string FileName = "model-hub.json";
    private bool _corruptNeedsBackup;

    public FileAgentModelHubStore(string? directory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Agent")
            : Path.GetFullPath(directory);
    }

    public string RootDirectory { get; }

    public string FilePath => Path.Combine(RootDirectory, FileName);

    public string? LastError { get; private set; }

    public AgentModelHubLoadResult Load()
    {
        LastError = null;
        if (!File.Exists(FilePath)) return new AgentModelHubLoadResult(null, null);

        try
        {
            var json = File.ReadAllText(FilePath);
            if (AgentModelHubJson.TryDeserialize(json, out var config))
                return new AgentModelHubLoadResult(config, null);

            _corruptNeedsBackup = true;
            return new AgentModelHubLoadResult(
                null, "多模型配置中心文件无法识别，已按当前配置恢复；原文件会保留一份备份。");
        }
        catch (Exception)
        {
            _corruptNeedsBackup = true;
            return new AgentModelHubLoadResult(
                null, "多模型配置中心读取失败，已按当前配置恢复；原文件会保留一份备份。");
        }
    }

    public bool Save(AgentModelHubConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        LastError = null;

        try
        {
            Directory.CreateDirectory(RootDirectory);
            BackupCorruptFileIfNeeded();
            AgentAtomicFile.WriteAllTextAtomic(FilePath, AgentModelHubJson.Serialize(config.Normalized()), restrictPermissions: true);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex switch
            {
                UnauthorizedAccessException => "没有权限写入模型配置中心文件夹。",
                IOException => "写入模型配置中心时出错，请确认磁盘空间充足、文件夹未被占用。",
                _ => "保存模型配置中心失败。",
            };
            return false;
        }
    }

    private void BackupCorruptFileIfNeeded()
    {
        if (!_corruptNeedsBackup || !File.Exists(FilePath)) return;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(RootDirectory, $"model-hub.corrupt-{stamp}.json");
        var suffix = 1;
        while (File.Exists(backup))
        {
            backup = Path.Combine(RootDirectory, $"model-hub.corrupt-{stamp}-{suffix}.json");
            suffix++;
        }

        File.Move(FilePath, backup);
        _corruptNeedsBackup = false;
    }
}

public sealed class FileAgentProfileSecretStore : IAgentProfileSecretStore
{
    public FileAgentProfileSecretStore(string? directory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Agent")
            : Path.GetFullPath(directory);
    }

    public string RootDirectory { get; }

    public string KeysDirectory => Path.Combine(RootDirectory, "keys");

    public string? LastError { get; private set; }

    private string PathFor(Guid profileId) => Path.Combine(KeysDirectory, $"{profileId:N}.secret");

    public bool HasKey(Guid profileId) => Load(profileId) is not null;

    public string? Load(Guid profileId)
    {
        LastError = null;
        var path = PathFor(profileId);
        if (!File.Exists(path)) return null;

        try
        {
            var envelope = AgentSecretEnvelopeJson.Deserialize(File.ReadAllText(path));
            if (envelope is null ||
                !string.Equals(envelope.Protector, AgentSecretProtector.CurrentName, StringComparison.Ordinal))
            {
                LastError = "该供应商的密钥文件无法识别，请重新保存。";
                return null;
            }

            var plaintext = AgentSecretProtector.Unprotect(envelope.Protector, envelope.Payload, RootDirectory);
            if (plaintext is null)
                LastError = "该供应商的密钥无法解密，请重新保存。";
            return plaintext;
        }
        catch (Exception)
        {
            LastError = "该供应商的密钥文件无法识别，请重新保存。";
            return null;
        }
    }

    public bool Save(Guid profileId, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            LastError = "密钥不能为空。";
            return false;
        }

        LastError = null;
        try
        {
            var (name, payload) = AgentSecretProtector.Protect(apiKey, RootDirectory);
            var json = AgentSecretEnvelopeJson.Serialize(new AgentSecretEnvelope(1, name, payload));
            var path = PathFor(profileId);
            AgentAtomicFile.WriteAllTextAtomic(path, json, restrictPermissions: true);

            if (!string.Equals(Load(profileId), apiKey, StringComparison.Ordinal))
            {
                try { File.Delete(path); } catch (Exception) { }
                LastError = "保存供应商密钥失败：写入后无法读回。";
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            LastError = "保存供应商密钥失败。";
            return false;
        }
    }

    public bool Clear(Guid profileId)
    {
        try
        {
            var path = PathFor(profileId);
            if (File.Exists(path)) File.Delete(path);
            LastError = null;
            return true;
        }
        catch (Exception)
        {
            LastError = "清除供应商密钥失败。";
            return false;
        }
    }

    /// <summary>清理已删除档案残留的孤立密钥文件，防止退役供应商凭证继续留在磁盘。</summary>
    public void PruneOrphans(IEnumerable<Guid> activeProfileIds)
    {
        try
        {
            if (!Directory.Exists(KeysDirectory)) return;
            var activeSet = activeProfileIds.Select(id => id.ToString("N")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(KeysDirectory, "*.secret"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!activeSet.Contains(stem))
                {
                    try { File.Delete(file); }
                    catch { /* 清理失败不影响主流程 */ }
                }
            }
        }
        catch
        {
            // 目录读取失败不影响主流程
        }
    }
}

public sealed class InMemoryAgentModelHubStore : IAgentModelHubStore
{
    private AgentModelHubConfig? _config;
    private string? _nextFailure;

    public InMemoryAgentModelHubStore(AgentModelHubConfig? initial = null) => _config = initial;

    public string? LastError { get; private set; }

    public AgentModelHubLoadResult Load() => new(_config, null);

    public bool Save(AgentModelHubConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (_nextFailure is not null)
        {
            LastError = _nextFailure;
            _nextFailure = null;
            return false;
        }

        _config = config.Normalized();
        LastError = null;
        return true;
    }

    public void FailNextSave(string message) => _nextFailure = message;
}

public sealed class InMemoryAgentProfileSecretStore : IAgentProfileSecretStore
{
    private readonly Dictionary<Guid, string> _keys = [];
    private string? _nextFailure;

    public string? LastError { get; private set; }

    public bool HasKey(Guid profileId) => _keys.TryGetValue(profileId, out var k) && !string.IsNullOrEmpty(k);

    public string? Load(Guid profileId) => _keys.TryGetValue(profileId, out var k) ? k : null;

    public bool Save(Guid profileId, string apiKey)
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

        _keys[profileId] = apiKey;
        LastError = null;
        return true;
    }

    public bool Clear(Guid profileId)
    {
        _keys.Remove(profileId);
        LastError = null;
        return true;
    }

    public void FailNextSave(string message) => _nextFailure = message;
}

internal static class AgentModelHubJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private sealed record ModelFile(
        string Id,
        string Note,
        string? ReasoningEffort = null,
        int? ContextLengthTokens = null,
        int? MaxOutputTokens = null);

    private sealed record ProfileFile(
        Guid Id,
        string Name,
        string PresetKey,
        string BaseUrl,
        IReadOnlyList<ModelFile>? Models,
        string ActiveModel,
        string SubagentModel,
        int TimeoutSeconds,
        DateTimeOffset UpdatedAt);

    private sealed record HubFile(
        int V,
        bool Enabled,
        bool SendContext,
        Guid? ActiveProfileId,
        IReadOnlyList<ProfileFile>? Profiles,
        int SubagentConcurrencyLimit,
        int ContextTurnLimit,
        double? Temperature,
        string SystemPromptAppendix,
        bool? ShareAppSummaries = null);

    public static string Serialize(AgentModelHubConfig config) => JsonSerializer.Serialize(
        new HubFile(
            AgentModelHubConfig.CurrentSchemaVersion,
            config.Enabled,
            config.SendContext,
            config.ActiveProfileId,
            config.Profiles.Select(p => new ProfileFile(
                p.Id,
                p.Name,
                p.PresetKey,
                p.BaseUrl,
                p.Models.Select(m => new ModelFile(
                    m.Id,
                    m.Note,
                    string.IsNullOrWhiteSpace(m.ReasoningEffort) ? null : m.ReasoningEffort,
                    m.ContextLengthTokens,
                    m.MaxOutputTokens)).ToArray(),
                p.ActiveModel,
                p.SubagentModel,
                p.TimeoutSeconds,
                p.UpdatedAt)).ToArray(),
            config.SubagentConcurrencyLimit,
            config.ContextTurnLimit,
            config.Temperature,
            config.SystemPromptAppendix,
            config.ShareAppSummaries),
        Options);

    public static bool TryDeserialize(string json, out AgentModelHubConfig config)
    {
        config = AgentModelHubConfig.Default;
        if (string.IsNullOrWhiteSpace(json)) return false;

        HubFile? file;
        try
        {
            file = JsonSerializer.Deserialize<HubFile>(json, Options);
        }
        catch (JsonException)
        {
            return false;
        }

        if (file is null || file.V != AgentModelHubConfig.CurrentSchemaVersion) return false;
        if (file.Profiles is null || file.Profiles.Count == 0) return false;

        var profiles = new List<AgentProviderProfile>(file.Profiles.Count);
        foreach (var item in file.Profiles)
        {
            if (item is null || item.Id == Guid.Empty || item.BaseUrl is null || item.ActiveModel is null)
                return false;

            var models = (item.Models ?? [])
                .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.Id))
                .Select(m => new AgentConfiguredModel(
                    m.Id,
                    m.Note ?? string.Empty,
                    m.ReasoningEffort ?? string.Empty,
                    m.ContextLengthTokens,
                    m.MaxOutputTokens).Normalized())
                .ToArray();

            profiles.Add(new AgentProviderProfile(
                item.Id,
                item.Name ?? string.Empty,
                item.PresetKey ?? "custom",
                item.BaseUrl,
                models,
                item.ActiveModel,
                item.SubagentModel ?? string.Empty,
                item.TimeoutSeconds <= 0 ? AgentModelSettings.DefaultTimeoutSeconds : item.TimeoutSeconds,
                item.UpdatedAt == default ? DateTimeOffset.Now : item.UpdatedAt));
        }

        config = new AgentModelHubConfig(
            file.V,
            file.Enabled,
            file.SendContext,
            file.ActiveProfileId,
            profiles,
            file.SubagentConcurrencyLimit <= 0
                ? AgentModelHubConfig.DefaultSubagentConcurrency
                : file.SubagentConcurrencyLimit,
            file.ContextTurnLimit <= 0
                ? AgentModelHubConfig.DefaultContextTurnLimit
                : file.ContextTurnLimit,
            file.Temperature,
            file.SystemPromptAppendix ?? string.Empty,
            // 旧文件没有这个字段：按 false 读入，不升 SchemaVersion。
            file.ShareAppSummaries ?? false).Normalized();
        return true;
    }
}
