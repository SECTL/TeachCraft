using TeachCraft.Roster;
using TeachCraft.Roster.App;

namespace TeachCraft.Tests;

/// <summary>
/// 名单库界面（名单库窗口 / 统一选择器 / 存入名单库 / 升级确认页）的视图模型测试。
/// 全部走内存名单库，不碰开发者本机的名单库文件。
/// </summary>
public sealed class RosterAppViewModelTests
{
    private static RosterEntry Entry(string name, string number = "", string gender = "") =>
        new(name, number, gender);

    private static IReadOnlyList<RosterEntry> FortyStudents()
    {
        var list = new List<RosterEntry>();
        for (var index = 1; index <= 40; index++)
        {
            list.Add(Entry($"示例学生{index:00}", index.ToString("D4"), index % 2 == 0 ? "女" : "男"));
        }

        return list;
    }

    private static InMemoryRosterLibraryStore SeededStore(out RosterSnapshot snapshot)
    {
        var store = new InMemoryRosterLibraryStore();
        snapshot = store.Create("八年级1班", "八年级1班", FortyStudents(), "从 归位 存入").Snapshot!;
        return store;
    }

    [Fact]
    public void Picker_OnEmptyLibrary_CannotAcceptAndSaysSo()
    {
        var viewModel = new RosterPickerViewModel(new InMemoryRosterLibraryStore());

        Assert.False(viewModel.HasRosters);
        Assert.False(viewModel.CanAccept);
        Assert.False(viewModel.Accept());
        Assert.Null(viewModel.Result);
        Assert.Contains("名单库还是空的", viewModel.StatusText);
    }

    [Fact]
    public void Picker_SelectsLatestRevisionByDefault_AndFiltersByKeyword()
    {
        var store = SeededStore(out var snapshot);
        store.Create("八年级2班", "八年级2班", new[] { Entry("陆明川", "0001") });

        var viewModel = new RosterPickerViewModel(store);

        // 默认选中最近更新的那份名单，并且默认取它的最新版。
        Assert.True(viewModel.CanAccept);
        Assert.Equal("八年级2班", viewModel.SelectedRoster!.Name);
        Assert.Equal(viewModel.SelectedRoster.Revision, viewModel.SelectedRevision!.Revision);

        viewModel.SearchText = "八年级1班";
        Assert.Single(viewModel.Rosters);
        Assert.Equal(snapshot.RosterId, viewModel.SelectedRoster!.RosterId);
        Assert.Equal(snapshot.Revision, viewModel.SelectedRevision!.Revision);
        Assert.Equal(40, viewModel.Entries.Count);
    }

    [Fact]
    public void Picker_CanPickAnOlderRevision()
    {
        var store = SeededStore(out var snapshot);
        var renamed = snapshot.Entries.ToArray();
        renamed[0] = renamed[0] with { Name = "苏晚晴" };
        store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed);

        var viewModel = new RosterPickerViewModel(store);
        viewModel.SelectedRevision = viewModel.Revisions.Single(item => item.Revision == 1);

        Assert.True(viewModel.Accept());
        Assert.Equal(1, viewModel.Result!.Revision);
        Assert.Equal("示例学生01", viewModel.Result.Entries[0].Name);
    }

    [Fact]
    public void Save_CreatesNewRosterAndReturnsSnapshot()
    {
        var store = new InMemoryRosterLibraryStore();
        var viewModel = new RosterSaveViewModel(FortyStudents(), "制式", "八年级1班", "八年级1班", store);

        Assert.True(viewModel.CanAccept);
        Assert.True(viewModel.Accept());

        Assert.NotNull(viewModel.Result);
        Assert.Equal(1, viewModel.Result!.Revision);
        Assert.Equal(40, viewModel.Result.EntryCount);
        Assert.Single(store.Load().Rosters);
    }

    [Fact]
    public void Save_UpdateExisting_ShowsDiffBeforeWriting_AndKeepsOldRevision()
    {
        var store = SeededStore(out var snapshot);
        var entries = snapshot.Entries.ToArray();
        entries[0] = entries[0] with { Name = "苏晚晴" };
        entries[1] = Entry("新同学", "0099");

        var viewModel = new RosterSaveViewModel(entries, "归位", "八年级1班", "八年级1班", store);
        viewModel.UpdateExisting = true;
        viewModel.SelectedTarget = viewModel.Targets.Single();

        // 确认前：名单库没有多出任何版本，但差异已经摆出来。
        Assert.True(viewModel.HasDiff);
        Assert.Contains(viewModel.DiffRows, row => row.Kind == RosterChangeKind.Added);
        Assert.Contains(viewModel.DiffRows, row => row.Kind == RosterChangeKind.Matched);
        Assert.Equal(1, store.Get(snapshot.RosterId).Snapshot!.Revision);

        Assert.True(viewModel.Accept());
        Assert.Equal(2, viewModel.Result!.Revision);
        Assert.Equal("示例学生01", store.Get(snapshot.RosterId, 1).Snapshot!.Entries[0].Name);
    }

    [Fact]
    public void Save_WithEmptyRoster_WritesNothing()
    {
        var store = new InMemoryRosterLibraryStore();
        var viewModel = new RosterSaveViewModel(Array.Empty<RosterEntry>(), "制式", store: store);

        Assert.False(viewModel.CanAccept);
        Assert.False(viewModel.Accept());
        Assert.Empty(store.Load().Rosters);
        Assert.Contains("空的", viewModel.ErrorText);
    }

    [Fact]
    public void Upgrade_ListsAddedRemovedAndSuspected_AndNeverMergesSilently()
    {
        var current = new RosterSnapshot(
            "r1",
            1,
            "八年级1班",
            "八年级1班",
            DateTimeOffset.UtcNow,
            new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012"), Entry("没有学号的同学") });

        var target = current with
        {
            Revision = 2,
            Entries = new[] { Entry("陈屿", "0007"), Entry("苏晚晴改", "0012"), Entry("没有学号的同学") },
        };

        var viewModel = new RosterUpgradeViewModel(current, target);

        Assert.Equal(2, viewModel.Rows.Count(row => row.Kind == RosterChangeKind.Matched));
        Assert.Single(viewModel.Rows, row => row.Kind == RosterChangeKind.Suspected);
        Assert.True(viewModel.HasSuspected);

        // 默认不确认：疑似匹配按「移除 + 新增」处理。
        Assert.True(viewModel.Accept());
        Assert.Equal(2, viewModel.Plan!.Pairs.Count);
        Assert.DoesNotContain(viewModel.Plan.Pairs, pair => pair.OldIndex == 2);
        Assert.Contains(2, viewModel.Plan.RemovedOldIndexes);
        Assert.Contains(2, viewModel.Plan.AddedNewIndexes);

        // 老师确认后：延续同一名学生。
        var suspect = viewModel.Rows.Single(row => row.CanConfirm);
        suspect.IsConfirmed = true;
        Assert.True(viewModel.Accept());
        Assert.Contains(viewModel.Plan!.Pairs, pair => pair.OldIndex == 2 && pair.NewIndex == 2);
        Assert.DoesNotContain(2, viewModel.Plan.RemovedOldIndexes);
    }

    [Fact]
    public void Upgrade_OrdersSuspectedFirst()
    {
        var current = new RosterSnapshot(
            "r1", 1, "八年级1班", "八年级1班", DateTimeOffset.UtcNow,
            new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") });

        var target = current with
        {
            Revision = 2,
            Entries = new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0013") },
        };

        var viewModel = new RosterUpgradeViewModel(current, target);

        Assert.Equal(RosterChangeKind.Suspected, viewModel.Rows[0].Kind);
        Assert.Contains("疑似匹配", viewModel.SummaryText);
    }

    [Fact]
    public void Library_CreatesFromText_AndSelectsTheNewRoster()
    {
        var store = new InMemoryRosterLibraryStore();
        var viewModel = new RosterLibraryViewModel(store);

        Assert.False(viewModel.HasRosters);
        Assert.True(viewModel.CreateFromText("0007 陈屿\n0012 苏晚晴 女", "八年级1班"));

        Assert.True(viewModel.HasRosters);
        Assert.Equal("八年级1班", viewModel.SelectedRoster!.ClassName);
        Assert.Equal(2, viewModel.Entries.Count);
        Assert.Equal("0007", viewModel.Entries[0].Number);
    }

    [Fact]
    public void Library_PreparesUpdateWithoutWriting_ThenCommitsNewRevision()
    {
        var store = SeededStore(out var snapshot);
        var viewModel = new RosterLibraryViewModel(store);

        var renamed = snapshot.Entries.Select((entry, index) =>
            index == 0 ? entry with { Name = "苏晚晴" } : entry).ToArray();

        Assert.True(viewModel.PrepareUpdateFromText(
            string.Join("\n", renamed.Select(entry => $"{entry.Number} {entry.Name} {entry.Gender}")),
            "八年级1班"));

        Assert.True(viewModel.HasPendingUpdate);
        Assert.True(viewModel.HasDiff);
        Assert.Equal(1, store.Get(snapshot.RosterId).Snapshot!.Revision);

        Assert.True(viewModel.CommitPendingUpdate());
        Assert.Equal(2, store.Get(snapshot.RosterId).Snapshot!.Revision);
        Assert.Equal("苏晚晴", store.Get(snapshot.RosterId).Snapshot!.Entries[0].Name);
        Assert.False(viewModel.HasPendingUpdate);
    }

    [Fact]
    public void Library_DeleteKeepsProjectSnapshotsAndReportsReferences()
    {
        var store = SeededStore(out var snapshot);
        store.ReportReference(snapshot.ToLink(), "seatgrid");

        var viewModel = new RosterLibraryViewModel(store);
        var impact = viewModel.DescribeDeleteImpact();

        Assert.Contains("seatgrid", impact);
        Assert.Contains("快照", impact);

        var result = viewModel.DeleteSelected();

        Assert.True(result.Ok);
        Assert.False(store.Get(snapshot.RosterId).Ok);
        Assert.Contains("快照", viewModel.StatusText);
    }

    [Fact]
    public void Library_ReportsDamagedFilesWithoutTouchingThem()
    {
        var store = new InMemoryRosterLibraryStore();
        store.AddDamaged("r-broken", "名单登记文件无法识别，可能已损坏。");

        var viewModel = new RosterLibraryViewModel(store);

        Assert.Single(viewModel.DamagedMessages);
        Assert.Contains("原文件已原样保留", viewModel.DamagedMessages[0]);
    }

    [Fact]
    public void Library_ComparesSelectedRevisionWithPrevious()
    {
        var store = SeededStore(out var snapshot);
        var renamed = snapshot.Entries.ToArray();
        renamed[0] = renamed[0] with { Name = "苏晚晴" };
        store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed);

        var viewModel = new RosterLibraryViewModel(store);
        viewModel.SelectedRevision = viewModel.Revisions.Single(item => item.Revision == 2);

        Assert.True(viewModel.CompareSelectedWithPrevious());
        Assert.True(viewModel.HasDiff);
        Assert.Contains("第 1 版 → 第 2 版", viewModel.DiffTitle);
    }
}
