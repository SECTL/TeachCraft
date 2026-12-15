namespace FormLedger.Core.Models;

/// <summary>表格行的来源。</summary>
public enum FormRowSource
{
    /// <summary>按名单一人一行。</summary>
    Roster,

    /// <summary>按行标签（如值日岗位）一行一项。</summary>
    Labels,

    /// <summary>按名单里的小组列分组；名单没有小组时生成「第 N 组」。</summary>
    Groups,

    /// <summary>整张表都是空白行，由老师手写。</summary>
    Blank,
}

/// <summary>列的取值方式。</summary>
public enum FormColumnKind
{
    /// <summary>行号。</summary>
    Index,

    /// <summary>行标签（岗位、小组）。</summary>
    RowLabel,

    /// <summary>取自名单的字段。</summary>
    RosterField,

    /// <summary>留空供手写。</summary>
    Blank,

    /// <summary>按起始日期铺开的日期列。</summary>
    Date,

    /// <summary>按次数 / 周次铺开的序号列。</summary>
    Period,
}

/// <summary>
/// 一列的描述。Width 是相对宽度（同时也是 Excel 的列宽字符数），
/// PDF 按比例分配版面宽度。日期列 / 序号列在模板里只占一列，
/// 导出时按 <see cref="FormTemplateSettings.SpanCount"/> 展开。
/// </summary>
public sealed record FormColumn(
    string Key,
    string Header,
    FormColumnKind Kind,
    double Width,
    string? RosterField = null,
    bool Removable = true)
{
    public const string NumberField = "Number";
    public const string NameField = "Name";
    public const string GenderField = "Gender";
    public const string GroupField = "Group";

    public bool IsSpan => Kind is FormColumnKind.Date or FormColumnKind.Period;

    public FormColumn WithHeader(string header) => this with { Header = header };
}

/// <summary>名单里的一名学生。Gender 只存「男」/「女」或空串，不猜。</summary>
public sealed record FormStudent(Guid Id, string Number, string Name, string Gender, string Group)
{
    public static FormStudent Create(string number, string name, string gender = "", string group = "") =>
        new(Guid.NewGuid(), number, name, gender, group);
}

/// <summary>一份班级名单。SourcePath 记下导入来源，导出时据此拒绝覆盖原文件。</summary>
public sealed record FormRoster(string ClassName, IReadOnlyList<FormStudent> Students, string? SourcePath = null)
{
    public static FormRoster Empty { get; } = new(string.Empty, Array.Empty<FormStudent>());

    public bool HasStudents => Students.Count > 0;

    /// <summary>名单里出现过的小组，按首次出现顺序去重。</summary>
    public IReadOnlyList<string> Groups
    {
        get
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var groups = new List<string>();
            foreach (var student in Students)
            {
                var group = student.Group.Trim();
                if (group.Length == 0 || !seen.Add(group)) continue;
                groups.Add(group);
            }

            return groups;
        }
    }
}

/// <summary>
/// 一张内置模板。模板是「列定义 + 行来源」的数据描述，新增模板只加一份描述、不动引擎。
/// </summary>
public sealed record FormTemplate(
    string Id,
    string Name,
    string Category,
    string Summary,
    FormRowSource Rows,
    IReadOnlyList<FormColumn> Columns,
    IReadOnlyList<string> RowLabels,
    int DefaultRowCount,
    int DefaultSpanCount,
    string? SpanUnit,
    bool DefaultSkipWeekends = false,
    int DefaultBlankRows = 0,
    double RowHeight = 44)
{
    /// <summary>没有名单就排不出这张表。</summary>
    public bool NeedsRoster => Rows == FormRowSource.Roster;

    /// <summary>名单会参与这张表（有小组就用小组，没有就生成）。</summary>
    public bool UsesRoster => Rows is FormRowSource.Roster or FormRowSource.Groups;

    public bool HasSpan => Columns.Any(column => column.IsSpan);

    public bool HasDateSpan => Columns.Any(column => column.Kind == FormColumnKind.Date);

    public bool UsesRowCount => Rows is FormRowSource.Blank or FormRowSource.Groups;

    public bool UsesRowLabels => Rows == FormRowSource.Labels;

    /// <summary>空白行只对有内容行的模板有意义；整表空白的模板由行数决定。</summary>
    public bool UsesBlankRows => Rows != FormRowSource.Blank;
}

/// <summary>某张模板在当前工作区里的设置。持久化到工作区文件。</summary>
public sealed record FormTemplateSettings
{
    /// <summary>自定义标题；null 表示用「班级 + 模板名」。</summary>
    public string? Title { get; init; }

    /// <summary>用户调整后的列（改表头、增列、删列之后）。</summary>
    public IReadOnlyList<FormColumn> Columns { get; init; } = Array.Empty<FormColumn>();

    public int SpanCount { get; init; }

    public DateOnly SpanStart { get; init; }

    public int SpanStepDays { get; init; } = 1;

    public bool SkipWeekends { get; init; }

    public int RowCount { get; init; }

    public IReadOnlyList<string> RowLabels { get; init; } = Array.Empty<string>();

    public int BlankRows { get; init; }
}

/// <summary>展开后的一列。</summary>
public sealed record FormSheetColumn(string Header, double Width, FormColumnKind Kind, string? RosterField = null);

/// <summary>一行。Cells 与 <see cref="FormSheet.Columns"/> 一一对应。</summary>
public sealed record FormSheetRow(IReadOnlyList<string> Cells, bool IsBlank);

/// <summary>
/// 一张可以直接印的表：标题、副标题、列与行。xlsx 与 PDF 两条导出路径共用这一份数据，
/// 界面预览画的是同一份数据的首页。
/// </summary>
public sealed record FormSheet(
    string Title,
    string Subtitle,
    string? Note,
    IReadOnlyList<FormSheetColumn> Columns,
    IReadOnlyList<FormSheetRow> Rows,
    double RowHeight)
{
    public int ColumnCount => Columns.Count;

    public int RowCount => Rows.Count;
}
