using FormLedger.Core.Models;
using FormLedger.Core.Persistence;

namespace TeachCraft.Tests;

/// <summary>
/// 制式的工作区落盘：原子写、损坏文件的处理、保存失败必须如实报告。
/// 全部使用合成班级与姓名，文件只落在临时目录。
/// </summary>
public sealed class FormWorkspaceStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "FormLedgerWorkspace", Guid.NewGuid().ToString("N"));

    public FormWorkspaceStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string P(string name) => Path.Combine(_root, name);

    private FileFormWorkspaceStore Store() => new(P("workspace"));

    private static FormWorkspace Sample() => new(
        FormWorkspace.CurrentSchemaVersion,
        "八年级1班",
        "/tmp/名单.xlsx",
        new[]
        {
            FormStudent.Create("01", "苏晚晴", "女", "第一组"),
            FormStudent.Create("02", "陈屿", "男", "第一组"),
        },
        "homework-log",
        new Dictionary<string, FormTemplateSettings>(StringComparer.Ordinal)
        {
            ["homework-log"] = new FormTemplateSettings
            {
                Title = "我的作业登记表",
                Columns = new[]
                {
                    new FormColumn("index", "序号", FormColumnKind.Index, 6, Removable: false),
                    new FormColumn("span", "日期", FormColumnKind.Date, 8),
                },
                SpanCount = 12,
                SpanStart = new DateOnly(2026, 9, 7),
                SpanStepDays = 2,
                SkipWeekends = true,
                RowCount = 0,
                RowLabels = Array.Empty<string>(),
                BlankRows = 3,
            },
            ["duty-roster"] = new FormTemplateSettings
            {
                Title = null,
                Columns = Array.Empty<FormColumn>(),
                SpanCount = 8,
                SpanStart = new DateOnly(2026, 9, 7),
                SpanStepDays = 1,
                SkipWeekends = false,
                RowCount = 6,
                RowLabels = new[] { "扫地", "拖地" },
                BlankRows = 0,
            },
        },
        DateTimeOffset.Now);

    // ----------------------------- 往返 -----------------------------

    [Fact]
    public void RoundTrip_PreservesRosterSelectionAndPerTemplateSettings()
    {
        var store = Store();

        Assert.True(store.Save(Sample()));
        Assert.Null(store.LastError);

        var loaded = store.Load();

        Assert.Null(loaded.Error);
        var workspace = loaded.Workspace;
        Assert.Equal(FormWorkspace.CurrentSchemaVersion, workspace.SchemaVersion);
        Assert.Equal("八年级1班", workspace.ClassName);
        Assert.Equal("/tmp/名单.xlsx", workspace.RosterSourcePath);
        Assert.Equal("homework-log", workspace.SelectedTemplateId);
        Assert.Equal(new[] { "苏晚晴", "陈屿" }, workspace.Students.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "01", "02" }, workspace.Students.Select(s => s.Number).ToArray());
        Assert.Equal(new[] { "女", "男" }, workspace.Students.Select(s => s.Gender).ToArray());
        Assert.Equal(new[] { "第一组", "第一组" }, workspace.Students.Select(s => s.Group).ToArray());

        var homework = workspace.Settings["homework-log"];
        Assert.Equal("我的作业登记表", homework.Title);
        Assert.Equal(12, homework.SpanCount);
        Assert.Equal(new DateOnly(2026, 9, 7), homework.SpanStart);
        Assert.Equal(2, homework.SpanStepDays);
        Assert.True(homework.SkipWeekends);
        Assert.Equal(3, homework.BlankRows);
        Assert.Equal(2, homework.Columns.Count);
        Assert.Equal(FormColumnKind.Date, homework.Columns[1].Kind);
        Assert.False(homework.Columns[0].Removable);

        var duty = workspace.Settings["duty-roster"];
        Assert.Null(duty.Title);
        Assert.Equal(new[] { "扫地", "拖地" }, duty.RowLabels.ToArray());
        Assert.Empty(duty.Columns);
    }

    [Fact]
    public void Save_ReplacesPreviousContentAndLeavesNoTempFiles()
    {
        var store = Store();
        Assert.True(store.Save(Sample()));

        var second = Sample() with { ClassName = "九年级2班", Students = Array.Empty<FormStudent>() };
        Assert.True(store.Save(second));

        Assert.Equal("九年级2班", store.Load().Workspace.ClassName);
        Assert.Empty(store.Load().Workspace.Students);
        Assert.Equal(new[] { "workspace.json" }, Directory.GetFiles(store.RootDirectory).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmptyWorkspaceWithoutError()
    {
        var loaded = Store().Load();

        Assert.Null(loaded.Error);
        Assert.Empty(loaded.Workspace.Students);
        Assert.Equal(string.Empty, loaded.Workspace.ClassName);
        Assert.Null(loaded.Workspace.SelectedTemplateId);
        Assert.Empty(loaded.Workspace.Settings);
    }

    [Fact]
    public void DefaultDirectory_IsUnderLocalAppDataTeachCraftFormLedger()
    {
        // 只核对路径，不读也不写开发者本机的工作区。
        var store = new FileFormWorkspaceStore();
        Assert.EndsWith(Path.Combine("TeachCraft", "FormLedger"), store.RootDirectory);
        Assert.Equal(Path.Combine(store.RootDirectory, "workspace.json"), store.FilePath);
    }

    [Fact]
    public void SerializedForm_UsesReadableEnumNames()
    {
        var json = FormWorkspaceJson.Serialize(Sample());

        Assert.Contains("RosterField", json, StringComparison.Ordinal);
        Assert.Contains("Date", json, StringComparison.Ordinal);
        Assert.Contains("2026-09-07", json, StringComparison.Ordinal);
    }

    // ----------------------------- 损坏与失败 -----------------------------

    [Fact]
    public void Load_CorruptFile_ReportsErrorAndKeepsTheOriginalUntilNextSave()
    {
        var store = Store();
        Directory.CreateDirectory(store.RootDirectory);
        File.WriteAllText(store.FilePath, "{ 这不是 JSON");

        var loaded = store.Load();

        Assert.NotNull(loaded.Error);
        Assert.Contains("备份", loaded.Error);
        Assert.Empty(loaded.Workspace.Students);
        Assert.Equal("{ 这不是 JSON", File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void Save_AfterCorruptLoad_BacksUpTheOriginalBeforeOverwriting()
    {
        var store = Store();
        Directory.CreateDirectory(store.RootDirectory);
        File.WriteAllText(store.FilePath, "{ 这不是 JSON");
        Assert.NotNull(store.Load().Error);

        Assert.True(store.Save(Sample()));

        var backup = Assert.Single(Directory.GetFiles(store.RootDirectory, "workspace.corrupt-*.json"));
        Assert.Equal("{ 这不是 JSON", File.ReadAllText(backup));

        var again = store.Load();
        Assert.Null(again.Error);
        Assert.Equal("八年级1班", again.Workspace.ClassName);

        // 之后正常保存不再产生备份。
        Assert.True(store.Save(Sample()));
        Assert.Single(Directory.GetFiles(store.RootDirectory, "workspace.corrupt-*.json"));
    }

    [Theory]
    [InlineData("{\"SchemaVersion\":99,\"ClassName\":\"x\",\"Students\":[],\"Settings\":{}}")]
    [InlineData("{\"SchemaVersion\":0,\"ClassName\":\"x\",\"Students\":[],\"Settings\":{}}")]
    [InlineData("{\"SchemaVersion\":1,\"ClassName\":\"x\",\"Students\":[{\"Id\":\"11111111-1111-1111-1111-111111111111\",\"Number\":\"01\",\"Name\":\"\",\"Gender\":\"\",\"Group\":\"\"}],\"Settings\":{}}")]
    [InlineData("{\"SchemaVersion\":1,\"ClassName\":\"x\",\"Students\":[],\"Settings\":{\"a\":{\"Columns\":[{\"Key\":\"k\",\"Header\":\"h\",\"Kind\":\"Weird\",\"Width\":5}]}}}")]
    [InlineData("{\"SchemaVersion\":1,\"ClassName\":\"x\",\"Students\":[],\"Settings\":{\"a\":{\"Columns\":[null]}}}")]
    [InlineData("   ")]
    public void Load_UnrecognizableContent_IsReportedNotGuessed(string json)
    {
        var store = Store();
        Directory.CreateDirectory(store.RootDirectory);
        File.WriteAllText(store.FilePath, json);

        var loaded = store.Load();

        Assert.NotNull(loaded.Error);
        Assert.Empty(loaded.Workspace.Students);
        Assert.Empty(loaded.Workspace.Settings);
    }

    [Fact]
    public void Load_MissingOptionalFields_IsAcceptedAsAnEmptyWorkspace()
    {
        // 缺字段不等于损坏：只写了版本与班级名的文件仍然可用。
        var store = Store();
        Directory.CreateDirectory(store.RootDirectory);
        File.WriteAllText(store.FilePath, "{\"SchemaVersion\":1,\"ClassName\":\"八年级1班\"}");

        var loaded = store.Load();

        Assert.Null(loaded.Error);
        Assert.Equal("八年级1班", loaded.Workspace.ClassName);
        Assert.Empty(loaded.Workspace.Students);
        Assert.Empty(loaded.Workspace.Settings);
    }

    [Fact]
    public void Save_WhenDirectoryCannotBeCreated_ReturnsFalseWithReason()
    {
        var blocker = P("blocker");
        File.WriteAllText(blocker, "x");
        var store = new FileFormWorkspaceStore(blocker);

        Assert.False(store.Save(Sample()));
        Assert.NotNull(store.LastError);
        Assert.Contains("写入工作区", store.LastError);
        Assert.Equal("x", File.ReadAllText(blocker));
    }

    // ----------------------------- 内存替身 -----------------------------

    [Fact]
    public void InMemoryStore_RoundTripsWithoutTouchingDisk()
    {
        var store = new InMemoryFormWorkspaceStore();

        Assert.Empty(store.Load().Workspace.Students);
        Assert.True(store.Save(Sample()));
        Assert.Equal(1, store.SaveCount);
        Assert.Equal("八年级1班", store.Load().Workspace.ClassName);
    }

    [Fact]
    public void InMemoryStore_FailNextSave_ReportsOnceAndKeepsLastGoodState()
    {
        var store = new InMemoryFormWorkspaceStore();
        Assert.True(store.Save(Sample()));

        store.FailNextSave("磁盘已满。");
        Assert.False(store.Save(Sample() with { ClassName = "九年级2班" }));
        Assert.Equal("磁盘已满。", store.LastError);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal("八年级1班", store.Load().Workspace.ClassName);

        Assert.True(store.Save(Sample() with { ClassName = "九年级2班" }));
        Assert.Null(store.LastError);
        Assert.Equal(2, store.SaveCount);
        Assert.Equal("九年级2班", store.Load().Workspace.ClassName);
    }
}
