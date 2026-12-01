using System.Text.Json;

namespace Homework.Core.Grading;

/// <summary>
/// 批改模板的本机存储。只落 %LOCALAPPDATA%\TeachCraft\Homework\grading\{id}.json，
/// 不联网、不随工程走；走查路径注入 <see cref="NoopGradingTemplateStore"/>。
/// </summary>
public interface IGradingTemplateStore
{
    IReadOnlyList<GradingTemplate> List();

    GradingTemplate? Load(Guid id);

    void Save(GradingTemplate t);

    void Delete(Guid id);

    string? LastError { get; }
}

/// <summary>
/// 一份模板一个 JSON 文件。原子写（.tmp + File.Move 覆盖）；单个文件损坏时
/// 记入 <see cref="LastError"/> 并跳过，不让整份模板列表打不开。
/// </summary>
public sealed class FileGradingTemplateStore : IGradingTemplateStore
{
    public FileGradingTemplateStore(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Homework", "grading")
            : Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string? LastError { get; private set; }

    public IReadOnlyList<GradingTemplate> List()
    {
        LastError = null;
        if (!Directory.Exists(RootDirectory)) return Array.Empty<GradingTemplate>();

        var templates = new List<GradingTemplate>();
        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            var template = ReadOne(path);
            if (template is not null) templates.Add(template);
        }

        // OrderBy 是稳定排序；同名模板保持文件系统枚举顺序，不抖动。
        return templates.OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
    }

    public GradingTemplate? Load(Guid id)
    {
        LastError = null;
        var path = PathFor(id);
        return File.Exists(path) ? ReadOne(path) : null;
    }

    public void Save(GradingTemplate t)
    {
        LastError = null;
        try
        {
            Directory.CreateDirectory(RootDirectory);
            var path = PathFor(t.Id);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, GradingTemplate.ToJson(t));
            // overwrite 语义保证要么是旧的完整文件，要么是新的完整文件。
            File.Move(temporary, path, overwrite: true);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or NotSupportedException or JsonException)
        {
            LastError = $"保存批改模板失败：{t.Name}，请检查本机存储权限。";
        }
    }

    public void Delete(Guid id)
    {
        LastError = null;
        try
        {
            var path = PathFor(id);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastError = $"删除批改模板失败：{id}，请检查本机存储权限。";
        }
    }

    private GradingTemplate? ReadOne(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                LastError = $"读取批改模板失败：{Path.GetFileName(path)}，文件为空。";
                return null;
            }
            return GradingTemplate.FromJson(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or NotSupportedException or JsonException or HomeworkException)
        {
            LastError = $"读取批改模板失败：{Path.GetFileName(path)}，文件可能已损坏。";
            return null;
        }
    }

    private string PathFor(Guid id) => Path.Combine(RootDirectory, id.ToString() + ".json");
}

/// <summary>走查 / 未启用批改时的空实现：不读盘、不写盘、不报错。</summary>
public sealed class NoopGradingTemplateStore : IGradingTemplateStore
{
    public IReadOnlyList<GradingTemplate> List() => Array.Empty<GradingTemplate>();

    public GradingTemplate? Load(Guid id) => null;

    public void Save(GradingTemplate t)
    {
    }

    public void Delete(Guid id)
    {
    }

    public string? LastError => null;
}
