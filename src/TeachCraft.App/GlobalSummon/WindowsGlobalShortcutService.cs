using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// Windows 原生全局热键：RegisterHotKey + 线程消息循环。
///
/// 用 <c>hWnd = NULL</c> 注册，热键消息直接进**调用线程**的消息队列，
/// 所以这里开一条专用后台线程跑消息循环：主线程与 UI 不会被热键消息打断，
/// 进程退出时线程随进程一起消失——不注册开机启动、不留后台进程。
///
/// 注册结果如实返回：被别的程序占用时是「冲突」而不是静默降级。
/// </summary>
public sealed class WindowsGlobalShortcutService : IGlobalShortcutService
{
    private const int WM_HOTKEY = 0x0312;
    private const uint WM_QUIT = 0x0012;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
    private const int HotkeyId = 0x5A17;

    private readonly object _gate = new();

    private Thread? _thread;
    private uint _threadId;
    private volatile bool _registered;
    private volatile bool _disposed;

    public event EventHandler? Triggered;

    public GlobalShortcutPlatform Platform => GlobalShortcutPlatform.Windows;

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public bool IsRegistered => _registered;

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
            _threadId = GetCurrentThreadId();

            var modifiers = gesture.WindowsModifiers | MOD_NOREPEAT;
            if (!RegisterHotKey(IntPtr.Zero, HotkeyId, modifiers, (uint)codes.WindowsVirtualKey))
            {
                var error = Marshal.GetLastWin32Error();
                result = error == ERROR_HOTKEY_ALREADY_REGISTERED
                    ? GlobalShortcutRegistration.Failed(
                        GlobalShortcutFailure.Conflict,
                        $"组合键 {gesture.Display} 已被其他程序占用，请换一个组合键。")
                    : GlobalShortcutRegistration.Failed(
                        GlobalShortcutFailure.Unexpected,
                        $"注册全局热键失败（系统错误码 {error}），请换一个组合键或重启知微后再试。");
                ready.Set();
                return;
            }

            _registered = true;
            result = GlobalShortcutRegistration.Ok($"已启用全局唤起：{gesture.Display}。");
            ready.Set();

            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Message == WM_HOTKEY) Triggered?.Invoke(this, EventArgs.Empty);
            }

            UnregisterHotKey(IntPtr.Zero, HotkeyId);
            _registered = false;
        })
        {
            IsBackground = true,
            Name = "TeachCraft.GlobalHotkey",
        };

        try
        {
            // 这条线程只在 Windows 上创建；显式守卫是为了让平台分析器看得到边界。
            if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        }
        catch (Exception)
        {
            // 线程套间设不上不影响注册：这条线程不需要 COM。
        }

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
        uint threadId;

        lock (_gate)
        {
            thread = _thread;
            threadId = _threadId;
            _thread = null;
            _threadId = 0;
        }

        if (thread is null || !thread.IsAlive) return;

        try
        {
            PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            thread.Join(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // 注销失败不该拦住界面：线程是后台线程，进程退出时一并消失。
        }
        finally
        {
            _registered = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PointX;
        public int PointY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
