using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace TeachCraft.PerfBench;

public static class VerifyHelpers
{
    public static (int Width, int Height) VerifyPngBytes(byte[] bytes, string context)
    {
        BenchAssert.True(bytes is { Length: > 8 }, $"{context}: PNG bytes empty");
        using var ms = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(ms);
        BenchAssert.True(codec is not null, $"{context}: SKCodec failed to decode");
        BenchAssert.Equal(SKEncodedImageFormat.Png, codec!.EncodedFormat, $"{context}: expected PNG");
        BenchAssert.True(codec.Info.Width > 0 && codec.Info.Height > 0, $"{context}: invalid PNG dimensions");
        return (codec.Info.Width, codec.Info.Height);
    }

    public static (int Width, int Height, long FileBytes) VerifyPngFile(string path, string context)
    {
        BenchAssert.True(File.Exists(path), $"{context}: missing PNG file {path}");
        var info = new FileInfo(path);
        BenchAssert.True(info.Length > 0, $"{context}: empty PNG file {path}");
        using var fs = File.OpenRead(path);
        using var codec = SKCodec.Create(fs);
        BenchAssert.True(codec is not null, $"{context}: SKCodec failed on {path}");
        BenchAssert.Equal(SKEncodedImageFormat.Png, codec!.EncodedFormat, $"{context}: expected PNG at {path}");
        BenchAssert.True(codec.Info.Width > 0 && codec.Info.Height > 0, $"{context}: invalid PNG dimensions at {path}");
        return (codec.Info.Width, codec.Info.Height, info.Length);
    }

    public static int VerifyPdfFile(string path, int? expectedPages, string context)
    {
        BenchAssert.True(File.Exists(path), $"{context}: missing PDF {path}");
        var fi = new FileInfo(path);
        BenchAssert.True(fi.Length > 8, $"{context}: empty PDF {path}");
        using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
        BenchAssert.True(doc.PageCount > 0, $"{context}: PDF has 0 pages");
        if (expectedPages.HasValue)
            BenchAssert.Equal(expectedPages.Value, doc.PageCount, $"{context}: PDF PageCount");
        BenchAssert.True(doc.Pages[0].Width.Point > 0 && doc.Pages[0].Height.Point > 0, $"{context}: invalid PDF page dimensions");
        return doc.PageCount;
    }

    public static (int SheetCount, List<string> SheetNames) VerifyXlsxFile(
        string path,
        int? expectedSheetCount,
        string context)
    {
        BenchAssert.True(File.Exists(path), $"{context}: missing xlsx {path}");
        using var wb = new XLWorkbook(path);
        var names = wb.Worksheets.Select(ws => ws.Name).ToList();
        if (expectedSheetCount.HasValue)
            BenchAssert.Equal(expectedSheetCount.Value, names.Count, $"{context}: sheet count");
        BenchAssert.True(names.Count > 0, $"{context}: workbook has 0 sheets");
        foreach (var ws in wb.Worksheets)
        {
            BenchAssert.True(ws.RowsUsed().Any(), $"{context}: sheet '{ws.Name}' has no used rows");
        }
        return (names.Count, names);
    }

    public static (int ImagePartCount, int ParagraphCount) VerifyDocxFile(string path, string context)
    {
        BenchAssert.True(File.Exists(path), $"{context}: missing docx {path}");
        using var doc = WordprocessingDocument.Open(path, false);
        var main = doc.MainDocumentPart;
        BenchAssert.True(main?.Document?.Body is not null, $"{context}: docx body is null");
        var imgCount = main!.ImageParts.Count();
        var paraCount = main.Document!.Body!.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().Count();
        return (imgCount, paraCount);
    }
}
