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

    /// <summary>保存原卷参考页 JPEG（1 起编号）并返回相对文件名清单；空实现返回空数组。</summary>
    IReadOnlyList<string> SaveReferencePages(Guid templateId, IReadOnlyList<byte[]> jpegPages) => [];

    /// <summary>解析模板已保存的原卷参考页本机路径（过滤非法文件名与缺失文件）。</summary>
    IReadOnlyList<string> ResolveReferencePagePaths(GradingTemplate template) => [];

    /// <summary>读取模板已保存的原卷参考页 JPEG 字节供批改或 MCP 使用。</summary>
    IReadOnlyList<ReferencePageImage> LoadReferencePageImages(GradingTemplate template) => [];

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
            LastError = $"保存作业信息失败：{t.Name}，请检查本机存储权限。";
        }
    }

    public void Delete(Guid id)
    {
        LastError = null;
        try
        {
            var path = PathFor(id);
            if (File.Exists(path)) File.Delete(path);
            var refDir = ReferenceDirectoryFor(id);
            if (Directory.Exists(refDir)) Directory.Delete(refDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastError = $"删除作业信息失败：{id}，请检查本机存储权限。";
        }
    }

    public IReadOnlyList<string> SaveReferencePages(Guid templateId, IReadOnlyList<byte[]> jpegPages)
    {
        LastError = null;
        ArgumentNullException.ThrowIfNull(jpegPages);
        var refDir = ReferenceDirectoryFor(templateId);
        try
        {
            if (jpegPages.Count == 0)
            {
                if (Directory.Exists(refDir)) Directory.Delete(refDir, recursive: true);
                return [];
            }

            Directory.CreateDirectory(refDir);
            var names = new List<string>(jpegPages.Count);
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < jpegPages.Count; i++)
            {
                var bytes = jpegPages[i];
                if (bytes is null || bytes.Length == 0) continue;
                var name = $"page-{i + 1:00}.jpg";
                var dest = Path.Combine(refDir, name);
                var tmp = dest + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, dest, overwrite: true);
                if (File.Exists(tmp)) File.Delete(tmp);
                names.Add(name);
                keep.Add(name);
            }

            foreach (var existing in Directory.EnumerateFiles(refDir, "page-*.jpg"))
            {
                var fileName = Path.GetFileName(existing);
                if (!keep.Contains(fileName))
                    File.Delete(existing);
            }

            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastError = $"保存原卷参考图失败：{templateId}，请检查本机存储权限。";
            return [];
        }
    }

    public IReadOnlyList<string> ResolveReferencePagePaths(GradingTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.ReferencePaperPages is not { Count: > 0 } pages) return [];

        var refDir = Path.GetFullPath(ReferenceDirectoryFor(template.Id));
        var prefix = refDir.EndsWith(Path.DirectorySeparatorChar)
            ? refDir
            : refDir + Path.DirectorySeparatorChar;
        var resolved = new List<string>(pages.Count);
        foreach (var raw in pages)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var fileName = Path.GetFileName(raw);
            if (!string.Equals(fileName, raw, StringComparison.Ordinal)) continue;
            var full = Path.GetFullPath(Path.Combine(refDir, fileName));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(full)) resolved.Add(full);
        }
        return resolved;
    }

    public IReadOnlyList<ReferencePageImage> LoadReferencePageImages(GradingTemplate template)
    {
        var paths = ResolveReferencePagePaths(template);
        if (paths.Count == 0) return [];

        var result = new List<ReferencePageImage>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            try
            {
                var bytes = File.ReadAllBytes(paths[i]);
                if (bytes.Length == 0) continue;
                var pageNo = TryParseReferencePageNumber(paths[i]) ?? (i + 1);
                result.Add(new ReferencePageImage(pageNo, bytes));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = $"读取原卷参考图失败：{Path.GetFileName(paths[i])}。";
            }
        }
        return result.OrderBy(p => p.PageNumber).ToArray();
    }

    private static int? TryParseReferencePageNumber(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        const string marker = "page-";
        if (stem.StartsWith(marker, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(stem[marker.Length..], out var n) && n >= 1)
            return n;
        return null;
    }

    private string ReferenceDirectoryFor(Guid id) => Path.Combine(RootDirectory, "reference-pages", id.ToString("N"));

    private GradingTemplate? ReadOne(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                LastError = $"读取作业信息失败：{Path.GetFileName(path)}，文件为空。";
                return null;
            }
            return GradingTemplate.FromJson(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or NotSupportedException or JsonException or HomeworkException)
        {
            LastError = $"读取作业信息失败：{Path.GetFileName(path)}，文件可能已损坏。";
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
