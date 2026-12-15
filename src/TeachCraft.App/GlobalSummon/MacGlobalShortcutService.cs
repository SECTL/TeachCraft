using System;
using System.Runtime.InteropServices;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// macOS 原生全局热键适配器：Carbon 的 <c>RegisterEventHotKey</c>。
///
/// Carbon 事件处理器装在应用事件目标上，由系统主运行循环派发，因此注册与注销
/// **必须在主线程**（界面层经 UI 线程调用）。任何一步失败都如实返回失败原因，
/// 绝不假装注册成功——没实机验证过的路径尤其不能默认它能成。
/// </summary>
public sealed class MacGlobalShortcutService : IGlobalShortcutService
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const uint EventClassKeyboard = 0x6B657962; // 'keyb'
    private const uint EventHotKeyPressed = 5;
    private const uint HotkeySignature = 0x54434B31;     // 'TCK1'
    private const uint HotkeyId = 1;
    private const int NoErr = 0;

    private readonly object _gate = new();

    private EventHandlerProc? _handler;
    private IntPtr _handlerRef;
    private IntPtr _hotKeyRef;
    private bool _disposed;

    public event EventHandler? Triggered;

    public GlobalShortcutPlatform Platform => GlobalShortcutPlatform.MacOS;

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public bool IsRegistered => _hotKeyRef != IntPtr.Zero;

    public GlobalShortcutRegistration Register(GlobalShortcutGesture gesture)
    {
        ArgumentNullException.ThrowIfNull(gesture);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!gesture.TryGetKeyCodes(out var codes))
            return GlobalShortcutRegistration.Failed(
                GlobalShortcutFailure.InvalidGesture,
                $"不认得按键「{gesture.KeyName}」，请换一个组合键。");

        Unregister();

        try
        {
            var target = GetApplicationEventTarget();
            if (target == IntPtr.Zero)
                return GlobalShortcutRegistration.Failed(
                    GlobalShortcutFailure.PlatformUnsupported,
                    "这台 Mac 上取不到应用事件目标，无法注册全局热键。");

            // 委托必须被强引用：否则回调进来时它已经被回收，行为不可预期。
            var handler = new EventHandlerProc(OnHotKeyEvent);
            var spec = new EventTypeSpec { EventClass = EventClassKeyboard, EventKind = EventHotKeyPressed };

            var status = InstallEventHandler(target, handler, 1, new[] { spec }, IntPtr.Zero, out var handlerRef);
            if (status != NoErr || handlerRef == IntPtr.Zero)
            {
                return GlobalShortcutRegistration.Failed(
                    GlobalShortcutFailure.Unexpected,
                    $"注册全局热键失败（Carbon 错误码 {status}），请换一个组合键或重启知微后再试。");
            }

            var hotKeyId = new EventHotKeyID { Signature = HotkeySignature, Id = HotkeyId };
            status = RegisterEventHotKey(
                (uint)codes.MacVirtualKey,
                gesture.MacModifiers,
                hotKeyId,
                target,
                0,
                out var hotKeyRef);

            if (status != NoErr || hotKeyRef == IntPtr.Zero)
            {
                RemoveEventHandler(handlerRef);
                return GlobalShortcutRegistration.Failed(
                    status == -9878 /* eventHotKeyExistsErr */
                        ? GlobalShortcutFailure.Conflict
                        : GlobalShortcutFailure.Unexpected,
                    status == -9878
                        ? $"组合键 {gesture.Display} 已被其他程序占用，请换一个组合键。"
                        : $"注册全局热键失败（Carbon 错误码 {status}），请换一个组合键或重启知微后再试。");
            }

            lock (_gate)
            {
                _handler = handler;
                _handlerRef = handlerRef;
                _hotKeyRef = hotKeyRef;
            }

            return GlobalShortcutRegistration.Ok($"已启用全局唤起：{gesture.Display}。");
        }
        catch (Exception)
        {
            Unregister();
            return GlobalShortcutRegistration.Failed(
                GlobalShortcutFailure.PlatformUnsupported,
                "这台 Mac 上无法注册全局热键，应用内 Ctrl+K 仍然可用。");
        }
    }

    public void Unregister()
    {
        IntPtr hotKeyRef;
        IntPtr handlerRef;

        lock (_gate)
        {
            hotKeyRef = _hotKeyRef;
            handlerRef = _handlerRef;
            _hotKeyRef = IntPtr.Zero;
            _handlerRef = IntPtr.Zero;
            _handler = null;
        }

        try
        {
            if (hotKeyRef != IntPtr.Zero) UnregisterEventHotKey(hotKeyRef);
            if (handlerRef != IntPtr.Zero) RemoveEventHandler(handlerRef);
        }
        catch (Exception)
        {
            // 注销失败不该拦住界面：进程退出时系统会一并回收。
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    private int OnHotKeyEvent(IntPtr callRef, IntPtr eventRef, IntPtr userData)
    {
        try
        {
            Triggered?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // 回调里抛异常会直接崩掉系统事件循环：这里一律吞掉。
        }

        return NoErr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventHotKeyID
    {
        public uint Signature;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTypeSpec
    {
        public uint EventClass;
        public uint EventKind;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EventHandlerProc(IntPtr callRef, IntPtr eventRef, IntPtr userData);

    [DllImport(Carbon, EntryPoint = "GetApplicationEventTarget")]
    private static extern IntPtr GetApplicationEventTarget();

    [DllImport(Carbon, EntryPoint = "InstallEventHandler")]
    private static extern int InstallEventHandler(
        IntPtr target,
        EventHandlerProc handler,
        uint numTypes,
        EventTypeSpec[] typeList,
        IntPtr userData,
        out IntPtr outRef);

    [DllImport(Carbon, EntryPoint = "RemoveEventHandler")]
    private static extern int RemoveEventHandler(IntPtr handlerRef);

    [DllImport(Carbon, EntryPoint = "RegisterEventHotKey")]
    private static extern int RegisterEventHotKey(
        uint hotKeyCode,
        uint hotKeyModifiers,
        EventHotKeyID hotKeyID,
        IntPtr eventTarget,
        uint options,
        out IntPtr outRef);

    [DllImport(Carbon, EntryPoint = "UnregisterEventHotKey")]
    private static extern int UnregisterEventHotKey(IntPtr hotKeyRef);
}
