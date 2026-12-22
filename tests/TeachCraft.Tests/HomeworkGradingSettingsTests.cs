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

    // --------------------- 批改并发设置（todo 38） ---------------------

    [Fact]
    public void Default_BatchFields_QuestionUnit_SizeOne_ParallelismOne()
    {
        var settings = HomeworkGradingSettings.Default;

        Assert.Equal(GradingBatchUnit.Question, settings.BatchUnit);
        Assert.Equal(1, settings.BatchSize);
        Assert.Equal(1, settings.MaxParallelism);
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(-5, 999, 1, 200)]
    [InlineData(999, 999, 50, 200)]
    [InlineData(7, 8, 7, 8)]
    [InlineData(50, 200, 50, 200)]
    public void Normalized_ClampsBatchSizeAndMaxParallelism(
        int batchSize, int maxParallelism, int expectedSize, int expectedParallelism)
    {
        var normalized = new HomeworkGradingSettings(
            BatchSize: batchSize, MaxParallelism: maxParallelism).Normalized();

        Assert.Equal(expectedSize, normalized.BatchSize);
        Assert.Equal(expectedParallelism, normalized.MaxParallelism);
    }

    [Fact]
    public void TrySave_RoundTrips_BatchFields()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());
        var original = new HomeworkGradingSettings(
            Enabled: true,
            Model: "synthetic-model",
            BatchUnit: GradingBatchUnit.Page,
            BatchSize: 7,
            MaxParallelism: 8);

        Assert.True(store.TrySave(original));
        var loaded = store.Load();

        Assert.Equal(original, loaded);
        Assert.Equal(GradingBatchUnit.Page, loaded.BatchUnit);
        Assert.Equal(7, loaded.BatchSize);
        Assert.Equal(8, loaded.MaxParallelism);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void Load_ClampsOutOfRangeBatchFields_BackToSafeRange()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());
        Assert.True(store.TrySave(new HomeworkGradingSettings(BatchSize: 999, MaxParallelism: 0)));

        var loaded = store.Load();

        Assert.Equal(50, loaded.BatchSize);
        Assert.Equal(1, loaded.MaxParallelism);
    }

    [Fact]
    public void Load_OldEnvelopeWithoutBatchFields_FallsBackToBatchDefaults()
    {
        var protector = new FakeProtector();
        var envelope = JsonSerializer.Serialize(new
        {
            V = 1,
            Protector = protector.Name,
            ApiKeyProtected = protector.Protect("synthetic-api-key-9f3c7a21"),
            Enabled = true,
            BaseUrl = "https://synthetic.invalid/v1",
            Model = "synthetic-model",
            MaxEdge = 2400,
            RegionMargin = 0.006,
            ConfirmBeforeRun = true,
            DoublePass = false,
            CloudArchiveEnabled = false,
            CloudArchiveRetentionDays = 14,
            MarksOnlyDefault = false,
            AiMatchingEnabled = true,
        });
        File.WriteAllText(SettingsPath, envelope);
        var store = new FileHomeworkGradingSettingsStore(_directory, protector);

        var loaded = store.Load();

        Assert.True(loaded.Enabled);
        Assert.True(loaded.AiMatchingEnabled);
        Assert.Equal(GradingBatchUnit.Question, loaded.BatchUnit);
        Assert.Equal(1, loaded.BatchSize);
        Assert.Equal(1, loaded.MaxParallelism);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void ToString_ListsBatchFields()
    {
        var settings = new HomeworkGradingSettings(
            BatchUnit: GradingBatchUnit.Paper, BatchSize: 7, MaxParallelism: 8);

        var text = settings.ToString();

        Assert.Contains("BatchUnit=Paper", text, StringComparison.Ordinal);
        Assert.Contains("BatchSize=7", text, StringComparison.Ordinal);
        Assert.Contains("MaxParallelism=8", text, StringComparison.Ordinal);
    }

    // --------------------- effort 设置（todo 42） ---------------------

    [Fact]
    public void Effort_DefaultIsEmpty()
    {
        Assert.Equal("", HomeworkGradingSettings.Default.Effort);
        Assert.Equal("", new HomeworkGradingSettings().Effort);
    }

    [Fact]
    public void Effort_EnvelopeRoundTrip_PreservesValue()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());
        var original = new HomeworkGradingSettings(Enabled: true, Effort: "high");

        Assert.True(store.TrySave(original));
        var loaded = store.Load();

        Assert.Equal("high", loaded.Effort);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void Effort_OldEnvelopeWithoutEffort_FallsBackToEmpty()
    {
        var protector = new FakeProtector();
        var envelope = JsonSerializer.Serialize(new
        {
            V = 1,
            Protector = protector.Name,
            ApiKeyProtected = protector.Protect("synthetic-api-key-9f3c7a21"),
            Enabled = true,
            BaseUrl = "https://synthetic.invalid/v1",
            Model = "synthetic-model",
        });
        File.WriteAllText(SettingsPath, envelope);
        var store = new FileHomeworkGradingSettingsStore(_directory, protector);

        var loaded = store.Load();

        Assert.True(loaded.Enabled);
        Assert.Equal("", loaded.Effort);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void Effort_SettingsToString_ListsEffort()
    {
        var text = new HomeworkGradingSettings(Effort: "medium").ToString();

        Assert.Contains("Effort=medium", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-10, 180)]
    [InlineData(0, 180)]
    [InlineData(5, 15)]
    [InlineData(180, 180)]
    [InlineData(360, 360)]
    [InlineData(9999, 600)]
    public void TimeoutSeconds_Normalized_ClampsToSafeRange(int raw, int expected)
    {
        var normalized = new HomeworkGradingSettings(TimeoutSeconds: raw).Normalized();

        Assert.Equal(expected, normalized.TimeoutSeconds);
    }

    [Fact]
    public void TimeoutSeconds_RoundTripAndLegacyFallback_Work()
    {
        var store = new FileHomeworkGradingSettingsStore(_directory, new FakeProtector());
        Assert.Equal(HomeworkGradingSettings.DefaultTimeoutSeconds, HomeworkGradingSettings.Default.TimeoutSeconds);

        Assert.True(store.TrySave(new HomeworkGradingSettings(Enabled: true, TimeoutSeconds: 300)));
        var loaded = store.Load();
        Assert.Equal(300, loaded.TimeoutSeconds);
        Assert.Contains("TimeoutSeconds=300", loaded.ToString(), StringComparison.Ordinal);

        // 旧版信封缺少 TimeoutSeconds 字段时安全回落默认 180 秒。
        var protector = new FakeProtector();
        var legacyEnvelope = JsonSerializer.Serialize(new
        {
            V = 1,
            Protector = protector.Name,
            ApiKeyProtected = protector.Protect("synthetic-api-key-9f3c7a21"),
            Enabled = true,
            BaseUrl = "https://synthetic.invalid/v1",
            Model = "synthetic-model",
        });
        File.WriteAllText(SettingsPath, legacyEnvelope);
        var legacyLoaded = new FileHomeworkGradingSettingsStore(_directory, protector).Load();
        Assert.Equal(180, legacyLoaded.TimeoutSeconds);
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
