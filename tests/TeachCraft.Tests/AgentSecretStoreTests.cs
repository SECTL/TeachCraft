using System.Text.Json.Nodes;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// Agent API Key 落盘测试：加密信封、fail-closed、原子写、错误提示不回显密钥。
/// 全程用临时目录与合成密钥，绝不碰开发者真实的 %LOCALAPPDATA%，也不写任何真实凭据。
/// </summary>
public sealed class AgentSecretStoreTests : IDisposable
{
    private const string SampleKey = "sk-synthetic-示例-9f3c7a21";
    private const string SampleKeyReplaced = "sk-synthetic-示例-替换后的第二把-1b2d4e5f";
    private const string SecretFileName = "api-key.secret";
    private const string AesKeyFileName = "secret.key";

    private readonly string _directory;

    public AgentSecretStoreTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "teachcraft-agent-secret-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (Exception) { /* 临时目录清不掉不影响测试结论。 */ }
    }

    private string SecretPath => Path.Combine(_directory, SecretFileName);

    private string AesKeyPath => Path.Combine(_directory, AesKeyFileName);

    private static string PlatformProtectorName => OperatingSystem.IsWindows() ? "dpapi" : "aes-gcm";

    private FileAgentSecretStore NewStore() => new(_directory);

    // --------------------- 往返与信封 ---------------------

    [Fact]
    public void Save_Then_Load_RoundTripsSameKey()
    {
        var store = NewStore();

        Assert.True(store.Save(SampleKey));

        Assert.Equal(SampleKey, store.Load());
        Assert.True(store.HasKey);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void SavedFile_DoesNotContainAnyPartOfPlaintextKey()
    {
        var store = NewStore();
        Assert.True(store.Save(SampleKey));

        var text = File.ReadAllText(SecretPath);

        Assert.DoesNotContain(SampleKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-synthetic", text, StringComparison.Ordinal);
        Assert.DoesNotContain("9f3c7a21", text, StringComparison.Ordinal);
        // 信封结构还在：版本号与保护方式名是明文，密文才进 Payload。
        Assert.Contains("\"V\"", text, StringComparison.Ordinal);
        Assert.Contains(PlatformProtectorName, text, StringComparison.Ordinal);
    }

    [Fact]
    public void SavedEnvelope_UsesPlatformProtectorName()
    {
        var store = NewStore();
        Assert.True(store.Save(SampleKey));

        var node = JsonNode.Parse(File.ReadAllText(SecretPath))!;

        Assert.Equal(PlatformProtectorName, node["Protector"]!.GetValue<string>());
    }

    [Fact]
    public void SaveTwice_LeavesNoTempFile_AndLatestKeyWins()
    {
        var store = NewStore();

        Assert.True(store.Save(SampleKey));
        Assert.True(store.Save(SampleKeyReplaced));

        Assert.True(File.Exists(SecretPath));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        Assert.Equal(SampleKeyReplaced, store.Load());
    }

    // --------------------- fail closed：读不出就当没有密钥 ---------------------

    [Fact]
    public void TamperedPayload_LoadReturnsNull()
    {
        var store = NewStore();
        Assert.True(store.Save(SampleKey));

        TamperOneByteOfPayload();

        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
    }

    [Fact]
    public void EnvelopeWithWrongVersion_LoadReturnsNull()
    {
        WriteEnvelope(v: 2, protector: PlatformProtectorName, payload: "AAAA");
        var store = NewStore();

        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
    }

    [Fact]
    public void EnvelopeWithUnknownProtectorName_LoadReturnsNull()
    {
        WriteEnvelope(v: 1, protector: "made-up-protector", payload: "AAAA");
        var store = NewStore();

        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
    }

    [Fact]
    public void CorruptJson_LoadReturnsNull()
    {
        File.WriteAllText(SecretPath, "{ this is not json");
        var store = NewStore();

        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
    }

    [Fact]
    public void Load_MissingFile_ReturnsNullWithoutError()
    {
        var store = NewStore();

        Assert.Null(store.Load());
        Assert.Null(store.LastError);
        Assert.False(store.HasKey);
    }

    [Fact]
    public void Protector_UnprotectNeverThrows_OnGarbageInput()
    {
        var store = NewStore();
        Assert.True(store.Save(SampleKey));
        var payload = ReadPayloadFromSecretFile();

        // 错名字、坏载荷：一律 null，绝不抛。
        Assert.Null(AgentSecretProtector.Unprotect("made-up-protector", payload, _directory));
        Assert.Null(AgentSecretProtector.Unprotect(PlatformProtectorName, "not-base64!!!", _directory));

        if (!OperatingSystem.IsWindows())
        {
            // 只有非 Windows 才读密钥文件：目录不存在 → 密钥缺失 → null。
            Assert.Null(AgentSecretProtector.Unprotect(
                PlatformProtectorName, payload, Path.Combine(_directory, "no-such-dir")));
        }
    }

    // --------------------- 保存校验与清除 ---------------------

    [Fact]
    public void Save_EmptyOrWhitespace_FailsWithoutCreatingFile()
    {
        var store = NewStore();

        Assert.False(store.Save(""));
        Assert.Equal("密钥不能为空。", store.LastError);
        Assert.False(File.Exists(SecretPath));
        Assert.False(store.HasKey);

        Assert.False(store.Save("   "));
        Assert.NotNull(store.LastError);
        Assert.False(File.Exists(SecretPath));
        Assert.False(store.HasKey);
    }

    [Fact]
    public void Clear_RemovesFile_AndMissingFileIsStillSuccess()
    {
        var store = NewStore();
        Assert.True(store.Save(SampleKey));
        Assert.True(File.Exists(SecretPath));
        Assert.True(store.HasKey);

        Assert.True(store.Clear());
        Assert.False(File.Exists(SecretPath));
        Assert.False(store.HasKey);

        // 文件已不存在：再清一次也算成功。
        Assert.True(store.Clear());
        Assert.Null(store.LastError);
    }

    // --------------------- 错误提示绝不回显密钥 ---------------------

    [Fact]
    public void LastError_NeverContainsTheKey()
    {
        var store = NewStore();

        // 空密钥
        Assert.False(store.Save("  "));
        Assert.False(string.IsNullOrEmpty(store.LastError));
        Assert.DoesNotContain(SampleKey, store.LastError!, StringComparison.Ordinal);

        // 正常保存后把信封改坏 → Load 失败
        Assert.True(store.Save(SampleKey));
        TamperOneByteOfPayload();
        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
        Assert.DoesNotContain(SampleKey, store.LastError!, StringComparison.Ordinal);

        // 整个文件写成坏 JSON
        File.WriteAllText(SecretPath, "{ broken");
        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
        Assert.DoesNotContain(SampleKey, store.LastError!, StringComparison.Ordinal);

        // 信封里是不认识的保护方式
        WriteEnvelope(v: 1, protector: "made-up-protector", payload: "AAAA");
        Assert.Null(store.Load());
        Assert.False(string.IsNullOrEmpty(store.LastError));
        Assert.DoesNotContain(SampleKey, store.LastError!, StringComparison.Ordinal);
    }

    // --------------------- 非 Windows：密钥文件仅属主可读写 ---------------------

    [Fact]
    public void AesKeyFile_OwnerOnlyPermissions_NonWindows()
    {
        if (OperatingSystem.IsWindows()) return; // UnixFileMode 只在非 Windows 有意义，跳过。

        var store = NewStore();
        Assert.True(store.Save(SampleKey));

        Assert.True(File.Exists(AesKeyPath));
        AssertOwnerOnly(File.GetUnixFileMode(AesKeyPath));
        AssertOwnerOnly(File.GetUnixFileMode(SecretPath));
    }

    // --------------------- 辅助 ---------------------

    private static void AssertOwnerOnly(UnixFileMode mode)
    {
        Assert.True(mode.HasFlag(UnixFileMode.UserRead));
        Assert.True(mode.HasFlag(UnixFileMode.UserWrite));
        Assert.False(mode.HasFlag(UnixFileMode.GroupRead));
        Assert.False(mode.HasFlag(UnixFileMode.GroupWrite));
        Assert.False(mode.HasFlag(UnixFileMode.OtherRead));
        Assert.False(mode.HasFlag(UnixFileMode.OtherWrite));
    }

    private string ReadPayloadFromSecretFile()
    {
        var node = JsonNode.Parse(File.ReadAllText(SecretPath))!;
        return node["Payload"]!.GetValue<string>();
    }

    private void TamperOneByteOfPayload()
    {
        var node = JsonNode.Parse(File.ReadAllText(SecretPath))!;
        var bytes = Convert.FromBase64String(ReadPayloadFromSecretFile());
        bytes[^1] ^= 0x01;
        node["Payload"] = Convert.ToBase64String(bytes);
        File.WriteAllText(SecretPath, node.ToJsonString());
    }

    private void WriteEnvelope(int v, string protector, string payload)
    {
        File.WriteAllText(SecretPath, $$"""
            {
              "V": {{v}},
              "Protector": "{{protector}}",
              "Payload": "{{payload}}"
            }
            """);
    }

    [Fact]
    public void FileSecretStore_HasKeyBecomesFalse_WhenSecretFileDeletedExternally()
    {
        var store = NewStore();
        Assert.True(store.Save(SampleKey));
        Assert.True(store.HasKey);

        File.Delete(SecretPath);

        Assert.False(store.HasKey);
        Assert.Null(store.Load());
        Assert.False(store.HasKey);
    }
}
