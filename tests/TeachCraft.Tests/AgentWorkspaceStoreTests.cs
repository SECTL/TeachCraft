using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 知微 Agent 工作台的持久化：会话、记忆与任务只落在本机。
/// 测试一律使用临时目录或内存替身，不碰真实的 %LOCALAPPDATA%。
/// </summary>
public sealed class AgentWorkspaceStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 9, 0, 0, TimeSpan.FromHours(8));

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "Agent", Guid.NewGuid().ToString("N"));

    public AgentWorkspaceStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static AgentWorkspace Sample()
    {
        var session = AgentSession.Create("整理成绩", now: Now) with
        {
            Turns = [new AgentTurn(AgentTurnRole.User, "记住 周三不排公开课", Now)],
        };
        var memory = AgentMemoryEntry.Create("周三不排公开课", ["安排"], pinned: true, now: Now);
        var task = AgentTaskItem.Create("打印座位表", Now);
        return new AgentWorkspace(
            AgentWorkspace.CurrentSchemaVersion,
            session.Id,
            [session],
            [memory],
            [task],
            Now,
            Array.Empty<AgentWorkflow>(),
            null,
            Array.Empty<AgentWorkflowRunRecord>());
    }

    [Fact]
    public void FileStore_RoundTripsSessionsMemoriesAndTasks()
    {
        var store = new FileAgentWorkspaceStore(_root);
        Assert.True(store.Save(Sample()));

        var loaded = store.Load();
        Assert.Null(loaded.Error);
        Assert.Single(loaded.Workspace.Sessions);
        Assert.Equal("整理成绩", loaded.Workspace.Sessions[0].Title);
        Assert.Single(loaded.Workspace.Memories);
        Assert.True(loaded.Workspace.Memories[0].Pinned);
        Assert.Equal(["安排"], loaded.Workspace.Memories[0].Tags);
        Assert.Single(loaded.Workspace.Tasks);
        Assert.Equal(1, loaded.Workspace.OpenTaskCount);
    }

    [Fact]
    public void FileStore_MissingFile_StartsEmptyWithoutError()
    {
        var store = new FileAgentWorkspaceStore(_root);

        var loaded = store.Load();

        Assert.Null(loaded.Error);
        Assert.Empty(loaded.Workspace.Sessions);
        Assert.Empty(loaded.Workspace.Memories);
    }

    [Fact]
    public void FileStore_CorruptFile_ReportsErrorAndKeepsABackupOnNextSave()
    {
        var path = Path.Combine(_root, "workspace.json");
        File.WriteAllText(path, "{ 这不是 JSON");

        var store = new FileAgentWorkspaceStore(_root);
        var loaded = store.Load();
        Assert.NotNull(loaded.Error);
        Assert.Empty(loaded.Workspace.Sessions);

        Assert.True(store.Save(Sample()));

        var backups = Directory.GetFiles(_root, "workspace.corrupt-*.json");
        Assert.Single(backups);
        Assert.Equal("{ 这不是 JSON", File.ReadAllText(backups[0]));
        Assert.Null(store.Load().Error);
    }

    [Fact]
    public void FileStore_UnreadableJson_IsRejectedInsteadOfHalfLoaded()
    {
        // 版本号比当前新：宁可当空工作区，也不带着未知结构继续跑。
        File.WriteAllText(
            Path.Combine(_root, "workspace.json"),
            """{ "SchemaVersion": 99, "ActiveSessionId": null, "Sessions": [], "Memories": [], "Tasks": [], "UpdatedAt": "2026-09-07T09:00:00+08:00" }""");

        var loaded = new FileAgentWorkspaceStore(_root).Load();

        Assert.NotNull(loaded.Error);
        Assert.Empty(loaded.Workspace.Sessions);
    }

    [Fact]
    public void InMemoryStore_CountsSavesAndCanFailOnce()
    {
        var store = new InMemoryAgentWorkspaceStore();

        Assert.True(store.Save(Sample()));
        Assert.Equal(1, store.SaveCount);

        store.FailNextSave("磁盘已满。");
        Assert.False(store.Save(Sample()));
        Assert.Equal("磁盘已满。", store.LastError);
        Assert.Equal(1, store.SaveCount);

        Assert.True(store.Save(Sample()));
        Assert.Equal(2, store.SaveCount);
    }
}
