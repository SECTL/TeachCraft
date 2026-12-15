using MeetRoster.App;
using TeachCraft.Roster;
using TeachCraft.Roster.App;

namespace TeachCraft.Tests;

/// <summary>
/// 竞名接本机名单库：从名单库创建报名名单（按班级名新建 / 整班替换）、存入与经差异确认的升级。
/// 竞名不把学号写进报名表（号码布是运动会号码），但升级时仍用名单库里的学号确认「是不是同一个人」。
/// </summary>
public sealed class MeetRosterRosterLibraryTests
{
    private static RosterEntry Entry(string name, string number = "", string gender = "") =>
        new(name, number, gender);

    private static IReadOnlyList<RosterEntry> FortyEntries()
    {
        var list = new List<RosterEntry>();
        for (var index = 1; index <= 40; index++)
        {
            list.Add(Entry($"示例学生{index:00}", index.ToString("D4"), index % 2 == 0 ? "女" : "男"));
        }

        // 重名与前导零原样保留：学号保持唯一，姓名故意重名。
        list[0] = Entry("陈屿", "0001", "男");
        list[1] = Entry("陈屿", "0002", "女");
        return list;
    }

    private static (MeetRosterViewModel ViewModel, InMemoryRosterLibraryStore Store, RosterSnapshot Snapshot)
        NewViewModelWithLibrary()
    {
        var store = new InMemoryRosterLibraryStore();
        var snapshot = store.Create("八年级1班", "八年级1班", FortyEntries(), "从 制式 存入").Snapshot!;
        var viewModel = new MeetRosterViewModel();
        viewModel.AttachRosterLibrary(store);
        return (viewModel, store, snapshot);
    }

    [Fact]
    public void ApplyRosterFromLibrary_CreatesTheClassRoster_InOrder_AndLinksThatRevision()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();

        viewModel.ApplyRosterFromLibrary(snapshot);

        var meetClass = Assert.Single(viewModel.AllClasses);
        Assert.Equal("八年级1班", meetClass.Name);
        Assert.Equal(40, meetClass.Athletes.Count);
        Assert.Equal(new[] { "陈屿", "陈屿", "示例学生03" },
            meetClass.Athletes.Take(3).Select(row => row.Source.Name).ToArray());
        Assert.Equal("男子", meetClass.Athletes[0].Source.Gender);
        Assert.Equal("女子", meetClass.Athletes[1].Source.Gender);

        Assert.True(viewModel.HasRosterLibraryLink);
        Assert.Equal(snapshot.RosterId, viewModel.RosterLibrarySnapshot!.RosterId);
        Assert.Equal(1, viewModel.RosterLibrarySnapshot.Revision);
        Assert.Single(store.ReferencesOf(snapshot.RosterId));
    }

    [Fact]
    public void ApplyRosterFromLibrary_ReplacesAnExistingClassWholesale()
    {
        var (viewModel, _, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyRosterFromLibrary(snapshot);
        viewModel.AllClasses[0].Athletes[0].Source.IndividualEvent1 = "100米";

        var other = snapshot with
        {
            Name = "八年级1班（重排）",
            Entries = new[] { Entry("陆明川", "0001", "男") },
        };
        viewModel.ApplyRosterFromLibrary(other);

        var meetClass = Assert.Single(viewModel.AllClasses);
        Assert.Equal("八年级1班", meetClass.Name);
        Assert.Single(meetClass.Athletes);
        Assert.Equal("陆明川", meetClass.Athletes[0].Source.Name);
        Assert.Equal(string.Empty, meetClass.Athletes[0].Source.IndividualEvent1);
    }

    [Fact]
    public void LibraryUpdate_LeavesProjectUntouched_AndRaisesTheNewerRevisionHint()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyRosterFromLibrary(snapshot);

        var renamed = snapshot.Entries.ToArray();
        renamed[2] = renamed[2] with { Name = "苏晚晴" };
        store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed);

        // 名单库事件会主动刷新提示：不用再点任何按钮。
        Assert.True(viewModel.HasNewerRosterLibraryRevision);
        Assert.Contains("新版本", viewModel.RosterLibraryHint);

        var target = viewModel.GetRosterLibraryUpgradeTarget();
        Assert.NotNull(target);
        Assert.Equal(2, target!.Revision);

        // 没确认之前，报名名单一个字段都没变。
        Assert.Equal("示例学生03", viewModel.AllClasses[0].Athletes[2].Source.Name);
        Assert.Equal(1, viewModel.RosterLibrarySnapshot!.Revision);
    }

    [Fact]
    public void Upgrade_KeepsContinuedAthletesWithTheirEvents_AndFollowsTargetOrder()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyRosterFromLibrary(snapshot);

        // 给第一位运动员报一个项目：升级后必须还在。
        viewModel.AllClasses[0].Athletes[0].Source.IndividualEvent1 = "100米";
        var firstAthlete = viewModel.AllClasses[0].Athletes[0].Source;

        // 新版本：改一个名字、去掉一位、把另一位挪到末尾（顺序必须按新版本走）。
        var entries = snapshot.Entries.ToArray();
        entries[0] = entries[0] with { Name = "陈屿改" };
        var removedIndex = 5;
        var moved = entries.Where((_, index) => index != removedIndex).ToList();
        var tail = moved[^1];
        moved.RemoveAt(moved.Count - 1);
        moved.Add(tail);
        var target = store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", moved).Snapshot!;

        var current = viewModel.CurrentRosterLibrarySnapshot()!;
        var plan = RosterUpgradePlan.FromDiff(RosterDiff.Compute(current.Entries, target.Entries));
        viewModel.ApplyRosterLibraryUpgrade(new RosterUpgradeDecision(target, plan));

        var meetClass = Assert.Single(viewModel.AllClasses);
        Assert.Equal(39, meetClass.Athletes.Count);
        Assert.Equal("陈屿改", meetClass.Athletes[0].Source.Name);
        Assert.Same(firstAthlete, meetClass.Athletes[0].Source);          // 延续的运动员是同一个对象
        Assert.Equal("100米", meetClass.Athletes[0].Source.IndividualEvent1); // 项目报名没丢
        Assert.Equal("示例学生40", meetClass.Athletes[^1].Source.Name);    // 顺序按新版本
        Assert.Equal(2, viewModel.RosterLibrarySnapshot!.Revision);
        Assert.False(viewModel.HasNewerRosterLibraryRevision);
    }

    [Fact]
    public void Upgrade_WithAnIncompletePlan_IsRefusedAndLeavesTheProjectUntouched()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyRosterFromLibrary(snapshot);

        var target = store.Update(
            snapshot.RosterId,
            1,
            "八年级1班",
            "八年级1班",
            snapshot.Entries.ToArray()).Snapshot!;

        var empty = new RosterUpgradePlan(
            Array.Empty<RosterUpgradePair>(),
            Array.Empty<int>(),
            Array.Empty<int>());

        viewModel.ApplyRosterLibraryUpgrade(new RosterUpgradeDecision(target, empty));

        Assert.Equal(40, viewModel.AllClasses[0].Athletes.Count);
        Assert.Equal(1, viewModel.RosterLibrarySnapshot!.Revision);
    }

    [Fact]
    public void LinkRosterLibrarySave_RegistersTheStoredRevision()
    {
        var store = RosterLibrary.UseInMemory();
        var saved = store.Create("八年级1班", "八年级1班", FortyEntries(), "从 竞名 存入").Snapshot!;
        var viewModel = new MeetRosterViewModel();
        viewModel.AttachRosterLibrary(store);

        viewModel.LinkRosterLibrarySave(saved);

        Assert.True(viewModel.HasRosterLibraryLink);
        Assert.Equal(saved.RosterId, viewModel.RosterLibrarySnapshot!.RosterId);
        Assert.Single(store.ReferencesOf(saved.RosterId));
    }

    [Fact]
    public void EmptySnapshot_IsRefusedWithoutTouchingTheProject()
    {
        var (viewModel, _, _) = NewViewModelWithLibrary();
        var empty = new RosterSnapshot(
            "r00000000000000000000000000000000",
            1,
            "空名单",
            "八年级1班",
            DateTimeOffset.UtcNow,
            Array.Empty<RosterEntry>());

        viewModel.ApplyRosterFromLibrary(empty);

        Assert.Empty(viewModel.AllClasses);
        Assert.False(viewModel.HasRosterLibraryLink);
    }
}
