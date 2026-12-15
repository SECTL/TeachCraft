using System.Text;
using ClosedXML.Excel;
using FormLedger.Core;
using FormLedger.Core.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 制式的名单入口：文件（xlsx / xls / csv，带不带表头都认，识别直接复用归位）与粘贴文本。
/// 全部使用合成班级与姓名，临时文件在测试结束即删除。
/// </summary>
public sealed class FormRosterImporterTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "FormLedgerRoster", Guid.NewGuid().ToString("N"));

    public FormRosterImporterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string P(string name) => Path.Combine(_root, name);

    private string MakeXlsx(string fileName, string sheetName, string[]? headers, object?[][] rows)
    {
        var path = P(fileName);
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet(sheetName);
        var row = 1;

        if (headers is not null)
        {
            for (var c = 0; c < headers.Length; c++) sheet.Cell(row, c + 1).Value = headers[c];
            row++;
        }

        foreach (var line in rows)
        {
            for (var c = 0; c < line.Length; c++)
            {
                if (line[c] is not { } value) continue;
                var cell = sheet.Cell(row, c + 1);
                switch (value)
                {
                    case int i: cell.Value = i; break;
                    case double d: cell.Value = d; break;
                    default: cell.Value = value.ToString() ?? string.Empty; break;
                }
            }

            row++;
        }

        workbook.SaveAs(path);
        return path;
    }

    private string MakeCsv(string fileName, string content)
    {
        var path = P(fileName);
        File.WriteAllText(path, content, new UTF8Encoding(true));
        return path;
    }

    // ----------------------------- 文件 -----------------------------

    [Fact]
    public void ImportFile_HeaderedXlsx_ReadsNumberNameGenderAndGroup()
    {
        var path = MakeXlsx("八年级1班.xlsx", "名单", ["序号", "学号", "姓名", "性别", "小组"], [
            [1, "01", "苏晚晴", "女", "第一组"],
            [2, "02", "陈屿", "男", "第一组"],
        ]);

        var result = FormRosterImporter.ImportFile(path);

        Assert.Equal("八年级1班", result.Roster.ClassName);
        Assert.Equal(path, result.Roster.SourcePath);
        Assert.Equal(2, result.Roster.Students.Count);
        Assert.Equal(new[] { "01", "02" }, result.Roster.Students.Select(s => s.Number).ToArray());
        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "女", "男" }, result.Roster.Students.Select(s => s.Gender).ToArray());
        Assert.Equal(new[] { "第一组", "第一组" }, result.Roster.Students.Select(s => s.Group).ToArray());
        Assert.Equal(new[] { "第一组" }, result.Roster.Groups.ToArray());
        Assert.All(result.Roster.Students, s => Assert.NotEqual(Guid.Empty, s.Id));
    }

    [Fact]
    public void ImportFile_HeaderlessCsv_ReadsNamesAndSaysNumbersAreMissing()
    {
        var path = MakeCsv("九年级2班.csv", "苏晚晴\n陈屿\n许砚\n");

        var result = FormRosterImporter.ImportFile(path);

        Assert.Equal("九年级2班", result.Roster.ClassName);
        Assert.Equal(new[] { "苏晚晴", "陈屿", "许砚" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.All(result.Roster.Students, s =>
        {
            Assert.Equal(string.Empty, s.Number);
            Assert.Equal(string.Empty, s.Gender);
            Assert.Equal(string.Empty, s.Group);
        });

        // 没有学号必须说出来：花名册会因此少一列，老师需要知道原因。
        Assert.Contains(result.Warnings, w => w.Contains("没有识别到学号", StringComparison.Ordinal));
    }

    [Fact]
    public void ImportFile_ExplicitClassNameWinsOverFileName()
    {
        var path = MakeCsv("导出名单.csv", "苏晚晴\n陈屿\n");
        var result = FormRosterImporter.ImportFile(path, "  八年级1班  ");
        Assert.Equal("八年级1班", result.Roster.ClassName);
    }

    [Fact]
    public void ImportFile_UnknownGenderBecomesEmpty()
    {
        var path = MakeXlsx("名单.xlsx", "名单", ["姓名", "性别"], [
            ["苏晚晴", "女"],
            ["陈屿", "未知"],
        ]);

        var result = FormRosterImporter.ImportFile(path);

        Assert.Equal(new[] { "女", "" }, result.Roster.Students.Select(s => s.Gender).ToArray());
    }

    [Fact]
    public void ImportFile_DuplicateNamesAreKeptWithWarning()
    {
        var path = MakeXlsx("名单.xlsx", "名单", ["学号", "姓名"], [
            ["01", "苏晚晴"],
            ["02", "苏晚晴"],
        ]);

        var result = FormRosterImporter.ImportFile(path);

        Assert.Equal(2, result.Roster.Students.Count);
        Assert.Contains(result.Warnings, w => w.Contains("重名", StringComparison.Ordinal));
    }

    [Fact]
    public void ImportFile_MissingFile_FailsWithReadableMessage()
    {
        var error = Assert.Throws<FormLedgerException>(() => FormRosterImporter.ImportFile(P("不存在.xlsx")));
        Assert.Contains("找不到名单文件", error.Message);
        Assert.Equal(error.Message, error.UserFacingMessage);
    }

    [Fact]
    public void ImportFile_UnsupportedExtension_FailsWithReadableMessage()
    {
        var path = P("名单.txt");
        File.WriteAllText(path, "苏晚晴\n陈屿\n");

        var error = Assert.Throws<FormLedgerException>(() => FormRosterImporter.ImportFile(path));
        Assert.Contains("只支持 .xlsx、.xls 和 .csv 格式", error.Message);
    }

    [Fact]
    public void ImportFile_NoNamesFound_FailsWithReadableMessage()
    {
        var path = MakeXlsx("空名单.xlsx", "名单", ["学号", "姓名"], []);

        var error = Assert.Throws<FormLedgerException>(() => FormRosterImporter.ImportFile(path));
        Assert.Contains("没有在文件里找到学生姓名", error.Message);
        Assert.DoesNotContain("Exception", error.Message);
    }

    [Fact]
    public void ImportFile_CorruptFile_FailsWithoutLeakingExceptionText()
    {
        var path = P("损坏.xlsx");
        File.WriteAllText(path, "这不是一个工作簿");

        var error = Assert.Throws<FormLedgerException>(() => FormRosterImporter.ImportFile(path));
        Assert.DoesNotContain("Exception", error.Message);
        Assert.DoesNotContain("   at ", error.Message);
        Assert.True(
            error.Message.Contains("读取这份名单失败", StringComparison.Ordinal)
            || error.Message.Contains("没有在文件里找到学生姓名", StringComparison.Ordinal),
            $"损坏文件的报错应是中文说明，实际为：{error.Message}");
    }

    // ----------------------------- 粘贴 -----------------------------

    [Fact]
    public void ParseText_NumberAndNameSeparatedBySpace()
    {
        var result = FormRosterImporter.ParseText("01 苏晚晴\n02 陈屿\n03 许砚\n", "八年级1班");

        Assert.Equal("八年级1班", result.Roster.ClassName);
        Assert.Equal(3, result.Roster.Students.Count);
        Assert.Equal(new[] { "01", "02", "03" }, result.Roster.Students.Select(s => s.Number).ToArray());
        Assert.Equal(new[] { "苏晚晴", "陈屿", "许砚" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Empty(result.Warnings);
        Assert.Null(result.Roster.SourcePath);
    }

    [Fact]
    public void ParseText_NameOnly()
    {
        var result = FormRosterImporter.ParseText("苏晚晴\n陈屿", "八年级1班");

        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.All(result.Roster.Students, s => Assert.Equal(string.Empty, s.Number));
    }

    [Theory]
    [InlineData("Tom Smith", "", "Tom Smith")]
    [InlineData("01 Tom Smith", "01", "Tom Smith")]
    [InlineData("20260101 Tom Smith", "20260101", "Tom Smith")]
    public void ParseText_EnglishNamesKeepTheirSpaces(string line, string number, string name)
    {
        var result = FormRosterImporter.ParseText(line, "八年级1班");

        var student = Assert.Single(result.Roster.Students);
        Assert.Equal(number, student.Number);
        Assert.Equal(name, student.Name);
    }

    [Fact]
    public void ParseText_ChineseClassNameIsNotMistakenForNumber()
    {
        // 「2026级1班」带数字但含汉字：它不是学号，后面的才是姓名。
        var result = FormRosterImporter.ParseText("2026级1班 张三", "八年级1班");

        var student = Assert.Single(result.Roster.Students);
        Assert.Equal(string.Empty, student.Number);
        Assert.Equal("2026级1班 张三", student.Name);
    }

    [Fact]
    public void ParseText_CommaSeparatedWithGenderAndGroup()
    {
        var result = FormRosterImporter.ParseText(
            "01,苏晚晴,女,第一组\n02,陈屿,男,第二组\n", "八年级1班");

        Assert.Equal(new[] { "01", "02" }, result.Roster.Students.Select(s => s.Number).ToArray());
        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "女", "男" }, result.Roster.Students.Select(s => s.Gender).ToArray());
        Assert.Equal(new[] { "第一组", "第二组" }, result.Roster.Students.Select(s => s.Group).ToArray());
    }

    [Fact]
    public void ParseText_FullWidthCommaAndTabsAreAccepted()
    {
        var fullWidth = FormRosterImporter.ParseText("01，苏晚晴，女", "八年级1班");
        Assert.Equal("苏晚晴", Assert.Single(fullWidth.Roster.Students).Name);
        Assert.Equal("女", fullWidth.Roster.Students[0].Gender);

        var tabs = FormRosterImporter.ParseText("01\t苏晚晴\t女\t第一组", "八年级1班");
        Assert.Equal("苏晚晴", Assert.Single(tabs.Roster.Students).Name);
        Assert.Equal("第一组", tabs.Roster.Students[0].Group);
    }

    [Fact]
    public void ParseText_NameWithTrailingGender()
    {
        var comma = FormRosterImporter.ParseText("苏晚晴,女\n陈屿,男", "八年级1班");
        Assert.Equal(new[] { "苏晚晴", "陈屿" }, comma.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "女", "男" }, comma.Roster.Students.Select(s => s.Gender).ToArray());
        Assert.All(comma.Roster.Students, s => Assert.Equal(string.Empty, s.Number));

        var spaced = FormRosterImporter.ParseText("01 苏晚晴 女\n02 陈屿 男", "八年级1班");
        Assert.Equal(new[] { "01", "02" }, spaced.Roster.Students.Select(s => s.Number).ToArray());
        Assert.Equal(new[] { "苏晚晴", "陈屿" }, spaced.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "女", "男" }, spaced.Roster.Students.Select(s => s.Gender).ToArray());

        var nameOnly = FormRosterImporter.ParseText("苏晚晴 女", "八年级1班");
        Assert.Equal("苏晚晴", Assert.Single(nameOnly.Roster.Students).Name);
        Assert.Equal("女", nameOnly.Roster.Students[0].Gender);
    }

    [Fact]
    public void ParseText_HeaderRowIsRecognizedAndMapped()
    {
        var result = FormRosterImporter.ParseText(
            "学号,姓名,性别,小组\n01,苏晚晴,女,第一组\n02,陈屿,男,第二组", "八年级1班");

        Assert.Equal(2, result.Roster.Students.Count);
        Assert.Equal(new[] { "01", "02" }, result.Roster.Students.Select(s => s.Number).ToArray());
        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "女", "男" }, result.Roster.Students.Select(s => s.Gender).ToArray());
        Assert.Equal(new[] { "第一组", "第二组" }, result.Roster.Students.Select(s => s.Group).ToArray());
    }

    [Fact]
    public void ParseText_HeaderWithUnknownColumnsStillMapsName()
    {
        // 「序号,班级,姓名」：班级列认不出就忽略，不能因此把「八年级1班」当成姓名。
        var result = FormRosterImporter.ParseText(
            "序号,班级,姓名\n1,八年级1班,苏晚晴\n2,八年级1班,陈屿", "八年级1班");

        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "1", "2" }, result.Roster.Students.Select(s => s.Number).ToArray());
    }

    [Fact]
    public void ParseText_HeaderSeparatedBySpaces()
    {
        var result = FormRosterImporter.ParseText("学号 姓名\n01 苏晚晴\n02 陈屿", "八年级1班");

        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "01", "02" }, result.Roster.Students.Select(s => s.Number).ToArray());
    }

    [Fact]
    public void ParseText_ThreeColumnsUseThirdAsGenderOrGroup()
    {
        var gender = FormRosterImporter.ParseText("01,苏晚晴,女", "八年级1班");
        Assert.Equal("女", Assert.Single(gender.Roster.Students).Gender);
        Assert.Equal(string.Empty, gender.Roster.Students[0].Group);

        var group = FormRosterImporter.ParseText("01,苏晚晴,第一组", "八年级1班");
        Assert.Equal(string.Empty, Assert.Single(group.Roster.Students).Gender);
        Assert.Equal("第一组", group.Roster.Students[0].Group);
    }

    [Fact]
    public void ParseText_SkipsBlankLinesAndRowsWithoutName()
    {
        var result = FormRosterImporter.ParseText(
            "01,苏晚晴\n\n02,\n03,陈屿\n", "八年级1班");

        Assert.Equal(new[] { "苏晚晴", "陈屿" }, result.Roster.Students.Select(s => s.Name).ToArray());
        Assert.Contains(result.Warnings, w => w.Contains("第 3 行没有姓名", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseText_DigitOnlyAndGenderOnlyLinesAreNotNames()
    {
        var result = FormRosterImporter.ParseText("20260101\n男\n苏晚晴", "八年级1班");

        Assert.Equal("苏晚晴", Assert.Single(result.Roster.Students).Name);
        Assert.Equal(2, result.Warnings.Count(w => w.Contains("没有姓名", StringComparison.Ordinal)));
    }

    [Fact]
    public void ParseText_AllRowsSkipped_FailsWithActionableMessage()
    {
        var error = Assert.Throws<FormLedgerException>(() =>
            FormRosterImporter.ParseText("八年级1班,01,苏晚晴\n八年级1班,02,陈屿", "八年级1班"));

        Assert.Contains("每一行都被跳过了", error.Message);
        Assert.Contains("列名", error.Message);
    }

    [Fact]
    public void ParseText_DuplicatesAreKeptWithWarnings()
    {
        var result = FormRosterImporter.ParseText("01,苏晚晴\n02,苏晚晴\n01,陈屿", "八年级1班");

        Assert.Equal(3, result.Roster.Students.Count);
        Assert.Contains(result.Warnings, w => w.Contains("学号「01」重复", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("姓名「苏晚晴」重复", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseText_EmptyTextReturnsEmptyRoster()
    {
        var result = FormRosterImporter.ParseText("   ", " 八年级1班 ");

        Assert.Empty(result.Roster.Students);
        Assert.Equal("八年级1班", result.Roster.ClassName);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ParseText_TrimsValues()
    {
        var result = FormRosterImporter.ParseText("  01 ,  苏晚晴  , 女 ", "八年级1班");

        var student = Assert.Single(result.Roster.Students);
        Assert.Equal("01", student.Number);
        Assert.Equal("苏晚晴", student.Name);
        Assert.Equal("女", student.Gender);
    }
}
