using System.Text.Json;
using System.Text.Json.Serialization;
using RetryBook.Core.Models;
using TeachCraft.Roster;

namespace RetryBook.Core.Persistence;

/// <summary>错题本归档文件：一份 JSON 就是一个错题本，Revision 乐观并发只前进。</summary>
public sealed record WrongBookFile(
    int FormatVersion,
    Guid Id,
    string Name,
    string Subject,
    RosterLink? RosterLink,
    long Revision,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<WrongItem> Items)
{
    public const int CurrentFormatVersion = 1;
}

/// <summary>列表用的错题本概要（不含条目内容）。</summary>
public sealed record WrongBookSummary(
    Guid Id,
    string Name,
    string Subject,
    int ItemCount,
    int MasteredCount,
    DateTimeOffset UpdatedAt);

/// <summary>错题本本机存储：列表按更新时间降序；损坏文件改名备份、不删老师文件；写盘走 .tmp + 覆盖移动。</summary>
public interface IRetryBookStore
{
    IReadOnlyList<WrongBookSummary> List();

    WrongBookFile? Load(Guid id);

    bool Save(WrongBookFile file);

    bool Delete(Guid id);

    string? LastError { get; }
}

public sealed class FileRetryBookStore : IRetryBookStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public FileRetryBookStore(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "RetryBook", "books")
            : Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string? LastError { get; private set; }

    public IReadOnlyList<WrongBookSummary> List()
    {
        LastError = null;
        if (!Directory.Exists(RootDirectory)) return Array.Empty<WrongBookSummary>();

        var list = new List<WrongBookSummary>();
        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            var file = ReadOne(path, out _);
            if (file is null) continue;
            list.Add(new WrongBookSummary(file.Id, file.Name, file.Subject, file.Items.Count,
                file.Items.Count(i => i.Mastered), file.UpdatedAt));
        }
        return list.OrderByDescending(s => s.UpdatedAt).ToArray();
    }

    public WrongBookFile? Load(Guid id)
    {
        LastError = null;
        var path = PathFor(id);
        return File.Exists(path) ? ReadOne(path, out _) : null;
    }

    public bool Save(WrongBookFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        LastError = null;
        try
        {
            Directory.CreateDirectory(RootDirectory);
            var path = PathFor(file.Id);

            // 乐观并发：文件已在时只接受「磁盘版本 + 1」；损坏文件不盲写。
            if (File.Exists(path))
            {
                var existing = ReadOne(path, out _);
                if (existing is null)
                {
                    LastError = "本机错题本文件已损坏或被其他程序改写，未保存。请重新载入后再试。";
                    return false;
                }
                if (file.Revision != existing.Revision + 1)
                {
                    LastError = "这个错题本已被其他程序修改，未保存。请重新载入后再试。";
                    return false;
                }
            }

            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(file, JsonOptions));
            File.Move(temporary, path, overwrite: true);
            if (File.Exists(temporary)) File.Delete(temporary);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or NotSupportedException or JsonException)
        {
            LastError = "保存失败：请检查本机存储权限。";
            return false;
        }
    }

    public bool Delete(Guid id)
    {
        LastError = null;
        try
        {
            var path = PathFor(id);
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastError = "删除错题本失败：请检查文件是否被占用。";
            return false;
        }
    }

    private string PathFor(Guid id) => Path.Combine(RootDirectory, $"{id:N}.json");

    /// <summary>读一份归档；损坏或版本不支持时改名留备份（只改名、不删除），返回 null。</summary>
    private WrongBookFile? ReadOne(string path, out bool damaged)
    {
        damaged = false;
        try
        {
            var json = File.ReadAllText(path);
            var file = JsonSerializer.Deserialize<WrongBookFile>(json, JsonOptions);
            if (file is null || file.FormatVersion > WrongBookFile.CurrentFormatVersion)
            {
                damaged = true;
                BackupDamaged(path);
                return null;
            }
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            damaged = true;
            BackupDamaged(path);
            return null;
        }
    }

    private static void BackupDamaged(string path)
    {
        try
        {
            var backup = $"{path}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}";
            if (!File.Exists(backup)) File.Move(path, backup);
        }
        catch (Exception)
        {
            // 留备份失败也不抛：读档失败本来就要回落到空。
        }
    }
}

/// <summary>走查 / 测试用的内存错题本存储。</summary>
public sealed class InMemoryRetryBookStore : IRetryBookStore
{
    private readonly Dictionary<Guid, WrongBookFile> _files = new();
    private readonly List<Guid> _deleted = [];

    public string? LastError { get; private set; }

    public bool FailNextSave { get; set; }

    public IReadOnlyList<Guid> DeletedIds => _deleted;

    public IReadOnlyList<WrongBookSummary> List() =>
        _files.Values
            .OrderByDescending(f => f.UpdatedAt)
            .Select(f => new WrongBookSummary(f.Id, f.Name, f.Subject, f.Items.Count,
                f.Items.Count(i => i.Mastered), f.UpdatedAt))
            .ToArray();

    public WrongBookFile? Load(Guid id) => _files.TryGetValue(id, out var file) ? file : null;

    public bool Save(WrongBookFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        LastError = null;
        if (FailNextSave)
        {
            FailNextSave = false;
            LastError = "保存失败：测试注入。";
            return false;
        }
        if (_files.TryGetValue(file.Id, out var existing) && file.Revision != existing.Revision + 1)
        {
            LastError = "这个错题本已被其他程序修改，未保存。请重新载入后再试。";
            return false;
        }
        _files[file.Id] = file;
        return true;
    }

    public bool Delete(Guid id)
    {
        LastError = null;
        _files.Remove(id);
        _deleted.Add(id);
        return true;
    }
}
