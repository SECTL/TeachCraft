using Homework.App;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace TeachCraft.Tests;

public sealed class ScanOrderPrintTests : IDisposable
{
    private readonly string _root;

    public ScanOrderPrintTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"teachcraft-scanprint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void PageRangeParser_HandlesAllReverseDedupeAndRejectsInvalid()
    {
        Assert.Equal([1, 2, 3, 4, 5], ScanOrderPageRangeParser.Parse("", 5));
        Assert.Equal([1, 2, 3, 4, 5], ScanOrderPageRangeParser.Parse("全部", 5));
        Assert.Equal([1, 2, 3, 5], ScanOrderPageRangeParser.Parse("5， 3-1, 2", 6));
        Assert.Equal([2, 3, 4], ScanOrderPageRangeParser.Parse("4~2", 5));

        Assert.Throws<HomeworkException>(() => ScanOrderPageRangeParser.Parse("0", 5));
        Assert.Throws<HomeworkException>(() => ScanOrderPageRangeParser.Parse("6", 5));
        Assert.Throws<HomeworkException>(() => ScanOrderPageRangeParser.Parse("abc", 5));
        Assert.Throws<HomeworkException>(() => ScanOrderPageRangeParser.Parse("1-2-3", 5));
    }

    [Fact]
    public void ScanOrderPdf_PreservesExactScanOrder_AndKeepsUnmatchedAndUngradedSlots()
    {
        var batch = BuildMixedScanOrderBatch(out var imgPaths);
        var style = GradingMarkStyle.Default with { SummaryDisplayMode = GradingSummaryDisplayMode.Score };

        // 1. 规划器：包含全部 4 页（即使名单顺序与扫描顺序相反，且第 2 页未匹配、第 3 页未批改）
        var outDir = Path.Combine(_root, "export");
        var opts = new HomeworkExportOptions(outDir, HomeworkExportMode.ScanOrderPdf, OverwriteExisting: true, MarkStyle: style);
        var plan = HomeworkExportPlanner.Build(batch, opts, new FakeProbe());
        Assert.Empty(plan.Conflicts);
        var entry = Assert.Single(plan.Entries);
        Assert.Equal(HomeworkExportEntryKind.ScanOrderMergedPdf, entry.Kind);
        Assert.Equal(4, plan.PageCount);
        Assert.Equal(2, plan.StudentCount);
        Assert.Contains(plan.Warnings, w => w.Contains("未匹配"));
        Assert.Contains(plan.Warnings, w => w.Contains("未批改"));

        HomeworkExporter.Execute(batch, opts, plan);
        Assert.True(File.Exists(entry.TargetPath));
        using (var pdf = PdfReader.Open(entry.TargetPath, PdfDocumentOpenMode.Import))
        {
            Assert.Equal(4, pdf.PageCount);
        }

        // 2. 仅留痕套打模式：输出同样必须保留 4 页（未批改页空白占位，不得跳页）
        var overlayPdfPath = Path.Combine(_root, "overlay.pdf");
        ScanOrderPrintRenderer.WriteScanOrderPdf(
            batch, overlayPdfPath, style, ScanOrderContentMode.MarksOnlyOverlay, ScanOrderPaperMode.A4);
        using (var overlayPdf = PdfReader.Open(overlayPdfPath, PdfDocumentOpenMode.Import))
        {
            Assert.Equal(4, overlayPdf.PageCount);
        }

        // 3. 页序像素核对：扫描顺序第 1 张=蓝底(学生B), 第 2 张=绿底(未匹配), 第 3 张=黄底(学生A 未批改), 第 4 张=紫底(学生A 已批改背面)
        var ordered = ScanOrderPrintRenderer.GetOrderedPages(batch);
        Assert.Equal(imgPaths[0], ordered[0].SourcePath);
        Assert.Equal(imgPaths[1], ordered[1].SourcePath);
        Assert.Equal(imgPaths[2], ordered[2].SourcePath);
        Assert.Equal(imgPaths[3], ordered[3].SourcePath);

        using (var p1 = ScanOrderPrintRenderer.RenderPageToOpaqueBitmap(batch, ordered[0], style, ScanOrderContentMode.WithOriginalPage, 800))
        using (var p2 = ScanOrderPrintRenderer.RenderPageToOpaqueBitmap(batch, ordered[1], style, ScanOrderContentMode.WithOriginalPage, 800))
        using (var p3 = ScanOrderPrintRenderer.RenderPageToOpaqueBitmap(batch, ordered[2], style, ScanOrderContentMode.MarksOnlyOverlay, 800))
        using (var p4 = ScanOrderPrintRenderer.RenderPageToOpaqueBitmap(batch, ordered[3], style, ScanOrderContentMode.MarksOnlyOverlay, 800))
        {
            // 第 1 页原图左下角为蓝底
            var c1 = p1.GetPixel(20, p1.Height - 20);
            Assert.True(c1.Blue > c1.Red + 60);
            // 第 2 页原图左下角为绿底
            var c2 = p2.GetPixel(20, p2.Height - 20);
            Assert.True(c2.Green > c2.Red + 60);
            // 第 3 页（未批改）套打模式必须为纯白占位页
            Assert.Equal(0, CountNonWhitePixels(p3));
            // 第 4 页（学生A已批改第2页=背面）有红笔题痕，但右上角统一总分角标必须隐藏
            Assert.True(CountRedPixels(p4, new SKRect(0, 0, p4.Width, p4.Height)) > 20);
            var sumLayout = GradingMarkRenderer.MeasurePageSummaryBadge(ordered[3].Grading!.Values, p4.Width, p4.Height, style)!.Value;
            Assert.Equal(0, CountRedPixels(p4, sumLayout.Bounds));
        }

        // 4. 指定页码范围重打（如卡纸只补打第 2、4 页）
        var reprintPath = Path.Combine(_root, "reprint.pdf");
        ScanOrderPrintRenderer.WriteScanOrderPdf(
            batch, reprintPath, style, ScanOrderContentMode.WithOriginalPage,
            oneBasedPages: ScanOrderPageRangeParser.Parse("4, 2", ordered.Count));
        using (var reprintPdf = PdfReader.Open(reprintPath, PdfDocumentOpenMode.Import))
        {
            Assert.Equal(2, reprintPdf.PageCount);
        }

        // 5. ScanOrderPrintViewModel 交互与打印服务注入测试
        var fakePrinter = new FakePrinterService();
        using var vm = new ScanOrderPrintViewModel(batch, style, fakePrinter, renderPreviewBitmap: false);
        Assert.True(vm.CanPrint);
        Assert.Equal(4, vm.TotalPages);
        vm.PageRangeText = "1-2, 4";
        Assert.False(vm.HasRangeError);
        Assert.Contains("3 / 4 页", vm.SummaryLine);
        vm.PageRangeText = "99";
        Assert.True(vm.HasRangeError);
        Assert.False(vm.CanPrint);
        Assert.False(vm.CanExportPdf);
        vm.PageRangeText = "";
        vm.ContentMode = ScanOrderContentMode.MarksOnlyOverlay;
        vm.OffsetXMm = 1.5m;
        vm.OffsetYMm = -1.0m;
        var printed = vm.RunPrint(progress: null, CancellationToken.None);
        Assert.Equal(4, printed);
        Assert.Equal("办公打印机", fakePrinter.LastOptions?.PrinterName);
        Assert.Equal(ScanOrderContentMode.MarksOnlyOverlay, fakePrinter.LastOptions?.ContentMode);
        Assert.Equal(1.5d, fakePrinter.LastOptions?.OffsetXMm);
        Assert.Equal(-1.0d, fakePrinter.LastOptions?.OffsetYMm);
    }

    [Fact]
    public void PaperCatalog_IncludesChineseExamSizes_AndComputesExactPdfPoints()
    {
        var allModes = Enum.GetValues<ScanOrderPaperMode>();
        Assert.Equal(12, allModes.Length);
        Assert.Equal(allModes.Length, allModes.Select(ScanOrderPaperCatalog.Label).Distinct().Count());

        var batch = BuildMixedScanOrderBatch(out _);
        using var vm = new ScanOrderPrintViewModel(batch, printerService: new FakePrinterService(), renderPreviewBitmap: false);
        Assert.Equal(12, vm.PaperOptions.Count);
        Assert.Contains(vm.PaperOptions, p => p.Mode == ScanOrderPaperMode.K8 && p.Label.Contains("8K"));
        Assert.Contains(vm.PaperOptions, p => p.Mode == ScanOrderPaperMode.K16 && p.Label.Contains("16K"));
        Assert.Contains(vm.PaperOptions, p => p.Mode == ScanOrderPaperMode.B4 && p.Label.Contains("B4"));
        Assert.Contains(vm.PaperOptions, p => p.Mode == ScanOrderPaperMode.A5 && p.Label.Contains("A5"));
        Assert.Contains(vm.PaperOptions, p => p.Mode == ScanOrderPaperMode.Letter && p.Label.Contains("Letter"));

        var mmToPt = 72d / 25.4d;
        var (k8W, k8H) = ScanOrderPrintRenderer.ResolvePdfPageSizePoints(2700, 3900, ScanOrderPaperMode.K8);
        Assert.Equal(270d * mmToPt, k8W, 2);
        Assert.Equal(390d * mmToPt, k8H, 2);

        var (k8LandW, k8LandH) = ScanOrderPrintRenderer.ResolvePdfPageSizePoints(3900, 2700, ScanOrderPaperMode.K8);
        Assert.Equal(390d * mmToPt, k8LandW, 2);
        Assert.Equal(270d * mmToPt, k8LandH, 2);

        var (k16W, k16H) = ScanOrderPrintRenderer.ResolvePdfPageSizePoints(1950, 2700, ScanOrderPaperMode.K16);
        Assert.Equal(195d * mmToPt, k16W, 2);
        Assert.Equal(270d * mmToPt, k16H, 2);

        var (b4W, b4H) = ScanOrderPrintRenderer.ResolvePdfPageSizePoints(2570, 3640, ScanOrderPaperMode.B4);
        Assert.Equal(257d * mmToPt, b4W, 2);
        Assert.Equal(364d * mmToPt, b4H, 2);

        var (b5JisW, b5JisH) = ScanOrderPrintRenderer.ResolvePdfPageSizePoints(1820, 2570, ScanOrderPaperMode.B5);
        Assert.Equal(182d * mmToPt, b5JisW, 2);
        Assert.Equal(257d * mmToPt, b5JisH, 2);

        Assert.Equal("8K", ScanOrderPaperCatalog.NameKeyword(ScanOrderPaperMode.K8));
        Assert.Equal("16K", ScanOrderPaperCatalog.NameKeyword(ScanOrderPaperMode.K16));
    }

    private HomeworkBatch BuildMixedScanOrderBatch(out string[] imgPaths)
    {
        var colors = new[]
        {
            new SKColor(40, 100, 220),  // 第 1 张：学生 B（名单排在后）
            new SKColor(40, 180, 90),   // 第 2 张：未匹配学生
            new SKColor(235, 200, 50),  // 第 3 张：学生 A 正面（未批改）
            new SKColor(150, 70, 210),  // 第 4 张：学生 A 背面（已批改）
        };

        imgPaths = new string[colors.Length];
        for (var i = 0; i < colors.Length; i++)
        {
            var path = Path.Combine(_root, $"scan_{i + 1:00}.png");
            using var bmp = new SKBitmap(800, 1000);
            using (var c = new SKCanvas(bmp)) c.Clear(colors[i]);
            using var data = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 90);
            File.WriteAllBytes(path, data.ToArray());
            imgPaths[i] = path;
        }

        var batch = HomeworkBatch.Create("物理扫描批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级1班");
        var stuA = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "林一");
        var stuB = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "苏二");
        batch.LoadRoster([cls], [stuA, stuB]);
        batch.SetExpectedPages(2);

        batch.TryAddPage(imgPaths[0], HomeworkPageKind.Image, 1, "h1", 800, 1000, out var p1, out _);
        batch.TryAddPage(imgPaths[1], HomeworkPageKind.Image, 1, "h2", 800, 1000, out var p2, out _);
        batch.TryAddPage(imgPaths[2], HomeworkPageKind.Image, 1, "h3", 800, 1000, out var p3, out _);
        batch.TryAddPage(imgPaths[3], HomeworkPageKind.Image, 1, "h4", 800, 1000, out var p4, out _);

        batch.Match(p1!.Id, stuB.Id);
        // p2 故意保持未匹配
        batch.Match(p3!.Id, stuA.Id);
        batch.Match(p4!.Id, stuA.Id);

        var date = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var bottomBox = new NormalizedRect(0.20, 0.65, 0.45, 0.14);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Incorrect, "A", "B", "B", 0.99, null, "ai", date, bottomBox, Score: 0, MaxScore: 10),
        });
        batch.SetGrading(p4.Id, new Dictionary<string, GradingResult>
        {
            ["2"] = new(GradingVerdict.Incorrect, "C", "D", "D", 0.99, null, "ai", date, bottomBox, Score: 0, MaxScore: 20),
        });

        return batch;
    }

    private static int CountNonWhitePixels(SKBitmap bmp)
    {
        var count = 0;
        for (var y = 0; y < bmp.Height; y += 2)
        for (var x = 0; x < bmp.Width; x += 2)
        {
            var p = bmp.GetPixel(x, y);
            if (p.Red < 250 || p.Green < 250 || p.Blue < 250) count++;
        }
        return count;
    }

    private static int CountRedPixels(SKBitmap bmp, SKRect rect)
    {
        var left = Math.Clamp((int)Math.Floor(rect.Left) - 2, 0, bmp.Width - 1);
        var top = Math.Clamp((int)Math.Floor(rect.Top) - 2, 0, bmp.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling(rect.Right) + 2, 0, bmp.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(rect.Bottom) + 2, 0, bmp.Height);
        var count = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var p = bmp.GetPixel(x, y);
            if (p.Red > 150 && p.Green < 110 && p.Blue < 110) count++;
        }
        return count;
    }

    private sealed class FakeProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }

    private sealed class FakePrinterService : ISystemPrinterService
    {
        public ScanOrderPrintOptions? LastOptions { get; private set; }

        public IReadOnlyList<SystemPrinterInfo> ListPrinters() =>
            [new("办公打印机", IsDefault: true), new("备选打印机", IsDefault: false)];

        public int PrintBatch(
            HomeworkBatch batch,
            GradingMarkStyle? markStyle,
            ScanOrderPrintOptions options,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            return ScanOrderPageRangeParser.Parse(options.PageRangeText, batch.Pages.Count).Count;
        }
    }
}
