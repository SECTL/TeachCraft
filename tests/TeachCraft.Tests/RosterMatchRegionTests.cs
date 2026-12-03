using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// AI 匹配的裁切区域由老师手动框选并保存在批次上（MatchRegion），Core 不写死任何位置。
/// 任意矩形喂给 GradingRegionCropper.Crop 必须得到该区域的像素，而不是固定顶部条。
/// 全部使用合成位图与临时文件。
/// </summary>
public sealed class RosterMatchRegionTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
            if (File.Exists(file)) File.Delete(file);
    }

    private string NewSource()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            100, 200, out var page, out var error), error);
        return page!;
    }

    // ----------------------------- 批次上的手动区域 -----------------------------

    [Fact]
    public void SetMatchRegion_ClampsValuesIntoUnitSquare()
    {
        var batch = HomeworkBatch.Create("作业");

        batch.SetMatchRegion(new NormalizedRect(1.2, -0.5, 0.35, 0.1));

        var region = batch.MatchRegion;
        Assert.NotNull(region);
        Assert.Equal(1.0, region!.X);
        Assert.Equal(0.0, region.Y);
        Assert.Equal(0.35, region.Width);
        Assert.Equal(0.1, region.Height);
    }

    [Fact]
    public void SetMatchRegion_NullClearsRegion()
    {
        var batch = HomeworkBatch.Create("作业");
        batch.SetMatchRegion(new NormalizedRect(0.6, 0.02, 0.35, 0.1));

        batch.SetMatchRegion(null);

        Assert.Null(batch.MatchRegion);
    }

    [Fact]
    public void SetMatchRegion_AbandonedBatch_Throws()
    {
        var batch = HomeworkBatch.Create("作业");
        batch.Abandon();

        Assert.Throws<HomeworkException>(
            () => batch.SetMatchRegion(new NormalizedRect(0.1, 0.1, 0.3, 0.2)));
    }

    [Fact]
    public void Snapshot_DoesNotIncludeMatchRegion()
    {
        var batch = HomeworkBatch.Create("作业");
        Add(batch, NewSource());
        var before = batch.Capture();

        batch.SetMatchRegion(new NormalizedRect(0.6, 0.02, 0.35, 0.1));

        Assert.Equal(before, batch.Capture());
    }

    // ----------------------------- 任意矩形裁切，不是固定顶条 -----------------------------

    [Fact]
    public void Crop_ManualTopRightRegion_YieldsRegionPixelsNotTopStrip()
    {
        using var page = new SKBitmap(1000, 1000);
        using (var canvas = new SKCanvas(page))
        {
            canvas.Clear(SKColors.White);
            using var strip = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(0, 0, 1000, 300, strip);
            using var region = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(600, 20, 350, 100, region);
        }

        using var crop = GradingRegionCropper.Crop(
            page,
            new NormalizedRect(0.6, 0.02, 0.35, 0.1),
            RosterMatchOptions.MarginRatio,
            RosterMatchOptions.MaxEdge);

        // (0.6,0.02,0.35,0.1) 外扩 0.006 → 像素 (594,14) 362×112；若硬编码顶部条会是 ~1000 宽。
        Assert.Equal(362, crop.Width);
        Assert.Equal(112, crop.Height);

        var center = crop.GetPixel(crop.Width / 2, crop.Height / 2);
        Assert.Equal(255, center.Red);
        Assert.Equal(0, center.Green);
        Assert.Equal(0, center.Blue);
    }

    // ----------------------------- 版面常量 -----------------------------

    [Fact]
    public void RosterMatchOptions_Constants()
    {
        Assert.Equal(1600, RosterMatchOptions.MaxEdge);
        Assert.Equal(0.006, RosterMatchOptions.MarginRatio);
        Assert.Equal(GradingOptions.PdfDpi, RosterMatchOptions.PdfDpi);
    }
}
