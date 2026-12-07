using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 透明批改层导出（第 6 种模式）：每页一张只含批改标记的透明 PNG，像素尺寸与批改版
/// 逐像素一致；空白处 alpha 必须为 0，全图不得出现标记包围盒之外的非透明像素；
/// 无批改结果的页不产出条目 / 文件，只在 Warnings 报数。全部使用合成页与临时目录。
/// </summary>
public sealed class HomeworkMarksOverlayTests : IDisposable
{
    private readonly string _root;

    public HomeworkMarksOverlayTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hw-marks-overlay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    private string OutputDir => Path.Combine(_root, "out");
    private string SourceDir => Path.Combine(_root, "src");

    private sealed class RealProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }

    private static (HomeworkBatch Batch, HomeworkStudent Student) BatchWithOneStudent()
    {
        var batch = HomeworkBatch.Create("透明批改层");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [student]);
        return (batch, student);
    }

    private static HomeworkPage Add(
        HomeworkBatch batch, string path, HomeworkPageKind kind = HomeworkPageKind.Image, int page = 1)
    {
        Assert.True(batch.TryAddPage(path, kind, page, "h" + Guid.NewGuid().ToString("N"), 120, 80,
            out var added, out var error), error);
        return added!;
    }

    private string MakePng(string name, int width, int height, SKColor color)
    {
        Directory.CreateDirectory(SourceDir);
        var path = Path.Combine(SourceDir, name);
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
        return path;
    }

    private string MakePdf(string name)
    {
        Directory.CreateDirectory(SourceDir);
        var path = Path.Combine(SourceDir, name);
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Size = PageSize.A4;
        using (var graphics = XGraphics.FromPdfPage(page))
            graphics.DrawRectangle(XBrushes.LightGray, 40, 40, 160, 80);
        doc.Save(path);
        return path;
    }

    private static GradingResult Result(
        NormalizedRect rect,
        GradingVerdict verdict = GradingVerdict.Correct,
        bool showScore = false,
        double score = 5d,
        bool unstable = false,
        bool needsManualReview = false) =>
        new(verdict, "42", "42", "42", 0.99d, null, "ai", DateTimeOffset.UtcNow,
            rect, score, Unstable: unstable, NeedsManualReview: needsManualReview,
            ShowScore: showScore);

    private static void SetGrading(HomeworkBatch batch, HomeworkPage page, params (string Id, GradingResult Result)[] results) =>
        batch.SetGrading(page.Id,
            results.ToDictionary(pair => pair.Id, pair => pair.Result, StringComparer.Ordinal));

    private static (int X, int Y, int Radius) MarkCenter(NormalizedRect rect, int width, int height, NormalizedRect? answerRect = null)
    {
        var box = rect.ToPixelRect(width, height);
        SKRectI? ans = answerRect is { IsUsable: true } a ? a.ToPixelRect(width, height) : null;
        return GradingMarkRenderer.ResolveAnchor(box, ans, width, height);
    }

    /// <summary>
    /// 标记的保守包围盒：覆盖新笔锋主笔画（~1.3r）、外围微光晕、分数胶囊与复核胶囊标签。
    /// 只用于断言「盒外没有任何非透明像素」，宁可放宽也不误伤。
    /// </summary>
    private static SKRectI MarkBounds(
        NormalizedRect rect, int width, int height, bool showScore, bool hasLabel, NormalizedRect? answerRect = null)
    {
        var (cx, cy, radius) = MarkCenter(rect, width, height, answerRect);
        var pad = (int)Math.Ceiling(radius * 1.45d) + 12;
        var left = cx - pad;
        var top = cy - pad;
        var right = cx + pad;
        var bottom = cy + pad;
        if (showScore)
        {
            right += 64;
            bottom += 44;
        }
        if (hasLabel)
        {
            left = 0;
            right = width;
            top = Math.Min(top, cy - radius - 26);
            bottom = Math.Max(bottom, cy + radius + 26);
        }

        return new SKRectI(
            Math.Max(0, left), Math.Max(0, top),
            Math.Min(width, right), Math.Min(height, bottom));
    }

    private static bool HasOpaqueColorNear(SKBitmap bitmap, int cx, int cy, int span, SKColor color)
    {
        var x0 = Math.Max(0, cx - span);
        var y0 = Math.Max(0, cy - span);
        var x1 = Math.Min(bitmap.Width - 1, cx + span);
        var y1 = Math.Min(bitmap.Height - 1, cy + span);
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
        {
            var p = bitmap.GetPixel(x, y);
            if (p.Alpha == 255 && p == color)
                return true;
        }
        return false;
    }

    private static bool Inside(SKRectI bounds, int x, int y) =>
        x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom;

    private static int CountOpaque(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
            if (bitmap.GetPixel(x, y).Alpha != 0) count++;
        return count;
    }

    // ----------------------------- 枚举契约 -----------------------------

    [Fact]
    public void NewEnumMembers_AreAppendedAfterExistingValues()
    {
        Assert.Equal(0, (int)HomeworkExportMode.RenameArchive);
        Assert.Equal(1, (int)HomeworkExportMode.MergePdf);
        Assert.Equal(2, (int)HomeworkExportMode.ArchiveWithIndex);
        Assert.Equal(3, (int)HomeworkExportMode.CopyToFolders);
        Assert.Equal(4, (int)HomeworkExportMode.GradedArchive);
        Assert.Equal(5, (int)HomeworkExportMode.MarksOnly);

        Assert.Equal(0, (int)HomeworkExportEntryKind.ImageCopy);
        Assert.Equal(1, (int)HomeworkExportEntryKind.PdfPageExtract);
        Assert.Equal(2, (int)HomeworkExportEntryKind.MergedPdf);
        Assert.Equal(3, (int)HomeworkExportEntryKind.FolderCopy);
        Assert.Equal(4, (int)HomeworkExportEntryKind.GradedPage);
        Assert.Equal(5, (int)HomeworkExportEntryKind.MarksOverlay);
    }

    // ----------------------------- 规划器 -----------------------------

    [Fact]
    public void MarksOnly_PlansOneEntryPerGradedPage_AndSkipsUngradedPageWithWarning()
    {
        var (batch, student) = BatchWithOneStudent();
        var graded = Add(batch, MakePng("a.png", 120, 80, SKColors.White));
        var ungraded = Add(batch, MakePng("b.png", 120, 80, SKColors.White));
        batch.Match(graded.Id, student.Id);
        batch.Match(ungraded.Id, student.Id);
        SetGrading(batch, graded, ("1", Result(new NormalizedRect(0.1d, 0.2d, 0.3d, 0.3d))));

        var options = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());

        Assert.Empty(plan.Conflicts);
        var entry = Assert.Single(plan.Entries);
        Assert.Equal(HomeworkExportEntryKind.MarksOverlay, entry.Kind);
        Assert.Equal(graded.Id, entry.PageId);
        Assert.Equal(student.Id, entry.StudentId);
        Assert.Equal(Path.Combine(OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第1页_批改层.png"),
            entry.TargetPath);
        Assert.Equal("有 1 页没有批改结果，未生成批改层。", Assert.Single(plan.Warnings));
        Assert.Equal(1, plan.PageCount);
    }

    // ----------------------------- 透明底与标记像素 -----------------------------

    [Fact]
    public void MarksOnly_ImagePage_WritesTransparentOverlayAndSameSizeAsGradedPage()
    {
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, MakePng("a.png", 120, 80, new SKColor(200, 60, 60)));
        batch.Match(page.Id, student.Id);
        var rect = new NormalizedRect(0.1d, 0.2d, 0.3d, 0.3d);
        SetGrading(batch, page, ("1", Result(rect)));

        var options = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Empty(plan.Conflicts);
        var result = HomeworkExporter.Execute(batch, options, plan);
        Assert.Equal(1, result.FilesWritten);

        var overlayPath = Assert.Single(plan.Entries).TargetPath;
        Assert.True(File.Exists(overlayPath));

        using var overlay = SKBitmap.Decode(overlayPath);
        Assert.NotNull(overlay);

        // 页面是 120×80 的不透明红色底图；透明底必须与原页逐像素同尺寸，且空白处完全透明。
        Assert.Equal(120, overlay!.Width);
        Assert.Equal(80, overlay.Height);
        Assert.Equal(0, overlay.GetPixel(0, 0).Alpha);
        Assert.Equal(0, overlay.GetPixel(119, 79).Alpha);

        // 在锚点附近存在 255 不透明度的判定绿色笔锋；四角外不画丑陋实心圆底。
        var (cx, cy, radius) = MarkCenter(rect, overlay.Width, overlay.Height);
        Assert.True(HasOpaqueColorNear(overlay, cx, cy, radius + 6, GradingMarkRenderer.CorrectColor));

        // 同一页跑一遍 todo 18 的批改版，覆盖层尺寸必须与它逐像素相等。
        var gradedOptions = new HomeworkExportOptions(OutputDir, HomeworkExportMode.GradedArchive);
        var gradedPlan = HomeworkExportPlanner.Build(batch, gradedOptions, new RealProbe());
        HomeworkExporter.Execute(batch, gradedOptions, gradedPlan);
        using var graded = SKBitmap.Decode(Assert.Single(gradedPlan.Entries).TargetPath);
        Assert.NotNull(graded);
        Assert.Equal(graded!.Width, overlay.Width);
        Assert.Equal(graded.Height, overlay.Height);
    }

    [Fact]
    public void MarksOnly_PdfPage_MatchesGradedPagePixelDimensions()
    {
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, MakePdf("two.pdf"), HomeworkPageKind.PdfPage, 1);
        batch.Match(page.Id, student.Id);
        var rect = new NormalizedRect(0.1d, 0.1d, 0.2d, 0.2d);
        SetGrading(batch, page, ("1", Result(rect)));

        var overlayOptions = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var overlayPlan = HomeworkExportPlanner.Build(batch, overlayOptions, new RealProbe());
        Assert.Empty(overlayPlan.Conflicts);
        HomeworkExporter.Execute(batch, overlayOptions, overlayPlan);

        var gradedOptions = new HomeworkExportOptions(OutputDir, HomeworkExportMode.GradedArchive);
        var gradedPlan = HomeworkExportPlanner.Build(batch, gradedOptions, new RealProbe());
        HomeworkExporter.Execute(batch, gradedOptions, gradedPlan);

        using var overlay = SKBitmap.Decode(Assert.Single(overlayPlan.Entries).TargetPath);
        using var graded = SKBitmap.Decode(Assert.Single(gradedPlan.Entries).TargetPath);
        Assert.NotNull(overlay);
        Assert.NotNull(graded);

        // A4 在 GradingOptions.PdfDpi=200 下约 1654×2339；两者必须来自同一次解码调用。
        Assert.True(graded!.Width > 1000);
        Assert.True(graded.Height > graded.Width);
        Assert.Equal(graded.Width, overlay!.Width);
        Assert.Equal(graded.Height, overlay.Height);

        // 批改版整页不透明，覆盖层空白处必须透明——证明没有把页面画进覆盖层。
        Assert.Equal((byte)255, graded.GetPixel(0, 0).Alpha);
        Assert.Equal(0, overlay.GetPixel(0, 0).Alpha);
    }

    // ----------------------------- 全图 alpha 扫描 -----------------------------

    [Fact]
    public void MarksOnly_FullImageScan_HasNoOpaquePixelsOutsideMarkBounds()
    {
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, MakePng("scan.png", 800, 600, SKColors.White));
        batch.Match(page.Id, student.Id);
        var firstRect = new NormalizedRect(0.1d, 0.1d, 0.1d, 0.1d);
        var secondRect = new NormalizedRect(0.6d, 0.6d, 0.1d, 0.1d);
        SetGrading(batch, page,
            ("1", Result(firstRect, GradingVerdict.Correct, showScore: false)),
            ("2", Result(secondRect, GradingVerdict.Incorrect, showScore: true)));

        var options = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Empty(plan.Conflicts);
        HomeworkExporter.Execute(batch, options, plan);

        using var overlay = SKBitmap.Decode(Assert.Single(plan.Entries).TargetPath);
        Assert.NotNull(overlay);

        var bounds = new[]
        {
            MarkBounds(firstRect, overlay!.Width, overlay.Height, showScore: false, hasLabel: false),
            MarkBounds(secondRect, overlay.Width, overlay.Height, showScore: true, hasLabel: false),
        };

        var pixels = overlay.Pixels;
        var opaque = 0;
        var outsideCount = 0;
        var firstOutside = default(SKPointI);
        for (var y = 0; y < overlay.Height; y++)
        for (var x = 0; x < overlay.Width; x++)
        {
            if (pixels[y * overlay.Width + x].Alpha == 0) continue;
            opaque++;
            if (bounds.Any(b => Inside(b, x, y))) continue;
            if (outsideCount == 0) firstOutside = new SKPointI(x, y);
            outsideCount++;
        }

        Assert.True(opaque > 0, "覆盖层上没有任何标记像素。");
        Assert.True(outsideCount == 0,
            $"标记包围盒外出现 {outsideCount} 个非透明像素，首个位于 ({firstOutside.X},{firstOutside.Y})。");
    }

    // ----------------------------- 复核 / 不稳定颜色 -----------------------------

    [Fact]
    public void MarksOnly_NeedsManualReview_IsOrangeAndUnstable_IsGrayAtCenter()
    {
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, MakePng("colors.png", 800, 600, SKColors.White));
        batch.Match(page.Id, student.Id);
        var manualRect = new NormalizedRect(0.1d, 0.1d, 0.1d, 0.1d);
        var unstableRect = new NormalizedRect(0.6d, 0.6d, 0.1d, 0.1d);
        SetGrading(batch, page,
            ("1", Result(manualRect, GradingVerdict.Correct, needsManualReview: true)),
            ("2", Result(unstableRect, GradingVerdict.Incorrect, unstable: true)));

        var options = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Empty(plan.Conflicts);
        HomeworkExporter.Execute(batch, options, plan);

        using var overlay = SKBitmap.Decode(Assert.Single(plan.Entries).TargetPath);
        Assert.NotNull(overlay);

        var (manualX, manualY, _) = MarkCenter(manualRect, overlay!.Width, overlay.Height);
        var manual = overlay.GetPixel(manualX, manualY);
        Assert.Equal((byte)255, manual.Alpha);
        Assert.Equal(GradingMarkRenderer.ManualReviewColor, manual);

        var (unstableX, unstableY, _) = MarkCenter(unstableRect, overlay.Width, overlay.Height);
        var unstable = overlay.GetPixel(unstableX, unstableY);
        Assert.Equal((byte)255, unstable.Alpha);
        Assert.Equal(GradingMarkRenderer.ReviewColor, unstable);

        // 两色必须真的不同，防止「都印成看起来确定的勾」。
        Assert.NotEqual(manual, unstable);
    }

    // ----------------------------- 无批改页与分数开关 -----------------------------

    [Fact]
    public void MarksOnly_UngradedPage_WritesNoFileAndWarnsOnce()
    {
        var (batch, student) = BatchWithOneStudent();
        var graded = Add(batch, MakePng("a.png", 120, 80, SKColors.White));
        var ungraded = Add(batch, MakePng("b.png", 120, 80, SKColors.White));
        batch.Match(graded.Id, student.Id);
        batch.Match(ungraded.Id, student.Id);
        SetGrading(batch, graded, ("1", Result(new NormalizedRect(0.1d, 0.2d, 0.3d, 0.3d))));

        var options = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Single(plan.Entries);
        Assert.Equal("有 1 页没有批改结果，未生成批改层。", Assert.Single(plan.Warnings));

        var result = HomeworkExporter.Execute(batch, options, plan);
        Assert.Equal(1, result.FilesWritten);

        var gradedTarget = Path.Combine(OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第1页_批改层.png");
        var ungradedTarget = Path.Combine(OutputDir, "八年级1班", "八年级1班_01_苏晚晴_第2页_批改层.png");
        Assert.True(File.Exists(gradedTarget));
        Assert.False(File.Exists(ungradedTarget));
        Assert.Contains(result.Warnings, warning => warning.Contains("没有批改结果", StringComparison.Ordinal));
    }

    [Fact]
    public void MarksOnly_ScorePill_FollowsShowScoreFlag()
    {
        var (batch, student) = BatchWithOneStudent();
        var page = Add(batch, MakePng("score.png", 800, 600, SKColors.White));
        batch.Match(page.Id, student.Id);
        var withoutScore = new NormalizedRect(0.05d, 0.05d, 0.05d, 0.05d);
        var withScore = new NormalizedRect(0.55d, 0.05d, 0.05d, 0.05d);
        SetGrading(batch, page,
            ("1", Result(withoutScore, showScore: false)),
            ("2", Result(withScore, showScore: true, score: 5d)));

        var options = new HomeworkExportOptions(OutputDir, HomeworkExportMode.MarksOnly);
        var plan = HomeworkExportPlanner.Build(batch, options, new RealProbe());
        Assert.Empty(plan.Conflicts);
        HomeworkExporter.Execute(batch, options, plan);

        using var overlay = SKBitmap.Decode(Assert.Single(plan.Entries).TargetPath);
        Assert.NotNull(overlay);

        var (withoutX, withoutY, radius) = MarkCenter(withoutScore, overlay!.Width, overlay.Height);
        Assert.Equal(0, CountOpaque(overlay,
            withoutX + 4, withoutY + radius + 4, withoutX + 64, withoutY + radius + 36));

        var (withX, withY, withRadius) = MarkCenter(withScore, overlay.Width, overlay.Height);
        Assert.True(CountOpaque(overlay,
            withX + 4, withY + withRadius + 4, withX + 64, withY + withRadius + 36) > 0,
            "ShowScore=true 时没有画出分数药丸。");
    }
}
