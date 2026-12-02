using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 17 批改模板编辑器的可测 ViewModel 验收。所有模板都落临时目录里的
/// <see cref="FileGradingTemplateStore"/>，不碰本机真实模板目录，也不联网。
/// </summary>
public sealed class GradingTemplateEditorTests
{
    private sealed class TempStore : IDisposable
    {
        public TempStore()
        {
            Root = Path.Combine(Path.GetTempPath(), "tc-grading-editor-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Root);
            Store = new FileGradingTemplateStore(Root);
        }

        public string Root { get; }
        public FileGradingTemplateStore Store { get; }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(Root, recursive: true); }
            catch (IOException) { /* 临时目录清理失败不影响测试结论 */ }
        }
    }

    private static NormalizedRect Rect(double x = 0.1, double w = 0.2) => new(x, 0.1, w, 0.1);

    private static GradingTemplateViewModel Editor(TempStore temp) => new(temp.Store);

    private static GradingQuestionRow Add(
        GradingTemplateViewModel vm, string id, string? answer = "A", double score = 5, double x = 0.1) =>
        vm.AddRegion(Rect(x), id, "题" + id, score, answer);

    // ------------------------------ 默认值 ------------------------------

    [Fact]
    public void Defaults_AreTeacherAnswerSheet_SameLayout_Correctness()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, vm.AnswerSource);
        Assert.Equal(GradingAnswerSheetForm.SameLayoutAsPaper, vm.AnswerSheetForm);
        Assert.Equal(GradingScoreMode.Correctness, vm.ScoreMode);
        Assert.Empty(vm.Questions);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void AnswerSourceHint_RecommendsPrintedAnswerSheet()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        Assert.Contains("推荐打印答案卷", vm.AnswerSourceHint);
    }

    // ------------------------------ 保存校验 ------------------------------

    [Fact]
    public void ZeroQuestions_DisableSave_AndRejectWithChineseMessage()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        Assert.False(vm.CanSave);
        Assert.False(vm.SaveTemplate());
        Assert.Contains("至少", vm.StatusText);
        Assert.Empty(temp.Store.List());
    }

    [Fact]
    public void DuplicateIds_RejectedWithReadableMessage()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Add(vm, "15");
        Add(vm, "15", "B");

        var ok = vm.TryBuildTemplate(out _, out var error);

        Assert.False(ok);
        Assert.False(vm.SaveTemplate());
        Assert.Contains("15", error);
        Assert.Contains("重复", error);
        Assert.Empty(temp.Store.List());
    }

    [Fact]
    public void TeacherAnswerSheet_WithoutAnyAnswer_RejectedWithImportHint()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Add(vm, "1", null);
        Add(vm, "2", null);

        var ok = vm.TryBuildTemplate(out _, out var error);

        Assert.False(ok);
        Assert.Contains("答案卷", error);
        Assert.False(vm.SaveTemplate());
        Assert.Empty(temp.Store.List());
    }

    [Fact]
    public void AiSolved_WithoutAnswers_CanSave()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        vm.AnswerSource = GradingAnswerSource.AiSolved;
        Add(vm, "1", null);
        Add(vm, "2", null);

        Assert.True(vm.SaveTemplate());
        Assert.Single(temp.Store.List());
    }

    [Fact]
    public void SubQuestionIds_AreAccepted()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Add(vm, "15");
        Add(vm, "15.2", "B");
        Add(vm, "16.3", "C");

        Assert.True(vm.TryBuildTemplate(out var template, out var error), error);
        Assert.Equal(new[] { "15", "15.2", "16.3" }, template!.Questions.Select(q => q.Id));
    }

    // ------------------------------ 往返 ------------------------------

    [Fact]
    public void SaveThenReopen_PreservesEveryField()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        vm.Name = "示例中学 · 数学作业";
        vm.ScoreMode = GradingScoreMode.Points;
        vm.AnswerSource = GradingAnswerSource.TeacherAnswerSheet;
        vm.AnswerSheetForm = GradingAnswerSheetForm.SeparateDocument;
        Add(vm, "1", "A", 5, 0.1);
        Add(vm, "15.2", "B", 3, 0.4);
        Add(vm, "16", "C", 2, 0.7);

        Assert.True(vm.SaveTemplate());
        var savedId = vm.Id;

        var reopened = Editor(temp);
        reopened.LoadTemplates();
        Assert.Contains(reopened.Templates, t => t.Id == savedId);
        Assert.True(reopened.OpenTemplate(savedId));

        Assert.Equal(savedId, reopened.Id);
        Assert.Equal("示例中学 · 数学作业", reopened.Name);
        Assert.Equal(GradingScoreMode.Points, reopened.ScoreMode);
        Assert.Equal(GradingAnswerSource.TeacherAnswerSheet, reopened.AnswerSource);
        Assert.Equal(GradingAnswerSheetForm.SeparateDocument, reopened.AnswerSheetForm);
        Assert.Equal(3, reopened.Questions.Count);

        var expected = new[]
        {
            ("1", "题1", "A", 5d, 0.1d),
            ("15.2", "题15.2", "B", 3d, 0.4d),
            ("16", "题16", "C", 2d, 0.7d),
        };
        for (var i = 0; i < expected.Length; i++)
        {
            var row = reopened.Questions[i];
            Assert.Equal(expected[i].Item1, row.Id);
            Assert.Equal(expected[i].Item2, row.Label);
            Assert.Equal(expected[i].Item3, row.Answer);
            Assert.Equal(expected[i].Item4, row.Score);
            Assert.Equal(Rect(expected[i].Item5), row.Rect);
        }
    }

    [Fact]
    public void SaveAs_CreatesNewId_AndDelete_RemovesFromStore()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Add(vm, "1");
        Assert.True(vm.SaveTemplate());
        var originalId = vm.Id;

        Assert.True(vm.SaveAsTemplate("另一份模板"));
        var copyId = vm.Id;
        Assert.NotEqual(originalId, copyId);
        Assert.Equal(2, temp.Store.List().Count);

        Assert.True(vm.DeleteTemplate(copyId));
        Assert.Single(temp.Store.List());
        Assert.Null(temp.Store.Load(copyId));
    }

    [Fact]
    public void OpenMissingTemplate_ReportsChineseMessage()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        Assert.False(vm.OpenTemplate(Guid.NewGuid()));
        Assert.Contains("找不到", vm.StatusText);
    }

    // ------------------------------ 来源 / 形态联动 ------------------------------

    [Fact]
    public void TeacherOnPaper_LocksFormToSameLayout_AndDisablesEditing()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        vm.AnswerSource = GradingAnswerSource.TeacherOnPaper;

        Assert.Equal(GradingAnswerSheetForm.SameLayoutAsPaper, vm.AnswerSheetForm);
        Assert.False(vm.CanEditAnswerSheetForm);
        Assert.True(vm.ShowAnswerSheetForm);
        Assert.True(vm.ShowImportAnswerSheet);

        vm.AnswerSheetForm = GradingAnswerSheetForm.SeparateDocument;
        Assert.Equal(GradingAnswerSheetForm.SameLayoutAsPaper, vm.AnswerSheetForm);
    }

    [Fact]
    public void TeacherAnswerSheet_ShowsFormAndImport_ButAiSolvedHidesBoth()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        Assert.True(vm.ShowAnswerSheetForm);
        Assert.True(vm.CanEditAnswerSheetForm);
        Assert.True(vm.ShowImportAnswerSheet);

        vm.AnswerSource = GradingAnswerSource.AiSolved;

        Assert.False(vm.ShowAnswerSheetForm);
        Assert.False(vm.ShowImportAnswerSheet);
    }

    [Fact]
    public void BulkSetScores_UpdatesEveryRow()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Add(vm, "1", "A", 5);
        Add(vm, "2", "B", 3);
        Add(vm, "3", "C", 2);

        vm.SetAllScores(7);

        Assert.All(vm.Questions, q => Assert.Equal(7, q.Score));
    }

    [Fact]
    public void BulkSetAnswerSource_AppliesToWholeTemplate()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Add(vm, "1");

        vm.SetAllAnswerSources(GradingAnswerSource.AiSolved);

        Assert.Equal(GradingAnswerSource.AiSolved, vm.AnswerSource);
        Assert.False(vm.ShowImportAnswerSheet);
    }

    // ------------------------------ 区域增删 / 选中高亮 ------------------------------

    [Fact]
    public void Regions_CanBeAddedSelectedAndRemoved()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        var first = Add(vm, "1");
        var second = Add(vm, "2");

        Assert.Equal(2, vm.Questions.Count);

        vm.SelectRegion(second);
        Assert.Same(second, vm.SelectedQuestion);
        Assert.True(second.IsSelected);
        Assert.False(first.IsSelected);

        vm.RemoveSelectedRegion();
        Assert.Single(vm.Questions);
        Assert.Same(first, vm.Questions[0]);
        Assert.Null(vm.SelectedQuestion);
    }

    [Fact]
    public void DraftRegion_ApplyCreatesQuestion_AndCancelClearsDraft()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        vm.StartRegionSelection();
        Assert.True(vm.IsSelectingRegion);
        vm.DraftRect = Rect(0.3);
        vm.ApplyDraftRegion();

        Assert.Single(vm.Questions);
        Assert.Equal(Rect(0.3), vm.Questions[0].Rect);
        // todo 32 ①：加完区域保持框选模式（连续多框），只有「完成框选」才退出。
        Assert.True(vm.IsSelectingRegion);
        Assert.Null(vm.DraftRect);

        vm.StartRegionSelection();
        vm.DraftRect = Rect(0.6);
        vm.CancelRegionSelection();
        Assert.Single(vm.Questions);
        Assert.Null(vm.DraftRect);
    }

    // ------------------------------ 答案卷导入回调 ------------------------------

    [Fact]
    public async Task ImportAnswerSheet_WithoutCallback_ShowsClearChineseMessage()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        Assert.Null(vm.ImportAnswerSheetAsync);

        await vm.RunImportAnswerSheetAsync();

        Assert.Contains("尚未启用", vm.StatusText);
        Assert.Contains("答案卷", vm.StatusText);
    }

    [Fact]
    public async Task ImportAnswerSheet_WithCallback_InvokesIt()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);
        var calls = 0;
        vm.ImportAnswerSheetAsync = () => { calls++; return Task.CompletedTask; };

        await vm.RunImportAnswerSheetAsync();

        Assert.Equal(1, calls);
    }

    // ------------------------------ 步骤条 ------------------------------

    [Fact]
    public void StepBar_DefaultsToFirst_AndCanSwitch()
    {
        using var temp = new TempStore();
        var vm = Editor(temp);

        Assert.Equal(1, vm.CurrentStep);
        Assert.True(vm.IsStep1Active);
        Assert.False(vm.IsStep2Active);

        vm.SetStep(2);
        Assert.True(vm.IsStep2Active);
        Assert.False(vm.IsStep1Active);
    }

    // ------------------------------ 样式白名单 ------------------------------

    [Fact]
    public void Window_UsesOnlyWhitelistedStyleClasses_AndDefinesNoLocalStyles()
    {
        var xaml = RepoRoot.Read("src/Homework.App/Grading/GradingTemplateWindow.axaml");

        Assert.DoesNotContain("<Style Selector=", xaml, StringComparison.Ordinal);

        string[] whitelist =
        [
            "panel", "chart-card", "inspector-section", "section-title", "eyebrow",
            "primary", "ghost", "link", "mode", "active", "segment", "segmented",
            "field", "field-label", "search", "helper", "chip", "roster", "seat-tag",
            "seat-cell", "selected", "assigned", "top", "accent-outline", "question-cell",
        ];

        foreach (var token in StyleTokens(xaml))
            Assert.Contains(token, whitelist);

        var codeBehind = RepoRoot.Read("src/Homework.App/Grading/GradingTemplateWindow.axaml.cs");
        Assert.DoesNotContain("Classes.Add(", codeBehind, StringComparison.Ordinal);
    }

    private static IEnumerable<string> StyleTokens(string xaml)
    {
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(xaml, "Classes=\"([^\"]+)\""))
        {
            foreach (var token in m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                yield return token;
        }

        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(xaml, "Classes\\.([A-Za-z][A-Za-z0-9]*)="))
            yield return m.Groups[1].Value;
    }
}
