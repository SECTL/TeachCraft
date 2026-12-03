using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Homework.App.Grading;

namespace Homework.App.Controls;

/// <summary>
/// 极简置信度微距条：用自绘圆角槽代替系统 ProgressBar，避免主题 MinWidth=200 在窄侧栏挤偏右侧百分比标签。
/// </summary>
public sealed class ConfidenceMeter : Control
{
    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#EAE6DC"));

    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ConfidenceMeter, double>(nameof(Ratio));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<ConfidenceMeter, IBrush?>(nameof(FillBrush));

    static ConfidenceMeter()
    {
        AffectsRender<ConfidenceMeter>(RatioProperty, FillBrushProperty);
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 80d : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? 4d : Math.Min(availableSize.Height, 6d);
        return new Size(Math.Max(0d, w), Math.Max(4d, h));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var radius = Math.Min(h * 0.5, 3d);
        context.DrawRectangle(TrackBrush, null, new Rect(0, 0, w, h), radius, radius);

        var ratio = Math.Clamp(Ratio, 0d, 1d);
        if (ratio <= 0.005) return;
        var fillWidth = Math.Max(h, w * ratio);
        var brush = FillBrush ?? GradingPalette.MossBrush;
        context.DrawRectangle(brush, null, new Rect(0, 0, Math.Min(w, fillWidth), h), radius, radius);
    }
}
