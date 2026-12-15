using System.Text;

namespace TeachCraft.IO;

/// <summary>启动恢复对一条遗留事务的处理结果。</summary>
public sealed record OutputRecoveryItem(
    string TransactionId,
    string TargetPath,
    string StagingPath,
    OutputRecoveryAction Action,
    string Message);

/// <summary>一次启动恢复的完整结果。</summary>
public sealed record OutputRecoveryReport(IReadOnlyList<OutputRecoveryItem> Items, DateTimeOffset StartedUtc)
{
    /// <summary>是否有需要用户知道、但我们没有擅自处理的东西。</summary>
    public bool NeedsAttention => Items.Any(i =>
        i.Action is OutputRecoveryAction.NeedsAttention or OutputRecoveryAction.Unreadable);

    /// <summary>已自动清理 / 恢复的条目数。</summary>
    public int HandledCount => Items.Count(i => i.Action is
        OutputRecoveryAction.CleanedStaging or OutputRecoveryAction.CleanedBackup
        or OutputRecoveryAction.RestoredOldTarget or OutputRecoveryAction.AlreadyGone);

    /// <summary>给状态栏 / 提示条用的可读文本。</summary>
    public string ToDisplayText()
    {
        if (Items.Count == 0) return "没有遗留的输出事务。";

        var text = new StringBuilder();
        foreach (var item in Items)
        {
            text.AppendLine($"· {item.Message}")
                .AppendLine($"  目标：{item.TargetPath}");
            if (item.Action == OutputRecoveryAction.NeedsAttention)
                text.AppendLine($"  暂存区：{item.StagingPath}");
        }

        return text.ToString().TrimEnd();
    }
}

/// <summary>
/// 启动恢复：扫描事务日志里没跑完的事务，按磁盘现状决定怎么处理。
///
/// 原则：**能证明安全的才动手**——没发布过的暂存文件直接清掉；
/// 发布中断但旧目标还没就位的把备份放回去；判断不了的只报告，一个字节都不删。
/// </summary>
public sealed class OutputRecoveryStore
{
    private readonly OutputTransactionJournal _journal;
    private readonly IOutputFileSystem _fs;
    private readonly TimeProvider _time;

    public OutputRecoveryStore(
        string? journalDirectory = null,
        IOutputFileSystem? fileSystem = null,
        TimeProvider? timeProvider = null)
    {
        _fs = fileSystem ?? PhysicalOutputFileSystem.Instance;
        _time = timeProvider ?? TimeProvider.System;
        _journal = new OutputTransactionJournal(journalDirectory, _fs, _time);
    }

    public string JournalDirectory => _journal.Directory;

    /// <summary>只看不动：列出事务日志里还没结束的事务。</summary>
    public OutputTransactionJournalScan Scan() => _journal.Scan();

    /// <summary>处理所有遗留事务并写一份可读诊断。</summary>
    public OutputRecoveryReport Recover()
    {
        var started = _time.GetUtcNow();
        var scan = _journal.Scan();
        var items = new List<OutputRecoveryItem>();

        foreach (var entry in scan.Entries)
            items.Add(RecoverEntry(entry, _fs, _journal, _time, removeStagingRoot: true, ownerKnownDead: false));

        foreach (var file in scan.UnreadableFiles)
            items.Add(new OutputRecoveryItem(
                Path.GetFileNameWithoutExtension(file),
                "(未知)",
                "(未知)",
                OutputRecoveryAction.Unreadable,
                $"事务记录「{file}」无法解析，未删除任何文件。"));

        if (items.Count > 0)
        {
            _journal.TryWriteRecoveryReport(items);
            foreach (var item in items)
                _journal.TryAppendLog(item.TransactionId, item.TargetPath, OutputTransactionPhase.RolledBack, item.Message);
        }

        return new OutputRecoveryReport(items, started);
    }

    /// <summary>处理单条遗留事务。<paramref name="ownerKnownDead"/> 为真时跳过「是否有人在写」的检查。</summary>
    internal static OutputRecoveryItem RecoverEntry(
        OutputTransactionJournalEntry entry,
        IOutputFileSystem fs,
        OutputTransactionJournal journal,
        TimeProvider time,
        bool removeStagingRoot,
        bool ownerKnownDead)
    {
        var staging = entry.StagingPath;

        OutputRecoveryItem Item(OutputRecoveryAction action, string message) =>
            new(entry.Id, entry.TargetPath, staging, action, message);

        if (string.IsNullOrWhiteSpace(staging))
            return Item(OutputRecoveryAction.Unreadable, "事务记录缺少暂存区路径，未删除任何文件。");

        if (!ownerKnownDead && IsLive(fs, entry))
            return Item(OutputRecoveryAction.InProgress, "另一个写入者仍在进行，已跳过。");

        if (!fs.DirectoryExists(staging))
        {
            TryRemoveEntry(journal, entry);
            return Item(OutputRecoveryAction.AlreadyGone, "暂存区已不存在，已移除事务记录。");
        }

        switch (entry.Phase)
        {
            case OutputTransactionPhase.Committed:
            case OutputTransactionPhase.RolledBack:
                CleanStaging(fs, staging, removeStagingRoot);
                TryRemoveEntry(journal, entry);
                return Item(OutputRecoveryAction.CleanedStaging, "已清理上次遗留的暂存文件。");

            case OutputTransactionPhase.Preparing:
            case OutputTransactionPhase.Staging:
                if (HasBackup(fs, staging, entry))
                    return Item(OutputRecoveryAction.NeedsAttention,
                        $"事务记录显示尚未发布，但暂存区里已有旧文件备份（{staging}），无法判断，已原样保留。");

                CleanStaging(fs, staging, removeStagingRoot);
                TryRemoveEntry(journal, entry);
                return Item(OutputRecoveryAction.CleanedStaging, "未发布的暂存文件已清除，输出目标未受影响。");

            default:
                return RecoverPublishing(entry, fs, journal, removeStagingRoot, Item);
        }
    }

    private static OutputRecoveryItem RecoverPublishing(
        OutputTransactionJournalEntry entry,
        IOutputFileSystem fs,
        OutputTransactionJournal journal,
        bool removeStagingRoot,
        Func<OutputRecoveryAction, string, OutputRecoveryItem> item)
    {
        var staging = entry.StagingPath;
        var stageRoot = Path.Combine(staging, OutputTransactionPaths.StageFolder);
        var backupRoot = Path.Combine(staging, OutputTransactionPaths.BackupFolder);
        var target = entry.TargetPath;
        var name = Path.GetFileName(target);

        if (entry.Kind == OutputTargetKind.File)
        {
            var staged = Path.Combine(stageRoot, name);
            var backup = Path.Combine(backupRoot, name);
            var hasBackup = fs.FileExists(backup);
            var hasStaged = fs.FileExists(staged);
            var hasTarget = fs.FileExists(target) || fs.DirectoryExists(target);

            if (hasBackup && !hasTarget)
            {
                // 旧目标已备份、新文件还没就位：把旧文件放回去。
                var directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory)) fs.CreateDirectory(directory);
                fs.MoveFile(backup, target, overwrite: true);
                CleanStaging(fs, staging, removeStagingRoot);
                TryRemoveEntry(journal, entry);
                return item(OutputRecoveryAction.RestoredOldTarget, "发布中断时旧文件尚未就位，已恢复旧文件。");
            }

            if (hasBackup && hasTarget)
            {
                // 替换是原子的：目标要么还是旧文件、要么已是完整的新文件，备份多余。
                CleanStaging(fs, staging, removeStagingRoot);
                TryRemoveEntry(journal, entry);
                return item(OutputRecoveryAction.CleanedBackup, "输出目标已完整，旧的备份已清除。");
            }

            if (hasTarget && hasStaged)
                return item(OutputRecoveryAction.NeedsAttention,
                    $"无法判断「{target}」是旧文件还是新文件，暂存区原样保留在 {staging}，请人工核对。");

            CleanStaging(fs, staging, removeStagingRoot);
            TryRemoveEntry(journal, entry);
            return item(OutputRecoveryAction.CleanedStaging, "发布尚未改动输出目标，未发布的暂存文件已清除。");
        }

        if (entry.DirectoryMode == OutputDirectoryMode.Replace)
        {
            var backup = Path.Combine(backupRoot, name);
            var hasBackup = fs.DirectoryExists(backup);
            var hasStaged = fs.DirectoryExists(stageRoot);
            var hasTarget = fs.DirectoryExists(target);

            if (hasBackup && !hasTarget)
            {
                var directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory)) fs.CreateDirectory(directory);
                fs.MoveDirectory(backup, target);
                CleanStaging(fs, staging, removeStagingRoot);
                TryRemoveEntry(journal, entry);
                return item(OutputRecoveryAction.RestoredOldTarget, "发布中断时旧文件夹尚未就位，已恢复旧文件夹。");
            }

            if (hasBackup && hasTarget && !hasStaged)
            {
                CleanStaging(fs, staging, removeStagingRoot);
                TryRemoveEntry(journal, entry);
                return item(OutputRecoveryAction.CleanedBackup, "输出文件夹已完整，旧的备份已清除。");
            }

            if (hasTarget && hasStaged)
                return item(OutputRecoveryAction.NeedsAttention,
                    $"无法判断「{target}」是旧内容还是新内容，暂存区原样保留在 {staging}，请人工核对。");

            CleanStaging(fs, staging, removeStagingRoot);
            TryRemoveEntry(journal, entry);
            return item(OutputRecoveryAction.CleanedStaging, "发布尚未改动输出文件夹，未发布的暂存文件已清除。");
        }

        return RecoverMergedPublish(entry, fs, journal, removeStagingRoot, item);
    }

    /// <summary>
    /// 合并发布按暂存区里的发布日志逆序回滚。
    /// 日志只留在暂存区（与成品文件放在一起），中央事务日志里没有它——文件名里可能就是学生姓名。
    /// </summary>
    private static OutputRecoveryItem RecoverMergedPublish(
        OutputTransactionJournalEntry entry,
        IOutputFileSystem fs,
        OutputTransactionJournal journal,
        bool removeStagingRoot,
        Func<OutputRecoveryAction, string, OutputRecoveryItem> item)
    {
        var staging = entry.StagingPath;
        var logPath = Path.Combine(staging, OutputTransactionPaths.PublishLogFileName);
        var target = entry.TargetPath;

        if (!fs.FileExists(logPath))
        {
            // 一个文件都还没开始发布。
            CleanStaging(fs, staging, removeStagingRoot);
            TryRemoveEntry(journal, entry);
            return item(OutputRecoveryAction.CleanedStaging, "发布尚未改动输出文件夹，未发布的暂存文件已清除。");
        }

        List<PublishLogEntry> entries;
        try
        {
            entries = PublishLogEntry.Parse(fs.ReadAllText(logPath));
        }
        catch (Exception)
        {
            return item(OutputRecoveryAction.NeedsAttention,
                $"多文件发布在中途中断，发布日志无法解析，暂存区原样保留在 {staging}，请人工核对。");
        }

        var restored = 0;
        var removed = 0;

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var logEntry = entries[i];
            var finalPath = Path.Combine(target, logEntry.RelativePath);

            try
            {
                switch (logEntry.Kind)
                {
                    case 'C':
                        if (fs.FileExists(finalPath))
                        {
                            fs.DeleteFile(finalPath);
                            removed++;
                        }
                        break;

                    case 'R':
                        var backup = Path.Combine(staging, OutputTransactionPaths.BackupFolder, logEntry.RelativePath);
                        if (!fs.FileExists(backup))
                            return item(OutputRecoveryAction.NeedsAttention,
                                $"多文件发布在中途中断，且「{logEntry.RelativePath}」的旧文件备份缺失，暂存区原样保留在 {staging}，请人工核对。");

                        fs.MoveFile(backup, finalPath, overwrite: true);
                        restored++;
                        break;

                    case 'D':
                        if (fs.DirectoryExists(finalPath)
                            && fs.EnumerateFiles(finalPath, recursive: false).Count == 0
                            && fs.EnumerateDirectories(finalPath, recursive: false).Count == 0)
                        {
                            fs.DeleteDirectory(finalPath, recursive: false);
                        }
                        break;
                }
            }
            catch (Exception)
            {
                return item(OutputRecoveryAction.NeedsAttention,
                    $"多文件发布在中途中断，回滚「{logEntry.RelativePath}」失败，暂存区原样保留在 {staging}，请人工核对。");
            }
        }

        CleanStaging(fs, staging, removeStagingRoot);
        TryRemoveEntry(journal, entry);

        return restored > 0 || removed > 0
            ? item(OutputRecoveryAction.RestoredOldTarget,
                $"多文件发布在中途中断，已按发布日志逆序回滚（恢复 {restored} 个旧文件、删除 {removed} 个未完成的新文件）。")
            : item(OutputRecoveryAction.CleanedStaging, "发布尚未改动输出文件夹，未发布的暂存文件已清除。");
    }

    private static bool HasBackup(IOutputFileSystem fs, string staging, OutputTransactionJournalEntry entry)
    {
        var backupRoot = Path.Combine(staging, OutputTransactionPaths.BackupFolder);
        if (!fs.DirectoryExists(backupRoot)) return false;

        var name = Path.GetFileName(entry.TargetPath);
        return fs.FileExists(Path.Combine(backupRoot, name)) || fs.DirectoryExists(Path.Combine(backupRoot, name));
    }

    private static bool IsLive(IOutputFileSystem fs, OutputTransactionJournalEntry entry)
    {
        if (OutputTransaction.IsTargetActive(entry.TargetPath)) return true;

        var lockPath = Path.Combine(entry.StagingPath, OutputTransactionPaths.LockFileName);
        if (!fs.FileExists(lockPath)) return false;

        try
        {
            using var handle = fs.OpenLock(lockPath);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void CleanStaging(IOutputFileSystem fs, string staging, bool removeStagingRoot)
    {
        if (removeStagingRoot)
        {
            fs.DeleteDirectory(staging, recursive: true);
            return;
        }

        foreach (var folder in new[] { OutputTransactionPaths.StageFolder, OutputTransactionPaths.BackupFolder })
        {
            var path = Path.Combine(staging, folder);
            if (fs.DirectoryExists(path)) fs.DeleteDirectory(path, recursive: true);
        }

        foreach (var file in new[] { OutputTransactionPaths.MarkerFileName, OutputTransactionPaths.PublishLogFileName })
        {
            var path = Path.Combine(staging, file);
            if (fs.FileExists(path)) fs.DeleteFile(path);
        }
    }

    private static void TryRemoveEntry(OutputTransactionJournal journal, OutputTransactionJournalEntry entry)
    {
        try
        {
            journal.RemoveEntry(entry.TargetPath);
        }
        catch (Exception)
        {
            // 记录删不掉只会在下次启动时再处理一次，不影响本次恢复结果。
        }
    }

    private sealed record PublishLogEntry(char Kind, string RelativePath)
    {
        /// <summary>
        /// 解析发布日志。只有以换行结尾的完整行才算数：
        /// 写入与随后的移动之间若进程被杀，半截行对应的文件一定还没动过。
        /// </summary>
        public static List<PublishLogEntry> Parse(string text)
        {
            var entries = new List<PublishLogEntry>();
            var start = 0;

            while (start < text.Length)
            {
                var end = text.IndexOf('\n', start);
                if (end < 0) break;

                var line = text[start..end].TrimEnd('\r');
                start = end + 1;
                if (line.Length == 0) continue;

                var separator = line.IndexOf('|');
                if (separator != 1 || line.Length <= 2)
                    throw new FormatException($"无法解析的发布日志行：{line}");

                entries.Add(new PublishLogEntry(line[0], line[2..]));
            }

            return entries;
        }
    }
}
