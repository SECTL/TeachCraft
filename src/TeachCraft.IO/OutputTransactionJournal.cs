using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeachCraft.IO;

/// <summary>
/// 一条事务记录。只写输出路径、随机事务 ID、时间与阶段——
/// **不记录**学生姓名、成绩或任何文件内容，也不记录暂存区里的相对文件名
/// （多文件归档的文件名里往往就是学生姓名）。
/// </summary>
public sealed record OutputTransactionJournalEntry(
    string Id,
    string TargetPath,
    string StagingPath,
    OutputTargetKind Kind,
    OutputDirectoryMode DirectoryMode,
    OutputTransactionPhase Phase,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

/// <summary>扫描事务记录的结果。</summary>
public sealed record OutputTransactionJournalScan(
    IReadOnlyList<OutputTransactionJournalEntry> Entries,
    IReadOnlyList<string> UnreadableFiles);

/// <summary>
/// 事务日志：<c>active\&lt;目标哈希&gt;.json</c> 是进行中的事务，
/// <c>journal.log</c> 是只追加的阶段流水（人工排查用）。
/// </summary>
public sealed class OutputTransactionJournal
{
    private const long LogRotateThreshold = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IOutputFileSystem _fs;
    private readonly TimeProvider _time;

    public OutputTransactionJournal(
        string? directory = null,
        IOutputFileSystem? fileSystem = null,
        TimeProvider? timeProvider = null)
    {
        _fs = fileSystem ?? PhysicalOutputFileSystem.Instance;
        _time = timeProvider ?? TimeProvider.System;
        Directory = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory!;
    }

    /// <summary>默认落在 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。</summary>
    public static string DefaultDirectory
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.Combine(Path.GetTempPath(), "TeachCraft");

            return Path.Combine(local, "TeachCraft", "OutputTransactions");
        }
    }

    public string Directory { get; }

    public string ActiveDirectory => Path.Combine(Directory, OutputTransactionPaths.ActiveFolder);

    public string LogPath => Path.Combine(Directory, OutputTransactionPaths.LogFileName);

    public string RecoveryReportPath => Path.Combine(Directory, OutputTransactionPaths.RecoveryReportFileName);

    public string EntryPath(string targetPath) =>
        Path.Combine(ActiveDirectory, OutputTransactionPaths.EntryFileName(OutputPathGuard.Normalize(targetPath)));

    /// <summary>原子写入一条事务记录。写不进去必须让调用方知道——没有记录的暂存区无法在下次启动时恢复。</summary>
    public void WriteEntry(OutputTransactionJournalEntry entry)
    {
        _fs.CreateDirectory(ActiveDirectory);

        var path = EntryPath(entry.TargetPath);
        var temp = path + ".tmp";
        _fs.WriteAllText(temp, Serialize(entry));
        _fs.MoveFile(temp, path, overwrite: true);
    }

    public void RemoveEntry(string targetPath)
    {
        var path = EntryPath(targetPath);
        if (_fs.FileExists(path)) _fs.DeleteFile(path);
    }

    /// <summary>按目标读取记录；不存在或无法解析都返回 null。</summary>
    public OutputTransactionJournalEntry? TryReadEntry(string targetPath)
    {
        try
        {
            var path = EntryPath(targetPath);
            if (!_fs.FileExists(path)) return null;
            return Deserialize(_fs.ReadAllText(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public OutputTransactionJournalScan Scan()
    {
        var entries = new List<OutputTransactionJournalEntry>();
        var unreadable = new List<string>();

        if (!_fs.DirectoryExists(ActiveDirectory))
            return new OutputTransactionJournalScan(entries, unreadable);

        foreach (var file in _fs.EnumerateFiles(ActiveDirectory, recursive: false).OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                var entry = Deserialize(_fs.ReadAllText(file));
                if (entry is null) unreadable.Add(file);
                else entries.Add(entry);
            }
            catch (Exception)
            {
                unreadable.Add(file);
            }
        }

        return new OutputTransactionJournalScan(entries, unreadable);
    }

    /// <summary>追加一行阶段流水。写失败不影响导出结果。</summary>
    public void TryAppendLog(string id, string targetPath, OutputTransactionPhase phase, string? note = null)
    {
        try
        {
            _fs.CreateDirectory(Directory);
            RotateLogIfNeeded();

            var line = new StringBuilder()
                .Append(_time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"))
                .Append("  txn=").Append(id)
                .Append("  phase=").Append(phase)
                .Append("  target=").Append(targetPath);
            if (!string.IsNullOrEmpty(note)) line.Append("  note=").Append(note);

            _fs.AppendAllText(LogPath, line.Append(Environment.NewLine).ToString());
        }
        catch (Exception)
        {
            // 流水只是给人看的，写不进去不能把导出带崩。
        }
    }

    /// <summary>把一次启动恢复的结果写成可读诊断。</summary>
    public void TryWriteRecoveryReport(IReadOnlyList<OutputRecoveryItem> items)
    {
        if (items.Count == 0) return;

        try
        {
            _fs.CreateDirectory(Directory);

            var text = new StringBuilder()
                .AppendLine($"恢复时间（UTC）：{_time.GetUtcNow():yyyy-MM-dd HH:mm:ss}")
                .AppendLine($"处理条目：{items.Count}")
                .AppendLine();

            foreach (var item in items)
            {
                text.AppendLine($"[{item.Action}] 事务 {item.TransactionId}")
                    .AppendLine($"  目标：{item.TargetPath}")
                    .AppendLine($"  暂存：{item.StagingPath}")
                    .AppendLine($"  说明：{item.Message}")
                    .AppendLine();
            }

            _fs.WriteAllText(RecoveryReportPath, text.ToString());
        }
        catch (Exception)
        {
            // 诊断写不出来不影响恢复结果本身。
        }
    }

    private void RotateLogIfNeeded()
    {
        if (!_fs.FileExists(LogPath)) return;
        if (_fs.GetFileLength(LogPath) < LogRotateThreshold) return;

        _fs.MoveFile(LogPath, LogPath + ".1", overwrite: true);
    }

    internal static string Serialize(OutputTransactionJournalEntry entry) =>
        JsonSerializer.Serialize(entry, JsonOptions);

    internal static OutputTransactionJournalEntry? Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var entry = JsonSerializer.Deserialize<OutputTransactionJournalEntry>(json, JsonOptions);
        if (entry is null) return null;
        if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.TargetPath)) return null;
        return entry;
    }
}
