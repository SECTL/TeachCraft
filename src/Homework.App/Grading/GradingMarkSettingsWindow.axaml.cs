using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Grading;

public sealed partial class GradingMarkSettingsWindow : Window
{
    private const int DemoRenderWidth = GradingMarkSettingsViewModel.DemoWidth;
    private const int DemoRenderHeight = GradingMarkSettingsViewModel.DemoHeight;
    private static readonly IBrush HandleIdleBorder = new SolidColorBrush(Colors.Transparent);
    private static readonly IBrush HandleHoverBorder = new SolidColorBrush(Color.Parse("#CCD97757"));
    private static readonly IBrush HandleHoverFill = new SolidColorBrush(Color.Parse("#14D97757"));
    private static readonly IBrush HandleDragFill = new SolidColorBrush(Color.Parse("#22D97757"));
    private static readonly IBrush StudentHoverBorder = new SolidColorBrush(Color.Parse("#CC5A7A4B"));
    private static readonly IBrush StudentHoverFill = new SolidColorBrush(Color.Parse("#145A7A4B"));
    private static readonly IBrush StudentDragFill = new SolidColorBrush(Color.Parse("#225A7A4B"));

    private readonly GradingMarkSettingsViewModel _viewModel;
    private readonly IReadOnlyList<GradingResult> _demoMarks = GradingMarkDemoRenderer.BuildDemoMarks().Values.ToList();
    private bool _isDraggingSummary;
    private Point _dragStart;
    private Point _dragStartOffset;
    private bool _isDraggingStudent;
    private Point _studentDragStart;
    private Point _studentDragStartOffset;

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
        if (_isDraggingSummary || DemoPreviewImage is null || DemoSummaryHandle is null || DemoSummaryTransform is not { } tr)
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
        DemoSummaryHandle.IsVisible = true;
    }

    private void OnDemoSummaryPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DemoSummaryHandle is null || _isDraggingSummary) return;
        DemoSummaryHandle.BorderBrush = HandleHoverBorder;
        DemoSummaryHandle.Background = HandleHoverFill;
    }

    private void OnDemoSummaryPointerExited(object? sender, PointerEventArgs e)
    {
        if (DemoSummaryHandle is null || _isDraggingSummary) return;
        DemoSummaryHandle.BorderBrush = HandleIdleBorder;
        DemoSummaryHandle.Background = Brushes.Transparent;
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
        if (DemoSummaryHandle is not null)
        {
            DemoSummaryHandle.BorderBrush = HandleIdleBorder;
            DemoSummaryHandle.Background = Brushes.Transparent;
        }
        UpdateDemoSummaryHandle();
    }

    private void UpdateDemoStudentHandle()
    {
        if (_isDraggingStudent || DemoPreviewImage is null || DemoStudentInfoHandle is null || DemoStudentTransform is not { } tr)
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
        DemoStudentInfoHandle.IsVisible = true;
    }

    private void OnDemoStudentPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DemoStudentInfoHandle is null || _isDraggingStudent) return;
        DemoStudentInfoHandle.BorderBrush = StudentHoverBorder;
        DemoStudentInfoHandle.Background = StudentHoverFill;
    }

    private void OnDemoStudentPointerExited(object? sender, PointerEventArgs e)
    {
        if (DemoStudentInfoHandle is null || _isDraggingStudent) return;
        DemoStudentInfoHandle.BorderBrush = HandleIdleBorder;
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
        DemoStudentInfoHandle.BorderBrush = HandleIdleBorder;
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
        if (DemoStudentInfoHandle is not null)
        {
            DemoStudentInfoHandle.BorderBrush = HandleIdleBorder;
            DemoStudentInfoHandle.Background = Brushes.Transparent;
        }
        UpdateDemoStudentHandle();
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

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(_viewModel.BuildResult());
}
