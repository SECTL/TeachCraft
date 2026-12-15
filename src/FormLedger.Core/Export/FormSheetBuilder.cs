using System.Globalization;
using FormLedger.Core.Models;

namespace FormLedger.Core.Export;

/// <summary>
/// 模板 + 设置 + 名单 → 一张可以直接印的表。纯数据，不碰文件系统，
/// xlsx 导出、PDF 导出与界面预览共用这一份结果。
/// </summary>
public static class FormSheetBuilder
{
    public const int MaxSpanCount = 60;
    public const int MaxStepDays = 30;
    public const int MaxRowCount = 500;
    public const int MaxBlankRows = 200;
    public const int MaxColumnCount = 120;
    public const int MaxTotalRows = 2000;

    /// <summary>按名单逐人排行的模板在名单为空时排不出来时，给老师的一句话。</summary>
    public const string RosterRequiredMessage = "这张表按名单一人一行，请先导入或粘贴名单。";

    /// <summary>
    /// 「还缺名单」是预期状态而不是参数错误，界面据此给出中性提示而不是报错。
    /// </summary>
    public static bool RequiresRoster(FormTemplate template, FormRoster? roster) =>
        template is not null && template.NeedsRoster && !(roster?.HasStudents ?? false);

    public static FormTemplateSettings CreateDefault(FormTemplate template, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new FormTemplateSettings
        {
            Title = null,
            Columns = template.Columns,
            SpanCount = template.DefaultSpanCount,
            SpanStart = today,
            SpanStepDays = 1,
            SkipWeekends = template.DefaultSkipWeekends,
            RowCount = template.DefaultRowCount,
            RowLabels = template.RowLabels,
            BlankRows = template.DefaultBlankRows,
        };
    }

    /// <summary>
    /// 名单为空且模板按名单逐人一行时抛出 <see cref="FormLedgerException"/>——
    /// 宁可给一句「请先导入名单」，也不静默产出一张没有人的花名册。
    /// </summary>
    public static FormSheet Build(FormTemplate template, FormTemplateSettings settings, FormRoster? roster, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(settings);

        var columns = ExpandColumns(template, settings);
        var rows = BuildRows(template, settings, roster, columns);
        var className = Clean(roster?.ClassName);

        var title = string.IsNullOrWhiteSpace(settings.Title)
            ? (className.Length > 0 ? $"{className} {template.Name}" : template.Name)
            : Clean(settings.Title);

        var parts = new List<string>();
        if (className.Length > 0) parts.Add($"班级：{className}");
        if (template.Rows == FormRowSource.Roster)
        {
            var students = roster!.Students.Count;
            parts.Add(settings.BlankRows > 0
                ? $"人数：{students} + 空白 {settings.BlankRows} 行"
                : $"人数：{students}");
        }
        else
        {
            parts.Add($"行数：{rows.Count}");
        }

        parts.Add($"制表：{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");

        return new FormSheet(title, string.Join("    ", parts), BuildNote(template, settings), columns, rows, template.RowHeight);
    }

    private static string? BuildNote(FormTemplate template, FormTemplateSettings settings)
    {
        if (!template.HasSpan) return null;

        if (!template.HasDateSpan)
        {
            var unit = string.IsNullOrWhiteSpace(template.SpanUnit) ? "次" : template.SpanUnit;
            return $"共 {settings.SpanCount} {unit}。";
        }

        var start = settings.SpanStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var every = settings.SpanStepDays == 1 ? "每天一列" : $"每 {settings.SpanStepDays} 天一列";
        return $"日期自 {start} 起{every}{(settings.SkipWeekends ? "，跳过周末" : string.Empty)}。";
    }

    private static IReadOnlyList<FormSheetColumn> ExpandColumns(FormTemplate template, FormTemplateSettings settings)
    {
        var source = settings.Columns.Count > 0 ? settings.Columns : template.Columns;
        var result = new List<FormSheetColumn>();

        foreach (var column in source)
        {
            var width = double.IsFinite(column.Width) && column.Width > 0 ? column.Width : 10;

            if (!column.IsSpan)
            {
                result.Add(new FormSheetColumn(column.Header.Trim(), width, column.Kind, column.RosterField));
                continue;
            }

            if (settings.SpanCount < 1 || settings.SpanCount > MaxSpanCount)
                throw new FormLedgerException($"列数必须在 1 到 {MaxSpanCount} 之间，当前为 {settings.SpanCount}。");

            if (column.Kind == FormColumnKind.Date)
            {
                if (settings.SpanStepDays < 1 || settings.SpanStepDays > MaxStepDays)
                    throw new FormLedgerException($"日期间隔必须在 1 到 {MaxStepDays} 天之间，当前为 {settings.SpanStepDays}。");

                foreach (var date in GenerateDates(settings.SpanStart, settings.SpanCount, settings.SpanStepDays, settings.SkipWeekends))
                    result.Add(new FormSheetColumn(date.ToString("MM-dd", CultureInfo.InvariantCulture), width, FormColumnKind.Date));
            }
            else
            {
                var unit = string.IsNullOrWhiteSpace(template.SpanUnit) ? "次" : template.SpanUnit;
                for (var n = 1; n <= settings.SpanCount; n++)
                    result.Add(new FormSheetColumn($"第{n}{unit}", width, FormColumnKind.Period));
            }
        }

        if (result.Count == 0)
            throw new FormLedgerException("这张表已经没有列了，请点「恢复默认」或加一列。");
        if (result.Count > MaxColumnCount)
            throw new FormLedgerException($"列数超过 {MaxColumnCount} 列，请减少日期列数或删掉几列。");

        return result;
    }

    /// <summary>
    /// 铺开日期列。间隔与「跳过周末」叠加后可能一列都排不出来
    /// （例如从周六起每 7 天一列），那种情况必须报错而不是悄悄少给几列。
    /// </summary>
    private static IReadOnlyList<DateOnly> GenerateDates(DateOnly start, int count, int stepDays, bool skipWeekends)
    {
        var dates = new List<DateOnly>(count);
        var cursor = start;
        var guard = 0;
        var maxSteps = count * 14 + 60;

        while (dates.Count < count && guard++ < maxSteps)
        {
            var isWeekend = cursor.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            if (!skipWeekends || !isWeekend) dates.Add(cursor);
            cursor = cursor.AddDays(stepDays);
        }

        if (dates.Count < count)
            throw new FormLedgerException("按现在的起始日期与间隔，每一列都落在周末。请调整起始日期或间隔天数。");

        return dates;
    }

    private static IReadOnlyList<FormSheetRow> BuildRows(
        FormTemplate template,
        FormTemplateSettings settings,
        FormRoster? roster,
        IReadOnlyList<FormSheetColumn> columns)
    {
        var rows = new List<FormSheetRow>();

        switch (template.Rows)
        {
            case FormRowSource.Roster:
            {
                var students = roster?.Students ?? Array.Empty<FormStudent>();
                if (students.Count == 0)
                    throw new FormLedgerException(RosterRequiredMessage);

                var number = 0;
                foreach (var student in students)
                    rows.Add(new FormSheetRow(BuildCells(columns, ++number, null, student), false));

                AppendBlankRows(rows, columns, settings.BlankRows, numbered: false);
                break;
            }

            case FormRowSource.Labels:
            {
                var labels = settings.RowLabels
                    .Select(Clean)
                    .Where(label => label.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (labels.Count == 0)
                    labels = template.RowLabels.Select(Clean).Where(label => label.Length > 0).ToList();
                if (labels.Count == 0)
                    labels = Enumerable.Range(1, ValidateRowCount(settings.RowCount)).Select(n => $"第{n}项").ToList();

                var number = 0;
                foreach (var label in labels)
                    rows.Add(new FormSheetRow(BuildCells(columns, ++number, label, null), false));

                AppendBlankRows(rows, columns, settings.BlankRows, numbered: true);
                break;
            }

            case FormRowSource.Groups:
            {
                var groups = roster?.Groups ?? Array.Empty<string>();
                if (groups.Count == 0)
                    groups = Enumerable.Range(1, ValidateRowCount(settings.RowCount)).Select(n => $"第{n}组").ToList();

                var number = 0;
                foreach (var group in groups)
                    rows.Add(new FormSheetRow(BuildCells(columns, ++number, group, null), false));

                AppendBlankRows(rows, columns, settings.BlankRows, numbered: true);
                break;
            }

            default:
            {
                var count = ValidateRowCount(settings.RowCount);
                for (var number = 1; number <= count; number++)
                    rows.Add(new FormSheetRow(BuildCells(columns, number, null, null), false));
                break;
            }
        }

        if (rows.Count > MaxTotalRows)
            throw new FormLedgerException($"行数超过 {MaxTotalRows} 行，请检查名单或减少空白行。");

        return rows;
    }

    private static int ValidateRowCount(int count) =>
        count < 1 || count > MaxRowCount
            ? throw new FormLedgerException($"行数必须在 1 到 {MaxRowCount} 之间，当前为 {count}。")
            : count;

    private static void AppendBlankRows(
        List<FormSheetRow> rows,
        IReadOnlyList<FormSheetColumn> columns,
        int blankRows,
        bool numbered)
    {
        if (blankRows < 0 || blankRows > MaxBlankRows)
            throw new FormLedgerException($"空白行数必须在 0 到 {MaxBlankRows} 之间，当前为 {blankRows}。");

        for (var i = 0; i < blankRows; i++)
            rows.Add(new FormSheetRow(BuildCells(columns, numbered ? rows.Count + 1 : 0, null, null), true));
    }

    private static IReadOnlyList<string> BuildCells(
        IReadOnlyList<FormSheetColumn> columns,
        int number,
        string? label,
        FormStudent? student)
    {
        var cells = new string[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            cells[i] = column.Kind switch
            {
                FormColumnKind.Index => number > 0 ? number.ToString(CultureInfo.InvariantCulture) : string.Empty,
                FormColumnKind.RowLabel => label ?? string.Empty,
                FormColumnKind.RosterField => student is null ? string.Empty : Field(student, column.RosterField),
                _ => string.Empty,
            };
        }

        return cells;
    }

    private static string Field(FormStudent student, string? field) => field switch
    {
        FormColumn.NumberField => student.Number,
        FormColumn.NameField => student.Name,
        FormColumn.GenderField => student.Gender,
        FormColumn.GroupField => student.Group,
        _ => string.Empty,
    };

    private static string Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
}
