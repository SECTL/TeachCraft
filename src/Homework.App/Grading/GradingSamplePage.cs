using Homework.Core.Models;
using Homework.Core.Pages;
using SkiaSharp;

namespace Homework.App.Grading;

/// <summary>
/// 打开批改模板编辑器时带进来的样例页：预览图路径（或内存 JPEG 字节）+ 像素尺寸 + 说明标签。
/// 画布据此渲染真实页面（等比缩放），框选与覆盖层共用同一图像坐标系；
/// 没有样例页时编辑器显示空状态并允许直接「导入空白答题卡…」。
/// </summary>
public sealed record GradingSamplePage(
    string ImagePath,
    int PixelWidth,
    int PixelHeight,
    string Label,
    byte[]? JpegBytes = null)
{
    /// <summary>
    /// 从工作区挑样例页：优先老师当前选中的页（预览路径与像素尺寸直接取工作区已算好的值），
    /// 没有选中页（或该页没有任何预览）时取第一个有缩略图的页；整批都没有可用预览时返回 null。
    /// </summary>
    public static GradingSamplePage? From(
        PageItemViewModel? selectedPage,
        IReadOnlyList<PageItemViewModel> candidatePages,
        string previewImagePath,
        int previewPixelWidth,
        int previewPixelHeight)
    {
        if (selectedPage is { } page)
        {
            var path = NonEmpty(previewImagePath) ? previewImagePath : page.ThumbnailPath;
            if (NonEmpty(path))
            {
                return new GradingSamplePage(
                    path,
                    previewPixelWidth > 0 ? previewPixelWidth : page.Page.PixelWidth,
                    previewPixelHeight > 0 ? previewPixelHeight : page.Page.PixelHeight,
                    LabelOf(page));
            }
        }

        var fallback = candidatePages.FirstOrDefault(p => NonEmpty(p.ThumbnailPath));
        if (fallback is null) return null;
        return new GradingSamplePage(
            fallback.ThumbnailPath, fallback.Page.PixelWidth, fallback.Page.PixelHeight, LabelOf(fallback));
    }

    /// <summary>
    /// 按「每人应交页数」收集最多 N 张样例页：
    /// 优先取当前选中页所属学生的全部已匹配页（按页序）；否则取首个页数最齐的学生；
    /// 仍不足时用批次中前 N 张有预览的页兜底。
    /// </summary>
    public static IReadOnlyList<GradingSamplePage> FromBatch(
        PageItemViewModel? selectedPage,
        IReadOnlyList<PageItemViewModel> candidatePages,
        string previewImagePath,
        int previewPixelWidth,
        int previewPixelHeight,
        int expectedPagesPerStudent)
    {
        var expected = Math.Max(1, expectedPagesPerStudent);
        if (expected <= 1)
        {
            var single = From(selectedPage, candidatePages, previewImagePath, previewPixelWidth, previewPixelHeight);
            return single is null ? [] : [single];
        }

        var withPreview = candidatePages
            .Where(p => NonEmpty(p.ThumbnailPath) || (selectedPage is not null && p.Page.Id == selectedPage.Page.Id && NonEmpty(previewImagePath)))
            .OrderBy(p => p.Page.Index)
            .ToList();
        if (withPreview.Count == 0) return [];

        List<PageItemViewModel>? chosenGroup = null;
        if (selectedPage?.Page.StudentId is { } selectedStudentId)
        {
            chosenGroup = withPreview
                .Where(p => p.Page.StudentId == selectedStudentId)
                .OrderBy(p => p.Page.Index)
                .Take(expected)
                .ToList();
        }

        if (chosenGroup is null || chosenGroup.Count < expected)
        {
            var bestStudentGroup = withPreview
                .Where(p => p.Page.StudentId is not null)
                .GroupBy(p => p.Page.StudentId!.Value)
                .OrderByDescending(g => Math.Min(g.Count(), expected))
                .ThenBy(g => g.Min(p => p.Page.Index))
                .Select(g => g.OrderBy(p => p.Page.Index).Take(expected).ToList())
                .FirstOrDefault();

            if (bestStudentGroup is not null && bestStudentGroup.Count > (chosenGroup?.Count ?? 0))
                chosenGroup = bestStudentGroup;
        }

        if (chosenGroup is null || chosenGroup.Count == 0)
            chosenGroup = withPreview.Take(expected).ToList();

        var result = new List<GradingSamplePage>(chosenGroup.Count);
        for (var i = 0; i < chosenGroup.Count; i++)
        {
            var page = chosenGroup[i];
            var isSelected = selectedPage is not null && page.Page.Id == selectedPage.Page.Id;
            var path = isSelected && NonEmpty(previewImagePath) ? previewImagePath : page.ThumbnailPath;
            var w = isSelected && previewPixelWidth > 0 ? previewPixelWidth : page.Page.PixelWidth;
            var h = isSelected && previewPixelHeight > 0 ? previewPixelHeight : page.Page.PixelHeight;
            var label = chosenGroup.Count > 1 ? $"第 {i + 1} 页 · {LabelOf(page)}" : LabelOf(page);
            result.Add(new GradingSamplePage(path, w, h, label));
        }
        return result;
    }

    private static string LabelOf(PageItemViewModel page) => page.Page.Kind == HomeworkPageKind.PdfPage
        ? $"{page.StatusText} · {page.SourceFileName} · {page.PageNumberText}"
        : $"{page.StatusText} · {page.SourceFileName}";

    private static bool NonEmpty(string? value) => !string.IsNullOrWhiteSpace(value);
}

/// <summary>统一把样例页（文件路径或内存 JPEG 字节）解码为 <see cref="SKBitmap"/> 供 AI 自动框选使用。</summary>
internal static class SamplePageBitmapLoader
{
    public static SKBitmap? Decode(GradingSamplePage page, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (page.JpegBytes is { Length: > 0 } bytes)
            return SKBitmap.Decode(bytes);

        if (!string.IsNullOrWhiteSpace(page.ImagePath) && File.Exists(page.ImagePath))
        {
            var hwPage = Homework.Core.Grading.GradingAnswerSheetImporter.ToHomeworkPage(page.ImagePath);
            using var decoded = PageImageDecoder.DecodePage(hwPage, maxEdge, Homework.Core.Grading.GradingOptions.PdfDpi);
            return decoded.Bitmap.Copy();
        }
        return null;
    }
}
