using System.Text.Json;
using System.Text.Json.Serialization;
using TeachCraft.IO;
using TeachCraft.Shared;

namespace TeachCraft.Roster;

/// <summary>读取名单库的结果：能用的名单 + 损坏的文件 + 一句给老师的话。</summary>
public sealed record RosterLibraryLoadResult(
    IReadOnlyList<RosterSummary> Rosters,
    IReadOnlyList<RosterDamagedFile> Damaged,
    string? Error);

/// <summary>一份读不出来的名单文件。文件**原样保留**，名单库绝不覆盖它。</summary>
public sealed record RosterDamagedFile(string Path, string Reason);

public sealed record RosterGetResult(RosterSnapshot? Snapshot, string? Error)
{
    public bool Ok => Snapshot is not null;
}

public enum RosterSaveErrorKind
{
    None,
    Invalid,
    NotFound,
    Damaged,
    Conflict,
    Io,
}

public sealed record RosterSaveResult(
    bool Ok,
    RosterSnapshot? Snapshot,
    string? Error,
    RosterSaveErrorKind Kind)
{
    public static RosterSaveResult Success(RosterSnapshot snapshot) =>
        new(true, snapshot, null, RosterSaveErrorKind.None);

    public static RosterSaveResult Fail(RosterSaveErrorKind kind, string error) =>
        new(false, null, error, kind);
}

public sealed record RosterDeleteResult(bool Ok, string? Error, string? TrashPath);

public enum RosterLibraryChangeKind
{
    Created,
    Updated,
    Deleted,
}

public sealed record RosterLibraryChangedEventArgs(string RosterId, RosterLibraryChangeKind Kind);

/// <summary>
/// 本机名单库。**只读写自己的文件夹**，不扫描任何其他应用的数据，也不联网。
/// 名单身份是 <c>RosterId</c>（不是班级名），每次修改产生新的 <c>Revision</c>。
/// </summary>
public interface IRosterLibraryStore
{
    string RootDirectory { get; }

    /// <summary>列出全部名单。读操作绝不写盘：损坏的文件原样留着，只报告出来。</summary>
    RosterLibraryLoadResult Load();

    /// <summary>取某个名单的某个版本；<paramref name="revision"/> 为空表示最新版。</summary>
    RosterGetResult Get(string rosterId, int? revision = null);

    /// <summary>新建一份名单（第 1 版）。</summary>
    RosterSaveResult Create(
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note = null);

    /// <summary>
    /// 在 <paramref name="expectedRevision"/> 的基础上追加一个新版本。
    /// 名单库当前版本与它不一致时按版本冲突拒绝，**不覆盖**任何已有文件。
    /// </summary>
    RosterSaveResult Update(
        string rosterId,
        int expectedRevision,
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note = null);

    /// <summary>删除一份名单：整份移进 <c>.trash</c>，不物理删除，随时能找回来。</summary>
    RosterDeleteResult Delete(string rosterId);

    /// <summary>应用登记「我引用了这份名单的哪个版本」（只在本进程内存里，不落盘）。</summary>
    void ReportReference(RosterLink link, string appKey);

    void ClearReference(string appKey, string rosterId);

    IReadOnlyList<RosterReference> ReferencesOf(string rosterId);

    /// <summary>名单库发生变化（新建 / 更新 / 删除）时触发；本进程内通知，不轮询、不联网。</summary>
    event EventHandler<RosterLibraryChangedEventArgs>? Changed;
}

/// <summary>名单编号：随机生成、与班级名无关，只含安全字符（可直接当文件夹名）。</summary>
internal static class RosterId
{
    public static string New() => "r" + Guid.NewGuid().ToString("N");

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return false;
        foreach (var ch in value)
        {
            var ok = char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_';
            if (!ok) return false;
        }

        return true;
    }
}

/// <summary>进程内的引用登记簿：谁引用了哪份名单的哪一版。</summary>
internal sealed class RosterReferenceBook
{
    private readonly object _gate = new();
    private readonly Dictionary<(string AppKey, string RosterId), RosterReference> _entries = new();

    public void Report(RosterLink link, string appKey)
    {
        if (link is null || string.IsNullOrWhiteSpace(appKey) || !RosterId.IsValid(link.RosterId)) return;

        lock (_gate)
        {
            _entries[(appKey, link.RosterId)] =
                new RosterReference(appKey, link, DateTimeOffset.UtcNow);
        }
    }

    public void Clear(string appKey, string rosterId)
    {
        if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(rosterId)) return;

        lock (_gate)
        {
            _entries.Remove((appKey, rosterId));
        }
    }

    public IReadOnlyList<RosterReference> Of(string rosterId)
    {
        if (string.IsNullOrWhiteSpace(rosterId)) return Array.Empty<RosterReference>();

        lock (_gate)
        {
            return _entries.Values
                .Where(reference => string.Equals(reference.Link.RosterId, rosterId, StringComparison.Ordinal))
                .OrderBy(reference => reference.AppKey, StringComparer.Ordinal)
                .ToArray();
        }
    }
}

/// <summary>
/// 落在 <c>%LOCALAPPDATA%\TeachCraft\Rosters</c> 的名单库。
/// <para>布局：<c>&lt;名单编号&gt;/meta.json</c>（当前版本与名称）+ <c>rev-0001.json</c>…（每个版本一个文件）。</para>
/// <para>版本文件**只写一次、永不覆盖**：新增版本用「临时文件 + 不覆盖移动」，目标已存在就按冲突拒绝；
/// <c>meta.json</c> 走本机输出事务原子替换。读操作不写盘，损坏的文件原样保留。</para>
/// </summary>
public sealed class FileRosterLibraryStore : IRosterLibraryStore
{
    private const string MetaFileName = "meta.json";
    private const string TrashFolderName = ".trash";

    private readonly RosterReferenceBook _references = new();

    public FileRosterLibraryStore(string? directory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Rosters")
            : Path.GetFullPath(directory);
    }

    public string RootDirectory { get; }

    public string TrashDirectory => Path.Combine(RootDirectory, TrashFolderName);

    public event EventHandler<RosterLibraryChangedEventArgs>? Changed;

    public RosterLibraryLoadResult Load()
    {
        var rosters = new List<RosterSummary>();
        var damaged = new List<RosterDamagedFile>();

        try
        {
            if (!Directory.Exists(RootDirectory))
                return new RosterLibraryLoadResult(rosters, damaged, null);

            foreach (var directory in Directory.EnumerateDirectories(RootDirectory))
            {
                var folder = Path.GetFileName(directory);
                if (folder.StartsWith('.')) continue;

                if (!RosterId.IsValid(folder))
                {
                    damaged.Add(new RosterDamagedFile(directory, "文件夹名不是合法的名单编号。"));
                    continue;
                }

                var meta = ReadMeta(directory, folder, out var reason);
                if (meta is null)
                {
                    damaged.Add(new RosterDamagedFile(directory, reason));
                    continue;
                }

                if (!File.Exists(RevisionPath(directory, meta.CurrentRevision)))
                {
                    damaged.Add(new RosterDamagedFile(
                        directory,
                        $"缺少第 {meta.CurrentRevision} 版文件，名单无法读取。"));
                    continue;
                }

                // 当前版本文件读不出来也算损坏：否则下一次更新会在坏文件之上再写一版。
                if (ReadRevision(directory, folder, meta.CurrentRevision, out var revisionReason) is null)
                {
                    damaged.Add(new RosterDamagedFile(directory, revisionReason));
                    continue;
                }

                rosters.Add(new RosterSummary(
                    meta.RosterId,
                    meta.Name,
                    meta.ClassName,
                    meta.CurrentRevision,
                    meta.EntryCount,
                    meta.CreatedAtUtc,
                    meta.UpdatedAtUtc));
            }
        }
        catch (Exception ex)
        {
            return new RosterLibraryLoadResult(rosters, damaged, ErrorText.Describe(ex, "读取名单库"));
        }

        return new RosterLibraryLoadResult(
            rosters.OrderByDescending(roster => roster.UpdatedAtUtc).ToArray(),
            damaged,
            null);
    }

    public RosterGetResult Get(string rosterId, int? revision = null)
    {
        if (!RosterId.IsValid(rosterId)) return new RosterGetResult(null, "名单编号无效。");

        var directory = Path.Combine(RootDirectory, rosterId);
        if (!Directory.Exists(directory)) return new RosterGetResult(null, "这份名单已不在名单库里。");

        var meta = ReadMeta(directory, rosterId, out var reason);
        if (meta is null) return new RosterGetResult(null, reason);

        var target = revision ?? meta.CurrentRevision;
        if (target < 1 || target > meta.CurrentRevision)
            return new RosterGetResult(null, $"名单库里没有这份名单的第 {target} 版。");

        var file = ReadRevision(directory, rosterId, target, out reason);
        if (file is null) return new RosterGetResult(null, reason);

        return new RosterGetResult(ToSnapshot(file), null);
    }

    public RosterSaveResult Create(
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note = null)
    {
        if (!RosterNormalizer.TryNormalize(entries, out var normalized, out var invalid))
            return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, invalid!);

        var rosterId = RosterId.New();
        var directory = Path.Combine(RootDirectory, rosterId);
        var now = DateTimeOffset.UtcNow;

        try
        {
            Directory.CreateDirectory(directory);
            WriteRevisionFile(directory, rosterId, 1, name, className, normalized, note, now);
            WriteMeta(directory, new RosterMetaFile
            {
                Schema = RosterJson.CurrentSchema,
                RosterId = rosterId,
                Name = RosterNormalizer.Clean(name, "未命名名单"),
                ClassName = RosterNormalizer.Clean(className, string.Empty),
                CurrentRevision = 1,
                EntryCount = normalized.Count,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            });
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(directory);
            return RosterSaveResult.Fail(RosterSaveErrorKind.Io, ErrorText.Describe(ex, "保存名单"));
        }

        var snapshot = new RosterSnapshot(
            rosterId,
            1,
            RosterNormalizer.Clean(name, "未命名名单"),
            RosterNormalizer.Clean(className, string.Empty),
            now,
            normalized,
            note?.Trim() ?? string.Empty);

        RaiseChanged(rosterId, RosterLibraryChangeKind.Created);
        return RosterSaveResult.Success(snapshot);
    }

    public RosterSaveResult Update(
        string rosterId,
        int expectedRevision,
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note = null)
    {
        if (!RosterId.IsValid(rosterId)) return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, "名单编号无效。");
        if (expectedRevision < 1)
            return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, "要更新的名单版本无效。");
        if (!RosterNormalizer.TryNormalize(entries, out var normalized, out var invalid))
            return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, invalid!);

        var directory = Path.Combine(RootDirectory, rosterId);
        if (!Directory.Exists(directory))
            return RosterSaveResult.Fail(RosterSaveErrorKind.NotFound, "这份名单已不在名单库里，没有改动任何文件。");

        var meta = ReadMeta(directory, rosterId, out var reason);
        if (meta is null)
            return RosterSaveResult.Fail(RosterSaveErrorKind.Damaged, $"{reason} 原文件已原样保留，没有覆盖。");

        if (meta.CurrentRevision != expectedRevision)
        {
            return RosterSaveResult.Fail(
                RosterSaveErrorKind.Conflict,
                $"名单库里这份名单已经是第 {meta.CurrentRevision} 版，而这里基于第 {expectedRevision} 版；"
                + "请先查看最新版本再更新，原文件没有被改动。");
        }

        // 当前版本文件读不出来时拒绝写入：绝不在坏文件之上再叠一版。
        if (ReadRevision(directory, rosterId, expectedRevision, out var damagedReason) is null)
        {
            return RosterSaveResult.Fail(
                RosterSaveErrorKind.Damaged,
                $"{damagedReason} 原文件已原样保留，没有覆盖。");
        }

        var nextRevision = expectedRevision + 1;
        if (File.Exists(RevisionPath(directory, nextRevision)))
        {
            return RosterSaveResult.Fail(
                RosterSaveErrorKind.Conflict,
                $"名单库里的第 {nextRevision} 版文件已经存在但没有登记，为避免覆盖已有版本，这次更新被拒绝。");
        }

        var now = DateTimeOffset.UtcNow;
        try
        {
            WriteRevisionFile(directory, rosterId, nextRevision, name, className, normalized, note, now);
        }
        catch (Exception ex)
        {
            return RosterSaveResult.Fail(RosterSaveErrorKind.Io, ErrorText.Describe(ex, "保存名单"));
        }

        try
        {
            WriteMeta(directory, new RosterMetaFile
            {
                Schema = RosterJson.CurrentSchema,
                RosterId = rosterId,
                Name = RosterNormalizer.Clean(name, "未命名名单"),
                ClassName = RosterNormalizer.Clean(className, string.Empty),
                CurrentRevision = nextRevision,
                EntryCount = normalized.Count,
                CreatedAtUtc = meta.CreatedAtUtc,
                UpdatedAtUtc = now,
            });
        }
        catch (Exception ex)
        {
            // 版本文件已经写出来了但登记失败：把它撤掉，绝不让「多一个没登记的版本」留在库里。
            TryDeleteFile(RevisionPath(directory, nextRevision));
            return RosterSaveResult.Fail(RosterSaveErrorKind.Io, ErrorText.Describe(ex, "保存名单"));
        }

        var snapshot = new RosterSnapshot(
            rosterId,
            nextRevision,
            RosterNormalizer.Clean(name, "未命名名单"),
            RosterNormalizer.Clean(className, string.Empty),
            now,
            normalized,
            note?.Trim() ?? string.Empty);

        RaiseChanged(rosterId, RosterLibraryChangeKind.Updated);
        return RosterSaveResult.Success(snapshot);
    }

    public RosterDeleteResult Delete(string rosterId)
    {
        if (!RosterId.IsValid(rosterId)) return new RosterDeleteResult(false, "名单编号无效。", null);

        var directory = Path.Combine(RootDirectory, rosterId);
        if (!Directory.Exists(directory))
            return new RosterDeleteResult(false, "这份名单已不在名单库里。", null);

        try
        {
            Directory.CreateDirectory(TrashDirectory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var target = Path.Combine(TrashDirectory, $"{rosterId}-{stamp}");
            var suffix = 1;
            while (Directory.Exists(target))
            {
                target = Path.Combine(TrashDirectory, $"{rosterId}-{stamp}-{suffix}");
                suffix++;
            }

            Directory.Move(directory, target);
            RaiseChanged(rosterId, RosterLibraryChangeKind.Deleted);
            return new RosterDeleteResult(true, null, target);
        }
        catch (Exception ex)
        {
            return new RosterDeleteResult(false, ErrorText.Describe(ex, "删除名单"), null);
        }
    }

    public void ReportReference(RosterLink link, string appKey) => _references.Report(link, appKey);

    public void ClearReference(string appKey, string rosterId) => _references.Clear(appKey, rosterId);

    public IReadOnlyList<RosterReference> ReferencesOf(string rosterId) => _references.Of(rosterId);

    private void RaiseChanged(string rosterId, RosterLibraryChangeKind kind) =>
        Changed?.Invoke(this, new RosterLibraryChangedEventArgs(rosterId, kind));

    private static string RevisionPath(string directory, int revision) =>
        Path.Combine(directory, $"rev-{revision:D4}.json");

    private static string MetaPath(string directory) => Path.Combine(directory, MetaFileName);

    private static RosterMetaFile? ReadMeta(string directory, string rosterId, out string reason)
    {
        var path = MetaPath(directory);
        if (!File.Exists(path))
        {
            reason = "名单缺少登记文件（meta.json）。";
            return null;
        }

        try
        {
            var meta = RosterJson.DeserializeMeta(File.ReadAllText(path));
            if (meta is null)
            {
                reason = "名单登记文件无法识别，可能已损坏。";
                return null;
            }

            if (!string.Equals(meta.RosterId, rosterId, StringComparison.Ordinal))
            {
                reason = "名单登记文件与文件夹对不上，可能被改坏。";
                return null;
            }

            if (meta.CurrentRevision < 1)
            {
                reason = "名单登记文件里的版本号无效。";
                return null;
            }

            reason = string.Empty;
            return meta;
        }
        catch (Exception)
        {
            reason = "名单登记文件读取失败，可能已损坏。";
            return null;
        }
    }

    private static RosterRevisionFile? ReadRevision(string directory, string rosterId, int revision, out string reason)
    {
        var path = RevisionPath(directory, revision);
        if (!File.Exists(path))
        {
            reason = $"名单库里缺少第 {revision} 版文件。";
            return null;
        }

        try
        {
            var file = RosterJson.DeserializeRevision(File.ReadAllText(path));
            if (file is null)
            {
                reason = $"第 {revision} 版文件无法识别，可能已损坏；原文件已原样保留。";
                return null;
            }

            if (!string.Equals(file.RosterId, rosterId, StringComparison.Ordinal) || file.Revision != revision)
            {
                reason = $"第 {revision} 版文件与名单对不上，可能被改坏。";
                return null;
            }

            reason = string.Empty;
            return file;
        }
        catch (Exception)
        {
            reason = $"第 {revision} 版文件读取失败，可能已损坏；原文件已原样保留。";
            return null;
        }
    }

    private static void WriteRevisionFile(
        string directory,
        string rosterId,
        int revision,
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note,
        DateTimeOffset now)
    {
        var file = new RosterRevisionFile
        {
            Schema = RosterJson.CurrentSchema,
            RosterId = rosterId,
            Revision = revision,
            Name = RosterNormalizer.Clean(name, "未命名名单"),
            ClassName = RosterNormalizer.Clean(className, string.Empty),
            CreatedAtUtc = now,
            Note = note?.Trim() ?? string.Empty,
            Entries = entries.Select(RosterJson.ToFile).ToList(),
        };

        var target = RevisionPath(directory, revision);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, RosterJson.SerializeRevision(file));
            // overwrite: false —— 版本文件永不覆盖：目标已存在就抛异常，由调用方按冲突处理。
            File.Move(temporary, target, overwrite: false);
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    private static void WriteMeta(string directory, RosterMetaFile meta)
    {
        using var transaction = OutputTransaction.BeginFile(MetaPath(directory));
        File.WriteAllText(transaction.StagedPath, RosterJson.SerializeMeta(meta));
        transaction.Commit();
    }

    private static RosterSnapshot ToSnapshot(RosterRevisionFile file) =>
        new(
            file.RosterId,
            file.Revision,
            file.Name,
            file.ClassName,
            file.CreatedAtUtc,
            file.Entries.Select(RosterJson.ToEntry).ToArray(),
            file.Note);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 删不掉不影响结果：临时文件不会被当成名单版本读。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 新建失败留下的空壳目录不影响名单库，留着也无害。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}

/// <summary>走查与测试用：只在内存里读写，绝不碰开发者本机的名单库。</summary>
public sealed class InMemoryRosterLibraryStore : IRosterLibraryStore
{
    private readonly RosterReferenceBook _references = new();
    private readonly Dictionary<string, List<RosterSnapshot>> _histories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _damaged = new(StringComparer.Ordinal);
    private string? _nextFailure;

    public InMemoryRosterLibraryStore(IEnumerable<RosterSnapshot>? seed = null)
    {
        foreach (var snapshot in seed ?? Array.Empty<RosterSnapshot>())
        {
            if (!_histories.TryGetValue(snapshot.RosterId, out var list))
            {
                list = new List<RosterSnapshot>();
                _histories.Add(snapshot.RosterId, list);
            }

            list.Add(snapshot);
        }
    }

    public string RootDirectory => "走查 · 内存名单库";

    public event EventHandler<RosterLibraryChangedEventArgs>? Changed;

    /// <summary>测试用：让下一次写入失败，验证界面不会静默丢数据。</summary>
    public void FailNextSave(string message) => _nextFailure = message;

    /// <summary>测试用：登记一份「读不出来」的名单文件。</summary>
    public void AddDamaged(string rosterId, string reason) => _damaged[rosterId] = reason;

    public RosterLibraryLoadResult Load()
    {
        var rosters = _histories
            .Select(pair => Latest(pair.Value))
            .Select(snapshot => new RosterSummary(
                snapshot.RosterId,
                snapshot.Name,
                snapshot.ClassName,
                snapshot.Revision,
                snapshot.EntryCount,
                snapshot.UpdatedAtUtc,
                snapshot.UpdatedAtUtc))
            .OrderByDescending(roster => roster.UpdatedAtUtc)
            .ToArray();

        var damaged = _damaged
            .Select(pair => new RosterDamagedFile($"内存名单库/{pair.Key}", pair.Value))
            .ToArray();

        return new RosterLibraryLoadResult(rosters, damaged, null);
    }

    public RosterGetResult Get(string rosterId, int? revision = null)
    {
        if (_damaged.ContainsKey(rosterId))
            return new RosterGetResult(null, _damaged[rosterId]);

        if (!_histories.TryGetValue(rosterId, out var history) || history.Count == 0)
            return new RosterGetResult(null, "这份名单已不在名单库里。");

        var target = revision ?? Latest(history).Revision;
        var snapshot = history.FirstOrDefault(item => item.Revision == target);
        return snapshot is null
            ? new RosterGetResult(null, $"名单库里没有这份名单的第 {target} 版。")
            : new RosterGetResult(snapshot, null);
    }

    public RosterSaveResult Create(
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note = null)
    {
        if (!RosterNormalizer.TryNormalize(entries, out var normalized, out var error))
            return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, error!);

        if (!TryConsumeFailure(out var failure)) return RosterSaveResult.Fail(RosterSaveErrorKind.Io, failure!);

        var rosterId = RosterId.New();
        var snapshot = new RosterSnapshot(
            rosterId,
            1,
            RosterNormalizer.Clean(name, "未命名名单"),
            RosterNormalizer.Clean(className, string.Empty),
            DateTimeOffset.UtcNow,
            normalized,
            note?.Trim() ?? string.Empty);

        _histories[rosterId] = new List<RosterSnapshot> { snapshot };
        Changed?.Invoke(this, new RosterLibraryChangedEventArgs(rosterId, RosterLibraryChangeKind.Created));
        return RosterSaveResult.Success(snapshot);
    }

    public RosterSaveResult Update(
        string rosterId,
        int expectedRevision,
        string name,
        string? className,
        IReadOnlyList<RosterEntry> entries,
        string? note = null)
    {
        if (!RosterId.IsValid(rosterId)) return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, "名单编号无效。");
        if (!RosterNormalizer.TryNormalize(entries, out var normalized, out var error))
            return RosterSaveResult.Fail(RosterSaveErrorKind.Invalid, error!);

        if (_damaged.TryGetValue(rosterId, out var reason))
            return RosterSaveResult.Fail(RosterSaveErrorKind.Damaged, $"{reason} 原文件已原样保留，没有覆盖。");

        if (!_histories.TryGetValue(rosterId, out var history) || history.Count == 0)
            return RosterSaveResult.Fail(RosterSaveErrorKind.NotFound, "这份名单已不在名单库里，没有改动任何内容。");

        var latest = Latest(history);
        if (latest.Revision != expectedRevision)
        {
            return RosterSaveResult.Fail(
                RosterSaveErrorKind.Conflict,
                $"名单库里这份名单已经是第 {latest.Revision} 版，而这里基于第 {expectedRevision} 版；"
                + "请先查看最新版本再更新，原名单没有被改动。");
        }

        if (!TryConsumeFailure(out var failure)) return RosterSaveResult.Fail(RosterSaveErrorKind.Io, failure!);

        var snapshot = latest with
        {
            Revision = latest.Revision + 1,
            Name = RosterNormalizer.Clean(name, "未命名名单"),
            ClassName = RosterNormalizer.Clean(className, string.Empty),
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Entries = normalized,
            Note = note?.Trim() ?? string.Empty,
        };

        history.Add(snapshot);
        Changed?.Invoke(this, new RosterLibraryChangedEventArgs(rosterId, RosterLibraryChangeKind.Updated));
        return RosterSaveResult.Success(snapshot);
    }

    public RosterDeleteResult Delete(string rosterId)
    {
        if (!_histories.Remove(rosterId))
            return new RosterDeleteResult(false, "这份名单已不在名单库里。", null);

        _damaged.Remove(rosterId);
        Changed?.Invoke(this, new RosterLibraryChangedEventArgs(rosterId, RosterLibraryChangeKind.Deleted));
        return new RosterDeleteResult(true, null, $"内存名单库/.trash/{rosterId}");
    }

    public void ReportReference(RosterLink link, string appKey) => _references.Report(link, appKey);

    public void ClearReference(string appKey, string rosterId) => _references.Clear(appKey, rosterId);

    public IReadOnlyList<RosterReference> ReferencesOf(string rosterId) => _references.Of(rosterId);

    private bool TryConsumeFailure(out string? failure)
    {
        failure = _nextFailure;
        _nextFailure = null;
        return failure is null;
    }

    private static RosterSnapshot Latest(List<RosterSnapshot> history) =>
        history.OrderByDescending(snapshot => snapshot.Revision).First();
}

/// <summary>名单条目的统一清洗：两条存储实现共用，保证文件库与内存库口径一致。</summary>
internal static class RosterNormalizer
{
    public static bool TryNormalize(
        IReadOnlyList<RosterEntry>? entries,
        out IReadOnlyList<RosterEntry> normalized,
        out string? error)
    {
        normalized = Array.Empty<RosterEntry>();
        error = null;

        if (entries is null || entries.Count == 0)
        {
            error = "名单里没有学生，没有保存任何内容。";
            return false;
        }

        var list = new List<RosterEntry>(entries.Count);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry is null || string.IsNullOrWhiteSpace(entry.Name))
            {
                error = $"第 {index + 1} 位学生没有姓名，没有保存任何内容。";
                return false;
            }

            list.Add(entry with
            {
                Name = entry.CleanName,
                Number = entry.Number?.Trim() ?? string.Empty,
                Gender = RosterEntry.NormalizeGender(entry.Gender),
                Notes = entry.Notes?.Trim() ?? string.Empty,
                OriginalGroup = entry.OriginalGroup?.Trim() ?? string.Empty,
            });
        }

        normalized = list;
        return true;
    }

    public static string Clean(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}

internal sealed class RosterMetaFile
{
    public int Schema { get; set; }
    public string RosterId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ClassName { get; set; } = "";
    public int CurrentRevision { get; set; }
    public int EntryCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class RosterRevisionFile
{
    public int Schema { get; set; }
    public string RosterId { get; set; } = "";
    public int Revision { get; set; }
    public string Name { get; set; } = "";
    public string ClassName { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public string Note { get; set; } = "";
    public List<RosterEntryFile> Entries { get; set; } = new();
}

internal sealed class RosterEntryFile
{
    public string Name { get; set; } = "";
    public string Number { get; set; } = "";
    public string Gender { get; set; } = "";
    public double? Height { get; set; }
    public double? Vision { get; set; }
    public double? Score { get; set; }
    public string Notes { get; set; } = "";
    public string OriginalGroup { get; set; } = "";
}

/// <summary>名单库文件的读写。结构不对一律返回 null，让上层按「文件损坏」处理，不带半截数据继续跑。</summary>
internal static class RosterJson
{
    public const int CurrentSchema = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string SerializeMeta(RosterMetaFile meta) => JsonSerializer.Serialize(meta, Options);

    public static string SerializeRevision(RosterRevisionFile file) => JsonSerializer.Serialize(file, Options);

    public static RosterMetaFile? DeserializeMeta(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var meta = JsonSerializer.Deserialize<RosterMetaFile>(json, Options);
        if (meta is null) return null;
        if (meta.Schema != CurrentSchema) return null;
        if (string.IsNullOrWhiteSpace(meta.RosterId)) return null;

        meta.Name ??= string.Empty;
        meta.ClassName ??= string.Empty;
        return meta;
    }

    public static RosterRevisionFile? DeserializeRevision(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var file = JsonSerializer.Deserialize<RosterRevisionFile>(json, Options);
        if (file is null) return null;
        if (file.Schema != CurrentSchema) return null;
        if (string.IsNullOrWhiteSpace(file.RosterId) || file.Revision < 1) return null;
        if (file.Entries is null) return null;

        file.Name ??= string.Empty;
        file.ClassName ??= string.Empty;
        file.Note ??= string.Empty;

        foreach (var entry in file.Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Name)) return null;
            entry.Number ??= string.Empty;
            entry.Gender ??= string.Empty;
            entry.Notes ??= string.Empty;
            entry.OriginalGroup ??= string.Empty;
        }

        return file;
    }

    public static RosterEntryFile ToFile(RosterEntry entry) => new()
    {
        Name = entry.Name,
        Number = entry.Number,
        Gender = entry.Gender,
        Height = entry.Height,
        Vision = entry.Vision,
        Score = entry.Score,
        Notes = entry.Notes,
        OriginalGroup = entry.OriginalGroup,
    };

    public static RosterEntry ToEntry(RosterEntryFile file) => new(
        file.Name,
        file.Number,
        file.Gender,
        file.Height,
        file.Vision,
        file.Score,
        file.Notes,
        file.OriginalGroup);
}
