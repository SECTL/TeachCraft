using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace Homework.App.Controls;

/// <summary>
/// 辑册总控 Agent 工作详情的平滑展开/收起容器：
/// 以 60fps EaseOutCubic 驱动高度（0 ↔ 自然高度）、透明度与轻微展开滑移；
/// 支持打断反转（从当前进度平滑折返）及新卡片入场动态揭示，
/// 当系统开启「减弱动效」（<see cref="MotionPreference.ReduceMotion"/>）或无可视树时立即落位。
/// </summary>
public sealed class WorkDetailsReveal : Decorator
{
    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<WorkDetailsReveal, bool>(nameof(IsExpanded));

    public static readonly StyledProperty<TimeSpan> DurationProperty =
        AvaloniaProperty.Register<WorkDetailsReveal, TimeSpan>(nameof(Duration), TimeSpan.FromMilliseconds(240));

    public static readonly StyledProperty<double> SlideOffsetProperty =
        AvaloniaProperty.Register<WorkDetailsReveal, double>(nameof(SlideOffset), 6.0);

    public static readonly StyledProperty<bool> AnimateOnAttachProperty =
        AvaloniaProperty.Register<WorkDetailsReveal, bool>(nameof(AnimateOnAttach));

    private const double FrameSeconds = 1.0 / 60.0;

    private double _progress;
    private double _contentHeight;
    private DispatcherTimer? _timer;
    private Stopwatch? _clock;
    private double _from;
    private double _to;
    private double _startedAt;
    private bool _attachedOnce;

    public WorkDetailsReveal()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public TimeSpan Duration
    {
        get => GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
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

    /// <summary>当前动画进度（0 = 收起，1 = 展开）。</summary>
    public double Progress => _progress;

    /// <summary>子内容在当前宽度下的完整自然高度。</summary>
    public double ContentHeight => _contentHeight;

    /// <summary>当前是否处于逐帧动画中。</summary>
    public bool IsRevealRunning => _timer?.IsEnabled == true;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (AnimateOnAttach && !_attachedOnce && IsExpanded && !MotionPreference.ReduceMotion)
        {
            _attachedOnce = true;
            _progress = 0;
            ApplyProgress();
            Dispatcher.UIThread.Post(() =>
            {
                if (VisualRoot is not null && IsExpanded)
                    AnimateTo(1);
            }, DispatcherPriority.Render);
            return;
        }

        _attachedOnce = true;
        _progress = IsExpanded ? 1 : 0;
        ApplyProgress();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsExpandedProperty)
            AnimateTo(change.GetNewValue<bool>() ? 1 : 0);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var child = Child;
        if (child is null) return default;

        child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        _contentHeight = child.DesiredSize.Height;

        var width = double.IsInfinity(availableSize.Width) ? child.DesiredSize.Width : availableSize.Width;
        return new Size(width, Math.Max(0, _contentHeight * _progress));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            var slide = Math.Max(0, SlideOffset);
            var offsetY = _progress >= 0.999 ? 0 : -slide * (1 - _progress);
            child.Arrange(new Rect(0, offsetY, finalSize.Width, _contentHeight));
        }
        return finalSize;
    }

    private void AnimateTo(double target)
    {
        if (Math.Abs(target - _progress) < 0.0001 && _timer?.IsEnabled != true)
            return;

        if (MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopTimer();
            _progress = target;
            ApplyProgress();
            return;
        }

        _from = _progress;
        _to = target;

        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(FrameSeconds) };
            _timer.Tick += OnTick;
            _clock = Stopwatch.StartNew();
        }

        _startedAt = _clock!.Elapsed.TotalSeconds;
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var duration = Math.Max(0.05, Duration.TotalSeconds);
        var elapsed = _clock!.Elapsed.TotalSeconds - _startedAt;
        var t = Math.Clamp(elapsed / duration, 0, 1);

        _progress = t >= 1 ? _to : _from + (_to - _from) * EaseOutCubic(t);
        ApplyProgress();

        if (t >= 1)
            StopTimer();
    }

    private void ApplyProgress()
    {
        Opacity = Math.Clamp(_progress, 0, 1);
        IsHitTestVisible = _progress > 0.001;
        IsEnabled = _progress > 0.001 || IsExpanded;
        InvalidateMeasure();
    }

    private void StopTimer() => _timer?.Stop();

    private static double EaseOutCubic(double t)
    {
        var inverse = 1 - t;
        return 1 - inverse * inverse * inverse;
    }
}
