using TeachCraft.Core.Security;

namespace TeachCraft.App.Security;

/// <summary>
/// 安全设置的唯一装配点。走查模式下即便本机 settings.json 写着 AutoLockEnabled=true，
/// 也必须返回 Disabled，确保走查与自动化测试不碰真实配置或弹出 Windows Hello。
/// </summary>
public static class SecurityWiring
{
    public static SecurityRuntime Create(
        bool isWalkthrough,
        string? appDataRoot = null,
        ISystemUserAuthenticator? authenticator = null,
        TimeProvider? timeProvider = null)
    {
        if (isWalkthrough)
            return SecurityRuntime.Disabled;

        var dir = string.IsNullOrWhiteSpace(appDataRoot)
            ? FileSecuritySettingsStore.GetDefaultDirectory()
            : Path.GetFullPath(appDataRoot);

        var settingsStore = new FileSecuritySettingsStore(dir);
        var effectiveAuth = authenticator ?? CreatePlatformAuthenticator();
        var service = new WorkspaceLockService(settingsStore, effectiveAuth, timeProvider);
        return new SecurityRuntime(
            isConfigured: true,
            service: service,
            settings: settingsStore,
            authenticator: effectiveAuth,
            initialSettings: service.Settings);
    }

    private static ISystemUserAuthenticator CreatePlatformAuthenticator()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsSystemUserAuthenticator();
        if (OperatingSystem.IsMacOS())
            return new MacSystemUserAuthenticator();
        return new UnavailableSystemUserAuthenticator();
    }
}
