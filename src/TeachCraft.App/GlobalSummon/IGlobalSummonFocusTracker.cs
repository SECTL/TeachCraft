using System;
using System.Runtime.InteropServices;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 召唤前的系统窗口与光标位置。全局唤起框关闭后要把焦点还给原来的窗口，
/// 定位也要落在老师此刻看着的那块屏幕上——这两件事都只能问操作系统。
/// </summary>
public interface IGlobalSummonFocusTracker
{
    /// <summary>当前前台窗口的句柄；拿不到返回 0。</summary>
    nint CaptureForegroundWindow();

    /// <summary>把焦点还给召唤前的窗口。成功返回 true；平台不支持或窗口已消失返回 false。</summary>
    bool TryRestoreForegroundWindow(nint handle);

    /// <summary>光标所在的物理像素坐标。拿不到返回 false。</summary>
    bool TryGetCursorPosition(out int x, out int y);
}

/// <summary>
/// Windows 实现：GetForegroundWindow / SetForegroundWindow / GetCursorPos。
/// 还原失败是常态（别的程序刚抢了前台），如实返回 false，不假装成功。
/// </summary>
public sealed class WindowsGlobalSummonFocusTracker : IGlobalSummonFocusTracker
{
    private const int SW_RESTORE = 9;

    public nint CaptureForegroundWindow()
    {
        try { return GetForegroundWindow(); }
        catch (Exception) { return 0; }
    }

    public bool TryRestoreForegroundWindow(nint handle)
    {
        if (handle == 0) return false;

        try
        {
            if (IsIconic(handle)) ShowWindow(handle, SW_RESTORE);
            return SetForegroundWindow(handle);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool TryGetCursorPosition(out int x, out int y)
    {
        x = 0;
        y = 0;

        try
        {
            if (!GetCursorPos(out var point)) return false;
            x = point.X;
            y = point.Y;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);
}

/// <summary>
/// 其它平台的实现：不假装能还原系统焦点，也不假装知道光标在哪。
/// 唤起框仍然能用，定位退回到主屏幕，焦点交给知微自己的窗口。
/// </summary>
public sealed class NoopGlobalSummonFocusTracker : IGlobalSummonFocusTracker
{
    public nint CaptureForegroundWindow() => 0;

    public bool TryRestoreForegroundWindow(nint handle) => false;

    public bool TryGetCursorPosition(out int x, out int y)
    {
        x = 0;
        y = 0;
        return false;
    }
}

/// <summary>按平台挑焦点跟踪器。</summary>
public static class GlobalSummonFocusTrackerFactory
{
    public static IGlobalSummonFocusTracker Create() =>
        OperatingSystem.IsWindows()
            ? new WindowsGlobalSummonFocusTracker()
            : new NoopGlobalSummonFocusTracker();
}
