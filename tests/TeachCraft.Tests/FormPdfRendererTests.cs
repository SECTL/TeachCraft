using FormLedger.Core;
using FormLedger.Core.Export;
using FormLedger.Core.Models;
using FormLedger.Core.Templates;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// 制式的分页规划与 PDF 渲染。规划是纯计算，所以「行不丢不重」「每组重复身份列」
/// 「表格不出页」这些承诺直接断言；渲染只做像素级核对，不做视觉判断。
/// 全部使用合成班级与姓名。
/// </summary>
public sealed class FormPdfRendererTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 9, 7); // 周一

    private static readonly string[] Names = ["苏晚晴", "陈屿", "许砚", "沈青禾", "陆明川", "叶临溪"];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "FormLedgerPdf", Guid.NewGuid().ToString("N"));

    public FormPdfRendererTests() => Directory.CreateDirectory(_root);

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

    private static FormTemplate Template(string id) =>
        FormTemplateCatalog.Find(id) ?? throw new InvalidOperationException($"缺少模板 {id}");

    private static FormSheet Build(
        string templateId,
        FormRoster? roster,
        Func<FormTemplateSettings, FormTemplateSettings>? configure = null)
    {
        var template = Template(templateId);
        var settings = FormSheetBuilder.CreateDefault(template, Today);
        if (configure is not null) settings = configure(settings);
        return FormSheetBuilder.Build(template, settings, roster, Today);
    }

    private static double WidthOf(FormSheet sheet, FormPdfColumnGroup group)
    {
        var total = 0d;
        for (var i = 0; i < group.RepeatCount; i++) total += sheet.Columns[i].Width * FormPdfRenderer.PointsPerWidthUnit;
        for (var i = group.FirstColumn; i < group.EndColumn; i++)
            total += sheet.Columns[i].Width * FormPdfRenderer.PointsPerWidthUnit;
        return total * group.Scale;
    }

    // ----------------------------- 版面选择 -----------------------------

    [Fact]
    public void Plan_NarrowTable_IsOnePortraitGroupAtFullSize()
    {
        var sheet = Build("roster", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);

        Assert.Equal(FormPageOrientation.Portrait, plan.Orientation);
        Assert.Equal(1, plan.PageCount);
        Assert.Equal(1, plan.ColumnGroupCount);
        Assert.Equal(1d, plan.MinScale);
        Assert.Equal(new FormPdfColumnGroup(0, 0, 5, 1d), plan.Pages[0].Group);
        Assert.Equal(FormPdfRenderer.A4WidthPt, plan.PageWidthPt);
        Assert.Equal(FormPdfRenderer.A4HeightPt, plan.PageHeightPt);
        Assert.Equal("纵向 · 共 1 页", plan.Describe());
    }

    [Fact]
    public void Plan_MediumTable_SwitchesToLandscapeWithoutScaling()
    {
        // 默认作业登记表：序号 + 学号 + 姓名 + 10 个日期列 + 备注 = 124 宽度单位 ≈ 651pt。
        var sheet = Build("homework-log", Roster(3));
        Assert.Equal(14, sheet.ColumnCount);

        var plan = FormPdfRenderer.Plan(sheet);

        Assert.Equal(FormPageOrientation.Landscape, plan.Orientation);
        Assert.Equal(1, plan.ColumnGroupCount);
        Assert.Equal(1d, plan.MinScale);
        Assert.Equal(1, plan.PageCount);
        Assert.Equal(FormPdfRenderer.A4HeightPt, plan.PageWidthPt);
        Assert.Equal(FormPdfRenderer.A4WidthPt, plan.PageHeightPt);
    }

    [Fact]
    public void Plan_SlightlyWideTable_ScalesToEightyPercentInsteadOfSplitting()
    {
        // 924pt：横向放不下，缩到八成（739pt）放得下，就不拆页。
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

        var plan = FormPdfRenderer.Plan(sheet);

        Assert.Equal(FormPageOrientation.Landscape, plan.Orientation);
        Assert.Equal(1, plan.ColumnGroupCount);
        Assert.Equal(FormPdfRenderer.MinScale, plan.MinScale);
        Assert.Equal(1, plan.PageCount);
        Assert.Contains("缩放 80%", plan.Describe());
    }

    [Fact]
    public void Plan_VeryWideTable_SplitsColumnsAndRepeatsIdentityColumns()
    {
        // 60 个日期列：远超一页，按原大拆组，每组重复序号 / 学号 / 姓名。
        var sheet = Build("homework-log", Roster(3), s => s with { SpanCount = 60 });
        Assert.Equal(64, sheet.ColumnCount);
        Assert.Equal(3, FormPdfRenderer.IdentityColumnCount(sheet));

        var plan = FormPdfRenderer.Plan(sheet);
        var groups = plan.Pages.Select(page => page.Group).Distinct().ToList();

        Assert.Equal(FormPageOrientation.Landscape, plan.Orientation);
        Assert.Equal(1d, plan.MinScale);
        Assert.True(groups.Count > 1, "这么宽的表必须拆成多组");
        Assert.All(groups, group =>
        {
            Assert.Equal(3, group.RepeatCount);
            Assert.Equal(1d, group.Scale);
        });

        // 各组的数据列首尾相接、不重不漏。
        var covered = new List<int>();
        foreach (var group in groups)
            for (var i = group.FirstColumn; i < group.EndColumn; i++) covered.Add(i);
        Assert.Equal(Enumerable.Range(3, 61), covered);

        Assert.Contains($"列分 {groups.Count} 组", plan.Describe());
    }

    [Fact]
    public void Plan_EveryGroupFitsContentWidth()
    {
        var cases = new (string Template, int Span, int Students)[]
        {
            ("roster", 0, 3),
            ("homework-log", 10, 45),
            ("homework-log", 31, 45),
            ("homework-log", 60, 45),
            ("score-log", 30, 12),
            ("group-points", 40, 6),
        };

        foreach (var (templateId, span, students) in cases)
        {
            var sheet = Build(templateId, Roster(students), s => span > 0 ? s with { SpanCount = span } : s);
            var plan = FormPdfRenderer.Plan(sheet);
            var contentWidth = plan.PageWidthPt - 2 * FormPdfRenderer.MarginPt;

            foreach (var group in plan.Pages.Select(page => page.Group).Distinct())
            {
                Assert.True(WidthOf(sheet, group) <= contentWidth + 1e-6,
                    $"{templateId} span={span}：有一组宽度 {WidthOf(sheet, group):0.##}pt 超出内容区 {contentWidth:0.##}pt");
            }
        }
    }

    [Fact]
    public void Plan_IdentityColumnsAreDroppedWhenTheyWouldEatThePage()
    {
        // 学号与姓名两列就占掉半页以上：重复它们只会让每页都没地方放数据。
        // 整表 326 宽度单位 ≈ 1712pt，缩到八成也放不下一页，必须拆组。
        var sheet = Build("roster", Roster(2), s => s with
        {
            Columns = new[]
            {
                new FormColumn("index", "序号", FormColumnKind.Index, 6),
                new FormColumn("number", "学号", FormColumnKind.RosterField, 40, FormColumn.NumberField),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 40, FormColumn.NameField),
                new FormColumn("a", "甲", FormColumnKind.Blank, 30),
                new FormColumn("b", "乙", FormColumnKind.Blank, 30),
                new FormColumn("c", "丙", FormColumnKind.Blank, 30),
                new FormColumn("d", "丁", FormColumnKind.Blank, 30),
                new FormColumn("e", "戊", FormColumnKind.Blank, 30),
                new FormColumn("f", "己", FormColumnKind.Blank, 30),
                new FormColumn("g", "庚", FormColumnKind.Blank, 30),
                new FormColumn("h", "辛", FormColumnKind.Blank, 30),
            },
        });

        var plan = FormPdfRenderer.Plan(sheet);
        var groups = plan.Pages.Select(page => page.Group).Distinct().ToList();

        Assert.True(groups.Count > 1);
        Assert.All(groups, group => Assert.Equal(0, group.RepeatCount));
        Assert.Equal(0, groups[0].FirstColumn);

        // 身份列不重复之后，三列从头到尾各出现一次。
        var covered = new List<int>();
        foreach (var group in groups)
            for (var i = group.FirstColumn; i < group.EndColumn; i++) covered.Add(i);
        Assert.Equal(Enumerable.Range(0, sheet.ColumnCount), covered);
    }

    [Fact]
    public void Plan_AllIdentityColumns_StillSplitsWithoutRepeating()
    {
        // 整张表只有身份列且宽到放不下：没有可拆的数据列，身份列也不能重复（重复就等于没拆）。
        var sheet = Build("roster", Roster(2), s => s with
        {
            Columns = new[]
            {
                new FormColumn("index", "序号", FormColumnKind.Index, 100),
                new FormColumn("name", "姓名", FormColumnKind.RosterField, 100, FormColumn.NameField),
            },
        });

        Assert.Equal(0, FormPdfRenderer.IdentityColumnCount(sheet));

        var plan = FormPdfRenderer.Plan(sheet);
        var groups = plan.Pages.Select(page => page.Group).Distinct().ToList();

        Assert.Equal(2, groups.Count);
        Assert.All(groups, group => Assert.Equal(0, group.RepeatCount));
        Assert.Equal(new[] { 0, 1 }, groups.Select(group => group.FirstColumn).ToArray());
        Assert.Equal(2, plan.PageCount);
    }

    // ----------------------------- 行覆盖 -----------------------------

    [Fact]
    public void Plan_PagesCoverEveryRowExactlyOncePerColumnGroup()
    {
        var sheet = Build("homework-log", Roster(45), s => s with { SpanCount = 60 });
        var plan = FormPdfRenderer.Plan(sheet);
        var groups = plan.Pages.Select(page => page.Group).Distinct().ToList();

        Assert.Equal(45, sheet.RowCount);

        foreach (var group in groups)
        {
            var rows = plan.Pages.Where(page => page.Group == group).ToList();
            var covered = new List<int>();
            foreach (var page in rows)
                for (var r = page.FirstRow; r < page.FirstRow + page.RowCount; r++) covered.Add(r);

            Assert.Equal(Enumerable.Range(0, sheet.RowCount), covered);
            Assert.All(rows, page => Assert.True(page.RowCount <= plan.RowsPerPage));
            Assert.Equal(0, rows[0].FirstRow);
            Assert.Equal(sheet.RowCount, rows[^1].FirstRow + rows[^1].RowCount);
        }

        Assert.Equal(groups.Count * (int)Math.Ceiling(sheet.RowCount / (double)plan.RowsPerPage), plan.PageCount);
    }

    [Fact]
    public void Plan_RowsPerPageMatchesAvailableHeight()
    {
        var sheet = Build("roster", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);
        var available = plan.PageHeightPt - FormPdfRenderer.MarginPt - FormPdfRenderer.BottomMarginPt
                        - plan.TitleBlockHeight - FormPdfRenderer.HeaderHeightPt;

        Assert.Equal((int)Math.Floor(available / FormPdfRenderer.RowHeightPt(sheet)), plan.RowsPerPage);
        Assert.InRange(plan.RowsPerPage, 15, 25);
        Assert.InRange(plan.TitleLines, 1, 2);
    }

    [Fact]
    public void Plan_LongTitleReservesTwoLines()
    {
        var sheet = Build("roster", Roster(3), s => s with
        {
            Title = "这是一张标题特别长的花名册用来确认标题区会按两行预留高度而不会把表格顶出页面",
        });
        var plan = FormPdfRenderer.Plan(sheet);
        Assert.Equal(2, plan.TitleLines);
    }

    [Fact]
    public void Plan_TooManyPages_IsRejectedWithReadableMessage()
    {
        // 500 人 × 5 组列 × 每页 12 行 ≈ 210 页，超过 200 页上限。
        var sheet = Build("homework-log", Roster(500), s => s with { SpanCount = 60 });
        var error = Assert.Throws<FormLedgerException>(() => FormPdfRenderer.Plan(sheet));
        Assert.Contains("超过 200 页", error.Message);
    }

    [Fact]
    public void Plan_EmptySheet_IsRejected()
    {
        var noRows = new FormSheet("空表", "", null,
            new[] { new FormSheetColumn("序号", 6, FormColumnKind.Index) },
            Array.Empty<FormSheetRow>(), 44);
        var error = Assert.Throws<FormLedgerException>(() => FormPdfRenderer.Plan(noRows));
        Assert.Contains("还没有内容", error.Message);

        var noColumns = new FormSheet("空表", "", null,
            Array.Empty<FormSheetColumn>(),
            new[] { new FormSheetRow(new[] { "" }, false) }, 44);
        Assert.Throws<FormLedgerException>(() => FormPdfRenderer.Plan(noColumns));
    }

    // ----------------------------- 渲染 -----------------------------

    private static SKBitmap? TryRender(FormSheet sheet, FormPdfPlan plan, int pageIndex, double scale = 1.0)
    {
        try
        {
            return SKBitmap.Decode(FormPdfRenderer.RenderPagePng(sheet, plan, pageIndex, scale));
        }
        catch (FormLedgerException ex) when (ex.Message.Contains("中文字体", StringComparison.Ordinal))
        {
            // 本机没有中文字体：像素断言无从谈起，如实跳过（导出路径同样会给出这句提示）。
            return null;
        }
    }

    [Fact]
    public void RenderPagePng_PortraitPageHasA4PixelSizeAt200Dpi()
    {
        var sheet = Build("roster", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);

        using var bitmap = TryRender(sheet, plan, 0);
        if (bitmap is null) return;

        Assert.Equal(1654, bitmap.Width);
        Assert.Equal(2339, bitmap.Height);
    }

    [Fact]
    public void RenderPagePng_LandscapePageIsWiderThanTall()
    {
        var sheet = Build("homework-log", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);

        using var bitmap = TryRender(sheet, plan, 0);
        if (bitmap is null) return;

        Assert.Equal(2339, bitmap.Width);
        Assert.Equal(1654, bitmap.Height);
    }

    [Fact]
    public void RenderPagePng_PreviewScaleChangesPixelsNotLayout()
    {
        var sheet = Build("roster", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);

        using var full = TryRender(sheet, plan, 0);
        using var half = TryRender(sheet, plan, 0, 0.5);
        if (full is null || half is null) return;

        // 半幅预览按页面点数重新换算，不是把全宽的像素数除以 2（2338.58pt → 1169，而不是 1170）。
        var k = FormPdfRenderer.RenderDpi / 72d;
        Assert.Equal((int)Math.Round(plan.PageWidthPt * k * 0.5), half.Width);
        Assert.Equal((int)Math.Round(plan.PageHeightPt * k * 0.5), half.Height);
        Assert.Equal((int)Math.Round(plan.PageWidthPt * k), full.Width);
    }

    [Fact]
    public void RenderPagePng_DrawsHeaderFillOuterBorderAndRowSeparators()
    {
        var sheet = Build("roster", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);

        using var bitmap = TryRender(sheet, plan, 0);
        if (bitmap is null) return;

        var k = FormPdfRenderer.RenderDpi / 72d;
        var tableTop = FormPdfRenderer.MarginPt + plan.TitleBlockHeight;

        // 表头底色 #F1EEE5：取表头左上角、避开文字与边框的一点。
        var fill = bitmap.GetPixel((int)Math.Round((FormPdfRenderer.MarginPt + 2) * k),
            (int)Math.Round((tableTop + 3) * k));
        Assert.Equal(241, fill.Red);
        Assert.Equal(238, fill.Green);
        Assert.Equal(229, fill.Blue);

        // 外框 #85806F：表格左边缘、表头中部。
        var border = bitmap.GetPixel((int)Math.Round(FormPdfRenderer.MarginPt * k),
            (int)Math.Round((tableTop + 15) * k));
        Assert.Equal(133, border.Red);
        Assert.Equal(128, border.Green);
        Assert.Equal(111, border.Blue);

        // 第一行与第二行之间的分隔线：落在数据行里，不能是纯白。
        var separator = bitmap.GetPixel((int)Math.Round((FormPdfRenderer.MarginPt + 3) * k),
            (int)Math.Round((tableTop + FormPdfRenderer.HeaderHeightPt + FormPdfRenderer.RowHeightPt(sheet)) * k));
        Assert.True(separator.Red < 250, $"行分隔线没画出来（读到 {separator}）");

        // 页面右侧与底部的页边距必须是白的：表格没有画到纸外。
        for (var y = 0; y < bitmap.Height; y += 7)
        {
            Assert.Equal(SKColors.White, bitmap.GetPixel(bitmap.Width - 1, y));
        }

        for (var x = 0; x < bitmap.Width; x += 7)
        {
            Assert.Equal(SKColors.White, bitmap.GetPixel(x, bitmap.Height - 1));
        }
    }

    [Fact]
    public void RenderPagePng_EveryPageOfAWideTableRenders()
    {
        var sheet = Build("homework-log", Roster(45), s => s with { SpanCount = 60 });
        var plan = FormPdfRenderer.Plan(sheet);
        Assert.True(plan.PageCount > 1);

        for (var index = 0; index < plan.PageCount; index++)
        {
            using var bitmap = TryRender(sheet, plan, index);
            if (bitmap is null) return;
            Assert.Equal(2339, bitmap.Width);
        }
    }

    [Fact]
    public void RenderPagePng_InvalidArguments_AreRejected()
    {
        var sheet = Build("roster", Roster(3));
        var plan = FormPdfRenderer.Plan(sheet);

        Assert.Throws<FormLedgerException>(() => FormPdfRenderer.RenderPagePng(sheet, plan, -1));
        Assert.Throws<FormLedgerException>(() => FormPdfRenderer.RenderPagePng(sheet, plan, plan.PageCount));
        Assert.Throws<FormLedgerException>(() => FormPdfRenderer.RenderPagePng(sheet, plan, 0, 0));
        Assert.Throws<FormLedgerException>(() => FormPdfRenderer.RenderPagePng(sheet, plan, 0, 5));
    }

    // ----------------------------- 文字排版 -----------------------------

    [Fact]
    public void FitLine_TruncatesWithEllipsisAndNeverExceedsWidth()
    {
        using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei") ?? SKTypeface.Default;
        using var font = new SKFont(typeface, 10.5f);

        Assert.Equal("花名册", FormPdfRenderer.FitLine("花名册", font, 500f));
        Assert.Equal(string.Empty, FormPdfRenderer.FitLine(null, font, 500f));

        var fitted = FormPdfRenderer.FitLine("这是一段很长很长的表头文字", font, 40f);
        Assert.EndsWith("…", fitted);
        Assert.True(font.MeasureText(fitted) <= 40f + 0.5f);
    }

    [Fact]
    public void WrapLines_RespectsMaxLinesAndWidth()
    {
        using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei") ?? SKTypeface.Default;
        using var font = new SKFont(typeface, 10.5f);

        Assert.Empty(FormPdfRenderer.WrapLines("   ", font, 100f, 2));

        var lines = FormPdfRenderer.WrapLines("一二三四五六七八九十甲乙丙丁戊己庚辛", font, 42f, 2);
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.True(font.MeasureText(line) <= 42f + 0.5f));
        Assert.EndsWith("…", lines[^1]);

        var explicitBreak = FormPdfRenderer.WrapLines("第一行\n第二行", font, 500f, 2);
        Assert.Equal(new[] { "第一行", "第二行" }, explicitBreak.ToArray());
    }

    [Fact]
    public void EstimateLines_CountsWideCharactersAsFullEm()
    {
        Assert.Equal(1, FormPdfRenderer.EstimateLines("花名册", 16, 500, 2));
        Assert.Equal(2, FormPdfRenderer.EstimateLines("一二三四五六七八九十", 16, 80, 2));
        Assert.Equal(2, FormPdfRenderer.EstimateLines("一二三四五六七八九十甲乙", 16, 80, 2));
        Assert.Equal(1, FormPdfRenderer.EstimateLines("", 16, 80, 2));
    }

    // ----------------------------- 导出 -----------------------------

    [Fact]
    public void Export_WritesPdfWithPlannedPageCountAndA4Size()
    {
        var sheet = Build("homework-log", Roster(45), s => s with { SpanCount = 31 });
        var plan = FormPdfRenderer.Plan(sheet);
        var path = P("作业登记表.pdf");

        var full = FormPdfRenderer.Export(sheet, path);

        Assert.Equal(Path.GetFullPath(path), full);
        Assert.True(File.Exists(full));

        using var stream = File.OpenRead(full);
        using var document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        Assert.Equal(plan.PageCount, document.PageCount);

        var mediaBox = document.Pages[0].MediaBox;
        Assert.True(Math.Abs(mediaBox.Width - plan.PageWidthPt) <= 1,
            $"页宽 {mediaBox.Width} 应约等于 {plan.PageWidthPt}");
        Assert.True(Math.Abs(mediaBox.Height - plan.PageHeightPt) <= 1,
            $"页高 {mediaBox.Height} 应约等于 {plan.PageHeightPt}");
    }

    [Fact]
    public void Export_LeavesOnlyTheTargetFile()
    {
        var sheet = Build("roster", Roster(3));
        var path = P("花名册.pdf");

        FormPdfRenderer.Export(sheet, path);

        Assert.Equal(new[] { Path.GetFileName(path) }, Directory.GetFiles(_root).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void Export_CreatesMissingDirectory()
    {
        var sheet = Build("roster", Roster(3));
        var path = Path.Combine(_root, "子目录", "花名册.pdf");

        FormPdfRenderer.Export(sheet, path);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Export_RefusesToOverwriteRosterSource()
    {
        var source = P("名单.xlsx");
        File.WriteAllText(source, "x");
        var sheet = Build("roster", Roster(3));

        var error = Assert.Throws<FormLedgerException>(() => FormPdfRenderer.Export(sheet, source, new[] { source }));
        Assert.Contains("导入的名单文件", error.Message);
        Assert.Equal("x", File.ReadAllText(source));

        var other = P("花名册.pdf");
        FormPdfRenderer.Export(sheet, other, new[] { source });
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Export_EmptyPath_IsRejected()
    {
        var sheet = Build("roster", Roster(3));
        Assert.Throws<FormLedgerException>(() => FormPdfRenderer.Export(sheet, "  "));
    }
}
