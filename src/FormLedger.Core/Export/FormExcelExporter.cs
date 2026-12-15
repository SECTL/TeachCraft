using ClosedXML.Excel;
using FormLedger.Core.Models;
using TeachCraft.IO;

namespace FormLedger.Core.Export;

/// <summary>
/// 导出 Excel。成品交给老师继续维护，所以这里不做公式、不锁单元格、不保护工作表；
/// 只保证标题与表头在打印时每页重复、列宽按版面比例分配。
/// </summary>
public static class FormExcelExporter
{
    public const int TitleRow = 1;
    public const int SubtitleRow = 2;
    public const int HeaderRow = 3;
    public const int FirstDataRow = 4;

    /// <summary>列宽下限：再窄的列印出来也看不清字。</summary>
    public const double MinColumnWidth = 5;

    /// <summary>
    /// 把表格导出为 xlsx。
    /// <para>
    /// 输出走本机输出事务：工作簿先写进目标同目录的暂存区，整本写完才原子替换目标，
    /// 中途失败不会留下半本 Excel，也不会破坏目标位置原有的文件。
    /// <paramref name="transactionOptions"/> 仅供测试与故障演练注入文件系统 / 事务日志目录。
    /// </para>
    /// </summary>
    public static void Export(
        FormSheet sheet,
        string path,
        IEnumerable<string>? protectedSources = null,
        OutputTransactionOptions? transactionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        if (string.IsNullOrWhiteSpace(path))
            throw new FormLedgerException("输出文件路径为空，无法导出。");

        FormPathGuard.EnsureNotOverwritingSources(path, protectedSources, "导入的名单文件");

        AtomicExport.Write(
            path,
            protectedSources,
            staged =>
            {
                using var workbook = BuildWorkbook(sheet);
                workbook.SaveAs(staged);
                return 0;
            },
            transactionOptions);
    }

    /// <summary>把整张表排成工作簿；落盘（暂存 / 发布）由调用方负责。</summary>
    private static XLWorkbook BuildWorkbook(FormSheet sheet)
    {
        var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add(SanitizeSheetName(sheet.Title));

        var lastColumn = Math.Max(1, sheet.ColumnCount);
        var lastRow = FirstDataRow + sheet.RowCount - 1;

        // 标题与副标题整行合并居中。列被删到只剩一列时没有可合并的范围，直接跳过。
        var title = ws.Cell(TitleRow, 1);
        if (lastColumn > 1) ws.Range(TitleRow, 1, TitleRow, lastColumn).Merge();
        title.Value = sheet.Title;
        title.Style.Font.FontName = "Microsoft YaHei";
        title.Style.Font.FontSize = 16;
        title.Style.Font.Bold = true;
        title.Style.Font.FontColor = XLColor.FromHtml("#141413");
        title.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        title.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(TitleRow).Height = 30;

        var subtitle = ws.Cell(SubtitleRow, 1);
        if (lastColumn > 1) ws.Range(SubtitleRow, 1, SubtitleRow, lastColumn).Merge();
        subtitle.Value = sheet.Subtitle;
        subtitle.Style.Font.FontName = "Microsoft YaHei";
        subtitle.Style.Font.FontSize = 9.5;
        subtitle.Style.Font.FontColor = XLColor.FromHtml("#6F6A5E");
        subtitle.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        subtitle.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(SubtitleRow).Height = 18;

        var headerRange = ws.Range(HeaderRow, 1, HeaderRow, lastColumn);
        headerRange.Style.Font.FontName = "Microsoft YaHei";
        headerRange.Style.Font.FontSize = 10.5;
        headerRange.Style.Font.Bold = true;
        headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#F1EEE5");
        headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        headerRange.Style.Alignment.WrapText = true;
        ws.Row(HeaderRow).Height = 26;

        for (var c = 0; c < sheet.ColumnCount; c++)
        {
            var column = sheet.Columns[c];
            ws.Cell(HeaderRow, c + 1).Value = column.Header;
            ws.Column(c + 1).Width = Math.Max(MinColumnWidth, column.Width);

            var centered = column.Kind is FormColumnKind.Index or FormColumnKind.RosterField
                or FormColumnKind.Date or FormColumnKind.Period;
            for (var r = 0; r < sheet.RowCount; r++)
            {
                var cell = ws.Cell(FirstDataRow + r, c + 1);
                cell.Value = sheet.Rows[r].Cells[c];
                cell.Style.Font.FontName = "Microsoft YaHei";
                cell.Style.Font.FontSize = 10.5;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                cell.Style.Alignment.Horizontal = centered
                    ? XLAlignmentHorizontalValues.Center
                    : XLAlignmentHorizontalValues.Left;
            }
        }

        // 行高用磅：界面里的行高是像素（96 DPI），换算成磅后与 PDF 版面接近。
        var rowHeightPoints = sheet.RowHeight * 72d / 96d;
        for (var r = 0; r < sheet.RowCount; r++)
            ws.Row(FirstDataRow + r).Height = rowHeightPoints;

        if (sheet.RowCount > 0)
        {
            var body = ws.Range(FirstDataRow, 1, lastRow, lastColumn);
            body.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            body.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            body.Style.Border.OutsideBorderColor = XLColor.FromHtml("#CFC8B6");
            body.Style.Border.InsideBorderColor = XLColor.FromHtml("#CFC8B6");
        }

        headerRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        headerRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        headerRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#CFC8B6");
        headerRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#CFC8B6");

        ws.SheetView.FreezeRows(HeaderRow);

        // 打印设置：横向 / 纵向按列数自动选；表头三行每页重复。
        var hasNote = !string.IsNullOrWhiteSpace(sheet.Note);
        var printLastRow = hasNote ? lastRow + 2 : Math.Max(HeaderRow, lastRow);

        // 打印设置与 PDF 用同一份版面判定：同一张表在两条导出路径上的方向与拆列口径一致。
        var layout = FormPdfRenderer.DecideLayout(sheet);

        var setup = ws.PageSetup;
        setup.PaperSize = XLPaperSize.A4Paper;
        setup.PageOrientation = layout.Orientation == FormPageOrientation.Landscape
            ? XLPageOrientation.Landscape
            : XLPageOrientation.Portrait;
        setup.SetRowsToRepeatAtTop(TitleRow, HeaderRow);
        setup.CenterHorizontally = true;
        setup.Margins.Left = 0.5;
        setup.Margins.Right = 0.5;
        setup.Margins.Top = 0.6;
        setup.Margins.Bottom = 0.6;
        setup.Margins.Header = 0.3;
        setup.Margins.Footer = 0.3;
        setup.PrintAreas.Add(TitleRow, 1, printLastRow, lastColumn);

        if (layout.Split)
        {
            // PDF 按列拆组、每组重复身份列；Excel 的对应做法是按原大打印并让身份列在每页左侧重复。
            // 不压进一页宽：那会缩得格子太小，写不下字。
            setup.AdjustTo(100);
            if (layout.RepeatColumns > 0) setup.SetColumnsToRepeatAtLeft(1, layout.RepeatColumns);
        }
        else
        {
            // 不拆列的表保证一页宽。Excel 的「调整为 1 页宽」只会缩小、不会放大，
            // 所以窄表仍是 100%；列宽单位里那点内边距差异也由它兜住。
            setup.FitToPages(1, 0);
        }

        setup.Footer.Center.AddText("第 ", XLHFOccurrence.AllPages);
        setup.Footer.Center.AddText(XLHFPredefinedText.PageNumber, XLHFOccurrence.AllPages);
        setup.Footer.Center.AddText(" 页 / 共 ", XLHFOccurrence.AllPages);
        setup.Footer.Center.AddText(XLHFPredefinedText.NumberOfPages, XLHFOccurrence.AllPages);
        setup.Footer.Center.AddText(" 页", XLHFOccurrence.AllPages);

        if (hasNote)
        {
            var note = ws.Cell(lastRow + 2, 1);
            if (lastColumn > 1) ws.Range(lastRow + 2, 1, lastRow + 2, lastColumn).Merge();
            note.Value = sheet.Note;
            note.Style.Font.FontName = "Microsoft YaHei";
            note.Style.Font.FontSize = 9;
            note.Style.Font.FontColor = XLColor.FromHtml("#6F6A5E");
            note.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        }

        return workbook;
    }

    /// <summary>
    /// 工作表名不能超过 31 个字符，不能含 : \ / ? * [ ]，也不能以单引号开头或结尾。
    /// </summary>
    public static string SanitizeSheetName(string? title)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "表格" : title.Trim();
        foreach (var invalid in new[] { ':', '\\', '/', '?', '*', '[', ']' })
            name = name.Replace(invalid, ' ');
        name = name.Trim().Trim('\'').Trim();
        while (name.Contains("  ", StringComparison.Ordinal))
            name = name.Replace("  ", " ", StringComparison.Ordinal);

        if (name.Length > 31) name = name[..31].TrimEnd().TrimEnd('\'').TrimEnd();
        return name.Length == 0 ? "表格" : name;
    }
}
