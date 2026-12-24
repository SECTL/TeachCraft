using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SeatGrid.App;
using SeatGrid.Core.Export;
using SeatGrid.Core.Models;
using SeatGrid.Core.Roster;
using SeatGrid.Core.Seating;
using Xunit;

namespace TeachCraft.Tests;

public sealed class SeatGridConstraintsMemoryAndUiTests : IDisposable
{
    private readonly string _tempDir;

    public SeatGridConstraintsMemoryAndUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "teachcraft-seatgrid-mem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    private static List<Student> MakeClass(params (string Name, string Number)[] items) =>
        items.Select(x => new Student { Name = x.Name, Number = x.Number }).ToList();

    [Fact]
    public void ConstraintsViewModel_SupportsAvoidDeskmate_Filtering_Clear_AndZoneSummary()
    {
        var layout = new SeatChartLayout(Groups: 4, Rows: 6, Columns: 2);
        var s = MakeClass(("张三", "01"), ("李四", "02"), ("王五", "03"), ("赵六", "04"))
            .Select(m => new StudentViewModel(m)).ToList();
        var vm = new SeatConstraintsViewModel(s) { LayoutHint = layout };

        vm.TogglePin(s[0], new SeatPosition(0, 0, 0));
        vm.AddPairRule(s[0], s[1], mustBeDeskmates: false); // legacy bool overload -> Mutex
        vm.AddPairRule(s[1], s[2], PairRuleKind.Deskmate);
        vm.AddPairRule(s[2], s[3], PairRuleKind.AvoidDeskmate);
        vm.SetZone(s[3], new StudentZone(new[] { SeatRect.GroupBand(layout, 1) }, Array.Empty<SeatRect>()));

        Assert.Equal(1, vm.PinnedCount);
        Assert.Equal(1, vm.MutexCount);
        Assert.Equal(1, vm.DeskmateCount);
        Assert.Equal(1, vm.AvoidCount);
        Assert.Equal(1, vm.ZoneCount);
        Assert.Equal(5, vm.TotalRuleCount);
        Assert.Equal("当前：限 第2组", vm.GetZoneSummary(s[3].Id));

        // 切换同一对学生的规则类型应替换旧规则而不是重复叠加
        vm.AddPairRule(s[0], s[1], PairRuleKind.AvoidDeskmate);
        Assert.Equal(0, vm.MutexCount);
        Assert.Equal(2, vm.AvoidCount);
        Assert.Equal(5, vm.TotalRuleCount);

        vm.ActiveFilter = "avoid-deskmate";
        Assert.Equal(2, vm.FilteredRules.Count);
        Assert.All(vm.FilteredRules, r => Assert.Equal("avoid-deskmate", r.Kind));

        vm.ActiveFilter = "mutex";
        Assert.Empty(vm.FilteredRules);
        Assert.True(vm.ShowEmptyState);
        Assert.Contains("绝不相邻", vm.EmptyFilterText);

        vm.ClearRulesByKind("avoid-deskmate");
        Assert.Equal(0, vm.AvoidCount);
        Assert.Equal(3, vm.TotalRuleCount);

        vm.ClearAllRules();
        Assert.Equal(0, vm.TotalRuleCount);
        Assert.False(vm.HasRules);
    }

    [Fact]
    public void FileMemoryStore_RoundTripsAllConstraints_HandlesDuplicateNames_AndReorderedRoster()
    {
        var store = new FileSeatConstraintsMemoryStore(Path.Combine(_tempDir, "constraints-memory.json"));
        var layout = new SeatChartLayout(Groups: 4, Rows: 6, Columns: 2);
        var original = MakeClass(("张伟", "01"), ("张伟", "02"), ("李敏", "03"), ("王芳", "04"));

        var constraints = new ArrangeConstraints
        {
            Pins = new Dictionary<Guid, SeatPosition> { [original[0].Id] = new(0, 0, 1) },
            Mutex = new[] { StudentPair.Create(original[0].Id, original[1].Id) },
            Deskmates = new[] { StudentPair.Create(original[1].Id, original[2].Id) },
            AvoidDeskmates = new[] { StudentPair.Create(original[2].Id, original[3].Id) },
            Zones = new Dictionary<Guid, StudentZone>
            {
                [original[3].Id] = new(
                    new[] { SeatRect.RowBand(layout, 0, 1) },
                    new[] { SeatRect.RowBand(layout, 4, 5) }),
            },
            MentorEnabled = true,
            MentorSeat = MentorSeat.FrontRow,
        };

        store.Save(original, constraints, layout, "七年一班");
        Assert.True(store.HasRecord(original));

        // 打乱顺序 + 全新 Guid 仍能按学号+姓名准确恢复
        var reloaded = MakeClass(("王芳", "04"), ("张伟", "02"), ("李敏", "03"), ("张伟", "01"));
        var restored = store.Load(reloaded, layout);

        Assert.NotNull(restored);
        Assert.Equal(5, restored!.RestoredRuleCount);
        Assert.True(restored.Constraints.MentorEnabled);
        Assert.Equal(MentorSeat.FrontRow, restored.Constraints.MentorSeat);
        Assert.Equal(new SeatPosition(0, 0, 1), restored.Constraints.Pins[reloaded[3].Id]); // 张伟 01
        Assert.Contains(StudentPair.Create(reloaded[3].Id, reloaded[1].Id), restored.Constraints.Mutex); // 张伟 01 ↔ 张伟 02
        Assert.Contains(StudentPair.Create(reloaded[1].Id, reloaded[2].Id), restored.Constraints.Deskmates); // 张伟 02 = 李敏
        Assert.Contains(StudentPair.Create(reloaded[2].Id, reloaded[0].Id), restored.Constraints.AvoidDeskmates); // 李敏 ≠ 王芳
        Assert.Single(restored.Constraints.Zones[reloaded[0].Id].Allowed);
        Assert.Single(restored.Constraints.Zones[reloaded[0].Id].Denied);

        // 不同班级名单不命中
        var otherClass = MakeClass(("陈晨", "01"), ("林琳", "02"));
        Assert.Null(store.Load(otherClass, layout));

        // 保存空约束会清除记忆，避免已删规则复活
        store.Save(reloaded, ArrangeConstraints.Empty, layout, "七年一班");
        Assert.False(store.HasRecord(reloaded));
        Assert.Null(store.Load(reloaded, layout));
    }

    [Fact]
    public void SeatGridViewModel_RestoresMemoryOnLoadRoster_AndTracksMentorUndo()
    {
        var store = new FileSeatConstraintsMemoryStore(Path.Combine(_tempDir, "vm-memory.json"));
        var roster = MakeClass(("甲", "01"), ("乙", "02"), ("丙", "03"), ("丁", "04"));

        var vm1 = new SeatGridViewModel();
        vm1.AttachConstraintsMemory(store);
        vm1.LoadRoster(new RosterImportResult("", "测试班", roster, Array.Empty<string>()));

        vm1.Constraints.AddPairRule(vm1.AllStudents[0], vm1.AllStudents[1], PairRuleKind.AvoidDeskmate);
        vm1.RecordWindowChange("添加规则", () => { });
        vm1.SelectedStudent = vm1.AllStudents[2];
        vm1.SetSelectedStudentZoneRect(SeatRect.RowBand(vm1.CurrentLayoutPublic, 0, 1), null, "限 第1–2排");
        vm1.MentorEnabled = true;
        vm1.MentorSeatIndex = 1;

        Assert.True(vm1.CanUndo);
        vm1.Undo(); // 撤销组长座位
        Assert.Equal(0, vm1.MentorSeatIndex);
        vm1.Redo();
        Assert.Equal(1, vm1.MentorSeatIndex);
        Assert.True(vm1.Constraints.HasMemoryRecord);

        // 新开一个 ViewModel，重新导入同班新 Guid 名单，自动恢复约束与导师制
        var vm2 = new SeatGridViewModel();
        vm2.AttachConstraintsMemory(store);
        var freshRoster = MakeClass(("甲", "01"), ("乙", "02"), ("丙", "03"), ("丁", "04"));
        vm2.LoadRoster(new RosterImportResult("", "测试班", freshRoster, Array.Empty<string>()));

        Assert.True(vm2.MentorEnabled);
        Assert.Equal(1, vm2.MentorSeatIndex);
        Assert.Equal(1, vm2.Constraints.AvoidCount);
        Assert.Equal(1, vm2.Constraints.ZoneCount);
        Assert.Contains("已自动恢复上次排座约束", vm2.StatusText);

        // 清除记忆不动内存中的规则
        vm2.ClearConstraintsMemory();
        Assert.False(vm2.Constraints.HasMemoryRecord);
        Assert.Equal(2, vm2.Constraints.TotalRuleCount);
    }

    [Fact]
    public void SeatGridConfigIO_RoundTripsMentorSettings_AndAllConstraintKinds()
    {
        var path = Path.Combine(_tempDir, "seatgrid-config.xlsx");
        var students = MakeClass(("张伟", "01"), ("张伟", "02"), ("王五", "03"), ("赵六", "04"));
        var layout = new SeatChartLayout(Groups: 4, Rows: 6, Columns: 2);
        var settings = new SeatChartSettings
        {
            Title = "导出校验",
            Groups = 4,
            Rows = 6,
            Columns = 2,
            MentorEnabled = true,
            MentorSeat = MentorSeat.FrontRow,
        };
        var constraints = new ArrangeConstraints
        {
            Pins = new Dictionary<Guid, SeatPosition> { [students[0].Id] = new(0, 0, 0) },
            Mutex = new[] { StudentPair.Create(students[0].Id, students[1].Id) },
            Deskmates = new[] { StudentPair.Create(students[1].Id, students[2].Id) },
            AvoidDeskmates = new[] { StudentPair.Create(students[2].Id, students[3].Id) },
            Zones = new Dictionary<Guid, StudentZone>
            {
                [students[3].Id] = new(new[] { SeatRect.RowBand(layout, 0, 1) }, Array.Empty<SeatRect>()),
            },
            MentorEnabled = true,
            MentorSeat = MentorSeat.FrontRow,
        };

        SeatGridConfigIO.Export(path, settings, students, new Dictionary<SeatPosition, Student>(), constraints);

        using (var wb = new ClosedXML.Excel.XLWorkbook(path))
        {
            var cs = wb.Worksheet("座位约束");
            Assert.Equal("学号A", cs.Cell(1, 13).GetString());
            Assert.Equal("学号B", cs.Cell(1, 14).GetString());
            Assert.Equal("01", cs.Cell(2, 13).GetString());
        }

        var loaded = SeatGridConfigIO.Import(path);
        Assert.True(loaded.Settings.MentorEnabled);
        Assert.Equal(MentorSeat.FrontRow, loaded.Settings.MentorSeat);
        Assert.NotNull(loaded.Constraints);
        Assert.True(loaded.Constraints!.MentorEnabled);
        Assert.Equal(MentorSeat.FrontRow, loaded.Constraints.MentorSeat);
        Assert.Single(loaded.Constraints.Pins);
        Assert.Single(loaded.Constraints.Mutex);
        Assert.Single(loaded.Constraints.Deskmates);
        Assert.Single(loaded.Constraints.AvoidDeskmates);
        Assert.Single(loaded.Constraints.Zones);

        // 导入配置后也应自动写入本机记忆存储
        var store = new FileSeatConstraintsMemoryStore(Path.Combine(_tempDir, "after-import.json"));
        var vm = new SeatGridViewModel();
        vm.AttachConstraintsMemory(store);
        vm.ApplyConfig(loaded, "seatgrid-config.xlsx");
        Assert.True(vm.Constraints.HasMemoryRecord);
        Assert.True(store.HasRecord(loaded.Students));
    }
}
