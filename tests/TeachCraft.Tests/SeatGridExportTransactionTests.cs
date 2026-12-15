using SeatGrid.Core;
using SeatGrid.Core.Exam;
using SeatGrid.Core.Export;
using SeatGrid.Core.Models;
using SeatGrid.Core.Rendering;
using SeatGrid.Core.Seating;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 归位六条导出（PNG / 打印 PDF / Excel / PPTX / 配置 / 考场桌贴）走本机输出事务
/// （<c>TeachCraft.IO.OutputTransaction</c>）的守护测试。
///
/// 要锁住的三条：
/// ① 正常导出后目标位置是完整文件，目录里不留暂存区；
/// ② 发布失败 / 校验失败时，目标位置原有的文件一个字节都不动，也没有半截成品；
/// ③ 进程在发布中途被杀时，旧文件仍在，遗留的暂存区能被启动恢复清掉。
///
/// 故障用 <see cref="FaultInjectingOutputFileSystem"/> 注入；事务日志目录指到临时目录，
/// 测试不碰真实的 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。
/// </summary>
public sealed class SeatGridExportTransactionTests : IDisposable
{
    private readonly string _root;
    private readonly string _journal;

    public SeatGridExportTransactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "SeatGrid", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _journal = Path.Combine(_root, "journal");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static (SeatChartDocument Document, Dictionary<SeatPosition, Student> Assignments, List<Student> Students)
        ChartFixture()
    {
        var settings = new SeatChartSettings
        {
            Title = "九年级六班座位表",
            Groups = 2,
            Rows = 2,
            Columns = 2,
        };
        var students = Enumerable.Range(0, 4).Select(i => new Student
        {
            Name = $"同学{i + 1}",
            Gender = i % 2 == 0 ? Gender.Male : Gender.Female,
        }).ToList();
        var assignments = SeatingEngine.Arrange(students, settings.GetLayout(), ArrangeMode.RosterOrder);
        var document = SeatChartComposer.Compose(settings, assignments, students.Count);
        return (document, assignments, students);
    }

    private static DeskStickerDocument StickerFixture()
    {
        var stickers = Enumerable.Range(0, 2)
            .Select(i => new DeskSticker($"同学{i + 1}", $"202600{i + 1}", i + 1, "九年级6班", "第 1 考场"))
            .ToList();
        return new DeskStickerDocument("考场桌贴", stickers, string.Empty);
    }

    private OutputTransactionOptions Options(IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = _journal };

    private void AssertNoStagingLeftovers() =>
        Assert.Empty(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

    private void AssertNoActiveJournalEntries() =>
        Assert.Empty(new OutputTransactionJournal(_journal).Scan().Entries);

    [Fact]
    public void EveryExporter_PublishesThroughTransaction_LeavesNoStagingDirectory()
    {
        var (document, assignments, students) = ChartFixture();
        var options = Options();

        var png = Path.Combine(_root, "seat.png");
        SeatChartRenderer.RenderPng(document, png, 1.0, options);
        Assert.True(new FileInfo(png).Length > 0);

        var pdf = Path.Combine(_root, "seat.pdf");
        SeatChartRenderer.RenderPdf(document, pdf, options);
        Assert.Equal("%PDF", File.ReadAllText(pdf, System.Text.Encoding.ASCII)[..4]);

        var excel = Path.Combine(_root, "seat.xlsx");
        SeatChartExcelExporter.ExportSeatChart(
            document, assignments, students, excel, string.Empty, transactionOptions: options);
        Assert.True(new FileInfo(excel).Length > 0);

        var pptx = Path.Combine(_root, "seat.pptx");
        SeatChartPptxExporter.Export(document, pptx, options);
        Assert.True(new FileInfo(pptx).Length > 0);

        var config = Path.Combine(_root, "seat-config.xlsx");
        SeatGridConfigIO.Export(config, document.Settings, students, assignments, transactionOptions: options);
        Assert.True(new FileInfo(config).Length > 0);

        var stickers = Path.Combine(_root, "stickers.pdf");
        var returned = DeskStickerPdfExporter.Export(
            StickerFixture(), new DeskStickerOptions { Columns = 3, Rows = 4 }, stickers, options);
        Assert.Equal(Path.GetFullPath(stickers), returned);
        Assert.Equal("%PDF", File.ReadAllText(stickers, System.Text.Encoding.ASCII)[..4]);

        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PngExport_PublishFails_KeepsExistingTargetAndCleansStaging()
    {
        var (document, _, _) = ChartFixture();
        var target = Path.Combine(_root, "seat.png");
        var original = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(target, original);

        // 备份旧文件之后、原子替换那一步失败：必须把旧文件原样放回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "seat.png", occurrence: 1);

        Assert.Throws<IOException>(() =>
            SeatChartRenderer.RenderPng(document, target, 1.0, Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ConfigExport_VerificationFails_NewTargetNeverAppears()
    {
        var (document, assignments, students) = ChartFixture();
        var target = Path.Combine(_root, "seat-config.xlsx");

        // 提交前的独占刷新失败（磁盘只读 / 暂存文件还被人握着）：目标一个字节都不该出现。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk));

        Assert.Throws<IOException>(() =>
            SeatGridConfigIO.Export(
                target, document.Settings, students, assignments, transactionOptions: Options(fileSystem)));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PngExport_CrashDuringPublish_OldTargetSurvivesAndRecoveryCleansBackup()
    {
        var (document, _, _) = ChartFixture();
        var target = Path.Combine(_root, "seat.png");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        // 进程「死」在原子替换那一步：替换没发生，旧文件必须还在。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "seat.png", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() =>
            SeatChartRenderer.RenderPng(document, target, 1.0, Options(fileSystem)));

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
    public void ExcelExport_SameTargetAlreadyInTransaction_IsRejected()
    {
        var (document, assignments, students) = ChartFixture();
        var target = Path.Combine(_root, "seat.xlsx");

        using (OutputTransaction.BeginFile(target, Options()))
        {
            var error = Assert.Throws<SeatGridException>(() =>
                SeatChartExcelExporter.ExportSeatChart(
                    document, assignments, students, target, string.Empty, transactionOptions: Options()));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // 前一个事务结束后同一目标可以正常导出。
        SeatChartExcelExporter.ExportSeatChart(
            document, assignments, students, target, string.Empty, transactionOptions: Options());
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void StickerExport_EmptyRoster_LeavesNothingBehind()
    {
        var target = Path.Combine(_root, "stickers.pdf");
        var document = new DeskStickerDocument("考场桌贴", Array.Empty<DeskSticker>(), string.Empty);

        Assert.Throws<SeatGridException>(() =>
            DeskStickerPdfExporter.Export(document, new DeskStickerOptions(), target, Options()));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExcelExport_TargetIsImportedRoster_IsRejectedAndRosterStaysIntact()
    {
        var (document, assignments, students) = ChartFixture();
        var source = Path.Combine(_root, "名单.xlsx");
        var original = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(source, original);

        // 导出目标就是导入的名单：必须在动任何文件之前拒绝，名单一个字节都不能动。
        var error = Assert.Throws<SeatGridException>(() =>
            SeatChartExcelExporter.ExportSeatChart(
                document, assignments, students, source, source, transactionOptions: Options()));

        Assert.Contains("不能覆盖", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(source));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PublishSucceeds_StagingCleanupFails_ReportsSuccessAndKeepsPublishedFile()
    {
        var (document, assignments, students) = ChartFixture();
        var target = Path.Combine(_root, "seat-config.xlsx");

        // 发布已经完成，只是暂存区删不掉（杀软 / 索引服务短暂占用）：成品是对的，
        // 不能报成导出失败——老师会以为没导出而重试，白白覆盖一遍。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(
            nameof(IOutputFileSystem.DeleteDirectory),
            pathContains: OutputTransactionPaths.StagingPrefix,
            occurrence: 1);

        SeatGridConfigIO.Export(
            target, document.Settings, students, assignments, transactionOptions: Options(fileSystem));

        Assert.True(new FileInfo(target).Length > 0);
        Assert.Single(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

        // 遗留暂存区不会卡住同一目标的下一次导出：Begin 会按事务记录把它清掉。
        SeatGridConfigIO.Export(
            target, document.Settings, students, assignments, transactionOptions: Options());
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PublishAndRollbackBothFail_ReportsWhichFileNeedsChecking()
    {
        var (document, assignments, students) = ChartFixture();
        var target = Path.Combine(_root, "seat-config.xlsx");
        var original = new byte[] { 7, 7, 7 };
        File.WriteAllBytes(target, original);

        // 原子替换失败、连「把备份放回去」也失败：必须说清楚有文件没能恢复原样、该核对哪个文件，
        // 而不是丢一句「请检查文件后重试」。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "seat-config.xlsx", occurrence: 1);
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "seat-config.xlsx", occurrence: 2);

        var error = Assert.Throws<SeatGridException>(() =>
            SeatGridConfigIO.Export(
                target, document.Settings, students, assignments, transactionOptions: Options(fileSystem)));

        Assert.Contains("没能恢复原样", error.Message, StringComparison.Ordinal);
        Assert.Contains(target, error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(target));
    }

    [Fact]
    public void BeginStageTransactionFailure_IsReportedAsBusinessError()
    {
        var (document, assignments, students) = ChartFixture();

        // 事务层自己拒绝的路径（暂存区是保留命名空间）：不能把 OutputTransactionException 原文抛给界面。
        var target = Path.Combine(_root, OutputTransactionPaths.StagingPrefix + "x", "seat-config.xlsx");

        var error = Assert.Throws<SeatGridException>(() =>
            SeatGridConfigIO.Export(
                target, document.Settings, students, assignments, transactionOptions: Options()));

        Assert.DoesNotContain(OutputTransactionPaths.StagingPrefix, error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
    }
}
