using ClosedXML.Excel;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using Homework.Core.Reporting;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace TeachCraft.Tests;

public sealed class HomeworkReportRendererTests : IDisposable
{
    private readonly string _root;

    public HomeworkReportRendererTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft", "Homework", "report-render", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private string MakeBlankPage(string name, int w = 1000, int h = 1400)
    {
        var p = Path.Combine(_root, name);
        using var bmp = new SKBitmap(w, h);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.White);
        using var stroke = new SKPaint { Color = SKColors.Black, StrokeWidth = 2 };
        c.DrawRect(80, 120, 840, 160, stroke);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(p, data.ToArray());
        return p;
    }

    private (HomeworkBatch Batch, GradingTemplate Template, string RefPath) CreateLargePaperFixture(int studentCount, int qCount)
    {
        var batch = HomeworkBatch.Create("大样本数学练习");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级10班");
        var students = Enumerable.Range(1, studentCount)
            .Select(i => new HomeworkStudent(Guid.NewGuid(), cls.Id, $"{i:00}", $"学生{i}"))
            .ToList();
        batch.LoadRoster([cls], students);

        var questions = Enumerable.Range(1, qCount)
            .Select(q => new GradingQuestion(q.ToString(), $"第 {q} 题题干内容测试", new NormalizedRect(0.08, 0.08, 0.8, 0.12), $"答案{q}", 4))
            .ToList();
        var template = GradingTemplate.CreateDefault(Guid.NewGuid(), "数学综合卷", 1000, 1400, questions)
            with { ReferencePaperPages = ["page-01.jpg"] };

        for (var i = 0; i < studentCount - 5; i++)
        {
            var path = MakeBlankPage($"s_{i}.png");
            Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, $"lh{i}", 1000, 1400, out var page, out _));
            batch.Match(page!.Id, students[i].Id);
            var results = new Dictionary<string, GradingResult>();
            for (var q = 1; q <= qCount; q++)
            {
                var wrong = (i + q) % 3 == 0 || (q == 2 && i % 2 == 0) || (q == 5);
                var verdict = wrong ? GradingVerdict.Incorrect : GradingVerdict.Correct;
                results[q.ToString()] = new GradingResult(
                    verdict, wrong ? "错解" : $"答案{q}", $"答案{q}", null, 0.9, null, "ai", DateTimeOffset.UtcNow,
                    new NormalizedRect(0.08, 0.08, 0.8, 0.12), wrong ? 0 : 4, MaxScore: 4);
            }
            batch.SetGrading(page.Id, results);
        }

        var refPath = MakeBlankPage("ref_blank.png");
        return (batch, template, refPath);
    }

    [Fact]
    public void Renderers_ProduceValidBitmaps_AndScoreSheetPaginates2D()
    {
        var (batch, template, refPath) = CreateLargePaperFixture(studentCount: 55, qCount: 25);
        var opts = HomeworkReportOptions.Default with { IncludeQuestionCrop = true };
        var report = HomeworkReportBuilder.Build(batch, template, opts);

        var paperPages = PaperHandoutRenderer.RenderPages(report, opts, [refPath], renderScale: 0.5f);
        try
        {
            Assert.NotEmpty(paperPages);
            Assert.All(paperPages, p =>
            {
                Assert.True(p.Width > 400 && p.Height > 600);
            });
        }
        finally
        {
            foreach (var p in paperPages) p.Dispose();
        }

        // 二维分页验证：25 题横向每页 12 题 -> 3 列块；55 人按行切块 -> 多行块
        var sheetPlans = ScoreSheetRenderer.PlanPagination(report.ScoreSheet, ReportOrientation.Landscape);
        Assert.True(sheetPlans.Count >= 6);
        Assert.Equal(sheetPlans.Count, sheetPlans[^1].TotalPages);

        var sheetPages = ScoreSheetRenderer.RenderPages(report.ScoreSheet,
            opts with { ScoreSheetOrientation = ReportOrientation.Landscape }, renderScale: 0.45f);
        try
        {
            Assert.True(sheetPages.Count >= 3);
            Assert.All(sheetPages, p => Assert.True(p.Width > p.Height));
        }
        finally
        {
            foreach (var p in sheetPages) p.Dispose();
        }
    }

    [Fact]
    public void EssayHandoutRenderer_ProducesValidPortraitPages()
    {
        var batch = HomeworkBatch.Create("语文作文11月");
        var cls = new HomeworkClass(Guid.NewGuid(), "九年级19班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "1901", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "1902", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);
        var template = new GradingTemplate(
            Guid.NewGuid(), "初三语文作文", 1000, 1400,
            GradingAnswerSource.AiSolved, GradingAnswerSheetForm.SameLayoutAsPaper, GradingScoreMode.Points,
            [new GradingQuestion("1", "作文", new NormalizedRect(0.05, 0.05, 0.9, 0.9), null, 50, IsEssay: true)],
            WorkMode: GradingWorkMode.Essay);

        foreach (var (s, score) in new[] { (s1, 46d), (s2, 34d) })
        {
            var path = MakeBlankPage($"essay_{s.Number}.png");
            Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, $"eh_{s.Number}", 1000, 1400, out var page, out _));
            batch.Match(page!.Id, s.Id);
            var essayReport = new EssayEvaluationReport(
                EssaySubject.Chinese, score, 50, DetectedGenre: "记叙文",
                Dimensions: EssayEvaluationReport.DefaultDimensions(EssaySubject.Chinese, score / 50d, 50),
                GoodSentences: [new EssayMarginNote("风拂过窗棂，留下淡淡桂香。", "环境烘托自然细腻。")]);
            batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
            {
                ["1"] = new(GradingVerdict.Partial, null, null, null, 0.9, "ok", "ai", DateTimeOffset.UtcNow,
                    new NormalizedRect(0.05, 0.05, 0.9, 0.9), score, MaxScore: 50, IsEssay: true, EssayReport: essayReport),
            });
        }

        var data = HomeworkReportBuilder.Build(batch, template);
        var pages = EssayHandoutRenderer.RenderPages(data, HomeworkReportOptions.Default, renderScale: 0.5f);
        try
        {
            Assert.NotEmpty(pages);
            Assert.All(pages, p => Assert.True(p.Height > p.Width));
        }
        finally
        {
            foreach (var p in pages) p.Dispose();
        }
    }

    [Fact]
    public void PdfAndExcelExporters_WriteValidReadableFiles()
    {
        var (batch, template, refPath) = CreateLargePaperFixture(studentCount: 10, qCount: 6);
        var opts = HomeworkReportOptions.Default with
        {
            IncludeQuestionCrop = true,
            ScoreSheetCellMode = ScoreSheetCellMode.Symbol,
        };
        var data = HomeworkReportBuilder.Build(batch, template, opts);

        var handoutPdf = Path.Combine(_root, "试卷讲义.pdf");
        var handoutCount = HomeworkReportPdfExporter.ExportHandoutPdf(data, opts, handoutPdf, [refPath]);
        Assert.True(File.Exists(handoutPdf));
        using (var doc = PdfReader.Open(handoutPdf, PdfDocumentOpenMode.Import))
            Assert.Equal(handoutCount, doc.PageCount);

        var sheetPdf = Path.Combine(_root, "小分表.pdf");
        var sheetCount = HomeworkReportPdfExporter.ExportScoreSheetPdf(data, opts, sheetPdf);
        Assert.True(File.Exists(sheetPdf));
        using (var doc = PdfReader.Open(sheetPdf, PdfDocumentOpenMode.Import))
            Assert.Equal(sheetCount, doc.PageCount);

        var xlsxPath = Path.Combine(_root, "小分表.xlsx");
        ScoreSheetExcelExporter.Export(data, opts, xlsxPath);
        Assert.True(File.Exists(xlsxPath));
        using var wb = new XLWorkbook(xlsxPath);
        Assert.Equal(2, wb.Worksheets.Count);
        var ws = wb.Worksheet("小分表");
        Assert.Equal("姓名", ws.Cell(1, 1).GetString());
        Assert.Equal("平均正确率", ws.Cell(2, 1).GetString());
        Assert.Equal("错误人数", ws.Cell(3, 1).GetString());
        Assert.Equal("未提交", ws.Cell(13, 3).GetString()); // 第 10 名未提交
        var qWs = wb.Worksheet("题目讲评汇总");
        Assert.Equal("题号", qWs.Cell(1, 1).GetString());
        Assert.Equal("是", qWs.Cell(6, 6).GetString()); // 第 5 题全错=多数答错
    }
}
