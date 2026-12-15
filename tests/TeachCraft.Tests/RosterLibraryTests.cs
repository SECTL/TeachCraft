using ClosedXML.Excel;
using TeachCraft.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 本机名单库（TeachCraft.Roster）的契约测试：
/// 稳定 RosterId + 显式 Revision、学号前导零 / 重名 / 顺序原样保留、
/// 「学号优先、唯一姓名辅助、拿不准就新增 + 移除」的身份判定，
/// 以及「失败 / 冲突 / 损坏一律不覆盖」的落盘纪律。
/// </summary>
public sealed class RosterLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "teachcraft-roster-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 测试临时目录删不掉不影响结论。
        }
    }

    private FileRosterLibraryStore NewStore() => new(_root);

    private static RosterEntry Entry(string name, string number = "", string gender = "", string group = "") =>
        new(name, number, gender, null, null, null, string.Empty, group);

    private static IReadOnlyList<RosterEntry> FortyStudents()
    {
        var list = new List<RosterEntry>();
        for (var index = 1; index <= 40; index++)
        {
            list.Add(Entry($"示例学生{index:00}", index.ToString("D4"), index % 2 == 0 ? "女" : "男"));
        }

        return list;
    }

    [Fact]
    public void Create_AssignsStableRosterIdAndFirstRevision()
    {
        var store = NewStore();
        var result = store.Create("八年级1班", "八年级1班", FortyStudents(), "从 归位 存入");

        Assert.True(result.Ok);
        Assert.NotNull(result.Snapshot);
        Assert.Equal(1, result.Snapshot!.Revision);
        Assert.False(string.IsNullOrWhiteSpace(result.Snapshot.RosterId));
        Assert.Equal(40, result.Snapshot.EntryCount);

        // 身份是 RosterId，不是班级名：同名再建一份是另一份名单。
        var twin = store.Create("八年级1班", "八年级1班", FortyStudents());
        Assert.True(twin.Ok);
        Assert.NotEqual(result.Snapshot.RosterId, twin.Snapshot!.RosterId);
    }

    [Fact]
    public void Update_AppendsNewRevision_AndLeavesOldRevisionUntouched()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;

        var renamed = created.Entries.ToArray();
        renamed[0] = renamed[0] with { Name = "苏晚晴" };

        var updated = store.Update(created.RosterId, created.Revision, "八年级1班", "八年级1班", renamed, "改了一个名字");

        Assert.True(updated.Ok);
        Assert.Equal(2, updated.Snapshot!.Revision);
        Assert.Equal(created.RosterId, updated.Snapshot.RosterId);

        // 旧版本原样可读：引用第 1 版的工程不会跟着变。
        var old = store.Get(created.RosterId, 1);
        Assert.True(old.Ok);
        Assert.Equal("示例学生01", old.Snapshot!.Entries[0].Name);

        var latest = store.Get(created.RosterId);
        Assert.True(latest.Ok);
        Assert.Equal("苏晚晴", latest.Snapshot!.Entries[0].Name);
    }

    [Fact]
    public void Update_WithStaleExpectedRevision_IsConflictAndWritesNothing()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;
        store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);

        var before = Directory.GetFiles(Path.Combine(_root, created.RosterId)).Length;
        var stale = store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);

        Assert.False(stale.Ok);
        Assert.Equal(RosterSaveErrorKind.Conflict, stale.Kind);
        Assert.Equal(before, Directory.GetFiles(Path.Combine(_root, created.RosterId)).Length);
        Assert.Equal(2, store.Get(created.RosterId).Snapshot!.Revision);
    }

    [Fact]
    public void Update_WhenNextRevisionFileAlreadyExists_RefusesToOverwriteIt()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;

        var intruder = Path.Combine(_root, created.RosterId, "rev-0002.json");
        File.WriteAllText(intruder, "别人写的内容");

        var result = store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);

        Assert.False(result.Ok);
        Assert.Equal(RosterSaveErrorKind.Conflict, result.Kind);
        Assert.Equal("别人写的内容", File.ReadAllText(intruder));
        Assert.Equal(1, store.Get(created.RosterId).Snapshot!.Revision);
    }

    [Fact]
    public void Update_OnDamagedRoster_KeepsTheOriginalFile()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;

        var meta = Path.Combine(_root, created.RosterId, "meta.json");
        File.WriteAllText(meta, "{ 这不是 JSON");

        var result = store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);

        Assert.False(result.Ok);
        Assert.Equal(RosterSaveErrorKind.Damaged, result.Kind);
        Assert.Equal("{ 这不是 JSON", File.ReadAllText(meta));
    }

    [Fact]
    public void Update_WhenCurrentRevisionFileIsDamaged_RefusesAndWritesNothing()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;

        var revision = Path.Combine(_root, created.RosterId, "rev-0001.json");
        var meta = Path.Combine(_root, created.RosterId, "meta.json");
        File.WriteAllText(revision, "{ 坏掉的版本文件");
        var metaBefore = File.ReadAllText(meta);

        // 读：当前版本读不出来，整份名单按损坏报告。
        var load = store.Load();
        Assert.Empty(load.Rosters);
        Assert.Single(load.Damaged);

        // 写：拒绝在坏文件之上再叠一版，两个文件都原样保留。
        var result = store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);

        Assert.False(result.Ok);
        Assert.Equal(RosterSaveErrorKind.Damaged, result.Kind);
        Assert.Equal("{ 坏掉的版本文件", File.ReadAllText(revision));
        Assert.Equal(metaBefore, File.ReadAllText(meta));
        Assert.False(File.Exists(Path.Combine(_root, created.RosterId, "rev-0002.json")));
    }

    [Fact]
    public void Load_ReportsDamagedFile_AndNeverRewritesIt()
    {
        var store = NewStore();
        var good = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;
        var bad = store.Create("八年级2班", "八年级2班", FortyStudents()).Snapshot!;

        var meta = Path.Combine(_root, bad.RosterId, "meta.json");
        File.WriteAllText(meta, "坏掉的文件");

        var load = store.Load();

        Assert.Null(load.Error);
        Assert.Single(load.Rosters);
        Assert.Equal(good.RosterId, load.Rosters[0].RosterId);
        Assert.Single(load.Damaged);
        Assert.Equal("坏掉的文件", File.ReadAllText(meta));
        Assert.False(store.Get(bad.RosterId).Ok);
    }

    [Fact]
    public void Load_IsReadOnly()
    {
        var store = NewStore();
        store.Create("八年级1班", "八年级1班", FortyStudents());

        var before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        store.Load();
        store.Load();

        var after = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(before, after);
    }

    [Fact]
    public void Create_WithInvalidEntries_WritesNothing()
    {
        var store = NewStore();
        var result = store.Create("八年级1班", "八年级1班", new[] { Entry("   ") });

        Assert.False(result.Ok);
        Assert.Equal(RosterSaveErrorKind.Invalid, result.Kind);
        Assert.False(Directory.Exists(_root) && Directory.GetDirectories(_root).Length > 0);
    }

    [Fact]
    public void Delete_MovesToTrash_AndKeepsOtherRosters()
    {
        var store = NewStore();
        var keep = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;
        var drop = store.Create("八年级2班", "八年级2班", FortyStudents()).Snapshot!;

        var deleted = store.Delete(drop.RosterId);

        Assert.True(deleted.Ok);
        Assert.NotNull(deleted.TrashPath);
        Assert.True(Directory.Exists(deleted.TrashPath!));
        Assert.False(store.Get(drop.RosterId).Ok);
        Assert.True(store.Get(keep.RosterId).Ok);
    }

    [Fact]
    public void Entries_KeepLeadingZerosDuplicateNamesAndOrder()
    {
        var store = NewStore();
        var entries = new[]
        {
            Entry("陈屿", "0007"),
            Entry("苏晚晴", "0012"),
            Entry("陈屿", "0031"),
            Entry("陆明川", "0100"),
        };

        var created = store.Create("八年级1班", "八年级1班", entries).Snapshot!;
        var loaded = store.Get(created.RosterId).Snapshot!;

        Assert.Equal(new[] { "0007", "0012", "0031", "0100" }, loaded.Entries.Select(entry => entry.Number).ToArray());
        Assert.Equal(new[] { "陈屿", "苏晚晴", "陈屿", "陆明川" }, loaded.Entries.Select(entry => entry.Name).ToArray());
    }

    [Fact]
    public void Diff_MatchesByStudentNumber_EvenWhenNameChanged()
    {
        var oldEntries = new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") };
        var newEntries = new[] { Entry("陈屿", "0007"), Entry("苏晚晴改", "0012") };

        var diff = RosterDiff.Compute(oldEntries, newEntries);

        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Empty(diff.Suspected);
        Assert.Equal(2, diff.Matched.Count);

        var changed = diff.Matched.Single(change => change.OldIndex == 1);
        Assert.Equal(1, changed.NewIndex);
        Assert.Contains(changed.FieldChanges, text => text.Contains("姓名"));
    }

    [Fact]
    public void Diff_SameUniqueNameWithoutNumbers_IsSuspectedNotMerged()
    {
        var oldEntries = new[] { Entry("陈屿"), Entry("苏晚晴") };
        var newEntries = new[] { Entry("陈屿"), Entry("苏晚晴") };

        var diff = RosterDiff.Compute(oldEntries, newEntries);

        Assert.Empty(diff.Matched);
        Assert.Equal(2, diff.Suspected.Count);
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
    }

    [Fact]
    public void Diff_SameNameWithDifferentNumber_IsSuspectedNotMerged()
    {
        var oldEntries = new[] { Entry("陈屿", "0007") };
        var newEntries = new[] { Entry("陈屿", "0008") };

        var diff = RosterDiff.Compute(oldEntries, newEntries);

        Assert.Empty(diff.Matched);
        Assert.Single(diff.Suspected);
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
    }

    [Fact]
    public void Diff_DuplicateNamesWithoutNumbers_BecomeAddedAndRemoved()
    {
        var oldEntries = new[] { Entry("陈屿"), Entry("陈屿") };
        var newEntries = new[] { Entry("陈屿"), Entry("陈屿") };

        var diff = RosterDiff.Compute(oldEntries, newEntries);

        Assert.Empty(diff.Matched);
        Assert.Empty(diff.Suspected);
        Assert.Equal(2, diff.Added.Count);
        Assert.Equal(2, diff.Removed.Count);
    }

    [Fact]
    public void Diff_DuplicatedStudentNumber_IsSuspectedNotMatched()
    {
        var oldEntries = new[] { Entry("陈屿", "0007") };
        var newEntries = new[] { Entry("陈屿", "0007"), Entry("另一个陈屿", "0007") };

        var diff = RosterDiff.Compute(oldEntries, newEntries);

        Assert.Empty(diff.Matched);
        Assert.Single(diff.Suspected);
        Assert.Single(diff.Added);
        Assert.Empty(diff.Removed);
    }

    [Fact]
    public void Diff_IdenticalRosters_IsIdentical()
    {
        var entries = FortyStudents();
        var diff = RosterDiff.Compute(entries, entries.ToArray());

        Assert.True(diff.IsIdentical);
        Assert.False(diff.HasChanges);
    }

    [Fact]
    public void Diff_PureReorder_IsAChangeAndNotIdentical()
    {
        var oldEntries = new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") };
        var newEntries = new[] { Entry("苏晚晴", "0012"), Entry("陈屿", "0007") };

        var diff = RosterDiff.Compute(oldEntries, newEntries);

        // 纯重排也是一次改动：确认页必须如实说出来，不能报「完全一致」。
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Empty(diff.Suspected);
        Assert.Equal(2, diff.Matched.Count);
        Assert.True(diff.HasChanges);
        Assert.False(diff.IsIdentical);
    }

    [Fact]
    public void UpgradePlan_UnconfirmedSuspect_BecomesRemovedAndAdded()
    {
        var oldEntries = new[] { Entry("陈屿", "0007") };
        var newEntries = new[] { Entry("陈屿", "0008") };
        var diff = RosterDiff.Compute(oldEntries, newEntries);

        var plan = RosterUpgradePlan.FromDiff(diff);

        Assert.Empty(plan.Pairs);
        Assert.Equal(new[] { 0 }, plan.RemovedOldIndexes);
        Assert.Equal(new[] { 0 }, plan.AddedNewIndexes);
    }

    [Fact]
    public void UpgradePlan_ConfirmedSuspect_BecomesPair()
    {
        var oldEntries = new[] { Entry("陈屿", "0007") };
        var newEntries = new[] { Entry("陈屿", "0008") };
        var diff = RosterDiff.Compute(oldEntries, newEntries);

        var plan = RosterUpgradePlan.FromDiff(diff, new[] { new RosterUpgradePair(0, 0) });

        Assert.Single(plan.Pairs);
        Assert.Equal(0, plan.Pairs[0].OldIndex);
        Assert.Equal(0, plan.Pairs[0].NewIndex);
        Assert.Empty(plan.RemovedOldIndexes);
        Assert.Empty(plan.AddedNewIndexes);
    }

    [Fact]
    public void UpgradePlan_MatchedPairsSurviveAddedAndRemoved()
    {
        var oldEntries = new[] { Entry("陈屿", "0007"), Entry("苏晚晴", "0012") };
        var newEntries = new[] { Entry("陈屿", "0007"), Entry("新同学", "0013") };

        var plan = RosterUpgradePlan.FromDiff(RosterDiff.Compute(oldEntries, newEntries));

        Assert.Single(plan.Pairs);
        Assert.Equal(0, plan.Pairs[0].OldIndex);
        Assert.Equal(0, plan.Pairs[0].NewIndex);
        Assert.Equal(new[] { 1 }, plan.RemovedOldIndexes);
        Assert.Equal(new[] { 1 }, plan.AddedNewIndexes);
    }

    [Fact]
    public void SourceReader_Text_KeepsLeadingZerosAndDuplicateNames()
    {
        var result = RosterSourceReader.ReadText("学号\t姓名\t性别\n0007\t陈屿\t男\n0012\t苏晚晴\t女\n0007\t陈屿\t男", "八年级1班");

        Assert.Equal(3, result.Entries.Count);
        Assert.Equal(new[] { "0007", "0012", "0007" }, result.Entries.Select(entry => entry.Number).ToArray());
        Assert.Equal("八年级1班", result.SuggestedClassName);
        Assert.Contains(result.Warnings, text => text.Contains("重名"));
    }

    [Fact]
    public void SourceReader_Text_WithoutHeader_ReadsNumberThenName()
    {
        var result = RosterSourceReader.ReadText("0007 陈屿\n0012 苏晚晴 女");

        Assert.Equal(2, result.Entries.Count);
        Assert.Equal("0007", result.Entries[0].Number);
        Assert.Equal("陈屿", result.Entries[0].Name);
        Assert.Equal("女", result.Entries[1].Gender);
    }

    [Fact]
    public void SourceReader_Csv_KeepsLeadingZerosAndOrder()
    {
        var path = Path.Combine(_root, "名单.csv");
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, "学号,姓名,性别,小组\n0007,陈屿,男,第一组\n0012,苏晚晴,女,第二组\n0031,陈屿,男,第一组\n");

        var result = RosterSourceReader.ReadFile(path);

        Assert.Equal(3, result.Entries.Count);
        Assert.Equal(new[] { "0007", "0012", "0031" }, result.Entries.Select(entry => entry.Number).ToArray());
        Assert.Equal("第一组", result.Entries[0].OriginalGroup);
        Assert.Equal("名单", result.SuggestedClassName);
    }

    [Fact]
    public void SourceReader_Xlsx_KeepsLeadingZerosFromNumberFormat()
    {
        var path = Path.Combine(_root, "名单.xlsx");
        Directory.CreateDirectory(_root);

        using (var workbook = new XLWorkbook())
        {
            var sheet = workbook.AddWorksheet("八年级1班");
            sheet.Cell(1, 1).Value = "学号";
            sheet.Cell(1, 2).Value = "姓名";
            sheet.Cell(1, 3).Value = "班级";

            sheet.Cell(2, 1).Value = 7;
            sheet.Cell(2, 1).Style.NumberFormat.Format = "0000";
            sheet.Cell(2, 2).Value = "陈屿";
            sheet.Cell(2, 3).Value = "八年级1班";

            sheet.Cell(3, 1).Value = "0012";
            sheet.Cell(3, 2).Value = "苏晚晴";
            sheet.Cell(3, 3).Value = "八年级1班";

            workbook.SaveAs(path);
        }

        var result = RosterSourceReader.ReadFile(path);

        Assert.Equal(new[] { "0007", "0012" }, result.Entries.Select(entry => entry.Number).ToArray());
        Assert.Equal("八年级1班", result.SuggestedClassName);
    }

    [Fact]
    public void SourceReader_UnknownExtension_IsRejectedWithChineseMessage()
    {
        var path = Path.Combine(_root, "名单.txt");
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, "陈屿");

        var error = Assert.Throws<RosterException>(() => RosterSourceReader.ReadFile(path));
        Assert.Contains("只支持", error.Message);
    }

    [Fact]
    public void InMemoryStore_MirrorsFileSemantics()
    {
        var store = new InMemoryRosterLibraryStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;

        Assert.True(store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries).Ok);

        var stale = store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);
        Assert.False(stale.Ok);
        Assert.Equal(RosterSaveErrorKind.Conflict, stale.Kind);
        Assert.Equal(2, store.Get(created.RosterId).Snapshot!.Revision);
        Assert.True(store.HasNewerRevision(created.ToLink()));
    }

    [Fact]
    public void HasNewerRevision_IsFalseForDeletedRoster()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;
        var link = created.ToLink();

        Assert.False(store.HasNewerRevision(link));

        store.Update(created.RosterId, 1, "八年级1班", "八年级1班", created.Entries);
        Assert.True(store.HasNewerRevision(link));

        store.Delete(created.RosterId);
        Assert.False(store.HasNewerRevision(link));
    }

    [Fact]
    public void References_AreReportedPerAppAndCleared()
    {
        var store = NewStore();
        var created = store.Create("八年级1班", "八年级1班", FortyStudents()).Snapshot!;

        store.ReportReference(created.ToLink(), "seatgrid");
        store.ReportReference(created.ToLink(), "formledger");

        Assert.Equal(2, store.ReferencesOf(created.RosterId).Count);

        store.ClearReference("seatgrid", created.RosterId);
        Assert.Single(store.ReferencesOf(created.RosterId));
    }
}
