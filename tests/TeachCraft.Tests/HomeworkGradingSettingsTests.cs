using System.Text;
using System.Text.Json;
using Homework.Core.Grading;
using TeachCraft.Core.Cloud;

namespace TeachCraft.Tests;

/// <summary>
/// 批改设置：默认全关、凭据不落明文、损坏即默认、保护失败即 fail closed。
/// 全程用临时目录与假保护器，绝不碰真实 LOCALAPPDATA 或 DPAPI。
/// </summary>
public sealed class HomeworkGradingSettingsTests : IDisposable
{
    private readonly string _directory;

    public HomeworkGradingSettingsTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "teachcraft-grading-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (Exception) { /* 临时目录清不掉不影响测试结论。 */ }
    }

    private string SettingsPath => Path.Combine(_directory, "grading-settings.json");

    [Fact]
    public void Default_HasSafeValues()
    {
        var settings = HomeworkGradingSettings.Default;

        Assert.False(settings.Enabled);
        Assert.Equal("", settings.BaseUrl);
        Assert.Equal("", settings.Model);
        Assert.Equal("", settings.ApiKey);
        Assert.Equal(4000, settings.MaxEdge);
        Assert.Equal(0.006, settings.RegionMargin);
        Assert.True(settings.ConfirmBeforeRun);
        Assert.False(settings.DoublePass);
        Assert.False(settings.CloudArchiveEnabled);
        Assert.Equal(14, settings.CloudArchiveRetentionDays);
        Assert.False(settings.MarksOnlyDefault);
        Assert.False(settings.AiMatchingEnabled);
    }

    [Fact]
    public void ToString_MasksApiKey()
    {
        const string key = "synthetic-api-key-9f3c7a21";
        var settings = new HomeworkGradingSettings(ApiKey: key, BaseUrl: "https://synthetic.invalid/v1");

        var text = settings.ToString();

        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        Assert.Contains("ApiKey=", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_IgnoresApiKey()
    {
        const string key = "synthetic-api-key-9f3c7a21";
        var settings = new HomeworkGradingSettings(ApiKey: key, Model: "synthetic-model");

        var json = JsonSerializer.Serialize(settings);

        Assert.DoesNotContain(key, json, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey", json, StringComparison.Ordinal);
        Assert.Contains("synthetic-model", json, StringComparison.Ordinal);
    }

    [Fact]
    public void FreshStore_LoadsDefault_WithoutError()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());

        var loaded = store.Load();

        Assert.Equal(HomeworkGradingSettings.Default, loaded);
        Assert.Null(store.LastError);
        Assert.Equal(SettingsPath, store.Path);
    }

    [Fact]
    public void CorruptJson_LoadsDefault_AndReportsError()
    {
        File.WriteAllText(SettingsPath, "{ broken");
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());

        var loaded = store.Load();

        Assert.Equal(HomeworkGradingSettings.Default, loaded);
        Assert.False(string.IsNullOrEmpty(store.LastError));
    }

    [Fact]
    public void TrySave_RoundTrips_AllFields()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());
        var original = new HomeworkGradingSettings(
            Enabled: true,
            BaseUrl: "https://synthetic.invalid/v1",
            Model: "synthetic-model",
            ApiKey: "synthetic-api-key-9f3c7a21",
            MaxEdge: 2400,
            RegionMargin: 0.012,
            ConfirmBeforeRun: false,
            DoublePass: true,
            CloudArchiveEnabled: true,
            CloudArchiveRetentionDays: 30,
            MarksOnlyDefault: true,
            AiMatchingEnabled: true);

        Assert.True(store.TrySave(original));
        var loaded = store.Load();

        Assert.Equal(original, loaded);
        Assert.True(loaded.AiMatchingEnabled);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void SavedFile_HasCiphertextEnvelope_AndNoPlaintextKey()
    {
        const string key = "synthetic-api-key-9f3c7a21";
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector("fake-protector"));

        Assert.True(store.TrySave(new HomeworkGradingSettings(Enabled: true, ApiKey: key)));

        var bytes = File.ReadAllBytes(SettingsPath);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        Assert.Contains("ApiKeyProtected", text, StringComparison.Ordinal);
        Assert.Contains("fake-protector", text, StringComparison.Ordinal);
        Assert.Contains("\"V\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ProtectThrows_TrySaveFalse_AndExistingFileUnchanged()
    {
        var sentinel = Encoding.UTF8.GetBytes("{\"V\":1,\"sentinel\":true}");
        File.WriteAllBytes(SettingsPath, sentinel);
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector(throwOnProtect: true));

        var saved = store.TrySave(new HomeworkGradingSettings(Enabled: true, ApiKey: "synthetic-api-key-9f3c7a21"));

        Assert.False(saved);
        Assert.Equal(sentinel, File.ReadAllBytes(SettingsPath));
        Assert.False(string.IsNullOrEmpty(store.LastError));
        Assert.DoesNotContain("synthetic-api-key", store.LastError!, StringComparison.Ordinal);
    }

    [Fact]
    public void ProtectThrows_WhenNoFile_DoesNotCreateFile()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector(throwOnProtect: true));

        var saved = store.TrySave(new HomeworkGradingSettings(Enabled: true, ApiKey: "synthetic-api-key-9f3c7a21"));

        Assert.False(saved);
        Assert.False(File.Exists(SettingsPath));
        Assert.False(string.IsNullOrEmpty(store.LastError));
    }

    [Fact]
    public void UnprotectThrows_LoadReturnsDefault_AndReportsError()
    {
        var writer = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());
        Assert.True(writer.TrySave(new HomeworkGradingSettings(Enabled: true, ApiKey: "synthetic-api-key-9f3c7a21")));

        var reader = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector(throwOnUnprotect: true));
        var loaded = reader.Load();

        Assert.Equal(HomeworkGradingSettings.Default, loaded);
        Assert.False(string.IsNullOrEmpty(reader.LastError));
    }

    [Fact]
    public void ProtectorNameMismatch_LoadsDefault_AndReportsError()
    {
        var writer = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector("writer-protector"));
        Assert.True(writer.TrySave(new HomeworkGradingSettings(Enabled: true, ApiKey: "synthetic-api-key-9f3c7a21")));

        var reader = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector("reader-protector"));
        var loaded = reader.Load();

        Assert.Equal(HomeworkGradingSettings.Default, loaded);
        Assert.False(string.IsNullOrEmpty(reader.LastError));
    }

    [Fact]
    public void NoopStore_ReturnsDefault_AndTrySaveTrue()
    {
        IHomeworkGradingSettingsStore store = new NoopHomeworkGradingSettingsStore();

        Assert.Equal(HomeworkGradingSettings.Default, store.Load());
        Assert.True(store.TrySave(new HomeworkGradingSettings(Enabled: true)));
        Assert.Null(store.LastError);
        Assert.Equal("", store.Path);
    }

    /// <summary>可逆的假保护器：只做 base64 包装，不复制任何 DPAPI 实现。</summary>
    private sealed class FakeProtector : ITokenProtector
    {
        private const string Prefix = "ENC:";
        private readonly string _name;
        private readonly bool _throwOnProtect;
        private readonly bool _throwOnUnprotect;

        public FakeProtector(string name = "fake", bool throwOnProtect = false, bool throwOnUnprotect = false)
        {
            _name = name;
            _throwOnProtect = throwOnProtect;
            _throwOnUnprotect = throwOnUnprotect;
        }

        public string Name => _name;
        public bool IsAvailable => true;

        public string Protect(string plaintext)
        {
            if (_throwOnProtect) throw new InvalidOperationException("保护失败");
            return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
        }

        public string Unprotect(string protectedText)
        {
            if (_throwOnUnprotect) throw new InvalidOperationException("解开失败");
            if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal)) throw new FormatException("信封格式不对");
            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[Prefix.Length..]));
        }
    }
}
