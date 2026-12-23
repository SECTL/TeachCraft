using Homework.App.Reporting;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using Homework.Core.Reporting;
using SkiaSharp;

namespace TeachCraft.Tests;

public sealed class BatchReportViewModelTests : IDisposable
{
    private readonly string _root;

    public BatchReportViewModelTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft", "Homework", "report-vm", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class EmptyPrinterService : ISystemPrinterService
    {
        public IReadOnlyList<SystemPrinterInfo> ListPrinters() => [];
        public int PrintBatch(HomeworkBatch batch, GradingMarkStyle? markStyle, ScanOrderPrintOptions options,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default) => 0;
    }

    private string MakePage(string name)
    {
        var p = Path.Combine(_root, name);
        using var bmp = new SKBitmap(200, 280);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 85);
        File.WriteAllBytes(p, data.ToArray());
        return p;
    }

    [Fact]
    public void ViewModel_SwitchesTabsFiltersQuestionsAndValidatesPrintRange()
    {
        var batch = HomeworkBatch.Create("随堂练");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);

        var q1 = new GradingQuestion("1", "填空1", new NormalizedRect(0.1, 0.1, 0.6, 0.1), "42", 5);
        var q2 = new GradingQuestion("2", "解答2", new NormalizedRect(0.1, 0.3, 0.6, 0.2), "x=2", 10);
        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "随堂练模板", 1000, 1400, [q1, q2]);

        foreach (var stu in new[] { s1, s2 })
        {
            var p = MakePage($"{stu.Number}.png");
            Assert.True(batch.TryAddPage(p, HomeworkPageKind.Image, 1, $"h{stu.Number}", 200, 280, out var page, out _));
            batch.Match(page!.Id, stu.Id);
            batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
            {
                ["1"] = new(GradingVerdict.Correct, "42", "42", null, 0.9, null, "ai", DateTimeOffset.UtcNow, q1.Rect, 5, MaxScore: 5),
                ["2"] = new(GradingVerdict.Incorrect, "x=3", "x=2", null, 0.9, null, "ai", DateTimeOffset.UtcNow, q2.Rect, 0, MaxScore: 10),
            });
        }

        using var vm = new BatchReportViewModel(batch, template, printerService: new EmptyPrinterService(), renderPreviewBitmap: false);
        Assert.True(vm.IsHandoutTab);
        Assert.False(vm.ShowExportExcelButton);
        Assert.False(vm.CanPrint); // 无打印机不可打印
        Assert.True(vm.CanExport); // 无打印机仍可导出 PDF/Excel

        // 默认仅选中多数答错的 q2
        Assert.Single(vm.ReportData.PaperHandout.SelectedLectureQuestions);
        Assert.Equal("2", vm.ReportData.PaperHandout.SelectedLectureQuestions[0].QuestionId);

        // 手动勾选 q1 后变为 2 题
        vm.QuestionCheckItems[0].IsSelected = true;
        Assert.Equal(2, vm.ReportData.PaperHandout.SelectedLectureQuestions.Count);
        Assert.Contains("手动调整", vm.LectureSelectionSummary);

        // 复位按预设重选回到 1 题
        vm.ResetQuestionSelectionToPreset();
        Assert.Single(vm.ReportData.PaperHandout.SelectedLectureQuestions);

        // 切换到独立小分表页签
        vm.ActiveTab = HomeworkReportTab.ScoreSheet;
        Assert.True(vm.IsScoreSheetTab);
        Assert.True(vm.ShowExportExcelButton);

        // 页码范围错误拦截
        vm.PageRangeText = "99";
        Assert.True(vm.HasRangeError);
        vm.PageRangeText = "";
        Assert.False(vm.HasRangeError);
    }
}
