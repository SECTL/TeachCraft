using System.Text.Json;

namespace TeachCraft.Core.Agent;

/// <summary>
/// 落在 %LOCALAPPDATA%\TeachCraft\Agent\model-settings.json。
/// 只存连接设置：开关、地址、模型名、是否发上下文、超时秒数——
/// 绝不写 API Key，密钥单独走加密的 <see cref="IAgentSecretStore"/>。
/// 写盘走 .tmp + File.Move：进程中途被杀不会留下半截 JSON；
/// 读到的文件损坏时先留备份再按默认设置处理，绝不让一次保存盖掉现场。
/// </summary>
public sealed class FileAgentModelSettingsStore : IAgentModelSettingsStore
{
    private const string FileName = "model-settings.json";

    private bool _corruptNeedsBackup;

    public FileAgentModelSettingsStore(string? directory = null)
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

    public AgentModelSettingsLoadResult Load()
    {
        LastError = null;
        if (!File.Exists(FilePath)) return new AgentModelSettingsLoadResult(AgentModelSettings.Default, null);

        try
        {
            var json = File.ReadAllText(FilePath);
            if (AgentModelSettingsJson.TryDeserialize(json, out var settings))
                return new AgentModelSettingsLoadResult(settings, null);

            _corruptNeedsBackup = true;
            return new AgentModelSettingsLoadResult(
                AgentModelSettings.Default, "模型连接设置文件无法识别，已按默认设置处理；原文件会保留一份备份。");
        }
        catch (Exception)
        {
            _corruptNeedsBackup = true;
            return new AgentModelSettingsLoadResult(
                AgentModelSettings.Default, "模型连接设置读取失败，已按默认设置处理；原文件会保留一份备份。");
        }
    }

    public bool Save(AgentModelSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        LastError = null;

        try
        {
            Directory.CreateDirectory(RootDirectory);
            BackupCorruptFileIfNeeded();
            AgentAtomicFile.WriteAllTextAtomic(FilePath, AgentModelSettingsJson.Serialize(settings), restrictPermissions: true);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex switch
            {
                UnauthorizedAccessException => "没有权限写入模型连接设置文件夹。",
                IOException => "写入模型连接设置时出错，请确认磁盘空间充足、文件夹未被占用。",
                _ => "保存模型连接设置失败。",
            };
            return false;
        }
    }

    private void BackupCorruptFileIfNeeded()
    {
        if (!_corruptNeedsBackup || !File.Exists(FilePath)) return;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(RootDirectory, $"model-settings.corrupt-{stamp}.json");
        var suffix = 1;
        while (File.Exists(backup))
        {
            backup = Path.Combine(RootDirectory, $"model-settings.corrupt-{stamp}-{suffix}.json");
            suffix++;
        }

        File.Move(FilePath, backup);
        _corruptNeedsBackup = false;
    }
}

/// <summary>落盘形状：V 是结构版本，字段与界面一一对应；故意没有密钥字段，密钥永远不进这份文件。</summary>
internal sealed record AgentModelSettingsFile(
    int V,
    bool Enabled,
    string BaseUrl,
    string Model,
    bool SendContext,
    int TimeoutSeconds);

/// <summary>序列化与结构校验：版本不对、字段缺失、超时越界一律当作「文件无法识别」，由上层备份现场。</summary>
internal static class AgentModelSettingsJson
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string Serialize(AgentModelSettings settings) => JsonSerializer.Serialize(
        new AgentModelSettingsFile(
            CurrentVersion,
            settings.Enabled,
            settings.BaseUrl,
            settings.Model,
            settings.SendContext,
            settings.TimeoutSeconds),
        Options);

    /// <summary>
    /// 反序列化并做结构校验。版本缺失或不是 1、字符串字段缺失、超时秒数越界一律返回 false，
    /// 让上层按「文件无法识别」处理并备份现场，而不是带着半截数据继续跑。
    /// </summary>
    public static bool TryDeserialize(string json, out AgentModelSettings settings)
    {
        settings = AgentModelSettings.Default;
        if (string.IsNullOrWhiteSpace(json)) return false;

        AgentModelSettingsFile? file;
        try
        {
            file = JsonSerializer.Deserialize<AgentModelSettingsFile>(json, Options);
        }
        catch (JsonException)
        {
            return false;
        }

        if (file is null || file.V != CurrentVersion) return false;
        if (file.BaseUrl is null || file.Model is null) return false;
        if (file.TimeoutSeconds < AgentModelSettings.MinTimeoutSeconds
            || file.TimeoutSeconds > AgentModelSettings.MaxTimeoutSeconds) return false;

        settings = new AgentModelSettings(
            file.Enabled, file.BaseUrl, file.Model, file.SendContext, file.TimeoutSeconds);
        return true;
    }
}
