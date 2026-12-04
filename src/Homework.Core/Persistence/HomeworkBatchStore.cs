using System.Text.Json;
using System.Text.Json.Serialization;
using Homework.Core.Models;

namespace Homework.Core.Persistence;

/// <summary>
/// 批次本机归档存储。列表按更新时间降序，损坏或版本不支持的单个文件只跳过，
/// 不影响其它归档；写盘走 .tmp + File.Move 覆盖，留下半截文件也不会顶掉旧档。
/// </summary>
public interface IHomeworkBatchStore
{
    IReadOnlyList<HomeworkBatchSnapshot> List();

    HomeworkBatchSnapshot? Load(Guid id);

    bool Save(HomeworkBatchSnapshot snapshot);

    bool Delete(Guid id);

    string? LastError { get; }
}

public sealed class FileHomeworkBatchStore : IHomeworkBatchStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public FileHomeworkBatchStore(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Homework", "batches")
            : Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string? LastError { get; private set; }

    public IReadOnlyList<HomeworkBatchSnapshot> List()
    {
        LastError = null;
        if (!Directory.Exists(RootDirectory)) return Array.Empty<HomeworkBatchSnapshot>();

        var snapshots = new List<HomeworkBatchSnapshot>();
        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            var snapshot = ReadOne(path);
            if (snapshot is not null) snapshots.Add(snapshot);
        }

        return snapshots.OrderByDescending(s => s.UpdatedAt).ToArray();
    }

    public HomeworkBatchSnapshot? Load(Guid id)
    {
        LastError = null;
        var path = PathFor(id);
        return File.Exists(path) ? ReadOne(path) : null;
    }

    public bool Save(HomeworkBatchSnapshot snapshot)
    {
        LastError = null;
        try
        {
            Directory.CreateDirectory(RootDirectory);
            var path = PathFor(snapshot.Id);
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot, JsonOptions));
            File.Move(temporary, path, overwrite: true);
            if (File.Exists(temporary)) File.Delete(temporary);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or NotSupportedException or JsonException)
        {
            LastError = "自动保存失败：请检查本机存储权限。";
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
            LastError = "删除归档失败：请检查本机存储权限。";
            return false;
        }
    }

    private HomeworkBatchSnapshot? ReadOne(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var json = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(json))
                {
                    LastError = $"读取作业归档失败：{Path.GetFileName(path)} 文件为空。";
                    return null;
                }

                var snapshot = JsonSerializer.Deserialize<HomeworkBatchSnapshot>(json, JsonOptions);
                if (snapshot is null || snapshot.FormatVersion != HomeworkBatchSnapshot.CurrentFormatVersion)
                {
                    LastError = $"读取作业归档失败：{Path.GetFileName(path)} 版本不受支持。";
                    return null;
                }

                return snapshot;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(10);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                          or NotSupportedException or JsonException)
            {
                LastError = $"读取作业归档失败：{Path.GetFileName(path)} 文件可能已损坏。";
                return null;
            }
        }

        return null;
    }

    private string PathFor(Guid id) => Path.Combine(RootDirectory, id.ToString("D") + ".json");
}

/// <summary>走查 / 单元测试用的空存储：不落盘、不读真实归档。</summary>
public sealed class NoopHomeworkBatchStore : IHomeworkBatchStore
{
    public IReadOnlyList<HomeworkBatchSnapshot> List() => Array.Empty<HomeworkBatchSnapshot>();

    public HomeworkBatchSnapshot? Load(Guid id) => null;

    public bool Save(HomeworkBatchSnapshot snapshot) => true;

    public bool Delete(Guid id) => true;

    public string? LastError => null;
}
