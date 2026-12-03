using Homework.App;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

/// <summary>
/// 辑册自动保存与作业归档历史：启动恢复、内容变更触发防抖落盘、失败如实提示、
/// 删除只动归档不动源文件。全部使用合成姓名与临时文件 / 内存假存储。
/// </summary>
public sealed class HomeworkArchiveTests : IDisposable
{
    private static readonly DateTimeOffset SavedAt =
        DateTimeOffset.Parse("2026-12-04T10:00:00+08:00");

    private static readonly NormalizedRect FillInRect = new(0.12d, 0.08d, 0.76d, 0.18d);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "homework-archive", Guid.NewGuid().ToString("N"));

    public HomeworkArchiveTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言结果。
        }
    }

    private string NewSource(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    /// <summary>内存假存储：按 Id 存快照，List 与真存储一样按更新时间降序。</summary>
    private sealed class FakeHomeworkBatchStore : IHomeworkBatchStore
    {
        private readonly Dictionary<Guid, HomeworkBatchSnapshot> _snapshots = [];

        public bool FailSave { get; set; }
        public List<Guid> Deleted { get; } = [];
        public string? LastError { get; private set; }

        public IReadOnlyList<HomeworkBatchSnapshot> List() =>
            _snapshots.Values.OrderByDescending(s => s.UpdatedAt).ToArray();

        public HomeworkBatchSnapshot? Load(Guid id) =>
            _snapshots.TryGetValue(id, out var snapshot) ? snapshot : null;

        public bool Save(HomeworkBatchSnapshot snapshot)
        {
            if (FailSave)
            {
                LastError = "自动保存失败：请检查本机存储权限。";
                return false;
            }
            _snapshots[snapshot.Id] = snapshot;
            return true;
        }

        public bool Delete(Guid id)
        {
            Deleted.Add(id);
            return _snapshots.Remove(id);
        }
    }

    /// <summary>整个归档根都读不出来（权限 / 损坏）的存储：List 一律抛异常。</summary>
    private sealed class ThrowingHomeworkBatchStore : IHomeworkBatchStore
    {
        public IReadOnlyList<HomeworkBatchSnapshot> List() =>
            throw new IOException("归档目录不可读");

        public HomeworkBatchSnapshot? Load(Guid id) => null;

        public bool Save(HomeworkBatchSnapshot snapshot) => false;

        public bool Delete(Guid id) => false;

        public string? LastError => null;
    }

    [Fact]
    public void AttachStore_ListFailureKeepsWindowUsable()
    {
        var vm = new HomeworkViewModel();

        vm.AttachStore(new ThrowingHomeworkBatchStore());

        Assert.Empty(vm.Batches);
        Assert.True(vm.IsHomeEmpty);
        Assert.Contains("读取", vm.StatusText);
        Assert.Contains("归档", vm.StatusText);
    }

    [Fact]
    public void FlushAutosave_RefreshesSummaryUpdatedTextAfterSave()
    {
        var existing = HomeworkBatch.Create("旧批次");
        Assert.True(existing.TryAddPage(NewSource("old"), HomeworkPageKind.Image, 1, "h1", 100, 200,
            out _, out var error), error);
        var store = new FakeHomeworkBatchStore();
        store.Save(existing.Snapshot(SavedAt));

        var vm = new HomeworkViewModel();
        vm.AttachStore(store);
        var summary = vm.Batches[0];

        vm.OpenBatch(summary);
        vm.Workspace!.ExpectedPagesPerStudent = 2; // 内容变化 → 登记脏批次（卡片此时已随内容刷新过一次）。

        var updatedRaised = 0;
        summary.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BatchSummaryViewModel.UpdatedText)) updatedRaised++;
        };
        var beforeFlush = summary.UpdatedText;

        vm.FlushAutosave();

        var saved = Assert.Single(store.List());
        Assert.Equal($"更新于 {SavedAt.ToLocalTime():MM-dd HH:mm}", beforeFlush); // 落盘前还是旧时间。
        Assert.Equal(1, updatedRaised);                                          // 落盘后必须刷新一次卡片。
        Assert.NotEqual(beforeFlush, summary.UpdatedText);                       // 不再停留在旧的更新时间。
        Assert.Equal($"更新于 {saved.UpdatedAt.ToLocalTime():MM-dd HH:mm}", summary.UpdatedText);
    }

    [Fact]
    public void BackToHome_StopsDiscardedWorkspaceFromMarkingDirty()
    {
        var store = new FakeHomeworkBatchStore();
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        var discarded = vm.Workspace!;
        Assert.True(discarded.Batch.TryAddPage(NewSource("p1"), HomeworkPageKind.Image, 1, "h1",
            100, 200, out _, out var error), error);
        vm.BackToHome();
        Assert.Null(vm.Workspace);

        // 已被丢弃的工作区再发生内容变化，也不应再登记脏批次、更不应落盘。
        discarded.ExpectedPagesPerStudent = 2;

        vm.FlushAutosave();

        Assert.Empty(store.List());
    }

    [Fact]
    public void AttachStore_LoadsHistoryNewestFirst_AndRestoresBatchContent()
    {
        var classId = Guid.NewGuid();
        var firstStudentId = Guid.NewGuid();
        var secondStudentId = Guid.NewGuid();
        var older = HomeworkBatch.Create("旧批次");
        older.LoadRoster(
            [new HomeworkClass(classId, "八年1班")],
            [
                new HomeworkStudent(firstStudentId, classId, "01", "沈青禾"),
                new HomeworkStudent(secondStudentId, classId, "02", "陆明川"),
            ]);
        var firstSource = NewSource("old-1");
        var secondSource = NewSource("old-2");
        Assert.True(older.TryAddPage(firstSource, HomeworkPageKind.Image, 1, "h1", 1200, 1600,
            out var firstPage, out var firstError), firstError);
        Assert.True(older.TryAddPage(secondSource, HomeworkPageKind.PdfPage, 2, "h2", 800, 1000,
            out var secondPage, out var secondError), secondError);
        older.Match(firstPage!.Id, firstStudentId);
        older.Match(secondPage!.Id, secondStudentId);
        older.SetGrading(firstPage.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(
                GradingVerdict.Correct, "A", "A", null, 0.95, "答案一致", "fake",
                SavedAt, new NormalizedRect(0.1d, 0.2d, 0.3d, 0.4d), 5d),
        });
        older.SetFillInRegion(FillInRect);
        firstPage.FillInRegionOverride = new NormalizedRect(0.05d, 0.1d, 0.9d, 0.12d);

        var newer = HomeworkBatch.Create("新批次");
        var newerSource = NewSource("new-1");
        Assert.True(newer.TryAddPage(newerSource, HomeworkPageKind.Image, 1, "h3", 100, 200,
            out _, out var newerError), newerError);

        var store = new FakeHomeworkBatchStore();
        store.Save(newer.Snapshot(SavedAt.AddHours(1)));
        store.Save(older.Snapshot(SavedAt));

        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        Assert.Equal(2, vm.Batches.Count);
        Assert.Equal(newer.Id, vm.Batches[0].Batch.Id);   // 最新更新在前
        Assert.Equal(older.Id, vm.Batches[1].Batch.Id);
        Assert.Equal("更新于 " + SavedAt.AddHours(1).ToLocalTime().ToString("MM-dd HH:mm"),
            vm.Batches[0].UpdatedText);

        // 点卡片恢复：页序、匹配、识别批改结果、区域全在。
        vm.OpenBatch(vm.Batches[1]);
        var restored = vm.Workspace!.Batch;
        Assert.Equal(older.Id, restored.Id);
        Assert.Equal(2, restored.Pages.Count);
        Assert.Equal([firstPage.Id, secondPage.Id], restored.Pages.Select(p => p.Id).ToArray());
        Assert.Equal(firstStudentId, restored.Pages[0].StudentId);
        Assert.Equal("沈青禾", Assert.Single(restored.Students, s => s.Id == firstStudentId).Name);
        Assert.Equal(GradingVerdict.Correct, restored.Pages[0].Grading!["1"].Verdict);
        Assert.Equal(FillInRect, restored.FillInRegion);
        Assert.Equal(new NormalizedRect(0.05d, 0.1d, 0.9d, 0.12d),
            restored.Pages[0].FillInRegionOverride);
        Assert.True(vm.IsWorkspaceOpen);
        Assert.False(vm.IsHomeVisible);
    }

    [Fact]
    public void AttachStore_SkipsBrokenSnapshotsAndCountsThem()
    {
        var good = HomeworkBatch.Create("好批次");
        Assert.True(good.TryAddPage(NewSource("g1"), HomeworkPageKind.Image, 1, "h1", 100, 200,
            out _, out var error), error);

        var store = new FakeHomeworkBatchStore();
        store.Save(good.Snapshot(SavedAt));
        store.Save(good.Snapshot(SavedAt.AddMinutes(1)) with { Id = Guid.NewGuid(), FormatVersion = 99 });

        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        Assert.Single(vm.Batches);
        Assert.Contains("1", vm.StatusText);
        Assert.Contains("无法读取", vm.StatusText);
    }

    [Fact]
    public void FlushAutosave_WritesDirtyBatchWithPagesAndShowsStatus()
    {
        var store = new FakeHomeworkBatchStore();
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        var workspace = vm.Workspace!;
        var source = NewSource("p1");
        Assert.True(workspace.Batch.TryAddPage(source, HomeworkPageKind.Image, 1, "h1", 100, 200,
            out var page, out var error), error);
        var classId = Guid.NewGuid();
        var student = new HomeworkStudent(Guid.NewGuid(), classId, "01", "沈青禾");
        workspace.Batch.LoadRoster([new HomeworkClass(classId, "八年1班")], [student]);
        workspace.Batch.Match(page!.Id, student.Id);
        workspace.ExpectedPagesPerStudent = 2; // 公开内容操作：经 ContentChanged 登记脏批次。

        vm.FlushAutosave();

        var saved = Assert.Single(store.List());
        Assert.Equal(workspace.Batch.Id, saved.Id);
        Assert.Single(saved.Pages);
        Assert.Equal(student.Id, saved.Pages[0].StudentId);
        Assert.Equal(2, saved.ExpectedPagesPerStudent);
        Assert.StartsWith("自动保存 · ", vm.StatusText);
    }

    [Fact]
    public void FlushAutosave_DoesNotWriteEmptyBatch()
    {
        var store = new FakeHomeworkBatchStore();
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        vm.Workspace!.ExpectedPagesPerStudent = 3; // 变更过但没有任何页：不写归档。

        vm.FlushAutosave();

        Assert.Empty(store.List());
    }

    [Fact]
    public void FlushAutosave_SkipsBatchesThatWereNeverChanged()
    {
        var existing = HomeworkBatch.Create("旧批次");
        Assert.True(existing.TryAddPage(NewSource("old"), HomeworkPageKind.Image, 1, "h1", 100, 200,
            out _, out var error), error);
        var seededAt = SavedAt;
        var store = new FakeHomeworkBatchStore();
        store.Save(existing.Snapshot(seededAt));

        var vm = new HomeworkViewModel();
        vm.AttachStore(store);
        vm.BeginNewBatch();
        vm.Workspace!.ExpectedPagesPerStudent = 3; // 新批次脏但为空：不写。

        vm.FlushAutosave();

        var listed = Assert.Single(store.List());
        Assert.Equal(existing.Id, listed.Id);
        Assert.Equal(seededAt, listed.UpdatedAt); // 没动过的批次不被重写。
    }

    [Fact]
    public void FlushAutosave_OnFailureKeepsDirtyAndReportsStatus()
    {
        var store = new FakeHomeworkBatchStore { FailSave = true };
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        Assert.True(vm.Workspace!.Batch.TryAddPage(NewSource("p1"), HomeworkPageKind.Image, 1,
            "h1", 100, 200, out _, out var error), error);
        vm.Workspace.ExpectedPagesPerStudent = 2;

        vm.FlushAutosave();

        Assert.Empty(store.List());
        Assert.Contains("自动保存失败", vm.StatusText);

        // 脏标记保留：存储恢复后再次落盘成功。
        store.FailSave = false;
        vm.FlushAutosave();
        Assert.Single(store.List());
        Assert.StartsWith("自动保存 · ", vm.StatusText);
    }

    [Fact]
    public void DeleteBatch_RemovesArchiveButKeepsSourceFiles()
    {
        var store = new FakeHomeworkBatchStore();
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        var workspace = vm.Workspace!;
        var source = NewSource("p1");
        Assert.True(workspace.Batch.TryAddPage(source, HomeworkPageKind.Image, 1, "h1", 100, 200,
            out _, out var error), error);
        workspace.ExpectedPagesPerStudent = 2;
        vm.FlushAutosave();
        Assert.Single(store.List());

        vm.BackToHome();
        var summary = vm.Batches[0];
        vm.DeleteBatch(summary);

        Assert.Empty(vm.Batches);
        Assert.True(vm.IsHomeEmpty);
        Assert.Equal([summary.Batch.Id], store.Deleted);
        Assert.Empty(store.List());
        Assert.True(File.Exists(source)); // 源文件不动。
        Assert.Contains("源文件", vm.StatusText);
    }

    [Fact]
    public void DeleteBatch_ClosesWorkspaceWhenDeletingOpenBatch()
    {
        var store = new FakeHomeworkBatchStore();
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        var summary = vm.Batches[0];
        vm.DeleteBatch(summary);

        Assert.Null(vm.Workspace);
        Assert.False(vm.IsWorkspaceOpen);
        Assert.True(vm.IsHomeVisible);
        Assert.Empty(vm.Batches);
    }

    [Fact]
    public void BeginNewBatch_IsNewestFirst_AndNameUniqueAfterDelete()
    {
        var store = new FakeHomeworkBatchStore();
        var vm = new HomeworkViewModel();
        vm.AttachStore(store);

        vm.BeginNewBatch();
        vm.BeginNewBatch();
        Assert.Equal(["批次2", "批次1"], vm.Batches.Select(b => b.Title).ToArray());

        vm.DeleteBatch(vm.Batches[0]); // 删掉「批次2」
        vm.BeginNewBatch();
        Assert.Equal("批次2", vm.Batches[0].Title); // 序号补位，不与已删名称冲突后撞名残留。
        Assert.Equal("批次1", vm.Batches[1].Title);
    }

    [Fact]
    public void ContentChanged_FiresOnContentChange_ButNotOnSelection()
    {
        var classId = Guid.NewGuid();
        var student = new HomeworkStudent(Guid.NewGuid(), classId, "01", "沈青禾");
        var batch = HomeworkBatch.Create("批次");
        batch.LoadRoster([new HomeworkClass(classId, "八年1班")], [student]);
        Assert.True(batch.TryAddPage(NewSource("p1"), HomeworkPageKind.Image, 1, "h1", 100, 200,
            out _, out var error), error);

        var workspace = new BatchWorkspaceViewModel(batch);
        var raised = 0;
        workspace.ContentChanged += (_, _) => raised++;

        workspace.ExpectedPagesPerStudent = 3; // 应交页数：内容变化。
        Assert.Equal(1, raised);

        workspace.SelectPage(workspace.PendingPages[0]); // 仅选中一页：不触发。
        Assert.Equal(1, raised);

        workspace.MatchStudent(workspace.Students[0]);   // 匹配学生：内容变化。
        Assert.Equal(2, raised);
    }

    [Fact]
    public void UpdatedText_ShowsLocalTimeOrPending()
    {
        var batch = HomeworkBatch.Create("批次");
        var fresh = new BatchSummaryViewModel(batch);
        Assert.StartsWith("更新于 ", fresh.UpdatedText); // 新批次按创建时间显示。

        var restored = HomeworkBatch.Restore(batch.Snapshot(SavedAt));
        Assert.Equal($"更新于 {SavedAt.ToLocalTime():MM-dd HH:mm}",
            new BatchSummaryViewModel(restored).UpdatedText);

        var pending = HomeworkBatch.Restore(batch.Snapshot(DateTimeOffset.Now) with { UpdatedAt = default });
        Assert.Equal("尚未保存", new BatchSummaryViewModel(pending).UpdatedText);
    }

    [Fact]
    public void WindowSource_UsesFileStoreForNormalAndNoopForWalkthrough()
    {
        var source = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("batchStore ?? (isWalkthrough ? new NoopHomeworkBatchStore() : new FileHomeworkBatchStore())",
            source);
        Assert.Contains("viewModel.AttachStore(_batchStore);", source);
    }

    [Fact]
    public void WindowSource_ClosingFlushesAutosaveBeforeConfirm()
    {
        var source = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("ViewModel.FlushAutosave();", source);
        var flush = source.IndexOf("ViewModel.FlushAutosave();", StringComparison.Ordinal);
        var confirm = source.IndexOf("ShouldConfirmClose()", StringComparison.Ordinal);
        Assert.True(flush >= 0 && confirm > flush, "关窗时必须先落盘再走关窗确认。");
    }

    [Fact]
    public void HomeXaml_BindsArchiveCardsAndDeleteConfirm()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml"));
        Assert.Contains("作业归档", xaml);
        Assert.Contains("ARCHIVES", xaml);
        Assert.Contains("UpdatedText", xaml);
        Assert.Contains("OnDeleteBatch", xaml);
        Assert.Contains("删除这个本机归档，源文件不受影响", xaml);
        Assert.Contains("导入或扫描后会自动保存在本机，下次打开可从这里继续。", xaml);
    }
}
