using Homework.App;
using Homework.Core.Matching;
using Homework.Core.Models;

namespace TeachCraft.Tests;

/// <summary>
/// 辑册的快照撤销栈：内容去重、重做清空、容量丢最老、快照值相等。
/// </summary>
public sealed class HomeworkUndoTests
{
    private static BatchEditSnapshot Snap(Guid[] order, params (Guid Page, Guid? Student)[] matches)
    {
        var dict = new Dictionary<Guid, Guid?>();
        foreach (var (page, student) in matches) dict[page] = student;
        return new BatchEditSnapshot(order, dict);
    }

    // ----------------------------- 栈行为 -----------------------------

    [Fact]
    public void EmptyStack_CannotUndoOrRedo()
    {
        var stack = new HomeworkUndoStack();
        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Null(stack.UndoLabel);
        Assert.Null(stack.RedoLabel);
        Assert.Null(stack.Undo(Snap([])));
        Assert.Null(stack.Redo(Snap([])));
    }

    [Fact]
    public void RecordThenUndo_ReturnsBefore()
    {
        var stack = new HomeworkUndoStack();
        var p = Guid.NewGuid();
        var before = Snap([p], (p, null));
        var after = Snap([p], (p, Guid.NewGuid()));

        stack.Record("匹配学生", before, after);
        Assert.True(stack.CanUndo);
        Assert.Equal("匹配学生", stack.UndoLabel);

        var restored = stack.Undo(after);
        Assert.Equal(before, restored);
        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);
        Assert.Equal("匹配学生", stack.RedoLabel);
    }

    [Fact]
    public void UndoThenRedo_ReturnsAfter()
    {
        var stack = new HomeworkUndoStack();
        var p = Guid.NewGuid();
        var before = Snap([p], (p, null));
        var after = Snap([p], (p, Guid.NewGuid()));

        stack.Record("匹配学生", before, after);
        var undone = stack.Undo(after)!;
        var redone = stack.Redo(undone)!;

        Assert.Equal(after, redone);
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
    }

    [Fact]
    public void ContentEqualRecord_IsSkipped()
    {
        var stack = new HomeworkUndoStack();
        var p = Guid.NewGuid();
        var state = Snap([p], (p, null));

        stack.Record("第一次", state, state);
        stack.Record("第二次同内容", state, Snap([p], (p, null)));

        Assert.False(stack.CanUndo);
        Assert.Null(stack.Undo(state));
    }

    [Fact]
    public void NewRecordAfterUndo_ClearsRedo()
    {
        var stack = new HomeworkUndoStack();
        var p = Guid.NewGuid();
        stack.Record("A", Snap([p], (p, null)), Snap([p], (p, Guid.NewGuid())));
        stack.Record("B", Snap([p], (p, Guid.NewGuid())), Snap([p], (p, Guid.NewGuid())));

        stack.Undo(Snap([p]));
        Assert.True(stack.CanRedo);

        stack.Record("C", Snap([p]), Snap([p], (p, Guid.NewGuid())));
        Assert.False(stack.CanRedo);
        Assert.Equal("C", stack.UndoLabel);
    }

    [Fact]
    public void CapacityDropsOldestNotNewest()
    {
        var stack = new HomeworkUndoStack(capacity: 3);
        var p = Guid.NewGuid();
        for (var i = 1; i <= 5; i++)
        {
            stack.Record($"第{i}步", Snap([p], (p, null)), Snap([p], (p, Guid.NewGuid())));
        }

        Assert.Equal("第5步", stack.UndoLabel);
        stack.Undo(Snap([p]));
        Assert.Equal("第4步", stack.UndoLabel);
        stack.Undo(Snap([p]));
        Assert.Equal("第3步", stack.UndoLabel);
        stack.Undo(Snap([p]));
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public void Clear_EmptiesBothStacks()
    {
        var stack = new HomeworkUndoStack();
        var p = Guid.NewGuid();
        stack.Record("A", Snap([p], (p, null)), Snap([p], (p, Guid.NewGuid())));
        stack.Undo(Snap([p]));
        Assert.True(stack.CanRedo);

        stack.Clear();
        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Null(stack.UndoLabel);
        Assert.Null(stack.RedoLabel);
    }

    // ----------------------------- 快照值相等 -----------------------------

    [Fact]
    public void SnapshotEquality_UsesSequenceForOrder()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Equal(Snap([a, b]), Snap([a, b]));
        Assert.NotEqual(Snap([a, b]), Snap([b, a]));
    }

    [Fact]
    public void SnapshotEquality_DictionaryIsOrderIndependent()
    {
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        var left = new BatchEditSnapshot([p1, p2], new Dictionary<Guid, Guid?>
        {
            [p1] = s1, [p2] = s2,
        });
        var right = new BatchEditSnapshot([p1, p2], new Dictionary<Guid, Guid?>
        {
            [p2] = s2, [p1] = s1,   // 插入顺序相反
        });

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void SnapshotEquality_DifferentMatchIsNotEqual()
    {
        var p = Guid.NewGuid();
        Assert.NotEqual(Snap([p], (p, null)), Snap([p], (p, Guid.NewGuid())));
    }

    // ----------------------------- 工作区撤销对齐 -----------------------------

    [Fact]
    public void SequentialContinuation_Undo_RestoresExpectedPages()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hw-undo-seq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string MakePage(string name)
            {
                var path = Path.Combine(tempDir, name + ".png");
                File.WriteAllText(path, "x");
                return path;
            }

            var batch = HomeworkBatch.Create("顺延撤销测试");
            var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
            var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
            var s2 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "002", "陈屿");
            batch.LoadRoster([cls], [s1, s2]);

            Assert.True(batch.TryAddPage(MakePage("p1f"), HomeworkPageKind.Image, 1, "h1", 100, 100, out var f1, out _));
            Assert.True(batch.TryAddPage(MakePage("p1b"), HomeworkPageKind.Image, 1, "h2", 100, 100, out var b1, out _));
            Assert.True(batch.TryAddPage(MakePage("p2f"), HomeworkPageKind.Image, 1, "h3", 100, 100, out var f2, out _));
            Assert.True(batch.TryAddPage(MakePage("p2b"), HomeworkPageKind.Image, 1, "h4", 100, 100, out var b2, out _));

            batch.Match(f1!.Id, s1.Id);
            batch.Match(f2!.Id, s2.Id);
            Assert.Equal(1, batch.ExpectedPagesPerStudent);

            var vm = new BatchWorkspaceViewModel(batch);
            var paired = vm.ApplySequentialContinuation(expandExpectedToTwoIfNeeded: true);

            Assert.Equal(2, paired);
            Assert.Equal(2, batch.ExpectedPagesPerStudent);
            Assert.Equal(2m, vm.ExpectedPagesPerStudent);
            Assert.Equal(s1.Id, b1!.StudentId);
            Assert.Equal(s2.Id, b2!.StudentId);
            Assert.True(vm.CanUndo);
            Assert.Equal("顺延匹配", vm.UndoLabel);

            vm.Undo();

            Assert.Equal(1, batch.ExpectedPagesPerStudent);
            Assert.Equal(1m, vm.ExpectedPagesPerStudent);
            Assert.Null(b1.StudentId);
            Assert.Null(b2.StudentId);
            Assert.Equal(s1.Id, f1.StudentId);
            Assert.Equal(s2.Id, f2.StudentId);
            Assert.True(vm.CanRedo);

            vm.Redo();

            Assert.Equal(2, batch.ExpectedPagesPerStudent);
            Assert.Equal(2m, vm.ExpectedPagesPerStudent);
            Assert.Equal(s1.Id, b1.StudentId);
            Assert.Equal(s2.Id, b2.StudentId);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExpectedPagesPerStudent_Setter_IsUndoable()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hw-undo-exp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "p1.png");
            File.WriteAllText(path, "x");

            var batch = HomeworkBatch.Create("应交页数撤销测试");
            var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
            var s1 = new HomeworkStudent(Guid.NewGuid(), cls.Id, "001", "苏晚晴");
            batch.LoadRoster([cls], [s1]);
            Assert.True(batch.TryAddPage(path, HomeworkPageKind.Image, 1, "h1", 100, 100, out _, out _));

            var vm = new BatchWorkspaceViewModel(batch);
            Assert.Equal(1, batch.ExpectedPagesPerStudent);
            Assert.False(vm.CanUndo);

            vm.ExpectedPagesPerStudent = 3;

            Assert.Equal(3, batch.ExpectedPagesPerStudent);
            Assert.Equal(3m, vm.ExpectedPagesPerStudent);
            Assert.True(vm.CanUndo);
            Assert.Equal("设置应交页数", vm.UndoLabel);

            // 设为同值不追加撤销步。
            vm.ExpectedPagesPerStudent = 3;
            Assert.Equal("设置应交页数", vm.UndoLabel);

            vm.Undo();

            Assert.Equal(1, batch.ExpectedPagesPerStudent);
            Assert.Equal(1m, vm.ExpectedPagesPerStudent);
            Assert.False(vm.CanUndo);
            Assert.True(vm.CanRedo);

            vm.Redo();

            Assert.Equal(3, batch.ExpectedPagesPerStudent);
            Assert.Equal(3m, vm.ExpectedPagesPerStudent);

            // 越界值保持原值并通知属性回弹控件。
            var notified = new List<string?>();
            vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
            vm.ExpectedPagesPerStudent = 0;
            Assert.Equal(3, batch.ExpectedPagesPerStudent);
            Assert.Contains(nameof(BatchWorkspaceViewModel.ExpectedPagesPerStudent), notified);

            // 非编辑态同样保持原值并通知属性回弹控件。
            notified.Clear();
            batch.Match(batch.Pages[0].Id, s1.Id);
            batch.Commit();
            vm.ExpectedPagesPerStudent = 5;
            Assert.Equal(3, batch.ExpectedPagesPerStudent);
            Assert.Contains(nameof(BatchWorkspaceViewModel.ExpectedPagesPerStudent), notified);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
