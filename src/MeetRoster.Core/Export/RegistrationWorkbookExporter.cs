using ClosedXML.Excel;
using MeetRoster.Core.Models;
using TeachCraft.IO;
using TeachCraft.Shared;

namespace MeetRoster.Core.Export;

/// <summary>按班回写原始报名表，文件名遵循“**年级**班运动会报名表.xlsx”。</summary>
public static class RegistrationWorkbookExporter
{
    /// <summary>
    /// 按班回写的目标文件名。**计划侧与写入侧共用这一条公式**（审计 P2-1）：
    /// 班级名里的非法文件名字符（如从 B2 读到的「三（1）班/2」）在这里被替换，
    /// 「将覆盖 N 份」的计数与来源覆盖守卫才判的是真正要写的那条路径。
    /// </summary>
    public static string TargetFileName(string className) =>
        SafeFileName(className + "运动会报名表") + ".xlsx";

    /// <summary>按班回写的目标完整路径；与 <see cref="TargetFileName"/> 同源。</summary>
    public static string TargetPath(string outputDirectory, string className) =>
        Path.GetFullPath(Path.Combine(outputDirectory, TargetFileName(className)));

    public static string Export(MeetClass meetClass, string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(meetClass.SourcePath) || !File.Exists(meetClass.SourcePath))
            throw new InvalidOperationException($"{meetClass.Name} 没有原始报名表，无法按模板回写。");

        var target = TargetPath(outputDirectory, meetClass.Name);
        var source = Path.GetFullPath(meetClass.SourcePath);
        if (string.Equals(target, source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("导出文件不能覆盖原始报名表，请选择其他目录。");

        // 成品先写进目标同目录的暂存区，完整成功后才原子替换目标：
        // 失败时目标位置不留半本工作簿，也不会动已有的同名文件。
        MeetAtomicExport.Write(target, [source], "原始报名表", staged => Write(meetClass, source, staged));
        return target;
    }

    /// <summary>直接保存回原始报名表：成品先写进同目录暂存区，成功后备份为 .bak 再原子替换，避免写坏原件。
    /// 备份与替换走文件重试（实时扫描会短暂锁定刚写完的文件）；失败时报告具体步骤，原件一个字节都不会动。</summary>
    public static string Save(MeetClass meetClass)
        => Save(meetClass, transactionOptions: null);

    /// <summary>
    /// 同 <see cref="Save(MeetClass)"/>，多一个事务选项入口（故障注入 / 指定事务日志目录用）。
    /// 界面侧的 <c>Func&lt;MeetClass, string&gt;</c> 仍然绑定单参重载，调用点不变。
    /// </summary>
    public static string Save(MeetClass meetClass, OutputTransactionOptions? transactionOptions)
    {
        if (string.IsNullOrWhiteSpace(meetClass.SourcePath) || !File.Exists(meetClass.SourcePath))
            throw new InvalidOperationException($"{meetClass.Name} 没有原始报名表，无法保存。");

        var target = Path.GetFullPath(meetClass.SourcePath);
        OutputTransaction? transaction = null;
        var step = "生成临时文件";
        try
        {
            // 替换走事务层的「备份旧目标 → 原子替换 → 删除备份」，并套一层重试外壳：
            // 实时扫描短暂锁住文件时重试，锁不开放就整体回滚——不再降级成「直接覆盖写入」，
            // 那正是会把原件写成半截的写法。
            transaction = OutputTransaction.BeginFile(target, new OutputTransactionOptions
            {
                AllowOverwrite = true,
                FileSystem = transactionOptions?.FileSystem ?? RetryingOutputFileSystem.Instance,
                JournalDirectory = transactionOptions?.JournalDirectory,
                TimeProvider = transactionOptions?.TimeProvider,
            });

            Write(meetClass, target, transaction.StagedPath);
            step = "备份原件（.bak）";
            FileRetry.Run(() => File.Copy(target, target + ".bak", overwrite: true));
            step = "替换原文件";
            transaction.Commit();
        }
        catch (Exception ex)
        {
            // 发布其实已经完成、只是暂存区没清干净：原件已是完整的新文件，不能报成保存失败。
            if (transaction?.Phase != OutputTransactionPhase.Committed)
            {
                var reason = ex is OutputTransactionException failure
                    ? MeetAtomicExport.Translate(failure).Message
                    : ErrorText.Describe(ex, step);
                throw new InvalidOperationException($"{meetClass.Name} 在{step}时失败：{reason}", ex);
            }
        }
        finally
        {
            // 未提交的事务在这里回滚并清掉暂存区；已结束的什么也不做。
            transaction?.Dispose();
        }

        return target;
    }

    private static void Write(MeetClass meetClass, string source, string target)
    {
        // stream 构造：读完即释放句柄（Plan 4.2，与导入侧一致）。
        using var stream = Import.WorkbookIO.OpenReadShared(source);
        using var workbook = new XLWorkbook(stream);
        var sheet = FindSheet(workbook);
        var headerRow = FindHeaderRow(sheet);
        var dataStart = headerRow + 1;
        if (IsExampleRow(sheet, dataStart)) dataStart++;

        sheet.Cell(2, 2).Value = meetClass.Name;
        // 三个可清空字段必须无条件写：老师删掉前任体育老师后点保存，
        // 旧实现因「非空才写」把旧值留在 B5，状态栏却报「已保存」（审计 P2-6）。
        sheet.Cell(3, 2).Value = meetClass.Code ?? string.Empty;
        sheet.Cell(4, 2).Value = meetClass.LeaderContact ?? string.Empty;
        sheet.Cell(5, 2).Value = meetClass.Coach ?? string.Empty;

        var templateEnd = Math.Max(sheet.LastRowUsed()?.RowNumber() ?? dataStart, dataStart + 28);
        // 一次性清空模板区内容（Plan 4.2：替代逐格 196 次 Cell().Clear()）。
        sheet.Range(dataStart, 1, templateEnd, 7).Clear(XLClearOptions.Contents);

        var sourceStyleRow = dataStart;
        // 源样式只取一次缓存复用（Plan 4.2：替代循环内每行每列重复解析）。
        var sourceStyles = new IXLStyle[8];
        for (var column = 1; column <= 7; column++)
            sourceStyles[column] = sheet.Cell(sourceStyleRow, column).Style;
        var sourceHeight = sheet.Row(sourceStyleRow).Height;

        var athletes = meetClass.Athletes
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .ToList();

        for (var index = 0; index < athletes.Count; index++)
        {
            var athlete = athletes[index];
            var row = dataStart + index;
            if (row > templateEnd)
            {
                for (var column = 1; column <= 7; column++)
                    sheet.Cell(row, column).Style = sourceStyles[column];
                sheet.Row(row).Height = sourceHeight;
            }

            sheet.Cell(row, 1).Value = athlete.Name.Trim();
            sheet.Cell(row, 2).Value = athlete.Gender;
            sheet.Cell(row, 3).Value = AllowedTeamEvent(athlete.TeamEvent1);
            sheet.Cell(row, 4).Value = AllowedTeamEvent(athlete.TeamEvent2);
            sheet.Cell(row, 5).Value = AllowedTeamEvent(athlete.TeamEvent3);
            sheet.Cell(row, 6).Value = athlete.IndividualEvent1;
            sheet.Cell(row, 7).Value = athlete.IndividualEvent2;
        }

        workbook.SaveAs(target);
    }

    private static string AllowedTeamEvent(string value) =>
        MeetCatalog.TeamEvents.Contains(value) ? value : string.Empty;

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim();
    }

    private static IXLWorksheet FindSheet(XLWorkbook workbook)
    {
        var named = workbook.Worksheets.FirstOrDefault(w =>
            w.Name.Contains("导入模板", StringComparison.OrdinalIgnoreCase));
        if (named is not null) return named;

        foreach (var sheet in workbook.Worksheets)
        {
            if (TryFindHeaderRow(sheet, out _)) return sheet;
        }

        throw new InvalidDataException("没有找到报名表工作表。");
    }

    private static int FindHeaderRow(IXLWorksheet sheet)
    {
        if (TryFindHeaderRow(sheet, out var row)) return row;
        throw new InvalidDataException("报名表缺少“姓名 / 性别”表头。");
    }

    private static bool TryFindHeaderRow(IXLWorksheet sheet, out int headerRow)
    {
        var lastRow = Math.Min(sheet.LastRowUsed()?.RowNumber() ?? 20, 30);
        for (var row = 1; row <= lastRow; row++)
        {
            var hasName = false;
            var hasGender = false;
            for (var column = 1; column <= 10; column++)
            {
                var value = sheet.Cell(row, column).GetString().Trim();
                if (value == "姓名") hasName = true;
                if (value == "性别") hasGender = true;
            }

            if (hasName && hasGender)
            {
                headerRow = row;
                return true;
            }
        }

        headerRow = 0;
        return false;
    }

    private static bool IsExampleRow(IXLWorksheet sheet, int row) =>
        sheet.Cell(row, 1).GetString().Trim().StartsWith("例", StringComparison.Ordinal);
}
