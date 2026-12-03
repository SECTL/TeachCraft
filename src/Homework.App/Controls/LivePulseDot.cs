using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Homework.App.Grading;
using TeachCraft.Shared;

namespace Homework.App.Controls;

/// <summary>
/// AI 实时批改进行中的微呼吸状态点：中心陶土圆点 + 柔和扩散光环；
/// 仅在 <see cref="IsActive"/> 为真且未开启「减弱动效」时运行，失活或离树立即停表。
/// </summary>
public sealed class LivePulseDot : Control
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<LivePulseDot, bool>(nameof(IsActive));

    private const double CycleMs = 1400;

    private DispatcherTimer? _timer;
    private Stopwatch? _clock;
    private double _phase;

    static LivePulseDot()
    {
        AffectsRender<LivePulseDot>(IsActiveProperty);
    }

    public LivePulseDot()
    {
        Width = 14;
        Height = 14;
        IsHitTestVisible = false;
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsActiveProperty) SyncTimer();
    }

    private void SyncTimer()
    {
        if (!IsActive || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopTimer();
            _phase = 0;
            InvalidateVisual();
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            _timer.Tick += OnTick;
            _clock = Stopwatch.StartNew();
        }
        else
        {
            _clock?.Restart();
        }

        if (!_timer.IsEnabled) _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsActive || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopTimer();
            return;
        }

        _phase = (_clock!.Elapsed.TotalMilliseconds % CycleMs) / CycleMs;
        InvalidateVisual();
    }

    private void StopTimer() => _timer?.Stop();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var minDim = Math.Min(Bounds.Width, Bounds.Height);
        if (minDim <= 0) return;

        if (IsActive && !MotionPreference.ReduceMotion)
        {
            var eased = 1 - Math.Pow(1 - _phase, 2);
            var haloRadius = 3.0 + eased * (minDim * 0.45 - 3.0);
            var alpha = (byte)Math.Round(Math.Max(0, 1 - eased) * 140);
            var haloColor = Color.FromArgb(
                alpha,
                GradingPalette.AccentColor.R,
                GradingPalette.AccentColor.G,
                GradingPalette.AccentColor.B);
            context.DrawEllipse(new SolidColorBrush(haloColor), null, center, haloRadius, haloRadius);
        }

        context.DrawEllipse(GradingPalette.AccentBrush, null, center, 3.2, 3.2);
    }
}
