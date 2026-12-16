using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace TeachCraft.Shared;

/// <summary>
/// 临界阻尼单轴物理弹簧（ζ = 1.0）：解析闭式积分保证任意帧率下无过冲且数值稳定，
/// 中途反转目标时保留当前位置与实时速度，避免生硬切变。
/// </summary>
internal struct PaperSpring1D
{
    public double Value;
    public double Velocity;
    public double Target;

    public PaperSpring1D(double initial)
    {
        Value = initial;
        Target = initial;
        Velocity = 0;
    }

    public readonly bool IsSettled(double valueTolerance = 0.001, double velocityTolerance = 0.01) =>
        Math.Abs(Value - Target) <= valueTolerance && Math.Abs(Velocity) <= velocityTolerance;

    public void Snap(double target)
    {
        Value = target;
        Target = target;
        Velocity = 0;
    }

    /// <summary>推进一步临界阻尼积分；若已收敛到位则返回 <see langword="true"/> 并清零速度。</summary>
    public bool Step(
        double dtSeconds,
        double responseSeconds,
        double valueTolerance = 0.001,
        double velocityTolerance = 0.01)
    {
        var dt = Math.Max(0, dtSeconds);
        if (dt > 0)
        {
            var omega = (2.0 * Math.PI) / Math.Max(0.03, responseSeconds);
            var delta = Value - Target;
            var temp = Velocity + omega * delta;
            var factor = Math.Exp(-omega * dt);

            Value = Target + (delta + temp * dt) * factor;
            Velocity = (Velocity - omega * temp * dt) * factor;
        }

        if (IsSettled(valueTolerance, velocityTolerance))
        {
            Snap(Target);
            return true;
        }

        return false;
    }
}

/// <summary>
/// 纸墨风格纵向可折叠容器：由 <see cref="PaperSpring1D"/> 驱动高度揭示、透明度与微位移，
/// 支持随时打断折返；收起收敛后同步置 <c>IsVisible = false</c>，防止隐藏控件残留在键盘焦点链里；
/// 开启系统「减弱动效」时 0ms 直接落位（零中间帧）。
/// </summary>
internal sealed class PaperSectionReveal : Decorator
{
    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<PaperSectionReveal, bool>(nameof(IsExpanded), defaultValue: true);

    public static readonly StyledProperty<double> ResponseSecondsProperty =
        AvaloniaProperty.Register<PaperSectionReveal, double>(nameof(ResponseSeconds), defaultValue: 0.18);

    public static readonly StyledProperty<double> SlideOffsetProperty =
        AvaloniaProperty.Register<PaperSectionReveal, double>(nameof(SlideOffset), defaultValue: 5.0);

    public static readonly StyledProperty<bool> AnimateOnAttachProperty =
        AvaloniaProperty.Register<PaperSectionReveal, bool>(nameof(AnimateOnAttach));

    private const double FrameIntervalSeconds = 1.0 / 60.0;

    private PaperSpring1D _spring = new(1);
    private double _contentHeight;
    private DispatcherTimer? _timer;
    private Stopwatch? _clock;
    private double _lastTimestamp;
    private bool _attachedOnce;

    public PaperSectionReveal()
    {
        ClipToBounds = true;
    }

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double ResponseSeconds
    {
        get => GetValue(ResponseSecondsProperty);
        set => SetValue(ResponseSecondsProperty, value);
    }

    public double SlideOffset
    {
        get => GetValue(SlideOffsetProperty);
        set => SetValue(SlideOffsetProperty, value);
    }

    public bool AnimateOnAttach
    {
        get => GetValue(AnimateOnAttachProperty);
        set => SetValue(AnimateOnAttachProperty, value);
    }

    public double Progress => Math.Clamp(_spring.Value, 0, 1);

    public double SpringVelocity => _spring.Velocity;

    public bool IsRevealRunning => _timer?.IsEnabled == true;

    public double ContentHeight => _contentHeight;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (AnimateOnAttach && !_attachedOnce && IsExpanded && !MotionPreference.ReduceMotion)
        {
            _attachedOnce = true;
            _spring.Snap(0);
            IsVisible = true;
            ApplyVisualState(0);
            Dispatcher.UIThread.Post(() =>
            {
                if (VisualRoot is not null && IsExpanded)
                    AnimateTo(expanded: true);
            }, DispatcherPriority.Render);
            return;
        }

        _attachedOnce = true;
        var p = IsExpanded ? 1.0 : 0.0;
        _spring.Snap(p);
        IsVisible = IsExpanded;
        ApplyVisualState(p);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        var p = IsExpanded ? 1.0 : 0.0;
        _spring.Snap(p);
        IsVisible = IsExpanded;
        ApplyVisualState(p);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsExpandedProperty)
            AnimateTo(change.GetNewValue<bool>());
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var child = Child;
        if (child is null) return default;

        child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        _contentHeight = child.DesiredSize.Height;

        var width = double.IsInfinity(availableSize.Width) ? child.DesiredSize.Width : availableSize.Width;
        return new Size(width, Math.Max(0, _contentHeight * Progress));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            var p = Progress;
            var slide = MotionPreference.ReduceMotion ? 0 : Math.Max(0, SlideOffset);
            var offsetY = p >= 0.999 ? 0 : -slide * (1.0 - p);
            child.Arrange(new Rect(0, offsetY, finalSize.Width, _contentHeight));
        }

        return finalSize;
    }

    private void AnimateTo(bool expanded)
    {
        var target = expanded ? 1.0 : 0.0;

        if (MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopTimer();
            _spring.Snap(target);
            IsVisible = expanded;
            ApplyVisualState(target);
            return;
        }

        _spring.Target = target;
        if (Math.Abs(_spring.Value - target) < 0.0005 && Math.Abs(_spring.Velocity) < 0.01 && _timer?.IsEnabled != true)
        {
            IsVisible = expanded;
            ApplyVisualState(target);
            return;
        }

        if (expanded)
            IsVisible = true;

        EnsureTimer();
    }

    private void EnsureTimer()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameIntervalSeconds) };
            _timer.Tick += OnTick;
            _clock = Stopwatch.StartNew();
        }

        if (!_timer.IsEnabled)
        {
            _lastTimestamp = _clock!.Elapsed.TotalSeconds;
            _timer.Start();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_clock is null || VisualRoot is null)
        {
            StopTimer();
            var pSnap = IsExpanded ? 1.0 : 0.0;
            _spring.Snap(pSnap);
            IsVisible = IsExpanded;
            ApplyVisualState(pSnap);
            return;
        }

        if (MotionPreference.ReduceMotion)
        {
            StopTimer();
            var pSnap = IsExpanded ? 1.0 : 0.0;
            _spring.Snap(pSnap);
            IsVisible = IsExpanded;
            ApplyVisualState(pSnap);
            return;
        }

        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _lastTimestamp, 1.0 / 120.0, 1.0 / 24.0);
        _lastTimestamp = now;

        var settled = _spring.Step(dt, ResponseSeconds);
        var p = Progress;
        ApplyVisualState(p);

        if (!settled) return;

        StopTimer();
        if (_spring.Target <= 0.5)
            IsVisible = false;
    }

    private void ApplyVisualState(double progress)
    {
        Opacity = Math.Clamp(progress, 0, 1);
        IsHitTestVisible = progress > 0.15;
        InvalidateMeasure();
    }

    private void StopTimer() => _timer?.Stop();
}

/// <summary>
/// 纸墨动效合成器助手：仅驱动 <see cref="Visual.Opacity"/> 与封装容器上的
/// <see cref="TranslateTransform"/> / <see cref="ScaleTransform"/>（严禁直接作用在已占用 RenderTransform 的 Button 上），
/// 以及单次脉冲高亮与平滑滚动。开启减弱动效时全部 0ms 直接归位，脱离可视树自动停表归位。
/// </summary>
internal static class PaperEntrance
{
    private const double FrameIntervalSeconds = 1.0 / 60.0;

    private static readonly ConditionalWeakTable<Control, MotionState> MotionStates = new();
    private static readonly ConditionalWeakTable<Border, HighlightState> HighlightStates = new();
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> ScrollStates = new();
    private static readonly ConditionalWeakTable<Control, CascadeState> CascadeStates = new();

    private sealed class MotionState
    {
        public readonly ScaleTransform Scale = new(1, 1);
        public readonly TranslateTransform Translate = new(0, 0);
        public readonly TransformGroup Transform = new();
        public PaperSpring1D OpacitySpring = new(1);
        public PaperSpring1D OffsetXSpring = new(0);
        public PaperSpring1D OffsetYSpring = new(0);
        public PaperSpring1D ScaleSpring = new(1);
        public double ResponseSeconds = 0.15;
        public bool DriveTransform = true;
        public Action? ExitCompleted;
        public DispatcherTimer? Timer;
        public Stopwatch? Clock;
        public double LastTimestamp;
        public bool DetachedHooked;

        public MotionState()
        {
            Transform.Children.Add(Scale);
            Transform.Children.Add(Translate);
        }
    }

    private sealed class HighlightState
    {
        public Color FlashFill;
        public IBrush? SettleFill;
        public Color? FlashBorder;
        public IBrush? SettleBorder;
        public bool RestoreBorder;
        public double DurationMs;
        public DispatcherTimer? Timer;
        public Stopwatch? Clock;
        public bool DetachedHooked;
    }

    private sealed class ScrollState
    {
        public PaperSpring1D OffsetX = new(0);
        public PaperSpring1D OffsetY = new(0);
        public Vector LastAppliedOffset;
        public double ResponseSeconds = 0.16;
        public DispatcherTimer? Timer;
        public Stopwatch? Clock;
        public double LastTimestamp;
        public bool DetachedHooked;
    }

    private sealed class CascadeEntry
    {
        public required Control Target;
        public double DelaySeconds;
        public double FromX;
        public double FromY;
        public bool HadLocalOpacity;
        public double PrevOpacity;
        public bool HadLocalTransform;
        public TranslateTransform? Translate;
        public bool Settled;
    }

    private sealed class CascadeState
    {
        public readonly List<CascadeEntry> Entries = [];
        public double DurationSeconds = 0.50;
        public int Generation;
        public bool ContainerHiddenForPending;
        public bool ContainerHadLocalOpacity;
        public double ContainerPrevOpacity = 1.0;
        public DispatcherTimer? Timer;
        public Stopwatch? Clock;
        public bool DetachedHooked;
    }

    /// <summary>标签页、步骤或视图切换时的方向性轻滑淡入（仅驱动 Opacity 与 TranslateTransform）。</summary>
    public static void RunSlideFade(
        Control? target,
        double fromX,
        double fromY,
        double responseSeconds = 0.15)
    {
        if (target is null) return;
        RunComposite(target, fromX, fromY, fromScale: 1.0, responseSeconds, driveTransform: true);
    }

    /// <summary>
    /// 交错滑入级联入场（1:1 复刻 Luminalium 设置左侧栏动效：
    /// <c>opacity 0→1</c> + <c>translateX(-20px→0)</c>，每项 500ms <c>cubic-bezier(0.16, 1, 0.3, 1)</c>，
    /// 逐项错峰 40ms，最多交错前 15 项）：
    /// <list type="bullet">
    /// <item>自动在 <see cref="DispatcherPriority.Render"/>（首帧绘制前）收集可见区块与已实现条目，
    /// 彻底解决 ViewModel 先发 Tab/Section 变更、后发 <c>IsVisible</c> 绑定变更导致的跳过问题，且同步零闪烁；</item>
    /// <item>单一 60fps 定时器与 <see cref="Stopwatch"/> 驱动整组级联，跳过虚拟化长列表；</item>
    /// <item>落位、卸载或中途切换时自动 <c>ClearValue</c> 还原控件本地属性，不破坏按钮按压/禁用样式；</item>
    /// <item>系统开启「减弱动效」（<see cref="MotionPreference.ReduceMotion"/>）时 0ms 直接落位。</item>
    /// </list>
    /// </summary>
    public static void RunStaggeredCascade(
        Control? container,
        double fromX = -20,
        double fromY = 0,
        double staggerMs = 40,
        double durationMs = 500,
        int maxStaggerItems = 15)
    {
        if (container is null) return;

        var state = CascadeStates.GetOrCreateValue(container);
        if (!state.DetachedHooked)
        {
            state.DetachedHooked = true;
            container.DetachedFromVisualTree += (_, _) => CancelCascade(container);
        }

        StopAndRestoreCascade(container, state);

        if (MotionStates.TryGetValue(container, out var existingMotion))
        {
            existingMotion.Timer?.Stop();
            existingMotion.ExitCompleted = null;
            SnapRest(container, existingMotion, opacity: 1.0);
        }

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(container) is null)
            return;

        var generation = ++state.Generation;

        // 同步先把容器隐至 0（防止 IsVisible 刚翻 true 到 Render 回调前闪现一帧），
        // 在 Render 回调开始逐项动画前立刻恢复容器自身 Opacity。
        var containerBaseOpacity = container.GetBaseValue(Visual.OpacityProperty);
        state.ContainerHadLocalOpacity = containerBaseOpacity.HasValue;
        state.ContainerPrevOpacity = containerBaseOpacity.HasValue ? containerBaseOpacity.Value : container.Opacity;
        state.ContainerHiddenForPending = true;
        container.Opacity = 0.0;

        Dispatcher.UIThread.Post(() =>
        {
            if (state.Generation != generation)
                return;

            RestorePendingContainerOpacity(container, state);

            if (MotionPreference.ReduceMotion
                || TopLevel.GetTopLevel(container) is null
                || !container.IsVisible)
            {
                return;
            }

            // 确保首次切入的标签页 / 侧栏内的非虚拟化 ItemsControl 已完成模板与容器实例化。
            container.UpdateLayout();

            var maxItems = Math.Clamp(maxStaggerItems, 1, 20);
            var targets = new List<Control>(maxItems);
            var seen = new HashSet<Control>();
            CollectCascadeTargets(container, targets, seen, maxItems);
            if (targets.Count == 0)
                return;

            state.DurationSeconds = Math.Max(0.12, durationMs / 1000.0);
            var stepSec = Math.Max(0, staggerMs) / 1000.0;

            for (var i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                var baseOpacity = t.GetBaseValue(Visual.OpacityProperty);
                var hadLocalOpacity = baseOpacity.HasValue;
                var prevOpacity = hadLocalOpacity ? baseOpacity.Value : t.Opacity;
                var hadLocalTransform = t.GetBaseValue(Visual.RenderTransformProperty).HasValue;
                TranslateTransform? translate = null;
                if (!hadLocalTransform)
                {
                    translate = new TranslateTransform(fromX, fromY);
                    t.RenderTransform = translate;
                }

                t.Opacity = 0.0;

                state.Entries.Add(new CascadeEntry
                {
                    Target = t,
                    DelaySeconds = i * stepSec,
                    FromX = fromX,
                    FromY = fromY,
                    HadLocalOpacity = hadLocalOpacity,
                    PrevOpacity = prevOpacity,
                    HadLocalTransform = hadLocalTransform,
                    Translate = translate,
                    Settled = false,
                });
            }

            if (state.Timer is null)
            {
                state.Clock = Stopwatch.StartNew();
                state.Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameIntervalSeconds) };
                state.Timer.Tick += (_, _) => OnCascadeTick(container, state);
            }

            state.Clock!.Restart();
            if (!state.Timer.IsEnabled)
                state.Timer.Start();
        }, DispatcherPriority.Render);
    }

    /// <summary>取消容器上正在进行或待启动的交错级联入场，并立刻还原容器与全部子项属性。</summary>
    public static void CancelCascade(Control? container)
    {
        if (container is null) return;
        if (!CascadeStates.TryGetValue(container, out var state)) return;
        StopAndRestoreCascade(container, state);
    }

    /// <summary>精确计算 CSS <c>cubic-bezier(x1, y1, x2, y2)</c> 缓动曲线（默认 <c>(0.16, 1, 0.3, 1)</c>）。</summary>
    internal static double EvaluateCubicBezier(
        double t,
        double x1 = 0.16,
        double y1 = 1.0,
        double x2 = 0.3,
        double y2 = 1.0)
    {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;

        var cx = 3.0 * x1;
        var bx = 3.0 * (x2 - x1) - cx;
        var ax = 1.0 - cx - bx;

        var cy = 3.0 * y1;
        var by = 3.0 * (y2 - y1) - cy;
        var ay = 1.0 - cy - by;

        var u = t;
        for (var i = 0; i < 6; i++)
        {
            var x = ((ax * u + bx) * u + cx) * u - t;
            if (Math.Abs(x) < 1e-6) break;
            var dx = (3.0 * ax * u + 2.0 * bx) * u + cx;
            if (Math.Abs(dx) < 1e-6) break;
            u = Math.Clamp(u - x / dx, 0.0, 1.0);
        }

        // 若切线过平，用二分法兜底保证单调精确。
        var check = ((ax * u + bx) * u + cx) * u - t;
        if (Math.Abs(check) > 1e-5)
        {
            var lo = 0.0;
            var hi = 1.0;
            u = t;
            for (var i = 0; i < 16; i++)
            {
                var x = ((ax * u + bx) * u + cx) * u;
                if (x < t) lo = u;
                else hi = u;
                u = 0.5 * (lo + hi);
            }
        }

        return Math.Clamp(((ay * u + by) * u + cy) * u, 0.0, 1.0);
    }

    /// <summary>浮层、弹窗卡片或胶囊提示的轻柔入场（scale 从 0.96–0.98 落位，无过冲）。</summary>
    public static void RunPopIn(
        Control? target,
        double fromScale = 0.96,
        double fromX = 0,
        double fromY = 6,
        double responseSeconds = 0.15)
    {
        if (target is null) return;
        RunComposite(target, fromX, fromY, fromScale, responseSeconds, driveTransform: true);
    }

    /// <summary>浮层快速对称退场，期间若再次调用 RunPopIn 会平滑接续反向。</summary>
    public static void RunPopOut(
        Control? target,
        double toScale = 0.97,
        double toY = 4,
        double responseSeconds = 0.11,
        Action? onCompleted = null)
    {
        if (target is null)
        {
            onCompleted?.Invoke();
            return;
        }

        var state = MotionStates.GetOrCreateValue(target);
        EnsureDetachedHook(target, state);

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            state.Timer?.Stop();
            state.ExitCompleted = null;
            SnapRest(target, state, opacity: 1.0);
            onCompleted?.Invoke();
            return;
        }

        state.DriveTransform = true;
        state.ResponseSeconds = Math.Max(0.05, responseSeconds);
        state.ExitCompleted = onCompleted;

        var isIdle = state.Timer?.IsEnabled != true;
        if (isIdle)
        {
            state.OpacitySpring = new PaperSpring1D(Math.Clamp(target.Opacity, 0, 1));
            state.OffsetXSpring = new PaperSpring1D(0);
            state.OffsetYSpring = new PaperSpring1D(0);
            state.ScaleSpring = new PaperSpring1D(1);
        }

        state.OpacitySpring.Target = 0.0;
        state.OffsetXSpring.Target = 0.0;
        state.OffsetYSpring.Target = toY;
        state.ScaleSpring.Target = toScale;

        ApplyMotion(target, state);
        StartMotionTimer(target, state);
    }

    /// <summary>单张位图异步到达或翻页后的柔和透明度落位，不触碰 RenderTransform。</summary>
    public static void RunSoftFade(
        Control? target,
        double fromOpacity = 0.72,
        double responseSeconds = 0.13)
    {
        if (target is null) return;

        var state = MotionStates.GetOrCreateValue(target);
        EnsureDetachedHook(target, state);
        state.ExitCompleted = null;

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            state.Timer?.Stop();
            state.OpacitySpring.Snap(1.0);
            target.Opacity = 1.0;
            return;
        }

        state.DriveTransform = false;
        state.ResponseSeconds = Math.Max(0.05, responseSeconds);
        var clamped = Math.Clamp(fromOpacity, 0, 1);
        if (state.Timer?.IsEnabled != true)
            state.OpacitySpring = new PaperSpring1D(clamped) { Target = 1.0 };
        else
        {
            state.OpacitySpring.Value = Math.Min(state.OpacitySpring.Value, clamped);
            state.OpacitySpring.Target = 1.0;
        }

        target.Opacity = Math.Clamp(state.OpacitySpring.Value, 0, 1);
        StartMotionTimer(target, state);
    }

    /// <summary>一次性陶土色柔光脉冲（用于冲突格跳转或分工行定位），结束后恢复底色与边框。</summary>
    public static void PulseHighlight(
        Border? target,
        Color flashFill,
        IBrush? settleFill,
        Color? flashBorder = null,
        IBrush? settleBorder = null,
        double durationMs = 520)
    {
        if (target is null) return;

        var state = HighlightStates.GetOrCreateValue(target);
        if (!state.DetachedHooked)
        {
            state.DetachedHooked = true;
            target.DetachedFromVisualTree += (_, _) => CancelHighlight(target);
        }

        state.Timer?.Stop();

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            if (settleFill is not null)
                target.Background = settleFill;
            else
                target.ClearValue(Border.BackgroundProperty);
            if (flashBorder.HasValue)
            {
                if (settleBorder is not null)
                    target.BorderBrush = settleBorder;
                else
                    target.ClearValue(Border.BorderBrushProperty);
            }
            return;
        }

        state.FlashFill = flashFill;
        state.SettleFill = settleFill;
        state.FlashBorder = flashBorder;
        state.SettleBorder = settleBorder;
        state.RestoreBorder = flashBorder.HasValue;
        state.DurationMs = Math.Max(120, durationMs);

        if (state.Timer is null)
        {
            state.Clock = Stopwatch.StartNew();
            state.Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameIntervalSeconds) };
            state.Timer.Tick += (_, _) => OnHighlightTick(target, state);
        }

        state.Clock!.Restart();
        target.Background = new ImmutableSolidColorBrush(flashFill);
        if (flashBorder.HasValue)
            target.BorderBrush = new ImmutableSolidColorBrush(flashBorder.Value);
        state.Timer.Start();
    }

    /// <summary>取消正在进行的高亮脉冲并立刻恢复结算画刷，避免选区/悬停快照读取到中间色。</summary>
    public static void CancelHighlight(Border? target)
    {
        if (target is null) return;
        if (!HighlightStates.TryGetValue(target, out var state)) return;

        var wasRunning = state.Timer?.IsEnabled == true;
        state.Timer?.Stop();
        if (!wasRunning) return;

        RestoreHighlightBrushes(target, state);
    }

    private static void RestoreHighlightBrushes(Border target, HighlightState state)
    {
        if (state.SettleFill is not null)
            target.Background = state.SettleFill;
        else
            target.ClearValue(Border.BackgroundProperty);

        if (state.RestoreBorder)
        {
            if (state.SettleBorder is not null)
                target.BorderBrush = state.SettleBorder;
            else
                target.ClearValue(Border.BorderBrushProperty);
        }
    }

    /// <summary>临界阻尼平滑滚动；检测到用户手动滚轮或外部改写偏移时立刻停表让权。</summary>
    public static void SmoothScrollTo(
        ScrollViewer? viewer,
        Vector targetOffset,
        double responseSeconds = 0.16)
    {
        if (viewer is null) return;

        var state = ScrollStates.GetOrCreateValue(viewer);
        if (!state.DetachedHooked)
        {
            state.DetachedHooked = true;
            viewer.DetachedFromVisualTree += (_, _) => state.Timer?.Stop();
        }

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(viewer) is null)
        {
            state.Timer?.Stop();
            viewer.Offset = targetOffset;
            state.LastAppliedOffset = targetOffset;
            return;
        }

        var current = viewer.Offset;
        if ((current - targetOffset).Length < 1.0)
        {
            state.Timer?.Stop();
            viewer.Offset = targetOffset;
            state.LastAppliedOffset = targetOffset;
            return;
        }

        state.ResponseSeconds = Math.Max(0.05, responseSeconds);
        if (state.Timer?.IsEnabled != true)
        {
            state.OffsetX = new PaperSpring1D(current.X) { Target = targetOffset.X };
            state.OffsetY = new PaperSpring1D(current.Y) { Target = targetOffset.Y };
            state.LastAppliedOffset = current;
        }
        else
        {
            state.OffsetX.Target = targetOffset.X;
            state.OffsetY.Target = targetOffset.Y;
        }

        if (state.Timer is null)
        {
            state.Clock = Stopwatch.StartNew();
            state.Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameIntervalSeconds) };
            state.Timer.Tick += (_, _) => OnScrollTick(viewer, state);
        }

        if (!state.Timer.IsEnabled)
        {
            state.LastTimestamp = state.Clock!.Elapsed.TotalSeconds;
            state.Timer.Start();
        }
    }

    private static void RunComposite(
        Control target,
        double fromX,
        double fromY,
        double fromScale,
        double responseSeconds,
        bool driveTransform)
    {
        var state = MotionStates.GetOrCreateValue(target);
        EnsureDetachedHook(target, state);
        state.ExitCompleted = null;

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            state.Timer?.Stop();
            SnapRest(target, state, opacity: 1.0);
            return;
        }

        state.DriveTransform = driveTransform;
        state.ResponseSeconds = Math.Max(0.05, responseSeconds);
        var isIdle = state.Timer?.IsEnabled != true;

        if (isIdle)
        {
            state.OpacitySpring = new PaperSpring1D(0) { Target = 1.0 };
            state.OffsetXSpring = new PaperSpring1D(fromX) { Target = 0.0 };
            state.OffsetYSpring = new PaperSpring1D(fromY) { Target = 0.0 };
            state.ScaleSpring = new PaperSpring1D(fromScale) { Target = 1.0 };
        }
        else
        {
            state.OpacitySpring.Target = 1.0;
            state.OffsetXSpring.Value = state.Translate.X + fromX * 0.35;
            state.OffsetXSpring.Target = 0.0;
            state.OffsetYSpring.Value = state.Translate.Y + fromY * 0.35;
            state.OffsetYSpring.Target = 0.0;
            state.ScaleSpring.Target = 1.0;
        }

        ApplyMotion(target, state);
        StartMotionTimer(target, state);
    }

    private static void EnsureDetachedHook(Control target, MotionState state)
    {
        if (state.DetachedHooked) return;
        state.DetachedHooked = true;
        target.DetachedFromVisualTree += (_, _) =>
        {
            state.Timer?.Stop();
            state.ExitCompleted = null;
            SnapRest(target, state, opacity: 1.0);
        };
    }

    private static void SnapRest(Control target, MotionState state, double opacity)
    {
        state.OpacitySpring.Snap(opacity);
        state.OffsetXSpring.Snap(0);
        state.OffsetYSpring.Snap(0);
        state.ScaleSpring.Snap(1.0);
        target.Opacity = opacity;
        if (state.DriveTransform)
        {
            state.Translate.X = 0;
            state.Translate.Y = 0;
            state.Scale.ScaleX = 1.0;
            state.Scale.ScaleY = 1.0;
        }
    }

    private static void StartMotionTimer(Control target, MotionState state)
    {
        if (state.Timer is null)
        {
            state.Clock = Stopwatch.StartNew();
            state.Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameIntervalSeconds) };
            state.Timer.Tick += (_, _) => OnMotionTick(target, state);
        }

        if (!state.Timer.IsEnabled)
        {
            state.LastTimestamp = state.Clock!.Elapsed.TotalSeconds;
            state.Timer.Start();
        }
    }

    private static void OnMotionTick(Control target, MotionState state)
    {
        if (TopLevel.GetTopLevel(target) is null || state.Clock is null || MotionPreference.ReduceMotion)
        {
            state.Timer?.Stop();
            var exit = state.ExitCompleted;
            state.ExitCompleted = null;
            SnapRest(target, state, opacity: 1.0);
            exit?.Invoke();
            return;
        }

        var now = state.Clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - state.LastTimestamp, 1.0 / 120.0, 1.0 / 24.0);
        state.LastTimestamp = now;

        var doneOpacity = state.OpacitySpring.Step(dt, state.ResponseSeconds, 0.005, 0.02);
        var doneX = !state.DriveTransform || state.OffsetXSpring.Step(dt, state.ResponseSeconds, 0.05, 0.25);
        var doneY = !state.DriveTransform || state.OffsetYSpring.Step(dt, state.ResponseSeconds, 0.05, 0.25);
        var doneScale = !state.DriveTransform || state.ScaleSpring.Step(dt, state.ResponseSeconds, 0.001, 0.005);

        ApplyMotion(target, state);

        if (doneOpacity && doneX && doneY && doneScale)
        {
            state.Timer?.Stop();
            var exit = state.ExitCompleted;
            state.ExitCompleted = null;
            exit?.Invoke();
            if (exit is not null && !target.IsVisible)
                SnapRest(target, state, opacity: 1.0);
        }
    }

    private static void ApplyMotion(Control target, MotionState state)
    {
        target.Opacity = Math.Clamp(state.OpacitySpring.Value, 0, 1);
        if (!state.DriveTransform) return;

        state.Translate.X = state.OffsetXSpring.Value;
        state.Translate.Y = state.OffsetYSpring.Value;
        state.Scale.ScaleX = state.ScaleSpring.Value;
        state.Scale.ScaleY = state.ScaleSpring.Value;
        if (!ReferenceEquals(target.RenderTransform, state.Transform))
            target.RenderTransform = state.Transform;
    }

    private static void OnHighlightTick(Border target, HighlightState state)
    {
        if (TopLevel.GetTopLevel(target) is null || state.Clock is null || MotionPreference.ReduceMotion)
        {
            CancelHighlight(target);
            return;
        }

        var progress = Math.Clamp(state.Clock.Elapsed.TotalMilliseconds / state.DurationMs, 0, 1);
        if (progress >= 1.0)
        {
            state.Timer?.Stop();
            RestoreHighlightBrushes(target, state);
            return;
        }

        var eased = 1.0 - Math.Pow(1.0 - progress, 3);
        var settleBgColor = (state.SettleFill as ISolidColorBrush)?.Color ?? Color.FromArgb(0, state.FlashFill.R, state.FlashFill.G, state.FlashFill.B);
        target.Background = new ImmutableSolidColorBrush(LerpColor(state.FlashFill, settleBgColor, eased));

        if (state.FlashBorder is Color fb)
        {
            var settleBorderColor = (state.SettleBorder as ISolidColorBrush)?.Color ?? Color.FromArgb(0, fb.R, fb.G, fb.B);
            target.BorderBrush = new ImmutableSolidColorBrush(LerpColor(fb, settleBorderColor, eased));
        }
    }

    private static void OnScrollTick(ScrollViewer viewer, ScrollState state)
    {
        if (TopLevel.GetTopLevel(viewer) is null || state.Clock is null || MotionPreference.ReduceMotion)
        {
            state.Timer?.Stop();
            return;
        }

        // 若用户拖动滚动条或使用滚轮改写了 Offset，立即让权，不和用户抢滚动条。
        if ((viewer.Offset - state.LastAppliedOffset).Length > 2.0)
        {
            state.Timer?.Stop();
            return;
        }

        var now = state.Clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - state.LastTimestamp, 1.0 / 120.0, 1.0 / 24.0);
        state.LastTimestamp = now;

        var doneX = state.OffsetX.Step(dt, state.ResponseSeconds, 0.5, 2.0);
        var doneY = state.OffsetY.Step(dt, state.ResponseSeconds, 0.5, 2.0);

        var next = new Vector(state.OffsetX.Value, state.OffsetY.Value);
        state.LastAppliedOffset = next;
        viewer.Offset = next;

        if (doneX && doneY)
            state.Timer?.Stop();
    }

    private static void OnCascadeTick(Control container, CascadeState state)
    {
        if (TopLevel.GetTopLevel(container) is null || state.Clock is null || MotionPreference.ReduceMotion)
        {
            StopAndRestoreCascade(container, state);
            return;
        }

        var elapsed = state.Clock.Elapsed.TotalSeconds;
        var duration = state.DurationSeconds;

        var allSettled = true;
        for (var i = 0; i < state.Entries.Count; i++)
        {
            var entry = state.Entries[i];
            if (entry.Settled) continue;

            var localElapsed = elapsed - entry.DelaySeconds;
            if (localElapsed <= 0.0)
            {
                allSettled = false;
                continue;
            }

            if (localElapsed >= duration)
            {
                entry.Settled = true;
                RestoreCascadeEntry(entry);
            }
            else
            {
                var eased = EvaluateCubicBezier(localElapsed / duration, 0.16, 1.0, 0.3, 1.0);
                var remain = 1.0 - eased;
                entry.Target.Opacity = entry.HadLocalOpacity
                    ? entry.PrevOpacity * eased
                    : eased;
                if (entry.Translate is { } tr)
                {
                    tr.X = entry.FromX * remain;
                    tr.Y = entry.FromY * remain;
                }
                allSettled = false;
            }
        }

        if (allSettled)
        {
            state.Timer?.Stop();
            state.Entries.Clear();
        }
    }

    private static void RestorePendingContainerOpacity(Control container, CascadeState state)
    {
        if (!state.ContainerHiddenForPending) return;
        state.ContainerHiddenForPending = false;
        if (state.ContainerHadLocalOpacity)
            container.Opacity = state.ContainerPrevOpacity;
        else
            container.ClearValue(Visual.OpacityProperty);
    }

    private static void StopAndRestoreCascade(Control container, CascadeState state)
    {
        state.Generation++;
        state.Timer?.Stop();
        RestorePendingContainerOpacity(container, state);
        for (var i = 0; i < state.Entries.Count; i++)
        {
            if (!state.Entries[i].Settled)
                RestoreCascadeEntry(state.Entries[i]);
        }
        state.Entries.Clear();
    }

    private static void RestoreCascadeEntry(CascadeEntry entry)
    {
        if (entry.HadLocalOpacity)
            entry.Target.Opacity = entry.PrevOpacity;
        else
            entry.Target.ClearValue(Visual.OpacityProperty);

        if (!entry.HadLocalTransform)
            entry.Target.ClearValue(Visual.RenderTransformProperty);
    }

    private static void CollectCascadeTargets(Control root, List<Control> results, HashSet<Control> seen, int maxTargets)
    {
        void AddAtomic(Control c)
        {
            if (results.Count >= maxTargets || !c.IsVisible) return;
            if (c is PaperSectionReveal { IsExpanded: false }) return;
            if (seen.Add(c)) results.Add(c);
        }

        void CollectFrom(Control node, int depth)
        {
            if (results.Count >= maxTargets || !node.IsVisible) return;
            if (node is PaperSectionReveal { IsExpanded: false }) return;

            if (depth > 5)
            {
                AddAtomic(node);
                return;
            }

            if (node is ScrollViewer { Content: Control svContent })
            {
                CollectFrom(svContent, depth + 1);
                return;
            }

            if (node is UserControl { Content: Control ucContent })
            {
                CollectFrom(ucContent, depth + 1);
                return;
            }

            if (node is Decorator decorator
                && (ReferenceEquals(node, root) || node is Border { Background: null, BorderBrush: null }))
            {
                if (decorator.Child is Control decChild)
                    CollectFrom(decChild, depth + 1);
                return;
            }

            if (node is ItemsControl ic)
            {
                if (node is not SelectingItemsControl
                    && ic.ItemsPanelRoot is { } panelRoot
                    && panelRoot is not VirtualizingPanel
                    && panelRoot.Children.Count > 0)
                {
                    foreach (var item in panelRoot.Children)
                    {
                        if (results.Count >= maxTargets) break;
                        if (item is Control itemCtrl && itemCtrl.IsVisible)
                            AddAtomic(itemCtrl);
                    }
                    return;
                }

                AddAtomic(node);
                return;
            }

            if (node is Panel panel)
            {
                var visibleChildren = new List<Control>();
                foreach (var child in panel.Children)
                {
                    if (child is not Control c || !c.IsVisible) continue;
                    if (c is PaperSectionReveal { IsExpanded: false }) continue;
                    visibleChildren.Add(c);
                }

                if (visibleChildren.Count == 0)
                    return;

                if (visibleChildren.Count == 1
                    && visibleChildren[0] is Panel or ScrollViewer or UserControl or ItemsControl or Border { Background: null, BorderBrush: null })
                {
                    CollectFrom(visibleChildren[0], depth + 1);
                    return;
                }

                foreach (var c in visibleChildren)
                {
                    if (results.Count >= maxTargets) break;
                    if (IsListHostWrapper(c) || IsTransparentVerticalItemGroup(c))
                        CollectFrom(c, depth + 1);
                    else
                        AddAtomic(c);
                }
                return;
            }

            AddAtomic(node);
        }

        CollectFrom(root, 0);

        if (results.Count == 0 && root.IsVisible)
            AddAtomic(root);
    }

    private static bool IsListHostWrapper(Control control)
    {
        if (control is ScrollViewer) return true;
        if (control is not Panel panel || panel.Background is not null) return false;
        foreach (var child in panel.Children)
        {
            if (child is ScrollViewer or ItemsControl)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 识别透明纵向导航/卡片分组栈（例如侧栏分组里的按钮组、工作台板块栈），
    /// 展开其子项逐条级联；若包含输入框/下拉框/滑杆/复选框等表单字段则保持整组原子移动，不拆散标签与控件。
    /// </summary>
    private static bool IsTransparentVerticalItemGroup(Control control)
    {
        if (control is not StackPanel { Background: null, Orientation: Avalonia.Layout.Orientation.Vertical } sp)
            return false;

        var visibleCount = 0;
        var hasStructuredChild = false;
        foreach (var child in sp.Children)
        {
            if (child is not Control c || !c.IsVisible) continue;
            if (c is TextBox or ComboBox or NumericUpDown or Slider or CheckBox or DatePicker or ToggleSwitch)
                return false;
            visibleCount++;
            if (c is Button or Border or Panel or ItemsControl or ScrollViewer or UserControl)
                hasStructuredChild = true;
        }

        return visibleCount >= 2 && hasStructuredChild;
    }

    private static Color LerpColor(Color from, Color to, double t)
    {
        static byte LerpByte(byte a, byte b, double k) =>
            (byte)Math.Clamp(Math.Round(a + (b - a) * k), 0, 255);

        return Color.FromArgb(
            LerpByte(from.A, to.A, t),
            LerpByte(from.R, to.R, t),
            LerpByte(from.G, to.G, t),
            LerpByte(from.B, to.B, t));
    }
}
