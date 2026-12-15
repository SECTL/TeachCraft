using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Homework.App;
using Homework.Core;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Roster;
using TeachCraft.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 辑册接本机名单库：取用、存入、升级、引用解除与旧归档无损读入。
/// 全部走内存名单库与临时页文件，不碰真实 %LOCALAPPDATA%。
/// 姓名全为虚构（陈屿 / 苏晚晴 / 许砚）。
/// </summary>
public sealed class HomeworkRosterLibraryTests : IDisposable
{
    private readonly List<string> _tempFiles = [];
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "teachcraft-homework-roster-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var file in _tempFiles)
            if (File.Exists(file)) File.Delete(file);

        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录删不掉不影响结论。
        }
    }

    private static RosterEntry Entry(string name, string number = "", string group = "") =>
        new(name, number, OriginalGroup: group);

    private static RosterSnapshot Snapshot(int revision, IReadOnlyList<RosterEntry> entries, string rosterId = "r1") =>
        new(rosterId, revision, "八年级名单", "八年级1班", DateTimeOffset.UtcNow, entries);

    private string NewSource()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private HomeworkPage AddPage(HomeworkBatch batch, string hash = "h")
    {
        Assert.True(
            batch.TryAddPage(NewSource(), HomeworkPageKind.Image, 1, hash, 100, 200, out var page, out var error),
            error);
        return page!;
    }

    private static (HomeworkClass Cls, HomeworkStudent A, HomeworkStudent B) Roster(HomeworkBatch batch)
    {
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "0007", "陈屿");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "0012", "苏晚晴");
        batch.LoadRoster([cls], [a, b]);
        return (cls, a, b);
    }

    // ----------------------------- 换算 -----------------------------

    [Fact]
    public void LibrarySnapshot_KeepsOrderAndGroupsClassesByFirstAppearance()
    {
        var snapshot = Snapshot(1, new[]
        {
            Entry("陈屿", "0007", "八年级1班"),
            Entry("许砚", "0003", "八年级2班"),
            Entry("苏晚晴", "0012", "八年级1班"),
        });

        var result = HomeworkRosterLibrary.ToRosterImportResult(snapshot);

        Assert.Equal(new[] { "八年级1班", "八年级2班" }, result.Classes.Select(cls => cls.Name));
        Assert.Equal(new[] { "陈屿", "许砚", "苏晚晴" }, result.Students.Select(student => student.Name));
        // 学号是文本：前导零原样保留。
        Assert.Equal(new[] { "0007", "0003", "0012" }, result.Students.Select(student => student.Number));
        Assert.Equal(result.Classes[0].Id, result.Students[0].ClassId);
        Assert.Equal(result.Classes[1].Id, result.Students[1].ClassId);
        Assert.Equal(result.Classes[0].Id, result.Students[2].ClassId);
    }

    [Fact]
    public void LibrarySnapshotWithoutClassName_FallsBackToSnapshotClassThenUnassigned()
    {
        var withSnapshotClass = Snapshot(1, new[] { Entry("陈屿", "0007", group: string.Empty) });
        Assert.Equal("八年级1班", HomeworkRosterLibrary.ToRosterImportResult(withSnapshotClass).Classes[0].Name);

        var withoutAny = new RosterSnapshot(
            "r1", 1, "八年级名单", string.Empty, DateTimeOffset.UtcNow, new[] { Entry("陈屿", "0007") });
        Assert.Equal("未分班", HomeworkRosterLibrary.ToRosterImportResult(withoutAny).Classes[0].Name);
    }

    [Fact]
    public void LibrarySnapshotWithNamelessEntry_IsRejectedWholesale()
    {
        var snapshot = Snapshot(1, new[] { Entry("陈屿", "0007"), Entry("   ", "0012") });

        var error = Assert.Throws<HomeworkException>(() => HomeworkRosterLibrary.ToRosterImportResult(snapshot));
        Assert.Contains("没有姓名", error.Message);
    }

    [Fact]
    public void ToEntries_KeepsRosterOrderAndWritesClassIntoGroup()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        Roster(batch);

        var entries = HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students);

        Assert.Equal(new[] { "陈屿", "苏晚晴" }, entries.Select(entry => entry.Name));
        Assert.Equal(new[] { "0007", "0012" }, entries.Select(entry => entry.Number));
        Assert.All(entries, entry => Assert.Equal("八年级1班", entry.OriginalGroup));
    }

    [Fact]
    public void DroppedFieldsWarning_NamesOnlyFieldsThatActuallyCarryValues()
    {
        Assert.Null(HomeworkRosterLibrary.DroppedFieldsWarning(new[] { Entry("陈屿", "0007") }));

        var warning = HomeworkRosterLibrary.DroppedFieldsWarning(new[]
        {
            new RosterEntry("陈屿", "0007", "男", Height: 168, Notes: "近视"),
        });

        Assert.NotNull(warning);
        Assert.Contains("性别", warning);
        Assert.Contains("身高", warning);
        Assert.Contains("备注", warning);
        Assert.DoesNotContain("视力", warning);
    }

    // ----------------------------- 升级（批次聚合） -----------------------------

    [Fact]
    public void Upgrade_KeepsContinuedStudentsAndTheirPageMatches()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var a = new HomeworkStudent(Guid.NewGuid(), cls.Id, "0007", "陈屿");
        var b = new HomeworkStudent(Guid.NewGuid(), cls.Id, "0012", "苏晚晴");
        var c = new HomeworkStudent(Guid.NewGuid(), cls.Id, "0003", "许砚");
        batch.LoadRoster([cls], [a, b, c]);

        var pageA = AddPage(batch, "a");
        var pageB = AddPage(batch, "b");
        var pageC = AddPage(batch, "c");
        batch.Match(pageA.Id, a.Id);
        batch.Match(pageB.Id, b.Id);
        batch.Match(pageC.Id, c.Id);

        // 被移除学生的页面带着识别、批改与匹配建议：升级后必须一并清掉，不能留幽灵结果。
        pageB.Recognition = new Homework.Core.Recognition.PageRecognition(
            default, "0012", 0.9, null, DateTimeOffset.UtcNow);
        pageB.MatchSuggestion = new PageMatchSuggestion(true, "需要确认");
        pageB.Grading = new Dictionary<string, Homework.Core.Grading.GradingResult>();

        // 新版本：改一个名字、删一个学生、加一个学生。
        var target = Snapshot(2, new[]
        {
            Entry("陈屿改", "0007", "八年级1班"),
            Entry("许砚", "0003", "八年级1班"),
            Entry("新同学", "0099", "八年级1班"),
        });
        var plan = RosterUpgradePlan.FromDiff(
            RosterDiff.Compute(HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students), target.Entries));

        var unmatched = batch.ApplyRosterUpgrade(target, plan);

        Assert.Equal(3, batch.Students.Count);
        Assert.Equal(new[] { "陈屿改", "许砚", "新同学" }, batch.Students.Select(student => student.Name));
        Assert.Equal(a.Id, batch.Students[0].Id); // 延续的学生保留身份
        Assert.Equal(c.Id, batch.Students[1].Id);
        Assert.DoesNotContain(batch.Students, student => student.Id == b.Id);
        Assert.Equal(cls.Id, batch.Classes[0].Id); // 同名班级沿用原 Id

        Assert.Equal(a.Id, pageA.StudentId);
        Assert.Equal(c.Id, pageC.StudentId);
        Assert.Null(pageB.StudentId);              // 被移除的学生连同页匹配一起清掉
        Assert.Null(pageB.Recognition);
        Assert.Null(pageB.Grading);
        Assert.Null(pageB.MatchSuggestion);
        Assert.Equal(1, unmatched);

        Assert.NotNull(batch.RosterLink);
        Assert.Equal(2, batch.RosterLink!.Revision);
    }

    [Fact]
    public void Upgrade_UnconfirmedSuspectedPair_BecomesRemoveAndAdd()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        var (_, a, _) = Roster(batch);
        var pageA = AddPage(batch);
        batch.Match(pageA.Id, a.Id);

        // 姓名相同、学号变了：疑似匹配，老师没确认就是两件事。
        var target = Snapshot(2, new[]
        {
            Entry("陈屿", "0008", "八年级1班"),
            Entry("苏晚晴", "0012", "八年级1班"),
        });
        var plan = RosterUpgradePlan.FromDiff(
            RosterDiff.Compute(HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students), target.Entries));

        Assert.Single(plan.RemovedOldIndexes);
        Assert.Single(plan.AddedNewIndexes);

        batch.ApplyRosterUpgrade(target, plan);

        Assert.DoesNotContain(batch.Students, student => student.Id == a.Id);
        Assert.Contains(batch.Students, student => student.Number == "0008" && student.Name == "陈屿");
        Assert.Null(pageA.StudentId);
    }

    [Fact]
    public void Upgrade_RejectsPlanThatDoesNotCoverEveryone()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        var (_, a, b) = Roster(batch);
        batch.SetRosterLink(new RosterLink("r1", 1, "八年级名单", "八年级1班"));
        var target = Snapshot(2, new[]
        {
            Entry("陈屿", "0007", "八年级1班"),
            Entry("苏晚晴", "0012", "八年级1班"),
        });
        var plan = new RosterUpgradePlan(
            Array.Empty<RosterUpgradePair>(), Array.Empty<int>(), Array.Empty<int>());

        Assert.Throws<HomeworkException>(() => batch.ApplyRosterUpgrade(target, plan));

        Assert.Equal(new[] { a.Id, b.Id }, batch.Students.Select(student => student.Id));
        Assert.Equal(1, batch.RosterLink!.Revision);
    }

    [Fact]
    public void Upgrade_RejectsDuplicateNumberInSameClass_WithoutTouchingBatch()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        var (_, a, b) = Roster(batch);
        var pageA = AddPage(batch);
        batch.Match(pageA.Id, a.Id);

        // 新版本里两个人同班同号：整批拒绝，名单与页匹配都不动。
        var target = Snapshot(2, new[]
        {
            Entry("陈屿", "0007", "八年级1班"),
            Entry("苏晚晴", "0007", "八年级1班"),
        });
        var plan = RosterUpgradePlan.FromDiff(
            RosterDiff.Compute(HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students), target.Entries));

        var error = Assert.Throws<HomeworkException>(() => batch.ApplyRosterUpgrade(target, plan));
        Assert.Contains("重复", error.Message);

        Assert.Equal(new[] { a.Id, b.Id }, batch.Students.Select(student => student.Id));
        Assert.Equal(a.Id, pageA.StudentId);
        Assert.Null(batch.RosterLink);
    }

    [Fact]
    public void Upgrade_MovesStudentToAnotherClass_KeepingIdentity()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        var (_, a, b) = Roster(batch);
        var pageA = AddPage(batch);
        batch.Match(pageA.Id, a.Id);

        var target = Snapshot(2, new[]
        {
            Entry("陈屿", "0007", "八年级2班"),
            Entry("苏晚晴", "0012", "八年级1班"),
        });
        var plan = RosterUpgradePlan.FromDiff(
            RosterDiff.Compute(HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students), target.Entries));

        batch.ApplyRosterUpgrade(target, plan);

        Assert.Equal(a.Id, batch.Students[0].Id);
        Assert.Equal(a.Id, pageA.StudentId);
        Assert.Equal(new[] { "八年级2班", "八年级1班" }, batch.Classes.Select(cls => cls.Name));
        Assert.Equal(batch.Classes[0].Id, batch.Students[0].ClassId);
        Assert.Equal(b.Id, batch.Students[1].Id);
    }

    // ----------------------------- 引用与归档 -----------------------------

    [Fact]
    public void LoadRoster_ClearsLibraryLink()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        batch.SetRosterLink(new RosterLink("r1", 3, "八年级名单", "八年级1班"));

        var cls = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        batch.LoadRoster([cls], [new HomeworkStudent(Guid.NewGuid(), cls.Id, "0001", "陈屿")]);

        Assert.Null(batch.RosterLink);
    }

    [Fact]
    public void Snapshot_KeepsLink_AndRestoreReadsItBack()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        Roster(batch);
        var link = new RosterLink("r1", 3, "八年级名单", "八年级1班");
        batch.SetRosterLink(link);

        var snapshot = batch.Snapshot(DateTimeOffset.Now);
        Assert.Equal(link, snapshot.RosterLink);

        var restored = HomeworkBatch.Restore(snapshot);
        Assert.Equal(link, restored.RosterLink);
    }

    [Fact]
    public void BrokenLink_IsDroppedInsteadOfRejectingArchive()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        Roster(batch);
        var snapshot = batch.Snapshot(DateTimeOffset.Now) with
        {
            RosterLink = new RosterLink(string.Empty, 0, "八年级名单", "八年级1班"),
        };

        Assert.Null(HomeworkBatch.Restore(snapshot).RosterLink);
    }

    [Fact]
    public void LegacyArchiveWithoutLink_LoadsLosslessly()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        Roster(batch);
        var snapshot = batch.Snapshot(DateTimeOffset.Now);

        // 旧格式归档：既没有 Revision 也没有 RosterLink。
        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() },
        });
        var node = JsonNode.Parse(json)!.AsObject();
        Assert.True(node.Remove("RosterLink"));
        Assert.True(node.Remove("Revision"));

        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, snapshot.Id.ToString("D") + ".json"), node.ToJsonString());

        var loaded = new FileHomeworkBatchStore(_root).Load(snapshot.Id);

        Assert.NotNull(loaded);
        Assert.Null(loaded!.RosterLink);
        Assert.Equal(0, loaded.Revision);
        Assert.Equal(2, loaded.Students.Count);
    }

    // ----------------------------- 工作区 -----------------------------

    [Fact]
    public void PickFromLibrary_ReplacesRosterAndRemembersThatRevision()
    {
        var library = new InMemoryRosterLibraryStore();
        var created = library.Create(
            "八年级1班", "八年级1班", new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") }, "从 归位 存入")
            .Snapshot!;
        var batch = HomeworkBatch.Create("第一次作业");
        var workspace = new BatchWorkspaceViewModel(batch, library: library);

        workspace.ApplyLibraryRoster(created);

        Assert.Equal(2, batch.Students.Count);
        Assert.True(workspace.HasRosterLink);
        Assert.Equal(created.RosterId, workspace.RosterLink!.RosterId);
        Assert.Equal(1, workspace.RosterLink.Revision);
        Assert.Single(library.ReferencesOf(created.RosterId));
        Assert.False(workspace.CanUpgradeRoster);
    }

    [Fact]
    public void PickFromLibrary_EmptySnapshot_ChangesNothing()
    {
        var library = new InMemoryRosterLibraryStore();
        var batch = HomeworkBatch.Create("第一次作业");
        var (_, a, b) = Roster(batch);
        var workspace = new BatchWorkspaceViewModel(batch, library: library);

        workspace.ApplyLibraryRoster(Snapshot(1, Array.Empty<RosterEntry>()));

        Assert.Equal(new[] { a.Id, b.Id }, batch.Students.Select(student => student.Id));
        Assert.False(workspace.HasRosterLink);
    }

    [Fact]
    public void LibraryUpdate_LeavesBatchUntouchedAndOffersUpgrade()
    {
        var library = new InMemoryRosterLibraryStore();
        var created = library.Create(
            "八年级1班", "八年级1班", new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") }).Snapshot!;
        var batch = HomeworkBatch.Create("第一次作业");
        var workspace = new BatchWorkspaceViewModel(batch, library: library);
        workspace.ApplyLibraryRoster(created);

        var renamed = created.Entries.ToArray();
        renamed[1] = renamed[1] with { Name = "苏晚晴改" };
        library.Update(created.RosterId, 1, "八年级1班", "八年级1班", renamed);

        workspace.RefreshRosterLinkState();

        Assert.True(workspace.CanUpgradeRoster);
        Assert.Contains("新", workspace.RosterUpgradeHint);
        // 批次仍然引用第 1 版：名单一个字段都没变。
        Assert.Equal("苏晚晴", batch.Students[1].Name);
        Assert.Equal(1, workspace.RosterLink!.Revision);
    }

    [Fact]
    public void UpgradeThroughWorkspace_KeepsPageMatchesAndClearsUndo()
    {
        var library = new InMemoryRosterLibraryStore();
        var created = library.Create(
            "八年级1班", "八年级1班", new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") }).Snapshot!;
        var batch = HomeworkBatch.Create("第一次作业");
        var workspace = new BatchWorkspaceViewModel(batch, library: library);
        workspace.ApplyLibraryRoster(created);

        var page = AddPage(batch);
        var kept = batch.Students[0];
        batch.Match(page.Id, kept.Id);

        var updatedEntries = created.Entries.ToArray();
        updatedEntries[0] = updatedEntries[0] with { Name = "陈屿改" };
        var updated = library.Update(created.RosterId, 1, "八年级1班", "八年级1班", updatedEntries).Snapshot!;

        var current = HomeworkRosterLibrary.ToCurrentSnapshot(
            workspace.RosterLink!, batch.Classes, batch.Students);
        var plan = RosterUpgradePlan.FromDiff(RosterDiff.Compute(current.Entries, updated.Entries));

        workspace.ApplyRosterUpgrade(updated, plan);

        Assert.Equal("陈屿改", batch.Students[0].Name);
        Assert.Equal(kept.Id, batch.Students[0].Id);
        Assert.Equal(kept.Id, page.StudentId);          // 延续的学生保留页匹配
        Assert.Equal(updated.Revision, workspace.RosterLink!.Revision);
        Assert.False(workspace.CanUndo);                // 不留假撤销步
        Assert.Contains("升级", workspace.StatusText);
    }

    [Fact]
    public void UpgradeWithoutLibraryLink_IsRefused()
    {
        var library = new InMemoryRosterLibraryStore();
        var batch = HomeworkBatch.Create("第一次作业");
        var (_, a, b) = Roster(batch);
        var workspace = new BatchWorkspaceViewModel(batch, library: library);
        var target = Snapshot(2, new[]
        {
            Entry("陈屿", "0007", "八年级1班"),
            Entry("苏晚晴", "0012", "八年级1班"),
        });
        var plan = RosterUpgradePlan.FromDiff(
            RosterDiff.Compute(HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students), target.Entries));

        workspace.ApplyRosterUpgrade(target, plan);

        Assert.Equal(new[] { a.Id, b.Id }, batch.Students.Select(student => student.Id));
        Assert.Contains("不是从名单库", workspace.StatusText);
    }

    [Fact]
    public void SaveToLibrary_LinksTheSnapshotThatWasJustStored()
    {
        var library = new InMemoryRosterLibraryStore();
        var batch = HomeworkBatch.Create("第一次作业");
        Roster(batch);
        var workspace = new BatchWorkspaceViewModel(batch, library: library);

        var stored = library.Create(
            "第一次作业",
            HomeworkRosterLibrary.DefaultClassName(batch.Classes),
            HomeworkRosterLibrary.ToEntries(batch.Classes, batch.Students),
            "从 辑册 存入").Snapshot!;

        workspace.LinkLibraryRoster(stored);

        Assert.Equal(stored.RosterId, workspace.RosterLink!.RosterId);
        Assert.Equal(1, workspace.RosterLink.Revision);
        Assert.Single(library.ReferencesOf(stored.RosterId));
        Assert.Contains("已存入名单库", workspace.StatusText);
    }

    [Fact]
    public void DeletedLibraryRoster_KeepsBatchRosterAndSaysSo()
    {
        var library = new InMemoryRosterLibraryStore();
        var created = library.Create(
            "八年级1班", "八年级1班", new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") }).Snapshot!;
        var batch = HomeworkBatch.Create("第一次作业");
        var workspace = new BatchWorkspaceViewModel(batch, library: library);
        workspace.ApplyLibraryRoster(created);

        library.Delete(created.RosterId);
        workspace.RefreshRosterLinkState();

        Assert.False(workspace.CanUpgradeRoster);
        Assert.Contains("已经没有这份名单", workspace.RosterUpgradeHint);
        Assert.Equal(2, batch.Students.Count);
    }

    [Fact]
    public void PasteImport_ClearsLibraryLinkAndReference()
    {
        var library = new InMemoryRosterLibraryStore();
        var created = library.Create(
            "八年级1班", "八年级1班", new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") }).Snapshot!;
        var batch = HomeworkBatch.Create("第一次作业");
        var workspace = new BatchWorkspaceViewModel(batch, library: library);
        workspace.ApplyLibraryRoster(created);

        var cls = new HomeworkClass(Guid.NewGuid(), "八年级2班");
        workspace.ApplyPaste(new RosterPasteResult(
            [cls],
            [new HomeworkStudent(Guid.NewGuid(), cls.Id, "0001", "许砚")],
            Array.Empty<string>()));

        Assert.False(workspace.HasRosterLink);
        Assert.Null(batch.RosterLink);
        Assert.Empty(library.ReferencesOf(created.RosterId));
    }

    [Fact]
    public void WorkspaceWithoutLibrary_NeverTouchesTheLibrary()
    {
        var batch = HomeworkBatch.Create("第一次作业");
        Roster(batch);
        var workspace = new BatchWorkspaceViewModel(batch);

        Assert.Null(workspace.Library);
        Assert.False(workspace.CanUpgradeRoster);
        Assert.False(workspace.HasRosterLink);
        Assert.Empty(workspace.RosterUpgradeHint);
    }
}
