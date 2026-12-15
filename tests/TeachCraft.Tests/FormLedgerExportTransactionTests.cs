using System.Text;
using FormLedger.Core;
using FormLedger.Core.Export;
using FormLedger.Core.Models;
using FormLedger.Core.Templates;
using TeachCraft.IO;

namespace TeachCraft.Tests;

/// <summary>
/// 制式导出（xlsx / A4 PDF）走本机输出事务（<c>TeachCraft.IO.OutputTransaction</c>）的守护测试。
///
/// 要锁住的三条：
/// ① 正常导出后目标位置是完整成品，目录里不留暂存区；
/// ② 发布失败 / 校验失败时，目标位置原有的文件一个字节都不动，也没有半截成品；
/// ③ 进程在发布中途被杀时，旧文件仍在，遗留的暂存区能被启动恢复清掉。
///
/// 故障用 <see cref="FaultInjectingOutputFileSystem"/> 注入；事务日志目录指到临时目录，
/// 测试不碰真实的 <c>%LOCALAPPDATA%\TeachCraft\OutputTransactions</c>。
/// </summary>
public sealed class FormLedgerExportTransactionTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 9, 7);

    private readonly string _root;
    private readonly string _journal;

    public FormLedgerExportTransactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "TeachCraft.Tests", "FormLedger", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _journal = Path.Combine(_root, "journal");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static FormSheet Sheet()
    {
        var template = FormTemplateCatalog.Find("roster")
                        ?? throw new InvalidOperationException("缺少模板 roster");
        var roster = new FormRoster("八年级1班", new[]
        {
            FormStudent.Create("01", "苏晚晴", "女"),
            FormStudent.Create("02", "陈屿", "男"),
        });
        return FormSheetBuilder.Build(template, FormSheetBuilder.CreateDefault(template, Today), roster, Today);
    }

    private OutputTransactionOptions Options(IOutputFileSystem? fileSystem = null) =>
        new() { FileSystem = fileSystem, JournalDirectory = _journal };

    private void AssertNoStagingLeftovers() =>
        Assert.Empty(Directory.GetDirectories(_root, OutputTransactionPaths.StagingPrefix + "*"));

    private void AssertNoActiveJournalEntries() =>
        Assert.Empty(new OutputTransactionJournal(_journal).Scan().Entries);

    [Fact]
    public void BothExporters_PublishThroughTransaction_LeaveNoStagingDirectory()
    {
        var xlsx = Path.Combine(_root, "花名册.xlsx");
        FormExcelExporter.Export(Sheet(), xlsx, transactionOptions: Options());
        Assert.True(new FileInfo(xlsx).Length > 0);

        var pdf = Path.Combine(_root, "花名册.pdf");
        var returned = FormPdfRenderer.Export(Sheet(), pdf, transactionOptions: Options());
        Assert.Equal(Path.GetFullPath(pdf), returned);
        Assert.Equal("%PDF", File.ReadAllText(pdf, Encoding.ASCII)[..4]);

        // 导出目录里只剩两件成品，没有暂存区，也没有旧实现留下的 .tmp。
        Assert.Equal(2, Directory.GetFiles(_root).Length);
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PdfExport_PublishFails_KeepsExistingTargetAndCleansStaging()
    {
        var target = Path.Combine(_root, "花名册.pdf");
        var original = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(target, original);

        // 备份旧文件之后、原子替换那一步失败：必须把旧文件原样放回去。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.MoveFile), pathContains: "花名册.pdf", occurrence: 1);

        Assert.Throws<IOException>(() =>
            FormPdfRenderer.Export(Sheet(), target, transactionOptions: Options(fileSystem)));

        Assert.Equal(original, File.ReadAllBytes(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void ExcelExport_VerificationFails_NewTargetNeverAppears()
    {
        var target = Path.Combine(_root, "花名册.xlsx");

        // 提交前的独占刷新失败（磁盘只读 / 暂存文件还被人握着）：目标一个字节都不该出现。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.FailOn(nameof(IOutputFileSystem.FlushToDisk));

        Assert.Throws<IOException>(() =>
            FormExcelExporter.Export(Sheet(), target, transactionOptions: Options(fileSystem)));

        Assert.False(File.Exists(target));
        AssertNoStagingLeftovers();
        AssertNoActiveJournalEntries();
    }

    [Fact]
    public void PdfExport_CrashDuringPublish_OldTargetSurvivesAndRecoveryCleansBackup()
    {
        var target = Path.Combine(_root, "花名册.pdf");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        // 进程「死」在原子替换那一步：替换没发生，旧文件必须还在。
        var fileSystem = new FaultInjectingOutputFileSystem();
        fileSystem.CrashOn(nameof(IOutputFileSystem.MoveFile), pathContains: "花名册.pdf", occurrence: 1);

        Assert.Throws<SimulatedCrashException>(() =>
            FormPdfRenderer.Export(Sheet(), target, transactionOptions: Options(fileSystem)));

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
        var target = Path.Combine(_root, "花名册.xlsx");

        using (OutputTransaction.BeginFile(target, Options()))
        {
            var error = Assert.Throws<FormLedgerException>(() =>
                FormExcelExporter.Export(Sheet(), target, transactionOptions: Options()));

            Assert.Contains("正在进行另一次导出", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // 前一个事务结束后同一目标可以正常导出。
        FormExcelExporter.Export(Sheet(), target, transactionOptions: Options());
        Assert.True(File.Exists(target));
    }
}
