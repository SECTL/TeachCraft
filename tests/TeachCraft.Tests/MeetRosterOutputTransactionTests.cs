using System.Text;
using ClosedXML.Excel;
using MeetRoster.Core.Export;
using MeetRoster.Core.Models;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 竞名四条导出（参赛手册 xlsx / 秩序册 PDF / 原表高亮 / 按班回写报名表）走本机输出事务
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
public sealed class MeetRosterOutputTransactionTests : IDisposable
{
    private readonly string _root;
    private readonly string _journal;

    public MeetRosterOutputTransactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "MeetRoster", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _journal = Path.Combine(_root, "journal");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private OutputTransactionOptions Options(IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = _journal };

    private void AssertNoStagingLeftovers() =>
        Assert.Empty(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

    private void AssertNoActiveJournalEntries() =>
        Assert.Empty(new OutputTransactionJournal(_journal).Scan().Entries);

    private static MeetProject Project(string? sourcePath = null)
    {
        var project = new MeetProject { Title = "示例中学田径运动会", SourcePath = sourcePath };
        var meetClass = new MeetClass { Name = "七年级1班", Group = "七年级" };
        meetClass.Athletes.Add(new Athlete { Name = "苏晚晴", Gender = "女子", IndividualEvent1 = "100米" });
        meetClass.Athletes.Add(new Athlete { Name = "陈屿", Gender = "男子", IndividualEvent1 = "200米" });
        project.Classes.Add(meetClass);
        return project;
    }

    /// <summary>「原表高亮」的底板：一张带「代表队名单」与七年级1班块的秩序册。</summary>
    private string CreateOrderBook()
    {
        var path = Path.Combine(_root, "秩序册.xlsx");
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("代表队名单");
        sheet.Cell(1, 1).Value = "示例中学田径运动会";
        sheet.Cell(3, 1).Value = "七年级 1班";
        sheet.Cell(4, 1).Value = "男子";
        sheet.Cell(4, 2).Value = 4001;
        sheet.Cell(4, 3).Value = "陈屿";
        workbook.SaveAs(path);
        return path;
    }

    /// <summary>按班回写用的报名表模板：「导入模板」页 + 第 7 行「姓名 / 性别」表头 + 第 8 行示例行。</summary>
    private string CreateRegistrationWorkbook(string fileName = "七年级1班运动会报名表.xlsx")
    {
        var path = Path.Combine(_root, fileName);
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("导入模板");
        sheet.Cell(2, 1).Value = "参赛单位";
        sheet.Cell(7, 1).Value = "姓名";
        sheet.Cell(7, 2).Value = "性别";
        sheet.Cell(8, 1).Value = "例：张三";
        workbook.SaveAs(path);
        return path;
    }

    private static MeetClass RegistrationClass(string sourcePath)
    {
        var meetClass = new MeetClass { Name = "七年级1班", Group = "七年级", SourcePath = sourcePath };
        meetClass.Athletes.Add(new Athlete { Name = "苏晚晴", Gender = "女子", IndividualEvent1 = "100米" });
        return meetClass;
    }

    [Fact]
    public void EveryExporter_PublishesThroughTransaction_LeavesNoStagingDirectory()
    {
        var source = CreateOrderBook();
        var project = Project(source);
        var exportOptions = new MeetExportOptions { ClassName = "七年级1班" };
        var options = Options();

        var workbook = Path.Combine(_root, "导出", "参赛手册.xlsx");
        MeetWorkbookExporter.Export(project, exportOptions, workbook, transactionOptions: options);
        Assert.True(new FileInfo(workbook).Length > 0);

        var pdf = Path.Combine(_root, "导出", "参赛手册.pdf");
        MeetPdfExporter.Export(project, exportOptions, pdf, transactionOptions: options);
        Assert.Equal("%PDF", File.ReadAllText(pdf, Encoding.ASCII)[..4]);

        var highlight = Path.Combine(_root, "导出", "原表高亮.xlsx");
        MeetOriginalWorkbookHighlighter.Export(project, exportOptions, highlight, transactionOptions: options);
        Assert.True(new FileInfo(highlight).Length > 0);

        var registration = RegistrationWorkbookExporter.Export(
            RegistrationClass(CreateRegistrationWorkbook()), Path.Combine(_root, "导出"));
        Assert.True(File.Exists(registration));

        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void WorkbookExport_PublishFails_KeepsExistingTargetAndCleansStaging()
    {
        var project = Project();
        var target = Path.Combine(_root, "参赛手册.xlsx");
        var original = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(target, original);

        // 备份旧文件之后、原子替换那一步失败：必须把旧文件原样放回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "参赛手册.xlsx", occurrence: 1);

        Assert.Throws<IOException>(() =>
            MeetWorkbookExporter.Export(project, new MeetExportOptions(), target, transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PdfExport_VerificationFails_NewTargetNeverAppears()
    {
        var project = Project();
        var target = Path.Combine(_root, "参赛手册.pdf");

        // 提交前的独占刷新失败（磁盘只读 / 暂存文件还被人握着）：目标一个字节都不该出现。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk));

        Assert.Throws<IOException>(() =>
            MeetPdfExporter.Export(project, new MeetExportOptions(), target, transactionOptions: Options(fileSystem)));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void OriginalHighlight_PublishFails_LeavesSourceAndExistingTargetUntouched()
    {
        var source = CreateOrderBook();
        var sourceBytes = File.ReadAllBytes(source);
        var project = Project(source);
        var target = Path.Combine(_root, "原表高亮.xlsx");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "原表高亮.xlsx", occurrence: 1);

        Assert.Throws<IOException>(() => MeetOriginalWorkbookHighlighter.Export(
            project, new MeetExportOptions { ClassName = "七年级1班" }, target,
            transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void WorkbookExport_CrashDuringPublish_OldTargetSurvivesAndRecoveryCleansBackup()
    {
        var project = Project();
        var target = Path.Combine(_root, "参赛手册.xlsx");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        // 进程「死」在原子替换那一步：替换没发生，旧文件必须还在。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "参赛手册.xlsx", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() =>
            MeetWorkbookExporter.Export(project, new MeetExportOptions(), target, transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Single(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

        fileSystem.ClearRules();
        var report = new OutputRecoveryStore(_journal, fileSystem).Recover();

        var item = Assert.Single(report.Items);
        Assert.Equal(OutputRecoveryAction.CleanedBackup, item.Action);
        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void WorkbookExport_SameTargetAlreadyInTransaction_IsRejected()
    {
        var project = Project();
        var target = Path.Combine(_root, "参赛手册.xlsx");

        using (OutputTransaction.BeginFile(target, Options()))
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                MeetWorkbookExporter.Export(project, new MeetExportOptions(), target, transactionOptions: Options()));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // 前一个事务结束后同一目标可以正常导出。
        MeetWorkbookExporter.Export(project, new MeetExportOptions(), target, transactionOptions: Options());
        Assert.True(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void RegistrationSave_WritesBackThroughTransaction_KeepsBackupAndNoTempFiles()
    {
        var source = CreateRegistrationWorkbook();
        var meetClass = RegistrationClass(source);

        var saved = RegistrationWorkbookExporter.Save(meetClass, Options());

        Assert.Equal(source, saved);
        Assert.True(File.Exists(source + ".bak"));
        Assert.False(File.Exists(source + ".saving.xlsx"));

        using var workbook = new XLWorkbook(source);
        var sheet = workbook.Worksheet("导入模板");
        Assert.Equal("七年级1班", sheet.Cell(2, 2).GetString());
        Assert.Equal("苏晚晴", sheet.Cell(9, 1).GetString());

        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void RegistrationSave_ReplaceFails_OriginalStaysIntact()
    {
        var source = CreateRegistrationWorkbook();
        var original = File.ReadAllBytes(source);
        var meetClass = RegistrationClass(source);

        // 成品已经完整写进暂存区，替换原文件那一步失败：原件必须一个字节都不动。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "运动会报名表.xlsx", occurrence: 1);

        var error = Assert.Throws<InvalidOperationException>(() =>
            RegistrationWorkbookExporter.Save(meetClass, Options(fileSystem)));

        Assert.Contains("替换原文件", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(source));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void RegistrationSave_SourceLockedByAnotherProgram_OriginalStaysIntact()
    {
        var source = CreateRegistrationWorkbook();
        var original = File.ReadAllBytes(source);
        var meetClass = RegistrationClass(source);

        // 老师正用 Excel 打开着报名表：读不出来就立刻失败，不重试、不留暂存区、不碰原件。
        using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                RegistrationWorkbookExporter.Save(meetClass, Options()));

            Assert.Contains("生成临时文件", error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.False(File.Exists(source + ".bak"));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }
}
