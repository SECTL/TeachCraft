using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace TeachCraft.App.Agent;

/// <summary>
/// 临界阻尼单轴物理弹簧（ζ = 1.0），用于知微 Agent 的抽屉收放、手风琴展开与浮层入场。
/// 解析闭式积分保证任意帧率下无超调且数值稳定；中途反转目标时保留当前位置与实时速度，无硬切感。
/// </summary>
public struct AgentSpring1D
{
    public double Value;
    public double Velocity;
    public double Target;

    public AgentSpring1D(double initial)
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

/// <summary>抽屉/折叠区域的物理锚定方向，进入与退出始终沿同一条对称路径。</summary>
public enum AgentRevealEdge
{
    Top,
    Left,
    Right,
}

/// <summary>
/// 由 <see cref="AgentSpring1D"/> 驱动的可打断展开容器基类：
/// 收起完成后同步置 <c>IsVisible = false</c>，避免隐藏控件残留在 Tab 键盘焦点链里；
/// 减弱动效或脱离可视树时 0ms 直接落位，不做平移动效。
/// </summary>
public abstract class AgentSpringRevealBase : Decorator
{
    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<AgentSpringRevealBase, bool>(nameof(IsExpanded), defaultValue: true);

    public static readonly StyledProperty<double> ResponseSecondsProperty =
        AvaloniaProperty.Register<AgentSpringRevealBase, double>(nameof(ResponseSeconds), defaultValue: 0.19);

    public static readonly StyledProperty<bool> AnimateOnAttachProperty =
        AvaloniaProperty.Register<AgentSpringRevealBase, bool>(nameof(AnimateOnAttach));

    private const double FrameIntervalSeconds = 1.0 / 60.0;

    private AgentSpring1D _spring = new(1);
    private DispatcherTimer? _timer;
    private Stopwatch? _clock;
    private double _lastTimestamp;
    private bool _attachedOnce;

    protected AgentSpringRevealBase()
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

    public bool AnimateOnAttach
    {
        get => GetValue(AnimateOnAttachProperty);
        set => SetValue(AnimateOnAttachProperty, value);
    }

    /// <summary>当前视觉进度（0 = 收起，1 = 完全展开）。</summary>
    public double Progress => Math.Clamp(_spring.Value, 0, 1);

    /// <summary>当前物理速度（可用于测试连续反转）。</summary>
    public double SpringVelocity => _spring.Velocity;

    /// <summary>是否仍在逐帧推进中。</summary>
    public bool IsRevealRunning => _timer?.IsEnabled == true;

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

    private void AnimateTo(bool expanded)
    {
        var target = expanded ? 1.0 : 0.0;

        if (VisualRoot is null || MotionPreference.ReduceMotion)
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
        if (_clock is null || VisualRoot is null || MotionPreference.ReduceMotion)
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

    protected virtual void ApplyVisualState(double progress)
    {
        Opacity = Math.Clamp(progress, 0, 1);
        IsHitTestVisible = progress > 0.15;
        InvalidateMeasure();
    }

    private void StopTimer() => _timer?.Stop();
}

/// <summary>
/// 左右栏抽屉收放容器：以完整 <see cref="TargetWidth"/> 测量与排版内部内容，防止动画过程中文本反复折行，
/// 并让分界线沿着所属边（左栏向左、右栏向右）物理滑出/滑入，支持任意时刻打断反转。
/// </summary>
public sealed class AgentSidebarReveal : AgentSpringRevealBase
{
    public static readonly StyledProperty<double> TargetWidthProperty =
        AvaloniaProperty.Register<AgentSidebarReveal, double>(nameof(TargetWidth), defaultValue: 252);

    public static readonly StyledProperty<AgentRevealEdge> EdgeProperty =
        AvaloniaProperty.Register<AgentSidebarReveal, AgentRevealEdge>(nameof(Edge), defaultValue: AgentRevealEdge.Left);

    public AgentSidebarReveal()
    {
        ResponseSeconds = 0.21;
    }

    public double TargetWidth
    {
        get => GetValue(TargetWidthProperty);
        set => SetValue(TargetWidthProperty, value);
    }

    public AgentRevealEdge Edge
    {
        get => GetValue(EdgeProperty);
        set => SetValue(EdgeProperty, value);
    }

    protected override void ApplyVisualState(double progress)
    {
        // 在最后 8% 提前淡隐，收起尾帧不留硬边细缝。
        Opacity = Math.Clamp((progress - 0.08) / 0.92, 0, 1);
        IsHitTestVisible = progress > 0.2;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var child = Child;
        var targetWidth = Math.Max(0, TargetWidth);
        if (child is null) return new Size(targetWidth * Progress, 0);

        child.Measure(new Size(targetWidth, availableSize.Height));
        var visibleWidth = Math.Max(0, targetWidth * Progress);
        return new Size(visibleWidth, child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            var targetWidth = Math.Max(0, TargetWidth);
            var offsetX = Edge == AgentRevealEdge.Left
                ? finalSize.Width - targetWidth
                : 0;
            child.Arrange(new Rect(offsetX, 0, targetWidth, finalSize.Height));
        }

        return finalSize;
    }
}

/// <summary>
/// 纵向可折叠区块（新增记忆表单、已归档抽屉、流程预览、待确认工具卡容器）：
/// 临界阻尼高度揭示 + 柔和位移 + 收起即禁用隐藏焦点，支持随时打断折返。
/// </summary>
public sealed class AgentSectionReveal : AgentSpringRevealBase
{
    public static readonly StyledProperty<double> SlideOffsetProperty =
        AvaloniaProperty.Register<AgentSectionReveal, double>(nameof(SlideOffset), defaultValue: 6.0);

    private double _contentHeight;

    public AgentSectionReveal()
    {
        ResponseSeconds = 0.19;
    }

    public double SlideOffset
    {
        get => GetValue(SlideOffsetProperty);
        set => SetValue(SlideOffsetProperty, value);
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
}

/// <summary>
/// 用于标签页/页面方向性切换与浮层/按钮微入场的零冲突合成器动画助手：
/// 仅驱动 <see cref="Visual.Opacity"/> 与封装宿主上的 <see cref="TranslateTransform"/> / <see cref="ScaleTransform"/>，
/// 中途打断时保留实时屏幕状态与速度，并在控件脱离可视树后自动停表释放。
/// </summary>
public static class AgentEntranceMotion
{
    private const double FrameIntervalSeconds = 1.0 / 60.0;

    private static readonly ConditionalWeakTable<Control, ActiveState> States = new();

    private sealed class ActiveState
    {
        public readonly ScaleTransform Scale = new(1, 1);
        public readonly TranslateTransform Translate = new(0, 0);
        public readonly TransformGroup Transform = new();
        public AgentSpring1D OpacitySpring = new(1);
        public AgentSpring1D OffsetXSpring = new(0);
        public AgentSpring1D ScaleSpring = new(1);
        public double ResponseSeconds = 0.16;
        public Action? ExitCompleted;
        public DispatcherTimer? Timer;
        public Stopwatch? Clock;
        public double LastTimestamp;
        public bool DetachedHooked;

        public ActiveState()
        {
            Transform.Children.Add(Scale);
            Transform.Children.Add(Translate);
        }
    }

    /// <summary>同组标签页或设置页按空间方位（+1 来自右侧，-1 来自左侧）轻滑淡入。</summary>
    public static void RunDirectionalReveal(
        Control? target,
        int direction,
        double distance = 10.0,
        double responseSeconds = 0.16)
    {
        if (target is null) return;
        var sign = direction >= 0 ? 1.0 : -1.0;
        RunCompositeEntrance(target, sign * distance, 1.0, responseSeconds);
    }

    /// <summary>
    /// 与 <see cref="RunDirectionalReveal"/> 对称的方向性退场：向方位 sign * distance 滑出并淡出，
    /// 完成后回调 <paramref name="onCompleted"/>（用于把已淡出的控件收起为不可见）。
    /// 中途若再次调用入场会顺滑打断反向。
    /// </summary>
    public static void RunDirectionalDismiss(
        Control? target,
        int direction,
        double distance = 8.0,
        double responseSeconds = 0.15,
        Action? onCompleted = null)
    {
        if (target is null)
        {
            onCompleted?.Invoke();
            return;
        }

        var sign = direction >= 0 ? 1.0 : -1.0;
        RunCompositeExit(target, sign * distance, responseSeconds, onCompleted);
    }

    private static void RunCompositeExit(
        Control target,
        double toOffsetX,
        double responseSeconds,
        Action? onCompleted)
    {
        var state = States.GetOrCreateValue(target);
        EnsureDetachedHook(target, state);

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            state.Timer?.Stop();
            state.ExitCompleted = null;
            SnapRest(target, state);
            onCompleted?.Invoke();
            return;
        }

        state.ResponseSeconds = Math.Max(0.05, responseSeconds);
        state.ExitCompleted = onCompleted;

        var isIdle = state.Timer?.IsEnabled != true;
        if (isIdle)
        {
            state.OpacitySpring = new AgentSpring1D(Math.Clamp(target.Opacity, 0, 1));
            state.OffsetXSpring = new AgentSpring1D(state.Translate.X);
            state.ScaleSpring = new AgentSpring1D(1.0);
        }

        state.OpacitySpring.Target = 0.0;
        state.OffsetXSpring.Target = toOffsetX;
        state.ScaleSpring.Target = 1.0;

        ApplyToTarget(target, state, attachTransform: true);
        StartTimer(target, state);
    }

    /// <summary>悬停浮窗卡或状态切换锚点宿主轻弹入场（临界阻尼无过冲）。</summary>
    public static void RunPopIn(
        Control? target,
        double startOffsetX = -8.0,
        double startScale = 0.96,
        double responseSeconds = 0.14)
    {
        if (target is null) return;
        RunCompositeEntrance(target, startOffsetX, startScale, responseSeconds);
    }

    /// <summary>浮层对称退场，期间若再次调用入场可顺滑打断反向；隐藏后自动恢复透明度与变换。</summary>
    public static void RunPopOut(
        Control? target,
        double toOffsetX = 0,
        double toScale = 0.94,
        double responseSeconds = 0.11,
        Action? onCompleted = null)
    {
        if (target is null)
        {
            onCompleted?.Invoke();
            return;
        }

        var state = States.GetOrCreateValue(target);
        EnsureDetachedHook(target, state);

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            state.Timer?.Stop();
            state.ExitCompleted = null;
            SnapRest(target, state);
            onCompleted?.Invoke();
            return;
        }

        state.ResponseSeconds = Math.Max(0.05, responseSeconds);
        state.ExitCompleted = onCompleted;

        var isIdle = state.Timer?.IsEnabled != true;
        if (isIdle)
        {
            state.OpacitySpring = new AgentSpring1D(Math.Clamp(target.Opacity, 0, 1));
            state.OffsetXSpring = new AgentSpring1D(0);
            state.ScaleSpring = new AgentSpring1D(1);
        }

        state.OpacitySpring.Target = 0.0;
        state.OffsetXSpring.Target = toOffsetX;
        state.ScaleSpring.Target = toScale;

        ApplyToTarget(target, state, attachTransform: true);
        StartTimer(target, state);
    }

    private static void RunCompositeEntrance(
        Control target,
        double startOffsetX,
        double startScale,
        double responseSeconds)
    {
        var state = States.GetOrCreateValue(target);
        EnsureDetachedHook(target, state);
        state.ExitCompleted = null;

        if (MotionPreference.ReduceMotion || TopLevel.GetTopLevel(target) is null)
        {
            state.Timer?.Stop();
            SnapRest(target, state);
            return;
        }

        var isIdle = state.Timer?.IsEnabled != true;
        state.ResponseSeconds = Math.Max(0.05, responseSeconds);

        if (isIdle)
        {
            state.OpacitySpring = new AgentSpring1D(0) { Target = 1.0 };
            state.OffsetXSpring = new AgentSpring1D(startOffsetX) { Target = 0.0 };
            state.ScaleSpring = new AgentSpring1D(startScale) { Target = 1.0 };
        }
        else
        {
            // 已在动画途中再次切换：保留当前物理值与实时速度，顺滑转向。
            state.OpacitySpring.Target = 1.0;
            state.OffsetXSpring.Value = state.Translate.X + startOffsetX * 0.4;
            state.OffsetXSpring.Target = 0.0;
            state.ScaleSpring.Target = 1.0;
        }

        ApplyToTarget(target, state, attachTransform: true);
        StartTimer(target, state);
    }

    private static void EnsureDetachedHook(Control target, ActiveState state)
    {
        if (state.DetachedHooked) return;
        state.DetachedHooked = true;
        target.DetachedFromVisualTree += (_, _) =>
        {
            state.Timer?.Stop();
            state.ExitCompleted = null;
            SnapRest(target, state);
        };
    }

    private static void SnapRest(Control target, ActiveState state)
    {
        state.OpacitySpring.Snap(1.0);
        state.OffsetXSpring.Snap(0);
        state.ScaleSpring.Snap(1.0);
        target.Opacity = 1.0;
        state.Translate.X = 0;
        state.Scale.ScaleX = 1.0;
        state.Scale.ScaleY = 1.0;
    }

    private static void StartTimer(Control target, ActiveState state)
    {
        if (state.Timer is null)
        {
            state.Clock = Stopwatch.StartNew();
            state.Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameIntervalSeconds) };
            state.Timer.Tick += (_, _) => OnTick(target, state);
        }

        if (!state.Timer.IsEnabled)
        {
            state.LastTimestamp = state.Clock!.Elapsed.TotalSeconds;
            state.Timer.Start();
        }
    }

    private static void OnTick(Control target, ActiveState state)
    {
        if (TopLevel.GetTopLevel(target) is null || state.Clock is null || MotionPreference.ReduceMotion)
        {
            state.Timer?.Stop();
            var exit = state.ExitCompleted;
            state.ExitCompleted = null;
            SnapRest(target, state);
            exit?.Invoke();
            return;
        }

        var now = state.Clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - state.LastTimestamp, 1.0 / 120.0, 1.0 / 24.0);
        state.LastTimestamp = now;

        var doneOpacity = state.OpacitySpring.Step(dt, state.ResponseSeconds, 0.005, 0.02);
        var doneOffset = state.OffsetXSpring.Step(dt, state.ResponseSeconds, 0.05, 0.25);
        var doneScale = state.ScaleSpring.Step(dt, state.ResponseSeconds, 0.001, 0.005);

        ApplyToTarget(target, state, attachTransform: true);

        if (doneOpacity && doneOffset && doneScale)
        {
            state.Timer?.Stop();
            var exit = state.ExitCompleted;
            state.ExitCompleted = null;
            exit?.Invoke();
            if (exit is not null && !target.IsVisible)
                SnapRest(target, state);
        }
    }

    private static void ApplyToTarget(Control target, ActiveState state, bool attachTransform)
    {
        target.Opacity = Math.Clamp(state.OpacitySpring.Value, 0, 1);
        if (!attachTransform) return;

        state.Translate.X = state.OffsetXSpring.Value;
        state.Scale.ScaleX = state.ScaleSpring.Value;
        state.Scale.ScaleY = state.ScaleSpring.Value;
        if (!ReferenceEquals(target.RenderTransform, state.Transform))
            target.RenderTransform = state.Transform;
    }
}
