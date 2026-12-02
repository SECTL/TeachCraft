using System.Reflection;
using Homework.App;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 批改结果进撤销栈：快照第三维度、内层引用复用、清空路径与「只改批改」的撤销。
/// 全部使用合成数据，页来源用临时文件，测试结束即删除。
/// </summary>
public sealed class GradingSnapshotTests : IDisposable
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

    private static IReadOnlyDictionary<string, GradingResult> Gradings(string note, double score) =>
        new Dictionary<string, GradingResult>
        {
            ["q1"] = GradingResult.Manual(GradingVerdict.Correct, score,
                new NormalizedRect(0.1d, 0.1d, 0.2d, 0.2d), note, true),
        };

    /// <summary>RecordChange 是工作区的唯一登记点；这里直接调它，模拟「只改批改」这一入口。</summary>
    private static void RecordChange(BatchWorkspaceViewModel vm, Action action)
    {
        var method = typeof(BatchWorkspaceViewModel).GetMethod("RecordChange", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(vm, ["批改", action]);
    }

    // ----------------------------- 快照引用与相等 -----------------------------

    [Fact]
    public void Capture_ReusesInnerGradingReference_AndStaysEqualWhenUnchanged()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        var grading = Gradings("旧", 1d);
        page.Grading = grading;

        var first = batch.Capture();
        var second = batch.Capture();

        Assert.NotSame(first.Gradings, second.Gradings);          // 外层每次新建
        Assert.Same(grading, first.Gradings[page.Id]);            // 内层复用同一引用
        Assert.Same(grading, second.Gradings[page.Id]);
        Assert.Equal(first, second);                              // 引用复用才不会造出假撤销步
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void BatchEditSnapshot_TwoArgConstructor_DefaultsToEmptyGradings()
    {
        var page = Guid.NewGuid();
        var snapshot = new BatchEditSnapshot([page], new Dictionary<Guid, Guid?> { [page] = null });

        Assert.Empty(snapshot.Gradings);
    }

    [Fact]
    public void SnapshotEquality_IncludesGradings()
    {
        var page = Guid.NewGuid();
        var a = Gradings("甲", 1d);
        var b = Gradings("乙", 2d);
        var matches = new Dictionary<Guid, Guid?> { [page] = null };
        var recognitions = new Dictionary<Guid, PageRecognition?>();

        var withA = new BatchEditSnapshot([page], matches, recognitions,
            new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> { [page] = a });
        var withAAgain = new BatchEditSnapshot([page], matches, recognitions,
            new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> { [page] = a });
        var withB = new BatchEditSnapshot([page], matches, recognitions,
            new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?> { [page] = b });

        Assert.Equal(withA, withAAgain);
        Assert.Equal(withA.GetHashCode(), withAAgain.GetHashCode());
        Assert.NotEqual(withA, withB);   // 删掉 Equals 里的 Gradings 比较，这一条必须变红
    }

    // ----------------------------- 恢复与清空 -----------------------------

    [Fact]
    public void Restore_StaleSnapshot_RestoresExactOldGradingReference()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        var oldGrading = Gradings("旧", 1d);
        page.Grading = oldGrading;
        var stale = batch.Capture();

        page.Grading = Gradings("新", 2d);
        Assert.NotSame(oldGrading, page.Grading);

        batch.Restore(stale);

        Assert.Same(oldGrading, page.Grading);
        Assert.Equal("旧", page.Grading!["q1"].TeacherNote);
    }

    [Fact]
    public void Restore_SnapshotWithoutGrading_ClearsPageGrading()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        var before = batch.Capture();
        page.Grading = Gradings("新", 2d);

        batch.Restore(before);

        Assert.Null(page.Grading);
    }

    [Fact]
    public void LoadRoster_ClearsGradings()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        page.Grading = Gradings("旧", 1d);

        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        batch.LoadRoster([cls], [new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴")]);

        Assert.Null(page.Grading);
    }

    [Fact]
    public void TryAddPage_RevivedPage_ClearsGradings()
    {
        var batch = HomeworkBatch.Create("作业");
        var source = NewSource();
        var page = Add(batch, source);
        page.Grading = Gradings("旧", 1d);

        batch.DeletePage(page.Id);
        Assert.True(batch.TryAddPage(source, HomeworkPageKind.Image, 1, "h", 100, 200,
            out var revived, out var error), error);

        Assert.Same(page, revived);
        Assert.Null(revived!.Grading);
    }

    [Fact]
    public void ClearGradings_ClearsEveryPage()
    {
        var batch = HomeworkBatch.Create("作业");
        var p1 = Add(batch, NewSource());
        var p2 = Add(batch, NewSource());
        p1.Grading = Gradings("甲", 1d);
        p2.Grading = Gradings("乙", 2d);

        batch.ClearGradings();

        Assert.Null(p1.Grading);
        Assert.Null(p2.Grading);
    }

    // ----------------------------- QA happy -----------------------------

    [Fact]
    public void GradingOnlyChange_RecordChangeEnablesUndo_AndUndoRestoresOldGrading()
    {
        var batch = HomeworkBatch.Create("作业");
        var page = Add(batch, NewSource());
        var oldGrading = Gradings("旧", 1d);
        page.Grading = oldGrading;
        var vm = new BatchWorkspaceViewModel(batch);
        var matchBefore = page.StudentId;

        var newGrading = Gradings("新", 2d);
        RecordChange(vm, () => page.Grading = newGrading);

        Assert.True(vm.CanUndo);
        Assert.Equal("批改", vm.UndoLabel);
        Assert.Same(newGrading, page.Grading);
        Assert.Equal(matchBefore, page.StudentId);

        vm.Undo();

        Assert.Same(oldGrading, page.Grading);
        Assert.Equal("旧", page.Grading!["q1"].TeacherNote);
        Assert.Equal(matchBefore, page.StudentId);
    }
}
