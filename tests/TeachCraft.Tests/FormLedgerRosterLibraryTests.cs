using System.Text.Json;
using FormLedger.App;
using FormLedger.Core;
using FormLedger.Core.Models;
using FormLedger.Core.Persistence;
using FormLedger.Core.Roster;
using TeachCraft.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 制式接本机名单库：取用、存入、升级、删除保护与旧工作区无损读入。
/// 全部走内存名单库与内存 / 临时工作区，不碰真实 %LOCALAPPDATA%。
/// </summary>
public sealed class FormLedgerRosterLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "teachcraft-formledger-roster-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录删不掉不影响结论。
        }
    }

    private static RosterEntry Entry(string name, string number, string gender = "", string group = "") =>
        new(name, number, gender, null, null, null, string.Empty, group);

    private static IReadOnlyList<RosterEntry> FortyEntries()
    {
        var list = new List<RosterEntry>();
        for (var index = 1; index <= 40; index++)
        {
            list.Add(Entry($"示例学生{index:00}", index.ToString("D4"), index % 2 == 0 ? "女" : "男", "第一组"));
        }

        // 重名与前导零必须原样保留：学号保持唯一，姓名故意重名。
        list[0] = Entry("陈屿", "0001", "男", "第一组");
        list[1] = Entry("陈屿", "0002", "女", "第二组");
        return list;
    }

    private static FormLedgerViewModel NewViewModel(
        IRosterLibraryStore library,
        IFormWorkspaceStore? store = null) =>
        new(store ?? new InMemoryFormWorkspaceStore(), () => new DateOnly(2026, 12, 15), library);

    [Fact]
    public void PickFromLibrary_ReplacesRosterAndRemembersThatRevision()
    {
        var library = new InMemoryRosterLibraryStore();
        var snapshot = library.Create("八年级1班", "八年级1班", FortyEntries(), "从 归位 存入").Snapshot!;
        var workspace = new InMemoryFormWorkspaceStore();
        var viewModel = NewViewModel(library, workspace);

        viewModel.ApplyLibraryRoster(snapshot);

        Assert.Equal(40, viewModel.Students.Count);
        Assert.Equal(new[] { "0001", "0002" }, viewModel.Students.Take(2).Select(student => student.Number).ToArray());
        Assert.Equal(new[] { "陈屿", "陈屿" }, viewModel.Students.Take(2).Select(student => student.Name).ToArray());
        Assert.True(viewModel.HasRosterLink);
        Assert.Equal(snapshot.RosterId, viewModel.RosterLink!.RosterId);
        Assert.Equal(1, viewModel.RosterLink.Revision);

        // 引用与名单都落了盘：重开工作区还在。
        var reopened = NewViewModel(library, workspace);
        Assert.Equal(40, reopened.Students.Count);
        Assert.Equal(snapshot.RosterId, reopened.RosterLink!.RosterId);
        Assert.Equal(1, reopened.RosterLink.Revision);
    }

    [Fact]
    public void PickFromLibrary_UsesTheRosterClassName_NotTheCurrentWorkspaceOne()
    {
        var library = new InMemoryRosterLibraryStore();
        var first = library.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var workspace = new InMemoryFormWorkspaceStore();
        var viewModel = NewViewModel(library, workspace);
        viewModel.ApplyLibraryRoster(first);

        var second = library.Create(
            "八年级2班",
            "八年级2班",
            new[] { Entry("陆明川", "0001", "男", "第一组") }).Snapshot!;

        viewModel.ApplyLibraryRoster(second);

        // 取用哪份名单，班级名就跟着哪份名单走：不能把 2 班的学生塞进 1 班。
        Assert.Equal("八年级2班", viewModel.ClassName);
        Assert.Single(viewModel.Students);
        Assert.Equal("陆明川", viewModel.Students[0].Name);

        var reopened = NewViewModel(library, workspace);
        Assert.Equal("八年级2班", reopened.ClassName);
    }

    [Fact]
    public void LibraryUpdate_LeavesWorkspaceUntouchedAndOffersUpgrade()
    {
        var library = new InMemoryRosterLibraryStore();
        var snapshot = library.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var viewModel = NewViewModel(library);
        viewModel.ApplyLibraryRoster(snapshot);

        var renamed = snapshot.Entries.ToArray();
        renamed[2] = renamed[2] with { Name = "苏晚晴" };
        library.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", renamed);

        viewModel.RefreshRosterLinkState();

        Assert.True(viewModel.CanUpgradeRoster);
        Assert.Contains("新", viewModel.RosterUpgradeHint);
        // 工程仍然引用第 1 版：名单一个字段都没变。
        Assert.Equal("示例学生03", viewModel.Students[2].Name);
        Assert.Equal(1, viewModel.RosterLink!.Revision);
    }

    [Fact]
    public void Upgrade_AppliesConfirmedPlan_KeepingIdsOfContinuedStudents()
    {
        var library = new InMemoryRosterLibraryStore();
        var snapshot = library.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var viewModel = NewViewModel(library);
        viewModel.ApplyLibraryRoster(snapshot);

        var oldIds = viewModel.Students.Select(student => student.Id).ToArray();

        // 新版本：改一个名字、删一个学生、加一个学生。
        var target = snapshot.Entries.ToArray();
        target[0] = target[0] with { Name = "陈屿改" };
        target[5] = Entry("新同学", "0099", "女", "第三组");
        var removedOldIndex = 3;
        var targetEntries = target.Where((_, index) => index != removedOldIndex).ToArray();

        var updated = library.Update(snapshot.RosterId, 1, "八年级1班", "八年级1班", targetEntries).Snapshot!;
        var plan = RosterUpgradePlan.FromDiff(
            RosterDiff.Compute(FormRosterLibrary.ToEntries(viewModel.Students), updated.Entries));

        viewModel.ApplyRosterUpgrade(updated, plan);

        // 删掉一位、换掉一位：名单从 40 人变成 39 人。
        Assert.Equal(39, viewModel.Students.Count);
        Assert.Equal("陈屿改", viewModel.Students[0].Name);
        Assert.Equal(oldIds[0], viewModel.Students[0].Id);          // 延续的学生保留身份
        Assert.Equal("新同学", viewModel.Students[4].Name);          // 新增的按新版本顺序落位
        Assert.DoesNotContain(viewModel.Students, student => student.Id == oldIds[removedOldIndex]);
        Assert.DoesNotContain(viewModel.Students, student => student.Id == oldIds[5]);
        Assert.Equal(updated.Revision, viewModel.RosterLink!.Revision);
    }

    [Fact]
    public void Upgrade_RejectsPlanThatDoesNotCoverEveryone()
    {
        var library = new InMemoryRosterLibraryStore();
        var snapshot = library.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var viewModel = NewViewModel(library);
        viewModel.ApplyLibraryRoster(snapshot);

        var before = viewModel.Students.Count;
        var plan = new RosterUpgradePlan(
            Array.Empty<RosterUpgradePair>(),
            Array.Empty<int>(),
            Array.Empty<int>());

        Assert.Throws<FormLedgerException>(() => viewModel.ApplyRosterUpgrade(snapshot, plan));
        Assert.Equal(before, viewModel.Students.Count);
        Assert.Equal(1, viewModel.RosterLink!.Revision);
    }

    [Fact]
    public void DeletedLibraryRoster_KeepsWorkspaceRosterAndSaysSo()
    {
        var library = new InMemoryRosterLibraryStore();
        var snapshot = library.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var viewModel = NewViewModel(library);
        viewModel.ApplyLibraryRoster(snapshot);

        library.Delete(snapshot.RosterId);
        viewModel.RefreshRosterLinkState();

        Assert.False(viewModel.CanUpgradeRoster);
        Assert.Contains("没有这份名单", viewModel.RosterUpgradeHint);
        Assert.Equal(40, viewModel.Students.Count);
    }

    [Fact]
    public void PickFromLibrary_WhenSavingFails_RollsBackRosterLinkAndReference()
    {
        var library = new InMemoryRosterLibraryStore();
        var snapshot = library.Create("八年级1班", "八年级1班", FortyEntries()).Snapshot!;
        var workspace = new InMemoryFormWorkspaceStore();
        var viewModel = NewViewModel(library, workspace);
        viewModel.ApplyLibraryRoster(snapshot);

        var studentsBefore = viewModel.Students.Select(student => student.Id).ToArray();
        var linkBefore = viewModel.RosterLink!;

        // 第二次取用时保存失败：名单、引用与引用登记必须整次回滚。
        workspace.FailNextSave("磁盘空间不足");
        var other = library.Create("八年级2班", "八年级2班", FortyEntries()).Snapshot!;

        var applied = viewModel.ApplyLibraryRoster(other);

        Assert.False(applied);
        Assert.Equal(studentsBefore, viewModel.Students.Select(student => student.Id).ToArray());
        Assert.Equal(linkBefore.RosterId, viewModel.RosterLink!.RosterId);
        Assert.Equal(linkBefore.Revision, viewModel.RosterLink.Revision);
        Assert.Single(library.ReferencesOf(linkBefore.RosterId));
        Assert.Empty(library.ReferencesOf(other.RosterId));
    }

    [Fact]
    public void SaveToLibrary_LinksTheSnapshotThatWasJustStored()
    {
        var library = new InMemoryRosterLibraryStore();
        var viewModel = NewViewModel(library);
        viewModel.ApplyRoster(new FormRosterImportResult(
            new FormRoster("八年级1班", new[]
            {
                FormStudent.Create("0007", "陈屿", "男", "第一组"),
                FormStudent.Create("0012", "苏晚晴", "女", "第二组"),
            }),
            Array.Empty<string>()));

        var snapshot = library.Create(
            "八年级1班",
            "八年级1班",
            FormRosterLibrary.ToEntries(viewModel.Students),
            "从 制式 存入").Snapshot!;

        viewModel.LinkLibraryRoster(snapshot);

        Assert.Equal(snapshot.RosterId, viewModel.RosterLink!.RosterId);
        Assert.Equal(1, viewModel.RosterLink.Revision);
        Assert.Single(library.ReferencesOf(snapshot.RosterId));
    }

    [Fact]
    public void OldWorkspaceWithoutLibraryLink_LoadsLosslessly()
    {
        Directory.CreateDirectory(_root);
        var workspacePath = Path.Combine(_root, "workspace.json");

        // 旧版工作区：没有名单库引用字段。
        var legacy = new
        {
            SchemaVersion = 1,
            ClassName = "八年级1班",
            RosterSourcePath = (string?)null,
            Students = new[]
            {
                new { Id = Guid.NewGuid(), Number = "0007", Name = "陈屿", Gender = "男", Group = "第一组" },
            },
            SelectedTemplateId = (string?)null,
            Settings = new Dictionary<string, object>(),
            UpdatedAt = DateTimeOffset.Now,
        };
        File.WriteAllText(workspacePath, JsonSerializer.Serialize(legacy));

        var library = new InMemoryRosterLibraryStore();
        var viewModel = NewViewModel(library, new FileFormWorkspaceStore(_root));

        Assert.Single(viewModel.Students);
        Assert.Equal("0007", viewModel.Students[0].Number);
        Assert.False(viewModel.HasRosterLink);
        Assert.False(viewModel.CanUpgradeRoster);
    }
}
