using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Homework.App.Grading;
using Homework.Core.Recognition;

namespace Homework.App.Controls;

/// <summary>
/// 样例页上的只读区域总览：题目表里的每个区域都画出来并带题号徽标，选中项用强调色高亮，
/// 草稿框另由 <see cref="NormalizedRectSelector"/> 独立编辑。绑定题目集合（GradingQuestionRow），
/// 集合增删与行的题号 / 选中变化都会重绘。自身不参与命中测试（配合 IsHitTestVisible=False 使用），
/// 指针事件全部让给上层的交互选区控件。
/// </summary>
public sealed class GradingRegionOverlay : Control
{
    public static readonly StyledProperty<IEnumerable?> RegionsProperty =
        AvaloniaProperty.Register<GradingRegionOverlay, IEnumerable?>(nameof(Regions));

    // 与 NormalizedRectSelector 同源的纸墨强调色；未选中只描细墨线，整页不至于花掉。
    private static readonly IBrush SelectedFill = new SolidColorBrush(Color.FromArgb(0x33, 0xD9, 0x77, 0x57));
    private static readonly IPen SelectedPen = new Pen(new SolidColorBrush(Color.FromArgb(0xFF, 0xD9, 0x77, 0x57)), 2);
    private static readonly IPen IdlePen = new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0x14, 0x14, 0x13)), 1);
    private static readonly IBrush BadgeFill = new SolidColorBrush(Color.FromArgb(0xE6, 0xD9, 0x77, 0x57));
    private static readonly IBrush BadgeForeground = Brushes.White;
    private const double BadgeFontSize = 11;
    private const double BadgePadding = 4;
    private static readonly Typeface BadgeTypeface = new(FontFamily.Default);

    static GradingRegionOverlay()
    {
        AffectsRender<GradingRegionOverlay>(RegionsProperty);
    }

    public IEnumerable? Regions
    {
        get => GetValue(RegionsProperty);
        set => SetValue(RegionsProperty, value);
    }

    private INotifyCollectionChanged? _observedCollection;
    private readonly List<INotifyPropertyChanged> _observedRows = [];
    private bool _attached;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == RegionsProperty) Rebind(Regions);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Rebind(Regions);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Rebind(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// 把行级 / 集合级监听对齐到当前绑定与挂树状态：新行要挂监听、旧行与关窗时要摘除，
    /// 不让控件经事件订阅滞留模板数据。
    /// </summary>
    private void Rebind(IEnumerable? regions)
    {
        if (_observedCollection is not null)
        {
            _observedCollection.CollectionChanged -= OnRegionsChanged;
            _observedCollection = null;
        }
        foreach (var row in _observedRows) row.PropertyChanged -= OnRowChanged;
        _observedRows.Clear();

        if (!_attached || regions is null) return;

        if (regions is INotifyCollectionChanged changed)
        {
            changed.CollectionChanged += OnRegionsChanged;
            _observedCollection = changed;
        }
        foreach (var row in regions.OfType<INotifyPropertyChanged>())
        {
            row.PropertyChanged += OnRowChanged;
            _observedRows.Add(row);
        }
    }

    private void OnRegionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Rebind(Regions);
        InvalidateVisual();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0 || Regions is null) return;

        foreach (var row in Regions.OfType<GradingQuestionRow>())
        {
            var rect = row.Rect.Clamp();
            var pixel = new Rect(
                rect.X * size.Width, rect.Y * size.Height,
                rect.Width * size.Width, rect.Height * size.Height);
            if (pixel.Width <= 0 || pixel.Height <= 0) continue;

            if (row.IsSelected)
            {
                context.FillRectangle(SelectedFill, pixel);
                context.DrawRectangle(SelectedPen, pixel);
            }
            else
            {
                context.DrawRectangle(IdlePen, pixel);
            }

            DrawBadge(context, row.Id, pixel, row.IsSelected);
        }
    }

    /// <summary>题号徽标贴在区域上沿；超出画布顶时落回框内，保证始终可见。</summary>
    private static void DrawBadge(DrawingContext context, string id, Rect pixel, bool isSelected)
    {
        var text = new FormattedText(
            id, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            BadgeTypeface, BadgeFontSize, BadgeForeground);
        var badge = new Rect(pixel.Left, pixel.Top - text.Height - BadgePadding, text.Width + BadgePadding * 2, text.Height + BadgePadding * 2);
        if (badge.Top < 0) badge = new Rect(badge.X, pixel.Top + 2, badge.Width, badge.Height);
        var fill = isSelected ? BadgeFill : new SolidColorBrush(Color.FromArgb(0xCC, 0x3D, 0x3B, 0x36));
        context.DrawRectangle(fill, null, badge, 4, 4);
        context.DrawText(text, new Point(badge.Left + BadgePadding, badge.Top + BadgePadding));
    }
}
