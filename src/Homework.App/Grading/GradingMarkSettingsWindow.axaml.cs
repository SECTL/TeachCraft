using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Grading;

public sealed partial class GradingMarkSettingsWindow : Window
{
    private const int DemoRenderWidth = GradingMarkSettingsViewModel.DemoWidth;
    private const int DemoRenderHeight = GradingMarkSettingsViewModel.DemoHeight;
    private static readonly IBrush HandleIdleBorder = new SolidColorBrush(Color.Parse("#66D97757"));
    private static readonly IBrush HandleHoverBorder = new SolidColorBrush(Color.Parse("#E6D97757"));
    private static readonly IBrush HandleHoverFill = new SolidColorBrush(Color.Parse("#14D97757"));
    private static readonly IBrush HandleDragFill = new SolidColorBrush(Color.Parse("#22D97757"));
    private static readonly IBrush StudentIdleBorder = new SolidColorBrush(Color.Parse("#555A7A4B"));
    private static readonly IBrush StudentHoverBorder = new SolidColorBrush(Color.Parse("#E65A7A4B"));
    private static readonly IBrush StudentHoverFill = new SolidColorBrush(Color.Parse("#145A7A4B"));
    private static readonly IBrush StudentDragFill = new SolidColorBrush(Color.Parse("#225A7A4B"));

    private readonly GradingMarkSettingsViewModel _viewModel;
    private readonly IReadOnlyList<GradingResult> _demoMarks = GradingMarkDemoRenderer.BuildDemoMarks().Values.ToList();
    private bool _isDraggingSummary;
    private bool _isResizingSummary;
    private string _summaryResizeCorner = string.Empty;
    private Point _dragStart;
    private Point _dragStartOffset;
    private Size _dragStartSize;
    private double _dragStartScale = 1d;
    private double _pendingSummaryScale = 1d;
    private bool _isDraggingStudent;
    private bool _isResizingStudent;
    private string _studentResizeCorner = string.Empty;
    private Point _studentDragStart;
    private Point _studentDragStartOffset;
    private Size _studentDragStartSize;
    private double _studentDragStartScale = 1d;
    private double _pendingStudentScale = 1d;
    private Bitmap? _demoSummaryDragBitmap;
    private Bitmap? _demoStudentDragBitmap;

    public GradingMarkSettingsWindow() : this(new GradingMarkSettingsViewModel())
    {
    }

    public GradingMarkSettingsWindow(GradingMarkSettingsViewModel viewModel)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            UpdateDemoSummaryHandle();
        };
        Closed += (_, _) =>
        {
            ClearDemoSummaryDragBitmap();
            ClearDemoStudentDragBitmap();
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Dispose();
        };
    }

    private TranslateTransform? DemoSummaryTransform => DemoSummaryHandle?.RenderTransform as TranslateTransform;
    private TranslateTransform? DemoStudentTransform => DemoStudentInfoHandle?.RenderTransform as TranslateTransform;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GradingMarkSettingsViewModel.DemoPreview)
            or nameof(GradingMarkSettingsViewModel.SummaryLine))
        {
            UpdateDemoSummaryHandle();
        }
    }

    private void OnDemoPreviewSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateDemoSummaryHandle();

    private void UpdateDemoSummaryHandle()
    {
        UpdateDemoStudentHandle();
        if (_isDraggingSummary || _isResizingSummary || DemoPreviewImage is null || DemoSummaryHandle is null || DemoSummaryTransform is not { } tr)
            return;

        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW <= 1 || surfaceH <= 1)
        {
            DemoSummaryHandle.IsVisible = false;
            return;
        }

        var layout = GradingMarkRenderer.MeasurePageSummaryBadge(
            _demoMarks, DemoRenderWidth, DemoRenderHeight, _viewModel.MarkStyle);
        if (layout is not { } badge)
        {
            DemoSummaryHandle.IsVisible = false;
            return;
        }

        var left = (badge.Bounds.Left / DemoRenderWidth) * surfaceW;
        var top = (badge.Bounds.Top / DemoRenderHeight) * surfaceH;
        var w = Math.Max(28d, (badge.Bounds.Width / DemoRenderWidth) * surfaceW);
        var h = Math.Max(22d, (badge.Bounds.Height / DemoRenderHeight) * surfaceH);

        DemoSummaryHandle.Width = w;
        DemoSummaryHandle.Height = h;
        tr.X = Math.Clamp(left, 0d, Math.Max(0d, surfaceW - w));
        tr.Y = Math.Clamp(top, 0d, Math.Max(0d, surfaceH - h));
        DemoSummaryHandle.BorderBrush = HandleIdleBorder;
        DemoSummaryHandle.Background = Brushes.Transparent;
        if (DemoSummaryScalePill is not null) DemoSummaryScalePill.IsVisible = false;
        DemoSummaryHandle.IsVisible = true;
    }

    private void OnDemoSummaryPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DemoSummaryHandle is null || _isDraggingSummary || _isResizingSummary) return;
        DemoSummaryHandle.BorderBrush = HandleHoverBorder;
        DemoSummaryHandle.Background = HandleHoverFill;
    }

    private void OnDemoSummaryPointerExited(object? sender, PointerEventArgs e)
    {
        if (DemoSummaryHandle is null || _isDraggingSummary || _isResizingSummary) return;
        DemoSummaryHandle.BorderBrush = HandleIdleBorder;
        DemoSummaryHandle.Background = Brushes.Transparent;
    }

    private void ClearDemoSummaryDragBitmap()
    {
        var old = _demoSummaryDragBitmap;
        _demoSummaryDragBitmap = null;
        if (DemoSummaryPreviewImage is not null)
        {
            DemoSummaryPreviewImage.Source = null;
            DemoSummaryPreviewImage.IsVisible = false;
        }
        old?.Dispose();
    }

    private void ShowDemoSummaryLivePreview()
    {
        ClearDemoSummaryDragBitmap();
        if (DemoSummaryPreviewImage is null) return;
        using var sk = GradingMarkRenderer.RenderSummaryBadgeOnly(
            _demoMarks, DemoRenderWidth, DemoRenderHeight, _viewModel.MarkStyle, padding: 0);
        if (sk is null) return;
        _demoSummaryDragBitmap = GradingPreviewBitmap.ToBitmap(sk);
        DemoSummaryPreviewImage.Source = _demoSummaryDragBitmap;
        DemoSummaryPreviewImage.IsVisible = true;
    }

    private void ClearDemoStudentDragBitmap()
    {
        var old = _demoStudentDragBitmap;
        _demoStudentDragBitmap = null;
        if (DemoStudentPreviewImage is not null)
        {
            DemoStudentPreviewImage.Source = null;
            DemoStudentPreviewImage.IsVisible = false;
        }
        old?.Dispose();
    }

    private void ShowDemoStudentLivePreview()
    {
        ClearDemoStudentDragBitmap();
        if (DemoStudentPreviewImage is null) return;
        using var sk = GradingMarkRenderer.RenderStudentInfoBadgeOnly(
            GradingMarkDemoRenderer.DemoStudent, DemoRenderWidth, DemoRenderHeight, _viewModel.MarkStyle, padding: 0);
        if (sk is null) return;
        _demoStudentDragBitmap = GradingPreviewBitmap.ToBitmap(sk);
        DemoStudentPreviewImage.Source = _demoStudentDragBitmap;
        DemoStudentPreviewImage.IsVisible = true;
    }

    private void OnDemoSummaryPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DemoSummaryHandle is null || DemoSummaryTransform is not { } tr) return;
        if (!e.GetCurrentPoint(DemoPreviewSurface).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount >= 2)
        {
            _viewModel.ResetSummaryAnchor();
            UpdateDemoSummaryHandle();
            e.Handled = true;
            return;
        }

        _isDraggingSummary = true;
        _dragStart = e.GetPosition(DemoPreviewSurface);
        _dragStartOffset = new Point(tr.X, tr.Y);
        ShowDemoSummaryLivePreview();
        _viewModel.SetDemoBadgeDragHide(hideSummary: true, hideStudentInfo: false);
        DemoSummaryHandle.BorderBrush = HandleHoverBorder;
        DemoSummaryHandle.Background = HandleDragFill;
        e.Pointer.Capture(DemoSummaryHandle);
        e.Handled = true;
    }

    private void OnDemoSummaryPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSummary || DemoSummaryHandle is null || DemoSummaryTransform is not { } tr) return;
        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW <= 1 || surfaceH <= 1) return;

        var cur = e.GetPosition(DemoPreviewSurface);
        var maxX = Math.Max(0d, surfaceW - DemoSummaryHandle.Width);
        var maxY = Math.Max(0d, surfaceH - DemoSummaryHandle.Height);
        tr.X = Math.Clamp(_dragStartOffset.X + (cur.X - _dragStart.X), 0d, maxX);
        tr.Y = Math.Clamp(_dragStartOffset.Y + (cur.Y - _dragStart.Y), 0d, maxY);
        e.Handled = true;
    }

    private void OnDemoSummaryPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingSummary || DemoSummaryHandle is null || DemoSummaryTransform is not { } tr) return;
        _isDraggingSummary = false;
        e.Pointer.Capture(null);
        ClearDemoSummaryDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);
        DemoSummaryHandle.BorderBrush = HandleIdleBorder;
        DemoSummaryHandle.Background = Brushes.Transparent;

        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW > 1 && surfaceH > 1)
        {
            var anchorX = (tr.X + DemoSummaryHandle.Width / 2d) / surfaceW;
            var anchorY = (tr.Y + DemoSummaryHandle.Height / 2d) / surfaceH;
            _viewModel.SetSummaryAnchor(anchorX, anchorY);
        }
        UpdateDemoSummaryHandle();
        e.Handled = true;
    }

    private void OnDemoSummaryPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingSummary) return;
        _isDraggingSummary = false;
        ClearDemoSummaryDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);
        UpdateDemoSummaryHandle();
    }

    private void OnDemoSummaryGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border grip || grip.Tag is not string corner ||
            DemoSummaryHandle is null || DemoSummaryTransform is not { } tr) return;
        if (!e.GetCurrentPoint(DemoPreviewSurface).Properties.IsLeftButtonPressed) return;

        _isResizingSummary = true;
        _summaryResizeCorner = corner;
        _dragStart = e.GetPosition(DemoPreviewSurface);
        _dragStartOffset = new Point(tr.X, tr.Y);
        _dragStartSize = new Size(DemoSummaryHandle.Width, DemoSummaryHandle.Height);
        _dragStartScale = _viewModel.MarkStyle.EffectiveSummaryScale;
        _pendingSummaryScale = _dragStartScale;
        ShowDemoSummaryLivePreview();
        _viewModel.SetDemoBadgeDragHide(hideSummary: true, hideStudentInfo: false);
        DemoSummaryHandle.BorderBrush = HandleHoverBorder;
        DemoSummaryHandle.Background = HandleDragFill;
        if (DemoSummaryScalePill is not null && DemoSummaryScaleText is not null)
        {
            DemoSummaryScaleText.Text = $"{Math.Round(_pendingSummaryScale * 100d)}%";
            DemoSummaryScalePill.IsVisible = true;
        }
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnDemoSummaryGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingSummary || DemoSummaryHandle is null || DemoSummaryTransform is not { } tr) return;
        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW <= 1 || surfaceH <= 1) return;

        var cur = e.GetPosition(DemoPreviewSurface);
        var (nx, ny, nw, nh, nextScale) = ComputeCornerResize(
            _summaryResizeCorner, _dragStartOffset, _dragStartSize, _dragStart, cur,
            _dragStartScale, surfaceW, surfaceH);
        tr.X = nx;
        tr.Y = ny;
        DemoSummaryHandle.Width = nw;
        DemoSummaryHandle.Height = nh;
        _pendingSummaryScale = nextScale;
        if (DemoSummaryScaleText is not null)
            DemoSummaryScaleText.Text = $"{Math.Round(nextScale * 100d)}%";
        e.Handled = true;
    }

    private void OnDemoSummaryGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingSummary || DemoSummaryHandle is null || DemoSummaryTransform is not { } tr) return;
        _isResizingSummary = false;
        e.Pointer.Capture(null);
        if (DemoSummaryScalePill is not null) DemoSummaryScalePill.IsVisible = false;
        ClearDemoSummaryDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);

        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW > 1 && surfaceH > 1)
        {
            var anchorX = (tr.X + DemoSummaryHandle.Width / 2d) / surfaceW;
            var anchorY = (tr.Y + DemoSummaryHandle.Height / 2d) / surfaceH;
            _viewModel.SetSummaryPlacement(anchorX, anchorY, _pendingSummaryScale);
        }
        UpdateDemoSummaryHandle();
        e.Handled = true;
    }

    private void OnDemoSummaryGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isResizingSummary) return;
        _isResizingSummary = false;
        if (DemoSummaryScalePill is not null) DemoSummaryScalePill.IsVisible = false;
        ClearDemoSummaryDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);
        UpdateDemoSummaryHandle();
    }

    private void UpdateDemoStudentHandle()
    {
        if (_isDraggingStudent || _isResizingStudent || DemoPreviewImage is null || DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr)
            return;

        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW <= 1 || surfaceH <= 1)
        {
            DemoStudentInfoHandle.IsVisible = false;
            return;
        }

        var layout = GradingMarkRenderer.MeasureStudentInfoBadge(
            GradingMarkDemoRenderer.DemoStudent, DemoRenderWidth, DemoRenderHeight, _viewModel.MarkStyle);
        if (layout is not { } badge)
        {
            DemoStudentInfoHandle.IsVisible = false;
            return;
        }

        var left = (badge.Bounds.Left / DemoRenderWidth) * surfaceW;
        var top = (badge.Bounds.Top / DemoRenderHeight) * surfaceH;
        var w = Math.Max(36d, (badge.Bounds.Width / DemoRenderWidth) * surfaceW);
        var h = Math.Max(22d, (badge.Bounds.Height / DemoRenderHeight) * surfaceH);

        DemoStudentInfoHandle.Width = w;
        DemoStudentInfoHandle.Height = h;
        tr.X = Math.Clamp(left, 0d, Math.Max(0d, surfaceW - w));
        tr.Y = Math.Clamp(top, 0d, Math.Max(0d, surfaceH - h));
        DemoStudentInfoHandle.BorderBrush = StudentIdleBorder;
        DemoStudentInfoHandle.Background = Brushes.Transparent;
        if (DemoStudentScalePill is not null) DemoStudentScalePill.IsVisible = false;
        DemoStudentInfoHandle.IsVisible = true;
    }

    private void OnDemoStudentPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DemoStudentInfoHandle is null || _isDraggingStudent || _isResizingStudent) return;
        DemoStudentInfoHandle.BorderBrush = StudentHoverBorder;
        DemoStudentInfoHandle.Background = StudentHoverFill;
    }

    private void OnDemoStudentPointerExited(object? sender, PointerEventArgs e)
    {
        if (DemoStudentInfoHandle is null || _isDraggingStudent || _isResizingStudent) return;
        DemoStudentInfoHandle.BorderBrush = StudentIdleBorder;
        DemoStudentInfoHandle.Background = Brushes.Transparent;
    }

    private void OnDemoStudentPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr) return;
        if (!e.GetCurrentPoint(DemoPreviewSurface).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount >= 2)
        {
            _viewModel.ResetStudentInfoAnchor();
            UpdateDemoStudentHandle();
            e.Handled = true;
            return;
        }

        _isDraggingStudent = true;
        _studentDragStart = e.GetPosition(DemoPreviewSurface);
        _studentDragStartOffset = new Point(tr.X, tr.Y);
        ShowDemoStudentLivePreview();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: true);
        DemoStudentInfoHandle.BorderBrush = StudentHoverBorder;
        DemoStudentInfoHandle.Background = StudentDragFill;
        e.Pointer.Capture(DemoStudentInfoHandle);
        e.Handled = true;
    }

    private void OnDemoStudentPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingStudent || DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr) return;
        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW <= 1 || surfaceH <= 1) return;

        var cur = e.GetPosition(DemoPreviewSurface);
        var maxX = Math.Max(0d, surfaceW - DemoStudentInfoHandle.Width);
        var maxY = Math.Max(0d, surfaceH - DemoStudentInfoHandle.Height);
        tr.X = Math.Clamp(_studentDragStartOffset.X + (cur.X - _studentDragStart.X), 0d, maxX);
        tr.Y = Math.Clamp(_studentDragStartOffset.Y + (cur.Y - _studentDragStart.Y), 0d, maxY);
        e.Handled = true;
    }

    private void OnDemoStudentPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingStudent || DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr) return;
        _isDraggingStudent = false;
        e.Pointer.Capture(null);
        ClearDemoStudentDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);
        DemoStudentInfoHandle.BorderBrush = StudentIdleBorder;
        DemoStudentInfoHandle.Background = Brushes.Transparent;

        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW > 1 && surfaceH > 1)
        {
            var anchorX = (tr.X + DemoStudentInfoHandle.Width / 2d) / surfaceW;
            var anchorY = (tr.Y + DemoStudentInfoHandle.Height / 2d) / surfaceH;
            _viewModel.SetStudentInfoAnchor(anchorX, anchorY);
        }
        UpdateDemoStudentHandle();
        e.Handled = true;
    }

    private void OnDemoStudentPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingStudent) return;
        _isDraggingStudent = false;
        ClearDemoStudentDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);
        UpdateDemoStudentHandle();
    }

    private void OnDemoStudentGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border grip || grip.Tag is not string corner ||
            DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr) return;
        if (!e.GetCurrentPoint(DemoPreviewSurface).Properties.IsLeftButtonPressed) return;

        _isResizingStudent = true;
        _studentResizeCorner = corner;
        _studentDragStart = e.GetPosition(DemoPreviewSurface);
        _studentDragStartOffset = new Point(tr.X, tr.Y);
        _studentDragStartSize = new Size(DemoStudentInfoHandle.Width, DemoStudentInfoHandle.Height);
        _studentDragStartScale = _viewModel.MarkStyle.EffectiveStudentInfoScale;
        _pendingStudentScale = _studentDragStartScale;
        ShowDemoStudentLivePreview();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: true);
        DemoStudentInfoHandle.BorderBrush = StudentHoverBorder;
        DemoStudentInfoHandle.Background = StudentDragFill;
        if (DemoStudentScalePill is not null && DemoStudentScaleText is not null)
        {
            DemoStudentScaleText.Text = $"{Math.Round(_pendingStudentScale * 100d)}%";
            DemoStudentScalePill.IsVisible = true;
        }
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnDemoStudentGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingStudent || DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr) return;
        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW <= 1 || surfaceH <= 1) return;

        var cur = e.GetPosition(DemoPreviewSurface);
        var (nx, ny, nw, nh, nextScale) = ComputeCornerResize(
            _studentResizeCorner, _studentDragStartOffset, _studentDragStartSize, _studentDragStart, cur,
            _studentDragStartScale, surfaceW, surfaceH);
        tr.X = nx;
        tr.Y = ny;
        DemoStudentInfoHandle.Width = nw;
        DemoStudentInfoHandle.Height = nh;
        _pendingStudentScale = nextScale;
        if (DemoStudentScaleText is not null)
            DemoStudentScaleText.Text = $"{Math.Round(nextScale * 100d)}%";
        e.Handled = true;
    }

    private void OnDemoStudentGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingStudent || DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr) return;
        _isResizingStudent = false;
        e.Pointer.Capture(null);
        if (DemoStudentScalePill is not null) DemoStudentScalePill.IsVisible = false;
        ClearDemoStudentDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);

        var surfaceW = DemoPreviewImage.Bounds.Width;
        var surfaceH = DemoPreviewImage.Bounds.Height;
        if (surfaceW > 1 && surfaceH > 1)
        {
            var anchorX = (tr.X + DemoStudentInfoHandle.Width / 2d) / surfaceW;
            var anchorY = (tr.Y + DemoStudentInfoHandle.Height / 2d) / surfaceH;
            _viewModel.SetStudentInfoPlacement(anchorX, anchorY, _pendingStudentScale);
        }
        UpdateDemoStudentHandle();
        e.Handled = true;
    }

    private void OnDemoStudentGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isResizingStudent) return;
        _isResizingStudent = false;
        if (DemoStudentScalePill is not null) DemoStudentScalePill.IsVisible = false;
        ClearDemoStudentDragBitmap();
        _viewModel.SetDemoBadgeDragHide(hideSummary: false, hideStudentInfo: false);
        UpdateDemoStudentHandle();
    }

    /// <summary>
    /// 按对角固定点进行等比例四角缩放计算，供演示卷与主画布共用同一手感。
    /// </summary>
    internal static (double Left, double Top, double Width, double Height, double Scale) ComputeCornerResize(
        string corner,
        Point startOffset,
        Size startSize,
        Point startCursor,
        Point currentCursor,
        double startScale,
        double surfaceWidth,
        double surfaceHeight)
    {
        var safeStartScale = Math.Clamp(startScale, GradingMarkStyle.MinBadgeScale, GradingMarkStyle.MaxBadgeScale);
        var baseW = Math.Max(1d, startSize.Width / safeStartScale);
        var baseH = Math.Max(1d, startSize.Height / safeStartScale);

        var pinX = corner is "NW" or "SW" ? startOffset.X + startSize.Width : startOffset.X;
        var pinY = corner is "NW" or "NE" ? startOffset.Y + startSize.Height : startOffset.Y;

        var dirX = corner is "NW" or "SW" ? -1d : 1d;
        var dirY = corner is "NW" or "NE" ? -1d : 1d;
        var rawW = Math.Max(12d, (currentCursor.X - pinX) * dirX);
        var rawH = Math.Max(12d, (currentCursor.Y - pinY) * dirY);

        var startDiagSq = Math.Max(1d, startSize.Width * startSize.Width + startSize.Height * startSize.Height);
        var proj = (rawW * startSize.Width + rawH * startSize.Height) / startDiagSq;
        var maxScaleW = Math.Max(GradingMarkStyle.MinBadgeScale, surfaceWidth * 0.96d / baseW);
        var maxScaleH = Math.Max(GradingMarkStyle.MinBadgeScale, surfaceHeight * 0.96d / baseH);
        var nextScale = Math.Clamp(
            safeStartScale * proj,
            GradingMarkStyle.MinBadgeScale,
            Math.Min(GradingMarkStyle.MaxBadgeScale, Math.Min(maxScaleW, maxScaleH)));

        var nextW = baseW * nextScale;
        var nextH = baseH * nextScale;
        var left = corner is "NW" or "SW" ? pinX - nextW : pinX;
        var top = corner is "NW" or "NE" ? pinY - nextH : pinY;

        left = Math.Clamp(left, 0d, Math.Max(0d, surfaceWidth - nextW));
        top = Math.Clamp(top, 0d, Math.Max(0d, surfaceHeight - nextH));
        return (left, top, nextW, nextH, Math.Round(nextScale, 3));
    }

    // ---------------- 学生基础信息 / 汇总 / 题目批改 多选 ----------------
    private void OnToggleStudentName(object? sender, RoutedEventArgs e) => _viewModel.ToggleStudentName();
    private void OnToggleStudentNumber(object? sender, RoutedEventArgs e) => _viewModel.ToggleStudentNumber();
    private void OnToggleGradedDate(object? sender, RoutedEventArgs e) => _viewModel.ToggleGradedDate();
    private void OnToggleSummaryScore(object? sender, RoutedEventArgs e) => _viewModel.ToggleSummaryScore();
    private void OnToggleSummaryGrade(object? sender, RoutedEventArgs e) => _viewModel.ToggleSummaryGrade();
    private void OnToggleSummaryWrongCount(object? sender, RoutedEventArgs e) => _viewModel.ToggleSummaryWrongCount();
    private void OnToggleProcessGradingFrame(object? sender, RoutedEventArgs e) => _viewModel.ToggleProcessGradingFrame();
    private void OnToggleProcessErrorReason(object? sender, RoutedEventArgs e) => _viewModel.ToggleProcessErrorReason();
    private void OnToggleSummaryAccuracyRate(object? sender, RoutedEventArgs e) => _viewModel.ToggleSummaryAccuracyRate();
    private void OnToggleSummaryScoreRate(object? sender, RoutedEventArgs e) => _viewModel.ToggleSummaryScoreRate();
    private void OnToggleMainQuestionScore(object? sender, RoutedEventArgs e) => _viewModel.ToggleMainQuestionScore();
    private void OnToggleSubQuestionScore(object? sender, RoutedEventArgs e) => _viewModel.ToggleSubQuestionScore();
    private void OnToggleGradeEditor(object? sender, RoutedEventArgs e) => _viewModel.ToggleGradeEditor();
    private void OnPresetLetterGrades(object? sender, RoutedEventArgs e) => _viewModel.ApplyLetterGradesPreset();
    private void OnResetGradeThresholds(object? sender, RoutedEventArgs e) => _viewModel.ResetGradeThresholds();

    // ---------------- 结果展示制式 ----------------
    private void OnSummaryScore(object? sender, RoutedEventArgs e) => _viewModel.SetSummaryDisplayMode(GradingSummaryDisplayMode.Score);
    private void OnSummaryRate(object? sender, RoutedEventArgs e) => _viewModel.SetSummaryDisplayMode(GradingSummaryDisplayMode.Rate);
    private void OnSummaryGrade(object? sender, RoutedEventArgs e) => _viewModel.SetSummaryDisplayMode(GradingSummaryDisplayMode.Grade);
    private void OnSummaryNone(object? sender, RoutedEventArgs e) => _viewModel.SetSummaryDisplayMode(GradingSummaryDisplayMode.None);

    // ---------------- 预设 ----------------
    private void OnPresetRed(object? sender, RoutedEventArgs e) => _viewModel.ApplyClassicRedPreset();
    private void OnPresetDefault(object? sender, RoutedEventArgs e) => _viewModel.ResetToDefault();

    // ---------------- 正确标记 ----------------
    private void OnCorrectRed(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectColor(GradingMarkColor.Red);
    private void OnCorrectCoral(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectColor(GradingMarkColor.Coral);
    private void OnCorrectGreen(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectColor(GradingMarkColor.Green);
    private void OnCorrectBlue(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectColor(GradingMarkColor.Blue);
    private void OnCorrectClassic(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectStroke(CorrectMarkStroke.ClassicCheck);
    private void OnCorrectSoft(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectStroke(CorrectMarkStroke.SoftCheck);
    private void OnCorrectCrisp(object? sender, RoutedEventArgs e) => _viewModel.SetCorrectStroke(CorrectMarkStroke.CrispCheck);

    // ---------------- 半对标记 ----------------
    private void OnPartialRed(object? sender, RoutedEventArgs e) => _viewModel.SetPartialColor(GradingMarkColor.Red);
    private void OnPartialCoral(object? sender, RoutedEventArgs e) => _viewModel.SetPartialColor(GradingMarkColor.Coral);
    private void OnPartialGreen(object? sender, RoutedEventArgs e) => _viewModel.SetPartialColor(GradingMarkColor.Green);
    private void OnPartialBlue(object? sender, RoutedEventArgs e) => _viewModel.SetPartialColor(GradingMarkColor.Blue);
    private void OnPartialCheckSlash(object? sender, RoutedEventArgs e) => _viewModel.SetPartialStroke(PartialMarkStroke.CheckSlash);
    private void OnPartialSlashOnly(object? sender, RoutedEventArgs e) => _viewModel.SetPartialStroke(PartialMarkStroke.SlashOnly);
    private void OnPartialHalfCheck(object? sender, RoutedEventArgs e) => _viewModel.SetPartialStroke(PartialMarkStroke.HalfCheck);

    // ---------------- 错误标记 ----------------
    private void OnIncorrectRed(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectColor(GradingMarkColor.Red);
    private void OnIncorrectCoral(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectColor(GradingMarkColor.Coral);
    private void OnIncorrectGreen(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectColor(GradingMarkColor.Green);
    private void OnIncorrectBlue(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectColor(GradingMarkColor.Blue);
    private void OnIncorrectCross(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectStroke(IncorrectMarkStroke.Cross);
    private void OnIncorrectCircle(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectStroke(IncorrectMarkStroke.Circle);
    private void OnIncorrectBackslash(object? sender, RoutedEventArgs e) => _viewModel.SetIncorrectStroke(IncorrectMarkStroke.Backslash);

    // ---------------- 答题卡选择题留痕 ----------------
    private void OnChoiceColorBox(object? sender, RoutedEventArgs e) => _viewModel.SetChoiceMarkMode(GradingChoiceMarkMode.ColorBox);
    private void OnChoicePenStroke(object? sender, RoutedEventArgs e) => _viewModel.SetChoiceMarkMode(GradingChoiceMarkMode.PenStroke);

    // ---------------- 批改配置 ----------------
    private void OnStrategyByStep(object? sender, RoutedEventArgs e) => _viewModel.SetSubjectiveStrategy(GradingSubjectiveStrategy.ByStep);
    private void OnStrategyByAnswer(object? sender, RoutedEventArgs e) => _viewModel.SetSubjectiveStrategy(GradingSubjectiveStrategy.ByAnswer);
    private void OnObjectiveVerdictOnly(object? sender, RoutedEventArgs e) => _viewModel.SetObjectiveWrongMark(GradingObjectiveWrongMark.VerdictOnly);
    private void OnObjectiveShowAnswer(object? sender, RoutedEventArgs e) => _viewModel.SetObjectiveWrongMark(GradingObjectiveWrongMark.ShowCorrectAnswer);
    private void OnSubjectiveVerdictOnly(object? sender, RoutedEventArgs e) => _viewModel.SetSubjectiveWrongMark(GradingSubjectiveWrongMark.VerdictOnly);
    private void OnSubjectiveShowReason(object? sender, RoutedEventArgs e) => _viewModel.SetSubjectiveWrongMark(GradingSubjectiveWrongMark.ShowErrorReason);
    private void OnSubjectiveShowSteps(object? sender, RoutedEventArgs e) => _viewModel.SetSubjectiveWrongMark(GradingSubjectiveWrongMark.ShowStepScoreBreakdown);
    private void OnSubjectiveShowAnswer(object? sender, RoutedEventArgs e) => _viewModel.SetSubjectiveWrongMark(GradingSubjectiveWrongMark.ShowCorrectAnswer);
    private void OnCalloutNone(object? sender, RoutedEventArgs e) => _viewModel.SetScoreCalloutMode(GradingScoreCalloutMode.None);
    private void OnCalloutEarned(object? sender, RoutedEventArgs e) => _viewModel.SetScoreCalloutMode(GradingScoreCalloutMode.EarnedPoints);
    private void OnCalloutDeducted(object? sender, RoutedEventArgs e) => _viewModel.SetScoreCalloutMode(GradingScoreCalloutMode.DeductedPoints);

    private void OnSelectRegularTab(object? sender, RoutedEventArgs e) => _viewModel.SelectRegularTab();
    private void OnSelectEssayTab(object? sender, RoutedEventArgs e) => _viewModel.SelectEssayTab();

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(_viewModel.BuildResult());
}
