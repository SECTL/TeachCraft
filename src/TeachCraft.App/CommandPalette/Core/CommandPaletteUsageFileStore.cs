using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 落在 <c>%LOCALAPPDATA%\TeachCraft\CommandPalette\usage.json</c>。
///
/// 两条硬规矩：
/// 1. 读取绝不抛——文件损坏、权限不足、版本不认识，一律按空记录处理并记住「该备份」，
///    主界面启动不能被最近使用列表挡住；
/// 2. 写盘走 .tmp + File.Move，并且**先备份再覆盖**：坏掉的那份是现场，
///    不能让第一次保存把它无声抹掉。
/// </summary>
public sealed class CommandPaletteUsageFileStore : ICommandPaletteUsageStore
{
    private const string FileName = "usage.json";

    /// <summary>当前记录格式版本。读到更高的版本按「不认识」处理。</summary>
    public const int CurrentSchemaVersion = 1;

    private bool _corruptNeedsBackup;

    public CommandPaletteUsageFileStore(string? directory = null)
    {
        Directory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "CommandPalette")
            : Path.GetFullPath(directory);
    }

    public string Directory { get; }

    public string FilePath => Path.Combine(Directory, FileName);

    public string? LastError { get; private set; }

    public string? CorruptBackupPath { get; private set; }

    public CommandPaletteUsage Load()
    {
        LastError = null;

        try
        {
            if (!File.Exists(FilePath)) return CommandPaletteUsage.Empty;

            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return CommandPaletteUsage.Empty;

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return MarkCorrupt();

            if (root.TryGetProperty("schemaVersion", out var version)
                && version.ValueKind == JsonValueKind.Number
                && version.TryGetInt32(out var parsedVersion)
                && parsedVersion > CurrentSchemaVersion)
            {
                return MarkCorrupt();
            }

            if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return MarkCorrupt();

            var parsed = new List<CommandPaletteUsageEntry>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) continue;
                var commandId = id.GetString();
                if (string.IsNullOrWhiteSpace(commandId)) continue;

                var lastUsed = DateTimeOffset.MinValue;
                if (entry.TryGetProperty("lastUsedUtc", out var time)
                    && time.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(
                        time.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var parsedTime))
                {
                    lastUsed = parsedTime;
                }

                var count = 1;
                if (entry.TryGetProperty("useCount", out var useCount)
                    && useCount.ValueKind == JsonValueKind.Number
                    && useCount.TryGetInt32(out var parsedCount)
                    && parsedCount > 0)
                {
                    count = parsedCount;
                }

                parsed.Add(new CommandPaletteUsageEntry(commandId.Trim(), lastUsed, count));
            }

            return CommandPaletteUsage.FromEntries(parsed);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return MarkCorrupt();
        }
    }

    public bool Save(CommandPaletteUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        LastError = null;

        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            BackupCorruptFileIfNeeded();

            var payload = new
            {
                schemaVersion = CurrentSchemaVersion,
                // 只写 ID、时间与次数：查询文字、学生数据、文件内容一个都不落盘。
                entries = usage.Entries.Select(e => new
                {
                    id = e.CommandId,
                    lastUsedUtc = e.LastUsedUtc.ToString("O", CultureInfo.InvariantCulture),
                    useCount = e.UseCount,
                }).ToArray(),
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

    private CommandPaletteUsage MarkCorrupt()
    {
        _corruptNeedsBackup = true;
        return CommandPaletteUsage.Empty;
    }

    private void BackupCorruptFileIfNeeded()
    {
        if (!_corruptNeedsBackup || !File.Exists(FilePath)) return;

        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backup = Path.Combine(Directory, $"usage.corrupt-{stamp}.json");
        var suffix = 1;
        while (File.Exists(backup))
        {
            backup = Path.Combine(Directory, $"usage.corrupt-{stamp}-{suffix}.json");
            suffix++;
        }

        File.Copy(FilePath, backup, overwrite: false);
        CorruptBackupPath = backup;
        _corruptNeedsBackup = false;
    }
}
