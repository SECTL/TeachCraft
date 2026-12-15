using System.Text;
using PaperCraft.Core;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 成卷导出走本机输出事务（<c>TeachCraft.IO.OutputTransaction</c>）的守护测试。
///
/// 要锁住的三条：
/// ① 正常导出后目标位置是完整成品，目录里不留暂存区；
/// ② 发布失败 / 校验失败时，目标位置原有的文件一个字节都不动，也没有半截成品；
/// ③ 进程在发布中途被杀时，旧文件仍在，遗留的暂存区能被启动恢复清掉。
///
/// 「一键导出」是文件夹事务：任何一件成品失败都整批回滚，不会出现「考卷出来了、答题卡没出来」。
/// 故障用 <see cref="FaultInjectingOutputFileSystem"/> 注入；事务日志目录指到临时目录，
/// 测试不碰真实的 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。
/// </summary>
public sealed class PaperCraftExportTransactionTests : IDisposable
{
    private readonly string _root;
    private readonly string _journal;

    public PaperCraftExportTransactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "PaperCraft", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _journal = Path.Combine(_root, "journal");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static ParsedExamPaper DemoPaper(string? sourcePath = null) => new(
        sourcePath,
        "八年级物理阶段测验",
        "人教版",
        [
            new ParsedExamQuestion(
                "1", "一、选择题（共 3 分）", "下列关于物态变化的说法正确的是（　　）",
                "A. 熔化放热　B. 汽化吸热　C. 凝华吸热　D. 液化吸热",
                "B", "汽化需要吸收热量。", 3d, ParsedQuestionKind.SingleChoice),
            new ParsedExamQuestion(
                "2", "二、填空题（共 2 分）", "标准大气压下水的沸点是______℃。",
                null, "100", null, 2d, ParsedQuestionKind.FillBlank),
        ],
        []);

    private static ExamTypesetSettings Settings(
        bool docx = false,
        bool answerCard = false,
        PrintPostLayout postLayout = PrintPostLayout.None) =>
        new(
            PaperSize: ExamPaperSize.A4Single,
            AnswerMode: AnswerOutputMode.StudentOnly,
            GenerateAnswerCard: answerCard,
            ExportDocx: docx,
            ExportPdf: true,
            PostLayout: postLayout,
            PostLayoutDpi: 300,
            PdfDpi: 150);

    private OutputTransactionOptions Options(IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = _journal };

    private void AssertNoStagingLeftovers() =>
        Assert.Empty(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

    private void AssertNoActiveJournalEntries() =>
        Assert.Empty(new OutputTransactionJournal(_journal).Scan().Entries);

    [Fact]
    public void ExportAll_PublishesEveryArtifactThroughOneTransaction_LeavesNoStagingDirectory()
    {
        var outDir = Path.Combine(_root, "out");

        var result = PaperCraftExportService.ExportAll(
            DemoPaper(), Settings(docx: true, answerCard: true), outDir, "阶段测验", Options());

        Assert.True(File.Exists(result.StudentPdfPath));
        Assert.True(File.Exists(result.StudentDocxPath));
        Assert.True(File.Exists(result.AnswerCardPdfPath));
        Assert.NotEmpty(result.AnswerCardQuestionBoxes);

        // 返回的是发布后的最终路径，不是暂存路径。
        Assert.StartsWith(Path.GetFullPath(outDir), result.StudentPdfPath!, StringComparison.Ordinal);
        Assert.Equal(3, Directory.GetFiles(outDir).Length);
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExportAll_ExistingFolder_KeepsUnrelatedFiles()
    {
        var outDir = Path.Combine(_root, "out");
        Directory.CreateDirectory(outDir);
        var unrelated = Path.Combine(outDir, "上学期成绩.xlsx");
        File.WriteAllBytes(unrelated, new byte[] { 1, 2, 3 });

        var result = PaperCraftExportService.ExportAll(DemoPaper(), Settings(), outDir, "阶段测验", Options());

        Assert.True(File.Exists(result.StudentPdfPath));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(unrelated));
        Assert.Equal(2, Directory.GetFiles(outDir).Length);
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExportAll_PublishFailsMidway_NothingIsPublishedAndExistingFilesSurvive()
    {
        var outDir = Path.Combine(_root, "out");
        Directory.CreateDirectory(outDir);
        var unrelated = Path.Combine(outDir, "上学期成绩.xlsx");
        File.WriteAllBytes(unrelated, new byte[] { 1, 2, 3 });

        // 第二件成品搬进目标时失败：第一件已经发布过，必须整批回滚，文件夹里不留半套成品。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), occurrence: 2);

        Assert.Throws<IOException>(() => PaperCraftExportService.ExportAll(
            DemoPaper(), Settings(docx: true, answerCard: true), outDir, "阶段测验", Options(fileSystem)));

        Assert.Equal(new[] { "上学期成绩.xlsx" }, Directory.GetFiles(outDir).Select(Path.GetFileName).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(unrelated));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExportAll_RefusesToOverwriteImportedSource_BeforeWritingAnything()
    {
        var outDir = Path.Combine(_root, "out");
        Directory.CreateDirectory(outDir);
        var source = Path.Combine(outDir, "阶段测验-考卷.pdf");
        File.WriteAllBytes(source, new byte[] { 7, 7, 7 });

        var error = Assert.Throws<PaperCraftException>(() => PaperCraftExportService.ExportAll(
            DemoPaper(source), Settings(), outDir, "阶段测验", Options()));

        Assert.Contains("导入的原始试卷文件", error.Message, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(source));
        Assert.Equal(new[] { "阶段测验-考卷.pdf" }, Directory.GetFiles(outDir).Select(Path.GetFileName).ToArray());
        AssertNoStagingLeftovers();
    }

    [Fact]
    public void ExportAll_PostLayout_ReadsStagedStudentPaperAndPublishesWithTheRest()
    {
        var outDir = Path.Combine(_root, "out");

        var result = PaperCraftExportService.ExportAll(
            DemoPaper(), Settings(postLayout: PrintPostLayout.TwoUp), outDir, "阶段测验", Options());

        Assert.True(File.Exists(result.StudentPdfPath));
        Assert.True(File.Exists(result.PostLayoutPdfPath));
        Assert.Equal("%PDF", File.ReadAllText(result.PostLayoutPdfPath!, Encoding.ASCII)[..4]);

        // 拼版工具的中间文件不许跟着成品进目标文件夹。
        Assert.Equal(2, Directory.GetFiles(outDir).Length);
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExportAll_ReExportOverExistingArtifacts_FailureKeepsPreviousExport()
    {
        var outDir = Path.Combine(_root, "out");
        var first = PaperCraftExportService.ExportAll(
            DemoPaper(), Settings(docx: true), outDir, "阶段测验", Options());
        var previousPdf = File.ReadAllBytes(first.StudentPdfPath!);
        var previousDocx = File.ReadAllBytes(first.StudentDocxPath!);

        // 第二次导出换了卷头，成品内容一定不同：这样「旧成品被换掉」与「回滚成功」才分得清。
        var revised = DemoPaper() with { MainTitle = "八年级物理阶段测验（修订版）" };

        // 第二件成品搬进目标时失败：第一件已经替换过旧成品，必须整批还原成上一次导出的样子。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), occurrence: 2);

        Assert.Throws<IOException>(() => PaperCraftExportService.ExportAll(
            revised, Settings(docx: true), outDir, "阶段测验", Options(fileSystem)));

        Assert.Equal(previousPdf, File.ReadAllBytes(first.StudentPdfPath!));
        Assert.Equal(previousDocx, File.ReadAllBytes(first.StudentDocxPath!));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void SavePdf_VerificationFails_NewTargetNeverAppears()
    {
        var target = Path.Combine(_root, "考卷.pdf");

        // 提交前的独占刷新失败（磁盘只读 / 暂存文件还被人握着）：目标一个字节都不该出现。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk));

        Assert.Throws<IOException>(() => ExamPaperPdfRenderer.SavePdf(
            target, DemoPaper(), Settings(), transactionOptions: Options(fileSystem)));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void SaveDocx_PublishFails_KeepsExistingTargetAndCleansStaging()
    {
        var target = Path.Combine(_root, "考卷.docx");
        var original = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(target, original);

        // 备份旧文件之后、原子替换那一步失败：必须把旧文件原样放回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "考卷.docx", occurrence: 1);

        Assert.Throws<IOException>(() => ExamPaperDocxExporter.SaveDocx(
            target, DemoPaper(), Settings(), transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void SaveAnswerCardPdf_CrashDuringPublish_OldTargetSurvivesAndRecoveryCleansBackup()
    {
        var target = Path.Combine(_root, "答题卡.pdf");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        // 进程「死」在原子替换那一步：替换没发生，旧文件必须还在。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "答题卡.pdf", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() => ExamAnswerCardGenerator.SaveAnswerCardPdf(
            target, DemoPaper(), new ExamHeaderConfig(), ExamAnswerCardStyle.ByPaperOrder,
            pdfDpi: 150, transactionOptions: Options(fileSystem)));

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
    public void SavePdf_SameTargetAlreadyInTransaction_IsRejected()
    {
        var target = Path.Combine(_root, "考卷.pdf");

        using (OutputTransaction.BeginFile(target, Options()))
        {
            var error = Assert.Throws<PaperCraftException>(() => ExamPaperPdfRenderer.SavePdf(
                target, DemoPaper(), Settings(), transactionOptions: Options()));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // 前一个事务结束后同一目标可以正常导出。
        ExamPaperPdfRenderer.SavePdf(target, DemoPaper(), Settings(), transactionOptions: Options());
        Assert.True(File.Exists(target));
    }
}
