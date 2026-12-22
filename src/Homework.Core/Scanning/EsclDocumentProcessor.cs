using System.Globalization;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace Homework.Core.Scanning;

/// <summary>单页从 eSCL 扫描仪取回并完成旋转后的内容。</summary>
public sealed record EsclCapturedPage(
    byte[] Data,
    string Extension,
    int Width,
    int Height,
    string MediaType);

/// <summary>跨平台的 eSCL 图像旋转与 PDF 合成（SkiaSharp + PdfSharp，无 GDI+ 依赖）。</summary>
public static class EsclDocumentProcessor
{
    public static (string Extension, string MediaType) DetectFormat(
        byte[] data,
        string? contentType,
        EsclDocumentFormat requestedFormat)
    {
        if (data.Length >= 4)
        {
            if (data[0] == (byte)'%' && data[1] == (byte)'P' && data[2] == (byte)'D' && data[3] == (byte)'F')
                return (".pdf", "application/pdf");
            if (data[0] == 0xFF && data[1] == 0xD8)
                return (".jpg", "image/jpeg");
            if (data.Length >= 8
                && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                return (".png", "image/png");
            if (data[0] == (byte)'B' && data[1] == (byte)'M')
                return (".bmp", "image/bmp");
        }

        var mime = (contentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();
        return mime switch
        {
            "application/pdf" => (".pdf", "application/pdf"),
            "image/png" => (".png", "image/png"),
            "image/bmp" => (".bmp", "image/bmp"),
            "image/jpeg" or "image/jpg" => (".jpg", "image/jpeg"),
            _ => requestedFormat switch
            {
                EsclDocumentFormat.Pdf => (".pdf", "application/pdf"),
                EsclDocumentFormat.Png => (".png", "image/png"),
                _ => (".jpg", "image/jpeg"),
            },
        };
    }

    public static EsclCapturedPage ProcessPage(
        byte[] rawData,
        string? contentType,
        EsclDocumentFormat requestedFormat,
        EsclRotateMode rotateMode,
        int jpegQuality)
    {
        var (extension, mediaType) = DetectFormat(rawData, contentType, requestedFormat);
        if (extension == ".pdf")
            return new EsclCapturedPage(rawData, ".pdf", 0, 0, mediaType);

        if (rotateMode == EsclRotateMode.None)
        {
            var (w, h) = ReadImageSize(rawData);
            return new EsclCapturedPage(rawData, extension, w, h, mediaType);
        }

        var quality = Math.Clamp(jpegQuality, 40, 100);
        using var source = SKBitmap.Decode(rawData)
            ?? throw new HomeworkException("无法解码扫描仪返回的图像数据。");

        var swap = rotateMode is EsclRotateMode.CounterClockwise90 or EsclRotateMode.Clockwise90;
        var outWidth = swap ? source.Height : source.Width;
        var outHeight = swap ? source.Width : source.Height;

        var info = new SKImageInfo(outWidth, outHeight, source.ColorType, source.AlphaType);
        using var target = new SKBitmap(info);
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(SKColors.White);
            switch (rotateMode)
            {
                case EsclRotateMode.Clockwise90:
                    canvas.Translate(outWidth, 0);
                    canvas.RotateDegrees(90);
                    break;
                case EsclRotateMode.CounterClockwise90:
                    canvas.Translate(0, outHeight);
                    canvas.RotateDegrees(-90);
                    break;
                case EsclRotateMode.Rotate180:
                    canvas.Translate(outWidth, outHeight);
                    canvas.RotateDegrees(180);
                    break;
            }

            canvas.DrawBitmap(source, 0, 0);
            canvas.Flush();
        }

        using var image = SKImage.FromBitmap(target);
        var encodeFormat = extension switch
        {
            ".png" or ".bmp" => SKEncodedImageFormat.Png,
            _ => SKEncodedImageFormat.Jpeg,
        };
        var outExtension = encodeFormat == SKEncodedImageFormat.Png ? ".png" : ".jpg";
        var outMime = encodeFormat == SKEncodedImageFormat.Png ? "image/png" : "image/jpeg";
        using var encoded = image.Encode(encodeFormat, encodeFormat == SKEncodedImageFormat.Png ? 100 : quality)
            ?? throw new HomeworkException("旋转后重新编码扫描图像失败。");

        return new EsclCapturedPage(encoded.ToArray(), outExtension, outWidth, outHeight, outMime);
    }

    public static IReadOnlyList<string> SavePages(
        IReadOnlyList<EsclCapturedPage> pages,
        EsclScanProfile profile,
        string workingDirectory,
        Action<string>? log = null)
    {
        if (pages.Count == 0)
            throw new HomeworkException("没有可保存的扫描页。");

        Directory.CreateDirectory(workingDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

        if (profile.OutputMode == EsclOutputMode.MergedPdf)
        {
            var pdfPath = UniquePath(Path.Combine(workingDirectory, $"eSCL扫描_{stamp}.pdf"));
            if (pages.Count == 1 && pages[0].Extension == ".pdf")
            {
                WriteFileAtomic(pdfPath, pages[0].Data);
                return [pdfPath];
            }

            log?.Invoke($"正在生成 PDF（共 {pages.Count} 页）…");
            BuildMergedPdf(pages, profile.ResolutionDpi, pdfPath);
            return [pdfPath];
        }

        var savedPaths = new List<string>(pages.Count);
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var fileName = $"page_{i + 1:D3}{page.Extension}";
            var filePath = UniquePath(Path.Combine(workingDirectory, fileName));
            WriteFileAtomic(filePath, page.Data);
            savedPaths.Add(filePath);
        }

        return savedPaths;
    }

    public static void BuildMergedPdf(IReadOnlyList<EsclCapturedPage> pages, int dpi, string outputPath)
    {
        if (pages.Count == 0)
            throw new HomeworkException("没有可写入 PDF 的扫描页。");

        var safeDpi = Math.Clamp(dpi, 75, 1200);
        using var document = new PdfDocument();
        // PdfSharp 可能推迟到 Save 时才读取流，所有中间流和源 PDF 必须保留到 Save 结束。
        var keepAlive = new List<IDisposable>();

        try
        {
            foreach (var page in pages)
            {
                if (page.Extension == ".pdf")
                {
                    var pdfStream = new MemoryStream(page.Data, writable: false);
                    keepAlive.Add(pdfStream);
                    var sourceDoc = PdfReader.Open(pdfStream, PdfDocumentOpenMode.Import);
                    keepAlive.Add(sourceDoc);
                    for (var i = 0; i < sourceDoc.PageCount; i++)
                        document.AddPage(sourceDoc.Pages[i]);
                    continue;
                }

                var widthPx = page.Width;
                var heightPx = page.Height;
                if (widthPx <= 0 || heightPx <= 0)
                    (widthPx, heightPx) = ReadImageSize(page.Data);
                if (widthPx <= 0 || heightPx <= 0)
                    throw new HomeworkException("无法读取扫描图像尺寸，无法生成 PDF。");

                var widthPt = widthPx * 72.0 / safeDpi;
                var heightPt = heightPx * 72.0 / safeDpi;

                var pdfPage = document.AddPage();
                // 先定方向再定尺寸，确保最终页面尺寸精确等于预期物理尺寸。
                pdfPage.Orientation = widthPt > heightPt ? PageOrientation.Landscape : PageOrientation.Portrait;
                pdfPage.Width = XUnit.FromPoint(widthPt);
                pdfPage.Height = XUnit.FromPoint(heightPt);

                var stream = new MemoryStream(page.Data, writable: false);
                keepAlive.Add(stream);
                var image = XImage.FromStream(stream);
                keepAlive.Add(image);

                using var graphics = XGraphics.FromPdfPage(pdfPage);
                graphics.DrawImage(image, 0, 0, pdfPage.Width.Point, pdfPage.Height.Point);
            }

            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var temporary = outputPath + ".tmp";
            document.Save(temporary);
            File.Move(temporary, outputPath, overwrite: true);
        }
        finally
        {
            foreach (var item in keepAlive)
                item.Dispose();
        }
    }

    public static (int Width, int Height) ReadImageSize(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var codec = SKCodec.Create(stream);
            return codec is null ? (0, 0) : (codec.Info.Width, codec.Info.Height);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static string UniquePath(string path)
    {
        if (!File.Exists(path))
            return path;

        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 2; i < 10000; i++)
        {
            var candidate = Path.Combine(directory, $"{stem}_{i}{extension}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return path;
    }

    private static void WriteFileAtomic(string path, byte[] data)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.Move(temporary, path, overwrite: true);
    }
}
