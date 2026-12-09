using System.Globalization;
using ClosedXML.Excel;

namespace TeachCraft.PerfBench.Corpus;

public static class GradeStripCorpus
{
    private static readonly string[] Surnames = ["沈", "陆", "程", "顾", "苏", "陈", "林", "叶", "温", "裴"];
    private static readonly string[] GivenNames = ["青禾", "明川", "知微", "望舒", "清和", "叙白", "听澜", "若初", "既明", "照野"];
    private static readonly string[] SubjectPool = ["语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史", "地理", "体育"];

    public static string WriteGradeSheet(string directory, int students = 3000, int subjects = 10, int classes = 20)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "PerfGradeSheet.xlsx");
        var names = Surnames.SelectMany(s => GivenNames.Select(g => s + g)).ToArray();
        var random = new Random(20261110 + students);

        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("全科成绩汇总");

        sheet.Cell(1, 1).Value = "考号";
        sheet.Cell(1, 2).Value = "姓名";
        sheet.Cell(1, 3).Value = "班级";
        for (var s = 0; s < subjects; s++)
            sheet.Cell(1, 4 + s).Value = SubjectPool[s];

        for (var i = 0; i < students; i++)
        {
            var row = i + 2;
            var classIndex = (int)((long)i * classes / students) + 1;
            sheet.Cell(row, 1).Value = (2026010001 + i).ToString(CultureInfo.InvariantCulture);
            sheet.Cell(row, 2).Value = names[i % names.Length];
            sheet.Cell(row, 3).Value = $"九年级{classIndex.ToString(CultureInfo.InvariantCulture)}班";

            for (var s = 0; s < subjects; s++)
            {
                if (random.Next(100) < 2) continue;
                sheet.Cell(row, 4 + s).Value = random.Next(0, 101);
            }
        }

        workbook.SaveAs(path);
        return path;
    }
}
