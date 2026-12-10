using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace PaperCraft.App.Controls;

/// <summary>
/// 思考/执行进行中的微流光渐变标题：
/// 激活时在温暖墨色文字上平滑扫过一束陶土柔光；结束或开启「减弱动效」后立即停表并还原纯墨色。
/// </summary>
public sealed class ShimmerLabel : TextBlock
{
    public static readonly StyledProperty<bool> IsShimmeringProperty =
        AvaloniaProperty.Register<ShimmerLabel, bool>(nameof(IsShimmering));

    public static readonly StyledProperty<Color> BaseColorProperty =
        AvaloniaProperty.Register<ShimmerLabel, Color>(nameof(BaseColor), Color.Parse("#3D3934"));

    public static readonly StyledProperty<Color> HighlightColorProperty =
        AvaloniaProperty.Register<ShimmerLabel, Color>(nameof(HighlightColor), Color.Parse("#D97757"));

    private const double CycleMs = 1750;
    private DispatcherTimer? _timer;
    private Stopwatch? _clock;

    public bool IsShimmering
    {
        get => GetValue(IsShimmeringProperty);
        set => SetValue(IsShimmeringProperty, value);
    }

    public Color BaseColor
    {
        get => GetValue(BaseColorProperty);
        set => SetValue(BaseColorProperty, value);
    }

    public Color HighlightColor
    {
        get => GetValue(HighlightColorProperty);
        set => SetValue(HighlightColorProperty, value);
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
        if (change.Property == IsShimmeringProperty ||
            change.Property == BaseColorProperty ||
            change.Property == HighlightColorProperty)
        {
            SyncTimer();
        }
    }

    private void SyncTimer()
    {
        if (!IsShimmering || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            StopTimer();
            Foreground = new ImmutableSolidColorBrush(BaseColor);
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(28) };
            _timer.Tick += OnTick;
            _clock = Stopwatch.StartNew();
        }
        else
        {
            _clock?.Restart();
        }

        if (!_timer.IsEnabled)
            _timer.Start();
        ApplyShimmer(0);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsShimmering || MotionPreference.ReduceMotion || VisualRoot is null)
        {
            SyncTimer();
            return;
        }

        var phase = (_clock!.Elapsed.TotalMilliseconds % CycleMs) / CycleMs;
        ApplyShimmer(phase);
    }

    private void ApplyShimmer(double phase)
    {
        // 高光带从 -0.25 扫到 1.25
        var center = -0.25 + phase * 1.50;
        var left = Math.Clamp(center - 0.24, 0, 1);
        var mid = Math.Clamp(center, 0, 1);
        var right = Math.Clamp(center + 0.24, 0, 1);
        var b = BaseColor;
        var h = HighlightColor;

        Foreground = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(b, 0),
                new GradientStop(b, left),
                new GradientStop(h, mid),
                new GradientStop(b, right),
                new GradientStop(b, 1),
            ],
        };
    }

    private void StopTimer() => _timer?.Stop();
}
