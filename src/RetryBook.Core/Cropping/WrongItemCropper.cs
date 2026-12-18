using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using Homework.Core.Recognition;
using RetryBook.Core.Models;
using SkiaSharp;

namespace RetryBook.Core.Cropping;

/// <summary>把一页源文件解码成位图（图片按 EXIF 摆正；PDF 页按页码渲染），供圈选与裁图共用。</summary>
public static class RetryPageDecoder
{
    /// <summary>预览 / 裁图时的较长边上限。足够看清题目，又不至于把 50MP 照片整张解出来。</summary>
    public const int LongEdge = 2800;

    public static DecodedPageImage Decode(WrongSourceKind kind, string sourcePath, int pageNumber)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new RetryBookException($"找不到源文件：{Path.GetFileName(sourcePath)}。");

        var page = new HomeworkPage
        {
            Kind = kind == WrongSourceKind.LocalPdf ? HomeworkPageKind.PdfPage : HomeworkPageKind.Image,
            SourcePath = sourcePath,
            SourcePageNumber = Math.Max(1, pageNumber),
        };
        return PageImageDecoder.DecodePage(page, LongEdge, pdfDpi: 200);
    }
}

/// <summary>错题裁图：把归一化选区从整页位图裁成 PNG 字节，供错题卡片、重练卷排版与导出共用。</summary>
public static class WrongItemCropper
{
    /// <summary>裁图四边外扩比例（相对页宽 / 页高），让题干边缘不至于被切掉。</summary>
    public const double MarginRatio = 0.012;

    /// <summary>裁图后最长边上限；既用于显示，也用于重练卷排版（成卷会按比例缩放）。</summary>
    public const int MaxEdge = 1600;

    /// <summary>按归一化选区裁图并编码成 PNG。返回的字节数组可直接写盘或嵌入重练卷。</summary>
    public static byte[] CropToPng(SKBitmap page, NormalizedRect rect)
    {
        ArgumentNullException.ThrowIfNull(page);
        using var cropped = GradingRegionCropper.Crop(page, rect, MarginRatio, MaxEdge);
        using var image = SKImage.FromBitmap(cropped);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        if (data is null) throw new RetryBookException("裁图编码失败。");
        return data.ToArray();
    }

    /// <summary>从源文件直接裁出 PNG：先解码整页，再按选区裁切。</summary>
    public static byte[] CropFromSource(WrongSourceKind kind, string sourcePath, int pageNumber, NormalizedRect rect)
    {
        using var decoded = RetryPageDecoder.Decode(kind, sourcePath, pageNumber);
        return CropToPng(decoded.Bitmap, rect);
    }

    /// <summary>裁图落盘路径：%LOCALAPPDATA%\TeachCraft\RetryBook\crops\&lt;bookId&gt;\&lt;itemId&gt;.png。</summary>
    public static string CropPath(Guid bookId, Guid itemId, string? rootDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "RetryBook", "crops")
            : Path.GetFullPath(rootDirectory);
        return Path.Combine(root, bookId.ToString("N"), $"{itemId:N}.png");
    }

    /// <summary>把裁图字节写到错题本目录（先 .tmp 再覆盖移动，避免半截文件）。返回落盘路径。</summary>
    public static string SaveCrop(Guid bookId, Guid itemId, byte[] pngBytes, string? rootDirectory = null)
    {
        var path = CropPath(bookId, itemId, rootDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, pngBytes);
        File.Move(temp, path, overwrite: true);
        return path;
    }

    /// <summary>读取已落盘的裁图字节；文件不存在时返回 null（界面显示占位，不崩）。</summary>
    public static byte[]? ReadCrop(Guid bookId, Guid itemId, string? rootDirectory = null)
    {
        var path = CropPath(bookId, itemId, rootDirectory);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }
}
