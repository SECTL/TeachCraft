using FormLedger.Core;
using FormLedger.Core.Export;
using FormLedger.Core.Models;
using FormLedger.Core.Templates;

namespace TeachCraft.Tests;

/// <summary>
/// 制式的表格构建与分页规划：模板 + 设置 + 名单 → 表，以及表 → 分页。
/// 全部使用合成班级与姓名（八年级1班 / 苏晚晴 / 陈屿 / 许砚 等）。
/// </summary>
public sealed class FormSheetBuilderTests
{
    private static readonly DateOnly Today = new(2026, 9, 7); // 周一

    private static FormRoster Roster(int count = 3, bool withGroups = false) => new(
        "八年级1班",
        Enumerable.Range(1, count)
            .Select(n => FormStudent.Create(
                n.ToString("00"),
                new[] { "苏晚晴", "陈屿", "许砚", "沈青禾", "陆明川", "叶临溪" }[(n - 1) % 6],
                n % 2 == 0 ? "男" : "女",
                withGroups ? (n <= count / 2 ? "第一组" : "第二组") : string.Empty))
            .ToArray());

    private static FormTemplate Template(string id) =>
        FormTemplateCatalog.Find(id) ?? throw new InvalidOperationException($"缺少模板 {id}");

    private static FormTemplateSettings Settings(string id) =>
        FormSheetBuilder.CreateDefault(Template(id), Today);

    // ----------------------------- 模板库 -----------------------------

    [Fact]
    public void Catalog_HasTwentyTemplatesWithDistinctIdsAndNames()
    {
        Assert.Equal(20, FormTemplateCatalog.All.Count);
        Assert.Equal(20, FormTemplateCatalog.All.Select(t => t.Id).Distinct().Count());
        Assert.Equal(20, FormTemplateCatalog.All.Select(t => t.Name).Distinct().Count());

        foreach (var id in new[]
                 {
                     "roster", "homework-log", "score-log", "behavior-log",
                      "duty-roster", "leave-log", "parent-contact", "group-points",
                      "attendance-log", "reading-log", "class-materials", "health-check", "uniform-order", "book-loan",
                       "classroom-jobs", "group-rotation", "incident-log",
                      "activity-signup", "parent-meeting", "home-reading",
                 })
            Assert.NotNull(FormTemplateCatalog.Find(id));
        Assert.Null(FormTemplateCatalog.Find("no-such-template"));
    }

    [Fact]
    public void Catalog_EveryTemplateBuildsWithRosterOrWithout()
    {
        var roster = Roster(withGroups: true);

        foreach (var template in FormTemplateCatalog.All)
        {
            var settings = FormSheetBuilder.CreateDefault(template, Today);
            var sheet = FormSheetBuilder.Build(template, settings, template.NeedsRoster ? roster : null, Today);

            Assert.True(sheet.ColumnCount > 0, $"{template.Id} 没有列");
            Assert.True(sheet.RowCount > 0, $"{template.Id} 没有行");
            Assert.All(sheet.Rows, row => Assert.Equal(sheet.ColumnCount, row.Cells.Count));
            Assert.Equal(template.RowHeight, sheet.RowHeight);
        }
    }

    [Fact]
    public void Catalog_IdsAreStableContract()
    {
        // 模板 ID 会写进工作区文件，改名等于让旧工作区找不到那张表。
        Assert.Equal(
            new[]
            {
                "roster", "homework-log", "score-log", "behavior-log", "duty-roster", "leave-log", "parent-contact", "group-points",
                "attendance-log", "reading-log", "class-materials", "health-check", "uniform-order", "book-loan",
                "classroom-jobs", "group-rotation", "incident-log",
                "activity-signup", "parent-meeting", "home-reading",
            },
            FormTemplateCatalog.All.Select(t => t.Id).ToArray());
    }

    // ----------------------------- 花名册 -----------------------------

    [Fact]
    public void Roster_FillsNameNumberAndGenderColumns()
    {
        var sheet = FormSheetBuilder.Build(Template("roster"), Settings("roster"), Roster(3), Today);

        Assert.Equal("八年级1班 花名册", sheet.Title);
        Assert.Contains("班级：八年级1班", sheet.Subtitle);
        Assert.Contains("人数：3", sheet.Subtitle);
        Assert.Contains("制表：2026-09-07", sheet.Subtitle);

        // 序号 / 学号 / 姓名 / 性别 / 备注
        Assert.Equal(new[] { "序号", "学号", "姓名", "性别", "备注" }, sheet.Columns.Select(c => c.Header).ToArray());
        Assert.Equal(new[] { "1", "01", "苏晚晴", "女", "" }, sheet.Rows[0].Cells.ToArray());
        Assert.Equal(new[] { "2", "02", "陈屿", "男", "" }, sheet.Rows[1].Cells.ToArray());
        Assert.Equal(new[] { "3", "03", "许砚", "女", "" }, sheet.Rows[2].Cells.ToArray());
        Assert.All(sheet.Rows, row => Assert.False(row.IsBlank));
    }

    [Fact]
    public void Roster_WithoutRoster_ThrowsReadableErrorInsteadOfEmptySheet()
    {
        var error = Assert.Throws<FormLedgerException>(() =>
            FormSheetBuilder.Build(Template("roster"), Settings("roster"), null, Today));
        Assert.Contains("名单", error.Message);

        var empty = Assert.Throws<FormLedgerException>(() =>
            FormSheetBuilder.Build(Template("roster"), Settings("roster"), FormRoster.Empty, Today));
        Assert.Contains("名单", empty.Message);
    }

    [Fact]
    public void Roster_BlankRowsAreAppendedUnnumbered()
    {
        var settings = Settings("roster") with { BlankRows = 2 };
        var sheet = FormSheetBuilder.Build(Template("roster"), settings, Roster(2), Today);

        Assert.Equal(4, sheet.RowCount);
        Assert.Equal(new[] { false, false, true, true }, sheet.Rows.Select(r => r.IsBlank).ToArray());
        Assert.Equal(new[] { "", "", "", "", "" }, sheet.Rows[2].Cells.ToArray());
        Assert.Contains("人数：2 + 空白 2 行", sheet.Subtitle);
    }

    [Fact]
    public void Roster_TitleFallsBackToTemplateNameWhenNoClass()
    {
        var sheet = FormSheetBuilder.Build(
            Template("roster"), Settings("roster"), Roster(1) with { ClassName = "" }, Today);
        Assert.Equal("花名册", sheet.Title);
        Assert.DoesNotContain("班级：", sheet.Subtitle);

        var custom = FormSheetBuilder.Build(
            Template("roster"), Settings("roster") with { Title = "  初三（2）班 名单  " }, Roster(1), Today);
        Assert.Equal("初三（2）班 名单", custom.Title);
    }

    // ----------------------------- 日期列 -----------------------------

    [Fact]
    public void HomeworkLog_SkipsWeekendsByDefault()
    {
        var sheet = FormSheetBuilder.Build(Template("homework-log"), Settings("homework-log"), Roster(2), Today);

        // 默认 10 列日期，从周一 2026-09-07 起，跳过周末。
        var expected = new[]
        {
            "09-07", "09-08", "09-09", "09-10", "09-11",
            "09-14", "09-15", "09-16", "09-17", "09-18",
        };
        Assert.Equal(expected, sheet.Columns.Skip(3).Take(10).Select(c => c.Header).ToArray());
        Assert.Equal("备注", sheet.Columns[^1].Header);
        Assert.Contains("自 2026-09-07 起每天一列，跳过周末", sheet.Note);
        // 序号 + 学号 + 姓名 + 10 个日期列 + 备注
        Assert.Equal(14, sheet.ColumnCount);
        Assert.All(sheet.Columns.Skip(3).Take(10), c => Assert.Equal(FormColumnKind.Date, c.Kind));
    }

    [Fact]
    public void HomeworkLog_KeepsWeekendsWhenNotSkipping()
    {
        var settings = Settings("homework-log") with { SpanCount = 6, SkipWeekends = false };
        var sheet = FormSheetBuilder.Build(Template("homework-log"), settings, Roster(1), Today);

        Assert.Equal(
            new[] { "09-07", "09-08", "09-09", "09-10", "09-11", "09-12" },
            sheet.Columns.Skip(3).Take(6).Select(c => c.Header).ToArray());
        Assert.DoesNotContain("跳过周末", sheet.Note);
    }

    [Fact]
    public void DateSpan_HonoursStepDays()
    {
        var settings = Settings("homework-log") with
        {
            SpanCount = 4,
            SpanStepDays = 3,
            SkipWeekends = false,
            SpanStart = new DateOnly(2026, 9, 7),
        };
        var sheet = FormSheetBuilder.Build(Template("homework-log"), settings, Roster(1), Today);

        Assert.Equal(
            new[] { "09-07", "09-10", "09-13", "09-16" },
            sheet.Columns.Skip(3).Take(4).Select(c => c.Header).ToArray());
        Assert.Contains("每 3 天一列", sheet.Note);
    }

    [Fact]
    public void DateSpan_AllWeekendSlots_ThrowsInsteadOfReturningFewerColumns()
    {
        // 周六起、每 7 天一列：每一列都落在周末。悄悄少给几列会让表头与设置对不上。
        var settings = Settings("homework-log") with
        {
            SpanCount = 3,
            SpanStepDays = 7,
            SkipWeekends = true,
            SpanStart = new DateOnly(2026, 9, 5),
        };

        var error = Assert.Throws<FormLedgerException>(() =>
            FormSheetBuilder.Build(Template("homework-log"), settings, Roster(1), Today));
        Assert.Contains("周末", error.Message);
    }

    [Fact]
    public void DateSpan_InvalidArguments_AreRejectedWithReadableMessages()
    {
        var roster = Roster(1);

        var zero = Assert.Throws<FormLedgerException>(() => FormSheetBuilder.Build(
            Template("homework-log"), Settings("homework-log") with { SpanCount = 0 }, roster, Today));
        Assert.Contains("列数必须在 1 到 60 之间", zero.Message);

        var tooMany = Assert.Throws<FormLedgerException>(() => FormSheetBuilder.Build(
            Template("homework-log"), Settings("homework-log") with { SpanCount = 61 }, roster, Today));
        Assert.Contains("列数必须在 1 到 60 之间", tooMany.Message);

        var step = Assert.Throws<FormLedgerException>(() => FormSheetBuilder.Build(
            Template("homework-log"), Settings("homework-log") with { SpanStepDays = 0 }, roster, Today));
        Assert.Contains("间隔必须在 1 到 30 天之间", step.Message);
    }

    // ----------------------------- 序号列 / 行标签 / 小组 -----------------------------

    [Fact]
    public void ScoreLog_ExpandsPeriodColumnsWithUnit()
    {
        var sheet = FormSheetBuilder.Build(Template("score-log"), Settings("score-log"), Roster(2), Today);

        Assert.Equal(
            new[] { "第1次", "第2次", "第3次", "第4次", "第5次", "第6次", "第7次", "第8次" },
            sheet.Columns.Skip(3).Take(8).Select(c => c.Header).ToArray());
        Assert.Equal("共 8 次。", sheet.Note);
        Assert.Equal(2, sheet.RowCount);
    }

    [Fact]
    public void DutyRoster_UsesRowLabelsAndNumbersThem()
    {
        var sheet = FormSheetBuilder.Build(Template("duty-roster"), Settings("duty-roster"), null, Today);

        Assert.Equal(6, sheet.RowCount);
        Assert.Equal("1", sheet.Rows[0].Cells[0]);
        Assert.Equal("扫地", sheet.Rows[0].Cells[1]);
        Assert.Equal("关门窗", sheet.Rows[5].Cells[1]);
        Assert.Equal("值日表", sheet.Title);
        Assert.Contains("行数：6", sheet.Subtitle);
    }

    [Fact]
    public void DutyRoster_BlankLabelsFallBackToTemplateLabels()
    {
        var settings = Settings("duty-roster") with { RowLabels = new[] { "  ", "" } };
        var sheet = FormSheetBuilder.Build(Template("duty-roster"), settings, null, Today);
        Assert.Equal(6, sheet.RowCount);
        Assert.Equal("扫地", sheet.Rows[0].Cells[1]);
    }

    [Fact]
    public void DutyRoster_CustomLabelsAreTrimmedAndDeduplicated()
    {
        var settings = Settings("duty-roster") with
        {
            RowLabels = new[] { " 擦黑板 ", "擦黑板", "", "浇花" },
        };
        var sheet = FormSheetBuilder.Build(Template("duty-roster"), settings, null, Today);

        Assert.Equal(2, sheet.RowCount);
        Assert.Equal(new[] { "擦黑板", "浇花" }, sheet.Rows.Select(r => r.Cells[1]).ToArray());
        Assert.Equal(new[] { "1", "2" }, sheet.Rows.Select(r => r.Cells[0]).ToArray());
    }

    [Fact]
    public void GroupPoints_UsesRosterGroupsWhenPresent()
    {
        var sheet = FormSheetBuilder.Build(
            Template("group-points"), Settings("group-points"), Roster(4, withGroups: true), Today);

        Assert.Equal(2, sheet.RowCount);
        Assert.Equal(new[] { "第一组", "第二组" }, sheet.Rows.Select(r => r.Cells[1]).ToArray());
    }

    [Fact]
    public void GroupPoints_GeneratesNumberedGroupsWhenRosterHasNone()
    {
        var settings = Settings("group-points") with { RowCount = 4 };
        var sheet = FormSheetBuilder.Build(Template("group-points"), settings, Roster(3), Today);

        Assert.Equal(4, sheet.RowCount);
        Assert.Equal(new[] { "第1组", "第2组", "第3组", "第4组" }, sheet.Rows.Select(r => r.Cells[1]).ToArray());
    }

    [Fact]
    public void GroupPoints_WithoutRoster_StillGeneratesGroups()
    {
        var sheet = FormSheetBuilder.Build(Template("group-points"), Settings("group-points"), null, Today);
        Assert.Equal(6, sheet.RowCount);
        Assert.Equal("第1组", sheet.Rows[0].Cells[1]);
    }

    [Fact]
    public void BlankTemplates_ProduceNumberedEmptyRows()
    {
        var sheet = FormSheetBuilder.Build(Template("leave-log"), Settings("leave-log"), null, Today);

        Assert.Equal(12, sheet.RowCount);
        Assert.Equal(7, sheet.ColumnCount);
        Assert.Equal(Enumerable.Range(1, 12).Select(n => n.ToString()), sheet.Rows.Select(r => r.Cells[0]));
        Assert.All(sheet.Rows, row => Assert.All(row.Cells.Skip(1), cell => Assert.Equal(string.Empty, cell)));
        Assert.Null(sheet.Note);
    }

    [Fact]
    public void RowCount_OutOfRange_IsRejected()
    {
        var zero = Assert.Throws<FormLedgerException>(() => FormSheetBuilder.Build(
            Template("leave-log"), Settings("leave-log") with { RowCount = 0 }, null, Today));
        Assert.Contains("行数必须在 1 到 500 之间", zero.Message);

        var blank = Assert.Throws<FormLedgerException>(() => FormSheetBuilder.Build(
            Template("roster"), Settings("roster") with { BlankRows = -1 }, Roster(1), Today));
        Assert.Contains("空白行数必须在 0 到 200 之间", blank.Message);
    }

    // ----------------------------- 自定义列 -----------------------------

    [Fact]
    public void CustomColumns_ReplaceTemplateColumns()
    {
        var settings = Settings("roster") with
        {
            Columns = new[]
            {
                new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 10, FormColumn.NameField, Removable: false),
                new FormColumn("group", "小组", FormColumnKind.RosterField, 10, FormColumn.GroupField),
                new FormColumn("note", "备注", FormColumnKind.Blank, 20),
            },
        };
        var sheet = FormSheetBuilder.Build(Template("roster"), settings, Roster(2, withGroups: true), Today);

        Assert.Equal(new[] { "序号", "姓名", "小组", "备注" }, sheet.Columns.Select(c => c.Header).ToArray());
        Assert.Equal(new[] { "1", "苏晚晴", "第一组", "" }, sheet.Rows[0].Cells.ToArray());
    }

    [Fact]
    public void EmptyColumnList_FallsBackToTemplateColumns()
    {
        // 设置里的空列清单表示「还没自定义过」，不是「一张表不要列」。
        var sheet = FormSheetBuilder.Build(
            Template("roster"), Settings("roster") with { Columns = Array.Empty<FormColumn>() }, Roster(1), Today);
        Assert.Equal(new[] { "序号", "学号", "姓名", "性别", "备注" }, sheet.Columns.Select(c => c.Header).ToArray());
    }

    [Fact]
    public void TemplateWithoutColumns_ThrowsInsteadOfProducingAnEmptyTable()
    {
        var empty = new FormTemplate(
            "empty", "空表", "测试", "一列都没有的模板。",
            FormRowSource.Blank, Array.Empty<FormColumn>(), [], 3, 0, null);
        var error = Assert.Throws<FormLedgerException>(() =>
            FormSheetBuilder.Build(empty, FormSheetBuilder.CreateDefault(empty, Today), null, Today));
        Assert.Contains("没有列", error.Message);
    }

    [Fact]
    public void TooManyColumns_IsRejected()
    {
        // 两个 60 列的日期列展开后是 120 列，再加一列序号就超上限。
        var settings = Settings("homework-log") with
        {
            SpanCount = 60,
            Columns = new[]
            {
                new FormColumn("index", "序号", FormColumnKind.Index, 6),
                new FormColumn("span1", "日期", FormColumnKind.Date, 8),
                new FormColumn("span2", "日期", FormColumnKind.Date, 8),
            },
        };
        var error = Assert.Throws<FormLedgerException>(() =>
            FormSheetBuilder.Build(Template("homework-log"), settings, Roster(1), Today));
        Assert.Contains("列数超过 120 列", error.Message);
    }

    [Fact]
    public void CustomColumnWidth_InvalidFallsBackToTen()
    {
        var settings = Settings("roster") with
        {
            Columns = new[]
            {
                new FormColumn("index", "序号", FormColumnKind.Index, double.NaN, Removable: false),
            },
        };
        var sheet = FormSheetBuilder.Build(Template("roster"), settings, Roster(1), Today);
        Assert.Equal(10, sheet.Columns[0].Width);
    }
}
