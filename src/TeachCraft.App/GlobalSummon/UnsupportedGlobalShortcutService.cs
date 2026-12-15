using System;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 当前平台没有可靠全局热键接口时的如实降级：注册一律失败并写明原因，
/// 应用内 Ctrl+K 照常可用。绝不假装注册成功。
/// </summary>
public sealed class UnsupportedGlobalShortcutService : IGlobalShortcutService
{
    public UnsupportedGlobalShortcutService(
        GlobalShortcutPlatform platform = GlobalShortcutPlatform.Unsupported,
        string? reason = null)
    {
        Platform = platform;
        UnsupportedReason = string.IsNullOrWhiteSpace(reason)
            ? "当前系统没有可用的全局热键接口，应用内 Ctrl+K 仍然可用。"
            : reason;
    }

    public event EventHandler? Triggered
    {
        add { }
        remove { }
    }

    public GlobalShortcutPlatform Platform { get; }

    public bool IsSupported => false;

    public string? UnsupportedReason { get; }

    public bool IsRegistered => false;

    public GlobalShortcutRegistration Register(GlobalShortcutGesture gesture) =>
        GlobalShortcutRegistration.Failed(
            GlobalShortcutFailure.PlatformUnsupported,
            UnsupportedReason ?? "当前系统没有可用的全局热键接口。");

    public void Unregister()
    {
        // 没有注册过任何东西，注销是空操作。
    }

    public void Dispose()
    {
        // 无资源可释放。
    }
}

/// <summary>全局热键服务的唯一装配点。</summary>
public static class GlobalShortcutServiceFactory
{
    /// <summary>
    /// 走查通道（<c>--</c> 参数）一律拿「不支持」：一次截图也不能去抢系统热键，
    /// 更不能把组合键注册到开发者的机器上。
    /// </summary>
    public static IGlobalShortcutService Create(bool isWalkthrough)
    {
        if (isWalkthrough)
            return new UnsupportedGlobalShortcutService(
                GlobalShortcutPlatform.Unsupported,
                "走查通道不注册系统级全局热键。");

        if (OperatingSystem.IsWindows()) return new WindowsGlobalShortcutService();
        if (OperatingSystem.IsMacOS()) return new MacGlobalShortcutService();
        if (OperatingSystem.IsLinux()) return LinuxX11GlobalShortcutService.CreateOrUnsupported();

        return new UnsupportedGlobalShortcutService();
    }
}

/// <summary>
/// 测试与走查用的假服务：记下每一次注册 / 注销，并可声明冲突、失败或平台不支持。
/// 主逻辑因此不需要真的去抢系统热键就能跑完注册、注销、冲突与降级四条路径。
/// </summary>
public sealed class FakeGlobalShortcutService : IGlobalShortcutService
{
    public FakeGlobalShortcutService(
        GlobalShortcutPlatform platform = GlobalShortcutPlatform.Windows,
        bool isSupported = true,
        string? unsupportedReason = null)
    {
        Platform = platform;
        IsSupported = isSupported;
        UnsupportedReason = unsupportedReason;
    }

    public event EventHandler? Triggered;

    public GlobalShortcutPlatform Platform { get; }

    public bool IsSupported { get; }

    public string? UnsupportedReason { get; }

    public bool IsRegistered { get; private set; }

    public GlobalShortcutGesture? RegisteredGesture { get; private set; }

    public int RegisterCount { get; private set; }

    public int UnregisterCount { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>下一次注册要返回的结果；不设置时按平台能力返回成功或不支持。</summary>
    public GlobalShortcutRegistration? NextRegistration { get; set; }

    public GlobalShortcutRegistration Register(GlobalShortcutGesture gesture)
    {
        ArgumentNullException.ThrowIfNull(gesture);
        RegisterCount++;

        if (IsRegistered)
        {
            UnregisterCount++;
            IsRegistered = false;
        }

        var outcome = NextRegistration ?? (IsSupported
            ? GlobalShortcutRegistration.Ok()
            : GlobalShortcutRegistration.Failed(
                GlobalShortcutFailure.PlatformUnsupported,
                UnsupportedReason ?? "当前系统没有可用的全局热键接口。"));

        if (!outcome.Succeeded) return outcome;

        IsRegistered = true;
        RegisteredGesture = gesture;
        return outcome;
    }

    public void Unregister()
    {
        UnregisterCount++;
        IsRegistered = false;
        RegisteredGesture = null;
    }

    public void Dispose()
    {
        Disposed = true;
        if (IsRegistered) Unregister();
    }

    /// <summary>模拟一次热键按下。</summary>
    public void RaiseTriggered() => Triggered?.Invoke(this, EventArgs.Empty);
}
