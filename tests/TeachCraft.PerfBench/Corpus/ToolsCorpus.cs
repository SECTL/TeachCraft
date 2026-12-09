using System.Globalization;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using SkiaSharp;
using TeachCraft.Core.Tools;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace TeachCraft.PerfBench.Corpus;

public static class ToolsCorpus
{
    public static string WriteCertificateTemplatePng(string path, int width = 1600, int height = 1131)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(250, 246, 236));
        using var border = new SKPaint
        {
            Color = new SKColor(184, 134, 48),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 18,
        };
        canvas.DrawRect(36, 36, width - 72, height - 72, border);
        using var accent = new SKPaint
        {
            Color = new SKColor(198, 97, 63),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 4,
        };
        canvas.DrawRect(64, 64, width - 128, height - 128, accent);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        return path;
    }

    public static (string RosterPath, IReadOnlyList<CertificateRecord> Records) WriteCertificateRoster(string path, int count = 150)
    {
        string[] awards = ["一等奖", "二等奖", "三等奖", "优秀进步奖"];
        var records = new List<CertificateRecord>(count);
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("获奖名单");
        ws.Cell(1, 1).Value = "姓名";
        ws.Cell(1, 2).Value = "奖项";
        for (var i = 0; i < count; i++)
        {
            var name = $"学生{i + 1:000}";
            var award = awards[i % awards.Length];
            records.Add(new CertificateRecord(name, award));
            ws.Cell(i + 2, 1).Value = name;
            ws.Cell(i + 2, 2).Value = award;
        }
        wb.SaveAs(path);
        return (path, records);
    }

    public static string WriteLandscapePhotoPng(string path, int width = 2400, int height = 1800)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(width, height),
            [new SKColor(42, 74, 118), new SKColor(218, 226, 236), new SKColor(244, 210, 170)],
            SKShaderTileMode.Clamp);
        using var bg = new SKPaint { Shader = shader };
        canvas.DrawRect(0, 0, width, height, bg);

        using var shape = new SKPaint { Color = new SKColor(198, 97, 63, 180), IsAntialias = true };
        for (var i = 0; i < 8; i++)
            canvas.DrawCircle(250 + i * 260, 450 + (i % 3) * 320, 140, shape);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        return path;
    }

    public static string WriteSimpleDocx(string path)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new W.Body(
            new W.Paragraph(new W.Run(new W.Text("TeachCraft WordToPdf Smoke Document"))),
            new W.Paragraph(new W.Run(new W.Text("Line 2: 教学通知测试段落，验证文本与版式输出。"))));
        main.Document = new W.Document(body);
        main.Document.Save();
        return path;
    }

    public static (string ExpectedPath, string SubmittedPath) WriteRosterPair(string dir)
    {
        var expected = Path.Combine(dir, "expected.txt");
        var submitted = Path.Combine(dir, "submitted.txt");
        var lines = Enumerable.Range(1, 50).Select(i => $"学生{i:000}").ToArray();
        File.WriteAllLines(expected, lines);
        File.WriteAllLines(submitted, lines.Take(47).Append("学生001").Append("校外人员A"));
        return (expected, submitted);
    }
}
