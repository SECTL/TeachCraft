using ClosedXML.Excel;
using RetryBook.Core.Models;
using TeachCraft.IO;

namespace RetryBook.Core.Export;

/// <summary>
/// 错题本 xlsx 导出：错题清单 / 按知识点统计 / 按学生统计 三张表。
/// 只读错题本与名单（可选），不改任何来源；输出路径走 <see cref="OutputPathGuard"/> 保护。
/// 学生列只写序号与学号（如提供名单映射），不写任何别的 PII。
/// </summary>
public static class RetryBookWorkbookExporter
{
    private static readonly string[] ListHeaders =
        ["序号", "学科", "知识点", "标签", "来源", "原文件", "页码", "关联学生", "状态", "备注"];
    private static readonly string[] KnowledgeHeaders = ["知识点", "错题数", "已掌握", "涉及学生数"];
    private static readonly string[] StudentHeaders = ["学生", "学号", "错题数", "已掌握"];

    /// <summary>
    /// 导出错题本。<paramref name="studentLabels"/> 是可选的「学生 Id → 显示名」映射（通常是名单库里的
    /// 序号 / 学号）；不传时学生列写「学生 #N」占位。
    /// </summary>
    public static string Export(
        WrongBook book,
        string outputPath,
        IReadOnlyDictionary<Guid, string>? studentLabels = null,
        IEnumerable<string>? protectedSources = null)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new RetryBookException("导出路径为空，无法写出错题清单。");

        var sources = (protectedSources ?? Array.Empty<string>())
            .Concat(book.Items.Select(i => i.SourcePath))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        OutputPathGuard.EnsureNotOverwritingSources(
            outputPath, sources, OutputTargetKind.File, OutputDirectoryMode.Merge, "错题来源文件");

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var workbook = new XLWorkbook();

        var list = CreateSheet(workbook, "错题清单", ListHeaders, [8, 12, 22, 22, 14, 28, 8, 26, 10, 30]);
        var row = 2;
        var seq = 1;
        foreach (var item in book.Items)
        {
            list.Cell(row, 1).Value = seq++;
            list.Cell(row, 2).Value = item.Subject;
            list.Cell(row, 3).Value = item.KnowledgePoint;
            list.Cell(row, 4).Value = string.Join(" / ", item.Tags);
            list.Cell(row, 5).Value = SourceLabel(item.SourceKind);
            list.Cell(row, 6).Value = Path.GetFileName(item.SourcePath);
            list.Cell(row, 7).Value = item.SourcePageNumber;
            list.Cell(row, 8).Value = StudentLabel(item.StudentIds, studentLabels);
            list.Cell(row, 9).Value = item.Mastered ? "已掌握" : "待重练";
            list.Cell(row, 10).Value = item.Note;
            row++;
        }

        var byKnowledge = CreateSheet(workbook, "按知识点统计", KnowledgeHeaders, [26, 10, 10, 12]);
        row = 2;
        foreach (var group in book.Items
                     .GroupBy(i => string.IsNullOrWhiteSpace(i.KnowledgePoint) ? "未分类知识点" : i.KnowledgePoint.Trim())
                     .OrderByDescending(g => g.Count()))
        {
            byKnowledge.Cell(row, 1).Value = group.Key;
            byKnowledge.Cell(row, 2).Value = group.Count();
            byKnowledge.Cell(row, 3).Value = group.Count(i => i.Mastered);
            byKnowledge.Cell(row, 4).Value = group.SelectMany(i => i.StudentIds).Distinct().Count();
            row++;
        }

        var byStudent = CreateSheet(workbook, "按学生统计", StudentHeaders, [20, 14, 10, 10]);
        row = 2;
        foreach (var group in book.Items
                     .SelectMany(i => i.StudentIds.Select(id => (StudentId: id, Item: i)))
                     .GroupBy(pair => pair.StudentId)
                     .OrderByDescending(g => g.Count()))
        {
            var label = studentLabels is not null && studentLabels.TryGetValue(group.Key, out var name)
                ? name
                : $"学生 #{group.Key.ToString("N")[..6]}";
            byStudent.Cell(row, 1).Value = label;
            byStudent.Cell(row, 2).Value = string.Empty;
            byStudent.Cell(row, 3).Value = group.Count();
            byStudent.Cell(row, 4).Value = group.Count(pair => pair.Item.Mastered);
            row++;
        }

        workbook.SaveAs(outputPath);
        return Path.GetFullPath(outputPath);
    }

    public static string SuggestedFileName(string bookName, string extension = ".xlsx")
    {
        var title = string.IsNullOrWhiteSpace(bookName) ? "错题本" : bookName.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
            title = title.Replace(invalid, '-');
        title = title.Trim().TrimEnd('.');
        if (title.Length == 0) title = "错题本";
        return title + extension;
    }

    private static string SourceLabel(WrongSourceKind kind) => kind switch
    {
        WrongSourceKind.HomeworkBatch => "辑册批次",
        WrongSourceKind.LocalImage => "本机图片",
        WrongSourceKind.LocalPdf => "本机 PDF",
        _ => "未知来源",
    };

    private static string StudentLabel(IReadOnlyList<Guid> ids, IReadOnlyDictionary<Guid, string>? labels)
    {
        if (ids.Count == 0) return "全班共性";
        return string.Join("、", ids.Select(id =>
            labels is not null && labels.TryGetValue(id, out var name) ? name : $"学生 #{id.ToString("N")[..6]}"));
    }

    private static IXLWorksheet CreateSheet(
        XLWorkbook workbook, string name, IReadOnlyList<string> headers, IReadOnlyList<double> widths)
    {
        var ws = workbook.Worksheets.Add(name);
        for (var i = 0; i < headers.Count; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromArgb(230, 230, 230);
            ws.Column(i + 1).Width = widths[i];
        }
        ws.SheetView.FreezeRows(1);
        return ws;
    }
}
