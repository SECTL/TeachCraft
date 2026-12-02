using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 26 · 按题横向批改视图：左列题目进度、卡片流（一页一张卡）、卡片勾 / 叉 / 半对与
/// 右侧单生判定面板全部走 todo 16 / 25 的写路径；批量操作「剩余全对 / 剩余全错 / 清空 AI 结果」
/// 绝不覆盖老师改判（IsManual=true）、批量结论保持 IsManual=false、一步撤销；
/// 分页 20 / 40；批改后自动跳转下一位学生；与逐页视图共用同一份 Grading 状态。
/// 全部使用合成数据与临时文件，不联网、不依赖模型、不开 AI 开关。
/// </summary>
public sealed class HomeworkQuestionMajorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "question-major-vm", Guid.NewGuid().ToString("N"));

    public HomeworkQuestionMajorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private static readonly NormalizedRect Q1 = new(0.05d, 0.05d, 0.30d, 0.20d);
    private static readonly NormalizedRect Q2 = new(0.05d, 0.40d, 0.30d, 0.20d);

    private static GradingTemplate Template(GradingScoreMode mode = GradingScoreMode.Correctness) =>
        new(Guid.NewGuid(), "按题批模板", 120, 160, GradingAnswerSource.TeacherAnswerSheet,
            GradingAnswerSheetForm.SameLayoutAsPaper, mode,
            [
                new GradingQuestion("1", "第一题", Q1, "3", 2d),
                new GradingQuestion("2", "第二题", Q2, "4", 3d),
            ]);

    private static HomeworkGradingSettings Settings() =>
        HomeworkGradingSettings.Default with { Enabled = false };

    private static GradingResult AiResult(
        GradingVerdict verdict = GradingVerdict.Correct,
        bool unstable = false,
        bool needsReview = false,
        string? reviewReason = null,
        string? reason = "模型理由",
        string? teacherNote = null,
        bool isManual = false) =>
        new(verdict, "作答", "3", null, 0.92d, reason, "fake", DateTimeOffset.UtcNow, Q1, 2d,
            Unstable: unstable, NeedsManualReview: needsReview, ReviewReason: reviewReason,
            TeacherNote: teacherNote, ShowScore: true, IsManual: isManual);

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

    private static Dictionary<string, GradingResult> Grading(params (string Id, GradingResult Result)[] items)
    {
        var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        foreach (var (id, result) in items) dict[id] = result;
        return dict;
    }

    /// <summary>studentCount 名学生各 pageCounts[s] 页，全部匹配；返回批次、学生与页（按学生页序）。</summary>
    private (HomeworkBatch Batch, HomeworkStudent[] Students, List<HomeworkPage> Pages) NewBatch(
        int studentCount, int[] pageCounts)
    {
        var batch = HomeworkBatch.Create("批次1");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var students = Enumerable.Range(1, studentCount)
            .Select(i => new HomeworkStudent(Guid.NewGuid(), cls.Id, $"0{i}", $"学生{i}"))
            .ToArray();
        batch.LoadRoster([cls], students);

        var pages = new List<HomeworkPage>();
        for (var s = 0; s < pageCounts.Length; s++)
            for (var p = 0; p < pageCounts[s]; p++)
            {
                var page = Add(batch, NewSource($"s{s + 1}p{p + 1}"));
                batch.Match(page.Id, students[s].Id);
                pages.Add(page);
            }
        return (batch, students, pages);
    }

    private static BatchWorkspaceViewModel Ready(HomeworkBatch batch, GradingTemplate template)
    {
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(Settings(), [template]);
        return vm;
    }

    private static PageItemViewModel PageOf(BatchWorkspaceViewModel vm, Guid pageId) =>
        vm.MatchedPages.Single(p => p.Id == pageId);

    // ----------------------------- 左列：题目进度 -----------------------------

    [Fact]
    public void QuestionList_ShowsPerQuestionProgress_FirstQuestionSelectedByDefault()
    {
        var (batch, _, pages) = NewBatch(3, [1, 1, 1]);
        batch.SetGrading(pages[0].Id, Grading(("1", AiResult())));
        batch.SetGrading(pages[1].Id, Grading(("1", AiResult(GradingVerdict.Incorrect))));
        var vm = Ready(batch, Template());

        Assert.Equal(2, vm.QuestionMajorQuestions.Count);
        var row = vm.QuestionMajorQuestions[0];
        Assert.Equal("1", row.QuestionId);
        Assert.Equal("已批 2 / 共 3", row.ProgressText);
        Assert.Equal(2d / 3d, row.ProgressRatio, 6);
        Assert.True(row.IsSelected);                      // 默认选中第一题
        Assert.Equal("已批 0 / 共 3", vm.QuestionMajorQuestions[1].ProgressText);

        Assert.Equal(3, vm.QuestionMajorCardCount);       // 卡片流跟着默认选题
        Assert.True(vm.QuestionMajorCards[0].HasResult);
        Assert.Equal(GradingVerdict.Correct, vm.QuestionMajorCards[0].Result!.Verdict);
        Assert.True(vm.QuestionMajorCards[1].HasResult);
        Assert.Equal(GradingVerdict.Incorrect, vm.QuestionMajorCards[1].Result!.Verdict);
        Assert.False(vm.QuestionMajorCards[2].HasResult); // 第三页没批 → 未批改占位
        Assert.Null(vm.QuestionMajorCards[2].Result);
    }

    [Fact]
    public void Cards_MirrorIndex_UnmatchedExcluded_MultiPageHints()
    {
        var (batch, students, pages) = NewBatch(2, [2, 1]);
        Add(batch, NewSource("pending"));                 // 未匹配页必须排除
        var vm = Ready(batch, Template());

        Assert.Equal(3, vm.QuestionMajorCardCount);
        Assert.Equal([pages[0].Id, pages[1].Id, pages[2].Id],
            vm.QuestionMajorCards.Select(c => c.PageId));
        Assert.Equal("第 1 页", vm.QuestionMajorCards[0].PageHint);
        Assert.Equal("第 2 页", vm.QuestionMajorCards[1].PageHint);
        Assert.Equal(string.Empty, vm.QuestionMajorCards[2].PageHint);
        Assert.Equal(students[0].Name, vm.QuestionMajorCards[0].StudentName);

        vm.SelectQuestionMajorQuestion(vm.QuestionMajorQuestions[1]); // 切题 → 卡片流重建

        Assert.Equal("2", vm.QuestionMajorQuestions[1].QuestionId);
        Assert.True(vm.QuestionMajorQuestions[1].IsSelected);
        Assert.False(vm.QuestionMajorQuestions[0].IsSelected);
        Assert.Equal(3, vm.QuestionMajorCardCount);
    }

    // ----------------------------- 卡片勾 / 叉 / 半对：写路径 -----------------------------

    [Theory]
    [InlineData(GradingScoreMode.Points, true)]
    [InlineData(GradingScoreMode.Correctness, false)]
    public void CardVerdict_UngradedPage_WritesManualResult_WithTemplateScoreMode(
        GradingScoreMode mode, bool expectedShowScore)
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var vm = Ready(batch, Template(mode));

        vm.QuestionMajorCardVerdict(pages[0].Id, GradingVerdict.Incorrect);

        var result = batch.GradingsOf(pages[0].Id)!["1"];
        Assert.Equal(GradingVerdict.Incorrect, result.Verdict);
        Assert.True(result.IsManual);                     // 老师手点 = 人工判定
        Assert.Equal("manual", result.Model);
        Assert.Equal(Q1, result.Rect);
        Assert.Equal(2d, result.Score);                   // 预填模板分值
        Assert.Equal(expectedShowScore, result.ShowScore);
        Assert.Equal("有错", vm.QuestionMajorCards[0].VerdictText);
        Assert.True(vm.CanUndo);

        vm.Undo();
        Assert.Null(batch.GradingsOf(pages[0].Id));       // 一步撤销回「未批改」
    }

    [Fact]
    public void CardVerdict_OverAiResult_ClearsReviewFlags_KeepsReasonAndNote()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var old = Grading(("1", AiResult(GradingVerdict.Unreadable,
            unstable: true, needsReview: true, reviewReason: "低置信度", teacherNote: "书写工整")));
        batch.SetGrading(pages[0].Id, old);
        var vm = Ready(batch, Template());

        vm.QuestionMajorCardVerdict(pages[0].Id, GradingVerdict.Correct);

        var updated = batch.GradingsOf(pages[0].Id)!;
        Assert.NotSame(old, updated);                     // 整份字典被复制替换
        var result = updated["1"];
        Assert.Equal(GradingVerdict.Correct, result.Verdict);
        Assert.True(result.IsManual);
        Assert.False(result.Unstable);
        Assert.False(result.NeedsManualReview);
        Assert.Null(result.ReviewReason);
        Assert.Equal("模型理由", result.Reason);           // 模型理由原样保留
        Assert.Equal("书写工整", result.TeacherNote);      // 评价不被卡片判定清掉
        Assert.True(old["1"].NeedsManualReview);          // 旧字典未被原地改
    }

    [Fact]
    public void CardVerdict_SameVerdictAgain_DoesNotWriteOrAddUndo()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var vm = Ready(batch, Template());

        vm.QuestionMajorCardVerdict(pages[0].Id, GradingVerdict.Partial);
        var first = batch.GradingsOf(pages[0].Id);
        Assert.True(vm.CanUndo);

        vm.QuestionMajorCardVerdict(pages[0].Id, GradingVerdict.Partial); // 再点一次半对

        Assert.Same(first, batch.GradingsOf(pages[0].Id));
        vm.Undo();
        Assert.Null(batch.GradingsOf(pages[0].Id));
        Assert.False(vm.CanUndo);                         // 第二次点击没有追加撤销步
    }

    // ----------------------------- 右侧判定面板 + 作答评价 -----------------------------

    [Fact]
    public void CurrentPanel_VerdictWritesNoteDraft_ModelReasonUntouched_ThenAutoJumps()
    {
        var (batch, _, pages) = NewBatch(2, [1, 1]);
        batch.SetGrading(pages[0].Id, Grading(("1", AiResult())));
        var vm = Ready(batch, Template());
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[0]);

        vm.QuestionMajorNote = "字迹工整，步骤完整";
        vm.QuestionMajorCurrentVerdict(GradingVerdict.Incorrect);

        var result = batch.GradingsOf(pages[0].Id)!["1"];
        Assert.Equal(GradingVerdict.Incorrect, result.Verdict);
        Assert.Equal("字迹工整，步骤完整", result.TeacherNote);   // 评价随判定一起落库
        Assert.Equal("模型理由", result.Reason);                  // 绝不覆盖模型的 Reason
        Assert.True(result.IsManual);

        Assert.True(vm.QuestionMajorAutoJump);                    // 默认开
        Assert.Equal(pages[1].Id, vm.SelectedQuestionMajorCard!.PageId);
        Assert.Equal(string.Empty, vm.QuestionMajorNote);         // 跳转后草稿同步为新卡片的评价
    }

    [Fact]
    public void CurrentPanel_VerdictWithEmptyDraft_PreservesExistingNote()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        batch.SetGrading(pages[0].Id, Grading(("1", AiResult(teacherNote: "已有评语"))));
        var vm = Ready(batch, Template());
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[0]);
        Assert.Equal("已有评语", vm.QuestionMajorNote);            // 选中即带出旧评价

        vm.QuestionMajorNote = string.Empty;
        vm.QuestionMajorCurrentVerdict(GradingVerdict.Correct);

        Assert.Equal("已有评语", batch.GradingsOf(pages[0].Id)!["1"].TeacherNote);
        Assert.Equal(GradingVerdict.Correct, batch.GradingsOf(pages[0].Id)!["1"].Verdict);
    }

    [Fact]
    public void SaveNote_OnlyChangesTeacherNote_ClearsReviewFlags_OneStepUndo()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var old = Grading(("1", AiResult(GradingVerdict.Unreadable,
            unstable: true, needsReview: true, reviewReason: "低置信度")));
        batch.SetGrading(pages[0].Id, old);
        var vm = Ready(batch, Template());
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[0]);

        vm.QuestionMajorNote = "书写工整";
        vm.QuestionMajorSaveNote();

        var result = batch.GradingsOf(pages[0].Id)!["1"];
        Assert.Equal(GradingVerdict.Unreadable, result.Verdict);  // 只写评价，判定不动
        Assert.Equal("书写工整", result.TeacherNote);
        Assert.Equal("模型理由", result.Reason);
        Assert.False(result.Unstable);
        Assert.False(result.NeedsManualReview);                   // 老师看过即清审查标记
        Assert.Null(result.ReviewReason);
        Assert.True(result.IsManual);
        Assert.True(vm.CanUndo);
        vm.QuestionMajorSaveNote();                               // 同一评价再存一次

        Assert.NotSame(old, batch.GradingsOf(pages[0].Id));       // 相同评价不写，仍是第一次保存的字典
        Assert.False(vm.CanRedo);
        vm.Undo();
        Assert.Same(old, batch.GradingsOf(pages[0].Id));          // 一步撤销还原
        Assert.False(vm.CanUndo);                                 // 第二次保存没有追加撤销步
    }

    [Fact]
    public void SaveNote_UnchangedNote_DoesNotWriteOrRecordUndo()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        // 已是老师确认过（IsManual=true）的条目：同一评价再存一次逐项相等，不写、不记撤销。
        batch.SetGrading(pages[0].Id, Grading(("1", AiResult(teacherNote: "书写工整", isManual: true))));
        var vm = Ready(batch, Template());
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[0]);
        Assert.Equal("书写工整", vm.QuestionMajorNote);

        vm.QuestionMajorSaveNote();                               // 草稿与已存评价相同

        Assert.False(vm.CanUndo);
        Assert.Contains("没有变化", vm.StatusText);
    }

    [Fact]
    public void SaveNote_OnUngradedCard_PromptsAndWritesNothing()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var vm = Ready(batch, Template());
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[0]);

        vm.QuestionMajorNote = "写得不错";
        vm.QuestionMajorSaveNote();

        Assert.Contains("先选择判定", vm.StatusText);
        Assert.Null(batch.GradingsOf(pages[0].Id));               // 没凭空造出批改结果
        Assert.False(vm.CanUndo);
    }

    // ----------------------------- 批改后自动跳转 -----------------------------

    [Fact]
    public void AutoJump_ToggleOff_StaysOnSameCard()
    {
        var (batch, _, pages) = NewBatch(2, [1, 1]);
        var vm = Ready(batch, Template());
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[0]);
        vm.QuestionMajorAutoJump = false;

        vm.QuestionMajorCurrentVerdict(GradingVerdict.Correct);

        Assert.False(vm.QuestionMajorAutoJump);
        Assert.Equal(pages[0].Id, vm.SelectedQuestionMajorCard!.PageId);
        Assert.NotNull(batch.GradingsOf(pages[0].Id));
    }

    [Fact]
    public void AutoJump_CrossesPaginationBoundary()
    {
        var (batch, _, pages) = NewBatch(21, [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1]);
        var vm = Ready(batch, Template());

        Assert.Equal(1, vm.QuestionMajorPage);
        Assert.Equal(20, vm.QuestionMajorCards.Count);
        vm.SelectQuestionMajorCard(vm.QuestionMajorCards[19]);    // 第 1 页最后一份

        vm.QuestionMajorCurrentVerdict(GradingVerdict.Correct);

        Assert.Equal(2, vm.QuestionMajorPage);                    // 自动翻到第 2 页
        Assert.Equal(pages[20].Id, vm.SelectedQuestionMajorCard!.PageId);
        Assert.Single(vm.QuestionMajorCards);
    }

    // ----------------------------- 分页 -----------------------------

    [Fact]
    public void Pagination_SizeSelectable_20Or40_AndNavigates()
    {
        var (batch, _, _) = NewBatch(25, Enumerable.Repeat(1, 25).ToArray());
        var vm = Ready(batch, Template());

        Assert.Equal(2, vm.QuestionMajorPageCount);
        Assert.Equal(20, vm.QuestionMajorCards.Count);
        Assert.False(vm.CanQuestionMajorPrevPage);
        Assert.True(vm.CanQuestionMajorNextPage);

        vm.QuestionMajorNextPage();

        Assert.Equal(2, vm.QuestionMajorPage);
        Assert.Equal(5, vm.QuestionMajorCards.Count);
        Assert.False(vm.CanQuestionMajorNextPage);

        vm.QuestionMajorPrevPage();

        Assert.Equal(1, vm.QuestionMajorPage);
        Assert.Equal(20, vm.QuestionMajorCards.Count);

        vm.QuestionMajorPageSize = 40;

        Assert.Equal(40, vm.QuestionMajorPageSize);
        Assert.Equal(1, vm.QuestionMajorPageCount);               // 每页 40 → 一页放下
        Assert.Equal(25, vm.QuestionMajorCards.Count);
        Assert.Equal(1, vm.QuestionMajorPage);

        vm.QuestionMajorPageSize = 30;                            // 只允许 20 / 40

        Assert.Equal(40, vm.QuestionMajorPageSize);
        Assert.Equal(25, vm.QuestionMajorCards.Count);
    }

    // ----------------------------- 批量操作 -----------------------------

    [Fact]
    public void BatchRemainingAllCorrect_LeavesManualUntouched_KeepsIsManualFalse_OneUndoReverts()
    {
        var (batch, _, pages) = NewBatch(3, [1, 1, 1]);
        var (p1, p2, p3) = (pages[0], pages[1], pages[2]);
        var ai = Grading(("1", AiResult(GradingVerdict.Incorrect)));
        var manual = Grading(("1", AiResult(GradingVerdict.Incorrect, isManual: true)));
        batch.SetGrading(p1.Id, ai);
        batch.SetGrading(p2.Id, manual);                          // 老师已改判
        var vm = Ready(batch, Template());

        vm.QuestionMajorBatchRemaining(GradingVerdict.Correct);

        Assert.Equal("剩余全对第 1 题", vm.UndoLabel);
        var after1 = batch.GradingsOf(p1.Id)!;
        Assert.Equal(GradingVerdict.Correct, after1["1"].Verdict);
        Assert.False(after1["1"].IsManual);                       // 批量结论仍属 AI 条目
        Assert.Equal("模型理由", after1["1"].Reason);
        Assert.Same(manual, batch.GradingsOf(p2.Id));             // 老师改判整份字典原样
        Assert.True(batch.GradingsOf(p2.Id)!["1"].IsManual);      // IsManual=true 不被覆盖
        Assert.Equal(GradingVerdict.Incorrect, batch.GradingsOf(p2.Id)!["1"].Verdict);
        Assert.Null(batch.GradingsOf(p3.Id));                     // 没有条目的页不动

        vm.Undo();                                                // 一步撤销

        Assert.Same(ai, batch.GradingsOf(p1.Id));
        Assert.Same(manual, batch.GradingsOf(p2.Id));
        Assert.Null(batch.GradingsOf(p3.Id));
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void BatchRemainingAllIncorrect_ClearsReviewFlags_KeepsIsManualFalse()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        batch.SetGrading(pages[0].Id, Grading(("1", AiResult(
            GradingVerdict.Correct, unstable: true, needsReview: true, reviewReason: "低置信度"))));
        var vm = Ready(batch, Template());

        vm.QuestionMajorBatchRemaining(GradingVerdict.Incorrect);

        var result = batch.GradingsOf(pages[0].Id)!["1"];
        Assert.Equal(GradingVerdict.Incorrect, result.Verdict);
        Assert.False(result.Unstable);
        Assert.False(result.NeedsManualReview);
        Assert.Null(result.ReviewReason);
        Assert.False(result.IsManual);                            // 批量结论不是人工判定
        Assert.Equal("模型理由", result.Reason);
    }

    [Fact]
    public void BatchClearAi_RemovesAiKeepsManual_OneUndoReverts()
    {
        var (batch, _, pages) = NewBatch(3, [1, 1, 1]);
        var (p1, p2, p3) = (pages[0], pages[1], pages[2]);
        var aiOnly = Grading(("1", AiResult()));
        var manualOnly = Grading(("1", AiResult(isManual: true)));
        var mixed = Grading(("1", AiResult(GradingVerdict.Incorrect)), ("2", AiResult()));
        var q2 = mixed["2"];
        batch.SetGrading(p1.Id, aiOnly);
        batch.SetGrading(p2.Id, manualOnly);
        batch.SetGrading(p3.Id, mixed);
        var vm = Ready(batch, Template());

        vm.QuestionMajorBatchClearAi();

        Assert.Equal("清空第 1 题的 AI 结果", vm.UndoLabel);
        Assert.NotNull(batch.GradingsOf(p1.Id));
        Assert.Empty(batch.GradingsOf(p1.Id)!);                   // AI 条目被删，等同未批改
        Assert.Same(manualOnly, batch.GradingsOf(p2.Id));         // 人工判定整份保留
        Assert.Single(batch.GradingsOf(p3.Id)!);                  // 只删本题，别题保留
        Assert.Same(q2, batch.GradingsOf(p3.Id)!["2"]);

        vm.Undo();                                                // 一步撤销全部回退

        Assert.Same(aiOnly, batch.GradingsOf(p1.Id));
        Assert.Same(manualOnly, batch.GradingsOf(p2.Id));
        Assert.Same(mixed, batch.GradingsOf(p3.Id));
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void BatchActions_WithoutSelectedQuestion_PromptAndWriteNothing()
    {
        var (batch, _, pages) = NewBatch(1, [1]);
        var vm = new BatchWorkspaceViewModel(batch);              // 没有模板 → 没有选题

        vm.QuestionMajorBatchRemaining(GradingVerdict.Correct);
        Assert.Contains("选择一道题", vm.StatusText);
        Assert.False(vm.CanUndo);

        vm.QuestionMajorBatchClearAi();
        Assert.Contains("选择一道题", vm.StatusText);
        Assert.False(vm.CanUndo);
        Assert.False(vm.CanEnterQuestionMajor);                   // 没模板按钮置灰
    }

    // ----------------------------- 与逐页视图共用同一份状态 -----------------------------

    [Fact]
    public void SharedState_CardWriteVisibleInPerPageView_AndViceVersa()
    {
        var (batch, _, pages) = NewBatch(2, [1, 1]);
        var vm = Ready(batch, Template());
        vm.IsQuestionMajor = true;

        vm.QuestionMajorCardVerdict(pages[0].Id, GradingVerdict.Incorrect); // 按题批侧改

        Assert.Contains("有错", vm.StatusText);
        vm.SelectPage(PageOf(vm, pages[0].Id));                   // 切到逐页视图看同一份状态
        var row = Assert.Single(vm.GradingQuestions);
        Assert.Equal("1", row.QuestionId);
        Assert.Equal("有错", row.VerdictLabel);
        Assert.Equal("1 处问题", vm.SelectedPage!.GradingBadge);

        vm.OverrideVerdict("1", GradingVerdict.Correct);          // 逐页侧改判

        var card = vm.QuestionMajorCards.Single(c => c.PageId == pages[0].Id);
        Assert.Equal("全对", card.VerdictText);                    // 卡片流立即跟上
        Assert.True(vm.QuestionMajorQuestions[0].IsSelected);
        Assert.Equal("已批 1 / 共 2", vm.QuestionMajorQuestions[0].ProgressText);
    }

    [Fact]
    public void ModeToggle_ExcludesManualGrading_BothWays()
    {
        var (batch, _, _) = NewBatch(1, [1]);
        var vm = new BatchWorkspaceViewModel(batch);

        Assert.False(vm.IsQuestionMajor);                         // 默认关
        Assert.False(vm.IsManualGrading);

        vm.ConfigureGrading(Settings(), [Template()]);
        Assert.True(vm.CanEnterQuestionMajor);

        vm.IsManualGrading = true;
        vm.IsQuestionMajor = true;

        Assert.True(vm.IsQuestionMajor);
        Assert.False(vm.IsManualGrading);                         // 进按题批自动退出人工批改

        vm.IsQuestionMajor = false;
        vm.IsManualGrading = true;

        Assert.False(vm.IsQuestionMajor);                         // 反向同样互斥
        Assert.True(vm.IsManualGrading);
    }
}
