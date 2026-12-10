using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 操作顺序守卫 Wave 5（Todo 5）：
/// 1. TryMatchStudentWithConfirmAsync 4 条核心路径（零弹窗直配 / 取消不改匹配 / 确认才改匹配 / 弹窗期切页放弃）
///    以及弹窗期间目标学生变满或上下文失效的防漂移保护；
/// 2. HomeworkWindow.axaml.cs 接线契约断言（OnMatchStudent 异步防重入、ConfirmDialog、ConfirmRosterReplaceAsync、
///    Live IPC recordedInUndoStack 不再硬编码 true）。
/// </summary>
public sealed class HomeworkRematchConfirmWiringTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "rematch-wiring", Guid.NewGuid().ToString("N"));

    public HomeworkRematchConfirmWiringTests() => Directory.CreateDirectory(_root);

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

    private static GradingResult SampleGrading() =>
        new(GradingVerdict.Correct, "A", "A", null, 0.95d, null, "fake",
            DateTimeOffset.UtcNow, new NormalizedRect(0.1d, 0.1d, 0.4d, 0.3d), 5d);

    private static PageRecognition SampleRecognition(string digits = "001") =>
        new(RecognitionMethod.FillIn, digits, 0.98, null, DateTimeOffset.UtcNow);

    private (HomeworkBatch Batch, HomeworkStudent S1, HomeworkStudent S2, HomeworkPage P1, HomeworkPage P2)
        NewTwoStudentBatch(int expectedPages = 2)
    {
        var batch = HomeworkBatch.Create("改匹配接线测试");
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

    // ----------------------------- TryMatchStudentWithConfirmAsync 行为路径 -----------------------------

    [Fact]
    public async Task TryMatchStudentWithConfirmAsync_NoConfirmNeeded_MatchesDirectlyWithoutDialog()
    {
        var (batch, s1, _, p1, _) = NewTwoStudentBatch();
        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row1 = FindStudentRow(vm, s1.Id);

        var confirmCalls = 0;
        var matched = await HomeworkWindow.TryMatchStudentWithConfirmAsync(
            vm, row1,
            (_, _) =>
            {
                confirmCalls++;
                return Task.FromResult(false);
            });

        Assert.True(matched);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(s1.Id, p1.StudentId);
    }

    [Fact]
    public async Task TryMatchStudentWithConfirmAsync_GradedPage_CancelDialog_DoesNotRematch()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch();
        batch.Match(p1.Id, s1.Id);
        batch.SetRecognition(p1.Id, SampleRecognition("001"));
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
            ["2"] = SampleGrading(),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        var seenCount = -1;
        string? seenName = null;
        var matched = await HomeworkWindow.TryMatchStudentWithConfirmAsync(
            vm, row2,
            (count, name) =>
            {
                seenCount = count;
                seenName = name;
                return Task.FromResult(false);
            });

        Assert.False(matched);
        Assert.Equal(2, seenCount);
        Assert.Equal("陈屿", seenName);
        Assert.Equal(s1.Id, p1.StudentId);
        Assert.NotNull(p1.Recognition);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task TryMatchStudentWithConfirmAsync_GradedPage_ConfirmDialog_RematchesAndClearsRecognition()
    {
        var (batch, s1, s2, p1, _) = NewTwoStudentBatch();
        batch.Match(p1.Id, s1.Id);
        batch.SetRecognition(p1.Id, SampleRecognition("001"));
        var grading = new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
            ["2"] = SampleGrading(),
        };
        batch.SetGrading(p1.Id, grading);

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);

        var seenCount = -1;
        string? seenName = null;
        var matched = await HomeworkWindow.TryMatchStudentWithConfirmAsync(
            vm, row2,
            (count, name) =>
            {
                seenCount = count;
                seenName = name;
                return Task.FromResult(true);
            });

        Assert.True(matched);
        Assert.Equal(2, seenCount);
        Assert.Equal("陈屿", seenName);
        Assert.Equal(s2.Id, p1.StudentId);
        Assert.Null(p1.Recognition);
        Assert.Same(grading, p1.Grading);
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task TryMatchStudentWithConfirmAsync_PageSwitchedWhileConfirming_AbortsRematch()
    {
        var (batch, s1, s2, p1, p2) = NewTwoStudentBatch();
        batch.Match(p1.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);
        var dialogGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task = HomeworkWindow.TryMatchStudentWithConfirmAsync(
            vm, row2, (_, _) => dialogGate.Task);

        // 等待确认弹窗期间切到另一页。
        vm.SelectPage(FindPageItem(vm, p2.Id));
        dialogGate.SetResult(true);

        var matched = await task;

        Assert.False(matched);
        Assert.Equal(s1.Id, p1.StudentId);
        Assert.Null(p2.StudentId);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task TryMatchStudentWithConfirmAsync_StudentBecomesCompleteWhileConfirming_AbortsRematch()
    {
        var (batch, s1, s2, p1, p2) = NewTwoStudentBatch(expectedPages: 1);
        batch.Match(p1.Id, s1.Id);
        batch.SetGrading(p1.Id, new Dictionary<string, GradingResult>(StringComparer.Ordinal)
        {
            ["1"] = SampleGrading(),
        });

        var vm = new BatchWorkspaceViewModel(batch);
        vm.SelectPage(FindPageItem(vm, p1.Id));
        var row2 = FindStudentRow(vm, s2.Id);
        var dialogGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task = HomeworkWindow.TryMatchStudentWithConfirmAsync(
            vm, row2, (_, _) => dialogGate.Task);

        // 弹窗等待期间，外部改动把 p2 匹配给 s2（此时 s2 已达应交 1 页并交齐，且 vm.Students 已重建）。
        Assert.True(vm.ApplyExternalMutation("外部匹配", b => b.Match(p2.Id, s2.Id)));
        dialogGate.SetResult(true);

        var matched = await task;

        Assert.False(matched);
        Assert.Equal(s1.Id, p1.StudentId);
        Assert.Equal(s2.Id, p2.StudentId);
    }

    [Fact]
    public async Task TryMatchStudentWithConfirmAsync_InvalidatedWhileConfirming_AbortsRematch()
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
        var dialogGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillValid = true;

        var task = HomeworkWindow.TryMatchStudentWithConfirmAsync(
            vm, row2, (_, _) => dialogGate.Task, () => stillValid);

        stillValid = false;
        dialogGate.SetResult(true);

        var matched = await task;

        Assert.False(matched);
        Assert.Equal(s1.Id, p1.StudentId);
    }

    // ----------------------------- HomeworkWindow.axaml.cs 接线契约 -----------------------------

    [Fact]
    public void HomeworkWindow_Wiring_RematchConfirmAndRosterReplaceAndLiveUndoFlag()
    {
        var source = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));

        Assert.Contains("private bool _rematchConfirmOpen;", source, StringComparison.Ordinal);

        var matchStart = source.IndexOf("private async void OnMatchStudent(", StringComparison.Ordinal);
        Assert.True(matchStart >= 0, "OnMatchStudent 必须改为 async void 以串联改匹配确认弹窗。");
        var matchEnd = source.IndexOf("private void OnDeletePage(", matchStart, StringComparison.Ordinal);
        Assert.True(matchEnd > matchStart);
        var matchBody = source[matchStart..matchEnd];

        Assert.Contains("_rematchConfirmOpen", matchBody, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsBusy", matchBody, StringComparison.Ordinal);
        Assert.Contains("TryMatchStudentWithConfirmAsync", matchBody, StringComparison.Ordinal);
        Assert.Contains("ConfirmDialog.ShowAsync", matchBody, StringComparison.Ordinal);
        Assert.Contains("该页已有批改结果", matchBody, StringComparison.Ordinal);
        Assert.Contains("这些批改会算作『", matchBody, StringComparison.Ordinal);
        Assert.Contains("的成绩，导出也会写进该生的文件", matchBody, StringComparison.Ordinal);
        Assert.Contains("仍要改匹配", matchBody, StringComparison.Ordinal);
        Assert.Contains("ErrorText.Describe(ex, \"改匹配\")", matchBody, StringComparison.Ordinal);

        // 重导名单两个入口共用 ConfirmRosterReplaceAsync。
        var importStart = source.IndexOf("private async Task ImportRosterAsync()", StringComparison.Ordinal);
        var pullStart = source.IndexOf("private async Task PullSharedRosterAsync()", StringComparison.Ordinal);
        var commitStart = source.IndexOf("private async Task CommitAsync()", StringComparison.Ordinal);
        Assert.True(importStart >= 0 && pullStart > importStart && commitStart > pullStart);
        Assert.Contains("ConfirmRosterReplaceAsync", source[importStart..pullStart], StringComparison.Ordinal);
        Assert.Contains("ConfirmRosterReplaceAsync", source[pullStart..commitStart], StringComparison.Ordinal);

        // Live IPC 的 ApplyLiveMatches / ApplyLiveGradings 不得硬编码 ["recordedInUndoStack"] = true。
        Assert.DoesNotContain("[\"recordedInUndoStack\"] = true", source, StringComparison.Ordinal);
    }
}
