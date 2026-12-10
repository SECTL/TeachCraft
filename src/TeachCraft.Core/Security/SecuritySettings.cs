using System.Text.Json;

namespace TeachCraft.Core.Security;

/// <summary>
/// 应用安全与自动锁定偏好。默认全部关闭（AutoLockEnabled = false）：
/// 未由教师主动启用时，不监控闲置锁定，也不弹窗索取系统凭据。
/// </summary>
public sealed record SecuritySettings(
    bool AutoLockEnabled = false,
    int IdleTimeoutMinutes = SecuritySettings.DefaultIdleTimeoutMinutes,
    bool ObscureContentWhenLocked = false)
{
    public const int DefaultIdleTimeoutMinutes = 10;
    public const int MinIdleTimeoutMinutes = 1;
    public const int MaxIdleTimeoutMinutes = 120;

    public static IReadOnlyList<int> PresetMinutes { get; } = [1, 3, 5, 10, 15, 30, 60];

    public static SecuritySettings Default { get; } = new();

    public static int ClampTimeoutMinutes(int minutes) =>
        Math.Clamp(minutes, MinIdleTimeoutMinutes, MaxIdleTimeoutMinutes);

    public SecuritySettings Normalize() =>
        this with { IdleTimeoutMinutes = ClampTimeoutMinutes(IdleTimeoutMinutes) };
}

public interface ISecuritySettingsStore
{
    SecuritySettings Load();
    void Save(SecuritySettings settings);
    bool TrySave(SecuritySettings settings) { Save(settings); return true; }
    string Path { get; }
    string? LastError => null;
}

/// <summary>走查与测试默认用的空存储：始终返回默认关闭设置，不读写磁盘。</summary>
public sealed class NoopSecuritySettingsStore : ISecuritySettingsStore
{
    public SecuritySettings Load() => SecuritySettings.Default;
    public void Save(SecuritySettings settings) { }
    public string Path => string.Empty;
}

/// <summary>落在 %LOCALAPPDATA%\TeachCraft\Security\settings.json。</summary>
public sealed class FileSecuritySettingsStore : ISecuritySettingsStore
{
    public const string SettingsLoadFailedReason = "安全设置配置文件损坏，已恢复为默认关闭。";
    private const string FileName = "settings.json";
    private readonly string _path;
    private string? _lastError;

    public FileSecuritySettingsStore(string? directory = null)
    {
        var dir = directory ?? GetDefaultDirectory();
        _path = System.IO.Path.Combine(dir, FileName);
    }

    public static string GetDefaultDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(baseDir))
            baseDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData",
                "Local");
        return System.IO.Path.Combine(baseDir, "TeachCraft", "Security");
    }

    public string Path => _path;
    public string? LastError => _lastError;

    public SecuritySettings Load()
    {
        var text = ReadAllOrNull(_path);
        if (text is null)
        {
            _lastError = File.Exists(_path) ? SettingsLoadFailedReason : null;
            return SecuritySettings.Default;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            _lastError = null;
            return new SecuritySettings(
                AutoLockEnabled: ReadBool(root, "AutoLockEnabled", false),
                IdleTimeoutMinutes: SecuritySettings.ClampTimeoutMinutes(
                    ReadInt(root, "IdleTimeoutMinutes", SecuritySettings.DefaultIdleTimeoutMinutes)),
                ObscureContentWhenLocked: ReadBool(root, "ObscureContentWhenLocked", false));
        }
        catch (Exception)
        {
            _lastError = SettingsLoadFailedReason;
            return SecuritySettings.Default;
        }
    }

    public void Save(SecuritySettings settings) => TrySave(settings);

    public bool TrySave(SecuritySettings settings)
    {
        var normalized = settings.Normalize();
        var json = JsonSerializer.Serialize(new
        {
            normalized.AutoLockEnabled,
            normalized.IdleTimeoutMinutes,
            normalized.ObscureContentWhenLocked,
        }, new JsonSerializerOptions { WriteIndented = true });

        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
            _lastError = null;
            return true;
        }
        catch (Exception)
        {
            _lastError = "保存安全设置失败，请检查本机写入权限。";
            return false;
        }
    }

    private static string? ReadAllOrNull(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool ReadBool(JsonElement root, string name, bool fallback)
        => root.TryGetProperty(name, out var prop)
           && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : fallback;

    private static int ReadInt(JsonElement root, string name, int fallback)
        => root.TryGetProperty(name, out var prop)
           && prop.ValueKind == JsonValueKind.Number
           && prop.TryGetInt32(out var value)
            ? value
            : fallback;
}
