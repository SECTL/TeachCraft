using PaperCraft.Core;
using RetryBook.Core.Models;
using RetryBook.Core.Sheets;
using TeachCraft.IO;

namespace RetryBook.Core.Export;

/// <summary>
/// 重练卷导出：走成卷的 public 排版入口（<see cref="ExamPaperPdfRenderer.SavePdf"/> /
/// <see cref="ExamAnswerCardGenerator.SaveAnswerCardPdf"/>），并在 Core 层再挡一次来源保护：
/// 输出路径不得等于任何错题来源文件（图片 / PDF）。
/// </summary>
public static class RetrySheetExporter
{
    /// <summary>重练卷 PDF 的默认排版 DPI。</summary>
    public const int DefaultPdfDpi = 300;

    /// <summary>重练卷答题卡 PDF 的默认 DPI。</summary>
    public const int DefaultAnswerCardDpi = 300;

    /// <summary>导出重练卷 PDF。返回写入的完整路径。</summary>
    public static string ExportPaperPdf(RetrySheet sheet, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        GuardOutput(outputPath, sheet);

        var settings = RetrySheetBuilder.ToTypesetSettings(sheet.Settings) with { PdfDpi = DefaultPdfDpi };
        var transactionOptions = new OutputTransactionOptions
        {
            ProtectedSources = SourcesOf(sheet),
            ProtectedSourceDescription = "错题来源文件",
        };
        ExamPaperPdfRenderer.SavePdf(outputPath, sheet.Paper, settings, teacherAnswerEdition: false,
            transactionOptions: transactionOptions);
        return Path.GetFullPath(outputPath);
    }

    /// <summary>导出配套答题卡 PDF（按原卷题序）。仅作独立 PDF，不自动推送辑册批改。</summary>
    public static string ExportAnswerCardPdf(RetrySheet sheet, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        GuardOutput(outputPath, sheet);

        var settings = RetrySheetBuilder.ToTypesetSettings(sheet.Settings);
        var header = settings.Header ?? new ExamHeaderConfig(MainTitle: sheet.Settings.Title, Subtitle: sheet.Settings.Subtitle);
        var transactionOptions = new OutputTransactionOptions
        {
            ProtectedSources = SourcesOf(sheet),
            ProtectedSourceDescription = "错题来源文件",
        };
        ExamAnswerCardGenerator.SaveAnswerCardPdf(
            outputPath,
            sheet.Paper,
            header,
            style: sheet.Settings.AnswerCardStyle,
            pdfDpi: DefaultAnswerCardDpi,
            preventOrphanLastPage: true,
            zhixueConfig: null,
            transactionOptions: transactionOptions);
        return Path.GetFullPath(outputPath);
    }

    /// <summary>渲染卷面预览位图（不落盘）。</summary>
    public static IReadOnlyList<SkiaSharp.SKBitmap> RenderPreview(RetrySheet sheet, float dpi = 144f)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var settings = RetrySheetBuilder.ToTypesetSettings(sheet.Settings);
        return ExamPaperPdfRenderer.RenderPages(sheet.Paper, settings, teacherAnswerEdition: false, dpi: dpi);
    }

    /// <summary>导出文件名建议：错题重练卷_书名_yyyyMMdd。</summary>
    public static string SuggestedFileName(string bookName, string extension)
    {
        var stem = string.IsNullOrWhiteSpace(bookName) ? "错题重练卷" : $"错题重练卷_{bookName.Trim()}";
        foreach (var invalid in Path.GetInvalidFileNameChars())
            stem = stem.Replace(invalid, '-');
        stem = stem.Trim().TrimEnd('.');
        if (stem.Length == 0) stem = "错题重练卷";
        return stem + extension;
    }

    private static IReadOnlyCollection<string> SourcesOf(RetrySheet sheet) =>
        sheet.Items
            .Select(item => item.SourcePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static void GuardOutput(string outputPath, RetrySheet sheet)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new RetryBookException("导出路径为空，无法写出重练卷。");
        OutputPathGuard.EnsureNotOverwritingSources(
            outputPath,
            SourcesOf(sheet),
            OutputTargetKind.File,
            OutputDirectoryMode.Merge,
            "错题来源文件");
    }
}
