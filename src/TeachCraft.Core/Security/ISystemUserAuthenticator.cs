namespace TeachCraft.Core.Security;

/// <summary>当前系统可用的原生登录验证能力。</summary>
public enum SystemAuthAvailability
{
    /// <summary>Windows Hello（面部 / 指纹 / PIN）已就绪。</summary>
    WindowsHelloReady,

    /// <summary>未检测到或未配置 Windows Hello，但可回退到 Windows 账户凭据验证。</summary>
    WindowsCredentialFallbackOnly,

    /// <summary>组策略禁用了部分验证方式，将在验证时尝试系统登录凭据。</summary>
    DisabledByPolicy,

    /// <summary>非 Windows 平台。</summary>
    UnsupportedPlatform,
}

public enum SystemAuthOutcomeKind
{
    Verified,
    Cancelled,
    Failed,
    Unavailable,
}

public sealed record SystemAuthResult(
    SystemAuthOutcomeKind Kind,
    string Message,
    string? MethodLabel = null)
{
    public bool IsVerified => Kind == SystemAuthOutcomeKind.Verified;

    public static SystemAuthResult Verified(string message, string? methodLabel = null) =>
        new(SystemAuthOutcomeKind.Verified, message, methodLabel);

    public static SystemAuthResult Cancelled(string message) =>
        new(SystemAuthOutcomeKind.Cancelled, message);

    public static SystemAuthResult Failed(string message) =>
        new(SystemAuthOutcomeKind.Failed, message);

    public static SystemAuthResult Unavailable(string message) =>
        new(SystemAuthOutcomeKind.Unavailable, message);
}

/// <summary>
/// 调用本机操作系统身份验证机制（Windows Hello / PIN / Windows 登录凭据）核验当前登录用户。
/// </summary>
public interface ISystemUserAuthenticator
{
    Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default);

    Task<SystemAuthResult> VerifyCurrentUserAsync(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken = default);
}

/// <summary>非 Windows 平台或走查禁用的验证器占位实现。</summary>
public sealed class UnavailableSystemUserAuthenticator : ISystemUserAuthenticator
{
    public const string UnsupportedMessage = "当前系统非 Windows，暂不支持 Windows 登录验证。";

    public Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(SystemAuthAvailability.UnsupportedPlatform);

    public Task<SystemAuthResult> VerifyCurrentUserAsync(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SystemAuthResult.Unavailable(UnsupportedMessage));
}
