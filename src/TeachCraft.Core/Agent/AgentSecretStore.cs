using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TeachCraft.Core.Agent;

/// <summary>
/// API Key 的加密保护器。保护方式的名字写进信封，换实现就解不开旧文件（fail closed）。
/// Windows 走 DPAPI（CurrentUser：同一用户同一台机器才解得开）；
/// 非 Windows 走 AES-GCM，32 字节密钥存 &lt;目录&gt;/secret.key——首次使用时随机生成，
/// 原子写入，仅属主可读写。载荷布局固定为 nonce(12) || tag(16) || ciphertext。
/// 解密方向任何失败一律返回 null：不抛异常、不回显密钥、绝不给半截明文。
/// </summary>
public static class AgentSecretProtector
{
    /// <summary>Windows DPAPI 在信封里的保护方式名。</summary>
    public const string WindowsProtectorName = "dpapi";

    /// <summary>非 Windows AES-GCM 在信封里的保护方式名。</summary>
    public const string AesGcmProtectorName = "aes-gcm";

    /// <summary>非 Windows 密钥文件名：&lt;目录&gt;/secret.key。</summary>
    public const string KeyFileName = "secret.key";

    private const int AesKeyBytes = 32;
    private const int AesNonceBytes = 12;
    private const int AesTagBytes = 16;

    /// <summary>当前平台应使用的保护方式名（写进信封，读回时按这个名字校验）。</summary>
    public static string CurrentName =>
        OperatingSystem.IsWindows() ? WindowsProtectorName : AesGcmProtectorName;

    public static (string Name, string Payload) Protect(string plaintext, string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintext);

        if (OperatingSystem.IsWindows())
        {
            return (WindowsProtectorName, Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plaintext), null, DataProtectionScope.CurrentUser)));
        }

        return (AesGcmProtectorName, ProtectWithAesGcm(plaintext, directory));
    }

    /// <summary>
    /// 解不出就返回 null：保护方式名不认识、信封被改、密钥文件缺失或长度不对、
    /// Base64 不合法、GCM 校验不过……宁可当作没配过，也不降级成明文。
    /// </summary>
    public static string? Unprotect(string? name, string? payload, string directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(payload)) return null;

            if (OperatingSystem.IsWindows())
            {
                if (!string.Equals(name, WindowsProtectorName, StringComparison.Ordinal)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(payload), null, DataProtectionScope.CurrentUser));
            }

            if (!string.Equals(name, AesGcmProtectorName, StringComparison.Ordinal)) return null;
            return UnprotectWithAesGcm(payload, directory);
        }
        catch (Exception)
        {
            // 任何失败都 fail closed，也绝不把密钥或密钥文件内容拼进任何消息里。
            return null;
        }
    }

    private static string ProtectWithAesGcm(string plaintext, string directory)
    {
        var key = EnsureAesKey(directory);
        var nonce = RandomNumberGenerator.GetBytes(AesNonceBytes);
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[AesTagBytes];

        using (var aes = new AesGcm(key, AesTagBytes))
        {
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);
        }

        // 载荷布局：nonce(12) || tag(16) || ciphertext。
        var blob = new byte[AesNonceBytes + AesTagBytes + ciphertext.Length];
        nonce.CopyTo(blob, 0);
        tag.CopyTo(blob, AesNonceBytes);
        ciphertext.CopyTo(blob, AesNonceBytes + AesTagBytes);
        return Convert.ToBase64String(blob);
    }

    private static string? UnprotectWithAesGcm(string payload, string directory)
    {
        var blob = Convert.FromBase64String(payload);
        if (blob.Length < AesNonceBytes + AesTagBytes) return null;

        var key = ReadAesKey(directory);
        if (key is null) return null;

        var nonce = blob.AsSpan(0, AesNonceBytes);
        var tag = blob.AsSpan(AesNonceBytes, AesTagBytes);
        var ciphertext = blob.AsSpan(AesNonceBytes + AesTagBytes);

        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, AesTagBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return Encoding.UTF8.GetString(plaintext);
    }

    /// <summary>读 32 字节密钥；文件缺失或长度不对返回 null（fail closed，不重造）。</summary>
    private static byte[]? ReadAesKey(string directory)
    {
        var keyPath = System.IO.Path.Combine(directory, KeyFileName);
        if (!File.Exists(keyPath)) return null;

        var key = File.ReadAllBytes(keyPath);
        return key.Length == AesKeyBytes ? key : null;
    }

    /// <summary>
    /// 拿到当前密钥：已有且长度正确就用它；文件在但长度不对说明旧密钥已解不开任何旧数据
    /// （fail closed），换一把新钥匙让后续落盘自愈；没有就随机生成一把并原子写入。
    /// </summary>
    private static byte[] EnsureAesKey(string directory)
    {
        var keyPath = System.IO.Path.Combine(directory, KeyFileName);
        if (File.Exists(keyPath))
        {
            var existing = File.ReadAllBytes(keyPath);
            if (existing.Length == AesKeyBytes) return existing;
        }

        var key = RandomNumberGenerator.GetBytes(AesKeyBytes);
        WriteKeyAtomically(keyPath, key);
        return key;
    }

    private static void WriteKeyAtomically(string keyPath, byte[] key)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(keyPath)!);

        var temporary = keyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, key);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(temporary, keyPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception) { /* 清理失败不影响结论：密钥已就位，或下次重生成。 */ }
        }
    }
}

/// <summary>密钥信封：版本 + 保护方式名 + 密文。解不开或版本不认识就当没有密钥。</summary>
internal sealed record AgentSecretEnvelope(int V, string? Protector, string? Payload);

internal static class AgentSecretEnvelopeJson
{
    private const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string Serialize(AgentSecretEnvelope envelope) => JsonSerializer.Serialize(envelope, Options);

    /// <summary>空内容、结构不认识或版本不对时返回 null，让上层按「无法识别」处理。</summary>
    public static AgentSecretEnvelope? Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var envelope = JsonSerializer.Deserialize<AgentSecretEnvelope>(json, Options);
        if (envelope is null || envelope.V != CurrentVersion) return null;

        return envelope;
    }
}

/// <summary>
/// 落在 %LOCALAPPDATA%\TeachCraft\Agent\api-key.secret：信封里只有版本号、保护方式名与密文。
/// 写盘走 .tmp + File.Move（进程中途被杀不会留下半截信封）；保存后必须读得回才算成功；
/// 读不出、解不开一律当没有密钥（fail closed），绝不在 LastError 或日志里回显密钥本身。
/// </summary>
public sealed class FileAgentSecretStore : IAgentSecretStore
{
    private const string SecretFileName = "api-key.secret";
    private const int CurrentVersion = 1;

    private bool _hasKey;

    public FileAgentSecretStore(string? directory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(directory)
            ? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "Agent")
            : System.IO.Path.GetFullPath(directory);
        _hasKey = Load() is not null;
    }

    public string RootDirectory { get; }

    public string Path => System.IO.Path.Combine(RootDirectory, SecretFileName);

    public bool HasKey => _hasKey && File.Exists(Path);

    public string? LastError { get; private set; }

    public bool Save(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            LastError = "密钥不能为空。";
            return false;
        }

        LastError = null;
        try
        {
            var (name, payload) = AgentSecretProtector.Protect(apiKey, RootDirectory);
            var json = AgentSecretEnvelopeJson.Serialize(new AgentSecretEnvelope(CurrentVersion, name, payload));
            AgentAtomicFile.WriteAllTextAtomic(Path, json, restrictPermissions: true);

            // 写完必须读得回：读不回的保存不算成功，宁可让老师重存一次，也不静默丢密钥。
            var roundTrip = Load();
            if (!string.Equals(roundTrip, apiKey, StringComparison.Ordinal))
            {
                try { File.Delete(Path); }
                catch (Exception) { /* 删除失败留给下次保存覆盖，不影响失败结论。 */ }
                _hasKey = false;
                LastError = "保存密钥失败：写入后无法读回。";
                return false;
            }

            _hasKey = true;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex switch
            {
                UnauthorizedAccessException => "没有权限写入 Agent 密钥文件夹。",
                IOException => "写入 Agent 密钥时出错，请确认磁盘空间充足、文件夹未被占用。",
                _ => "保存 Agent 密钥失败。",
            };
            _hasKey = File.Exists(Path);
            return false;
        }
    }

    public string? Load()
    {
        LastError = null;
        if (!File.Exists(Path))
        {
            _hasKey = false;
            return null;
        }

        try
        {
            var envelope = AgentSecretEnvelopeJson.Deserialize(File.ReadAllText(Path));
            if (envelope is null)
            {
                LastError = "Agent 密钥文件无法识别或版本不受支持，已当作未配置；请重新保存。";
                return null;
            }

            if (!string.Equals(envelope.Protector, AgentSecretProtector.CurrentName, StringComparison.Ordinal))
            {
                LastError = "Agent 密钥文件的保护方式与当前平台不符，已当作未配置；请重新保存。";
                return null;
            }

            var plaintext = AgentSecretProtector.Unprotect(envelope.Protector, envelope.Payload, RootDirectory);
            if (plaintext is null)
            {
                LastError = "已保存的密钥无法解密，已当作未配置；请重新保存。";
                return null;
            }

            return plaintext;
        }
        catch (Exception)
        {
            LastError = "Agent 密钥文件无法识别或版本不受支持，已当作未配置；请重新保存。";
            return null;
        }
    }

    public bool Clear()
    {
        try
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
            _hasKey = false;
            LastError = null;
            return true;
        }
        catch (Exception)
        {
            LastError = "清除 Agent 密钥失败，请确认文件未被占用。";
            return false;
        }
    }
}
