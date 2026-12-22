using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 逐页复核与改判：徽标、逐题清单、改判写入路径、撤销、本页清除与待审查筛选。
/// 全部使用合成数据与临时文件，不联网、不依赖模型。
/// </summary>
public sealed class HomeworkGradingReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "grading-review", Guid.NewGuid().ToString("N"));

    public HomeworkGradingReviewTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private static readonly NormalizedRect Rect = new(0.1d, 0.1d, 0.2d, 0.2d);

    private static GradingResult Result(
        GradingVerdict verdict = GradingVerdict.Correct,
        string? student = "3",
        string? correct = "3",
        string? model = null,
        double? confidence = 0.9d,
        string? reason = null,
        bool unstable = false,
        bool needsReview = false,
        string? reviewReason = null,
        string? teacherNote = null,
        bool isManual = false) =>
        new(verdict, student, correct, model, confidence, reason, "fake", DateTimeOffset.UtcNow,
            Rect, 5d, Unstable: unstable, NeedsManualReview: needsReview, ReviewReason: reviewReason,
            TeacherNote: teacherNote, IsManual: isManual);

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        File.WriteAllText(path, "x");
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            120, 160, out var page, out var error), error);
        return page!;
    }

    /// <summary>两页分别匹配两名学生，页处于编辑态。</summary>
    private (HomeworkBatch Batch, HomeworkPage P1, HomeworkPage P2) NewBatch()
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "陈屿");
        batch.LoadRoster([cls], [a, b]);
        var p1 = Add(batch, NewSource("a"));
        var p2 = Add(batch, NewSource("b"));
        batch.Match(p1.Id, a.Id);
        batch.Match(p2.Id, b.Id);
        return (batch, p1, p2);
    }

    private static Dictionary<string, GradingResult> Grading(params (string Id, GradingResult Result)[] items)
    {
        var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (id, result) in items) dict[id] = result;
        return dict;
    }

    private static PageItemViewModel PageOf(BatchWorkspaceViewModel vm, Guid pageId) =>
        vm.MatchedPages.Single(p => p.Id == pageId);

    // ----------------------------- 页行徽标 -----------------------------

    [Fact]
    public void PageBadge_NoGrading_ShowsNotGraded()
    {
        var (batch, p1, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);

        var page = PageOf(vm, p1.Id);

        Assert.False(page.HasGrading);
        Assert.Equal("未批改", page.GradingBadge);
    }

    [Fact]
    public void PageBadge_AllCorrect_ShowsAllCorrect()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(("1", Result()), ("2", Result())));
        var vm = new BatchWorkspaceViewModel(batch);

        var page = PageOf(vm, p1.Id);

        Assert.True(page.HasGrading);
        Assert.Equal("全对", page.GradingBadge);
    }

    [Fact]
    public void PageBadge_Problems_ShowsProblemCount()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("1", Result()),
            ("2", Result(GradingVerdict.Incorrect)),
            ("3", Result(GradingVerdict.Partial))));
        var vm = new BatchWorkspaceViewModel(batch);

        var page = PageOf(vm, p1.Id);

        Assert.Equal(2, page.GradingProblemCount);
        Assert.Equal("2 处问题", page.GradingBadge);
    }

    [Fact]
    public void PageBadge_ManualReview_TakesPriorityOverProblemCount()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("1", Result(GradingVerdict.Incorrect)),
            ("2", Result(GradingVerdict.Unreadable, needsReview: true, reviewReason: "字迹不清"))));
        var vm = new BatchWorkspaceViewModel(batch);

        var page = PageOf(vm, p1.Id);

        Assert.Equal(1, page.ManualReviewQuestionCount);
        Assert.True(page.GradingNeedsManualReview);
        Assert.Equal("1 题待人工审查", page.GradingBadge);
    }

    [Fact]
    public void PageBadge_EmptyDictionary_IsNotGraded()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>());
        var vm = new BatchWorkspaceViewModel(batch);

        var page = PageOf(vm, p1.Id);

        Assert.False(page.HasGrading);
        Assert.Equal("未批改", page.GradingBadge);
    }

    // ----------------------------- 改判写入路径 -----------------------------

    [Fact]
    public void OverrideVerdict_CopiesWholeDictionary_ReplacesOnlyThatQuestion()
    {
        var (batch, p1, _) = NewBatch();
        var old = Grading(("1", Result()), ("2", Result(correct: "4", student: "4")));
        batch.SetGrading(p1.Id, old);
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.OverrideVerdict("1", GradingVerdict.Incorrect);

        var updated = batch.GradingsOf(p1.Id);
        Assert.NotNull(updated);
        Assert.NotSame(old, updated);
        Assert.Equal(GradingVerdict.Correct, old["1"].Verdict);       // 旧字典未被原地改
        Assert.Equal(GradingVerdict.Incorrect, updated!["1"].Verdict);
        Assert.Same(old["2"], updated["2"]);                          // 未改动的题沿用原结果
        Assert.Equal("改判第 1 题", vm.UndoLabel);
        Assert.Equal("1 处问题", vm.SelectedPage!.GradingBadge);
    }

    [Fact]
    public void OverrideVerdict_ClearsManualFlags_KeepsTeacherNoteAndAnswers()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(("1", Result(
            GradingVerdict.Unreadable,
            student: "3",
            correct: "3",
            model: "3",
            confidence: 0.3d,
            reason: "模型看不清",
            unstable: true,
            needsReview: true,
            reviewReason: "低置信度",
            teacherNote: "书写工整"))));
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.OverrideVerdict("1", GradingVerdict.Correct);

        var result = batch.GradingsOf(p1.Id)!["1"];
        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.False(result.Unstable);
        Assert.False(result.NeedsManualReview);
        Assert.Null(result.ReviewReason);
        Assert.True(result.IsManual);
        Assert.Equal("书写工整", result.TeacherNote);                  // 改判不得覆盖老师评语
        Assert.Equal("3", result.CorrectAnswer);
        Assert.Equal("3", result.StudentAnswer);
        Assert.NotEqual(GradingHighlightKind.ManualReview,
            vm.GradingQuestions.Single().HighlightKind);              // 橙色标记消失
    }

    [Fact]
    public void OverrideVerdict_Undo_RestoresExactOldDictionary()
    {
        var (batch, p1, _) = NewBatch();
        var old = Grading(("1", Result()), ("2", Result()));
        batch.SetGrading(p1.Id, old);
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.OverrideVerdict("1", GradingVerdict.Incorrect);
        Assert.True(vm.CanUndo);
        Assert.Equal("1 处问题", vm.SelectedPage!.GradingBadge);

        vm.Undo();

        Assert.Same(old, batch.GradingsOf(p1.Id));                    // 撤销回到同一份旧字典
        Assert.Equal(GradingVerdict.Correct, batch.GradingsOf(p1.Id)!["1"].Verdict);
        Assert.Equal("全对", vm.SelectedPage!.GradingBadge);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void OverrideVerdict_SameVerdict_DoesNotWriteOrRecordUndo()
    {
        var (batch, p1, _) = NewBatch();
        var old = Grading(("1", Result(isManual: true)));
        batch.SetGrading(p1.Id, old);
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.OverrideVerdict("1", GradingVerdict.Correct);

        Assert.Same(old, batch.GradingsOf(p1.Id));
        Assert.False(vm.CanUndo);
    }

    // ----------------------------- 清除本页 -----------------------------

    [Fact]
    public void ClearSelectedPageGrading_ClearsOnlySelectedPage_AndUndoRestores()
    {
        var (batch, p1, p2) = NewBatch();
        var old1 = Grading(("1", Result()));
        var old2 = Grading(("1", Result()));
        batch.SetGrading(p1.Id, old1);
        batch.SetGrading(p2.Id, old2);
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.ClearSelectedPageGrading();

        Assert.Empty(batch.GradingsOf(p1.Id)!);
        Assert.Same(old2, batch.GradingsOf(p2.Id));                   // 另一页不受影响
        Assert.Equal("未批改", vm.SelectedPage!.GradingBadge);
        Assert.Equal("清除本页批改", vm.UndoLabel);

        vm.Undo();

        Assert.Same(old1, batch.GradingsOf(p1.Id));
    }

    // ----------------------------- 待人工审查筛选 -----------------------------

    [Fact]
    public void ShowOnlyNeedsManualReview_FiltersQuestionsAndPages_AndShowsCount()
    {
        var (batch, p1, p2) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("1", Result(GradingVerdict.Unreadable, needsReview: true, reviewReason: "看不清")),
            ("2", Result()),
            ("3", Result(GradingVerdict.Incorrect))));
        batch.SetGrading(p2.Id, Grading(("1", Result())));
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ShowAllPages = true;
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.ShowOnlyNeedsManualReview = true;

        Assert.Single(vm.VisiblePages);
        Assert.Equal(p1.Id, vm.VisiblePages[0].Id);
        Assert.Single(vm.GradingQuestions);
        Assert.Equal("1", vm.GradingQuestions[0].QuestionId);
        Assert.Equal("共 1 题待审查", vm.ManualReviewSummary);
        Assert.Equal("共 1 题待审查", vm.SelectedPageManualReviewSummary);
        Assert.False(vm.ShowPageFilterEmptyState);
        Assert.False(vm.ShowManualReviewEmptyState);

        vm.ShowOnlyNeedsManualReview = false;

        Assert.Equal(2, vm.VisiblePages.Count);
        Assert.Equal(3, vm.GradingQuestions.Count);
    }

    [Fact]
    public void ShowOnlyNeedsManualReview_ZeroHits_ShowsEmptyStates()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(("1", Result()), ("2", Result())));
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ShowAllPages = true;
        vm.SelectPage(PageOf(vm, p1.Id));

        vm.ShowOnlyNeedsManualReview = true;

        Assert.Empty(vm.VisiblePages);
        Assert.True(vm.ShowPageFilterEmptyState);
        Assert.Equal("没有待人工审查的页。", vm.PageFilterEmptyText);
        Assert.Empty(vm.GradingQuestions);
        Assert.True(vm.ShowManualReviewEmptyState);
        Assert.Equal("共 0 题待审查", vm.ManualReviewSummary);
        Assert.Equal("共 0 题待审查", vm.SelectedPageManualReviewSummary);

        vm.ShowOnlyAiMatchNotes = true;
        Assert.False(vm.ShowOnlyNeedsManualReview);
        Assert.True(vm.ShowPageFilterEmptyState);
        Assert.Equal("当前没有带 AI 建议或说明的页。", vm.PageFilterEmptyText);
    }

    // ----------------------------- 无批改空态与逐题展示 -----------------------------

    [Fact]
    public void SelectedPageWithoutGrading_ShowsNotGradedEmptyState()
    {
        var (batch, p1, _) = NewBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        Assert.True(vm.ShowGradingEmptyState);
        Assert.Equal("本页还没有批改结果。", vm.GradingEmptyText);
        Assert.Empty(vm.GradingQuestions);
        Assert.False(vm.ShowManualReviewEmptyState);
        Assert.Equal("未批改", vm.SelectedPage!.GradingBadge);
    }

    [Fact]
    public void GradingQuestionRow_ShowsTeacherNote_AndHighlightRules()
    {
        var low = new GradingQuestionRowViewModel("1", Result(confidence: 0.4d), _ => { });
        var differs = new GradingQuestionRowViewModel("2", Result(model: "5", correct: "3"), _ => { });
        var unstable = new GradingQuestionRowViewModel("3", Result(unstable: true), _ => { });
        var manual = new GradingQuestionRowViewModel("4", Result(
            needsReview: true, reviewReason: "低置信度", teacherNote: "书写工整，步骤完整"), _ => { });

        Assert.True(low.IsLowConfidence);
        Assert.Equal(GradingHighlightKind.Warning, low.HighlightKind);
        Assert.True(differs.ModelAnswerDiffers);
        Assert.Equal(GradingHighlightKind.Warning, differs.HighlightKind);
        Assert.Equal(GradingHighlightKind.Warning, unstable.HighlightKind);
        Assert.True(manual.NeedsManualReview);
        Assert.Equal(GradingHighlightKind.ManualReview, manual.HighlightKind);
        Assert.Equal("低置信度", manual.ReviewReason);
        Assert.Equal("低置信度", manual.ReviewReasonText);
        Assert.Equal("书写工整，步骤完整", manual.TeacherNote);
        Assert.Equal("书写工整，步骤完整", manual.TeacherNoteText);
        Assert.Equal(5, manual.VerdictOptions.Count);
    }

    [Fact]
    public void GradingQuestionRow_ChangingVerdict_InvokesOverrideCallback()
    {
        GradingVerdict? captured = null;
        var row = new GradingQuestionRowViewModel("1", Result(), verdict => captured = verdict);

        row.SelectedVerdict = GradingVerdictOption.From(GradingVerdict.Partial);

        Assert.Equal(GradingVerdict.Partial, captured);
        Assert.Equal("部分对", row.VerdictLabel);
    }

    [Fact]
    public void GradingQuestions_AreOrderedNaturally()
    {
        var (batch, p1, _) = NewBatch();
        batch.SetGrading(p1.Id, Grading(
            ("10", Result()),
            ("2", Result()),
            ("1", Result())));
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(PageOf(vm, p1.Id));

        Assert.Equal(new[] { "1", "2", "10" }, vm.GradingQuestions.Select(q => q.QuestionId));
    }
}
