using System;

namespace TeachCraft.App.GlobalSummon;

/// <summary>启用 / 关闭全局唤起的结果。</summary>
public sealed record GlobalSummonEnableResult(
    bool Succeeded,
    string Message,
    GlobalShortcutFailure Failure = GlobalShortcutFailure.None)
{
    public static GlobalSummonEnableResult Ok(string message) =>
        new(true, message, GlobalShortcutFailure.None);

    public static GlobalSummonEnableResult Failed(GlobalShortcutFailure failure, string message) =>
        new(false, message, failure);
}

/// <summary>一次唤起请求。带上了召唤前的系统窗口与光标位置，供界面层定位与归还焦点。</summary>
public sealed class GlobalSummonRequestedEventArgs : EventArgs
{
    public GlobalSummonRequestedEventArgs(
        string? blockedReason,
        nint foregroundWindow,
        bool hasCursorPosition,
        int cursorX,
        int cursorY)
    {
        BlockedReason = blockedReason;
        ForegroundWindow = foregroundWindow;
        HasCursorPosition = hasCursorPosition;
        CursorX = cursorX;
        CursorY = cursorY;
    }

    /// <summary>非 null 表示被守卫拦下：悬浮框只能显示这句原因，不能执行任何命令。</summary>
    public string? BlockedReason { get; }

    public bool IsBlocked => BlockedReason is not null;

    public nint ForegroundWindow { get; }

    public bool HasCursorPosition { get; }

    public int CursorX { get; }

    public int CursorY { get; }
}

/// <summary>
/// 全局唤起的独立控制器：热键注册、设置落盘、守卫判定与焦点归还都在这里，
/// 不引用任何 Avalonia 控件类型，因此注册、注销、冲突、平台降级与焦点去向都能单测。
///
/// 它不联网、不调用模型、不起进程；它只管「什么时候允许把悬浮框摆出来」。
/// </summary>
public sealed class GlobalSummonController : IDisposable
{
    private readonly IGlobalShortcutService _shortcuts;
    private readonly IGlobalSummonSettingsStore _settingsStore;
    private readonly IGlobalSummonGuardSource _guards;
    private readonly IGlobalSummonFocusTracker _focus;

    private nint _capturedForeground;
    private bool _disposed;

    public GlobalSummonController(
        IGlobalShortcutService shortcuts,
        IGlobalSummonSettingsStore settingsStore,
        IGlobalSummonGuardSource guards,
        IGlobalSummonFocusTracker? focus = null)
    {
        _shortcuts = shortcuts ?? throw new ArgumentNullException(nameof(shortcuts));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _guards = guards ?? throw new ArgumentNullException(nameof(guards));
        _focus = focus ?? new NoopGlobalSummonFocusTracker();

        Settings = _settingsStore.Load() ?? GlobalSummonSettings.Default;
        StatusText = _shortcuts.IsSupported
            ? "全局唤起未启用。"
            : _shortcuts.UnsupportedReason ?? "当前系统没有可用的全局热键接口。";

        _shortcuts.Triggered += OnShortcutTriggered;
    }

    /// <summary>热键被按下。**可能在后台线程**：调用方必须自己回到 UI 线程再调 <see cref="RequestSummon"/>。</summary>
    public event EventHandler? ShortcutPressed;

    /// <summary>一次唤起请求（守卫已判定）。调用方在 UI 线程上处理。</summary>
    public event EventHandler<GlobalSummonRequestedEventArgs>? SummonRequested;

    /// <summary>启用状态或状态文案变了（设置界面与状态栏据此刷新）。</summary>
    public event EventHandler? StateChanged;

    public GlobalSummonSettings Settings { get; private set; }

    /// <summary>当前是否真的注册着热键（注册失败时为 false，即使设置里写着启用）。</summary>
    public bool IsEnabled => _shortcuts.IsRegistered;

    public bool IsPlatformSupported => _shortcuts.IsSupported;

    public string? PlatformUnsupportedReason => _shortcuts.UnsupportedReason;

    /// <summary>首次启用时给的建议组合键。老师可以改成任何带修饰键的组合。</summary>
    public string SuggestedGestureText => GlobalShortcutGesture.Default.Display;

    /// <summary>给老师看的一句话：未启用 / 已启用 / 注册失败原因 / 平台不支持。</summary>
    public string StatusText { get; private set; }

    public GlobalShortcutRegistration? LastRegistration { get; private set; }

    /// <summary>
    /// 启用全局唤起。组合键写错、平台不支持或被别的程序占用时**不启用**，
    /// 并把原因原样带回去——绝不静默降级成「已启用」。
    /// </summary>
    public GlobalSummonEnableResult TryEnable(string? gestureText)
    {
        if (!GlobalShortcutGesture.TryParse(gestureText, out var gesture, out var parseError))
        {
            SetStatus(parseError);
            return GlobalSummonEnableResult.Failed(GlobalShortcutFailure.InvalidGesture, parseError);
        }

        if (!_shortcuts.IsSupported)
        {
            var reason = _shortcuts.UnsupportedReason
                         ?? "当前系统没有可用的全局热键接口，应用内 Ctrl+K 仍然可用。";
            SetStatus(reason);
            return GlobalSummonEnableResult.Failed(GlobalShortcutFailure.PlatformUnsupported, reason);
        }

        var registration = _shortcuts.Register(gesture);
        LastRegistration = registration;

        if (!registration.Succeeded)
        {
            SetStatus(registration.Message);
            return GlobalSummonEnableResult.Failed(registration.Failure, registration.Message);
        }

        Settings = new GlobalSummonSettings(true, gesture.Normalized);
        var saved = _settingsStore.Save(Settings);
        var message = saved
            ? registration.Message
            : registration.Message + "（设置没能保存，下次启动需要重新开启。）";

        SetStatus(message);
        return GlobalSummonEnableResult.Ok(message);
    }

    /// <summary>关闭全局唤起并注销热键。</summary>
    public void Disable()
    {
        _shortcuts.Unregister();
        Settings = Settings with { Enabled = false };
        _settingsStore.Save(Settings);
        SetStatus("已关闭全局唤起。");
    }

    /// <summary>
    /// 启动时按设置恢复。设置写着启用但这次注册失败时，**保留磁盘上的偏好**
    /// （不悄悄把老师的开关改掉），同时把失败原因摆出来。
    /// </summary>
    public GlobalSummonEnableResult RestoreFromSettings()
    {
        Settings = _settingsStore.Load() ?? GlobalSummonSettings.Default;

        if (!Settings.Enabled)
        {
            SetStatus(_shortcuts.IsSupported
                ? "全局唤起未启用。"
                : _shortcuts.UnsupportedReason ?? "当前系统没有可用的全局热键接口。");
            return GlobalSummonEnableResult.Ok(StatusText);
        }

        return TryEnable(Settings.Gesture);
    }

    /// <summary>
    /// 请求唤起。守卫拦下时也发事件：悬浮框照常出现，但只能显示那句原因，
    /// 一条命令都执行不了——全局入口不能成为绕过锁定的后门。
    /// </summary>
    public bool RequestSummon()
    {
        var state = _guards.GetState();
        var blocked = GlobalSummonGuardPolicy.BlockReason(state);

        // 召唤前先记下前台窗口：悬浮框一出现它就不再是前台了，事后无从追问。
        _capturedForeground = blocked is null ? _focus.CaptureForegroundWindow() : 0;
        var hasCursor = _focus.TryGetCursorPosition(out var cursorX, out var cursorY);

        SummonRequested?.Invoke(this, new GlobalSummonRequestedEventArgs(
            blocked,
            _capturedForeground,
            hasCursor && blocked is null,
            cursorX,
            cursorY));

        return blocked is null;
    }

    /// <summary>
    /// 悬浮框关闭后调用。<paramref name="commandTookFocus"/> 为 true 表示命令已经打开了别的窗口，
    /// 焦点归它；否则尽量把焦点还给召唤前的系统窗口。
    /// </summary>
    public bool NotifyClosed(bool commandTookFocus)
    {
        var handle = _capturedForeground;
        _capturedForeground = 0;

        if (commandTookFocus || handle == 0) return false;
        return _focus.TryRestoreForegroundWindow(handle);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shortcuts.Triggered -= OnShortcutTriggered;
        _shortcuts.Dispose();
    }

    private void OnShortcutTriggered(object? sender, EventArgs e) => ShortcutPressed?.Invoke(this, EventArgs.Empty);

    private void SetStatus(string text)
    {
        StatusText = text;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
