using System;
using System.IO;
using System.Text.Json;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 全局唤起的本机设置。只有两个字段：开没开、用哪个组合键。
/// 它是一份**独立的小型本机设置**，不写进命令面板的最近使用文件，也不改那个文件的格式。
/// </summary>
public sealed record GlobalSummonSettings(bool Enabled, string Gesture)
{
    /// <summary>默认关闭：全局热键必须由老师明确开启。</summary>
    public static GlobalSummonSettings Default { get; } =
        new(false, GlobalShortcutGesture.Default.Normalized);
}

/// <summary>设置的读写面。读取永不抛：文件坏了按默认关闭处理。</summary>
public interface IGlobalSummonSettingsStore
{
    GlobalSummonSettings Load();

    bool Save(GlobalSummonSettings settings);

    string? LastError { get; }

    string FilePath { get; }
}

/// <summary>
/// 落在 <c>%LOCALAPPDATA%\TeachCraft\GlobalSummon\settings.json</c>。
/// 读取不抛、写入走 .tmp + File.Move：设置存不下不该拦住启动，也不该留下半截文件。
/// </summary>
public sealed class FileGlobalSummonSettingsStore : IGlobalSummonSettingsStore
{
    private const string FileName = "settings.json";

    public FileGlobalSummonSettingsStore(string? directory = null)
    {
        Directory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "GlobalSummon")
            : Path.GetFullPath(directory);
    }

    public string Directory { get; }

    public string FilePath => Path.Combine(Directory, FileName);

    public string? LastError { get; private set; }

    public GlobalSummonSettings Load()
    {
        LastError = null;

        try
        {
            if (!File.Exists(FilePath)) return GlobalSummonSettings.Default;

            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return GlobalSummonSettings.Default;

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return GlobalSummonSettings.Default;

            var enabled = root.TryGetProperty("enabled", out var enabledElement)
                          && enabledElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                          && enabledElement.GetBoolean();

            var gesture = root.TryGetProperty("gesture", out var gestureElement)
                          && gestureElement.ValueKind == JsonValueKind.String
                ? gestureElement.GetString()
                : null;

            // 存坏的组合键按建议值处理：宁可回到一个能用的默认值，也不要凭空注册一个怪键。
            var parsed = GlobalShortcutGesture.TryParse(gesture, out var valid, out _)
                ? valid.Normalized
                : GlobalSummonSettings.Default.Gesture;

            return new GlobalSummonSettings(enabled, parsed);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return GlobalSummonSettings.Default;
        }
    }

    public bool Save(GlobalSummonSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        LastError = null;

        try
        {
            System.IO.Directory.CreateDirectory(Directory);

            var payload = new
            {
                schemaVersion = 1,
                enabled = settings.Enabled,
                gesture = settings.Gesture,
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json);
                File.Move(temporary, FilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    try { File.Delete(temporary); } catch (Exception) { /* 临时文件清不掉不影响结果 */ }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }
}

/// <summary>内存版设置：走查通道与测试一律注入它，一次截图也不写本机目录。</summary>
public sealed class InMemoryGlobalSummonSettingsStore : IGlobalSummonSettingsStore
{
    private GlobalSummonSettings _settings;

    public InMemoryGlobalSummonSettingsStore(GlobalSummonSettings? initial = null)
    {
        _settings = initial ?? GlobalSummonSettings.Default;
    }

    public string FilePath => "(memory)";

    public string? LastError => null;

    public int SaveCount { get; private set; }

    public GlobalSummonSettings Load() => _settings;

    public bool Save(GlobalSummonSettings settings)
    {
        _settings = settings;
        SaveCount++;
        return true;
    }
}
