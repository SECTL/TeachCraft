using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// todo 27 · 班级进度表：纯行计算（<see cref="ClassProgressIndex"/> / <see cref="ClassProgressRow"/>）
/// 与工作区接线。覆盖：25 名学生 10 题、10 人批满 → 10 行满格 15 行未满；错题数与待人工审查数
/// 与 GradingsOf 逐行一致；多页学生总题 = 页数 × 题数；空批次与不存在的班级筛选给空态 / 提示
/// 而不是空表 / 崩溃；「去批」跳到按题批的该生该题；进度视图与按题批 / 人工批改互斥。
/// 全部使用合成数据与临时文件，不联网、不依赖模型、不开 AI 开关。
/// </summary>
public sealed class ClassProgressTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "class-progress", Guid.NewGuid().ToString("N"));

    public ClassProgressTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private static readonly NormalizedRect Q1 = new(0.05d, 0.05d, 0.30d, 0.20d);

    private static GradingTemplate Template(int questionCount)
    {
        var questions = new List<GradingQuestion>();
        for (var i = 1; i <= questionCount; i++)
            questions.Add(new GradingQuestion(i.ToString(), $"第{i}题", Q1, "3", 2d));
        return new GradingTemplate(Guid.NewGuid(), "进度表模板", 120, 160,
            GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
            GradingScoreMode.Correctness, questions);
    }

    private static GradingResult AiResult(
        GradingVerdict verdict = GradingVerdict.Correct,
        bool needsReview = false) =>
        new(verdict, "作答", "3", null, 0.92d, "模型理由", "fake", DateTimeOffset.UtcNow, Q1, 2d,
            NeedsManualReview: needsReview, ShowScore: true);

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

    /// <summary>studentCount 名学生、每人 eachPages 页（全部匹配），同一个班；返回批次、学生与每生的页。</summary>
    private (HomeworkBatch Batch, HomeworkStudent[] Students, List<HomeworkPage>[] Pages) NewRoster(
        int studentCount, int eachPages)
    {
        var batch = HomeworkBatch.Create("进度批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var students = Enumerable.Range(1, studentCount)
            .Select(i => new HomeworkStudent(Guid.NewGuid(), cls.Id, $"0{i:D2}", $"学生{i}"))
            .ToArray();
        batch.LoadRoster([cls], students);

        var pages = new List<HomeworkPage>[studentCount];
        for (var s = 0; s < studentCount; s++)
        {
            pages[s] = [];
            for (var p = 0; p < eachPages; p++)
            {
                var page = Add(batch, NewSource($"s{s + 1}p{p + 1}"));
                batch.Match(page.Id, students[s].Id);
                pages[s].Add(page);
            }
        }
        return (batch, students, pages);
    }

    private static void GradePage(HomeworkBatch batch, HomeworkPage page, int questionCount,
        Func<int, GradingResult>? resultFor = null)
    {
        var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
        for (var q = 1; q <= questionCount; q++)
            dict[q.ToString()] = resultFor?.Invoke(q) ?? AiResult();
        batch.SetGrading(page.Id, dict);
    }

    private static BatchWorkspaceViewModel Ready(HomeworkBatch batch, GradingTemplate template)
    {
        var vm = new BatchWorkspaceViewModel(batch);
        vm.ConfigureGrading(HomeworkGradingSettings.Default with { Enabled = false }, [template]);
        return vm;
    }

    // ----------------------------- 纯行计算：ClassProgressIndex.Build -----------------------------

    [Fact]
    public void Build_TwentyFiveStudentsTenQuestions_TenRowsFull_AndCountsMatchGradingsRowByRow()
    {
        const int questionCount = 10;
        var template = Template(questionCount);
        var (batch, students, pages) = NewRoster(25, eachPages: 1);

        // 学生 1–10 批满（混入错题与待审查）；11–15 只批前 3 题；16–25 完全没批。
        for (var s = 0; s < 10; s++)
            GradePage(batch, pages[s][0], questionCount, q => AiResult(
                q % 5 == 0 ? GradingVerdict.Incorrect : GradingVerdict.Correct,
                needsReview: q % 7 == 0));
        for (var s = 10; s < 15; s++)
        {
            var dict = new Dictionary<string, GradingResult>(StringComparer.Ordinal);
            for (var q = 1; q <= 3; q++)
                dict[q.ToString()] = AiResult(q == 2 ? GradingVerdict.Incorrect : GradingVerdict.Correct);
            batch.SetGrading(pages[s][0].Id, dict);
        }

        var rows = ClassProgressIndex.Build(batch, template);

        Assert.Equal(25, rows.Count);
        var full = rows.Where(r => r.IsFullProgress()).ToList();
        Assert.Equal(10, full.Count);
        Assert.Equal(15, rows.Count - full.Count);
        Assert.Equal(students.Take(10).Select(s => s.Id).ToHashSet(),
            full.Select(r => r.StudentId).ToHashSet());

        // 错题数 / 待审查数 / 已批数与 GradingsOf 逐行对账。
        foreach (var row in rows)
        {
            var studentPages = batch.PagesOf(row.StudentId);
            var graded = studentPages.Sum(p =>
                template.Questions.Count(q => batch.GradingsOf(p.Id)?.ContainsKey(q.Id) == true));
            var errors = studentPages.Sum(p =>
                batch.GradingsOf(p.Id)?.Values.Count(v => v.Verdict == GradingVerdict.Incorrect) ?? 0);
            var review = studentPages.Sum(p =>
                batch.GradingsOf(p.Id)?.Values.Count(v => v.NeedsManualReview) ?? 0);

            Assert.Equal(graded, row.GradedCount);
            Assert.Equal(questionCount * studentPages.Count, row.TotalCount);
            Assert.Equal(errors, row.ErrorCount);
            Assert.Equal(review, row.ManualReviewCount);
        }

        // 满格学生每人 10 / 10；只批 3 题的学生是 3 / 10；没批的学生是 0 / 10。
        var byStudent = rows.ToDictionary(r => r.StudentId);
        Assert.Equal((10, 10), (byStudent[students[0].Id].GradedCount, byStudent[students[0].Id].TotalCount));
        Assert.Equal((3, 10), (byStudent[students[10].Id].GradedCount, byStudent[students[10].Id].TotalCount));
        Assert.Equal((0, 10), (byStudent[students[24].Id].GradedCount, byStudent[students[24].Id].TotalCount));
        // 学生 1：第 5 / 10 题错 → 2 道错题；第 7 题带待审查 → 1 条待审查。
        Assert.Equal(2, byStudent[students[0].Id].ErrorCount);
        Assert.Equal(1, byStudent[students[0].Id].ManualReviewCount);
        // 完全没批的学生错题与待审查都是 0。
        Assert.Equal(0, byStudent[students[24].Id].ErrorCount);
        Assert.Equal(0, byStudent[students[24].Id].ManualReviewCount);
    }

    [Fact]
    public void Build_MultiPageStudent_TotalIsPagesTimesQuestions()
    {
        var template = Template(2);
        var (batch, students, pages) = NewRoster(1, eachPages: 3);

        GradePage(batch, pages[0][0], 2);                                   // 第 1 页：2 题全批
        batch.SetGrading(pages[0][1].Id, Grading(("1", AiResult())));        // 第 2 页：只批第 1 题
        // 第 3 页：没批。

        var row = Assert.Single(ClassProgressIndex.Build(batch, template));
        Assert.Equal(3, row.PageCount);
        Assert.Equal(3, row.GradedCount);
        Assert.Equal(6, row.TotalCount);
        Assert.False(row.IsFullProgress());
    }

    [Fact]
    public void Build_WithoutTemplate_ZeroTotals_ButCountsStillReadGradings()
    {
        var (batch, students, pages) = NewRoster(2, eachPages: 1);
        batch.SetGrading(pages[0][0].Id, Grading(
            ("1", AiResult(GradingVerdict.Incorrect)),
            ("9", AiResult(GradingVerdict.Correct, needsReview: true))));

        var rows = ClassProgressIndex.Build(batch, null);

        Assert.Equal(2, rows.Count);
        var first = rows.Single(r => r.StudentId == students[0].Id);
        Assert.Equal(0, first.GradedCount);
        Assert.Equal(0, first.TotalCount);
        Assert.Equal(1, first.ErrorCount);
        Assert.Equal(1, first.ManualReviewCount);
    }

    [Fact]
    public void Build_IncludesStudentsWithoutPages_WithZeroProgress()
    {
        var template = Template(2);
        var batch = HomeworkBatch.Create("有名单没页");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        var withPage = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "学生甲");
        var withoutPage = new HomeworkStudent(Guid.NewGuid(), cls.Id, "02", "学生乙");
        batch.LoadRoster([cls], [withPage, withoutPage]);
        var page = Add(batch, NewSource("only-one"));
        batch.Match(page.Id, withPage.Id);

        var rows = ClassProgressIndex.Build(batch, template);

        Assert.Equal(2, rows.Count);
        var empty = rows.Single(r => r.StudentId == withoutPage.Id);
        Assert.Equal(0, empty.PageCount);
        Assert.Equal(0, empty.TotalCount);
        Assert.Equal(0, empty.GradedCount);
        Assert.Equal("八年级2班", rows[0].ClassName);
    }

    [Fact]
    public void Build_IsPure_SameStateGivesSameRows()
    {
        var template = Template(2);
        var (batch, _, pages) = NewRoster(2, eachPages: 1);
        batch.SetGrading(pages[0][0].Id, Grading(("1", AiResult(GradingVerdict.Incorrect))));

        var first = ClassProgressIndex.Build(batch, template);
        var second = ClassProgressIndex.Build(batch, template);

        Assert.Equal(first, second);
    }

    // ----------------------------- 纯计算：去批目标题 -----------------------------

    [Fact]
    public void SuggestQuestion_PrefersFirstUngraded_ThenFirstIncorrect_ThenFirst()
    {
        var template = Template(3);
        var (batch, students, pages) = NewRoster(3, eachPages: 1);
        var graded = students[0].Id;
        var gradedWithIncorrect = students[1].Id;
        var allCorrect = students[2].Id;

        batch.SetGrading(pages[0][0].Id, Grading(
            ("1", AiResult()), ("2", AiResult(GradingVerdict.Incorrect))));
        batch.SetGrading(pages[1][0].Id, Grading(
            ("1", AiResult(GradingVerdict.Incorrect)), ("2", AiResult()), ("3", AiResult())));
        batch.SetGrading(pages[2][0].Id, Grading(
            ("1", AiResult()), ("2", AiResult()), ("3", AiResult())));

        Assert.Equal("3", ClassProgressIndex.SuggestQuestion(batch, template, graded));
        Assert.Equal("1", ClassProgressIndex.SuggestQuestion(batch, template, gradedWithIncorrect));
        Assert.Equal("1", ClassProgressIndex.SuggestQuestion(batch, template, allCorrect));
        // 没有页的学生从第一题开始批。
        var (lonelyBatch, _, _) = NewRoster(1, eachPages: 0);
        Assert.Equal("1", ClassProgressIndex.SuggestQuestion(lonelyBatch, template,
            lonelyBatch.Students[0].Id));
        // 模板里没有题目时无可去之题。
        Assert.Null(ClassProgressIndex.SuggestQuestion(batch, Template(0), graded));
    }

    // ----------------------------- 行 ViewModel：中文文案与导出状态 -----------------------------

    [Fact]
    public void RowViewModel_Texts_SubmissionProgressAndExportStatus()
    {
        var row = new ClassProgressRow(
            Guid.NewGuid(), Guid.NewGuid(), "八年级1班", "学生1", "01",
            PageCount: 1, ExpectedPages: 1, GradedCount: 4, TotalCount: 10,
            ErrorCount: 2, ManualReviewCount: 1);

        var partial = new ClassProgressRowViewModel(row, exported: false);
        Assert.Equal("已交齐", partial.SubmissionText);
        Assert.Equal("已批 4 / 共 10", partial.ProgressText);
        Assert.Equal("未导出", partial.ExportStatusText);
        Assert.False(partial.IsFullProgress);
        Assert.True(partial.HasProgress);
        Assert.Equal(0.4d, partial.ProgressRatio, precision: 3);
        Assert.Equal("学生1", partial.StudentName);
        Assert.Equal("01", partial.Number);
        Assert.Equal("八年级1班", partial.ClassName);
        Assert.Equal(2, partial.ErrorCount);
        Assert.Equal(1, partial.ManualReviewCount);

        var unmatched = new ClassProgressRowViewModel(
            row with { PageCount = 0, GradedCount = 0, TotalCount = 0 }, exported: true);
        Assert.Equal("未匹配", unmatched.SubmissionText);
        Assert.Equal("—", unmatched.ProgressText);
        Assert.False(unmatched.HasProgress);
        Assert.Equal(0d, unmatched.ProgressRatio);
        Assert.Equal("已导出", unmatched.ExportStatusText);
        Assert.False(unmatched.IsFullProgress);

        var missing = new ClassProgressRowViewModel(row with { PageCount = 1, ExpectedPages = 3 }, exported: false);
        Assert.Equal("缺 2 页", missing.SubmissionText);

        var complete = new ClassProgressRowViewModel(row with { GradedCount = 10 }, exported: true);
        Assert.True(complete.IsFullProgress);
        Assert.Equal(1d, complete.ProgressRatio, precision: 3);
        Assert.Equal("已批 10 / 共 10", complete.ProgressText);
    }

    // ----------------------------- 工作区接线 -----------------------------

    [Fact]
    public void Workspace_ProgressRows_MirrorCoreBuild_AndShowTable()
    {
        const int questionCount = 10;
        var template = Template(questionCount);
        var (batch, students, pages) = NewRoster(25, eachPages: 1);
        for (var s = 0; s < 10; s++)
            GradePage(batch, pages[s][0], questionCount);
        for (var s = 10; s < 15; s++)
            batch.SetGrading(pages[s][0].Id, Grading(("1", AiResult())));

        var vm = Ready(batch, template);

        Assert.Equal(25, vm.ProgressRows.Count);
        Assert.Equal(10, vm.ProgressRows.Count(r => r.IsFullProgress));
        Assert.Equal(15, vm.ProgressRows.Count(r => !r.IsFullProgress));
        Assert.True(vm.ShowProgressTable);
        Assert.False(vm.ShowProgressEmptyState);
        Assert.False(vm.ShowProgressNotGradedState);
        Assert.False(vm.ShowProgressFilterEmptyState);
        Assert.Contains("共 25 名学生", vm.ProgressSummary);
        Assert.Contains("已批满 10 人", vm.ProgressSummary);

        // 行数字与纯计算一致（同一份模板逐行对账）。
        var core = ClassProgressIndex.Build(batch, template).ToDictionary(r => r.StudentId);
        foreach (var row in vm.ProgressRows)
        {
            var expected = core[row.StudentId];
            Assert.Equal(expected.GradedCount, row.GradedCount);
            Assert.Equal(expected.TotalCount, row.TotalCount);
            Assert.Equal(expected.ErrorCount, row.ErrorCount);
            Assert.Equal(expected.ManualReviewCount, row.ManualReviewCount);
        }
        // 换模板后总题数跟着变。
        vm.ConfigureGrading(HomeworkGradingSettings.Default with { Enabled = false }, [Template(4)]);
        Assert.All(vm.ProgressRows, r => Assert.Equal(4, r.TotalCount));
    }

    [Fact]
    public void Workspace_ClassFilterAndSearch_NonexistentClassShowsPromptNotCrash()
    {
        var template = Template(2);
        var batch = HomeworkBatch.Create("两班批次");
        var classA = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var classB = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        var students = new[]
        {
            new HomeworkStudent(Guid.NewGuid(), classA.Id, "01", "学生一"),
            new HomeworkStudent(Guid.NewGuid(), classA.Id, "02", "学生二"),
            new HomeworkStudent(Guid.NewGuid(), classB.Id, "01", "学生三"),
        };
        batch.LoadRoster([classA, classB], students);
        foreach (var student in students)
        {
            var page = Add(batch, NewSource(student.Name));
            batch.Match(page.Id, student.Id);
        }
        GradePage(batch, batch.PagesOf(students[0].Id)[0], 2);

        var vm = Ready(batch, template);

        Assert.Equal(3, vm.ProgressRows.Count);

        // 班级筛选：选中一班只剩 2 行；「全部班级」恢复 3 行。
        var filterA = vm.ProgressClassFilters.Single(f => f.DisplayName == "八年级1班");
        vm.ProgressClassFilter = filterA;
        Assert.Equal(2, vm.ProgressRows.Count);
        Assert.All(vm.ProgressRows, r => Assert.Equal(classA.Id, r.ClassId));
        vm.ProgressClassFilter = vm.ProgressClassFilters[0];
        Assert.Equal(3, vm.ProgressRows.Count);

        // 名字搜索：空白忽略；命中姓名；没有命中给空表 + 提示而不是崩溃。
        vm.ProgressSearchText = "   ";
        Assert.Equal(3, vm.ProgressRows.Count);
        vm.ProgressSearchText = "学生三";
        var hit = Assert.Single(vm.ProgressRows);
        Assert.Equal("学生三", hit.StudentName);
        vm.ProgressSearchText = "没有这个名字";
        Assert.Empty(vm.ProgressRows);
        Assert.True(vm.ShowProgressFilterEmptyState);
        Assert.True(vm.ShowProgressTable);

        // 不存在的班级筛选：空表 + 提示，不崩溃。
        vm.ProgressSearchText = string.Empty;
        vm.ProgressClassFilter = new ClassFilterItemViewModel(
            new HomeworkClass(Guid.NewGuid(), "不存在的班级"));
        Assert.Empty(vm.ProgressRows);
        Assert.True(vm.ShowProgressFilterEmptyState);
        Assert.True(vm.ShowProgressTable);
        Assert.False(vm.ShowProgressEmptyState);
        Assert.False(vm.ShowProgressNotGradedState);
    }

    [Fact]
    public void Workspace_EmptyBatch_ShowsEmptyState_NotEmptyTable()
    {
        var vm = new BatchWorkspaceViewModel(HomeworkBatch.Create("空批次"));
        vm.ConfigureGrading(HomeworkGradingSettings.Default with { Enabled = false }, [Template(2)]);

        Assert.True(vm.ShowProgressEmptyState);
        Assert.False(vm.ShowProgressTable);
        Assert.False(vm.ShowProgressNotGradedState);
        Assert.Empty(vm.ProgressRows);
        Assert.False(vm.ShowProgressFilterEmptyState);
        Assert.Equal("共 0 名学生 · 已批满 0 人", vm.ProgressSummary);
    }

    [Fact]
    public void Workspace_BatchWithoutGrading_ShowsNotGradedState_UntilSomethingIsGraded()
    {
        var template = Template(2);
        var (batch, students, pages) = NewRoster(2, eachPages: 1);

        var vm = Ready(batch, template);

        Assert.True(vm.ShowProgressNotGradedState);
        Assert.False(vm.ShowProgressTable);
        Assert.False(vm.ShowProgressEmptyState);

        // 批改一题后（走人工批改写路径，内部刷新）表格出现。
        Assert.True(vm.ApplyManualVerdict(pages[0][0].Id, "1", GradingVerdict.Correct, 2d));
        Assert.False(vm.ShowProgressNotGradedState);
        Assert.True(vm.ShowProgressTable);
        Assert.Equal(2, vm.ProgressRows.Count);
        var graded = vm.ProgressRows.Single(r => r.StudentId == students[0].Id);
        Assert.Equal((1, 2), (graded.GradedCount, graded.TotalCount));
        Assert.False(graded.IsFullProgress); // 1 / 2，未满格
        var untouched = vm.ProgressRows.Single(r => r.StudentId == students[1].Id);
        Assert.Equal((0, 2), (untouched.GradedCount, untouched.TotalCount));
    }

    [Fact]
    public void Workspace_GoGradeStudent_OpensQuestionMajorAtStudentAndFirstUngradedQuestion()
    {
        var template = Template(3);
        var (batch, students, pages) = NewRoster(2, eachPages: 1);
        batch.SetGrading(pages[0][0].Id, Grading(
            ("1", AiResult()), ("2", AiResult(GradingVerdict.Incorrect))));
        var vm = Ready(batch, template);
        vm.IsProgressView = true;

        var row = vm.ProgressRows.Single(r => r.StudentId == students[0].Id);
        vm.GoGradeStudent(row);

        Assert.True(vm.IsQuestionMajor);
        Assert.False(vm.IsProgressView); // 去批后进度表收起
        Assert.Equal("3", vm.QuestionMajorQuestions.Single(q => q.IsSelected).QuestionId);
        Assert.NotNull(vm.SelectedQuestionMajorCard);
        Assert.Equal(students[0].Id, vm.SelectedQuestionMajorCard!.StudentId);
        Assert.True(vm.SelectedQuestionMajorCard.IsSelected);
    }

    [Fact]
    public void Workspace_GoGradeStudent_FullyGradedFallsBackToFirstIncorrect()
    {
        var template = Template(3);
        var (batch, students, pages) = NewRoster(1, eachPages: 1);
        batch.SetGrading(pages[0][0].Id, Grading(
            ("1", AiResult()), ("2", AiResult(GradingVerdict.Incorrect)), ("3", AiResult())));

        var vm = Ready(batch, template);
        vm.GoGradeStudent(vm.ProgressRows[0]);

        Assert.True(vm.IsQuestionMajor);
        Assert.Equal("2", vm.QuestionMajorQuestions.Single(q => q.IsSelected).QuestionId);
    }

    [Fact]
    public void Workspace_GoGradeStudent_WithoutTemplate_OnlyReportsStatus()
    {
        var (batch, _, _) = NewRoster(1, eachPages: 1);
        var vm = new BatchWorkspaceViewModel(batch); // 没有模板

        vm.GoGradeStudent(vm.ProgressRows[0]);

        Assert.False(vm.IsQuestionMajor);
        Assert.Contains("还没有布置作业", vm.StatusText);
    }

    [Fact]
    public void Workspace_ProgressView_IsMutuallyExclusiveWithOtherGradingViews()
    {
        var (batch, _, _) = NewRoster(1, eachPages: 1);
        var vm = Ready(batch, Template(2));

        vm.IsQuestionMajor = true;
        vm.IsProgressView = true;
        Assert.False(vm.IsQuestionMajor);
        Assert.True(vm.IsProgressView);

        vm.IsManualGrading = true;
        Assert.False(vm.IsProgressView);
        Assert.True(vm.IsManualGrading);

        vm.IsProgressView = true;
        Assert.False(vm.IsManualGrading);
        Assert.True(vm.IsProgressView);

        vm.IsProgressView = false;
        Assert.False(vm.IsProgressView);
    }

    [Fact]
    public void Workspace_Abandon_ClearsProgressState()
    {
        var template = Template(2);
        var (batch, _, pages) = NewRoster(2, eachPages: 1);
        GradePage(batch, pages[0][0], 2);

        var vm = Ready(batch, template);
        vm.IsProgressView = true;
        vm.ProgressSearchText = "学生1";
        Assert.Single(vm.ProgressRows);

        vm.Abandon();

        Assert.Empty(vm.ProgressRows);
        Assert.Empty(vm.ProgressClassFilters);
        Assert.False(vm.IsProgressView);
        Assert.Equal(string.Empty, vm.ProgressSearchText);
        Assert.Null(vm.ProgressClassFilter);
    }
}
