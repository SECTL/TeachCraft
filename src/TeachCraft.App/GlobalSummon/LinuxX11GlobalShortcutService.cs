using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// Linux / X11 全局热键：独立线程开一条 X 连接，在根窗口上 XGrabKey。
///
/// Wayland 下无法可靠注册全局热键（协议没有给普通应用这种能力），
/// 所以那条路径**不实现**，由 <see cref="CreateOrUnsupported"/> 如实降级成「不支持」。
/// 冲突通过 X 的错误处理器捕获：BadAccess 就是「这个组合键已经被别的程序抓走了」。
/// </summary>
public sealed class LinuxX11GlobalShortcutService : IGlobalShortcutService
{
    private const string LibX11 = "libX11.so.6";
    private const int KeyPress = 2;
    private const int GrabModeAsync = 1;
    private const byte BadAccess = 10;
    private const int EventBufferSize = 192;

    private readonly object _gate = new();

    private Thread? _thread;
    private IntPtr _display;
    private IntPtr _rootWindow;
    private int _keycode;
    private uint _modifiers;
    private volatile bool _registered;
    private volatile bool _disposed;
    private volatile int _grabError;

    private XErrorHandler? _errorHandler;

    public event EventHandler? Triggered;

    public GlobalShortcutPlatform Platform => GlobalShortcutPlatform.LinuxX11;

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public bool IsRegistered => _registered;

    /// <summary>按会话类型挑实现：Wayland 直接降级，X11 才给真正的注册能力。</summary>
    public static IGlobalShortcutService CreateOrUnsupported()
    {
        var waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        var sessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");

        if (!string.IsNullOrEmpty(waylandDisplay)
            || string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase))
        {
            return new UnsupportedGlobalShortcutService(
                GlobalShortcutPlatform.Wayland,
                "当前是 Wayland 会话，系统不允许普通应用注册全局热键；应用内 Ctrl+K 仍然可用。");
        }

        return new LinuxX11GlobalShortcutService();
    }

    public GlobalShortcutRegistration Register(GlobalShortcutGesture gesture)
    {
        ArgumentNullException.ThrowIfNull(gesture);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!gesture.TryGetKeyCodes(out var codes))
            return GlobalShortcutRegistration.Failed(
                GlobalShortcutFailure.InvalidGesture,
                $"不认得按键「{gesture.KeyName}」，请换一个组合键。");

        Unregister();

        var ready = new ManualResetEventSlim(false);
        GlobalShortcutRegistration? result = null;

        var thread = new Thread(() =>
        {
            try
            {
                var display = XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero)
                {
                    result = GlobalShortcutRegistration.Failed(
                        GlobalShortcutFailure.PlatformUnsupported,
                        "连不上 X 显示服务器，无法注册全局热键；应用内 Ctrl+K 仍然可用。");
                    ready.Set();
                    return;
                }

                var root = XDefaultRootWindow(display);
                var keycode = XKeysymToKeycode(display, (ulong)codes.X11Keysym);
                if (keycode == 0)
                {
                    XCloseDisplay(display);
                    result = GlobalShortcutRegistration.Failed(
                        GlobalShortcutFailure.InvalidGesture,
                        $"这台机器的键盘布局里没有「{gesture.KeyName}」这个键，请换一个组合键。");
                    ready.Set();
                    return;
                }

                _errorHandler = OnXError;
                XSetErrorHandler(_errorHandler);
                _grabError = 0;

                XGrabKey(display, keycode, gesture.X11Modifiers, root, true, GrabModeAsync, GrabModeAsync);
                XSync(display, false);

                if (_grabError != 0)
                {
                    XUngrabKey(display, keycode, gesture.X11Modifiers, root);
                    XCloseDisplay(display);
                    result = _grabError == BadAccess
                        ? GlobalShortcutRegistration.Failed(
                            GlobalShortcutFailure.Conflict,
                            $"组合键 {gesture.Display} 已被其他程序占用，请换一个组合键。")
                        : GlobalShortcutRegistration.Failed(
                            GlobalShortcutFailure.Unexpected,
                            $"注册全局热键失败（X 错误码 {_grabError}），请换一个组合键后再试。");
                    ready.Set();
                    return;
                }

                lock (_gate)
                {
                    _display = display;
                    _rootWindow = root;
                    _keycode = keycode;
                    _modifiers = gesture.X11Modifiers;
                }

                _registered = true;
                result = GlobalShortcutRegistration.Ok($"已启用全局唤起：{gesture.Display}。");
                ready.Set();

                var buffer = Marshal.AllocHGlobal(EventBufferSize);
                try
                {
                    while (true)
                    {
                        XNextEvent(display, buffer);
                        if (Marshal.ReadInt32(buffer) == KeyPress) Triggered?.Invoke(this, EventArgs.Empty);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception)
            {
                result ??= GlobalShortcutRegistration.Failed(
                    GlobalShortcutFailure.PlatformUnsupported,
                    "这台机器上无法注册全局热键（缺少 X11 库）；应用内 Ctrl+K 仍然可用。");
                ready.Set();
            }
        })
        {
            IsBackground = true,
            Name = "TeachCraft.GlobalHotkey.X11",
        };

        lock (_gate) _thread = thread;
        thread.Start();

        if (!ready.Wait(TimeSpan.FromSeconds(5)) || result is null)
        {
            Unregister();
            return GlobalShortcutRegistration.Failed(
                GlobalShortcutFailure.Unexpected,
                "注册全局热键超时，请稍后再试。");
        }

        return result;
    }

    public void Unregister()
    {
        Thread? thread;
        IntPtr display;
        IntPtr root;
        int keycode;
        uint modifiers;

        lock (_gate)
        {
            thread = _thread;
            display = _display;
            root = _rootWindow;
            keycode = _keycode;
            modifiers = _modifiers;
            _thread = null;
            _display = IntPtr.Zero;
            _rootWindow = IntPtr.Zero;
            _keycode = 0;
            _modifiers = 0;
        }

        _registered = false;
        if (thread is null) return;

        try
        {
            // X 没有「退出事件循环」的消息：放开抓取后这条线程会一直停在 XNextEvent 上。
            // 它是后台线程，进程退出时一并消失——这里只做尽力而为的清理，不假装能把它干净地停掉。
            if (display != IntPtr.Zero && keycode != 0)
            {
                XUngrabKey(display, keycode, modifiers, root);
                XSync(display, false);
            }
        }
        catch (Exception)
        {
            // 清理失败不该拦住界面。
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    private int OnXError(IntPtr display, IntPtr errorEvent)
    {
        try
        {
            var error = Marshal.PtrToStructure<XErrorEvent>(errorEvent);
            _grabError = error.ErrorCode;
        }
        catch (Exception)
        {
            _grabError = -1;
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XErrorEvent
    {
        public int Type;
        public IntPtr Display;
        public nuint Serial;
        public byte ErrorCode;
        public byte RequestCode;
        public byte MinorCode;
        public nuint ResourceId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(IntPtr display, IntPtr errorEvent);

    [DllImport(LibX11, EntryPoint = "XOpenDisplay")]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport(LibX11, EntryPoint = "XCloseDisplay")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport(LibX11, EntryPoint = "XDefaultRootWindow")]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);

    [DllImport(LibX11, EntryPoint = "XKeysymToKeycode")]
    private static extern byte XKeysymToKeycode(IntPtr display, ulong keysym);

    [DllImport(LibX11, EntryPoint = "XGrabKey")]
    private static extern int XGrabKey(
        IntPtr display,
        int keycode,
        uint modifiers,
        IntPtr grabWindow,
        [MarshalAs(UnmanagedType.Bool)] bool ownerEvents,
        int pointerMode,
        int keyboardMode);

    [DllImport(LibX11, EntryPoint = "XUngrabKey")]
    private static extern int XUngrabKey(IntPtr display, int keycode, uint modifiers, IntPtr grabWindow);

    [DllImport(LibX11, EntryPoint = "XSync")]
    private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);

    [DllImport(LibX11, EntryPoint = "XNextEvent")]
    private static extern int XNextEvent(IntPtr display, IntPtr eventBuffer);

    [DllImport(LibX11, EntryPoint = "XSetErrorHandler")]
    private static extern IntPtr XSetErrorHandler(XErrorHandler handler);
}
