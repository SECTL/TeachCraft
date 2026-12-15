using SeatGrid.App;
using SeatGrid.Core.Models;
using TeachCraft.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 归位接本机名单库：取用（明确是否保留座位映射）、存入、经差异确认的升级与删除保护。
/// 全部走内存名单库，不碰真实 %LOCALAPPDATA%。
/// </summary>
public sealed class SeatGridRosterLibraryTests
{
    private static RosterEntry Entry(string name, string number, string gender = "") =>
        new(name, number, gender);

    private static IReadOnlyList<RosterEntry> FortyEntries()
    {
        var list = new List<RosterEntry>();
        for (var index = 1; index <= 40; index++)
        {
            list.Add(Entry($"示例学生{index:00}", index.ToString("D4"), index % 2 == 0 ? "女" : "男"));
        }

        // 重名与前导零必须原样保留：学号保持唯一，姓名故意重名。
        list[0] = Entry("陈屿", "0001", "男");
        list[1] = Entry("陈屿", "0002", "女");
        return list;
    }

    private static (SeatGridViewModel ViewModel, InMemoryRosterLibraryStore Store, RosterSnapshot Snapshot)
        NewViewModelWithLibrary()
    {
        var store = new InMemoryRosterLibraryStore();
        var snapshot = store.Create("八年级1班", "八年级1班", FortyEntries(), "从 制式 存入").Snapshot!;
        var viewModel = new SeatGridViewModel();
        viewModel.AttachRosterLibrary(store);
        return (viewModel, store, snapshot);
    }

    [Fact]
    public void ApplyLibraryRoster_KeepsLeadingZerosDuplicateNamesAndOrder()
    {
        var (viewModel, _, snapshot) = NewViewModelWithLibrary();

        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);

        Assert.Equal(40, viewModel.StudentCount);
        Assert.Equal(new[] { "0001", "0002" }, viewModel.GetModels().Take(2).Select(student => student.Number).ToArray());
        Assert.Equal(new[] { "陈屿", "陈屿" }, viewModel.GetModels().Take(2).Select(student => student.Name).ToArray());
        Assert.Equal(snapshot.RosterId, viewModel.RosterLibraryLink!.RosterId);
        Assert.Equal(1, viewModel.RosterLibraryLink.Revision);
    }

    [Fact]
    public void ApplyLibraryRoster_WithoutKeepingMapping_ClearsSeats()
    {
        var (viewModel, _, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);
        viewModel.AutoArrange();
        Assert.Contains(viewModel.AllStudents, student => student.IsAssigned);

        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);

        Assert.All(viewModel.AllStudents, student => Assert.False(student.IsAssigned));
    }

    [Fact]
    public void ApplyLibraryRoster_KeepingMapping_MovesSeatsToTheSameStudents()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);
        viewModel.AutoArrange();

        var before = viewModel.AllStudents.Select(student => (student.Id, student.SeatLabel)).ToList();
        var pinned = viewModel.AllStudents[0];
        viewModel.Constraints.TogglePin(pinned, new SeatPosition(0, 0, 0));

        // 新名单：改一个名字、去掉一位、加一位。
        var entries = snapshot.Entries.ToArray();
        entries[2] = entries[2] with { Name = "苏晚晴" };
        var removedIndex = 3;
        var added = Entry("新同学", "0099", "女");
        var next = entries.Where((_, index) => index != removedIndex).Append(added).ToArray();
        var updated = store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", next).Snapshot!;

        viewModel.ApplyLibraryRoster(updated, keepSeatMapping: true);

        Assert.Equal(40, viewModel.StudentCount);

        // 延续的学生：身份与座位都没变。
        var continued = viewModel.AllStudents.Single(student => student.Name == "苏晚晴");
        Assert.Equal(before[2].Id, continued.Id);
        Assert.True(continued.IsAssigned);
        Assert.Equal(before[2].SeatLabel, continued.SeatLabel);
        Assert.True(viewModel.Constraints.IsPinned(pinned.Id));

        // 被移除的学生连同座位与约束一起消失。
        var removedId = before[removedIndex].Id;
        Assert.DoesNotContain(viewModel.AllStudents, student => student.Id == removedId);

        // 新增的学生还没有座位。
        var created = viewModel.AllStudents.Single(student => student.Name == "新同学");
        Assert.False(created.IsAssigned);
    }

    [Fact]
    public void LibraryUpdate_LeavesDocumentUntouchedAndOffersUpgrade()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);
        viewModel.AutoArrange();

        var renamed = snapshot.Entries.ToArray();
        renamed[2] = renamed[2] with { Name = "苏晚晴" };
        store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed);

        viewModel.RefreshRosterLibraryState();

        Assert.True(viewModel.CanUpgradeRosterLibrary);
        Assert.Contains("新版本", viewModel.RosterLibraryHint);
        Assert.Equal("示例学生03", viewModel.GetModels()[2].Name);
        Assert.Equal(1, viewModel.RosterLibraryLink!.Revision);
    }

    [Fact]
    public void Upgrade_AppliesConfirmedPlan_PreservingSeatsAndConstraints()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);
        viewModel.AutoArrange();

        var before = viewModel.AllStudents.Select(student => (student.Id, student.SeatLabel)).ToList();
        var pinned = viewModel.AllStudents[0];
        viewModel.Constraints.TogglePin(pinned, new SeatPosition(0, 0, 0));

        var entries = snapshot.Entries.ToArray();
        entries[0] = entries[0] with { Name = "陈屿改" };
        var removedIndex = 5;
        var next = entries.Where((_, index) => index != removedIndex).ToArray();
        var target = store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", next).Snapshot!;

        var current = viewModel.CurrentRosterSnapshot()!;
        var plan = RosterUpgradePlan.FromDiff(RosterDiff.Compute(current.Entries, target.Entries));

        viewModel.ApplyLibraryRosterUpgrade(target, plan);

        Assert.Equal(39, viewModel.StudentCount);
        Assert.Equal("陈屿改", viewModel.GetModels()[0].Name);
        Assert.Equal(before[0].SeatLabel, viewModel.AllStudents[0].SeatLabel);
        Assert.True(viewModel.Constraints.IsPinned(pinned.Id));

        var removedId = before[removedIndex].Id;
        Assert.DoesNotContain(viewModel.AllStudents, student => student.Id == removedId);
        Assert.Equal(2, viewModel.RosterLibraryLink!.Revision);
    }

    [Fact]
    public void Upgrade_IsOneUndoableStep_AndRestoresTheOldLink()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);
        viewModel.AutoArrange();

        var before = viewModel.GetModels().Select(student => student.Name).ToArray();

        var renamed = snapshot.Entries.ToArray();
        renamed[0] = renamed[0] with { Name = "陈屿改" };
        var target = store.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed).Snapshot!;

        var current = viewModel.CurrentRosterSnapshot()!;
        var plan = RosterUpgradePlan.FromDiff(RosterDiff.Compute(current.Entries, target.Entries));
        viewModel.ApplyLibraryRosterUpgrade(target, plan);

        Assert.True(viewModel.CanUndo);
        viewModel.Undo();

        Assert.Equal(before, viewModel.GetModels().Select(student => student.Name).ToArray());
        Assert.Equal(1, viewModel.RosterLibraryLink!.Revision);
    }

    [Fact]
    public void DeletedLibraryRoster_KeepsDocumentAndSaysSo()
    {
        var (viewModel, store, snapshot) = NewViewModelWithLibrary();
        viewModel.ApplyLibraryRoster(snapshot, keepSeatMapping: false);
        viewModel.AutoArrange();

        store.Delete(snapshot.RosterId);
        viewModel.RefreshRosterLibraryState();

        Assert.False(viewModel.CanUpgradeRosterLibrary);
        Assert.Contains("删除", viewModel.RosterLibraryHint);
        Assert.Equal(40, viewModel.StudentCount);
        Assert.Contains(viewModel.AllStudents, student => student.IsAssigned);
    }

    [Fact]
    public void LinkRosterLibrary_WithoutStudents_DoesNothing()
    {
        var store = new InMemoryRosterLibraryStore();
        var snapshot = store.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var viewModel = new SeatGridViewModel();
        viewModel.AttachRosterLibrary(store);

        viewModel.LinkRosterLibrary(snapshot);

        Assert.False(viewModel.HasRosterLibraryLink);
    }
}
