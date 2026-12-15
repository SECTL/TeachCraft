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

    /// <summary>当前平台暂不支持原生系统登录验证。</summary>
    UnsupportedPlatform,

    /// <summary>macOS 触控 ID（Touch ID）/ 面容 ID 已就绪（并支持系统登录密码回退）。</summary>
    MacBiometryReady,

    /// <summary>当前 Mac 未配置生物识别，验证时将直接呼出 macOS 账户登录密码框。</summary>
    MacPasswordFallbackOnly,

    /// <summary>当前系统账户尚未设置登录密码，无法启用原生登录验证锁定。</summary>
    SystemPasscodeNotSet,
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
/// 调用本机操作系统身份验证机制（Windows Hello / PIN / Windows 登录凭据，或 macOS 触控 ID / Apple Watch / 登录密码）核验当前登录用户。
/// </summary>
public interface ISystemUserAuthenticator
{
    Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default);

    Task<SystemAuthResult> VerifyCurrentUserAsync(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken = default);
}

/// <summary>不受支持平台或走查禁用的验证器占位实现。</summary>
public sealed class UnavailableSystemUserAuthenticator : ISystemUserAuthenticator
{
    public const string UnsupportedMessage = "当前系统暂不支持原生登录验证锁定（目前支持 Windows 与 macOS）。";

    public Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(SystemAuthAvailability.UnsupportedPlatform);

    public Task<SystemAuthResult> VerifyCurrentUserAsync(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SystemAuthResult.Unavailable(UnsupportedMessage));
}

/// <summary>
/// 安全设置与锁屏界面共用文案（按平台区分 Windows / macOS / 其他系统，单一真源）。
/// </summary>
public static class SecurityPlatformText
{
    public static string PlatformName(bool? isWindows = null, bool? isMacOs = null)
    {
        if (isWindows ?? OperatingSystem.IsWindows()) return "Windows";
        if (isMacOs ?? OperatingSystem.IsMacOS()) return "macOS";
        return "系统";
    }

    public static string IdentityLabel(bool? isWindows = null, bool? isMacOs = null)
        => $"{PlatformName(isWindows, isMacOs)} 身份";

    public static string AuthMethodsSummary(bool? isWindows = null, bool? isMacOs = null)
    {
        if (isWindows ?? OperatingSystem.IsWindows()) return "Windows Hello、PIN 或账户密码";
        if (isMacOs ?? OperatingSystem.IsMacOS()) return "触控 ID、Apple Watch 或 macOS 登录密码";
        return "系统登录凭据";
    }

    public static string UnlockButtonLabel(bool? isWindows = null, bool? isMacOs = null)
    {
        if (isWindows ?? OperatingSystem.IsWindows()) return "使用 Windows Hello / PIN 解锁";
        if (isMacOs ?? OperatingSystem.IsMacOS()) return "使用触控 ID / 登录密码解锁";
        return "验证系统身份解锁";
    }

    public static string AuthenticatingButtonLabel(bool? isWindows = null, bool? isMacOs = null)
    {
        if (isWindows ?? OperatingSystem.IsWindows()) return "正在等待 Windows 验证…";
        if (isMacOs ?? OperatingSystem.IsMacOS()) return "正在等待 macOS 验证…";
        return "正在等待系统验证…";
    }

    public static string EnterHintText(bool? isWindows = null, bool? isMacOs = null)
        => $"也可直接按 Enter 键快速唤起 {PlatformName(isWindows, isMacOs)} 验证";

    public static string PrivacyCardDescription(bool? isWindows = null, bool? isMacOs = null)
        => $"长时间无操作后，已自动暂停窗口内的所有编辑与导出操作，并遮蔽当前画面。请使用{AuthMethodsSummary(isWindows, isMacOs)}验证身份后继续。";

    public static string AuthSectionTitle(bool? isWindows = null, bool? isMacOs = null)
        => $"{PlatformName(isWindows, isMacOs)} 身份验证与立即锁定";

    public static string TestAuthButtonText(bool? isWindows = null, bool? isMacOs = null)
        => $"测试 {PlatformName(isWindows, isMacOs)} 验证";

    public static string AutoLockToggleHint(bool? isWindows = null, bool? isMacOs = null)
        => $"默认关闭；开启前需先验证一次 {IdentityLabel(isWindows, isMacOs)}，防止在无密码环境误锁。";

    public static string PrivacyBoundaryNote(bool? isWindows = null, bool? isMacOs = null)
    {
        if (isMacOs ?? OperatingSystem.IsMacOS())
        {
            return "解锁核验完全调用 macOS 原生 LocalAuthentication（触控 ID / Apple Watch / 登录密码）在本机完成，知微仅保存开关与超时偏好到本机应用数据目录（TeachCraft/Security/settings.json），不采集任何密码、生物特征或网络信息。";
        }

        return "解锁核验完全调用系统原生 Windows Hello / PIN / 账户凭据接口在本机完成，知微仅保存开关与超时偏好到 %LOCALAPPDATA%\\TeachCraft\\Security\\settings.json，不采集任何密码、生物特征或网络信息。";
    }
}
