using Homework.Core.Pages;
using SkiaSharp;

namespace Homework.Core.Persistence;

/// <summary>
/// 生成的作文评价页 PNG 的本机持久化存储：
/// 默认落在 <c>%LOCALAPPDATA%\TeachCraft\Homework\essay-sheets\{batchId}\</c>，
/// 使已保存的批次重新打开时能无损还原插入的评价页，且绝不污染用户的原始作业目录。
/// </summary>
public interface IEssayEvaluationSheetStore
{
    string SaveSheetPng(Guid batchId, Guid studentId, int pageIndex, SKBitmap bitmap, out string contentHash);
    void DeleteBatchSheets(Guid batchId);
    void PruneBatchSheets(Guid batchId, IReadOnlySet<string> activePaths);
}

public sealed class FileEssayEvaluationSheetStore : IEssayEvaluationSheetStore
{
    public FileEssayEvaluationSheetStore(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Homework", "essay-sheets")
            : Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string SaveSheetPng(Guid batchId, Guid studentId, int pageIndex, SKBitmap bitmap, out string contentHash)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var batchDir = Path.Combine(RootDirectory, batchId.ToString("N"));
        Directory.CreateDirectory(batchDir);

        var fileName = $"essay_{studentId:N}_p{Math.Max(1, pageIndex)}_{Guid.NewGuid():N}.png";
        var targetPath = Path.Combine(batchDir, fileName);
        var tempPath = targetPath + ".tmp";

        try
        {
            using (var image = SKImage.FromBitmap(bitmap))
            using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
            using (var stream = File.Create(tempPath))
            {
                if (data is null)
                    throw new HomeworkException("编码作文评价页图片失败。");
                data.SaveTo(stream);
            }
            File.Move(tempPath, targetPath, overwrite: true);
            contentHash = PageImageDecoder.ComputeContentHash(bitmap);
            return targetPath;
        }
        catch (HomeworkException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDeleteFile(tempPath);
            throw new HomeworkException("保存作文评价页失败：请检查磁盘空间与本机写入权限。", ex);
        }
    }

    public void DeleteBatchSheets(Guid batchId)
    {
        try
        {
            var batchDir = Path.Combine(RootDirectory, batchId.ToString("N"));
            if (Directory.Exists(batchDir))
                Directory.Delete(batchDir, recursive: true);
        }
        catch
        {
            // 清理失败不阻断批次删除。
        }
    }

    public void PruneBatchSheets(Guid batchId, IReadOnlySet<string> activePaths)
    {
        try
        {
            var batchDir = Path.Combine(RootDirectory, batchId.ToString("N"));
            if (!Directory.Exists(batchDir)) return;
            foreach (var file in Directory.EnumerateFiles(batchDir, "*.png"))
            {
                var full = Path.GetFullPath(file);
                if (!activePaths.Contains(full))
                    TryDeleteFile(full);
            }
        }
        catch
        {
            // 尽力而为清理，保留当前活跃文件。
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}
