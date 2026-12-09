using System.Globalization;
using Homework.Core.Models;
using Homework.Core.Recognition;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SkiaSharp;

namespace TeachCraft.PerfBench.Corpus;

public static class HomeworkCorpus
{
    static HomeworkCorpus()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.UseSystemFonts = true;
    }

    public static string WriteSyntheticPdf(string path, int pageCount)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        Document.Create(container =>
        {
            for (var p = 1; p <= pageCount; p++)
            {
                var pageIndex = p;
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(24);
                    page.PageColor(Colors.White);
                    page.Content().Column(col =>
                    {
                        col.Spacing(8);
                        col.Item().Text($"TeachCraft Synthetic Homework Sheet — Page {pageIndex:000}")
                            .FontSize(16).Bold();
                        col.Item().Text($"Batch ID: 2026-PERF  |  Sequence: {pageIndex:000} / {pageCount:000}")
                            .FontSize(10).FontColor(Colors.Grey.Darken2);
                        col.Item().Border(1).BorderColor(Colors.Grey.Medium).Padding(12).Column(inner =>
                        {
                            inner.Spacing(6);
                            for (var q = 1; q <= 6; q++)
                            {
                                inner.Item().Text($"Q{q}. Solve expression ({pageIndex} * {q} + 17) and explain steps clearly.")
                                    .FontSize(11);
                                inner.Item().Height(48).Border(0.75f).BorderColor(Colors.Grey.Lighten1);
                            }
                        });
                    });
                });
            }
        }).GeneratePdf(path);

        return path;
    }

    public static (IReadOnlyList<HomeworkClass> Classes, IReadOnlyList<HomeworkStudent> Students) BuildRoster(
        int classCount = 2,
        int studentsPerClass = 30)
    {
        var classes = new List<HomeworkClass>(classCount);
        var students = new List<HomeworkStudent>(classCount * studentsPerClass);
        for (var c = 1; c <= classCount; c++)
        {
            var classId = Guid.NewGuid();
            classes.Add(new HomeworkClass(classId, $"九年级{c}班"));
            for (var s = 1; s <= studentsPerClass; s++)
            {
                var number = $"2026{c:00}{s:00}";
                students.Add(new HomeworkStudent(Guid.NewGuid(), classId, number, $"学生{c:00}_{s:00}"));
            }
        }
        return (classes, students);
    }

    public static SKBitmap BuildFillInBitmap(
        int[] digits,
        NormalizedRect region,
        int width = 1600,
        int height = 2200)
    {
        var columns = digits.Length;
        var rows = FillInOptions.Rows;
        var pixel = region.Clamp().ToPixelRect(width, height);
        var insetX = (int)Math.Round(pixel.Width * FillInOptions.RegionInsetRatio);
        var insetY = (int)Math.Round(pixel.Height * FillInOptions.RegionInsetRatio);
        var inner = new SKRectI(
            pixel.Left + insetX, pixel.Top + insetY,
            pixel.Right - insetX, pixel.Bottom - insetY);
        var cellW = inner.Width / (double)columns;
        var cellH = inner.Height / (double)rows;

        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        using var line = new SKPaint { Color = SKColors.Black, StrokeWidth = 2 };
        for (var c = 0; c <= columns; c++)
        {
            var x = (float)(inner.Left + c * cellW);
            canvas.DrawLine(x, inner.Top, x, inner.Bottom, line);
        }
        for (var r = 0; r <= rows; r++)
        {
            var y = (float)(inner.Top + r * cellH);
            canvas.DrawLine(inner.Left, y, inner.Right, y, line);
        }

        using var ink = new SKPaint { Color = new SKColor(20, 20, 20), Style = SKPaintStyle.Fill };
        var sampleW = cellW * (1 - 2 * FillInOptions.CellInsetRatio);
        var sampleH = cellH * (1 - 2 * FillInOptions.CellInsetRatio);
        var sideW = Math.Sqrt(0.45) * sampleW;
        var sideH = Math.Sqrt(0.45) * sampleH;

        for (var col = 0; col < columns; col++)
        {
            var row = digits[col];
            var cx = inner.Left + (col + 0.5) * cellW;
            var cy = inner.Top + (row + 0.5) * cellH;
            canvas.DrawRect(
                (float)(cx - sideW / 2), (float)(cy - sideH / 2),
                (float)sideW, (float)sideH, ink);
        }

        return bitmap;
    }
}
