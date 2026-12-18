using Homework.Core.Recognition;
using RetryBook.Core;
using RetryBook.Core.Cropping;
using RetryBook.Core.Export;
using RetryBook.Core.Models;
using RetryBook.Core.Persistence;
using RetryBook.Core.Sheets;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 温题 · RetryBook 的 Core 契约：错题本增删改 / 去重 / 撤销 / 乐观并发 / 损坏备份、
/// 裁图、重练卷装配（纯数字题号、知识点分节）、xlsx 与 PDF 导出保护。
/// 全部合成数据，不碰 %LOCALAPPDATA%，不联网。
/// </summary>
public sealed class RetryBookCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TeachCraft", "RetryBookTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // 清理失败不影响断言。
        }
    }

    private static WrongItem Item(string kp = "一元一次方程", Guid[]? students = null, string source = "C:/demo/page1.png",
        int page = 1, NormalizedRect? rect = null) =>
        new(Guid.NewGuid(), WrongSourceKind.LocalImage, source, null, page,
            rect ?? new NormalizedRect(0.1, 0.1, 0.6, 0.2), "数学", kp,
            ["移项"], students ?? Array.Empty<Guid>(), "备注", DateTimeOffset.Now);

    private static byte[] Png(int width, int height)
    {
        using var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Black };
        canvas.DrawRect(width / 4f, height / 4f, width / 2f, height / 2f, paint);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    // ----------------------------- 模型 -----------------------------

    [Fact]
    public void WrongBook_AddsUpdatesRemovesAndMarksMastered()
    {
        var book = WrongBook.Create("八年级数学错题");
        var item = book.AddItem(Item());
        Assert.Single(book.Items);
        Assert.False(item.Mastered);

        book.SetMastered(item.Id, true);
        Assert.True(book.Items[0].Mastered);

        book.UpdateItem(book.Items[0] with { KnowledgePoint = "整式加减", Tags = ["去括号"] });
        Assert.Equal("整式加减", book.Items[0].KnowledgePoint);
        Assert.Equal(new[] { "去括号" }, book.Items[0].Tags);

        Assert.True(book.RemoveItem(item.Id));
        Assert.Empty(book.Items);
    }

    [Fact]
    public void WrongBook_RejectsDuplicateSelectionOnSamePageAndSameStudents()
    {
        var book = WrongBook.Create("错题本");
        var rect = new NormalizedRect(0.1, 0.1, 0.5, 0.2);
        var first = book.AddItem(Item(rect: rect));

        var duplicate = Item(rect: rect);
        Assert.True(WrongItemDedup.IsSame(first, duplicate));
        var ex = Assert.Throws<RetryBookException>(() => book.AddItem(duplicate));
        Assert.Contains("已经在错题本里", ex.Message);
        Assert.Single(book.Items);

        // 不同学生组合不算重复（同一道题几个学生都错可同时关联）。
        var otherStudent = Item(rect: rect, students: [Guid.NewGuid()]);
        Assert.False(WrongItemDedup.IsSame(first, otherStudent));
        book.AddItem(otherStudent);
        Assert.Equal(2, book.Items.Count);
    }

    [Fact]
    public void WrongBook_RejectsTooSmallSelection()
    {
        var book = WrongBook.Create("错题本");
        var ex = Assert.Throws<RetryBookException>(() =>
            book.AddItem(Item(rect: new NormalizedRect(0.1, 0.1, 0.01, 0.01))));
        Assert.Contains("选区太小", ex.Message);
    }

    [Fact]
    public void WrongBook_CaptureRestoreAndContentEquals()
    {
        var book = WrongBook.Create("错题本");
        var a = book.AddItem(Item());
        var before = book.Capture();

        book.SetMastered(a.Id, true);
        book.AddItem(Item(kp: "整式加减", rect: new NormalizedRect(0.1, 0.4, 0.5, 0.2)));
        var after = book.Capture();

        Assert.False(before.ContentEquals(after));
        book.Restore(before);
        Assert.Single(book.Items);
        Assert.False(book.Items[0].Mastered);
        Assert.True(before.ContentEquals(book.Capture()));
    }

    [Fact]
    public void WrongBook_RenameRejectsBlankName()
    {
        var book = WrongBook.Create("错题本");
        Assert.Throws<RetryBookException>(() => book.Rename("   "));
        book.Rename("  新的名字  ");
        Assert.Equal("新的名字", book.Name);
    }

    // ----------------------------- 存储 -----------------------------

    [Fact]
    public void FileStore_SavesLoadsListsAndEnforcesOptimisticConcurrency()
    {
        var store = new FileRetryBookStore(_root);
        var book = WrongBook.Create("八年级错题");
        book.AddItem(Item());
        var archive = book.ToArchive(DateTimeOffset.Now);
        Assert.True(store.Save(archive));
        book.MarkSaved(archive.Revision);

        var loaded = store.Load(book.Id);
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded!.Revision);
        Assert.Single(loaded.Items);

        var list = store.List();
        Assert.Single(list);
        Assert.Equal(1, list[0].ItemCount);

        // 旧版本再写：拒绝（乐观并发）。
        Assert.False(store.Save(archive));
        Assert.Contains("已被其他程序修改", store.LastError);

        // 版本 + 1 才接受。
        book.SetMastered(book.Items[0].Id, true);
        var next = book.ToArchive(DateTimeOffset.Now);
        Assert.Equal(2, next.Revision);
        Assert.True(store.Save(next));
    }

    [Fact]
    public void FileStore_DamagedFileIsBackedUpNotDeleted()
    {
        var store = new FileRetryBookStore(_root);
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{ not valid json");

        Assert.Null(store.Load(Guid.ParseExact(Path.GetFileNameWithoutExtension(path), "N")));
        Assert.True(File.Exists(path) || Directory.EnumerateFiles(_root, "*.damaged-*").Any());
        Assert.Empty(store.List());
    }

    [Fact]
    public void InMemoryStore_SupportsFailureInjectionForRollbackTests()
    {
        var store = new InMemoryRetryBookStore();
        var book = WrongBook.Create("错题本");
        var archive = book.ToArchive(DateTimeOffset.Now);
        store.FailNextSave = true;
        Assert.False(store.Save(archive));
        Assert.Empty(store.List());
        Assert.True(store.Save(archive));
        Assert.Single(store.List());
    }

    // ----------------------------- 裁图 -----------------------------

    [Fact]
    public void Cropper_CropsToPngAndSavesReadsByBookAndItem()
    {
        var pagePath = Path.Combine(_root, "page.png");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(pagePath, Png(400, 300));

        using var decoded = RetryPageDecoder.Decode(WrongSourceKind.LocalImage, pagePath, 1);
        var png = WrongItemCropper.CropToPng(decoded.Bitmap, new NormalizedRect(0.1, 0.1, 0.5, 0.5));
        using var cropped = SKBitmap.Decode(png);
        Assert.NotNull(cropped);
        Assert.True(cropped!.Width > 0 && cropped.Height > 0);

        var bookId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var saved = WrongItemCropper.SaveCrop(bookId, itemId, png, _root);
        Assert.True(File.Exists(saved));
        Assert.Equal(png, WrongItemCropper.ReadCrop(bookId, itemId, _root));
    }

    [Fact]
    public void Cropper_ThrowsReadableErrorForMissingSource()
    {
        var ex = Assert.Throws<RetryBookException>(() =>
            WrongItemCropper.CropFromSource(WrongSourceKind.LocalImage, Path.Combine(_root, "missing.png"), 1,
                new NormalizedRect(0.1, 0.1, 0.5, 0.5)));
        Assert.Contains("找不到源文件", ex.Message);
    }

    // ----------------------------- 重练卷装配 -----------------------------

    [Fact]
    public void SheetBuilder_UsesNumericQuestionIdsAndGroupsByKnowledgePoint()
    {
        var items = new[]
        {
            Item("整式加减", rect: new NormalizedRect(0.1, 0.4, 0.5, 0.2)),
            Item("一元一次方程"),
            Item("整式加减", rect: new NormalizedRect(0.1, 0.7, 0.5, 0.2)),
        };
        var png = Png(120, 80);
        var sheet = RetrySheetBuilder.Build(items, new RetrySheetSettings(Title: "期末错题重练", ScorePerQuestion: 4),
            _ => png);

        Assert.Equal("期末错题重练", sheet.Paper.MainTitle);
        Assert.Equal(3, sheet.Paper.Questions.Count);
        Assert.Equal(new[] { "1", "2", "3" }, sheet.Paper.Questions.Select(q => q.Id).ToArray());
        Assert.All(sheet.Paper.Questions, q => Assert.Matches(@"^\d+(\.\d+)?$", q.Id));
        Assert.All(sheet.Paper.Questions, q => Assert.Equal(4, q.Score));

        // 按知识点分节：整式加减的 2 题排在一起，一元一次方程单独一节。
        Assert.Equal("知识点：整式加减", sheet.Paper.Questions[0].SectionTitle);
        Assert.Equal("知识点：整式加减", sheet.Paper.Questions[1].SectionTitle);
        Assert.Equal("知识点：一元一次方程", sheet.Paper.Questions[2].SectionTitle);
        Assert.All(sheet.Paper.Questions, q => Assert.Contains(q.ContentBlocks!, b => b is PaperCraft.Core.ExamImageBlock));
    }

    [Fact]
    public void SheetBuilder_WithoutGroupingUsesSingleSectionAndMissingCropFallsBackToText()
    {
        var items = new[] { Item("知识点甲"), Item("知识点乙", rect: new NormalizedRect(0.1, 0.5, 0.5, 0.2)) };
        var sheet = RetrySheetBuilder.Build(items, new RetrySheetSettings(GroupByKnowledgePoint: false), _ => null);

        Assert.All(sheet.Paper.Questions, q => Assert.Equal("错题重练", q.SectionTitle));
        Assert.All(sheet.Paper.Questions, q =>
            Assert.Contains("缺少裁图", q.Stem + string.Join("", (q.ContentBlocks ?? Array.Empty<PaperCraft.Core.ExamContentBlock>())
                .OfType<PaperCraft.Core.ExamTextBlock>().Select(t => t.Text))));
    }

    [Fact]
    public void SheetBuilder_EmptySelectionThrows()
    {
        var ex = Assert.Throws<RetryBookException>(() =>
            RetrySheetBuilder.Build(Array.Empty<WrongItem>(), new RetrySheetSettings()));
        Assert.Contains("还没有选中", ex.Message);
    }

    [Fact]
    public void SheetSettings_NormalizesTitleAndScore()
    {
        var normalized = new RetrySheetSettings(Title: "   ", ScorePerQuestion: double.NaN).Normalized();
        Assert.Equal("错题重练卷", normalized.Title);
        Assert.Equal(RetrySheetSettings.DefaultScorePerQuestion, normalized.ScorePerQuestion);

        var clamped = new RetrySheetSettings(Title: "卷", ScorePerQuestion: 999).Normalized();
        Assert.Equal(100, clamped.ScorePerQuestion);
    }

    // ----------------------------- 导出 -----------------------------

    [Fact]
    public void WorkbookExporter_WritesThreeSheetsAndRefusesToOverwriteSource()
    {
        var book = WrongBook.Create("八年级错题");
        var s1 = Guid.NewGuid();
        book.AddItem(Item(students: [s1]));
        book.AddItem(Item("整式加减", rect: new NormalizedRect(0.1, 0.5, 0.5, 0.2)));

        var path = Path.Combine(_root, "错题清单.xlsx");
        var full = RetryBookWorkbookExporter.Export(book, path, new Dictionary<Guid, string> { [s1] = "苏晚晴" });
        Assert.True(File.Exists(full));

        using var wb = new ClosedXML.Excel.XLWorkbook(full);
        Assert.Equal(new[] { "错题清单", "按知识点统计", "按学生统计" }, wb.Worksheets.Select(w => w.Name).ToArray());
        Assert.Equal("苏晚晴", wb.Worksheet("错题清单").Cell(2, 8).GetString());
        Assert.Equal("全班共性", wb.Worksheet("错题清单").Cell(3, 8).GetString());

        // 输出路径等于错题来源：拒绝。
        var ex = Assert.Throws<TeachCraft.IO.OutputPathConflictException>(() =>
            RetryBookWorkbookExporter.Export(book, book.Items[0].SourcePath, null));
        Assert.Contains("错题来源", ex.Message);
    }

    [Fact]
    public void SheetExporter_RefusesToOverwriteAnySourceFile()
    {
        var source = Path.Combine(_root, "source.png");
        var book = WrongBook.Create("错题本");
        book.AddItem(Item(source: source));
        var sheet = RetrySheetBuilder.Build(book.Items, new RetrySheetSettings(), _ => Png(100, 60));

        var ex = Assert.Throws<TeachCraft.IO.OutputPathConflictException>(() =>
            RetrySheetExporter.ExportPaperPdf(sheet, source));
        Assert.Contains("错题来源", ex.Message);
    }

    [Fact]
    public void SheetExporter_ExportsPaperAndAnswerCardPdf()
    {
        var book = WrongBook.Create("错题本");
        book.AddItem(Item());
        book.AddItem(Item("整式加减", rect: new NormalizedRect(0.1, 0.5, 0.5, 0.2)));
        var sheet = RetrySheetBuilder.Build(book.Items, new RetrySheetSettings(Title: "错题重练卷", GenerateAnswerCard: true),
            _ => Png(300, 180));

        var paperPath = Path.Combine(_root, "重练卷.pdf");
        var answerPath = Path.Combine(_root, "答题卡.pdf");
        RetrySheetExporter.ExportPaperPdf(sheet, paperPath);
        RetrySheetExporter.ExportAnswerCardPdf(sheet, answerPath);

        Assert.True(File.Exists(paperPath) && new FileInfo(paperPath).Length > 1000);
        Assert.True(File.Exists(answerPath) && new FileInfo(answerPath).Length > 1000);

        var pages = RetrySheetExporter.RenderPreview(sheet, 72f);
        try
        {
            Assert.NotEmpty(pages);
        }
        finally
        {
            foreach (var page in pages) page.Dispose();
        }
    }
}
