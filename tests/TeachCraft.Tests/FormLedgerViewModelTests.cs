using FormLedger.App;
using FormLedger.Core;
using FormLedger.Core.Export;
using FormLedger.Core.Models;
using FormLedger.Core.Persistence;
using FormLedger.Core.Roster;
using FormLedger.Core.Templates;

namespace TeachCraft.Tests;

/// <summary>
/// 制式窗口的视图模型：模板选择、名单共用、每张模板各自的设置、列增删、
/// 预览缩放与导出保护。全部使用合成班级与姓名，工作区只走内存替身。
/// </summary>
public sealed class FormLedgerViewModelTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 9, 7); // 周一

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "FormLedgerVm", Guid.NewGuid().ToString("N"));

    public FormLedgerViewModelTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string P(string name) => Path.Combine(_root, name);

    private static FormLedgerViewModel NewVm(
        InMemoryFormWorkspaceStore? store = null,
        FormRosterImportResult? roster = null)
    {
        var vm = new FormLedgerViewModel(store ?? new InMemoryFormWorkspaceStore(), () => Today);
        if (roster is not null) vm.ApplyRoster(roster);
        return vm;
    }

    /// <summary>只传名单的简写：工作区用新的内存替身。</summary>
    private static FormLedgerViewModel NewVm(FormRosterImportResult roster) => NewVm(null, roster);

    private static FormRosterImportResult Roster(int count = 3, string? sourcePath = null) =>
        new(new FormRoster(
            "八年级1班",
            Enumerable.Range(1, count)
                .Select(n => FormStudent.Create(n.ToString("00"), new[] { "苏晚晴", "陈屿", "许砚", "沈青禾" }[(n - 1) % 4],
                    n % 2 == 0 ? "男" : "女", n <= count / 2 ? "第一组" : "第二组"))
                .ToArray(),
            sourcePath), Array.Empty<string>());

    private static FormTemplate Template(string id) =>
        FormTemplateCatalog.Find(id) ?? throw new InvalidOperationException($"缺少模板 {id}");

    /// <summary>本机没有中文字体时渲染会给出提示而不是出图；那种情况下跳过与像素有关的断言。</summary>
    private static async Task<bool> TryRenderAsync(FormLedgerViewModel vm)
    {
        await vm.RenderPreviewAsync();
        return vm.HasPreview;
    }

    // ----------------------------- 初始状态 -----------------------------

    [Fact]
    public void NewWindow_StartsEmptyAndAsksForRosterNeutrally()
    {
        var vm = NewVm();

        Assert.Equal(20, vm.Templates.Count);
        Assert.Equal("roster", vm.SelectedTemplate.Id);
        Assert.False(vm.HasRoster);
        Assert.Equal(0, vm.StudentCount);
        Assert.Equal("还没有名单", vm.RosterSummary);

        // 没有名单时按名单排行的模板排不出来：给中性提示，不是报错。
        Assert.Null(vm.Sheet);
        Assert.Null(vm.Plan);
        Assert.False(vm.CanExport);
        Assert.Equal(FormSheetBuilder.RosterRequiredMessage, vm.PreviewError);
        Assert.False(vm.StatusIsError);
        Assert.False(vm.HasPreview);
        Assert.Empty(vm.RosterWarnings);
        Assert.Null(vm.SaveError);
    }

    [Fact]
    public void NewWindow_WritesAnEmptyWorkspaceOnce()
    {
        var store = new InMemoryFormWorkspaceStore();
        _ = NewVm(store);

        Assert.Equal(1, store.SaveCount);
        Assert.Empty(store.Load().Workspace.Students);
        Assert.Equal("roster", store.Load().Workspace.SelectedTemplateId);
    }

    [Fact]
    public void NonRosterTemplates_BuildWithoutRoster()
    {
        var vm = NewVm();

        foreach (var id in new[] { "duty-roster", "leave-log", "parent-contact", "group-points" })
        {
            vm.SelectedTemplate = Template(id);
            Assert.True(vm.HasSheet, $"{id} 不该需要名单");
            Assert.True(vm.CanExport);
            Assert.Null(vm.PreviewError);
            Assert.False(vm.StatusIsError);
        }
    }

    [Fact]
    public void SelectingSameTemplateAgain_DoesNothing()
    {
        var vm = NewVm(Roster());
        var sheet = vm.Sheet;
        var invalidations = 0;
        vm.PreviewInvalidated += () => invalidations++;

        vm.SelectedTemplate = vm.SelectedTemplate;

        Assert.Same(sheet, vm.Sheet);
        Assert.Equal(0, invalidations);
    }

    // ----------------------------- 名单 -----------------------------

    [Fact]
    public void ApplyRoster_BuildsRosterSheetForEveryStudent()
    {
        var vm = NewVm(Roster(3));

        Assert.True(vm.HasRoster);
        Assert.Equal(3, vm.StudentCount);
        Assert.Equal("3 名学生 · 2 个小组", vm.RosterSummary);
        Assert.NotNull(vm.Sheet);
        Assert.Equal(3, vm.Sheet!.RowCount);
        Assert.Equal("八年级1班 花名册", vm.Sheet.Title);
        Assert.Equal("苏晚晴", vm.Sheet.Rows[0].Cells[2]);
        Assert.True(vm.CanExport);
        Assert.Null(vm.PreviewError);
    }

    [Fact]
    public void OneRosterIsSharedByEveryTemplate()
    {
        var vm = NewVm(Roster(4));

        vm.SelectedTemplate = Template("homework-log");
        Assert.Equal(4, vm.Sheet!.RowCount);

        vm.SelectedTemplate = Template("score-log");
        Assert.Equal(4, vm.Sheet!.RowCount);

        // 小组积分按名单里的小组分行：同一份名单，换一张表就换一种排法。
        vm.SelectedTemplate = Template("group-points");
        Assert.Equal(2, vm.Sheet!.RowCount);
        Assert.Equal(new[] { "第一组", "第二组" }, vm.Sheet.Rows.Select(r => r.Cells[1]).ToArray());
    }

    [Fact]
    public void ApplyRoster_KeepsClassNameWhenAlreadyTyped()
    {
        var vm = NewVm();
        vm.ClassName = "九年级2班";

        vm.ApplyRoster(Roster(2));

        Assert.Equal("九年级2班", vm.ClassName);
        Assert.Equal("九年级2班 花名册", vm.Sheet!.Title);
    }

    [Fact]
    public void ApplyRoster_UsesRosterClassNameWhenBlank()
    {
        var vm = NewVm();

        vm.ApplyRoster(Roster(2));

        Assert.Equal("八年级1班", vm.ClassName);
    }

    [Fact]
    public void ApplyRoster_ShowsWarningsAndSourceName()
    {
        var vm = NewVm();
        var result = new FormRosterImportResult(
            new FormRoster("八年级1班", new[] { FormStudent.Create("01", "苏晚晴") }, "/tmp/名单.xlsx"),
            new[] { "班级「八年级1班」内存在同名学生「苏晚晴」，请核对。" });

        vm.ApplyRoster(result);

        Assert.True(vm.HasRosterWarnings);
        Assert.Single(vm.RosterWarnings);
        Assert.Equal("名单.xlsx", vm.RosterSourceName);
    }

    [Fact]
    public void ClearRoster_EmptiesRosterButKeepsClassNameAndSettings()
    {
        var vm = NewVm(Roster(3));
        vm.Title = "我的花名册";

        vm.ClearRoster();

        Assert.False(vm.HasRoster);
        Assert.Equal("八年级1班", vm.ClassName);
        Assert.Equal("我的花名册", vm.Title);
        Assert.Null(vm.Sheet);
        Assert.Equal(FormSheetBuilder.RosterRequiredMessage, vm.PreviewError);
        Assert.Empty(vm.RosterWarnings);
    }

    [Fact]
    public void ClassName_UpdatesTitleImmediately()
    {
        var vm = NewVm(Roster(2));

        vm.ClassName = "  九年级2班  ";

        // 输入框保留用户键入的原文，标题用去掉首尾空格后的值。
        Assert.Equal("  九年级2班  ", vm.ClassName);
        Assert.Equal("九年级2班 花名册", vm.Sheet!.Title);
    }

    // ----------------------------- 模板设置 -----------------------------

    [Fact]
    public void SettingsFlags_FollowSelectedTemplate()
    {
        var vm = NewVm(Roster());

        vm.SelectedTemplate = Template("homework-log");
        Assert.True(vm.ShowSpanSettings);
        Assert.True(vm.ShowDateSettings);
        Assert.False(vm.ShowRowCount);
        Assert.False(vm.ShowRowLabels);
        Assert.True(vm.ShowBlankRows);
        Assert.True(vm.ShowGroupColumnButton);
        Assert.Equal("日期列数", vm.SpanUnitLabel);

        vm.SelectedTemplate = Template("score-log");
        Assert.True(vm.ShowSpanSettings);
        Assert.False(vm.ShowDateSettings);
        Assert.Equal("次数", vm.SpanUnitLabel);

        vm.SelectedTemplate = Template("duty-roster");
        Assert.True(vm.ShowSpanSettings);
        Assert.True(vm.ShowRowLabels);
        Assert.Contains("岗位", vm.RowLabelsHint);

        vm.SelectedTemplate = Template("leave-log");
        Assert.False(vm.ShowSpanSettings);
        Assert.True(vm.ShowRowCount);
        Assert.False(vm.ShowBlankRows);
        Assert.False(vm.ShowGroupColumnButton);
        Assert.Contains("整表空白", vm.RowCountHint);

        vm.SelectedTemplate = Template("group-points");
        Assert.True(vm.ShowRowCount);
        Assert.Contains("小组", vm.RowCountHint);
    }

    [Fact]
    public void DateSettings_DriveDateColumns()
    {
        var vm = NewVm(Roster(2));
        vm.SelectedTemplate = Template("homework-log");

        Assert.Equal(10, vm.SpanCount);
        Assert.True(vm.SkipWeekends);
        // 起始日期用本机时区的偏移（日期选择器就是这样给的）；只断言日期部分。
        Assert.NotNull(vm.SpanStart);
        Assert.Equal(Today, DateOnly.FromDateTime(vm.SpanStart!.Value.DateTime));

        var headers = vm.Sheet!.Columns.Skip(3).Take(10).Select(c => c.Header).ToArray();
        Assert.Equal("09-07", headers[0]);
        Assert.Equal("09-18", headers[^1]);

        vm.SpanCount = 3;
        vm.SpanStepDays = 2;
        vm.SkipWeekends = false;
        Assert.Equal(
            new[] { "09-07", "09-09", "09-11" },
            vm.Sheet!.Columns.Skip(3).Take(3).Select(c => c.Header).ToArray());
    }

    [Fact]
    public void EachTemplateKeepsItsOwnSettings()
    {
        var vm = NewVm(Roster(2));

        vm.SelectedTemplate = Template("homework-log");
        vm.SpanCount = 4;
        vm.Title = "作业 A";

        vm.SelectedTemplate = Template("score-log");
        Assert.Equal(8, vm.SpanCount);
        Assert.Equal(string.Empty, vm.Title);
        vm.SpanCount = 6;

        vm.SelectedTemplate = Template("homework-log");
        Assert.Equal(4, vm.SpanCount);
        Assert.Equal("作业 A", vm.Title);

        vm.SelectedTemplate = Template("score-log");
        Assert.Equal(6, vm.SpanCount);
    }

    [Fact]
    public void RowLabelsAndRowCount_AreEditable()
    {
        var vm = NewVm();

        vm.SelectedTemplate = Template("duty-roster");
        Assert.Equal(6, vm.Sheet!.RowCount);

        vm.RowLabelsText = "擦黑板\r\n浇花\n\n  倒垃圾  ";
        Assert.Equal(3, vm.Sheet!.RowCount);
        Assert.Equal(new[] { "擦黑板", "浇花", "倒垃圾" }, vm.Sheet.Rows.Select(r => r.Cells[1]).ToArray());

        vm.SelectedTemplate = Template("leave-log");
        Assert.Equal(12, vm.Sheet!.RowCount);
        vm.RowCount = 20;
        Assert.Equal(20, vm.Sheet!.RowCount);
    }

    [Fact]
    public void BlankRows_AreAppendedToRosterTemplates()
    {
        var vm = NewVm(Roster(3));

        vm.BlankRows = 2;

        Assert.Equal(5, vm.Sheet!.RowCount);
        Assert.Equal(new[] { false, false, false, true, true }, vm.Sheet.Rows.Select(r => r.IsBlank).ToArray());
        Assert.Contains("空白 2 行", vm.Sheet.Subtitle);
    }

    [Fact]
    public void BlankTitle_FallsBackToClassAndTemplateName()
    {
        var vm = NewVm(Roster(1));

        vm.Title = "   ";

        Assert.Equal("八年级1班 花名册", vm.Sheet!.Title);
        vm.Title = "  期末花名册  ";
        Assert.Equal("期末花名册", vm.Sheet!.Title);
    }

    [Fact]
    public void InvalidSetting_ReportsErrorAndBlocksExport_ThenRecovers()
    {
        var vm = NewVm(Roster(2));
        vm.SelectedTemplate = Template("homework-log");

        vm.SpanCount = 0;

        Assert.Null(vm.Sheet);
        Assert.Null(vm.Plan);
        Assert.False(vm.CanExport);
        Assert.NotNull(vm.PreviewError);
        Assert.Contains("列数必须在 1 到 60 之间", vm.PreviewError);
        Assert.True(vm.StatusIsError);
        Assert.Equal(vm.PreviewError, vm.StatusText);

        vm.SpanCount = 5;

        Assert.NotNull(vm.Sheet);
        Assert.True(vm.CanExport);
        Assert.Null(vm.PreviewError);
        Assert.False(vm.StatusIsError);
    }

    // ----------------------------- 列 -----------------------------

    [Fact]
    public void Columns_StartFromTemplateAndCanBeRenamedResizedAndRemoved()
    {
        var vm = NewVm(Roster(2));
        Assert.Equal(5, vm.Columns.Count);

        var note = vm.Columns[4];
        Assert.Equal("备注", note.Header);
        Assert.True(note.CanRemove);

        note.Header = "  家庭住址  ";
        note.Width = 30;
        Assert.Equal(4, vm.Sheet!.ColumnCount - 1);
        Assert.Equal("家庭住址", vm.Sheet.Columns[4].Header);
        Assert.Equal(30, vm.Sheet.Columns[4].Width);

        vm.RemoveColumn(note);
        Assert.Equal(4, vm.Columns.Count);
        Assert.Equal(4, vm.Sheet!.ColumnCount);
    }

    [Fact]
    public void RequiredColumns_CannotBeRemoved()
    {
        var vm = NewVm(Roster(2));

        var index = vm.Columns[0];
        var name = vm.Columns[2];
        Assert.False(index.CanRemove);
        Assert.False(name.CanRemove);

        vm.RemoveColumn(index);
        vm.RemoveColumn(name);

        Assert.Equal(5, vm.Columns.Count);
        Assert.Equal(5, vm.Sheet!.ColumnCount);
    }

    [Fact]
    public void AddBlankColumn_AppendsWithUniqueKeys()
    {
        var vm = NewVm(Roster(2));

        vm.AddBlankColumn();
        vm.AddBlankColumn();

        Assert.Equal(7, vm.Columns.Count);
        Assert.Equal(7, vm.Columns.Select(c => c.Key).Distinct().Count());
        Assert.Equal(new[] { "备注", "备注" }, vm.Columns.Skip(5).Select(c => c.Header).ToArray());
        Assert.Equal(7, vm.Sheet!.ColumnCount);
    }

    [Fact]
    public void AddGroupColumn_AddsRosterGroupOnce()
    {
        var vm = NewVm(Roster(2));

        vm.AddGroupColumn();
        Assert.Equal(6, vm.Columns.Count);
        Assert.Equal("小组", vm.Sheet!.Columns[5].Header);
        Assert.Equal("第一组", vm.Sheet.Rows[0].Cells[5]);

        vm.AddGroupColumn();
        Assert.Equal(6, vm.Columns.Count);
        Assert.Contains("已经有「小组」列", vm.StatusText);
    }

    [Fact]
    public void ResetColumns_RestoresTemplateColumnsButKeepsOtherSettings()
    {
        var vm = NewVm(Roster(2));
        vm.Title = "我的花名册";
        vm.AddBlankColumn();
        vm.Columns[4].Header = "改过的名字";
        Assert.Equal(6, vm.Columns.Count);

        vm.ResetColumns();

        Assert.Equal(5, vm.Columns.Count);
        Assert.Equal(new[] { "序号", "学号", "姓名", "性别", "备注" }, vm.Columns.Select(c => c.Header).ToArray());
        Assert.Equal("我的花名册", vm.Title);
        Assert.Equal("我的花名册", vm.Sheet!.Title);
    }

    [Fact]
    public void ColumnHeader_LeftBlank_KeepsThePreviousHeader()
    {
        var vm = NewVm(Roster(2));

        vm.Columns[4].Header = "   ";

        Assert.Equal("备注", vm.Sheet!.Columns[4].Header);

        vm.Columns[4].Width = null;
        Assert.Equal(22, vm.Sheet!.Columns[4].Width);
    }

    [Fact]
    public void RemovingEveryRemovableColumn_LeavesTheRequiredOnes()
    {
        var vm = NewVm(Roster(2));

        foreach (var column in vm.Columns.Where(c => c.CanRemove).ToList())
            vm.RemoveColumn(column);

        Assert.Equal(new[] { "序号", "姓名" }, vm.Sheet!.Columns.Select(c => c.Header).ToArray());
        Assert.Equal(2, vm.Sheet.RowCount);
    }

    // ----------------------------- 预览与缩放 -----------------------------

    [Fact]
    public async Task RenderPreviewAsync_ProducesPngForCurrentPage()
    {
        var vm = NewVm(Roster(3));
        if (!await TryRenderAsync(vm)) return;

        Assert.True(vm.PreviewPng!.Length > 0);
        Assert.True(vm.HasPreview);
        Assert.False(vm.IsRendering);
        Assert.Contains("preview=True", vm.DescribeState());
    }

    [Fact]
    public async Task RenderPreviewAsync_WithoutSheet_LeavesNoPreview()
    {
        var vm = NewVm();
        await vm.RenderPreviewAsync();

        Assert.False(vm.HasPreview);
        Assert.Null(vm.PreviewPng);
    }

    [Fact]
    public async Task Rebuild_KeepsTheOldPreviewUntilANewOneIsRendered()
    {
        var vm = NewVm(Roster(3));
        if (!await TryRenderAsync(vm)) return;
        var first = vm.PreviewPng;

        vm.Title = "换了个标题";

        // 打字时预览不该闪一下：旧图留到新图渲染好为止。
        Assert.Same(first, vm.PreviewPng);

        if (await TryRenderAsync(vm)) Assert.NotSame(first, vm.PreviewPng);
    }

    [Fact]
    public async Task Rebuild_WhenSheetCannotBeBuilt_DropsTheStalePreview()
    {
        var vm = NewVm(Roster(3));
        vm.SelectedTemplate = Template("homework-log");
        if (!await TryRenderAsync(vm)) return;

        // 参数越界让当前这张表排不出来：上一张预览与现在的设置无关，必须清掉。
        vm.SpanCount = 0;

        Assert.Null(vm.Sheet);
        Assert.False(vm.HasPreview);
        Assert.NotNull(vm.PreviewError);
    }

    [Fact]
    public void PreviewPageIndex_IsClampedToThePlan()
    {
        var vm = NewVm(Roster(3));
        Assert.Equal(1, vm.Plan!.PageCount);
        Assert.Equal("第 1 / 1 页", vm.PreviewPageLabel);
        Assert.False(vm.CanTurnPage);

        vm.PreviewPageIndex = 5;
        Assert.Equal(0, vm.PreviewPageIndex);

        vm.PreviewPageIndex = -3;
        Assert.Equal(0, vm.PreviewPageIndex);
    }

    [Fact]
    public void PreviewPageIndex_RaisesInvalidationOnlyWhenItChanges()
    {
        var vm = NewVm(Roster(45));
        vm.SelectedTemplate = Template("homework-log");
        Assert.True(vm.Plan!.PageCount > 1, "这张表应当排成多页，否则页码永远不变");

        var invalidations = 0;
        vm.PreviewInvalidated += () => invalidations++;

        // 已经在第 1 页：再设 0 不该重新渲染。
        vm.PreviewPageIndex = 0;
        Assert.Equal(0, invalidations);

        // 翻到第 2 页：重新渲染一次。
        vm.PreviewPageIndex = 1;
        Assert.Equal(1, invalidations);
        Assert.Equal($"第 2 / {vm.Plan.PageCount} 页", vm.PreviewPageLabel);

        // 越界被钳回最后一页：页码变了，仍要重新渲染。
        vm.PreviewPageIndex = 99;
        Assert.Equal(2, invalidations);
        Assert.Equal(vm.Plan.PageCount - 1, vm.PreviewPageIndex);

        // 再设同一个越界值：钳回同一个页码，不该重新渲染。
        vm.PreviewPageIndex = 99;
        Assert.Equal(2, invalidations);
    }

    [Fact]
    public void Zoom_ChangesDisplaySizeAndFitRestoresIt()
    {
        var vm = NewVm(Roster(3));
        var width = vm.PreviewDisplayWidth;

        vm.ZoomIn();
        Assert.True(vm.PreviewZoom > 1);
        Assert.True(vm.PreviewDisplayWidth > width);
        Assert.Equal("125%", vm.ZoomText);

        vm.ZoomOut();
        vm.ZoomOut();
        Assert.Equal("80%", vm.ZoomText);

        vm.ZoomFit();
        Assert.Equal(0, vm.PreviewZoom);
        Assert.Equal(string.Empty, vm.ZoomText);
    }

    [Fact]
    public void FitZoom_FollowsViewportSize()
    {
        var vm = NewVm(Roster(3));
        var original = vm.PreviewDisplayWidth;
        var invalidations = 0;
        vm.PreviewInvalidated += () => invalidations++;

        vm.SetViewport(400, 300);
        var narrow = vm.PreviewDisplayWidth;
        Assert.True(narrow < original);
        Assert.Equal(1, invalidations);

        // 同样的尺寸再报一次不该重新渲染。
        vm.SetViewport(400, 300);
        Assert.Equal(1, invalidations);

        vm.SetViewport(2000, 1400);
        Assert.True(vm.PreviewDisplayWidth > narrow);
        Assert.Equal(2, invalidations);

        // 尺寸无效时忽略。
        vm.SetViewport(0, 0);
        Assert.Equal(2, invalidations);
    }

    [Fact]
    public void PreviewSize_IsProportionalToThePage()
    {
        var vm = NewVm(Roster(3));
        vm.PreviewZoom = 1;

        var ratio = vm.PreviewDisplayWidth / vm.PreviewDisplayHeight;
        Assert.Equal(FormPdfRenderer.A4WidthPt / FormPdfRenderer.A4HeightPt, ratio, 6);
        Assert.Equal(FormPdfRenderer.A4WidthPt * FormLedgerViewModel.DipPerPoint, vm.PreviewDisplayWidth, 6);
    }

    [Fact]
    public void PreviewRenderScale_StaysWithinBounds()
    {
        var vm = NewVm(Roster(3));
        Assert.InRange(vm.PreviewRenderScale, 0.25, 1.25);

        vm.SetViewport(200, 150);
        Assert.InRange(vm.PreviewRenderScale, 0.25, 1.25);
    }

    // ----------------------------- 导出 -----------------------------

    [Fact]
    public void ExportXlsx_WritesTheSheet()
    {
        var vm = NewVm(Roster(3));
        var path = P("花名册.xlsx");

        var full = vm.ExportXlsx(path);

        Assert.Equal(Path.GetFullPath(path), full);
        Assert.True(File.Exists(full));
        Assert.DoesNotContain("已导出", vm.StatusText);
    }

    [Fact]
    public void ExportPdf_WritesTheSheet()
    {
        var vm = NewVm(Roster(3));
        var path = P("花名册.pdf");

        try
        {
            var full = vm.ExportPdf(path);
            Assert.Equal(Path.GetFullPath(path), full);
            Assert.True(File.Exists(full));
        }
        catch (FormLedgerException ex) when (ex.Message.Contains("中文字体", StringComparison.Ordinal))
        {
            // 本机没有中文字体：导出路径如实给出提示。
        }
    }

    [Fact]
    public void Export_RefusesToOverwriteTheImportedRosterFile()
    {
        var source = P("名单.xlsx");
        File.WriteAllText(source, "x");
        var vm = NewVm(Roster(2, source));

        var xlsx = Assert.Throws<FormLedgerException>(() => vm.ExportXlsx(source));
        Assert.Contains("导入的名单文件", xlsx.Message);

        var pdf = Assert.Throws<FormLedgerException>(() => vm.ExportPdf(source));
        Assert.Contains("导入的名单文件", pdf.Message);

        Assert.Equal("x", File.ReadAllText(source));

        var other = P("花名册.xlsx");
        vm.ExportXlsx(other);
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Export_WithoutASheet_FailsWithTheReason()
    {
        var vm = NewVm();

        var error = Assert.Throws<FormLedgerException>(() => vm.ExportXlsx(P("花名册.xlsx")));
        Assert.Equal(FormSheetBuilder.RosterRequiredMessage, error.Message);
    }

    [Fact]
    public void SuggestedFileName_UsesSheetTitleAndSafeCharacters()
    {
        var vm = NewVm(Roster(2));
        Assert.Equal("八年级1班 花名册.xlsx", vm.SuggestedFileName(".xlsx"));

        vm.Title = "八年级1班: 花名册/名单";
        Assert.Equal("八年级1班- 花名册-名单.pdf", vm.SuggestedFileName(".pdf"));

        var empty = NewVm();
        Assert.Equal("花名册.xlsx", empty.SuggestedFileName(".xlsx"));
    }

    // ----------------------------- 工作区 -----------------------------

    [Fact]
    public void EveryChange_IsPersistedImmediately()
    {
        var store = new InMemoryFormWorkspaceStore();
        var vm = NewVm(store, Roster(2));
        var afterRoster = store.SaveCount;

        vm.Title = "我的花名册";
        Assert.Equal(afterRoster + 1, store.SaveCount);

        vm.SpanCount = 3;
        Assert.Equal(afterRoster + 2, store.SaveCount);

        var workspace = store.Load().Workspace;
        Assert.Equal("八年级1班", workspace.ClassName);
        Assert.Equal(2, workspace.Students.Count);
        Assert.Equal("我的花名册", workspace.Settings["roster"].Title);
    }

    [Fact]
    public void SaveFailure_IsReportedInsteadOfSilentlyDropped()
    {
        var store = new InMemoryFormWorkspaceStore();
        var vm = NewVm(store, Roster(2));
        Assert.False(vm.HasSaveError);

        store.FailNextSave("磁盘已满。");
        vm.ClassName = "九年级2班";

        Assert.True(vm.HasSaveError);
        Assert.Equal("磁盘已满。", vm.SaveError);

        vm.ClassName = "九年级3班";
        Assert.False(vm.HasSaveError);
        Assert.Null(vm.SaveError);
    }

    [Fact]
    public void Workspace_RoundTripsRosterSelectionAndSettings()
    {
        var store = new InMemoryFormWorkspaceStore();
        var first = NewVm(store, Roster(3));
        first.SelectedTemplate = Template("homework-log");
        first.SpanCount = 12;
        first.SkipWeekends = false;
        first.Title = "作业登记";
        first.AddBlankColumn();

        var second = new FormLedgerViewModel(store, () => Today);

        Assert.Equal("homework-log", second.SelectedTemplate.Id);
        Assert.Equal(3, second.StudentCount);
        Assert.Equal("八年级1班", second.ClassName);
        Assert.Equal(12, second.SpanCount);
        Assert.False(second.SkipWeekends);
        Assert.Equal("作业登记", second.Title);
        Assert.Equal(6, second.Columns.Count);
        Assert.Equal(3, second.Sheet!.RowCount);
        Assert.Null(second.PreviewError);
    }

    [Fact]
    public void CorruptWorkspace_ReportsErrorAndStartsEmpty()
    {
        var dir = P("ws");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "workspace.json"), "{ 坏掉的文件");

        var vm = new FormLedgerViewModel(new FileFormWorkspaceStore(dir), () => Today);

        Assert.False(vm.HasRoster);
        Assert.True(vm.StatusIsError);
        Assert.Contains("备份", vm.StatusText);
    }

    // ----------------------------- 状态 -----------------------------

    [Fact]
    public void DescribeState_ReportsWhatTheWalkthroughNeeds()
    {
        var vm = NewVm(Roster(3));

        Assert.Equal(
            "templates=20; selected=roster; students=3; rows=3; columns=5; pages=1; preview=False; " +
            "ready=True; hint=False; statusError=False",
            vm.DescribeState());

        var empty = NewVm();
        Assert.Contains("ready=False", empty.DescribeState());
        Assert.Contains("hint=True", empty.DescribeState());
        Assert.Contains("statusError=False", empty.DescribeState());
    }

    [Fact]
    public void SheetSummary_DescribesRowsColumnsAndPlan()
    {
        var vm = NewVm(Roster(3));
        Assert.Equal("3 行 × 5 列 · 纵向 · 共 1 页", vm.SheetSummary);

        var empty = NewVm();
        Assert.Equal("尚未生成表格", empty.SheetSummary);
    }

    [Fact]
    public void SetStatus_UpdatesTextAndErrorFlag()
    {
        var vm = NewVm();

        vm.SetStatus("已导入 3 名学生。");
        Assert.Equal("已导入 3 名学生。", vm.StatusText);
        Assert.False(vm.StatusIsError);

        vm.SetStatus("导入失败", error: true);
        Assert.True(vm.StatusIsError);
    }
}
