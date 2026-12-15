using System;

namespace TeachCraft.App.GlobalSummon;

/// <summary>全局热键服务跑在哪个平台上（诊断与文案用）。</summary>
public enum GlobalShortcutPlatform
{
    Windows,
    MacOS,
    LinuxX11,
    /// <summary>Wayland 无法可靠注册全局热键：如实降级，绝不假装成功。</summary>
    Wayland,
    Unsupported,
}

/// <summary>注册失败的原因。</summary>
public enum GlobalShortcutFailure
{
    None,
    /// <summary>组合键写错了（没有修饰键、按键不认得）。</summary>
    InvalidGesture,
    /// <summary>当前平台没有可靠的全局热键接口。</summary>
    PlatformUnsupported,
    /// <summary>组合键已被别的程序占用。</summary>
    Conflict,
    /// <summary>平台接口返回了别的错误。</summary>
    Unexpected,
}

/// <summary>一次注册的结果。失败时必须带一句给老师看的中文原因。</summary>
public sealed record GlobalShortcutRegistration(
    bool Succeeded,
    GlobalShortcutFailure Failure,
    string Message)
{
    public static GlobalShortcutRegistration Ok(string message = "已注册全局唤起热键。") =>
        new(true, GlobalShortcutFailure.None, message);

    public static GlobalShortcutRegistration Failed(GlobalShortcutFailure failure, string message) =>
        new(false, failure, message);
}

/// <summary>
/// 全局热键的注册面。平台实现与主逻辑分离：主逻辑只认这个接口，
/// 因此注册、注销、冲突与平台降级都能用假实现跑完，不需要真的去抢系统热键。
///
/// 生命周期只覆盖 TeachCraft 进程：应用完全退出后不保留后台进程，
/// 不注册开机启动、托盘常驻或隐藏服务。
/// </summary>
public interface IGlobalShortcutService : IDisposable
{
    GlobalShortcutPlatform Platform { get; }

    /// <summary>当前平台是否支持全局热键。</summary>
    bool IsSupported { get; }

    /// <summary>不支持时给老师看的原因；支持时为 null。</summary>
    string? UnsupportedReason { get; }

    bool IsRegistered { get; }

    /// <summary>
    /// 热键被按下。**可能在后台线程触发**（Windows 的消息循环线程），
    /// 调用方必须自己回到 UI 线程。
    /// </summary>
    event EventHandler? Triggered;

    /// <summary>注册组合键。已注册过别的组合键时先注销旧的。</summary>
    GlobalShortcutRegistration Register(GlobalShortcutGesture gesture);

    /// <summary>注销当前组合键；没注册过也不抛。</summary>
    void Unregister();
}
