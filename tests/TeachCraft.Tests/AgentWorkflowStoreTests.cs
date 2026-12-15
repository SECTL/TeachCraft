using System.Text.Json;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 工作区从 Schema v1 无损升级到 v2：会话、记忆与任务一个字段都不改，
/// 流程 / 撤销单元 / 运行记录补成空；流程结构损坏时整份文件按「无法识别」处理并留备份。
/// </summary>
public sealed class AgentWorkflowStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(8));

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "Agent", Guid.NewGuid().ToString("N"));

    public AgentWorkflowStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string FilePath => Path.Combine(_root, "workspace.json");

    /// <summary>一份手写的 v1 文件：没有 Workflows / Undo / Runs 这三样。</summary>
    private const string V1Json = """
        {
          "SchemaVersion": 1,
          "ActiveSessionId": "11111111-1111-1111-1111-111111111111",
          "Sessions": [
            {
              "Id": "11111111-1111-1111-1111-111111111111",
              "Title": "整理成绩",
              "CreatedAt": "2026-09-07T09:00:00+08:00",
              "UpdatedAt": "2026-09-07T09:30:00+08:00",
              "Turns": [
                { "Role": "User", "Text": "记住 周三不排公开课", "At": "2026-09-07T09:10:00+08:00" },
                { "Role": "Assistant", "Text": "已记住", "At": "2026-09-07T09:10:00+08:00" }
              ],
              "MemorySnapshotIds": [ "22222222-2222-2222-2222-222222222222" ]
            }
          ],
          "Memories": [
            {
              "Id": "22222222-2222-2222-2222-222222222222",
              "Content": "周三不排公开课",
              "Tags": [ "安排" ],
              "Pinned": true,
              "CreatedAt": "2026-09-07T09:00:00+08:00",
              "UpdatedAt": "2026-09-07T09:05:00+08:00"
            }
          ],
          "Tasks": [
            {
              "Id": "33333333-3333-3333-3333-333333333333",
              "Title": "打印座位表",
              "Done": false,
              "CreatedAt": "2026-09-07T09:00:00+08:00",
              "CompletedAt": null
            }
          ],
          "UpdatedAt": "2026-09-07T09:30:00+08:00"
        }
        """;

    private static AgentWorkflow SampleWorkflow() => AgentWorkflow.Create(
        "备课收尾",
        [
            AgentWorkflowStep.Create(AgentWorkflowStepKind.Remember, "期末归档要求", ["归档"]),
            AgentWorkflowStep.Create(AgentWorkflowStepKind.TaskAdd, "打印座位表"),
            AgentWorkflowStep.Create(AgentWorkflowStepKind.OpenApp, "归位"),
            AgentWorkflowStep.Create(AgentWorkflowStepKind.TaskDone, "座位表"),
        ],
        "期末归档的一条指令",
        Now);

    [Fact]
    public void FileStore_ReadsV1WorkspaceLosslesslyAndUpgradesToV2()
    {
        File.WriteAllText(FilePath, V1Json);

        var loaded = new FileAgentWorkspaceStore(_root).Load();

        Assert.Null(loaded.Error);
        Assert.Equal(1, loaded.MigratedFromSchema);

        var workspace = loaded.Workspace;
        Assert.Equal(2, workspace.SchemaVersion);
        Assert.Equal(AgentWorkspace.CurrentSchemaVersion, workspace.SchemaVersion);

        var session = Assert.Single(workspace.Sessions);
        Assert.Equal("整理成绩", session.Title);
        Assert.Equal(2, session.Turns.Count);
        Assert.Equal(AgentTurnRole.User, session.Turns[0].Role);
        Assert.Equal("记住 周三不排公开课", session.Turns[0].Text);
        Assert.Equal(new DateTimeOffset(2026, 9, 7, 9, 10, 0, TimeSpan.FromHours(8)), session.Turns[0].At);
        Assert.Equal([Guid.Parse("22222222-2222-2222-2222-222222222222")], session.MemorySnapshotIds);
        Assert.Equal(session.Id, workspace.ActiveSessionId);

        var memory = Assert.Single(workspace.Memories);
        Assert.Equal("周三不排公开课", memory.Content);
        Assert.Equal(["安排"], memory.Tags);
        Assert.True(memory.Pinned);
        Assert.Equal(new DateTimeOffset(2026, 9, 7, 9, 5, 0, TimeSpan.FromHours(8)), memory.UpdatedAt);

        var task = Assert.Single(workspace.Tasks);
        Assert.Equal("打印座位表", task.Title);
        Assert.False(task.Done);

        Assert.Empty(workspace.Workflows);
        Assert.Null(workspace.Undo);
        Assert.Empty(workspace.Runs);
    }

    [Fact]
    public void FileStore_V1WorkspaceSurvivesASaveAndReload()
    {
        File.WriteAllText(FilePath, V1Json);
        var store = new FileAgentWorkspaceStore(_root);
        var first = store.Load().Workspace;

        Assert.True(store.Save(first));
        var second = store.Load();

        Assert.Null(second.Error);
        Assert.Null(second.MigratedFromSchema);
        Assert.Equal(2, second.Workspace.SchemaVersion);
        // 整份工作区逐字段一致：会话、记忆、任务（含时间与标签）一个都没丢。
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second.Workspace));
        Assert.Equal(2, JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement.GetProperty("SchemaVersion").GetInt32());
    }

    [Fact]
    public void FileStore_RoundTripsWorkflowsUndoUnitAndRunRecords()
    {
        var workflow = SampleWorkflow();
        var memory = AgentMemoryEntry.Create("期末归档要求", ["归档"], now: Now);
        var task = AgentTaskItem.Create("打印座位表", Now);
        var undo = new AgentWorkflowUndoUnit(
            Guid.NewGuid(), workflow.Id, workflow.Name, Now, [memory], [], [task], [], [memory.Id]);
        var run = new AgentWorkflowRunRecord(
            undo.RunId, workflow.Id, workflow.Name, Now, true, false, ["已写入记忆：期末归档要求"], null);

        var workspace = AgentWorkspace.Empty with
        {
            UpdatedAt = Now,
            Workflows = [workflow],
            Undo = undo,
            Runs = [run],
        };

        var store = new FileAgentWorkspaceStore(_root);
        Assert.True(store.Save(workspace));
        var loaded = store.Load();

        Assert.Null(loaded.Error);
        Assert.Null(loaded.MigratedFromSchema);
        Assert.Equal(JsonSerializer.Serialize(workspace), JsonSerializer.Serialize(loaded.Workspace));
        Assert.Equal(workflow.Id, loaded.Workspace.Workflows[0].Id);
        Assert.Equal("期末归档的一条指令", loaded.Workspace.Workflows[0].Description);
        Assert.Equal(undo.RunId, loaded.Workspace.Undo!.RunId);
        Assert.Equal(["归档"], loaded.Workspace.Undo.AddedMemories[0].Tags);
        Assert.Equal(run.Id, loaded.Workspace.Runs[0].Id);
        Assert.Equal(["已写入记忆：期末归档要求"], loaded.Workspace.Runs[0].Lines);
        Assert.Equal(AgentWorkflowStepKind.OpenApp, loaded.Workspace.Workflows[0].Steps[^1].Kind);
    }

    [Fact]
    public void FileStore_KeepsOnlyTheMostRecentRunRecords()
    {
        var workflow = SampleWorkflow();
        var runs = Enumerable.Range(0, AgentWorkspace.MaxRunRecords + 5)
            .Select(index => new AgentWorkflowRunRecord(
                Guid.NewGuid(), workflow.Id, workflow.Name, Now.AddMinutes(index), true, false, [$"第 {index} 次"], null))
            .ToArray();

        var store = new FileAgentWorkspaceStore(_root);
        Assert.True(store.Save(AgentWorkspace.Empty with { UpdatedAt = Now, Workflows = [workflow], Runs = runs }));
        var loaded = store.Load().Workspace;

        Assert.Equal(AgentWorkspace.MaxRunRecords, loaded.Runs.Count);
        Assert.Equal("第 0 次", loaded.Runs[0].Lines[0]);
    }

    [Theory]
    [InlineData("""{"Id":"44444444-4444-4444-4444-444444444444","Name":"坏流程","Description":"","Steps":[{"Id":"55555555-5555-5555-5555-555555555555","Kind":"DeleteEverything","Argument":"x","Tags":[],"Enabled":true}],"CreatedAt":"2026-09-07T09:00:00+08:00","UpdatedAt":"2026-09-07T09:00:00+08:00"}""")]
    [InlineData("""{"Id":"00000000-0000-0000-0000-000000000000","Name":"坏流程","Description":"","Steps":[],"CreatedAt":"2026-09-07T09:00:00+08:00","UpdatedAt":"2026-09-07T09:00:00+08:00"}""")]
    [InlineData("""{"Id":"44444444-4444-4444-4444-444444444444","Name":"   ","Description":"","Steps":[],"CreatedAt":"2026-09-07T09:00:00+08:00","UpdatedAt":"2026-09-07T09:00:00+08:00"}""")]
    [InlineData("""{"Id":"44444444-4444-4444-4444-444444444444","Name":"坏流程","Description":"","Steps":[{"Id":"00000000-0000-0000-0000-000000000000","Kind":"Remember","Argument":"x","Tags":[],"Enabled":true}],"CreatedAt":"2026-09-07T09:00:00+08:00","UpdatedAt":"2026-09-07T09:00:00+08:00"}""")]
    public void FileStore_BrokenWorkflowStructure_IsRejectedInsteadOfHalfLoaded(string workflowJson)
    {
        File.WriteAllText(
            FilePath,
            $$"""
            {
              "SchemaVersion": 2,
              "ActiveSessionId": null,
              "Sessions": [],
              "Memories": [],
              "Tasks": [],
              "UpdatedAt": "2026-09-07T09:00:00+08:00",
              "Workflows": [ {{workflowJson}} ],
              "Undo": null,
              "Runs": []
            }
            """);

        var store = new FileAgentWorkspaceStore(_root);
        var loaded = store.Load();

        Assert.NotNull(loaded.Error);
        Assert.Empty(loaded.Workspace.Workflows);

        Assert.True(store.Save(AgentWorkspace.Empty with { UpdatedAt = Now }));
        Assert.Single(Directory.GetFiles(_root, "workspace.corrupt-*.json"));
    }

    [Fact]
    public void FileStore_DuplicateWorkflowIds_AreRejected()
    {
        var workflow = SampleWorkflow();
        File.WriteAllText(
            FilePath,
            JsonSerializer.Serialize(AgentWorkspace.Empty with
            {
                UpdatedAt = Now,
                Workflows = [workflow, workflow with { Name = "同名同 Id" }],
            }));

        var loaded = new FileAgentWorkspaceStore(_root).Load();

        Assert.NotNull(loaded.Error);
        Assert.Empty(loaded.Workspace.Workflows);
    }

    [Fact]
    public void FileStore_SaveFailure_LeavesNoTemporaryFileBehind()
    {
        // 让目标路径变成一个文件夹：写入临时文件能成功，最后一步 File.Move 一定失败。
        Directory.CreateDirectory(FilePath);

        var store = new FileAgentWorkspaceStore(_root);
        var saved = store.Save(AgentWorkspace.Empty with { UpdatedAt = Now });

        Assert.False(saved);
        Assert.NotNull(store.LastError);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void InMemoryStore_UpgradesAV1WorkspaceOnLoad()
    {
        var v1 = new AgentWorkspace(
            1,
            null,
            Array.Empty<AgentSession>(),
            [AgentMemoryEntry.Create("旧的记忆", now: Now)],
            Array.Empty<AgentTaskItem>(),
            Now,
            Array.Empty<AgentWorkflow>(),
            null,
            Array.Empty<AgentWorkflowRunRecord>());

        var loaded = new InMemoryAgentWorkspaceStore(v1).Load();

        Assert.Equal(1, loaded.MigratedFromSchema);
        Assert.Equal(2, loaded.Workspace.SchemaVersion);
        Assert.Equal("旧的记忆", Assert.Single(loaded.Workspace.Memories).Content);
    }
}
