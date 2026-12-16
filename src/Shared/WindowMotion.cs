using System;
using Avalonia.Controls;
using Avalonia.Threading;

namespace TeachCraft.Shared;

/// <summary>
/// 窗口级「允许动效」标记接入器：根据 <see cref="MotionPreference.ReduceMotion"/>
/// 维护窗口上的 <c>allow-motion</c> 样式类，并在诊断切换偏好时实时同步。
/// </summary>
internal static class WindowMotion
{
    private const string AllowMotionClass = "allow-motion";

    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        Sync(window);

        void OnPreferenceChanged()
        {
            if (Dispatcher.UIThread.CheckAccess())
                Sync(window);
            else
                Dispatcher.UIThread.Post(() => Sync(window), DispatcherPriority.Send);
        }

        void OnClosed(object? sender, EventArgs e)
        {
            MotionPreference.Changed -= OnPreferenceChanged;
            window.Closed -= OnClosed;
        }

        MotionPreference.Changed += OnPreferenceChanged;
        window.Closed += OnClosed;
    }

    private static void Sync(Window window) =>
        window.Classes.Set(AllowMotionClass, !MotionPreference.ReduceMotion);
}
