using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Homework.App.Grading;
using Homework.Core.Recognition;

namespace Homework.App.Controls;

/// <summary>
/// 样例页上「已有题框」的交互编辑层：置于只读 <see cref="GradingRegionOverlay"/> 之上、
/// 新建草稿选区 <see cref="NormalizedRectSelector"/> 之下。非框选新题模式时启用：
/// 点击任意题框选中（重叠时优先面积更小的子题），拖拽框内移动，拖拽八个手柄或四边直接调整题框大小；
/// 框选新题模式（<see cref="IsInteractionEnabled"/>=false）时隐藏手柄且不接管指针。
/// </summary>
public sealed class GradingRegionEditor : Control
{
    public static readonly StyledProperty<IEnumerable?> RegionsProperty =
        AvaloniaProperty.Register<GradingRegionEditor, IEnumerable?>(nameof(Regions));

    public static readonly StyledProperty<GradingQuestionRow?> SelectedRegionProperty =
        AvaloniaProperty.Register<GradingRegionEditor, GradingQuestionRow?>(
            nameof(SelectedRegion),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsInteractionEnabledProperty =
        AvaloniaProperty.Register<GradingRegionEditor, bool>(nameof(IsInteractionEnabled), defaultValue: true);

    /// <summary>拖拽调整或移动完成且区域确实发生变化时触发，供宿主写回提示状态。</summary>
    public event Action<GradingQuestionRow, NormalizedRect>? RegionCommitted;

    internal const double CornerHandleSize = 12;
    internal const double EdgeHandleLong = 16;
    internal const double EdgeHandleShort = 7;
    internal const double HandleHitHalf = 10;
    internal const double EdgeHitBand = 5;
    internal const double MinSideForEdgeHandles = 40;
    internal const double MinSpanForEdgeBand = 28;
    internal const double MoveThreshold = 3;

    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xD9, 0x77, 0x57));
    private static readonly IBrush HoverFill = new SolidColorBrush(Color.FromArgb(0x14, 0xD9, 0x77, 0x57));
    private static readonly IPen HoverPen = new Pen(new SolidColorBrush(Color.FromArgb(0xB3, 0xD9, 0x77, 0x57)), 1.5, DashStyle.Dash);
    private static readonly IPen HandlePen = new Pen(AccentBrush, 1.8);
    private static readonly IPen HandleHaloPen = new Pen(new SolidColorBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF)), 3.2);

    // 延迟按需创建 Cursor，避免无 UI 平台的单元测试触发 static ctor 解析 ICursorFactory 失败。
    private static readonly Dictionary<StandardCursorType, Cursor> CursorCache = [];

    private static Cursor GetCursor(StandardCursorType type)
    {
        if (!CursorCache.TryGetValue(type, out var cursor))
        {
            cursor = new Cursor(type);
            CursorCache[type] = cursor;
        }
        return cursor;
    }

    static GradingRegionEditor()
    {
        AffectsRender<GradingRegionEditor>(RegionsProperty, SelectedRegionProperty, IsInteractionEnabledProperty);
    }

    public IEnumerable? Regions
    {
        get => GetValue(RegionsProperty);
        set => SetValue(RegionsProperty, value);
    }

    public GradingQuestionRow? SelectedRegion
    {
        get => GetValue(SelectedRegionProperty);
        set => SetValue(SelectedRegionProperty, value);
    }

    public bool IsInteractionEnabled
    {
        get => GetValue(IsInteractionEnabledProperty);
        set => SetValue(IsInteractionEnabledProperty, value);
    }

    private enum DragMode { None, MovePending, Move, Resize }

    private DragMode _mode;
    private RectHandle _handle;
    private GradingQuestionRow? _activeRow;
    private GradingQuestionRow? _hoveredRow;
    private Point _start;
    private NormalizedRect _original = new(0, 0, 0, 0);

    private INotifyCollectionChanged? _observedCollection;
    private INotifyPropertyChanged? _observedSelected;
    private bool _attached;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == RegionsProperty)
        {
            RebindCollection(Regions);
            if (_hoveredRow is not null && !ContainsRow(Regions, _hoveredRow))
                _hoveredRow = null;
        }
        else if (e.Property == SelectedRegionProperty)
        {
            RebindSelected(SelectedRegion);
        }
        else if (e.Property == IsInteractionEnabledProperty && !IsInteractionEnabled)
        {
            CancelDragAndHover();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        RebindCollection(Regions);
        RebindSelected(SelectedRegion);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        CancelDragAndHover();
        RebindCollection(null);
        RebindSelected(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void RebindCollection(IEnumerable? regions)
    {
        if (_observedCollection is not null)
        {
            _observedCollection.CollectionChanged -= OnRegionsChanged;
            _observedCollection = null;
        }

        if (!_attached || regions is not INotifyCollectionChanged changed) return;
        changed.CollectionChanged += OnRegionsChanged;
        _observedCollection = changed;
    }

    private void RebindSelected(GradingQuestionRow? row)
    {
        if (_observedSelected is not null)
        {
            _observedSelected.PropertyChanged -= OnSelectedRowChanged;
            _observedSelected = null;
        }

        if (!_attached || row is not INotifyPropertyChanged notify) return;
        notify.PropertyChanged += OnSelectedRowChanged;
        _observedSelected = notify;
    }

    private void OnRegionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_hoveredRow is not null && !ContainsRow(Regions, _hoveredRow))
            _hoveredRow = null;
        if (_activeRow is not null && !ContainsRow(Regions, _activeRow))
            EndDrag();
        InvalidateVisual();
    }

    private void OnSelectedRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GradingQuestionRow.Rect))
            InvalidateVisual();
    }

    private void CancelDragAndHover()
    {
        EndDrag();
        if (_hoveredRow is not null)
        {
            _hoveredRow = null;
            InvalidateVisual();
        }
        Cursor = null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsInteractionEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var surface = Bounds.Size;
        if (surface.Width <= 0 || surface.Height <= 0) return;

        var point = e.GetPosition(this);
        var selected = ActiveSelectedRegion();

        // 优先命中当前选中框的 8 个手柄与四条边，即使有其他框重叠也能精准调整。
        if (selected is not null)
        {
            var selPixel = ToPixelRect(selected.Rect, surface);
            var handle = HitTestHandle(point, selPixel);
            if (handle is not RectHandle.None and not RectHandle.Move)
            {
                _activeRow = selected;
                _mode = DragMode.Resize;
                _handle = handle;
                _original = selected.Rect;
                _start = point;
                Cursor = GetCursor(CursorTypeForHandle(handle));
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        var hit = HitTestRegion(Regions, point, surface);
        if (hit is null) return;

        if (!ReferenceEquals(SelectedRegion, hit))
            SelectedRegion = hit;

        _activeRow = hit;
        _mode = DragMode.MovePending;
        _handle = RectHandle.Move;
        _original = hit.Rect;
        _start = point;
        Cursor = GetCursor(StandardCursorType.SizeAll);
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!IsInteractionEnabled) return;

        var surface = Bounds.Size;
        if (surface.Width <= 0 || surface.Height <= 0) return;

        var point = e.GetPosition(this);
        if (_mode == DragMode.None)
        {
            UpdateHoverState(point, surface);
            return;
        }

        if (_activeRow is null)
        {
            EndDrag();
            return;
        }

        var delta = point - _start;
        if (_mode == DragMode.MovePending)
        {
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) < MoveThreshold)
            {
                e.Handled = true;
                return;
            }
            _mode = DragMode.Move;
        }

        ApplyDrag(delta, surface);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_mode == DragMode.None) return;

        var surface = Bounds.Size;
        var row = _activeRow;
        var wasEdited = _mode is DragMode.Resize or DragMode.Move;
        var original = _original;

        if (wasEdited && row is not null && surface.Width > 0 && surface.Height > 0)
            ApplyDrag(e.GetPosition(this) - _start, surface);

        EndDrag();
        e.Pointer.Capture(null);

        if (wasEdited && row is not null && row.Rect != original)
            RegionCommitted?.Invoke(row, row.Rect);

        if (IsInteractionEnabled && surface.Width > 0 && surface.Height > 0)
            UpdateHoverState(e.GetPosition(this), surface);
        else
            Cursor = null;

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_mode != DragMode.None) return;
        if (_hoveredRow is not null)
        {
            _hoveredRow = null;
            InvalidateVisual();
        }
        Cursor = null;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
        InvalidateVisual();
    }

    private void ApplyDrag(Vector delta, Size surface)
    {
        if (_activeRow is null) return;
        _activeRow.Rect = _mode switch
        {
            DragMode.Move => RectSelectionMath.Move(_original, delta, surface),
            DragMode.Resize => RectSelectionMath.Resize(_original, _handle, delta, surface),
            _ => _activeRow.Rect,
        };
    }

    private void EndDrag()
    {
        _mode = DragMode.None;
        _handle = RectHandle.None;
        _activeRow = null;
    }

    private void UpdateHoverState(Point point, Size surface)
    {
        var selected = ActiveSelectedRegion();
        if (selected is not null)
        {
            var selPixel = ToPixelRect(selected.Rect, surface);
            var handle = HitTestHandle(point, selPixel);
            if (handle is not RectHandle.None and not RectHandle.Move)
            {
                SetHovered(null);
                Cursor = GetCursor(CursorTypeForHandle(handle));
                return;
            }
        }

        var hit = HitTestRegion(Regions, point, surface);
        SetHovered(ReferenceEquals(hit, selected) ? null : hit);
        Cursor = GetCursor(hit is null
            ? StandardCursorType.Arrow
            : ReferenceEquals(hit, selected) ? StandardCursorType.SizeAll : StandardCursorType.Hand);
    }

    private void SetHovered(GradingQuestionRow? row)
    {
        if (ReferenceEquals(_hoveredRow, row)) return;
        _hoveredRow = row;
        InvalidateVisual();
    }

    private GradingQuestionRow? ActiveSelectedRegion() =>
        SelectedRegion is { } sel && ContainsRow(Regions, sel) ? sel : null;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!IsInteractionEnabled) return;

        var size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;

        // 透明底使悬停光标与退出复位顺畅生效。
        context.FillRectangle(Brushes.Transparent, new Rect(size));

        if (_hoveredRow is { } hovered && ContainsRow(Regions, hovered) && !ReferenceEquals(hovered, SelectedRegion))
        {
            var hoverPixel = ToPixelRect(hovered.Rect, size);
            if (hoverPixel.Width > 0 && hoverPixel.Height > 0)
            {
                context.FillRectangle(HoverFill, hoverPixel);
                context.DrawRectangle(HoverPen, hoverPixel);
            }
        }

        var selected = ActiveSelectedRegion();
        if (selected is null) return;

        var pixel = ToPixelRect(selected.Rect, size);
        if (pixel.Width <= 0 || pixel.Height <= 0) return;

        foreach (var (handle, point) in ActiveHandles(pixel))
        {
            var box = HandleVisualRect(handle, point);
            var isActive = _mode == DragMode.Resize && _handle == handle;
            var fill = isActive ? AccentBrush : Brushes.White;
            var radius = IsCornerHandle(handle) ? 2d : 3d;
            context.DrawRectangle(null, HandleHaloPen, box, radius, radius);
            context.DrawRectangle(fill, HandlePen, box, radius, radius);
        }
    }

    internal static Rect ToPixelRect(NormalizedRect rect, Size surface)
    {
        var c = rect.Clamp();
        return new Rect(
            c.X * surface.Width,
            c.Y * surface.Height,
            c.Width * surface.Width,
            c.Height * surface.Height);
    }

    internal static GradingQuestionRow? HitTestRegion(IEnumerable? regions, Point point, Size surface)
    {
        if (regions is null || surface.Width <= 0 || surface.Height <= 0) return null;

        GradingQuestionRow? best = null;
        var bestArea = double.PositiveInfinity;
        foreach (var row in regions.OfType<GradingQuestionRow>())
        {
            var pixel = ToPixelRect(row.Rect, surface);
            if (!pixel.Contains(point)) continue;
            var area = pixel.Width * pixel.Height;
            if (area <= bestArea)
            {
                bestArea = area;
                best = row;
            }
        }
        return best;
    }

    /// <summary>
    /// 命中当前选中框的缩放手柄或边框带：先查可见手柄点（按最近距离取胜、同距优先四角），
    /// 再在边长足够时检查四条边中段。极小框自动收窄内侧命中带，保留中心拖动空间。
    /// </summary>
    internal static RectHandle HitTestHandle(Point p, Rect pixel)
    {
        if (pixel.Width <= 0 || pixel.Height <= 0) return RectHandle.None;

        var minSide = Math.Min(pixel.Width, pixel.Height);
        var hitHalf = minSide < 28
            ? Math.Clamp(minSide * 0.35, 5d, HandleHitHalf)
            : HandleHitHalf;

        var bestHandle = RectHandle.None;
        var bestDistSq = double.PositiveInfinity;
        foreach (var (handle, point) in ActiveHandles(pixel))
        {
            var dx = Math.Abs(p.X - point.X);
            var dy = Math.Abs(p.Y - point.Y);
            if (dx > hitHalf || dy > hitHalf) continue;

            var distSq = dx * dx + dy * dy;
            var isCornerBias = IsCornerHandle(handle) ? -0.01 : 0;
            if (distSq + isCornerBias < bestDistSq)
            {
                bestDistSq = distSq + isCornerBias;
                bestHandle = handle;
            }
        }
        if (bestHandle != RectHandle.None) return bestHandle;

        var canHitHorizontalEdge = pixel.Width >= MinSpanForEdgeBand && pixel.Height >= MinSpanForEdgeBand;
        if (!canHitHorizontalEdge) return RectHandle.None;

        var onLeft = Math.Abs(p.X - pixel.Left) <= EdgeHitBand && p.Y >= pixel.Top && p.Y <= pixel.Bottom;
        var onRight = Math.Abs(p.X - pixel.Right) <= EdgeHitBand && p.Y >= pixel.Top && p.Y <= pixel.Bottom;
        var onTop = Math.Abs(p.Y - pixel.Top) <= EdgeHitBand && p.X >= pixel.Left && p.X <= pixel.Right;
        var onBottom = Math.Abs(p.Y - pixel.Bottom) <= EdgeHitBand && p.X >= pixel.Left && p.X <= pixel.Right;

        if (onTop && onLeft) return RectHandle.TopLeft;
        if (onTop && onRight) return RectHandle.TopRight;
        if (onBottom && onLeft) return RectHandle.BottomLeft;
        if (onBottom && onRight) return RectHandle.BottomRight;
        if (onLeft) return RectHandle.Left;
        if (onRight) return RectHandle.Right;
        if (onTop) return RectHandle.Top;
        if (onBottom) return RectHandle.Bottom;
        return RectHandle.None;
    }

    internal static IEnumerable<(RectHandle Handle, Point Point)> ActiveHandles(Rect pixel)
    {
        var cx = pixel.Left + pixel.Width / 2;
        var cy = pixel.Top + pixel.Height / 2;

        yield return (RectHandle.TopLeft, new Point(pixel.Left, pixel.Top));
        yield return (RectHandle.TopRight, new Point(pixel.Right, pixel.Top));
        yield return (RectHandle.BottomRight, new Point(pixel.Right, pixel.Bottom));
        yield return (RectHandle.BottomLeft, new Point(pixel.Left, pixel.Bottom));

        if (pixel.Width >= MinSideForEdgeHandles)
        {
            yield return (RectHandle.Top, new Point(cx, pixel.Top));
            yield return (RectHandle.Bottom, new Point(cx, pixel.Bottom));
        }

        if (pixel.Height >= MinSideForEdgeHandles)
        {
            yield return (RectHandle.Left, new Point(pixel.Left, cy));
            yield return (RectHandle.Right, new Point(pixel.Right, cy));
        }
    }

    private static Rect HandleVisualRect(RectHandle handle, Point center) => handle switch
    {
        RectHandle.Top or RectHandle.Bottom => new Rect(
            center.X - EdgeHandleLong / 2, center.Y - EdgeHandleShort / 2, EdgeHandleLong, EdgeHandleShort),
        RectHandle.Left or RectHandle.Right => new Rect(
            center.X - EdgeHandleShort / 2, center.Y - EdgeHandleLong / 2, EdgeHandleShort, EdgeHandleLong),
        _ => new Rect(
            center.X - CornerHandleSize / 2, center.Y - CornerHandleSize / 2, CornerHandleSize, CornerHandleSize),
    };

    private static bool IsCornerHandle(RectHandle handle) => handle is
        RectHandle.TopLeft or RectHandle.TopRight or RectHandle.BottomRight or RectHandle.BottomLeft;

    private static StandardCursorType CursorTypeForHandle(RectHandle handle) => handle switch
    {
        RectHandle.TopLeft => StandardCursorType.TopLeftCorner,
        RectHandle.TopRight => StandardCursorType.TopRightCorner,
        RectHandle.BottomRight => StandardCursorType.BottomRightCorner,
        RectHandle.BottomLeft => StandardCursorType.BottomLeftCorner,
        RectHandle.Left or RectHandle.Right => StandardCursorType.SizeWestEast,
        RectHandle.Top or RectHandle.Bottom => StandardCursorType.SizeNorthSouth,
        RectHandle.Move => StandardCursorType.SizeAll,
        _ => StandardCursorType.Arrow,
    };

    private static bool ContainsRow(IEnumerable? regions, GradingQuestionRow target)
    {
        if (regions is null) return false;
        foreach (var item in regions)
        {
            if (ReferenceEquals(item, target)) return true;
        }
        return false;
    }
}
