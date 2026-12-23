using Homework.Core.Grading;
using SkiaSharp;

namespace Homework.Core.Reporting;

/// <summary>
/// 安全的空白原卷题目裁图辅助：
/// 仅在存在本地保存的空白原卷 / 空白模板页时，按 <see cref="ReportQuestionCropSpec"/> 裁取无手写笔迹的题目图；
/// 绝不回退裁取学生已作答扫描页。
/// </summary>
public sealed class HomeworkReportQuestionCropper : IDisposable
{
    private readonly IReadOnlyList<string> _referencePaths;
    private readonly Dictionary<int, SKBitmap?> _decodedPages = [];
    private readonly Dictionary<string, SKBitmap?> _croppedCache = new(StringComparer.Ordinal);

    public HomeworkReportQuestionCropper(IReadOnlyList<string>? referencePaths)
    {
        _referencePaths = referencePaths?
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .ToArray()
            ?? [];
    }

    public bool HasAnyReferencePage => _referencePaths.Count > 0;

    /// <summary>按题目规格裁取空白原卷题图（缓存实例由本对象统一释放）。</summary>
    public SKBitmap? GetOrCrop(string questionId, ReportQuestionCropSpec? spec, int maxEdge = 1200)
    {
        if (spec is null || !spec.Rect.IsUsable || _referencePaths.Count == 0)
            return null;

        var cacheKey = $"{questionId}|{spec.ReferencePageNumber}|{maxEdge}";
        if (_croppedCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var pageIndex = spec.ReferencePageNumber - 1;
        if (pageIndex < 0 || pageIndex >= _referencePaths.Count)
        {
            _croppedCache[cacheKey] = null;
            return null;
        }

        if (!_decodedPages.TryGetValue(pageIndex, out var pageBmp))
        {
            try
            {
                using var stream = File.OpenRead(_referencePaths[pageIndex]);
                pageBmp = SKBitmap.Decode(stream);
            }
            catch
            {
                pageBmp = null;
            }
            _decodedPages[pageIndex] = pageBmp;
        }

        if (pageBmp is null || pageBmp.Width < 16 || pageBmp.Height < 16)
        {
            _croppedCache[cacheKey] = null;
            return null;
        }

        try
        {
            var cropped = GradingRegionCropper.Crop(pageBmp, spec.Rect, marginRatio: 0.008d, maxEdge: maxEdge);
            _croppedCache[cacheKey] = cropped;
            return cropped;
        }
        catch
        {
            _croppedCache[cacheKey] = null;
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var bmp in _croppedCache.Values)
            bmp?.Dispose();
        _croppedCache.Clear();

        foreach (var bmp in _decodedPages.Values)
            bmp?.Dispose();
        _decodedPages.Clear();
    }
}
