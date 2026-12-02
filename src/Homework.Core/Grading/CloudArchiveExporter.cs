using System.Text;
using System.Text.Json;

namespace Homework.Core.Grading;

/// <summary>一页待存档试卷：原始文件路径 + 显示名 + 该页批改结果 JSON（可空）。</summary>
public sealed record CloudArchivePaper(string SourcePath, string DisplayName, string? GradingJson = null);

/// <summary>导出结果。全部是机器可读字段，供界面状态栏与测试断言。</summary>
public sealed record CloudArchiveExportResult(
    int PaperCount,
    int GradingCount,
    IReadOnlyList<string> WrittenPaths,
    string TargetDirectory);

/// <summary>
/// 降级分支的存档落点：老师选定的本机目录。没有云端副本、没有 TTL、没有网络请求。
/// </summary>
public interface ICloudArchiveExporter
{
    Task<CloudArchiveExportResult> ExportToTeacherFolderAsync(
        IReadOnlyList<CloudArchivePaper> papers, string targetDirectory, CancellationToken ct);
}

/// <summary>
/// 逐字节复制试卷页，不解码、不重压缩、不降质；批改结果写进同目录的 JSON 旁车文件。
/// 先写暂存目录，全部成功再原子改名；取消或失败时暂存目录被清掉，绝不留下半份存档。
/// </summary>
public sealed class FileCloudArchiveExporter : ICloudArchiveExporter
{
    private readonly TimeProvider _time;

    /// <summary>时钟只用于给导出目录打时间戳；降级分支没有 TTL，不会按时间删除任何文件。</summary>
    public FileCloudArchiveExporter(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    public async Task<CloudArchiveExportResult> ExportToTeacherFolderAsync(
        IReadOnlyList<CloudArchivePaper> papers, string targetDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new HomeworkException(CloudArchiveText.MissingFolder);

        var targetFull = Path.GetFullPath(targetDirectory);
        var sourceDirs = papers
            .Select(p => Path.GetDirectoryName(Path.GetFullPath(p.SourcePath)))
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => d!)
            .ToList();
        if (sourceDirs.Any(dir => IsSameOrDescendant(targetFull, dir)))
            throw new HomeworkException(CloudArchiveText.SourceOverlap);

        var stamp = _time.GetUtcNow().ToString("yyyyMMdd_HHmmss_fff");
        var finalDir = Path.Combine(targetFull, $"云存档_{stamp}");
        var staging = Path.Combine(targetFull, $".cloud-archive-staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);

        try
        {
            var written = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var gradings = new List<(string Paper, string Json)>();

            for (var i = 0; i < papers.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var paper = papers[i];
                var source = Path.GetFullPath(paper.SourcePath);
                if (!File.Exists(source))
                    throw new HomeworkException(CloudArchiveText.MissingPage);

                var extension = Path.GetExtension(source);
                var baseName = SafeName(paper.DisplayName);
                var name = $"{baseName}_{i + 1:D2}{extension}";
                if (!used.Add(name))
                {
                    var suffix = 2;
                    while (!used.Add($"{baseName}_{i + 1:D2}_{suffix}{extension}")) suffix++;
                    name = $"{baseName}_{i + 1:D2}_{suffix}{extension}";
                }

                var destination = Path.Combine(staging, name);
                // 逐字节复制：不解码、不重压缩、不降质，也不改源文件。
                await Task.Run(() => File.Copy(source, destination, overwrite: false), ct)
                    .ConfigureAwait(false);
                written.Add(destination);

                if (!string.IsNullOrWhiteSpace(paper.GradingJson))
                    gradings.Add((name, paper.GradingJson!));
            }

            ct.ThrowIfCancellationRequested();
            if (gradings.Count > 0)
            {
                var sidecar = BuildSidecar(gradings);
                await File.WriteAllTextAsync(
                    Path.Combine(staging, CloudArchiveText.GradingSidecarName), sidecar, ct)
                    .ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, finalDir);

            return new CloudArchiveExportResult(
                papers.Count,
                gradings.Count,
                written.Select(p => Path.Combine(finalDir, Path.GetFileName(p))).ToArray(),
                finalDir);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    /// <summary>Windows 路径不区分大小写，其它平台按序数比较。</summary>
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// 目标目录等于源目录或位于其下即算重叠。先归一化末尾分隔符，
    /// 再按「源目录 + 分隔符」做边界比较，避免把 C:\a\bc 当成 C:\a\b 的子目录。
    /// </summary>
    private static bool IsSameOrDescendant(string candidate, string directory)
    {
        var candidateFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var directoryFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(candidateFull, directoryFull, PathComparison))
            return true;

        var prefix = directoryFull.EndsWith(Path.DirectorySeparatorChar)
            ? directoryFull
            : directoryFull + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(prefix, PathComparison);
    }

    private static string BuildSidecar(IReadOnlyList<(string Paper, string Json)> gradings)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (var (paper, json) in gradings)
            {
                writer.WriteStartObject();
                writer.WriteString("paper", paper);
                writer.WritePropertyName("grading");
                using (var document = JsonDocument.Parse(json))
                    document.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string SafeName(string displayName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (string.IsNullOrWhiteSpace(displayName) ? "试卷" : displayName)
            .Select(c => invalid.Contains(c) ? '_' : c)
            .ToArray();
        var name = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(name) ? "试卷" : name;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
