using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 操作顺序守卫 Wave 4（Todo 4）：
/// 1. ShouldConfirmRematch 覆盖全部 8 条分支（外加 null 学生与空批改字典边界）；
/// 2. MatchStudent 改走 Batch.Rematch，跨学生改匹配与撤回后再匹配均清旧识别与 AI 备注且保留批改；
/// 3. 点击当前页已归属的同一学生且无待确认建议时提前返回，不无故跳走 SelectedPage。
/// </summary>
public sealed class HomeworkRematchConfirmTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "rematch-confirm", Guid.NewGuid().ToString("N"));

    public HomeworkRematchConfirmTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        File.WriteAllText(path, "x");
        return path;
    }

    private static GradingResult SampleGrading(GradingVerdict verdict = GradingVerdict.Correct) =>
        new(verdict, "A", "A", null, 0.95d, null, "fake",
            DateTimeOffset.UtcNow, new NormalizedRect(0.1d, 0.1d, 0.4d, 0.3d), 5d);

    private static PageRecognition SampleRecognition(string digits = "001") =>
        new(RecognitionMethod.FillIn, digits, 0.98, null, DateTimeOffset.UtcNow);

    private (HomeworkBatch Batch, HomeworkStudent S1, HomeworkStudent S2, HomeworkPage P1, HomeworkPage P2)
        NewTwoStudentBatch(int expectedPages = 2)
    {
        var batch = HomeworkBatch.Create("改匹配确认测试");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
        var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
        batch.LoadRoster([cls], [s1, s2]);
        batch.SetExpectedPages(expectedPages);

        Assert.True(batch.TryAddPage(NewSource("p1"), HomeworkPageKind.Image, 1, "h1", 100, 100, out var p1, out _));
        Assert.True(batch.TryAddPage(NewSource("p2"), HomeworkPageKind.Image, 1, "h2", 100, 100, out var p2, out _));
        return (batch, s1, s2, p1!, p2!);
    }

    private static StudentRowViewModel FindStudentRow(BatchWorkspaceViewModel vm, Guid studentId)
    {
        vm.ShowAllStudents = true;
        return Assert.Single(vm.Students, s => s.Id == studentId);
    }

    private static PageItemViewModel FindPageItem(BatchWorkspaceViewModel vm, Guid pageId)
    {
        vm.ShowAllPages = true;
        return Assert.Single(vm.VisiblePages, p => p.Id == pageId);
    }

    // ----------------------------- ShouldConfirmRematch 8 条分支 -----------------------------

    [Fact]
    public void ShouldConfirmRematch_NoSelectedPage_ReturnsFalse()
    {
        var (batch, s1, _, _, _) = NewTwoStudentBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectedPage = null;

        var row1 = FindStudentRow(vm, s1.Id);
        Assert.False(vm.ShouldConfirmRematch(row1));
        Assert.False(vm.ShouldConfirmRematch(null));
    }

    [Fact]
    public void ShouldConfirmRematch_SameStudent_ReturnsFalse()
    {
        var (batch, s1, _, p1, _) = NewTwoStudentBatch(expectedPages: 2);
        batch.Match(p1.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row1 = FindStudentRow(vm, s1.Id);

        Assert.False(vm.ShouldConfirmRematch(row1));
    }

    [Fact]
    public void ShouldConfirmRematch_UnmatchedWithoutGrading_ReturnsFalse()
    {
        var (batch, s1, _, p1, _) = NewTwoStudentBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row1 = FindStudentRow(vm, s1.Id);

        Assert.False(vm.ShouldConfirmRematch(row1));

        // 清除本页批改留下的空字典同样不弹确认。
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal));
        Assert.False(vm.ShouldConfirmRematch(row1));
    }

    [Fact]
    public void ShouldConfirmRematch_MatchedToOtherWithoutGrading_ReturnsFalse()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch();
        batch.Match(p1.Id, s1.Id);

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        Assert.False(vm.ShouldConfirmRematch(row2));
    }

    [Fact]
    public void ShouldConfirmRematch_MatchedToOtherWithGrading_ReturnsTrue()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch();
        batch.Match(p1.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        Assert.True(vm.ShouldConfirmRematch(row2));
    }

    [Fact]
    public void ShouldConfirmRematch_UnmatchedAfterUnmatchButWithGrading_ReturnsTrue()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch(expectedPages: 1);
        batch.Match(p1.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });
        batch.Unmatch(p1.Id);

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        Assert.True(vm.ShouldConfirmRematch(row2));
    }

    [Fact]
    public void ShouldConfirmRematch_TargetStudentIsComplete_ReturnsFalse()
    {
        var (batch, s1, s2, p1, p2) = NewTwoStudentBatch(expectedPages: 1);
        batch.Match(p1.Id, s1.Id);
        batch.Match(p2.Id, s2.Id); // s2 已交齐 1 页
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        Assert.True(row2.IsComplete);
        Assert.False(vm.ShouldConfirmRematch(row2));
    }

    [Fact]
    public void ShouldConfirmRematch_CommittedBatch_ReturnsFalse()
    {
        var (batch, s1, s2, p1, p2) = NewTwoStudentBatch(expectedPages: 2);
        batch.Match(p1.Id, s1.Id);
        batch.Match(p2.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });
        batch.Commit();

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        Assert.False(vm.ShouldConfirmRematch(row2));
    }

    // ----------------------------- MatchStudent 改走 Rematch 与同学生早退 -----------------------------

    [Fact]
    public void MatchStudent_OnMatchedPage_UsesRematch_ClearsRecognition()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch();
        batch.Match(p1.Id, s1.Id);
        batch.SetRecognition(p1.Id, SampleRecognition("001"));
        batch.SetMatchSuggestion(p1.Id, new PageMatchSuggestion(true, "AI 建议 苏晚晴"));
        var grading = new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        };
        batch.SetGrading(p1.Id, grading);

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        vm.MatchStudent(row2);

        Assert.Equal(s2.Id, p1.StudentId);
        Assert.Null(p1.Recognition);
        Assert.Null(p1.MatchSuggestion);
        Assert.Same(grading, p1.Grading);
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public void MatchStudent_AfterUnmatch_StillClearsStaleRecognition()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch(expectedPages: 1);
        batch.Match(p1.Id, s1.Id);
        batch.SetRecognition(p1.Id, SampleRecognition("001"));
        batch.Unmatch(p1.Id);
        Assert.NotNull(p1.Recognition); // Unmatch 本身不改语义

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        vm.MatchStudent(row2);

        Assert.Equal(s2.Id, p1.StudentId);
        Assert.Null(p1.Recognition);
        Assert.Null(p1.MatchSuggestion);
    }

    [Fact]
    public void MatchStudent_ClickingSameStudentWithoutSuggestion_DoesNotJumpSelectedPage()
    {
        var (batch, s1, _, p1, p2) = NewTwoStudentBatch(expectedPages: 2);
        batch.Match(p1.Id, s1.Id); // p1 已匹配给 s1，p2 仍待匹配；s1 未交齐（1/2）
        batch.SetRecognition(p1.Id, SampleRecognition("001"));

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row1 = FindStudentRow(vm, s1.Id);
        Assert.False(row1.IsComplete);
        Assert.Equal(p1.Id, vm.SelectedPage?.Id);

        vm.MatchStudent(row1);

        Assert.Equal(p1.Id, vm.SelectedPage?.Id);
        Assert.NotNull(p1.Recognition);
        Assert.False(vm.CanUndo);
        Assert.Null(p2.StudentId);
    }
}
