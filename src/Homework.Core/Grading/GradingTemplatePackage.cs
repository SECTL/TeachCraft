using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Homework.Core.Grading;

/// <summary>
/// 布置作业便携共享包（<c>.tcwork.zip</c>）导入导出：
/// 单文件打包 <c>template.json</c> 及关联的原卷参考图、答案卷预览图与空白答题卡样例图；
/// 导入时同时兼容轻量纯 <c>.json</c> 模板文件。全程本机离线处理，严格校验防路径穿越与大小上限。
/// </summary>
public static class GradingTemplatePackage
{
    public const string FileExtension = ".tcwork.zip";
    public const string ManifestEntryName = "template.json";

    private const string ReferenceFolder = "reference-pages/";
    private const string AnswerSheetFolder = "answer-sheet-pages/";
    private const string BlankCardFolder = "blank-card-pages/";
    private const long MaxManifestBytes = 8 * 1024 * 1024;
    private const long MaxImageBytes = 32 * 1024 * 1024;
    private const int MaxImagesPerCategory = 200;

    public sealed record PackageInfo(
        string TemplateName,
        int QuestionCount,
        int ReferencePageCount,
        int AnswerSheetPageCount,
        int BlankCardPageCount);

    public sealed record ImportedTemplateResult(
        GradingTemplate Template,
        string OriginalName,
        bool RenamedForConflict,
        int ReferencePageCount,
        int AnswerSheetPageCount,
        int BlankCardPageCount);

    public static string SuggestExportFileName(string? templateName)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var raw = string.IsNullOrWhiteSpace(templateName) ? "布置作业" : templateName.Trim();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(invalid.Contains(ch) ? '_' : ch);

        var cleaned = sb.ToString().Trim().Trim('.');
        if (string.IsNullOrEmpty(cleaned)) cleaned = "布置作业";
        if (cleaned.Length > 80) cleaned = cleaned[..80].TrimEnd();
        return cleaned + FileExtension;
    }

    public static PackageInfo ExportToFile(
        GradingTemplate template,
        IGradingTemplateStore store,
        string outputPath,
        IReadOnlyList<byte[]>? referencePagesOverride = null,
        IReadOnlyList<byte[]>? answerSheetPagesOverride = null,
        IReadOnlyList<byte[]>? blankCardPagesOverride = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new HomeworkException("请选择有效的导出文件路径。");

        var refImages = ResolveImagesForExport(referencePagesOverride, () => store.LoadReferencePageImages(template));
        var ansImages = ResolveImagesForExport(answerSheetPagesOverride, () => store.LoadAnswerSheetPageImages(template));
        var blankImages = ResolveImagesForExport(blankCardPagesOverride, () => store.LoadBlankCardPageImages(template));

        var refNames = refImages.Select((_, i) => $"page-{i + 1:00}.jpg").ToArray();
        var ansNames = ansImages.Select((_, i) => $"page-{i + 1:00}.jpg").ToArray();
        var blankNames = blankImages.Select((_, i) => $"page-{i + 1:00}.jpg").ToArray();

        var manifestTemplate = template with
        {
            ReferencePaperPages = refNames.Length > 0 ? refNames : null,
            AnswerSheetPages = ansNames.Length > 0 ? ansNames : null,
            BlankCardPages = blankNames.Length > 0 ? blankNames : null,
        };

        var fullOutput = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmpPath = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var stream = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                var manifestEntry = zip.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                    writer.Write(GradingTemplate.ToJson(manifestTemplate));

                WriteImageEntries(zip, ReferenceFolder, refNames, refImages);
                WriteImageEntries(zip, AnswerSheetFolder, ansNames, ansImages);
                WriteImageEntries(zip, BlankCardFolder, blankNames, blankImages);
            }

            File.Move(tmpPath, fullOutput, overwrite: true);
        }
        catch (HomeworkException)
        {
            TryDeleteQuietly(tmpPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDeleteQuietly(tmpPath);
            throw new HomeworkException($"导出作业包失败：{ex.Message}", ex);
        }

        return new PackageInfo(
            manifestTemplate.Name,
            manifestTemplate.Questions.Count,
            refImages.Count,
            ansImages.Count,
            blankImages.Count);
    }

    public static ImportedTemplateResult ImportToStore(string inputPath, IGradingTemplateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            throw new HomeworkException("找不到指定的作业共享包文件。");

        GradingTemplate parsed;
        List<byte[]> refImages = [];
        List<byte[]> ansImages = [];
        List<byte[]> blankImages = [];

        if (inputPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var info = new FileInfo(inputPath);
            if (info.Length > MaxManifestBytes)
                throw new HomeworkException("作业模板文件过大，无法导入。");

            var json = ReadUtf8Text(inputPath);
            parsed = ParseTemplateJson(json);
            parsed = parsed with
            {
                ReferencePaperPages = null,
                AnswerSheetPages = null,
                BlankCardPages = null,
            };
        }
        else
        {
            try
            {
                using var stream = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

                var manifestEntry = zip.Entries.FirstOrDefault(e =>
                    string.Equals(NormalizeEntryName(e.FullName), ManifestEntryName, StringComparison.OrdinalIgnoreCase));
                if (manifestEntry is null)
                    throw new HomeworkException($"共享包缺少 {ManifestEntryName}，不是有效的布置作业包。");
                if (manifestEntry.Length > MaxManifestBytes)
                    throw new HomeworkException("共享包内的作业配置过大，无法导入。");

                string json;
                using (var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
                    json = ReadBoundedText(reader, MaxManifestBytes);

                parsed = ParseTemplateJson(json);
                refImages = ReadImageEntries(zip, ReferenceFolder);
                ansImages = ReadImageEntries(zip, AnswerSheetFolder);
                blankImages = ReadImageEntries(zip, BlankCardFolder);
            }
            catch (InvalidDataException ex)
            {
                throw new HomeworkException("共享包文件已损坏或不是有效的 zip 压缩包。", ex);
            }
        }

        // 保留原作业设置与题目结构，但不因缺少答案而阻断草稿/AI 解题类共享包的导入。
        parsed = parsed.Normalize(requireAnswers: false);

        var originalName = string.IsNullOrWhiteSpace(parsed.Name) ? "导入作业" : parsed.Name.Trim();
        var existingNames = store.List().Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finalName = MakeUniqueName(originalName, existingNames, out var renamed);
        var newId = Guid.NewGuid();

        IReadOnlyList<string> savedRef = [];
        IReadOnlyList<string> savedAns = [];
        IReadOnlyList<string> savedBlank = [];

        if (refImages.Count > 0)
        {
            savedRef = store.SaveReferencePages(newId, refImages);
            if (!string.IsNullOrEmpty(store.LastError))
            {
                store.Delete(newId);
                throw new HomeworkException(store.LastError);
            }
        }
        if (ansImages.Count > 0)
        {
            savedAns = store.SaveAnswerSheetPages(newId, ansImages);
            if (!string.IsNullOrEmpty(store.LastError))
            {
                store.Delete(newId);
                throw new HomeworkException(store.LastError);
            }
        }
        if (blankImages.Count > 0)
        {
            savedBlank = store.SaveBlankCardPages(newId, blankImages);
            if (!string.IsNullOrEmpty(store.LastError))
            {
                store.Delete(newId);
                throw new HomeworkException(store.LastError);
            }
        }

        var imported = parsed with
        {
            Id = newId,
            Name = finalName,
            ReferencePaperPages = savedRef.Count > 0 ? savedRef : null,
            AnswerSheetPages = savedAns.Count > 0 ? savedAns : null,
            BlankCardPages = savedBlank.Count > 0 ? savedBlank : null,
        };

        store.Save(imported);
        if (!string.IsNullOrEmpty(store.LastError))
        {
            store.Delete(newId);
            throw new HomeworkException(store.LastError);
        }

        return new ImportedTemplateResult(
            imported,
            originalName,
            renamed,
            savedRef.Count,
            savedAns.Count,
            savedBlank.Count);
    }

    private static IReadOnlyList<byte[]> ResolveImagesForExport(
        IReadOnlyList<byte[]>? overridePages,
        Func<IReadOnlyList<ReferencePageImage>> loadFromStore)
    {
        if (overridePages is { Count: > 0 })
            return overridePages.Where(b => b is { Length: > 0 }).ToArray();
        return loadFromStore()
            .OrderBy(p => p.PageNumber)
            .Select(p => p.JpegBytes)
            .Where(b => b is { Length: > 0 })
            .ToArray();
    }

    private static void WriteImageEntries(
        ZipArchive zip, string folder, IReadOnlyList<string> names, IReadOnlyList<byte[]> images)
    {
        for (var i = 0; i < images.Count && i < names.Count; i++)
        {
            var entry = zip.CreateEntry(folder + names[i], CompressionLevel.NoCompression);
            using var entryStream = entry.Open();
            entryStream.Write(images[i], 0, images[i].Length);
        }
    }

    private static List<byte[]> ReadImageEntries(ZipArchive zip, string folderPrefix)
    {
        var matches = zip.Entries
            .Select(e => (Entry: e, Name: NormalizeEntryName(e.FullName)))
            .Where(x => x.Name.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(x => (x.Entry, FileName: x.Name[folderPrefix.Length..]))
            // 严禁子目录与路径穿越，仅允许顶层安全文件名
            .Where(x => !string.IsNullOrEmpty(x.FileName)
                        && !x.FileName.Contains('/')
                        && !x.FileName.Contains('\\')
                        && !x.FileName.Contains("..", StringComparison.Ordinal)
                        && IsAllowedImageExtension(x.FileName))
            .OrderBy(x => x.FileName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxImagesPerCategory)
            .ToList();

        var result = new List<byte[]>(matches.Count);
        foreach (var (entry, _) in matches)
        {
            if (entry.Length <= 0 || entry.Length > MaxImageBytes) continue;
            using var es = entry.Open();
            var bytes = ReadBoundedBytes(es, MaxImageBytes);
            if (bytes.Length > 0) result.Add(bytes);
        }
        return result;
    }

    private static bool IsAllowedImageExtension(string fileName) =>
        fileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeEntryName(string raw) =>
        raw.Replace('\\', '/').TrimStart('/');

    private static GradingTemplate ParseTemplateJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new HomeworkException("作业配置内容为空，无法导入。");
        try
        {
            return GradingTemplate.FromJson(json);
        }
        catch (JsonException ex)
        {
            throw new HomeworkException("作业配置 JSON 格式有误，无法导入。", ex);
        }
    }

    private static string ReadUtf8Text(string path)
    {
        try
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new HomeworkException($"读取作业文件失败：{ex.Message}", ex);
        }
    }

    private static string ReadBoundedText(StreamReader reader, long maxBytes)
    {
        var buffer = new char[4096];
        var sb = new StringBuilder();
        var maxChars = maxBytes;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (sb.Length + read > maxChars)
                throw new HomeworkException("共享包内的作业配置过大，无法导入。");
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }

    private static byte[] ReadBoundedBytes(Stream stream, long maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new HomeworkException("共享包内的图片附件过大，无法导入。");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static string MakeUniqueName(string originalName, HashSet<string> existingNames, out bool renamed)
    {
        if (!existingNames.Contains(originalName))
        {
            renamed = false;
            return originalName;
        }

        renamed = true;
        var candidate = $"{originalName}（导入）";
        var n = 2;
        while (existingNames.Contains(candidate))
            candidate = $"{originalName}（导入 {n++}）";
        return candidate;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}
