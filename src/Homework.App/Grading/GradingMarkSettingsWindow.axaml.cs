using Avalonia.Controls;
using Avalonia.Interactivity;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Grading;

public sealed partial class GradingMarkSettingsWindow : Window
{
    private readonly GradingMarkSettingsViewModel _viewModel;

    public GradingMarkSettingsWindow() : this(new GradingMarkSettingsViewModel())
    {
    }

    public GradingMarkSettingsWindow(GradingMarkSettingsViewModel viewModel)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        Opened += (_, _) => WindowFit.Clamp(this);
        Closed += (_, _) => _viewModel.Dispose();
    }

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
