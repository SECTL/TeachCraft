using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using FormLedger.Core;
using FormLedger.Core.Export;
using FormLedger.Core.Models;
using FormLedger.Core.Templates;

namespace TeachCraft.Tests;

/// <summary>
/// 制式的 Excel 导出：成品交给老师继续维护，所以只核对结构（标题、表头、行列、
/// 打印设置）与输出保护，不核对公式——这里本来就不写公式。
/// 全部使用合成班级与姓名。
/// </summary>
public sealed class FormExcelExporterTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 9, 7); // 周一

    private static readonly string[] Names = ["苏晚晴", "陈屿", "许砚", "沈青禾", "陆明川", "叶临溪"];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "FormLedgerXlsx", Guid.NewGuid().ToString("N"));

    public FormExcelExporterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string P(string name) => Path.Combine(_root, name);

    private static FormRoster Roster(int count) => new(
        "八年级1班",
        Enumerable.Range(1, count)
            .Select(n => FormStudent.Create(n.ToString("00"), Names[(n - 1) % Names.Length], n % 2 == 0 ? "男" : "女"))
            .ToArray());

    private static FormSheet Build(
        string templateId,
        FormRoster? roster,
        Func<FormTemplateSettings, FormTemplateSettings>? configure = null)
    {
        var template = FormTemplateCatalog.Find(templateId)
                       ?? throw new InvalidOperationException($"缺少模板 {templateId}");
        var settings = FormSheetBuilder.CreateDefault(template, Today);
        if (configure is not null) settings = configure(settings);
        return FormSheetBuilder.Build(template, settings, roster, Today);
    }

    private static string ColumnLetter(int column)
    {
        var letters = string.Empty;
        while (column > 0)
        {
            column--;
            letters = (char)('A' + column % 26) + letters;
            column /= 26;
        }

        return letters;
    }

    private static string ReadZipEntry(string path, string entryName)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException($"工作簿里没有 {entryName}");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ----------------------------- 结构 -----------------------------

    [Fact]
    public void Export_WritesTitleSubtitleHeaderAndRows()
    {
        var sheet = Build("roster", Roster(3));
        var path = P("花名册.xlsx");

        FormExcelExporter.Export(sheet, path);

        Assert.True(File.Exists(path));
        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.Equal("八年级1班 花名册", ws.Name);

        // 标题与副标题整行合并。
        Assert.Equal("八年级1班 花名册", ws.Cell(1, 1).GetString());
        Assert.True(ws.Cell(1, 5).IsMerged());
        Assert.True(ws.Cell(1, 1).Style.Font.Bold);
        Assert.Equal(16, ws.Cell(1, 1).Style.Font.FontSize);
        Assert.Equal(sheet.Subtitle, ws.Cell(2, 1).GetString());
        Assert.True(ws.Cell(2, 5).IsMerged());

        // 表头行。
        var headers = new[] { "序号", "学号", "姓名", "性别", "备注" };
        for (var c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(FormExcelExporter.HeaderRow, c + 1);
            Assert.Equal(headers[c], cell.GetString());
            Assert.True(cell.Style.Font.Bold);
            Assert.Equal(XLColor.FromHtml("#F1EEE5"), cell.Style.Fill.BackgroundColor);
        }

        // 数据行：一人一行，顺序与名单一致。
        Assert.Equal("1", ws.Cell(4, 1).GetString());
        Assert.Equal("01", ws.Cell(4, 2).GetString());
        Assert.Equal("苏晚晴", ws.Cell(4, 3).GetString());
        Assert.Equal("女", ws.Cell(4, 4).GetString());
        Assert.Equal(string.Empty, ws.Cell(4, 5).GetString());
        Assert.Equal("陈屿", ws.Cell(5, 3).GetString());
        Assert.Equal("许砚", ws.Cell(6, 3).GetString());
        Assert.Equal(string.Empty, ws.Cell(7, 3).GetString());

        // 列宽与行高：列宽就是模板里的宽度，行高由像素换算成磅。
        Assert.Equal(6, ws.Column(1).Width, 3);
        Assert.Equal(22, ws.Column(5).Width, 3);
        Assert.Equal(44 * 72d / 96d, ws.Row(4).Height, 3);

        // 表格线：外框与内部分隔线都是细线，颜色统一。
        // OutsideBorder / InsideBorder 只有 setter，读回时要看单元格自己的四条边。
        var firstCell = ws.Cell(FormExcelExporter.FirstDataRow, 1);
        Assert.Equal(XLBorderStyleValues.Thin, firstCell.Style.Border.LeftBorder);
        Assert.Equal(XLBorderStyleValues.Thin, firstCell.Style.Border.RightBorder);
        Assert.Equal(XLColor.FromHtml("#CFC8B6"), firstCell.Style.Border.LeftBorderColor);

        var lastCell = ws.Cell(FormExcelExporter.FirstDataRow + sheet.RowCount - 1, sheet.ColumnCount);
        Assert.Equal(XLBorderStyleValues.Thin, lastCell.Style.Border.RightBorder);
        Assert.Equal(XLBorderStyleValues.Thin, lastCell.Style.Border.BottomBorder);

        var header = ws.Cell(FormExcelExporter.HeaderRow, 1);
        Assert.Equal(XLBorderStyleValues.Thin, header.Style.Border.TopBorder);
        Assert.Equal(XLBorderStyleValues.Thin, header.Style.Border.BottomBorder);

        // 冻结表头三行；打印时每页重复。
        Assert.Equal(FormExcelExporter.HeaderRow, ws.SheetView.SplitRow);
        Assert.Equal(XLPaperSize.A4Paper, ws.PageSetup.PaperSize);
        Assert.Equal(XLPageOrientation.Portrait, ws.PageSetup.PageOrientation);
        Assert.Equal(FormExcelExporter.TitleRow, ws.PageSetup.FirstRowToRepeatAtTop);
        Assert.Equal(FormExcelExporter.HeaderRow, ws.PageSetup.LastRowToRepeatAtTop);
        Assert.True(ws.PageSetup.CenterHorizontally);

        // 页脚按奇数页 / 偶数页 / 首页分别存放（GetText(AllPages) 恒为空串），三处都必须带页码。
        foreach (var occurrence in new[] { XLHFOccurrence.OddPages, XLHFOccurrence.EvenPages, XLHFOccurrence.FirstPage })
        {
            var footer = ws.PageSetup.Footer.Center.GetText(occurrence);
            Assert.Contains("第 ", footer);
            Assert.Contains("&P", footer);
            Assert.Contains("&N", footer);
        }

        // 页脚确实落进了工作表 XML。
        var sheetXml = ReadZipEntry(path, "xl/worksheets/sheet1.xml");
        Assert.Contains("oddFooter", sheetXml, StringComparison.Ordinal);
        Assert.Contains("&amp;P", sheetXml, StringComparison.Ordinal);

        // 打印区域只到数据末行：花名册没有说明行。
        Assert.Contains("$A$1:$E$6", ReadZipEntry(path, "xl/workbook.xml"));
    }

    [Fact]
    public void Export_NoteRowIsWrittenAndIncludedInPrintArea()
    {
        var sheet = Build("homework-log", Roster(3));
        Assert.NotNull(sheet.Note);

        var path = P("作业登记表.xlsx");
        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        // 数据到第 6 行，说明在第 8 行（中间空一行），打印区域必须把说明带上。
        Assert.Equal(sheet.Note, ws.Cell(8, 1).GetString());
        Assert.True(ws.Cell(8, 14).IsMerged());
        Assert.Contains("$A$1:$N$8", ReadZipEntry(path, "xl/workbook.xml"));
    }

    [Fact]
    public void Export_MediumTableIsLandscapeAndFitsOnePageWide()
    {
        var sheet = Build("homework-log", Roster(3));
        Assert.Equal(14, sheet.ColumnCount);

        var path = P("作业登记表.xlsx");
        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.Equal(XLPageOrientation.Landscape, ws.PageSetup.PageOrientation);
        Assert.Equal(1, ws.PageSetup.PagesWide);

        // 10 个日期列的表头原样写出。
        Assert.Equal("09-07", ws.Cell(FormExcelExporter.HeaderRow, 4).GetString());
        Assert.Equal("09-18", ws.Cell(FormExcelExporter.HeaderRow, 13).GetString());
    }

    [Fact]
    public void Export_WideTablePrintsAtFullSizeAndRepeatsIdentityColumns()
    {
        // PDF 会按列拆组并重复序号 / 学号 / 姓名；Excel 的对应做法是原大打印 + 左侧重复这三列。
        // 超过一页宽也不压进一页：那会缩得格子太小，写不下字。
        var sheet = Build("score-log", Roster(3), s => s with { SpanCount = 30 });
        Assert.Equal(34, sheet.ColumnCount);

        var decision = FormPdfRenderer.DecideLayout(sheet);
        Assert.True(decision.Split);
        Assert.Equal(3, decision.RepeatColumns);

        var path = P("成绩登记表.xlsx");
        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.Equal(XLPageOrientation.Landscape, ws.PageSetup.PageOrientation);
        Assert.Equal(100, ws.PageSetup.Scale);
        Assert.Equal(1, ws.PageSetup.FirstColumnToRepeatAtLeft);
        Assert.Equal(3, ws.PageSetup.LastColumnToRepeatAtLeft);
        Assert.Equal("第1次", ws.Cell(FormExcelExporter.HeaderRow, 4).GetString());
        Assert.Equal("第30次", ws.Cell(FormExcelExporter.HeaderRow, 33).GetString());

        // 行标题与左侧重复列写进同一个 Print_Titles 定义名。
        // ClosedXML 写出的列标题不带 $（形如「表名!A:C,表名!1:3」），所以按实际格式断言。
        var workbookXml = ReadZipEntry(path, "xl/workbook.xml");
        Assert.Contains("Print_Titles", workbookXml, StringComparison.Ordinal);
        Assert.Contains("A:C", workbookXml, StringComparison.Ordinal);
        Assert.Contains("1:3", workbookXml, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_SlightlyWideTableFitsOnePageWideInsteadOfSplitting()
    {
        // PDF 缩到八成放进一页；Excel 用「调整为 1 页宽」达到同一个目的（只会缩小，不会放大）。
        var sheet = Build("homework-log", Roster(3), s => s with
        {
            SpanCount = 20,
            Columns = new[]
            {
                new FormColumn("index", "序号", FormColumnKind.Index, 6),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField),
                new FormColumn("span", "日期", FormColumnKind.Date, 7),
                new FormColumn("note", "备注", FormColumnKind.Blank, 20),
            },
        });

        var decision = FormPdfRenderer.DecideLayout(sheet);
        Assert.False(decision.Split);
        Assert.Equal(FormPdfRenderer.MinScale, decision.Scale);

        var path = P("作业登记表-20列.xlsx");
        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.Equal(XLPageOrientation.Landscape, ws.PageSetup.PageOrientation);
        Assert.Equal(1, ws.PageSetup.PagesWide);
        Assert.Equal(0, ws.PageSetup.FirstColumnToRepeatAtLeft);
    }

    [Fact]
    public void Export_ExcelAndPdfAgreeOnOrientationAndSplit()
    {
        var cases = new (string Template, int Span, int Students)[]
        {
            ("roster", 0, 3),
            ("homework-log", 10, 45),
            ("homework-log", 60, 45),
            ("score-log", 30, 12),
            ("leave-log", 0, 0),
        };

        foreach (var (templateId, span, students) in cases)
        {
            var sheet = Build(templateId, students > 0 ? Roster(students) : null,
                s => span > 0 ? s with { SpanCount = span } : s);

            var decision = FormPdfRenderer.DecideLayout(sheet);
            var plan = FormPdfRenderer.Plan(sheet);
            Assert.Equal(decision.Orientation, plan.Orientation);
            Assert.Equal(decision.Split, plan.ColumnGroupCount > 1);

            var path = P($"{templateId}-{span}-{students}.xlsx");
            FormExcelExporter.Export(sheet, path);

            using var workbook = new XLWorkbook(path);
            var ws = Assert.Single(workbook.Worksheets);
            var expected = decision.Orientation == FormPageOrientation.Landscape
                ? XLPageOrientation.Landscape
                : XLPageOrientation.Portrait;
            Assert.Equal(expected, ws.PageSetup.PageOrientation);
            Assert.Equal(decision.Split, ws.PageSetup.Scale == 100);
        }
    }

    [Fact]
    public void Export_BlankRowsAreWrittenAsEmptyCells()
    {
        var sheet = Build("roster", Roster(2), s => s with { BlankRows = 2 });
        var path = P("花名册.xlsx");

        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.Equal("苏晚晴", ws.Cell(4, 3).GetString());
        Assert.Equal("陈屿", ws.Cell(5, 3).GetString());
        for (var row = 6; row <= 7; row++)
            for (var c = 1; c <= 5; c++)
                Assert.Equal(string.Empty, ws.Cell(row, c).GetString());
    }

    [Fact]
    public void Export_SingleColumnSheetSkipsMerge()
    {
        // 列被删到只剩一列时，标题与说明没有可合并的范围：合并 1×1 会让读取它的工具报错。
        var sheet = new FormSheet(
            "单列表",
            "副标题",
            "一行说明。",
            new[] { new FormSheetColumn("姓名", 10, FormColumnKind.RosterField, FormColumn.NameField) },
            new[] { new FormSheetRow(new[] { "苏晚晴" }, false) },
            44);
        var path = P("单列表.xlsx");

        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.Equal("单列表", ws.Cell(1, 1).GetString());
        Assert.False(ws.Cell(1, 1).IsMerged());
        Assert.Equal("苏晚晴", ws.Cell(4, 1).GetString());
        Assert.Equal("一行说明。", ws.Cell(6, 1).GetString());
        Assert.False(ws.Cell(6, 1).IsMerged());
        Assert.Contains("$A$1:$A$6", ReadZipEntry(path, "xl/workbook.xml"));
    }

    [Fact]
    public void Export_WritesNoFormulasAndLocksNothing()
    {
        // 成品交给老师继续维护：不写公式、不保护工作表。
        var sheet = Build("group-points", Roster(4));
        var path = P("小组积分表.xlsx");

        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);

        Assert.False(ws.IsProtected);
        Assert.DoesNotContain("<f>", ReadZipEntry(path, "xl/worksheets/sheet1.xml"), StringComparison.Ordinal);
    }

    // ----------------------------- 输出保护 -----------------------------

    [Fact]
    public void Export_RefusesToOverwriteRosterSource()
    {
        var source = P("名单.xlsx");
        File.WriteAllText(source, "x");
        var sheet = Build("roster", Roster(2));

        var error = Assert.Throws<FormLedgerException>(() => FormExcelExporter.Export(sheet, source, new[] { source }));
        Assert.Contains("导入的名单文件", error.Message);
        Assert.Equal("x", File.ReadAllText(source));

        // 路径不同但归一化后相同（大小写、相对路径）同样拒绝。
        var same = Assert.Throws<FormLedgerException>(() =>
            FormExcelExporter.Export(sheet, Path.Combine(_root, ".", "名单.xlsx"), new[] { source }));
        Assert.Contains("导入的名单文件", same.Message);

        var other = P("花名册.xlsx");
        FormExcelExporter.Export(sheet, other, new[] { source });
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Export_EmptyPath_IsRejected()
    {
        var sheet = Build("roster", Roster(2));
        Assert.Throws<FormLedgerException>(() => FormExcelExporter.Export(sheet, "   "));
    }

    [Fact]
    public void Export_CreatesMissingDirectoryAndOverwritesExistingOutput()
    {
        var sheet = Build("roster", Roster(2));
        var path = Path.Combine(_root, "子目录", "花名册.xlsx");

        FormExcelExporter.Export(sheet, path);
        Assert.True(File.Exists(path));

        var again = Build("roster", Roster(3));
        FormExcelExporter.Export(again, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);
        Assert.Equal("许砚", ws.Cell(6, 3).GetString());
    }

    // ----------------------------- 工作表名 -----------------------------

    [Theory]
    [InlineData("八年级1班 花名册", "八年级1班 花名册")]
    [InlineData("  八年级1班 花名册  ", "八年级1班 花名册")]
    [InlineData("八年级1班: 花名册/名单", "八年级1班 花名册 名单")]
    [InlineData("a?b*c[d]e", "a b c d e")]
    [InlineData("'引号'", "引号")]
    [InlineData(null, "表格")]
    [InlineData("   ", "表格")]
    [InlineData("///", "表格")]
    public void SanitizeSheetName_RemovesCharactersExcelRejects(string? title, string expected)
    {
        Assert.Equal(expected, FormExcelExporter.SanitizeSheetName(title));
    }

    [Fact]
    public void SanitizeSheetName_TruncatesToThirtyOneCharacters()
    {
        var name = FormExcelExporter.SanitizeSheetName(new string('表', 40));
        Assert.Equal(31, name.Length);
        Assert.Equal(new string('表', 31), name);

        // 截断后恰好落在单引号上：收尾的单引号同样要去掉。
        var quoted = FormExcelExporter.SanitizeSheetName(new string('表', 30) + "'" + new string('格', 10));
        Assert.Equal(30, quoted.Length);
        Assert.DoesNotContain("'", quoted);
    }

    [Fact]
    public void Export_TitleWithInvalidCharactersStillProducesAValidWorkbook()
    {
        var sheet = Build("roster", Roster(2), s => s with { Title = "八年级1班: 花名册/名单? [试行]" });
        var path = P("花名册.xlsx");

        FormExcelExporter.Export(sheet, path);

        using var workbook = new XLWorkbook(path);
        var ws = Assert.Single(workbook.Worksheets);
        Assert.Equal("八年级1班 花名册 名单 试行", ws.Name);
        Assert.Equal("八年级1班: 花名册/名单? [试行]", ws.Cell(1, 1).GetString());
    }
}
