using Homework.Core.Models;

namespace Homework.App.Grading;

/// <summary>
/// 打开批改模板编辑器时带进来的样例页：预览图路径 + 像素尺寸 + 说明标签。
/// 画布据此渲染真实页面（等比缩放），框选与覆盖层共用同一图像坐标系；
/// 没有样例页时编辑器显示空状态并禁用「开始框选」。
/// </summary>
public sealed record GradingSamplePage(string ImagePath, int PixelWidth, int PixelHeight, string Label)
{
    /// <summary>
    /// 从工作区挑样例页：优先老师当前选中的页（预览路径与像素尺寸直接取工作区已算好的值），
    /// 没有选中页（或该页没有任何预览）时取第一个有缩略图的页；整批都没有可用预览时返回 null，
    /// 让编辑器显示「先在批次里选中一页作为样例」的空状态。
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

    private static string LabelOf(PageItemViewModel page) => page.Page.Kind == HomeworkPageKind.PdfPage
        ? $"{page.StatusText} · {page.SourceFileName} · {page.PageNumberText}"
        : $"{page.StatusText} · {page.SourceFileName}";

    private static bool NonEmpty(string? value) => !string.IsNullOrWhiteSpace(value);
}
