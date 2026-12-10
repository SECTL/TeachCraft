using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TeachCraft.App.Controls;
using TeachCraft.Core.Security;

namespace TeachCraft.App.Security;

/// <summary>
/// 全进程多窗口锁定协调器：
/// - 追踪知微主窗与所有常备应用窗口及弹窗的开启/关闭；
/// - 监听应用内键鼠输入以重置闲置计时（未锁定时零分配，仅 PointerMoved 按 1s 节流）；
/// - 超时或手动锁定后，把所有已开启窗口的 OverlayLayer 同步切入只读保护与过渡动画；
/// - 锁定态下在 Tunnel 阶段全面拦截底层输入、拖拽与用户关窗请求。
/// </summary>
public sealed class WorkspaceLockCoordinator : IDisposable
{
    private sealed class TrackedWindow
    {
        public required Window Window { get; init; }
        public WindowLockOverlay? Overlay { get; set; }
        public OverlayLayer? Layer { get; set; }
        public EventHandler<AvaloniaPropertyChangedEventArgs>? LayerBoundsHandler { get; set; }
        public List<Action> DetachActions { get; } = new();
        public EventHandler<WindowClosingEventArgs>? ClosingHandler { get; set; }
    }

    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly WorkspaceLockService _service;
    private readonly Dictionary<Window, TrackedWindow> _windows = new();
    private readonly DispatcherTimer _idleTimer;
    private readonly IDisposable _openedSubscription;
    private readonly IDisposable _closedSubscription;

    private long _lastPointerMoveTicks;
    private long _lastBlockedFeedbackTicks;
    private bool _disposed;

    public WorkspaceLockCoordinator(
        IClassicDesktopStyleApplicationLifetime desktop,
        WorkspaceLockService service)
    {
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _service = service ?? throw new ArgumentNullException(nameof(service));

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _idleTimer.Tick += OnIdleTimerTick;

        _openedSubscription = Window.WindowOpenedEvent.AddClassHandler<Window>(OnAnyWindowOpened);
        _closedSubscription = Window.WindowClosedEvent.AddClassHandler<Window>(OnAnyWindowClosed);

        _service.StateChanged += OnLockStateChanged;
        _service.SettingsChanged += OnSettingsChanged;

        foreach (var window in _desktop.Windows.ToList())
            AttachWindow(window);

        SyncIdleTimerState();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _idleTimer.Stop();
        _idleTimer.Tick -= OnIdleTimerTick;
        _openedSubscription.Dispose();
        _closedSubscription.Dispose();
        _service.StateChanged -= OnLockStateChanged;
        _service.SettingsChanged -= OnSettingsChanged;

        foreach (var tracked in _windows.Values.ToList())
            DetachWindow(tracked);
        _windows.Clear();
    }

    private void OnIdleTimerTick(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _service.EvaluateIdleTimeout();
    }

    private void OnSettingsChanged(object? sender, SecuritySettings settings)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            SyncIdleTimerState();
        });
    }

    private void SyncIdleTimerState()
    {
        var shouldRun = _service.Settings.AutoLockEnabled && !_service.IsLocked;
        if (shouldRun && !_idleTimer.IsEnabled)
            _idleTimer.Start();
        else if (!shouldRun && _idleTimer.IsEnabled)
            _idleTimer.Stop();
    }

    private void OnAnyWindowOpened(Window window, RoutedEventArgs e)
    {
        if (_disposed) return;
        AttachWindow(window);
    }

    private void OnAnyWindowClosed(Window window, RoutedEventArgs e)
    {
        if (_disposed) return;
        if (_windows.TryGetValue(window, out var tracked))
        {
            DetachWindow(tracked);
            _windows.Remove(window);
        }
    }

    private void AttachWindow(Window window)
    {
        if (_windows.ContainsKey(window))
            return;

        var tracked = new TrackedWindow { Window = window };
        _windows[window] = tracked;

        AddWindowHandler<PointerPressedEventArgs>(
            window, tracked, InputElement.PointerPressedEvent,
            (_, args) => HandlePointerPressed(window, tracked, args));

        AddWindowHandler<PointerReleasedEventArgs>(
            window, tracked, InputElement.PointerReleasedEvent,
            (_, args) => HandlePointerOrWheel(window, tracked, args));

        AddWindowHandler<PointerWheelEventArgs>(
            window, tracked, InputElement.PointerWheelChangedEvent,
            (_, args) => HandlePointerOrWheel(window, tracked, args));

        AddWindowHandler<PointerEventArgs>(
            window, tracked, InputElement.PointerMovedEvent,
            (_, args) => HandlePointerMoved(tracked, args));

        AddWindowHandler<KeyEventArgs>(
            window, tracked, InputElement.KeyDownEvent,
            (_, args) => HandleKeyDown(window, tracked, args));

        AddWindowHandler<KeyEventArgs>(
            window, tracked, InputElement.KeyUpEvent,
            (_, args) => HandleKeyUp(tracked, args));

        AddWindowHandler<TextInputEventArgs>(
            window, tracked, InputElement.TextInputEvent,
            (_, args) => HandleTextInput(tracked, args));

        AddWindowHandler<DragEventArgs>(
            window, tracked, DragDrop.DragOverEvent,
            (_, args) => HandleDrag(tracked, args));

        AddWindowHandler<DragEventArgs>(
            window, tracked, DragDrop.DropEvent,
            (_, args) => HandleDrag(tracked, args));

        tracked.ClosingHandler = (_, args) => OnTrackedWindowClosing(tracked, args);
        window.Closing += tracked.ClosingHandler;

        // 若打开新窗口时全局已处于只读锁定态，立即补挂只读覆层并阻止底层焦点。
        if (_service.IsLocked)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || !_windows.ContainsKey(window) || !_service.IsLocked)
                    return;
                var overlay = EnsureOverlayMounted(tracked);
                if (overlay is null) return;
                window.FocusManager?.Focus(null);
                overlay.ShowLockedImmediate(
                    _service.Settings.ObscureContentWhenLocked,
                    _service.LockedAtUtc ?? DateTimeOffset.UtcNow,
                    window.Title ?? "知微窗口",
                    _service.LockReason);
                overlay.SetAuthenticating(_service.IsAuthenticating, _service.LastUnlockFeedback);
                overlay.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private static void AddWindowHandler<TEventArgs>(
        Window window,
        TrackedWindow tracked,
        RoutedEvent<TEventArgs> routedEvent,
        EventHandler<TEventArgs> handler) where TEventArgs : RoutedEventArgs
    {
        window.AddHandler(routedEvent, handler, RoutingStrategies.Tunnel, handledEventsToo: true);
        tracked.DetachActions.Add(() => window.RemoveHandler(routedEvent, handler));
    }

    private void DetachWindow(TrackedWindow tracked)
    {
        foreach (var detach in tracked.DetachActions)
            detach();
        tracked.DetachActions.Clear();

        if (tracked.ClosingHandler is not null)
            tracked.Window.Closing -= tracked.ClosingHandler;

        if (tracked.Layer is not null && tracked.LayerBoundsHandler is not null)
            tracked.Layer.PropertyChanged -= tracked.LayerBoundsHandler;

        if (tracked.Overlay is not null)
        {
            tracked.Overlay.UnlockRequested -= OnOverlayUnlockRequested;
            if (tracked.Layer is not null)
                tracked.Layer.Children.Remove(tracked.Overlay);
        }

        tracked.Overlay = null;
        tracked.Layer = null;
        tracked.LayerBoundsHandler = null;
    }

    private WindowLockOverlay? EnsureOverlayMounted(TrackedWindow tracked)
    {
        var layer = OverlayLayer.GetOverlayLayer(tracked.Window);
        if (layer is null) return null;

        if (tracked.Overlay is not null && ReferenceEquals(tracked.Layer, layer))
            return tracked.Overlay;

        if (tracked.Layer is not null && tracked.LayerBoundsHandler is not null)
            tracked.Layer.PropertyChanged -= tracked.LayerBoundsHandler;

        if (tracked.Overlay is not null && tracked.Layer is not null)
            tracked.Layer.Children.Remove(tracked.Overlay);

        var overlay = tracked.Overlay ?? new WindowLockOverlay();
        if (tracked.Overlay is null)
            overlay.UnlockRequested += OnOverlayUnlockRequested;

        Canvas.SetLeft(overlay, 0);
        Canvas.SetTop(overlay, 0);
        overlay.ZIndex = 10000;
        var width = layer.Bounds.Width > 1 ? layer.Bounds.Width : tracked.Window.ClientSize.Width;
        var height = layer.Bounds.Height > 1 ? layer.Bounds.Height : tracked.Window.ClientSize.Height;
        overlay.Width = Math.Max(0, width);
        overlay.Height = Math.Max(0, height);

        if (!layer.Children.Contains(overlay))
            layer.Children.Add(overlay);

        EventHandler<AvaloniaPropertyChangedEventArgs> boundsChanged = (_, args) =>
        {
            if (args.Property == Visual.BoundsProperty && tracked.Overlay is not null)
            {
                var w = layer.Bounds.Width > 1 ? layer.Bounds.Width : tracked.Window.ClientSize.Width;
                var h = layer.Bounds.Height > 1 ? layer.Bounds.Height : tracked.Window.ClientSize.Height;
                tracked.Overlay.Width = Math.Max(0, w);
                tracked.Overlay.Height = Math.Max(0, h);
            }
        };
        layer.PropertyChanged += boundsChanged;

        tracked.Overlay = overlay;
        tracked.Layer = layer;
        tracked.LayerBoundsHandler = boundsChanged;
        return overlay;
    }

    private void OnLockStateChanged(object? sender, WorkspaceLockChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;

            SyncIdleTimerState();

            if (e.State == WorkspaceLockState.Locked && e.LockedAtUtc is { } lockedAt)
            {
                foreach (var tracked in _windows.Values.ToList())
                {
                    if (!tracked.Window.IsVisible) continue;
                    var overlay = EnsureOverlayMounted(tracked);
                    if (overlay is null)
                    {
                        // 窗口尚未完成视觉树挂载时，延后到 Loaded 后再补挂。
                        Dispatcher.UIThread.Post(() => ApplyLockedLate(tracked, e), DispatcherPriority.Loaded);
                        continue;
                    }

                    tracked.Window.FocusManager?.Focus(null);
                    if (e.FeedbackMessage is null)
                    {
                        overlay.PlayLockTransition(
                            e.Settings.ObscureContentWhenLocked,
                            lockedAt,
                            tracked.Window.Title ?? "知微窗口",
                            e.Reason);
                    }
                    else
                    {
                        overlay.ShowLockedImmediate(
                            e.Settings.ObscureContentWhenLocked,
                            lockedAt,
                            tracked.Window.Title ?? "知微窗口",
                            e.Reason);
                        overlay.SetAuthenticating(false, e.FeedbackMessage);
                        overlay.PlayBlockedEditFeedback(e.FeedbackMessage);
                    }
                    overlay.Focus();
                }
            }
            else if (e.State == WorkspaceLockState.Authenticating)
            {
                foreach (var tracked in _windows.Values)
                    tracked.Overlay?.SetAuthenticating(true, null);
            }
            else if (e.State == WorkspaceLockState.Unlocked)
            {
                foreach (var tracked in _windows.Values.ToList())
                {
                    if (tracked.Overlay is { } overlay)
                    {
                        overlay.PlayUnlockTransition(() =>
                        {
                            if (tracked.Layer is not null && ReferenceEquals(tracked.Overlay, overlay) && !_service.IsLocked)
                            {
                                overlay.IsVisible = false;
                            }
                        });
                    }
                }
            }
        });
    }

    private void ApplyLockedLate(TrackedWindow tracked, WorkspaceLockChangedEventArgs e)
    {
        if (_disposed || !_service.IsLocked || !tracked.Window.IsVisible) return;
        var overlay = EnsureOverlayMounted(tracked);
        if (overlay is null) return;
        tracked.Window.FocusManager?.Focus(null);
        overlay.ShowLockedImmediate(
            e.Settings.ObscureContentWhenLocked,
            e.LockedAtUtc ?? DateTimeOffset.UtcNow,
            tracked.Window.Title ?? "知微窗口",
            e.Reason);
        overlay.SetAuthenticating(_service.IsAuthenticating, e.FeedbackMessage);
        overlay.Focus();
    }

    private void OnOverlayUnlockRequested(object? sender, EventArgs e)
    {
        if (sender is not WindowLockOverlay overlay) return;
        var owner = _windows.Values.FirstOrDefault(w => ReferenceEquals(w.Overlay, overlay))?.Window
                    ?? _desktop.MainWindow;
        if (owner is null) return;
        _ = RequestUnlockFromWindowAsync(owner);
    }

    private async Task RequestUnlockFromWindowAsync(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();

        var hwnd = window.TryGetPlatformHandle()?.Handle ?? 0;
        await _service.TryUnlockAsync(hwnd);
    }

    private void HandlePointerMoved(TrackedWindow tracked, PointerEventArgs e)
    {
        if (!_service.IsLocked)
        {
            var now = Environment.TickCount64;
            if (now - _lastPointerMoveTicks >= 1000)
            {
                _lastPointerMoveTicks = now;
                _service.RecordActivity();
            }
            return;
        }

        if (!IsSourceInsideOverlay(tracked, e.Source))
            e.Handled = true;
    }

    private void HandlePointerPressed(Window window, TrackedWindow tracked, PointerPressedEventArgs e)
    {
        if (!_service.IsLocked)
        {
            _service.RecordActivity();
            return;
        }

        if (IsSourceInsideUnlockInteractiveArea(tracked, e.Source))
            return;

        e.Handled = true;
        TriggerBlockedFeedback(tracked);
    }

    private void HandlePointerOrWheel(Window window, TrackedWindow tracked, RoutedEventArgs e)
    {
        if (!_service.IsLocked)
        {
            _service.RecordActivity();
            return;
        }

        if (IsSourceInsideUnlockInteractiveArea(tracked, e.Source))
            return;

        e.Handled = true;
    }

    private void HandleKeyDown(Window window, TrackedWindow tracked, KeyEventArgs e)
    {
        if (!_service.IsLocked)
        {
            _service.RecordActivity();
            return;
        }

        e.Handled = true;

        if (e.Key is Key.Enter or Key.Space)
        {
            if (!_service.IsAuthenticating)
                _ = RequestUnlockFromWindowAsync(window);
            return;
        }

        if (!IsModifierKey(e.Key))
            TriggerBlockedFeedback(tracked);
    }

    private void HandleKeyUp(TrackedWindow tracked, KeyEventArgs e)
    {
        if (!_service.IsLocked)
        {
            _service.RecordActivity();
            return;
        }

        e.Handled = true;
    }

    private void HandleTextInput(TrackedWindow tracked, TextInputEventArgs e)
    {
        if (!_service.IsLocked)
        {
            _service.RecordActivity();
            return;
        }

        e.Handled = true;
        TriggerBlockedFeedback(tracked);
    }

    private void HandleDrag(TrackedWindow tracked, DragEventArgs e)
    {
        if (!_service.IsLocked)
        {
            _service.RecordActivity();
            return;
        }

        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
        TriggerBlockedFeedback(tracked, "当前为只读保护，已禁止拖入或修改文件");
    }

    private void OnTrackedWindowClosing(TrackedWindow tracked, WindowClosingEventArgs e)
    {
        if (!_service.IsLocked) return;
        if (e.IsProgrammatic || e.CloseReason != WindowCloseReason.WindowClosing) return;

        e.Cancel = true;
        TriggerBlockedFeedback(tracked, "当前为只读保护，请先验证身份后再关闭窗口");
    }

    private void TriggerBlockedFeedback(TrackedWindow tracked, string? hint = null)
    {
        var now = Environment.TickCount64;
        if (now - _lastBlockedFeedbackTicks < 400)
            return;
        _lastBlockedFeedbackTicks = now;

        tracked.Overlay?.PlayBlockedEditFeedback(hint);
    }

    private static bool IsSourceInsideOverlay(TrackedWindow tracked, object? source)
    {
        if (tracked.Overlay is null || source is not Visual visual)
            return false;
        return ReferenceEquals(visual, tracked.Overlay) || tracked.Overlay.IsVisualAncestorOf(visual);
    }

    private static bool IsSourceInsideUnlockInteractiveArea(TrackedWindow tracked, object? source)
    {
        if (tracked.Overlay is null || source is not Visual visual)
            return false;

        return visual.FindAncestorOfType<Button>(includeSelf: true) is { } btn
               && tracked.Overlay.IsVisualAncestorOf(btn);
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftShift or Key.RightShift or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin or
        Key.CapsLock or Key.NumLock or Key.Scroll;
}
