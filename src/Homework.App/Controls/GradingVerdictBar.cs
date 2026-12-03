using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Homework.App.Grading;
using TeachCraft.Shared;

namespace Homework.App.Controls;

/// <summary>
/// 批改判定比例分布条：按「全对 / 部分对 / 有错 / 空白与待审 / 未完成」铺满轨道，
/// 支持从当前宽度平滑过渡到新比例，并在系统开启「减弱动效」时直接落位。
/// </summary>
public sealed class GradingVerdictBar : Control
{
    public static readonly StyledProperty<int> CorrectCountProperty =
        AvaloniaProperty.Register<GradingVerdictBar, int>(nameof(CorrectCount));

    public static readonly StyledProperty<int> PartialCountProperty =
        AvaloniaProperty.Register<GradingVerdictBar, int>(nameof(PartialCount));

    public static readonly StyledProperty<int> IncorrectCountProperty =
        AvaloniaProperty.Register<GradingVerdictBar, int>(nameof(IncorrectCount));

    public static readonly StyledProperty<int> OtherCountProperty =
        AvaloniaProperty.Register<GradingVerdictBar, int>(nameof(OtherCount));

    public static readonly StyledProperty<int> PendingCountProperty =
        AvaloniaProperty.Register<GradingVerdictBar, int>(nameof(PendingCount));

    public static readonly StyledProperty<double> BarRadiusProperty =
        AvaloniaProperty.Register<GradingVerdictBar, double>(nameof(BarRadius), 2.5);

    private const double DurationMs = 180;

    private double _correctShare;
    private double _partialShare;
    private double _incorrectShare;
    private double _otherShare;

    private double _fromCorrect;
    private double _fromPartial;
    private double _fromIncorrect;
    private double _fromOther;

    private double _toCorrect;
    private double _toPartial;
    private double _toIncorrect;
    private double _toOther;

    private DispatcherTimer? _timer;
    private Stopwatch? _clock;
    private double _startedAt;

    static GradingVerdictBar()
    {
        AffectsRender<GradingVerdictBar>(
            CorrectCountProperty,
            PartialCountProperty,
            IncorrectCountProperty,
            OtherCountProperty,
            PendingCountProperty,
            BarRadiusProperty);
    }

    public int CorrectCount
    {
        get => GetValue(CorrectCountProperty);
        set => SetValue(CorrectCountProperty, value);
    }

    public int PartialCount
    {
        get => GetValue(PartialCountProperty);
        set => SetValue(PartialCountProperty, value);
    }

    public int IncorrectCount
    {
        get => GetValue(IncorrectCountProperty);
        set => SetValue(IncorrectCountProperty, value);
    }

    public int OtherCount
    {
        get => GetValue(OtherCountProperty);
        set => SetValue(OtherCountProperty, value);
    }

    public int PendingCount
    {
        get => GetValue(PendingCountProperty);
        set => SetValue(PendingCountProperty, value);
    }

    public double BarRadius
    {
        get => GetValue(BarRadiusProperty);
        set => SetValue(BarRadiusProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SnapToTargets();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CorrectCountProperty ||
            change.Property == PartialCountProperty ||
            change.Property == IncorrectCountProperty ||
            change.Property == OtherCountProperty ||
            change.Property == PendingCountProperty)
        {
            UpdateTargets();
        }
    }

    private (double c, double p, double i, double o) ComputeTargetShares()
    {
        var c = Math.Max(0, CorrectCount);
        var p = Math.Max(0, PartialCount);
        var i = Math.Max(0, IncorrectCount);
        var o = Math.Max(0, OtherCount);
        var pending = Math.Max(0, PendingCount);
        var total = c + p + i + o + pending;
        if (total <= 0) return (0, 0, 0, 0);
        return (c / (double)total, p / (double)total, i / (double)total, o / (double)total);
    }

    private void SnapToTargets()
    {
        StopTimer();
        (_toCorrect, _toPartial, _toIncorrect, _toOther) = ComputeTargetShares();
        _correctShare = _toCorrect;
        _partialShare = _toPartial;
        _incorrectShare = _toIncorrect;
        _otherShare = _toOther;
        InvalidateVisual();
    }

    private void UpdateTargets()
    {
        (_toCorrect, _toPartial, _toIncorrect, _toOther) = ComputeTargetShares();

        if (MotionPreference.ReduceMotion || VisualRoot is null)
        {
            _correctShare = _toCorrect;
            _partialShare = _toPartial;
            _incorrectShare = _toIncorrect;
            _otherShare = _toOther;
            StopTimer();
            InvalidateVisual();
            return;
        }

        _fromCorrect = _correctShare;
        _fromPartial = _partialShare;
        _fromIncorrect = _incorrectShare;
        _fromOther = _otherShare;

        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
            _clock = Stopwatch.StartNew();
        }

        _startedAt = _clock!.Elapsed.TotalMilliseconds;
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var elapsed = _clock!.Elapsed.TotalMilliseconds - _startedAt;
        var t = Math.Clamp(elapsed / DurationMs, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);

        _correctShare = _fromCorrect + (_toCorrect - _fromCorrect) * eased;
        _partialShare = _fromPartial + (_toPartial - _fromPartial) * eased;
        _incorrectShare = _fromIncorrect + (_toIncorrect - _fromIncorrect) * eased;
        _otherShare = _fromOther + (_toOther - _fromOther) * eased;
        InvalidateVisual();

        if (t >= 1) StopTimer();
    }

    private void StopTimer() => _timer?.Stop();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var radius = Math.Min(BarRadius, bounds.Height / 2);
        using (context.PushClip(new RoundedRect(bounds, radius)))
        {
            context.FillRectangle(GradingPalette.PaperDeepBrush, bounds);

            var segments = new (double Share, IBrush Brush)[]
            {
                (_correctShare, GradingPalette.MossBrush),
                (_partialShare, GradingPalette.AccentBrush),
                (_incorrectShare, GradingPalette.CrimsonBrush),
                (_otherShare, GradingPalette.StoneBrush),
            };

            var activeSegments = 0;
            foreach (var (share, _) in segments)
                if (share > 0.0001) activeSegments++;
            if (activeSegments == 0) return;

            var gap = bounds.Width > 32 && activeSegments > 1 ? 1.0 : 0.0;
            var x = 0d;
            var drawn = 0;
            foreach (var (share, brush) in segments)
            {
                if (share <= 0.0001) continue;
                var width = share * bounds.Width;
                if (drawn > 0 && gap > 0)
                {
                    x += gap;
                    width = Math.Max(1.0, width - gap);
                }

                var clampedWidth = Math.Min(width, Math.Max(0, bounds.Width - x));
                if (clampedWidth > 0)
                {
                    context.FillRectangle(brush, new Rect(x, 0, clampedWidth, bounds.Height));
                    x += clampedWidth;
                }
                drawn++;
            }
        }
    }
}
