using TeachCraft.Core.Security;

namespace TeachCraft.App.Security;

/// <summary>
/// 安全锁定机制在进程内的装配结果；走查或受限模式固定拿到 Disabled，
/// 确保截图走查与自动回归绝不读取用户配置、绝不启动超时计时器或弹出系统验证框。
/// </summary>
public sealed class SecurityRuntime
{
    public static SecurityRuntime Disabled { get; } = new(
        isConfigured: false,
        service: null,
        settings: new NoopSecuritySettingsStore(),
        authenticator: new UnavailableSystemUserAuthenticator(),
        initialSettings: SecuritySettings.Default);

    public SecurityRuntime(
        bool isConfigured,
        WorkspaceLockService? service,
        ISecuritySettingsStore settings,
        ISystemUserAuthenticator authenticator,
        SecuritySettings initialSettings)
    {
        IsConfigured = isConfigured;
        Service = service;
        Settings = settings;
        Authenticator = authenticator;
        Snapshot = initialSettings;
    }

    public bool IsConfigured { get; }
    public WorkspaceLockService? Service { get; }
    public ISecuritySettingsStore Settings { get; }
    public ISystemUserAuthenticator Authenticator { get; }
    public SecuritySettings Snapshot { get; }
}
