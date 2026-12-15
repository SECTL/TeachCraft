using System.Text.Json;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 知微 Agent 模型连接设置的持久化：只存连接信息，绝不存密钥。
/// 测试一律使用临时目录，不碰真实的 %LOCALAPPDATA%。
/// </summary>
public sealed class AgentModelSettingsStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft.Tests", "AgentModelSettings", Guid.NewGuid().ToString("N"));

    public AgentModelSettingsStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string FilePath => Path.Combine(_root, "model-settings.json");

    // 地址带结尾斜杠、模型带尾随空格：落盘应当原样保存、原样读回，不做静默改写。
    private static AgentModelSettings Sample() => new(
        Enabled: true,
        BaseUrl: "https://api.example.com/v1/",
        Model: "demo-model ",
        SendContext: true,
        TimeoutSeconds: 90);

    [Fact]
    public void FileStore_RoundTripsAllFields()
    {
        var store = new FileAgentModelSettingsStore(_root);
        var settings = Sample();

        Assert.True(store.Save(settings));

        var json = File.ReadAllText(FilePath);
        Assert.Contains("\"V\": 1", json, StringComparison.Ordinal);

        var loaded = store.Load();
        Assert.Null(loaded.Error);
        Assert.Equal(settings, loaded.Settings);
        Assert.True(loaded.Settings.Enabled);
        Assert.Equal("https://api.example.com/v1/", loaded.Settings.BaseUrl);
        Assert.Equal("demo-model ", loaded.Settings.Model);
        Assert.True(loaded.Settings.SendContext);
        Assert.Equal(90, loaded.Settings.TimeoutSeconds);
    }

    [Fact]
    public void FileStore_MissingFile_ReturnsDefaultsWithoutError()
    {
        var store = new FileAgentModelSettingsStore(_root);

        var loaded = store.Load();

        Assert.Null(loaded.Error);
        Assert.Equal(AgentModelSettings.Default, loaded.Settings);
        Assert.False(loaded.Settings.Enabled);
        Assert.Equal(AgentModelSettings.DefaultTimeoutSeconds, loaded.Settings.TimeoutSeconds);
    }

    [Fact]
    public void FileStore_HandWrittenLowercaseJson_IsAcceptedCaseInsensitively()
    {
        File.WriteAllText(
            FilePath,
            """{ "v": 1, "enabled": true, "baseurl": "https://a.example/v1", "model": "m", "sendcontext": false, "timeoutseconds": 300 }""");

        var loaded = new FileAgentModelSettingsStore(_root).Load();

        Assert.Null(loaded.Error);
        Assert.True(loaded.Settings.Enabled);
        Assert.Equal("https://a.example/v1", loaded.Settings.BaseUrl);
        Assert.Equal("m", loaded.Settings.Model);
        Assert.False(loaded.Settings.SendContext);
        Assert.Equal(300, loaded.Settings.TimeoutSeconds);
    }

    [Fact]
    public void FileStore_CorruptFile_ReportsErrorAndBacksUpOnNextSave()
    {
        File.WriteAllText(FilePath, "{ 这不是 JSON");

        var store = new FileAgentModelSettingsStore(_root);
        var loaded = store.Load();
        Assert.NotNull(loaded.Error);
        Assert.Equal(AgentModelSettings.Default, loaded.Settings);

        // 损坏现场在保存之前必须原样保留，绝不能被一次保存悄悄盖掉。
        Assert.Equal("{ 这不是 JSON", File.ReadAllText(FilePath));

        Assert.True(store.Save(Sample()));

        var backups = Directory.GetFiles(_root, "model-settings.corrupt-*.json");
        Assert.Single(backups);
        Assert.Equal("{ 这不是 JSON", File.ReadAllText(backups[0]));
        Assert.Contains("\"V\": 1", File.ReadAllText(FilePath), StringComparison.Ordinal);

        var reloaded = store.Load();
        Assert.Null(reloaded.Error);
        Assert.Equal(Sample(), reloaded.Settings);
    }

    [Fact]
    public void FileStore_FutureVersion_ReturnsDefaultsWithError()
    {
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new
        {
            V = 2,
            Enabled = true,
            BaseUrl = "https://x.example/v1",
            Model = "m",
            SendContext = false,
            TimeoutSeconds = 60,
        }));

        var loaded = new FileAgentModelSettingsStore(_root).Load();

        Assert.NotNull(loaded.Error);
        Assert.Equal(AgentModelSettings.Default, loaded.Settings);
    }

    [Fact]
    public void FileStore_MissingVersion_ReturnsDefaultsWithError()
    {
        // 老格式或手改过的文件少了 V：宁可当默认设置，也不带着未知结构继续跑。
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new
        {
            Enabled = true,
            BaseUrl = "https://x.example/v1",
            Model = "m",
            SendContext = false,
            TimeoutSeconds = 60,
        }));

        var loaded = new FileAgentModelSettingsStore(_root).Load();

        Assert.NotNull(loaded.Error);
        Assert.Equal(AgentModelSettings.Default, loaded.Settings);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(301)]
    public void FileStore_TimeoutOutOfRange_ReturnsDefaultsWithError(int timeoutSeconds)
    {
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new
        {
            V = 1,
            Enabled = true,
            BaseUrl = "https://x.example/v1",
            Model = "m",
            SendContext = true,
            TimeoutSeconds = timeoutSeconds,
        }));

        var loaded = new FileAgentModelSettingsStore(_root).Load();

        Assert.NotNull(loaded.Error);
        Assert.Equal(AgentModelSettings.Default, loaded.Settings);
    }

    [Fact]
    public void FileStore_BoundaryTimeoutsAndEmptyConfig_AreAccepted()
    {
        foreach (var seconds in new[] { AgentModelSettings.MinTimeoutSeconds, AgentModelSettings.MaxTimeoutSeconds })
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new
            {
                V = 1,
                Enabled = false,
                BaseUrl = "",
                Model = "",
                SendContext = false,
                TimeoutSeconds = seconds,
            }));

            var loaded = new FileAgentModelSettingsStore(_root).Load();

            Assert.Null(loaded.Error);
            Assert.False(loaded.Settings.Enabled);
            Assert.False(loaded.Settings.IsConfigured);
            Assert.Equal(seconds, loaded.Settings.TimeoutSeconds);
        }
    }

    [Fact]
    public void FileStore_WrittenJson_ContainsExactlySixFieldsAndNeverAKey()
    {
        var store = new FileAgentModelSettingsStore(_root);

        Assert.True(store.Save(Sample()));

        var json = File.ReadAllText(FilePath);
        using var document = JsonDocument.Parse(json);
        var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToArray();

        Assert.Equal(
            new[] { "V", "Enabled", "BaseUrl", "Model", "SendContext", "TimeoutSeconds" },
            names);
        Assert.DoesNotContain("key", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("api_key", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_DirectoryPathIsActuallyAFile_ReportsFixedChineseError()
    {
        // 便携写法：把「目录」指向一个真实文件，CreateDirectory 必然抛 IOException，
        // 不依赖只读目录这种 Windows / Linux 行为不一致的机制。
        var blocker = Path.Combine(_root, "blocked");
        File.WriteAllText(blocker, "占位");

        var store = new FileAgentModelSettingsStore(blocker);

        Assert.False(store.Save(Sample()));
        Assert.Equal("写入模型连接设置时出错，请确认磁盘空间充足、文件夹未被占用。", store.LastError);
    }
}
