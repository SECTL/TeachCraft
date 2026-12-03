using System.Reflection;
using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// AI 匹配建议进撤销栈：快照第五维度（外层新建、内层引用复用）、恢复与撤销、
/// 以及「手动匹配 / 取消匹配 / 名单重导 / 删页复活」四条清空路径。
/// 全部使用合成数据，页来源用临时文件，测试结束即删除。
/// </summary>
public sealed class RosterMatchSnapshotTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
            if (File.Exists(file)) File.Delete(file);
    }

    private string NewSource()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private static HomeworkPage Add(HomeworkBatch batch, string path)
    {
        Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h" + Guid.NewGuid().ToString("N"),
            100, 200, out var page, out var error), error);
        return page!;
    }

    private static PageMatchSuggestion Suggestion(string reason) => new(true, reason);

    private static (HomeworkBatch Batch, HomeworkClass Class, HomeworkStudent Student) BatchWithStudent(
        string name = "苏晚晴", string number = "07")
    {
        var batch = HomeworkBatch.Create("作业");
        var @class = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), @class.Id, number, name);
        batch.LoadRoster([@class], [student]);
        return (batch, @class, student);
    }

    /// <summary>RecordChange 是工作区的唯一登记点；这里直接调它，模拟 AI 建议改动这一入口。</summary>
    private static void RecordChange(BatchWorkspaceViewModel vm, Action action)
    {
        var method = typeof(BatchWorkspaceViewModel).GetMethod(
            "RecordChange", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(vm, ["AI 匹配", action]);
    }

    // ----------------------------- 快照引用与相等 -----------------------------

    [Fact]
    public void Capture_IncludesSuggestions_OuterDictFresh_InnerReferenceShared()
    {
        var (batch, _, _) = BatchWithStudent();
        var page = Add(batch, NewSource());
        var suggestion = Suggestion("AI 读到『苏?晴』，请确认");
        batch.SetMatchSuggestion(page.Id, suggestion);

        var first = batch.Capture();
        var second = batch.Capture();

        Assert.NotSame(first.MatchSuggestions, second.MatchSuggestions);   // 外层每次新建
        Assert.Same(suggestion, first.MatchSuggestions[page.Id]);          // 内层复用同一引用
        Assert.Equal(first, second);                                       // 引用复用才不会造出假撤销步
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void SnapshotEquality_IncludesSuggestions()
    {
        var page = Guid.NewGuid();
        var matches = new Dictionary<Guid, Guid?> { [page] = null };
        var recognitions = new Dictionary<Guid, PageRecognition?>();
        var gradings = new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?>();

        var withSuggestion = new BatchEditSnapshot([page], matches, recognitions, gradings,
            new Dictionary<Guid, PageMatchSuggestion?> { [page] = Suggestion("AI 建议") });
        var sameAgain = new BatchEditSnapshot([page], matches, recognitions, gradings,
            new Dictionary<Guid, PageMatchSuggestion?> { [page] = Suggestion("AI 建议") });
        var without = new BatchEditSnapshot([page], matches, recognitions, gradings,
            new Dictionary<Guid, PageMatchSuggestion?> { [page] = null });

        Assert.Equal(withSuggestion, sameAgain);
        Assert.Equal(withSuggestion.GetHashCode(), sameAgain.GetHashCode());
        Assert.NotEqual(withSuggestion, without);   // 删掉 Equals 里的 MatchSuggestions 比较，这一条必须变红

        var fourArg = new BatchEditSnapshot([page], matches, recognitions, gradings);
        Assert.Empty(fourArg.MatchSuggestions);     // 4 参兼容构造默认空建议
    }

    // ----------------------------- 恢复与撤销 -----------------------------

    [Fact]
    public void Restore_BringsBackClearedSuggestion()
    {
        var (batch, _, _) = BatchWithStudent();
        var page = Add(batch, NewSource());
        var suggestion = Suggestion("AI 建议");
        batch.SetMatchSuggestion(page.Id, suggestion);
        var stale = batch.Capture();

        batch.SetMatchSuggestion(page.Id, null);
        Assert.Null(page.MatchSuggestion);

        batch.Restore(stale);

        Assert.Same(suggestion, page.MatchSuggestion);
    }

    [Fact]
    public void Restore_SnapshotWithoutSuggestion_ClearsSuggestion()
    {
        var (batch, _, _) = BatchWithStudent();
        var page = Add(batch, NewSource());
        var before = batch.Capture();

        batch.SetMatchSuggestion(page.Id, Suggestion("AI 建议"));

        batch.Restore(before);

        Assert.Null(page.MatchSuggestion);
    }

    [Fact]
    public void RecordChangeUndo_RestoresSuggestion()
    {
        var (batch, _, _) = BatchWithStudent();
        var page = Add(batch, NewSource());
        batch.SetMatchSuggestion(page.Id, Suggestion("AI 建议"));
        var vm = new BatchWorkspaceViewModel(batch);

        RecordChange(vm, () => batch.SetMatchSuggestion(page.Id, null));
        Assert.True(vm.CanUndo);
        Assert.Null(page.MatchSuggestion);

        vm.Undo();

        Assert.NotNull(page.MatchSuggestion);
        Assert.True(page.MatchSuggestion!.NeedsConfirmation);
    }

    // ----------------------------- 清空路径 -----------------------------

    [Fact]
    public void Match_ClearsSuggestion()
    {
        var (batch, _, student) = BatchWithStudent();
        var page = Add(batch, NewSource());
        batch.SetMatchSuggestion(page.Id, Suggestion("AI 建议"));

        batch.Match(page.Id, student.Id);

        Assert.Equal(student.Id, page.StudentId);
        Assert.Null(page.MatchSuggestion);
    }

    [Fact]
    public void Unmatch_ClearsSuggestion()
    {
        var (batch, _, student) = BatchWithStudent();
        var page = Add(batch, NewSource());
        batch.Match(page.Id, student.Id);
        batch.SetMatchSuggestion(page.Id, Suggestion("AI 建议"));

        batch.Unmatch(page.Id);

        Assert.Null(page.StudentId);
        Assert.Null(page.MatchSuggestion);
    }

    [Fact]
    public void LoadRoster_ClearsSuggestions()
    {
        var (batch, @class, student) = BatchWithStudent();
        var page = Add(batch, NewSource());
        batch.SetMatchSuggestion(page.Id, Suggestion("AI 建议"));

        batch.LoadRoster([@class], [student]);

        Assert.Null(page.MatchSuggestion);
    }

    [Fact]
    public void TryAddPage_Revival_ClearsSuggestion()
    {
        var (batch, _, _) = BatchWithStudent();
        var source = NewSource();
        var page = Add(batch, source);
        batch.SetMatchSuggestion(page.Id, Suggestion("AI 建议"));

        batch.DeletePage(page.Id);
        Assert.True(batch.TryAddPage(source, HomeworkPageKind.Image, 1, "h", 100, 200,
            out var revived, out var error), error);

        Assert.Same(page, revived);
        Assert.Null(revived!.MatchSuggestion);
    }
}
