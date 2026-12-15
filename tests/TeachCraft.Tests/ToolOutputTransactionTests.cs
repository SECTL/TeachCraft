using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SkiaSharp;
using TeachCraft.Core.Tools;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 工具箱 14 件工具的落盘走本机输出事务（<c>TeachCraft.IO.OutputTransaction</c>）的守护测试。
///
/// 要锁住的三条：
/// ① 正常导出后目标位置是完整文件，输出目录里不留暂存区与临时文件；
/// ② 发布失败 / 校验失败时，目标位置原有的文件一个字节都不动，也没有半截成品；
/// ③ 进程在发布中途被杀时，旧文件仍在，遗留的暂存区能被启动恢复清掉。
///
/// 故障用 <see cref="FaultInjectingOutputFileSystem"/> 注入；事务日志目录指到临时目录，
/// 测试不碰真实的 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。
/// </summary>
public sealed class ToolOutputTransactionTests : IDisposable
{
    /// <summary>输出单个文件的工具；文件夹型输出（PDF 转图片、按班拆表）单列。</summary>
    public enum FileTool
    {
        ImageConvert,
        ImageResize,
        ImageCompress,
        ImageWatermark,
        PdfToWord,
        WordToPdf,
        ImagesToPdf,
        PdfMerge,
        PdfSplit,
        RosterCompare,
        ExamPaperLayout,
        Certificate,
    }

    private readonly string _root;
    private readonly string _journal;

    public ToolOutputTransactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "Tools", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _journal = Path.Combine(_root, "journal");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private OutputTransactionOptions Options(IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = _journal };

    private void AssertNoStagingLeftovers()
    {
        Assert.Empty(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        Assert.Empty(Directory.GetFiles(_root, "*.side.pdf"));
    }

    private void AssertNoActiveJournalEntries() =>
        Assert.Empty(new OutputTransactionJournal(_journal).Scan().Entries);

    // ───────────────────────── 正常路径 ─────────────────────────

    [Fact]
    public void EveryTool_PublishesThroughTransaction_LeavesNoStagingDirectory()
    {
        var options = Options();

        foreach (var tool in Enum.GetValues<FileTool>())
        {
            var output = OutputPath(tool);
            RunFileTool(tool, output, options);
            Assert.True(new FileInfo(output).Length > 0, $"{tool} 没有产出文件。");
        }

        var pdf = MakePdf("pages.pdf", 3);
        var pages = Path.Combine(_root, "pages");
        PdfToolbox.PdfToImages(pdf, pages, 72, null, options);
        Assert.Equal(3, Directory.GetFiles(pages, "pages-第*页.png").Length);

        var classes = Path.Combine(_root, "classes");
        ExcelClassSplitter.Split(MakeClassWorkbook("classes.xlsx", "七年级1班", "七年级2班"), classes, options);
        Assert.Equal(2, Directory.GetFiles(classes, "*.xlsx").Length);

        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    // ───────────────────────── 单文件：失败不留半成品、不动旧文件 ─────────────────────────

    [Theory]
    [InlineData(FileTool.ImageConvert)]
    [InlineData(FileTool.ImageResize)]
    [InlineData(FileTool.ImageCompress)]
    [InlineData(FileTool.ImageWatermark)]
    [InlineData(FileTool.PdfToWord)]
    [InlineData(FileTool.WordToPdf)]
    [InlineData(FileTool.ImagesToPdf)]
    [InlineData(FileTool.PdfMerge)]
    [InlineData(FileTool.PdfSplit)]
    [InlineData(FileTool.RosterCompare)]
    [InlineData(FileTool.ExamPaperLayout)]
    public void FileTool_PublishFails_KeepsExistingTargetAndCleansStaging(FileTool tool)
    {
        var output = OutputPath(tool);
        var original = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(output, original);

        // 备份旧文件之后、原子替换那一步失败：必须把旧文件原样放回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: Path.GetFileName(output), occurrence: 1);

        var error = Assert.Throws<ToolboxException>(() => RunFileTool(tool, output, Options(fileSystem)));

        Assert.Contains("写出文件失败", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(output));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Theory]
    [InlineData(FileTool.ImageConvert)]
    [InlineData(FileTool.ImageResize)]
    [InlineData(FileTool.ImageCompress)]
    [InlineData(FileTool.ImageWatermark)]
    [InlineData(FileTool.PdfToWord)]
    [InlineData(FileTool.WordToPdf)]
    [InlineData(FileTool.ImagesToPdf)]
    [InlineData(FileTool.PdfMerge)]
    [InlineData(FileTool.PdfSplit)]
    [InlineData(FileTool.RosterCompare)]
    [InlineData(FileTool.ExamPaperLayout)]
    [InlineData(FileTool.Certificate)]
    public void FileTool_VerificationFails_NewTargetNeverAppears(FileTool tool)
    {
        var output = OutputPath(tool);

        // 提交前的独占刷新失败（磁盘只读 / 暂存文件还被人握着）：目标一个字节都不该出现。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk));

        var error = Assert.Throws<ToolboxException>(() => RunFileTool(tool, output, Options(fileSystem)));

        Assert.Contains("写出文件失败", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ImageConvert_CrashDuringPublish_OldTargetSurvivesAndRecoveryCleansBackup()
    {
        var source = MakeImage("source.png", 60, 40);
        var target = Path.Combine(_root, "crash.png");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        // 进程「死」在原子替换那一步：替换没发生，旧文件必须还在。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "crash.png", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() =>
            ImageToolbox.Convert(source, target, "webp", 90, Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Single(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

        var report = new OutputRecoveryStore(_journal, fileSystem).Recover();

        var item = Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.CleanedBackup, item.Action);
        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ImageConvert_TargetLockedByAnotherProgram_KeepsOriginalFile()
    {
        if (!OperatingSystem.IsWindows()) return; // 只有 Windows 的文件锁会让备份 / 替换失败。

        var source = MakeImage("source.png", 60, 40);
        var target = Path.Combine(_root, "locked.png");
        File.WriteAllText(target, "原有内容");

        using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = Assert.Throws<ToolboxException>(() =>
                ImageToolbox.Convert(source, target, "webp", 90, Options()));

            Assert.Contains("占用", error.Message, StringComparison.Ordinal);
        }

        Assert.Equal("原有内容", File.ReadAllText(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ImageConvert_SameTargetAlreadyInTransaction_IsRejected()
    {
        var source = MakeImage("source.png", 60, 40);
        var target = Path.Combine(_root, "busy.png");

        using (OutputTransaction.BeginFile(target, Options()))
        {
            var error = Assert.Throws<ToolboxException>(() =>
                ImageToolbox.Convert(source, target, "webp", 90, Options()));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // 前一个事务结束后同一目标可以正常导出。
        ImageToolbox.Convert(source, target, "webp", 90, Options());
        Assert.True(File.Exists(target));
        AssertNoStagingLeftovers();
    }

    // ───────────────────────── 不得覆盖导入源 ─────────────────────────

    [Fact]
    public void ImageConvert_RejectsOutputThatResolvesBackToTheInput()
    {
        var source = MakeImage("source.png", 60, 40);
        var before = File.ReadAllBytes(source);
        var alias = Path.Combine(_root, "nested", "..", "source.png");

        var error = Assert.Throws<ToolboxException>(() =>
            ImageToolbox.Convert(source, alias, "webp", 90, Options()));

        Assert.Contains("不能覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(source));
        AssertNoStagingLeftovers();
    }

    [Fact]
    public void ImageConvert_RejectsOutputThatIsASymbolicLinkToTheInput()
    {
        var source = MakeImage("source.png", 60, 40);
        var before = File.ReadAllBytes(source);
        var link = Path.Combine(_root, "link.png");
        try
        {
            File.CreateSymbolicLink(link, source);
        }
        catch (Exception)
        {
            // 没有创建符号链接权限的环境（未开开发者模式的 Windows）跳过这一条。
            return;
        }

        var error = Assert.Throws<ToolboxException>(() =>
            ImageToolbox.Convert(source, link, "webp", 90, Options()));

        Assert.Contains("不能覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(source));
        AssertNoStagingLeftovers();
    }

    [Fact]
    public void Certificate_RejectsOutputThatResolvesBackToTheRoster()
    {
        var template = MakeImage("template.png", 90, 60);
        var roster = MakeCertificateRoster("roster.xlsx");
        var before = File.ReadAllBytes(roster);
        var alias = Path.Combine(_root, ".", "roster.xlsx");

        var error = Assert.Throws<ToolboxException>(() => CertificateRenderer.RenderPdf(
            new CertificateRenderRequest(template, roster,
                new[] { new CertificateRecord("合成甲", "优秀学生") }, CertificateTextPlacement.Default, alias),
            progress: null, cancellationToken: default, transactionOptions: Options()));

        Assert.Contains("不能覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(roster));
        AssertNoStagingLeftovers();
    }

    [Fact]
    public void ImageConvert_InvalidOutputPath_GivesACleanMessageInsteadOfSystemText()
    {
        var source = MakeImage("source.png", 60, 40);

        // 事务层会把系统提示（英文）拼进「输出路径无效：…」；工具箱必须换成自己的一句话。
        var error = Assert.Throws<ToolboxException>(() =>
            ImageToolbox.Convert(source, "bad\0path.png", "webp", 90, Options()));

        Assert.Equal("输出路径无效，请换一个位置。", error.Message);
        AssertNoStagingLeftovers();
    }

    // ───────────────────────── 奖状：不覆盖、取消不留痕 ─────────────────────────

    [Fact]
    public void Certificate_ExistingOutput_IsNeverOverwritten()
    {
        var template = MakeImage("template.png", 90, 60);
        var roster = MakeCertificateRoster("roster.xlsx");
        var output = Path.Combine(_root, "awards.pdf");
        var original = new byte[] { 1, 2, 3, 4 };
        File.WriteAllBytes(output, original);

        // 绕过 CertificateBatchToolbox 的预检直接调渲染器：提交时的覆盖策略必须自己挡住。
        Assert.Throws<ToolboxException>(() => CertificateRenderer.RenderPdf(
            new CertificateRenderRequest(template, roster,
                new[] { new CertificateRecord("合成甲", "优秀学生") }, CertificateTextPlacement.Default, output),
            progress: null, cancellationToken: default, transactionOptions: Options()));

        Assert.Equal(original, File.ReadAllBytes(output));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void Certificate_CancelledBeforePublish_LeavesNothingBehind()
    {
        var template = MakeImage("template.png", 90, 60);
        var roster = MakeCertificateRoster("roster.xlsx");
        var output = Path.Combine(_root, "cancelled.pdf");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(value =>
        {
            if (value == 50) cancellation.Cancel();
        });

        Assert.Throws<OperationCanceledException>(() => CertificateRenderer.RenderPdf(
            new CertificateRenderRequest(template, roster,
                new[]
                {
                    new CertificateRecord("合成甲", "优秀学生"),
                    new CertificateRecord("合成乙", "学习进步"),
                },
                CertificateTextPlacement.Default, output),
            progress, cancellation.Token, Options()));

        Assert.False(File.Exists(output));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    // ───────────────────────── PDF 转图片：整份一起发布 ─────────────────────────

    [Fact]
    public void PdfToImages_IntoSourceFolder_KeepsUnrelatedFiles()
    {
        var pdf = MakePdf("doc.pdf", 2);
        var unrelated = WriteText("说明.txt", "keep");

        PdfToolbox.PdfToImages(pdf, _root, 72, null, Options());

        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.True(File.Exists(Path.Combine(_root, "doc-第1页.png")));
        Assert.True(File.Exists(Path.Combine(_root, "doc-第2页.png")));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PdfToImages_PublishFailsMidway_NoPageImageSurvives()
    {
        var pdf = MakePdf("doc.pdf", 3);
        var unrelated = WriteText("说明.txt", "keep");

        // 第 1 页已经搬进输出文件夹，第 2 页搬的时候失败：第 1 页必须被撤回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "第2页.png", occurrence: 1);

        Assert.Throws<ToolboxException>(() => PdfToolbox.PdfToImages(pdf, _root, 72, null, Options(fileSystem)));

        Assert.Empty(Directory.GetFiles(_root, "*-第*页.png"));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PdfToImages_ExistingPageImage_IsNeverOverwritten()
    {
        var pdf = MakePdf("doc.pdf", 2);
        var existing = Path.Combine(_root, "doc-第1页.png");
        var original = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(existing, original);

        // 直接调工具（跳过 ToolDispatcher 的预检）：提交时必须自己挡住，同一份页图一张都不能出。
        Assert.Throws<ToolboxException>(() => PdfToolbox.PdfToImages(pdf, _root, 72, null, Options()));

        Assert.Equal(original, File.ReadAllBytes(existing));
        Assert.False(File.Exists(Path.Combine(_root, "doc-第2页.png")));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PdfToImages_ZeroPagePdf_GivesAClearMessageAndWritesNothing()
    {
        var zero = MakeZeroPagePdf("zero.pdf");
        var folder = Path.Combine(_root, "zero-pages");

        // 零页 PDF 转不出任何图片：没有这条，事务层只会报「暂存区里没有任何文件」。
        var error = Assert.Throws<ToolboxException>(() =>
            PdfToolbox.PdfToImages(zero, folder, 72, null, Options()));

        Assert.Contains("没有页面", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(folder));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    // ───────────────────────── 按班拆表：整批一起发布 ─────────────────────────

    [Fact]
    public void ExcelClassSplit_PublishFailsMidway_NoClassWorkbookSurvives()
    {
        var input = MakeClassWorkbook("classes.xlsx", "七年级1班", "七年级2班", "七年级3班");
        var folder = Path.Combine(_root, "split");
        Directory.CreateDirectory(folder);
        var unrelated = WriteText(Path.Combine("split", "说明.txt"), "keep");

        // 第 1 个班已经搬进输出文件夹，第 2 个班搬的时候失败：第 1 个班必须被撤回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "七年级2班.xlsx", occurrence: 1);

        Assert.Throws<ToolboxException>(() => ExcelClassSplitter.Split(input, folder, Options(fileSystem)));

        Assert.Empty(Directory.GetFiles(folder, "*.xlsx"));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExcelClassSplit_CrashDuringPublish_RecoveryRemovesPublishedWorkbook()
    {
        var input = MakeClassWorkbook("classes.xlsx", "七年级1班", "七年级2班", "七年级3班");
        var folder = Path.Combine(_root, "split");
        Directory.CreateDirectory(folder);

        // 进程「死」在第 2 个班搬进输出文件夹的那一步：第 1 个班已经发布。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "七年级2班.xlsx", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() => ExcelClassSplitter.Split(input, folder, Options(fileSystem)));

        Assert.True(File.Exists(Path.Combine(folder, "七年级1班.xlsx")));
        Assert.Single(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

        var report = new OutputRecoveryStore(_journal, fileSystem).Recover();

        var item = Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.RestoredOldTarget, item.Action);
        Assert.Empty(Directory.GetFiles(folder, "*.xlsx"));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExcelClassSplit_ExistingClassWorkbook_IsNeverOverwritten()
    {
        var input = MakeClassWorkbook("classes.xlsx", "七年级1班", "七年级2班");
        var folder = Path.Combine(_root, "split");
        Directory.CreateDirectory(folder);
        var existing = Path.Combine(folder, "七年级1班.xlsx");
        var original = new byte[] { 7, 8, 9 };
        File.WriteAllBytes(existing, original);

        Assert.Throws<ToolboxException>(() => ExcelClassSplitter.Split(input, folder, Options()));

        Assert.Equal(original, File.ReadAllBytes(existing));
        Assert.False(File.Exists(Path.Combine(folder, "七年级2班.xlsx")));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    // ───────────────────────── 夹具 ─────────────────────────

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private string OutputPath(FileTool tool) => Path.Combine(_root, "out-" + tool + tool switch
    {
        FileTool.ImageConvert or FileTool.ImageResize or FileTool.ImageCompress or FileTool.ImageWatermark => ".png",
        FileTool.PdfToWord => ".docx",
        FileTool.RosterCompare => ".txt",
        _ => ".pdf",
    });

    private void RunFileTool(FileTool tool, string output, OutputTransactionOptions options)
    {
        switch (tool)
        {
            case FileTool.ImageConvert:
                ImageToolbox.Convert(MakeImage("source.png", 120, 80), output, "webp", 90, options);
                break;
            case FileTool.ImageResize:
                ImageToolbox.Resize(MakeImage("source.png", 120, 80), output, null, null, 50, true, options);
                break;
            case FileTool.ImageCompress:
                ImageToolbox.Compress(MakeImage("source.png", 120, 80), output, 60, 64, out _, options);
                break;
            case FileTool.ImageWatermark:
                ImageToolbox.Watermark(MakeImage("source.png", 120, 80), output, "仅供教学使用",
                    WatermarkPosition.BottomRight, 0.8, 1.0, options);
                break;
            case FileTool.PdfToWord:
                PdfToolbox.PdfToWord(MakePdf("source.pdf", 2), output, keepLayout: true, dpi: 72,
                    progress: null, transactionOptions: options);
                break;
            case FileTool.WordToPdf:
                PdfToolbox.WordToPdf(MakeDocx("source.docx"), output, options);
                break;
            case FileTool.ImagesToPdf:
                PdfToolbox.ImagesToPdf(new[] { MakeImage("a.png", 60, 40) }, output,
                    progress: null, transactionOptions: options);
                break;
            case FileTool.PdfMerge:
                PdfToolbox.Merge(new[] { MakePdf("a.pdf", 1), MakePdf("b.pdf", 1) }, output, options);
                break;
            case FileTool.PdfSplit:
                PdfToolbox.Split(MakePdf("source.pdf", 2), output, "1", options);
                break;
            case FileTool.RosterCompare:
                RosterComparer.WriteReport(
                    new[] { WriteText("expected.txt", "合成甲\n"), WriteText("submitted.txt", "合成甲\n") },
                    output, options);
                break;
            case FileTool.ExamPaperLayout:
                ExamPaperLayoutToolbox.Layout(MakePdf("source.pdf", 2), output, ExamPaperLayoutMode.TwoUp,
                    dpi: 300, blankAtFrontInside: false, transactionOptions: options);
                break;
            case FileTool.Certificate:
                CertificateRenderer.RenderPdf(
                    new CertificateRenderRequest(MakeImage("template.png", 90, 60), MakeCertificateRoster("roster.xlsx"),
                        new[] { new CertificateRecord("合成甲", "优秀学生") }, CertificateTextPlacement.Default, output),
                    progress: null, cancellationToken: default, transactionOptions: options);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(tool), tool, "未覆盖的工具。");
        }
    }

    private string MakeImage(string name, int width, int height)
    {
        var path = Path.Combine(_root, name);
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0xDD, 0xEB, 0xF7));
            using var paint = new SKPaint { Color = new SKColor(0x70, 0xAD, 0x47) };
            canvas.DrawRect(0, 0, width, height / 3f, paint);
        }

        using var stream = File.Create(path);
        bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        return path;
    }

    private string MakePdf(string name, int pages)
    {
        var path = Path.Combine(_root, name);
        using var document = new PdfSharp.Pdf.PdfDocument();
        for (var index = 0; index < pages; index++)
        {
            var page = document.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            using var graphics = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
            graphics.DrawRectangle(PdfSharp.Drawing.XPens.Black, 20 + index * 3, 20, 100, 100);
        }

        document.Save(path);
        return path;
    }

    private string MakeDocx(string name)
    {
        var path = Path.Combine(_root, name);
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
            new Body(new Paragraph(new Run(new Text("九年级六班 · 学情分析")))));
        main.Document.Save();
        return path;
    }

    private string MakeZeroPagePdf(string name)
    {
        var path = Path.Combine(_root, name);
        var header = "%PDF-1.4\n";
        var obj1 = "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n";
        var obj2 = "2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n";
        var offset1 = System.Text.Encoding.ASCII.GetByteCount(header);
        var offset2 = offset1 + System.Text.Encoding.ASCII.GetByteCount(obj1);
        var xrefOffset = offset2 + System.Text.Encoding.ASCII.GetByteCount(obj2);
        var pdf = header + obj1 + obj2 +
                  $"xref\n0 3\n0000000000 65535 f \n{offset1:D10} 00000 n \n{offset2:D10} 00000 n \n" +
                  $"trailer\n<< /Size 3 /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n";
        File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes(pdf));
        return path;
    }

    private string WriteText(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string MakeClassWorkbook(string name, params string[] classes)
    {
        var path = Path.Combine(_root, name);
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("总表");
        sheet.Cell(1, 1).Value = "姓名";
        sheet.Cell(1, 2).Value = "班级";
        for (var index = 0; index < classes.Length; index++)
        {
            sheet.Cell(index + 2, 1).Value = $"合成{index + 1}";
            sheet.Cell(index + 2, 2).Value = classes[index];
        }

        workbook.SaveAs(path);
        return path;
    }

    private string MakeCertificateRoster(string name)
    {
        var path = Path.Combine(_root, name);
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Awards");
        sheet.Cell(1, 1).Value = "姓名";
        sheet.Cell(1, 2).Value = "奖项";
        sheet.Cell(2, 1).Value = "合成甲";
        sheet.Cell(2, 2).Value = "优秀学生";
        workbook.SaveAs(path);
        return path;
    }
}
