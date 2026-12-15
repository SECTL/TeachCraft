using System.Collections.Concurrent;
using System.Text;

namespace TeachCraft.IO;

/// <summary>
/// 本机输出事务：先写**同目录暂存区**，完整成功后再一次性发布。
///
/// <para>单文件：暂存文件与目标在同一目录（同一卷），提交时「备份旧目标 → 原子替换 → 删除备份」。</para>
/// <para>多文件 / 文件夹：全部写进暂存目录，提交时整棵目录一次重命名就位（目标已存在且非空时改为逐文件合并，
/// 每个文件仍是原子替换，失败按发布日志逆序回滚）。</para>
///
/// <para>任何取消、异常或进程终止都不会留下半截成品，也不会破坏原有文件：
/// 未提交的事务在 <see cref="Dispose"/> 时回滚；进程被杀留下的暂存区由
/// <see cref="OutputRecoveryStore"/> 在下次启动时识别并处理。</para>
/// </summary>
public sealed class OutputTransaction : IDisposable
{
    private static readonly ConcurrentDictionary<string, byte> ActiveTargets = new(StringComparer.OrdinalIgnoreCase);

    private readonly IOutputFileSystem _fs;
    private readonly OutputTransactionJournal _journal;
    private readonly TimeProvider _time;
    private readonly OutputTransactionOptions _options;
    private readonly List<Stream> _openStreams = [];
    private readonly List<string> _createdParents;
    private readonly List<PublishStep> _steps = [];
    private readonly string _targetName;
    private readonly DateTimeOffset _createdUtc;

    private Stream? _lock;
    private bool _registered;
    private bool _completed;
    private bool _stagingSafeToDelete;
    private OutputTransactionPhase _phase;
    private OutputDirectoryMode _directoryMode;

    private OutputTransaction(
        string id,
        string targetPath,
        OutputTargetKind kind,
        string stagingDirectory,
        OutputDirectoryMode directoryMode,
        List<string> createdParents,
        OutputTransactionOptions options,
        IOutputFileSystem fs,
        OutputTransactionJournal journal,
        TimeProvider time)
    {
        Id = id;
        TargetPath = targetPath;
        Kind = kind;
        StagingDirectory = stagingDirectory;
        _directoryMode = directoryMode;
        _createdParents = createdParents;
        _options = options;
        _fs = fs;
        _journal = journal;
        _time = time;
        _targetName = Path.GetFileName(targetPath);
        _createdUtc = time.GetUtcNow();
        _phase = OutputTransactionPhase.Preparing;
    }

    /// <summary>随机事务 ID（32 位十六进制）。</summary>
    public string Id { get; }

    /// <summary>规范化后的输出目标绝对路径。</summary>
    public string TargetPath { get; }

    public OutputTargetKind Kind { get; }

    /// <summary>已解析的文件夹发布方式（文件事务恒为 <see cref="OutputDirectoryMode.Merge"/>，无意义）。</summary>
    public OutputDirectoryMode DirectoryMode => _directoryMode;

    /// <summary>同目录暂存区根目录。</summary>
    public string StagingDirectory { get; }

    /// <summary>暂存内容根目录：文件事务里放那一个文件，文件夹事务里放整棵树。</summary>
    public string StageDirectory => Path.Combine(StagingDirectory, OutputTransactionPaths.StageFolder);

    /// <summary>旧目标备份目录。</summary>
    public string BackupDirectory => Path.Combine(StagingDirectory, OutputTransactionPaths.BackupFolder);

    /// <summary>文件事务的暂存文件路径（可直接交给 <c>SaveAs</c> 之类的写入器）。</summary>
    public string StagedPath => Path.Combine(StageDirectory, _targetName);

    public OutputTransactionPhase Phase => _phase;

    public bool IsCompleted => _completed;

    /// <summary>本进程内是否已有事务占着这个目标。</summary>
    public static bool IsTargetActive(string targetPath)
    {
        try
        {
            return ActiveTargets.ContainsKey(OutputPathGuard.Normalize(targetPath));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static OutputTransaction Begin(string target, OutputTransactionOptions? options = null) =>
        BeginCore(target, options, explicitKind: null);

    public static OutputTransaction BeginFile(string target, OutputTransactionOptions? options = null) =>
        BeginCore(target, options, OutputTargetKind.File);

    public static OutputTransaction BeginDirectory(string target, OutputTransactionOptions? options = null) =>
        BeginCore(target, options, OutputTargetKind.Directory);

    /// <summary>暂存区里某个相对路径的绝对路径；必要时创建上级目录。</summary>
    public string GetStagedPath(string? relativePath = null)
    {
        EnsureActive();

        var relative = NormalizeRelative(relativePath);
        var full = Path.Combine(StageDirectory, relative);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory)) _fs.CreateDirectory(directory);
        return full;
    }

    /// <summary>打开一个暂存写入流；提交前必须关闭，否则提交会拒绝（防止写出半截文件）。</summary>
    public Stream OpenWrite(string relativePath)
    {
        var stream = _fs.OpenWrite(GetStagedPath(relativePath));
        _openStreams.Add(stream);
        return stream;
    }

    public void WriteTemp(string relativePath, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var stream = OpenWrite(relativePath);
        stream.Write(content, 0, content.Length);
    }

    public void WriteTemp(string relativePath, string text, Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var stream = OpenWrite(relativePath);
        var bytes = (encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    public void WriteTemp(string relativePath, Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var stream = OpenWrite(relativePath);
        source.CopyTo(stream);
    }

    public void WriteTemp(string relativePath, Action<Stream> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        using var stream = OpenWrite(relativePath);
        writer(stream);
    }

    /// <summary>验证 → 备份旧目标 → 原子替换 → 删除备份。失败时逆序回滚，抛出原始异常。</summary>
    public void Commit(CancellationToken cancellationToken = default)
    {
        EnsureActive();
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfWritersStillOpen();

        // 进入发布前必须先把阶段记进事务日志：没有这条记录，下次启动就无法判断遗留暂存区该怎么处理。
        SetPhase(OutputTransactionPhase.Publishing);

        try
        {
            Validate(cancellationToken);
            Publish(cancellationToken);
        }
        catch (SimulatedCrashException)
        {
            // 故障演练：进程「死」在这里，磁盘状态原样留给恢复流程。
            ReleaseLock();
            _completed = true;
            throw;
        }
        catch (Exception ex)
        {
            var errors = RollbackPublish();
            errors.AddRange(FinishTerminal(OutputTransactionPhase.RolledBack, "发布失败已回滚"));
            if (errors.Count > 0)
                throw new OutputTransactionException(
                    "发布失败，且未能完全回滚；遗留暂存区已保留，重启知微时会自动清理。", ex)
                {
                    StagingPath = StagingDirectory,
                    RollbackErrors = errors,
                };

            throw;
        }

        var cleanupErrors = FinishTerminal(OutputTransactionPhase.Committed, null);
        if (cleanupErrors.Count > 0)
            throw new OutputTransactionException(
                "发布已成功，但暂存区未能清理干净；下次启动时会自动清理。")
            {
                StagingPath = StagingDirectory,
                RollbackErrors = cleanupErrors,
            };
    }

    /// <summary>放弃本次输出并清除暂存区。已完成的事务调用它什么也不做。</summary>
    public void Rollback()
    {
        if (_completed) return;

        var errors = RollbackPublish();
        errors.AddRange(FinishTerminal(OutputTransactionPhase.RolledBack, "回滚"));
        if (errors.Count > 0)
            throw new OutputTransactionException("回滚未能完全清理暂存区。")
            {
                StagingPath = StagingDirectory,
                RollbackErrors = errors,
            };
    }

    /// <summary>
    /// 模拟进程终止：不做回滚、不清理暂存区，只释放本进程持有的锁。
    /// 用于故障演练与测试——遗留状态交给 <see cref="OutputRecoveryStore"/>。
    /// </summary>
    public void Abandon()
    {
        if (_completed) return;

        _journal.TryAppendLog(Id, TargetPath, _phase, "进程终止（演练），暂存区原样保留");
        ReleaseLock();
        _completed = true;
    }

    public void Dispose()
    {
        if (_completed) return;

        try
        {
            Rollback();
        }
        catch (Exception)
        {
            // Dispose 不该在别人的 finally 里炸；失败原因已经写进事务日志，留给启动恢复兜底。
        }
    }

    // ───────────────────────── 开始 ─────────────────────────

    private static OutputTransaction BeginCore(
        string target,
        OutputTransactionOptions? options,
        OutputTargetKind? explicitKind)
    {
        options ??= new OutputTransactionOptions();
        var fs = options.FileSystem ?? PhysicalOutputFileSystem.Instance;
        var time = options.TimeProvider ?? TimeProvider.System;

        string normalized;
        try
        {
            normalized = OutputPathGuard.Normalize(target);
        }
        catch (Exception ex)
        {
            throw new OutputTransactionException("输出路径无效，请检查输出位置后重试。", ex);
        }

        var name = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(name))
            throw new OutputTransactionException("输出路径必须包含文件名或文件夹名。");

        // 暂存区是保留命名空间：目标不能落在别人的暂存区里，也不能自己叫这个名字。
        var usesReservedName = normalized
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.StartsWith(OutputTransactionPaths.StagingPrefix, StringComparison.OrdinalIgnoreCase));
        if (usesReservedName)
            throw new OutputTransactionException($"输出路径不能使用保留前缀「{OutputTransactionPaths.StagingPrefix}」。");

        var kind = explicitKind ?? options.Kind ?? InferKind(fs, normalized, target);
        if (kind == OutputTargetKind.File && fs.DirectoryExists(normalized))
            throw new OutputTransactionException("输出目标是一个文件夹；多文件输出请用文件夹事务。");
        if (kind == OutputTargetKind.Directory && fs.FileExists(normalized))
            throw new OutputTransactionException("输出目标是一个文件；请用文件事务。");

        var directoryMode = kind == OutputTargetKind.Directory
            ? ResolveDirectoryMode(fs, normalized, options.DirectoryMode)
            : OutputDirectoryMode.Merge;

        OutputPathGuard.EnsureNotOverwritingSources(
            normalized,
            options.ProtectedSources,
            kind,
            directoryMode,
            options.ProtectedSourceDescription);

        var parent = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parent))
            throw new OutputTransactionException("输出路径必须位于一个文件夹内。");

        var createdParents = EnsureDirectoryChain(fs, parent);
        var journal = new OutputTransactionJournal(options.JournalDirectory, fs, time);
        var staging = OutputTransactionPaths.StagingDirectory(normalized);

        var transaction = new OutputTransaction(
            Guid.NewGuid().ToString("N"),
            normalized,
            kind,
            staging,
            directoryMode,
            createdParents,
            options,
            fs,
            journal,
            time);

        if (!ActiveTargets.TryAdd(normalized, 0))
        {
            transaction.RemoveCreatedParents();
            throw new OutputTransactionBusyException(normalized,
                "这个输出目标正在进行另一次导出，请等它结束后再试。");
        }

        transaction._registered = true;
        try
        {
            transaction.AcquireLockAndPrepare();
            return transaction;
        }
        catch (Exception)
        {
            transaction.ReleaseLock();
            // 只删自己建的（或已确认恢复干净的）暂存区：未登记的陈旧暂存区里可能还有用户旧文件的备份。
            if (transaction._stagingSafeToDelete) transaction.TryDeleteStaging();
            transaction.RemoveCreatedParents();
            transaction._completed = true;
            throw;
        }
    }

    private static OutputTargetKind InferKind(IOutputFileSystem fs, string normalized, string original)
    {
        if (fs.DirectoryExists(normalized)) return OutputTargetKind.Directory;
        if (fs.FileExists(normalized)) return OutputTargetKind.File;

        var trimmed = original.TrimEnd();
        return trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar)
            ? OutputTargetKind.Directory
            : OutputTargetKind.File;
    }

    internal static OutputDirectoryMode ResolveDirectoryMode(
        IOutputFileSystem fs, string targetPath, OutputDirectoryMode requested)
    {
        if (requested != OutputDirectoryMode.Auto) return requested;
        if (!fs.DirectoryExists(targetPath)) return OutputDirectoryMode.Replace;

        var hasEntries = fs.EnumerateFiles(targetPath, recursive: true).Count > 0
                         || fs.EnumerateDirectories(targetPath, recursive: true).Count > 0;
        return hasEntries ? OutputDirectoryMode.Merge : OutputDirectoryMode.Replace;
    }

    private static List<string> EnsureDirectoryChain(IOutputFileSystem fs, string directory)
    {
        var created = new List<string>();
        if (fs.DirectoryExists(directory)) return created;

        var missing = new List<string>();
        var current = directory;
        while (!string.IsNullOrEmpty(current) && !fs.DirectoryExists(current))
        {
            missing.Add(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }

        for (var i = missing.Count - 1; i >= 0; i--)
        {
            fs.CreateDirectory(missing[i]);
            created.Add(missing[i]);
        }

        return created;
    }

    private void AcquireLockAndPrepare()
    {
        _stagingSafeToDelete = !_fs.DirectoryExists(StagingDirectory);
        _fs.CreateDirectory(StagingDirectory);

        var lockPath = Path.Combine(StagingDirectory, OutputTransactionPaths.LockFileName);
        try
        {
            _lock = _fs.OpenLock(lockPath);
        }
        catch (IOException)
        {
            throw new OutputTransactionBusyException(TargetPath,
                "这个输出目标正被另一个知微窗口导出，请等它结束后再试。")
            {
                StagingPath = StagingDirectory,
            };
        }

        RecoverStaleStaging();
        _stagingSafeToDelete = true;

        _fs.CreateDirectory(StageDirectory);
        SetPhase(OutputTransactionPhase.Staging);
        _journal.TryAppendLog(Id, TargetPath, OutputTransactionPhase.Staging, "开始");
    }

    /// <summary>暂存区里留着上次没跑完的东西：按事务记录恢复，判断不了就拒绝继续写。</summary>
    private void RecoverStaleStaging()
    {
        var markerPath = Path.Combine(StagingDirectory, OutputTransactionPaths.MarkerFileName);
        var hasLeftovers = _fs.FileExists(markerPath)
                           || _fs.DirectoryExists(StageDirectory)
                           || _fs.DirectoryExists(BackupDirectory);

        var entry = _journal.TryReadEntry(TargetPath) ?? TryReadMarker(markerPath);
        if (entry is null)
        {
            if (!hasLeftovers) return;

            throw new OutputTransactionException(
                $"发现未登记的暂存目录「{StagingDirectory}」，无法判断其中是否还有没发布的旧文件备份，" +
                "已拒绝继续写入。请重启知微执行恢复，或人工确认后删除该目录。")
            {
                StagingPath = StagingDirectory,
            };
        }

        // 锁已经拿到，说明没有别的写入者；按磁盘现状恢复。
        var item = OutputRecoveryStore.RecoverEntry(
            entry, _fs, _journal, _time, removeStagingRoot: false, ownerKnownDead: true);

        if (item.Action is OutputRecoveryAction.NeedsAttention or OutputRecoveryAction.Unreadable)
            throw new OutputTransactionException(item.Message) { StagingPath = StagingDirectory };
        if (item.Action == OutputRecoveryAction.InProgress)
            throw new OutputTransactionBusyException(TargetPath, item.Message) { StagingPath = StagingDirectory };
    }

    private OutputTransactionJournalEntry? TryReadMarker(string markerPath)
    {
        try
        {
            if (!_fs.FileExists(markerPath)) return null;
            return OutputTransactionJournal.Deserialize(_fs.ReadAllText(markerPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ───────────────────────── 验证 ─────────────────────────

    private void Validate(CancellationToken cancellationToken)
    {
        if (Kind == OutputTargetKind.File && _fs.DirectoryExists(TargetPath))
            throw new OutputTransactionException("输出目标是一个文件夹，无法按文件发布。");
        if (Kind == OutputTargetKind.Directory && _fs.FileExists(TargetPath))
            throw new OutputTransactionException("输出目标是一个文件，无法按文件夹发布。");

        if (Kind == OutputTargetKind.Directory)
        {
            // 事务期间目标被别的写入者改成了非空：整体替换会把别人的东西换掉，必须拒绝。
            var current = ResolveDirectoryMode(_fs, TargetPath, _options.DirectoryMode);
            if (current != _directoryMode)
                throw new OutputTransactionException("输出文件夹在导出期间被其它程序改动，已取消发布。");
        }

        var stagedFiles = Kind == OutputTargetKind.File
            ? new List<string> { StagedPath }
            : _fs.EnumerateFiles(StageDirectory, recursive: true)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

        if (stagedFiles.Count == 0)
            throw new OutputTransactionException("暂存区里没有任何文件，已取消发布。");

        foreach (var staged in stagedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyAndFlush(staged);
        }

        if (Kind == OutputTargetKind.File)
        {
            EnsureTargetWritable(TargetPath);
            return;
        }

        foreach (var staged in stagedFiles)
        {
            var relative = ToRelative(StageDirectory, staged);
            EnsureTargetWritable(Path.Combine(TargetPath, relative));
        }

        if (_directoryMode == OutputDirectoryMode.Replace && _options.ProtectedSources is { Count: > 0 } sources)
            OutputPathGuard.EnsureNotOverwritingSources(
                TargetPath, sources, OutputTargetKind.Directory, OutputDirectoryMode.Replace,
                _options.ProtectedSourceDescription);
    }

    private void EnsureTargetWritable(string finalTarget)
    {
        if (_fs.DirectoryExists(finalTarget))
            throw new OutputTransactionException($"目标位置已存在同名文件夹「{finalTarget}」，无法写出文件。");

        if (_fs.FileExists(finalTarget) && !_options.AllowOverwrite)
            throw new OutputTransactionException($"「{finalTarget}」已存在，未允许覆盖时不会写出。");

        if (_options.ProtectedSources is { Count: > 0 } sources)
            OutputPathGuard.EnsureNotOverwritingSources(
                finalTarget, sources, OutputTargetKind.File, OutputDirectoryMode.Merge,
                _options.ProtectedSourceDescription);
    }

    /// <summary>独占打开 + 刷新到磁盘：有人还握着这个暂存文件（写了一半）时，提交在这里失败。</summary>
    private void VerifyAndFlush(string stagedPath)
    {
        try
        {
            _fs.FlushToDisk(stagedPath);
        }
        catch (FileNotFoundException ex)
        {
            throw new OutputTransactionException($"暂存文件「{stagedPath}」不存在，已取消发布。", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new OutputTransactionException($"暂存文件「{stagedPath}」不存在，已取消发布。", ex);
        }

        if (!_options.AllowEmptyFiles && _fs.GetFileLength(stagedPath) == 0)
            throw new OutputTransactionException($"暂存文件「{stagedPath}」是空的，已取消发布。");
    }

    // ───────────────────────── 发布 ─────────────────────────

    private void Publish(CancellationToken cancellationToken)
    {
        switch (Kind)
        {
            case OutputTargetKind.File:
                PublishFile(cancellationToken);
                break;
            default:
                if (_directoryMode == OutputDirectoryMode.Replace) PublishDirectoryReplace();
                else PublishDirectoryMerge(cancellationToken);
                break;
        }
    }

    private void PublishFile(CancellationToken cancellationToken)
    {
        var staged = StagedPath;
        if (_fs.FileExists(TargetPath))
        {
            _fs.CreateDirectory(BackupDirectory);
            var backup = Path.Combine(BackupDirectory, _targetName);
            _fs.CopyFile(TargetPath, backup, overwrite: true);
            _steps.Add(new PublishStep(StepKind.FileReplaced, TargetPath, backup, staged));
        }
        else
        {
            _steps.Add(new PublishStep(StepKind.FileCreated, TargetPath, null, staged));
        }

        cancellationToken.ThrowIfCancellationRequested();
        _fs.MoveFile(staged, TargetPath, overwrite: true);
    }

    private void PublishDirectoryReplace()
    {
        var stagedRoot = StageDirectory;
        string? backup = null;

        if (_fs.DirectoryExists(TargetPath))
        {
            _fs.CreateDirectory(BackupDirectory);
            backup = Path.Combine(BackupDirectory, _targetName);
            _fs.MoveDirectory(TargetPath, backup);
        }

        _steps.Add(new PublishStep(StepKind.DirectorySwapped, TargetPath, backup, stagedRoot));
        _fs.MoveDirectory(stagedRoot, TargetPath);
    }

    private void PublishDirectoryMerge(CancellationToken cancellationToken)
    {
        var publishLog = Path.Combine(StagingDirectory, OutputTransactionPaths.PublishLogFileName);
        if (_fs.FileExists(publishLog)) _fs.DeleteFile(publishLog);

        if (!_fs.DirectoryExists(TargetPath))
        {
            _fs.CreateDirectory(TargetPath);
            _steps.Add(new PublishStep(StepKind.DirectoryCreated, TargetPath, null, null));
            AppendPublishLog(publishLog, 'D', ".");
        }

        foreach (var stagedDir in _fs.EnumerateDirectories(StageDirectory, recursive: true)
                     .OrderBy(p => p.Length)
                     .ThenBy(p => p, StringComparer.Ordinal))
        {
            var relative = ToRelative(StageDirectory, stagedDir);
            var target = Path.Combine(TargetPath, relative);
            if (_fs.FileExists(target))
                throw new OutputTransactionException($"目标位置已存在同名文件「{target}」，无法创建文件夹。");
            if (_fs.DirectoryExists(target)) continue;

            _fs.CreateDirectory(target);
            _steps.Add(new PublishStep(StepKind.DirectoryCreated, target, null, null));
            AppendPublishLog(publishLog, 'D', relative);
        }

        foreach (var stagedFile in _fs.EnumerateFiles(StageDirectory, recursive: true)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = ToRelative(StageDirectory, stagedFile);
            var target = Path.Combine(TargetPath, relative);

            if (_fs.FileExists(target))
            {
                var backup = Path.Combine(BackupDirectory, relative);
                var backupDir = Path.GetDirectoryName(backup);
                if (!string.IsNullOrEmpty(backupDir)) _fs.CreateDirectory(backupDir);
                _fs.CopyFile(target, backup, overwrite: true);
                _steps.Add(new PublishStep(StepKind.FileReplaced, target, backup, stagedFile));
                AppendPublishLog(publishLog, 'R', relative);
            }
            else
            {
                _steps.Add(new PublishStep(StepKind.FileCreated, target, null, stagedFile));
                AppendPublishLog(publishLog, 'C', relative);
            }

            _fs.MoveFile(stagedFile, target, overwrite: true);
        }
    }

    /// <summary>发布日志先落盘再移动：崩溃后恢复靠它逆序回滚。</summary>
    private void AppendPublishLog(string logPath, char kind, string relativePath) =>
        _fs.AppendAllText(logPath, $"{kind}|{relativePath}\n");

    private List<string> RollbackPublish()
    {
        var errors = new List<string>();

        for (var i = _steps.Count - 1; i >= 0; i--)
        {
            var step = _steps[i];
            try
            {
                switch (step.Kind)
                {
                    case StepKind.FileCreated:
                        if (_fs.FileExists(step.Target)) _fs.DeleteFile(step.Target);
                        break;

                    case StepKind.FileReplaced:
                        if (step.Backup is not null && _fs.FileExists(step.Backup))
                            _fs.MoveFile(step.Backup, step.Target, overwrite: true);
                        break;

                    case StepKind.DirectoryCreated:
                        if (_fs.DirectoryExists(step.Target) && IsEmptyDirectory(step.Target))
                            _fs.DeleteDirectory(step.Target, recursive: false);
                        break;

                    case StepKind.DirectorySwapped:
                        if (_fs.DirectoryExists(step.Target)
                            && step.Staged is not null
                            && !_fs.DirectoryExists(step.Staged))
                        {
                            _fs.MoveDirectory(step.Target, step.Staged);
                        }

                        if (step.Backup is not null
                            && _fs.DirectoryExists(step.Backup)
                            && !_fs.DirectoryExists(step.Target))
                        {
                            _fs.MoveDirectory(step.Backup, step.Target);
                        }

                        break;
                }
            }
            catch (Exception ex)
            {
                // 面向用户的清单只写「哪里没恢复」；原因原文写进事务日志（诊断文件），不拼进报错。
                LogDiagnostic($"回滚失败 {step.Target}: {ex.Message}");
                errors.Add($"未能恢复：{step.Target}");
            }
        }

        _steps.Clear();
        return errors;
    }

    // ───────────────────────── 收尾 ─────────────────────────

    private List<string> FinishTerminal(OutputTransactionPhase phase, string? note)
    {
        var errors = new List<string>();
        _phase = phase;

        try
        {
            var entry = CurrentEntry(phase);
            _journal.WriteEntry(entry);
            TryWriteMarker(entry);
        }
        catch (Exception ex)
        {
            LogDiagnostic($"事务日志写入失败：{ex.Message}");
            errors.Add("事务日志未能更新");
        }

        _journal.TryAppendLog(Id, TargetPath, phase, note);

        // Windows 上目录里还有打开的句柄就删不掉，所以先放锁再删暂存区。
        ReleaseLock();

        TryDeleteStaging(errors);

        // 暂存区删掉之后才轮到本次新建的上级目录：否则它们因为「里面还有暂存区」而删不掉。
        if (phase == OutputTransactionPhase.RolledBack) RemoveCreatedParents();

        if (errors.Count == 0)
        {
            try
            {
                _journal.RemoveEntry(TargetPath);
            }
            catch (Exception ex)
            {
                LogDiagnostic($"事务记录移除失败：{ex.Message}");
                errors.Add("事务记录未能移除");
            }
        }
        else
        {
            // 留一条记录给启动恢复兜底：终态 + 暂存区还在 = 只差清理。
            _journal.TryAppendLog(Id, TargetPath, phase, "暂存区清理失败，留待下次启动恢复");
        }

        _completed = true;
        return errors;
    }

    private void TryDeleteStaging(List<string>? errors = null)
    {
        try
        {
            if (_fs.DirectoryExists(StagingDirectory))
                _fs.DeleteDirectory(StagingDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            LogDiagnostic($"暂存区清理失败 {StagingDirectory}: {ex.Message}");
            errors?.Add($"暂存区未能清理：{StagingDirectory}");
        }
    }

    /// <summary>把只适合排查的原文写进事务流水（诊断文件），不进入面向教师的报错。</summary>
    private void LogDiagnostic(string note) => _journal.TryAppendLog(Id, TargetPath, _phase, note);

    private void RemoveCreatedParents()
    {
        for (var i = _createdParents.Count - 1; i >= 0; i--)
        {
            try
            {
                if (_fs.DirectoryExists(_createdParents[i]) && IsEmptyDirectory(_createdParents[i]))
                    _fs.DeleteDirectory(_createdParents[i], recursive: false);
            }
            catch (Exception)
            {
                // 目录里已经有别的东西就留着，不去碰用户文件。
            }
        }

        _createdParents.Clear();
    }

    private void ReleaseLock()
    {
        try
        {
            _lock?.Dispose();
        }
        catch (Exception)
        {
            // 句柄释放失败不影响正确性：进程退出时系统会收走。
        }

        _lock = null;

        if (_registered)
        {
            ActiveTargets.TryRemove(TargetPath, out _);
            _registered = false;
        }
    }

    private void SetPhase(OutputTransactionPhase phase)
    {
        var entry = CurrentEntry(phase);
        _journal.WriteEntry(entry);
        TryWriteMarker(entry);
        _phase = phase;
    }

    /// <summary>暂存区里的自述文件：中央事务日志丢了也能按它恢复。写失败不影响事务。</summary>
    private void TryWriteMarker(OutputTransactionJournalEntry entry)
    {
        try
        {
            _fs.WriteAllText(
                Path.Combine(StagingDirectory, OutputTransactionPaths.MarkerFileName),
                OutputTransactionJournal.Serialize(entry));
        }
        catch (Exception)
        {
            // 标记只是兜底，中央事务日志才是权威记录。
        }
    }

    private OutputTransactionJournalEntry CurrentEntry(OutputTransactionPhase phase) => new(
        Id,
        TargetPath,
        StagingDirectory,
        Kind,
        _directoryMode,
        phase,
        _createdUtc,
        _time.GetUtcNow());

    private void EnsureActive()
    {
        if (_completed)
            throw new OutputTransactionException("这个输出事务已经结束。");
    }

    private void ThrowIfWritersStillOpen()
    {
        foreach (var stream in _openStreams)
        {
            bool stillOpen;
            try
            {
                stillOpen = stream.CanWrite;
            }
            catch (ObjectDisposedException)
            {
                stillOpen = false;
            }

            if (stillOpen)
                throw new OutputTransactionException("还有没关闭的暂存写入流，提交前必须先关闭（否则会留下半截文件）。");
        }

        _openStreams.Clear();
    }

    private bool IsEmptyDirectory(string path) =>
        _fs.EnumerateFiles(path, recursive: false).Count == 0
        && _fs.EnumerateDirectories(path, recursive: false).Count == 0;

    private static string ToRelative(string root, string full)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? full[prefix.Length..]
            : Path.GetFileName(full);
    }

    private string NormalizeRelative(string? relativePath)
    {
        if (Kind == OutputTargetKind.File)
        {
            if (string.IsNullOrWhiteSpace(relativePath)
                || relativePath == "."
                || string.Equals(relativePath, _targetName, StringComparison.OrdinalIgnoreCase))
                return _targetName;

            throw new OutputTransactionException("文件事务只能写一个暂存文件；多文件输出请改用文件夹事务。");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
            throw new OutputTransactionException("文件夹事务必须给出相对路径。");
        if (Path.IsPathRooted(relativePath))
            throw new OutputTransactionException("暂存路径必须是相对路径。");

        var segments = relativePath.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new OutputTransactionException("暂存路径为空。");

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                throw new OutputTransactionException("暂存路径不能包含 . 或 .. 段。");
            if (segment.Contains('\n') || segment.Contains('\r'))
                throw new OutputTransactionException("暂存路径不能包含换行符。");
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new OutputTransactionException($"暂存路径含有非法字符：{segment}");
        }

        var normalized = Path.Combine(segments);
        var full = Path.GetFullPath(Path.Combine(StageDirectory, normalized));
        var root = StageDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new OutputTransactionException("暂存路径越出了暂存区。");

        return normalized;
    }

    private enum StepKind
    {
        FileCreated,
        FileReplaced,
        DirectoryCreated,
        DirectorySwapped,
    }

    private sealed record PublishStep(StepKind Kind, string Target, string? Backup, string? Staged);
}
