using ClosedXML.Excel;
using Homework.Core.Export;
using TeachCraft.IO;

namespace Homework.Core.Reporting;

/// <summary>
/// 小分表与题目讲评汇总 Excel（.xlsx）导出器：
/// 工作表 1「小分表」：斜线/冻结表头、平均正确率行、错误人数行、学生矩阵（错题浅黄底红字高亮）；
/// 工作表 2「题目讲评汇总」：题号、题干、满分、正确率、错误人数、多数答错标记、讲评建议、参考答案、做错学生名单。
/// </summary>
public static class ScoreSheetExcelExporter
{
    public static void Export(
        HomeworkReportData report,
        HomeworkReportOptions options,
        string targetPath,
        IEnumerable<string>? protectedSources = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new HomeworkException("小分表 Excel 导出路径为空。");

        var sources = protectedSources?.ToList() ?? [];
        if (HomeworkPathGuard.IsBlockedTarget(targetPath, sources))
            throw new HomeworkException($"目标「{targetPath}」是导入来源，禁止覆盖。");

        var fullPath = OutputPathGuard.Normalize(targetPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        try
        {
            using var tx = OutputTransaction.BeginFile(fullPath, new OutputTransactionOptions
            {
                AllowOverwrite = true,
                ProtectedSources = sources,
                ProtectedSourceDescription = "导入来源",
            });
            WriteToStagedPath(report, options, tx.GetStagedPath(Path.GetFileName(fullPath)), cancellationToken);
            tx.Commit(cancellationToken);
        }
        catch (OutputTransactionException ex)
        {
            throw new HomeworkException(ex.Message, ex);
        }
    }

    internal static void WriteToStagedPath(
        HomeworkReportData report,
        HomeworkReportOptions options,
        string stagedPath,
        CancellationToken cancellationToken = default)
    {
        var sheet = report.ScoreSheet;
        var paper = report.PaperHandout;
        var showScore = options.ScoreSheetCellMode == ScoreSheetCellMode.Score;

        using var wb = new XLWorkbook();

        // ---------------- 表 1：小分表 ----------------
        var ws = wb.Worksheets.Add("小分表");
        var headerBg = XLColor.FromArgb(101, 126, 235);
        var sum1Bg = XLColor.FromArgb(237, 241, 253);
        var sum2Bg = XLColor.FromArgb(244, 246, 253);
        var wrongBg = XLColor.FromArgb(254, 243, 199);
        var partialBg = XLColor.FromArgb(255, 237, 213);
        var wrongFg = XLColor.FromArgb(217, 72, 72);
        var amberFg = XLColor.FromArgb(186, 116, 28);
        var mutedFg = XLColor.FromArgb(115, 121, 132);
        var borderColor = XLColor.FromArgb(220, 224, 234);

        ws.Cell(1, 1).Value = "姓名";
        ws.Cell(1, 2).Value = "学号";
        ws.Cell(1, 3).Value = showScore ? "总分" : (sheet.UsesScoreRate ? "得分率" : "正确率");
        for (var c = 0; c < sheet.Questions.Count; c++)
            ws.Cell(1, 4 + c).Value = sheet.Questions[c].DisplayLabel;

        var lastCol = Math.Max(3, 3 + sheet.Questions.Count);
        var hdrRange = ws.Range(1, 1, 1, lastCol);
        hdrRange.Style.Fill.BackgroundColor = headerBg;
        hdrRange.Style.Font.FontColor = XLColor.White;
        hdrRange.Style.Font.Bold = true;
        hdrRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        hdrRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(1).Height = 26;

        // 第 2 行：平均正确率 / 平均得分
        ws.Cell(2, 1).Value = showScore ? "平均得分" : (sheet.UsesScoreRate ? "平均得分率" : "平均正确率");
        ws.Cell(2, 2).Value = "-";
        ws.Cell(2, 3).Value = showScore
            ? sheet.ClassAverageScore
            : Math.Round(sheet.ClassAverageRate, 4);
        if (!showScore) ws.Cell(2, 3).Style.NumberFormat.Format = "0.0%";
        for (var c = 0; c < sheet.Questions.Count; c++)
        {
            var col = sheet.Questions[c];
            var cell = ws.Cell(2, 4 + c);
            cell.Value = showScore ? col.AverageScore : Math.Round(col.AverageRate, 4);
            if (!showScore) cell.Style.NumberFormat.Format = "0.0%";
        }
        var sum1Range = ws.Range(2, 1, 2, lastCol);
        sum1Range.Style.Fill.BackgroundColor = sum1Bg;
        sum1Range.Style.Font.Bold = true;
        sum1Range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        // 第 3 行：错误人数
        ws.Cell(3, 1).Value = "错误人数";
        ws.Cell(3, 2).Value = "-";
        ws.Cell(3, 3).Value = "-";
        for (var c = 0; c < sheet.Questions.Count; c++)
            ws.Cell(3, 4 + c).Value = sheet.Questions[c].WrongCount;
        var sum2Range = ws.Range(3, 1, 3, lastCol);
        sum2Range.Style.Fill.BackgroundColor = sum2Bg;
        sum2Range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        // 第 4 行起：学生明细
        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = sheet.Rows[r];
            var xlRow = 4 + r;

            ws.Cell(xlRow, 1).Value = row.DisplayName;
            ws.Cell(xlRow, 2).Value = row.StudentNumber;
            if (!row.IsSubmitted)
            {
                ws.Cell(xlRow, 3).Value = "未提交";
                ws.Range(xlRow, 1, xlRow, 3).Style.Font.FontColor = mutedFg;
                continue;
            }

            if (showScore)
            {
                ws.Cell(xlRow, 3).Value = row.TotalEarnedScore;
            }
            else
            {
                ws.Cell(xlRow, 3).Value = Math.Round(Math.Max(0d, row.PersonalRate), 4);
                ws.Cell(xlRow, 3).Style.NumberFormat.Format = "0.0%";
            }

            for (var c = 0; c < sheet.Questions.Count; c++)
            {
                if (c >= row.Cells.Count) continue;
                var dataCell = row.Cells[c];
                var xlCell = ws.Cell(xlRow, 4 + c);
                xlCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                switch (options.ScoreSheetCellMode)
                {
                    case ScoreSheetCellMode.Score:
                        if (dataCell.Kind == ScoreSheetCellKind.NotApplicable)
                            xlCell.Value = "—";
                        else
                            xlCell.Value = dataCell.EarnedScore;
                        break;

                    case ScoreSheetCellMode.SymbolAndScore:
                        xlCell.Value = dataCell.Kind switch
                        {
                            ScoreSheetCellKind.Correct => $"✓ {dataCell.EarnedScore:0.##}",
                            ScoreSheetCellKind.Incorrect => $"× {dataCell.EarnedScore:0.##}",
                            ScoreSheetCellKind.Partial => $"½ {dataCell.EarnedScore:0.##}",
                            ScoreSheetCellKind.Blank => "空 0",
                            ScoreSheetCellKind.Unreadable => "?",
                            _ => "—",
                        };
                        break;

                    default:
                        xlCell.Value = dataCell.Kind switch
                        {
                            ScoreSheetCellKind.Correct => "✓",
                            ScoreSheetCellKind.Incorrect => "×",
                            ScoreSheetCellKind.Partial => "½",
                            ScoreSheetCellKind.Blank => "空",
                            ScoreSheetCellKind.Unreadable => "?",
                            _ => "",
                        };
                        break;
                }

                if (dataCell.Kind is ScoreSheetCellKind.Incorrect or ScoreSheetCellKind.Blank)
                {
                    xlCell.Style.Fill.BackgroundColor = wrongBg;
                    xlCell.Style.Font.FontColor = wrongFg;
                    xlCell.Style.Font.Bold = true;
                }
                else if (dataCell.Kind == ScoreSheetCellKind.Partial)
                {
                    xlCell.Style.Fill.BackgroundColor = partialBg;
                    xlCell.Style.Font.FontColor = amberFg;
                    xlCell.Style.Font.Bold = true;
                }
            }
        }

        var fullTable = ws.Range(1, 1, Math.Max(3, 3 + sheet.Rows.Count), lastCol);
        fullTable.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        fullTable.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        fullTable.Style.Border.OutsideBorderColor = borderColor;
        fullTable.Style.Border.InsideBorderColor = borderColor;
        fullTable.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Range(2, 3, Math.Max(3, 3 + sheet.Rows.Count), lastCol).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        ws.Column(1).Width = 14;
        ws.Column(2).Width = 12;
        ws.Column(3).Width = 12;
        for (var c = 0; c < sheet.Questions.Count; c++)
            ws.Column(4 + c).Width = options.ScoreSheetCellMode == ScoreSheetCellMode.SymbolAndScore ? 10 : 8.5;

        ws.SheetView.FreezeRows(3);
        ws.SheetView.FreezeColumns(3);

        // ---------------- 表 2：题目讲评汇总 ----------------
        var qWs = wb.Worksheets.Add("题目讲评汇总");
        string[] qHeaders = ["题号", "题干", "满分", "正确率", "错误人数", "多数答错", "讲评建议", "参考答案", "评分细则", "做错学生名单"];
        double[] qWidths = [10, 38, 8, 10, 10, 10, 14, 24, 24, 42];
        for (var i = 0; i < qHeaders.Length; i++)
        {
            var c = qWs.Cell(1, i + 1);
            c.Value = qHeaders[i];
            c.Style.Fill.BackgroundColor = headerBg;
            c.Style.Font.FontColor = XLColor.White;
            c.Style.Font.Bold = true;
            c.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            qWs.Column(i + 1).Width = qWidths[i];
        }
        qWs.Row(1).Height = 24;

        for (var i = 0; i < paper.AllQuestions.Count; i++)
        {
            var q = paper.AllQuestions[i];
            var xr = i + 2;
            qWs.Cell(xr, 1).Value = q.DisplayLabel;
            qWs.Cell(xr, 2).Value = q.PromptText;
            qWs.Cell(xr, 3).Value = q.MaxScore;
            qWs.Cell(xr, 4).Value = Math.Round(q.CorrectRate, 4);
            qWs.Cell(xr, 4).Style.NumberFormat.Format = "0.0%";
            qWs.Cell(xr, 5).Value = q.WrongTotalCount;
            qWs.Cell(xr, 6).Value = q.IsMajorityWrong ? "是" : "否";
            qWs.Cell(xr, 7).Value = q.AdviceGroupName;
            qWs.Cell(xr, 8).Value = q.ReferenceAnswer;
            qWs.Cell(xr, 9).Value = q.Rubric ?? string.Empty;
            qWs.Cell(xr, 10).Value = q.WrongStudents.Count > 0
                ? string.Join("、", q.WrongStudents.Select(m => string.IsNullOrEmpty(m.Note) ? m.DisplayName : $"{m.DisplayName}({m.Note})"))
                : "全员答对";

            if (q.IsMajorityWrong)
            {
                qWs.Cell(xr, 6).Style.Fill.BackgroundColor = wrongBg;
                qWs.Cell(xr, 6).Style.Font.FontColor = wrongFg;
                qWs.Cell(xr, 6).Style.Font.Bold = true;
            }
            qWs.Row(xr).Style.Alignment.WrapText = true;
            qWs.Row(xr).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        }
        qWs.SheetView.FreezeRows(1);

        wb.SaveAs(stagedPath);
    }
}
